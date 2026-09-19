using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Infrastructure.Agents;

/// <summary>
/// Discovers models from an OpenAI-compatible <c>/models</c> endpoint without exposing the API key.
/// The response is bounded, validated, de-duplicated and cached for a short deterministic interval.
/// </summary>
public sealed class OpenAIModelCatalogService : IOpenAIModelCatalog, IDisposable, IOpenAIModelRoutingSnapshotSource
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        AllowDuplicateProperties = false,
        MaxDepth = 8
    };

    // Strip an optional UTF-8 preamble without permitting BOM-based codec switching.
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);

    private static readonly TimeSpan DefaultCancellationGrace = TimeSpan.FromSeconds(1);

    private readonly OpenAIModelRoutingSnapshot _routingSnapshot;
    private readonly TimeSpan _cacheLifetime;
    private readonly int _maximumResponseCharacters;
    private readonly string _apiKey;
    private readonly OpenAIEndpointDescriptor _endpoint;
    private readonly HttpClient _httpClient;
    private readonly ILogger<OpenAIModelCatalogService> _logger;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _cancellationGrace;
    private readonly TimeProvider _timeProvider;
    private readonly object _refreshSync = new();
    private RefreshOperation? _refreshOperation;
    private OpenAIModelCatalog? _cached;
    private long _cachePublishedTimestamp;
    private bool _disposed;

    public OpenAIModelCatalogService(OpenAIOptions options, ILogger<OpenAIModelCatalogService> logger)
        : this(options, OpenAIEndpointPolicy.Resolve(options.Endpoint), logger)
    {
    }

    public OpenAIModelCatalogService(
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        ILogger<OpenAIModelCatalogService> logger)
        : this(
            options,
            endpoint,
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy),
            logger)
    {
    }

    public OpenAIModelCatalogService(
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        OpenAITransportDescriptor transport,
        ILogger<OpenAIModelCatalogService> logger)
        : this(
            options,
            endpoint,
            (transport ?? throw new ArgumentNullException(nameof(transport))).CreatePrimaryHandler(),
            logger)
    {
    }

    internal OpenAIModelCatalogService(
        OpenAIOptions options,
        HttpMessageHandler handler,
        ILogger<OpenAIModelCatalogService> logger,
        TimeSpan? requestTimeout = null,
        TimeSpan? cancellationGrace = null,
        TimeProvider? timeProvider = null)
        : this(
            options,
            OpenAIEndpointPolicy.Resolve(options.Endpoint),
            handler,
            logger,
            requestTimeout,
            cancellationGrace,
            timeProvider)
    {
    }

    internal OpenAIModelCatalogService(
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        HttpMessageHandler handler,
        ILogger<OpenAIModelCatalogService> logger,
        TimeSpan? requestTimeout = null,
        TimeSpan? cancellationGrace = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(logger);
        // Validate the same response budget that the HTTP reader will consume.
        var maximumResponseCharacters = options.MaxResponseCharacters;
        new OpenAIOptions { MaxResponseCharacters = maximumResponseCharacters }.ValidateDurablePayloadLimits();
        var routingSnapshot = OpenAIModelRoutingSnapshot.Capture(options);
        options.ValidateProductionRanges();

        _timeProvider = timeProvider ?? TimeProvider.System;
        _routingSnapshot = routingSnapshot;
        _cacheLifetime = TimeSpan.FromSeconds(options.ModelCatalogCacheSeconds);
        _maximumResponseCharacters = maximumResponseCharacters;
        // Bind credentials to the frozen endpoint; rotation requires a new service instance.
        _apiKey = options.ApiKey;
        _endpoint = endpoint;
        _logger = logger;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
        _cancellationGrace = cancellationGrace ?? DefaultCancellationGrace;
        EnsurePositive(_requestTimeout, nameof(requestTimeout));
        EnsurePositive(_cancellationGrace, nameof(cancellationGrace));
        _httpClient = new HttpClient(handler, disposeHandler: true);
    }

    OpenAIModelRoutingSnapshot IOpenAIModelRoutingSnapshotSource.RoutingSnapshot => _routingSnapshot;

    public Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        RefreshOperation operation;
        lock (_refreshSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var now = _timeProvider.GetTimestamp();
            if (_cached is not null && IsCacheFresh(now))
                return Task.FromResult(_cached);

            if (_refreshOperation is null)
            {
                operation = CreateRefreshOperation();
                _refreshOperation = operation;
                ObserveRefreshSettlement(operation);
            }
            else
            {
                operation = _refreshOperation;
            }
        }

        return AwaitRefreshAsync(operation, cancellationToken);
    }

    private RefreshOperation CreateRefreshOperation() =>
        ScheduleWithoutExecutionContextFlow(() =>
        {
            var refreshCancellation = new RefreshCancellationController(_logger);
            var refreshToken = refreshCancellation.Token;
            var requestTask = Task.Run(() => RefreshCoreAsync(refreshToken), CancellationToken.None);
            var deadlineCancellation = new CancellationTokenSource();
            var softDeadlineTask = Task.Delay(_requestTimeout, deadlineCancellation.Token);
            var hardDeadlineTask = Task.Delay(_requestTimeout + _cancellationGrace, deadlineCancellation.Token);
            ObserveInBackground(SignalSoftCancellationAsync(
                softDeadlineTask,
                requestTask,
                refreshCancellation));
            return new RefreshOperation(
                requestTask,
                hardDeadlineTask,
                deadlineCancellation,
                refreshCancellation);
        });

    // Shared refresh work belongs to the catalog, not the initiating caller. Only schedule
    // synchronously here: restoring AsyncFlowControl must never cross an await boundary.
    private static T ScheduleWithoutExecutionContextFlow<T>(Func<T> schedule)
    {
        if (ExecutionContext.IsFlowSuppressed())
            return schedule();

        using (ExecutionContext.SuppressFlow())
            return schedule();
    }

    private async Task<OpenAIModelCatalog> AwaitRefreshAsync(
        RefreshOperation operation,
        CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(operation.RequestTask, operation.HardDeadlineTask)
            .WaitAsync(cancellationToken);
        if (ReferenceEquals(completed, operation.RequestTask) || operation.RequestTask.IsCompleted)
        {
            try
            {
                return await operation.RequestTask;
            }
            catch (OperationCanceledException ex) when (operation.RefreshCancellation.IsCancellationRequested)
            {
                throw CreateTimeoutException(ex);
            }
        }

        throw CreateTimeoutException();
    }

    private TimeoutException CreateTimeoutException(Exception? innerException = null) =>
        new(
            $"Model discovery did not settle within the configured {_requestTimeout:c} timeout and {_cancellationGrace:c} cancellation grace.",
            innerException);

    private async Task<OpenAIModelCatalog> RefreshCoreAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("OpenAI:ApiKey is not configured.");

        using var request = new HttpRequestMessage(HttpMethod.Get, _endpoint.ModelsEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        var payload = await ReadBoundedAsync(
            response.Content,
            _maximumResponseCharacters,
            cancellationToken);
        var document = JsonSerializer.Deserialize<ModelListResponse>(payload, JsonOptions)
            ?? throw new InvalidDataException("The model endpoint returned an empty JSON document.");
        // JSON permits explicit nulls and absent properties regardless of C# annotations.
        // Reject malformed dependency evidence before routing or publishing the shared cache.
        var entries = document.Data
            ?? throw new InvalidDataException("The model endpoint response must contain a data array.");
        if (entries.Count > OpenAIOptions.MaximumModelCatalogEntries)
        {
            throw new InvalidDataException(
                $"The model endpoint returned more than {OpenAIOptions.MaximumModelCatalogEntries} entries.");
        }

        var models = entries
            .Select(item =>
            {
                if (item is null)
                    throw new InvalidDataException("The model endpoint data array must not contain null entries.");
                return NormalizeProviderModelId(item.Id);
            })
            .Where(id => id is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var configuredModel = _routingSnapshot.ModelId.Trim();
        var selection = _routingSnapshot.SelectDefault(models);
        var completedAt = _timeProvider.GetUtcNow();
        var result = new OpenAIModelCatalog(
            _endpoint.CanonicalEndpoint,
            configuredModel,
            models.Contains(configuredModel, StringComparer.OrdinalIgnoreCase),
            selection.ModelId,
            models.Contains(selection.ModelId, StringComparer.OrdinalIgnoreCase),
            selection.Reason,
            // The shared cached record must not publish writable collections or backing aliases.
            models.ToImmutableList(),
            completedAt)
        {
            RoleSelections = Enum.GetValues<AgentModelPurpose>()
                .Where(purpose => purpose != AgentModelPurpose.General)
                .ToImmutableDictionary(
                    purpose => purpose.ToString(),
                    purpose => _routingSnapshot.Route(
                        models,
                        new AgentModelRequest(purpose, 0, "CatalogPreview"))[0].ModelId,
                    StringComparer.OrdinalIgnoreCase)
        };

        lock (_refreshSync)
        {
            if (!_disposed)
            {
                _cachePublishedTimestamp = _timeProvider.GetTimestamp();
                _cached = result;
            }
        }

        TryLog(() => _logger.LogInformation(
            "Discovered {ModelCount} models from the configured OpenAI-compatible endpoint; selected coding model {SelectedModelId} ({SelectionReason}).",
            models.Length,
            result.SelectedModelId,
            result.SelectionReason));
        return result;
    }

    private void ObserveRefreshSettlement(RefreshOperation operation) =>
        _ = ScheduleWithoutExecutionContextFlow(() => operation.RequestTask.ContinueWith(
            static (completed, state) =>
            {
                var settlement = (RefreshSettlementState)state!;
                settlement.Owner.SettleRefreshOperation(settlement.Operation, completed);
            },
            new RefreshSettlementState(this, operation),
            CancellationToken.None,
            // Suppressed flow does not clear the current caller's context; never settle inline.
            TaskContinuationOptions.None,
            TaskScheduler.Default));

    private void SettleRefreshOperation(RefreshOperation operation, Task requestTask)
    {
        if (requestTask.IsFaulted)
            _ = requestTask.Exception;

        try
        {
            operation.DeadlineCancellation.Cancel();
        }
        catch (Exception ex)
        {
            TryLog(() =>
                _logger.LogCritical(ex, "Model discovery settlement could not cancel its internal deadline timers."));
        }

        try
        {
            operation.RefreshCancellation.ReleaseAfterRequestSettlement();
        }
        catch (Exception ex)
        {
            TryLog(() =>
                _logger.LogCritical(ex, "Model discovery settlement could not release its cancellation resources."));
        }

        try
        {
            operation.DeadlineCancellation.Dispose();
        }
        catch (Exception ex)
        {
            TryLog(() =>
                _logger.LogCritical(ex, "Model discovery settlement could not dispose its deadline resources."));
        }

        lock (_refreshSync)
        {
            if (ReferenceEquals(_refreshOperation, operation))
                _refreshOperation = null;
        }
    }

    private static Task SignalSoftCancellationAsync(
        Task softDeadlineTask,
        Task requestTask,
        RefreshCancellationController refreshCancellation) =>
        // Suppression prevents capture, not synchronous execution in the caller's context.
        // Start detached even when the deadline is already complete; never suppress across await.
        ScheduleWithoutExecutionContextFlow(() => Task.Run(async () =>
        {
            try
            {
                await softDeadlineTask.ConfigureAwait(false);
                if (!requestTask.IsCompleted)
                    refreshCancellation.Signal();
            }
            catch (OperationCanceledException)
            {
                // The physical discovery request settled before its soft deadline.
            }
        }, CancellationToken.None));

    private static void ObserveInBackground(Task task) =>
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static string? NormalizeProviderModelId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var normalized = value.Trim();
        if (normalized.Length > OpenAIOptions.MaximumModelIdCharacters)
        {
            throw new InvalidDataException(
                $"The model endpoint returned an ID longer than {OpenAIOptions.MaximumModelIdCharacters} characters.");
        }
        if (normalized.Any(char.IsControl))
            throw new InvalidDataException("The model endpoint returned an ID containing control characters.");
        return normalized;
    }

    private static async Task<string> ReadBoundedAsync(
        HttpContent content,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: false);
        var buffer = new char[Math.Min(8_192, maxCharacters + 1)];
        var result = new System.Text.StringBuilder(Math.Min(maxCharacters, 32_768));

        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0)
                    return result.ToString();

                if (result.Length + read > maxCharacters)
                    throw new InvalidDataException($"The model endpoint response exceeded {maxCharacters} characters.");

                result.Append(buffer, 0, read);
            }
        }
        catch (DecoderFallbackException)
        {
            // Do not turn corrupt provider bytes into routing/cache evidence or publish raw bytes.
            // Preserve the existing InvalidDataException dependency/fallback boundary.
            throw new InvalidDataException("The model endpoint response must be valid UTF-8.");
        }
    }

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // A logging provider must never change refresh success, cache publication, or settlement cleanup.
        }
    }

    private bool IsCacheFresh(long nowTimestamp)
    {
        var elapsed = _timeProvider.GetElapsedTime(_cachePublishedTimestamp, nowTimestamp);
        return elapsed >= TimeSpan.Zero && elapsed < _cacheLifetime;
    }

    private static void EnsurePositive(TimeSpan value, string parameterName)
    {
        if (value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(parameterName);
    }

    public void Dispose()
    {
        lock (_refreshSync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        _httpClient.Dispose();
    }

    private sealed record RefreshOperation(
        Task<OpenAIModelCatalog> RequestTask,
        Task HardDeadlineTask,
        CancellationTokenSource DeadlineCancellation,
        RefreshCancellationController RefreshCancellation);

    private sealed record RefreshSettlementState(
        OpenAIModelCatalogService Owner,
        RefreshOperation Operation);

    private sealed class RefreshCancellationController
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _source = new();
        private readonly CancellationToken _token;
        private readonly ILogger<OpenAIModelCatalogService> _logger;
        private Task? _cancellationTask;
        private bool _released;

        public RefreshCancellationController(ILogger<OpenAIModelCatalogService> logger)
        {
            _logger = logger;
            _token = _source.Token;
        }

        public CancellationToken Token => _token;

        public bool IsCancellationRequested => _token.IsCancellationRequested;

        public void Signal()
        {
            Task cancellationTask;
            lock (_sync)
            {
                if (_released || _cancellationTask is not null)
                    return;

                try
                {
                    cancellationTask = _source.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                _cancellationTask = cancellationTask;
            }

            ObserveCancellationInBackground(cancellationTask, _logger);
        }

        public void ReleaseAfterRequestSettlement()
        {
            Task? cancellationTask;
            lock (_sync)
            {
                if (_released)
                    return;
                _released = true;
                cancellationTask = _cancellationTask;
            }

            if (cancellationTask is null || cancellationTask.IsCompleted)
            {
                _source.Dispose();
                return;
            }

            _ = cancellationTask.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                _source,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void ObserveCancellationInBackground(
            Task cancellationTask,
            ILogger<OpenAIModelCatalogService> logger) =>
            _ = ScheduleWithoutExecutionContextFlow(() => cancellationTask.ContinueWith(
                static (completed, state) =>
                {
                    if (completed.Exception is { } exception)
                    {
                        TryLog(() => ((ILogger<OpenAIModelCatalogService>)state!).LogWarning(
                            exception,
                            "Model discovery cancellation callback failed while settling the refresh request."));
                    }
                },
                logger,
                CancellationToken.None,
                // A completed antecedent must not run the logger inline in either caller.
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default));
    }

    private sealed class ModelListResponse
    {
        [JsonPropertyName("data")]
        public List<ModelEntry?>? Data { get; init; }
    }

    private sealed class ModelEntry
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }
    }
}

