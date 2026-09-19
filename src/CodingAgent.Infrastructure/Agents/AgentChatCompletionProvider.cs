using System.Text.Json;
using CodingAgent.Application.Abstractions;
using OpenAI;
using OpenAI.Chat;
using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace CodingAgent.Infrastructure.Agents;

public sealed record AgentChatCompletionContext(
    string ModelId,
    string SelectionReason,
    Kernel Kernel,
    IChatCompletionService ChatCompletionService);

internal sealed record AgentKernelInstance(
    AgentChatCompletionContext Context,
    IDisposable TransportLifetime);

public interface IAgentChatCompletionProvider
{
    string EndpointFingerprint { get; }
    string TransportFingerprint { get; }

    Task<AgentChatCompletionContext> GetAsync(
        AgentModelRequest request,
        IReadOnlyCollection<string> excludedModelIds,
        CancellationToken cancellationToken);

    Task<AgentChatCompletionContext> GetPinnedAsync(
        string modelId,
        string selectionReason,
        CancellationToken cancellationToken);
}

internal interface IAgentKernelFactory
{
    string EndpointFingerprint { get; }
    string TransportFingerprint { get; }
    AgentKernelInstance Create(string modelId, string selectionReason);
}

internal sealed class AgentKernelFactory : IAgentKernelFactory
{
    private readonly string _apiKey;
    private readonly OpenAIEndpointDescriptor _endpoint;
    private readonly OpenAITransportDescriptor _transport;
    private readonly ILogger<OpenAICompatibilityHandler> _compatibilityLogger;
    private readonly Func<HttpMessageHandler> _primaryHandlerFactory;

    public AgentKernelFactory(
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        OpenAITransportDescriptor transport,
        ILogger<OpenAICompatibilityHandler> compatibilityLogger)
        : this(
            options,
            endpoint,
            transport,
            compatibilityLogger,
            (transport ?? throw new ArgumentNullException(nameof(transport))).CreatePrimaryHandler)
    {
    }

    internal AgentKernelFactory(
        OpenAIOptions options,
        ILogger<OpenAICompatibilityHandler> compatibilityLogger,
        Func<HttpMessageHandler> primaryHandlerFactory)
        : this(
            options,
            OpenAIEndpointPolicy.Resolve(options.Endpoint),
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy),
            compatibilityLogger,
            primaryHandlerFactory)
    {
    }

    internal AgentKernelFactory(
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        ILogger<OpenAICompatibilityHandler> compatibilityLogger,
        Func<HttpMessageHandler> primaryHandlerFactory)
        : this(
            options,
            endpoint,
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy),
            compatibilityLogger,
            primaryHandlerFactory)
    {
    }

    internal AgentKernelFactory(
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        OpenAITransportDescriptor transport,
        ILogger<OpenAICompatibilityHandler> compatibilityLogger,
        Func<HttpMessageHandler> primaryHandlerFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(compatibilityLogger);
        ArgumentNullException.ThrowIfNull(primaryHandlerFactory);
        // All lazily created model clients share this factory's endpoint/credential binding.
        _apiKey = options.ApiKey;
        _endpoint = endpoint;
        _transport = transport;
        _compatibilityLogger = compatibilityLogger;
        _primaryHandlerFactory = primaryHandlerFactory;
    }

    public string EndpointFingerprint => _endpoint.EndpointFingerprint;
    public string TransportFingerprint => _transport.TransportFingerprint;

    public AgentKernelInstance Create(string modelId, string selectionReason)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("OpenAI:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(modelId))
            throw new InvalidOperationException("No model was selected for the coding agent.");

        var primaryHandler = _primaryHandlerFactory();
        var transportHandler = _endpoint.UseCompatibilityHandler
            ? new OpenAICompatibilityHandler(primaryHandler, _compatibilityLogger)
            : primaryHandler;
        HttpClient httpClient;
        try
        {
            httpClient = new HttpClient(transportHandler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }
        catch
        {
            transportHandler.Dispose();
            throw;
        }

        try
        {
            var clientOptions = new OpenAIClientOptions
            {
                RetryPolicy = new ClientRetryPolicy(0),
                Transport = new HttpClientPipelineTransport(httpClient),
                NetworkTimeout = Timeout.InfiniteTimeSpan,
                Endpoint = _endpoint.ClientEndpoint
            };

            var openAIClient = new RawResponseDisposingOpenAIClient(
                new ApiKeyCredential(_apiKey),
                clientOptions);
            var builder = Kernel.CreateBuilder();
            builder.AddOpenAIChatCompletion(modelId, openAIClient);

            var kernel = builder.Build();
            return new AgentKernelInstance(
                new AgentChatCompletionContext(
                    modelId,
                    selectionReason,
                    kernel,
                    kernel.GetRequiredService<IChatCompletionService>()),
                httpClient);
        }
        catch
        {
            httpClient.Dispose();
            throw;
        }
    }
}


/// <summary>
/// Semantic Kernel 1.79 materializes <see cref="ClientResult{T}.Value"/> and then drops the
/// OpenAI SDK result without disposing its raw response. The bounded transport intentionally
/// retains its process-wide response-buffer lease until content disposal, so that upstream
/// lifetime gap would otherwise exhaust the shared budget after four sequential responses.
/// Keep the SDK/Semantic Kernel conversion path, but close the raw response deterministically
/// after the typed completion has been fully materialized.
/// </summary>
internal sealed class RawResponseDisposingOpenAIClient : OpenAIClient
{
    private readonly OpenAIClientOptions _options;

    public RawResponseDisposingOpenAIClient(
        ApiKeyCredential credential,
        OpenAIClientOptions options)
        : base(credential, options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public override ChatClient GetChatClient(string model) =>
        new RawResponseDisposingChatClient(Pipeline, model, _options);
}

internal sealed class RawResponseDisposingChatClient : ChatClient
{
    public RawResponseDisposingChatClient(
        ClientPipeline pipeline,
        string model,
        OpenAIClientOptions options)
        : base(pipeline, model, options)
    {
    }

    public override async Task<ClientResult<ChatCompletion>> CompleteChatAsync(
        IEnumerable<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var result = await base.CompleteChatAsync(messages, options, cancellationToken)
            .ConfigureAwait(false);
        _ = result.Value;
        DisposeRawResponse(result);
        return result;
    }

    public override ClientResult<ChatCompletion> CompleteChat(
        IEnumerable<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var result = base.CompleteChat(messages, options, cancellationToken);
        _ = result.Value;
        DisposeRawResponse(result);
        return result;
    }

    private static void DisposeRawResponse(ClientResult<ChatCompletion> result)
    {
        IDisposable? rawResponse;
        try
        {
            rawResponse = result.GetRawResponse();
        }
        catch
        {
            // Cleanup lookup must not replace a successfully materialized model response.
            return;
        }

        OpenAIResponseBodyLimitResourceCleanup.TryDispose(rawResponse);
    }
}

internal sealed class AgentChatCompletionProvider : IAgentChatCompletionProvider, IOpenAIModelRoutingSnapshotSource, IDisposable
{
    private readonly IOpenAIModelCatalog _modelCatalog;
    private readonly OpenAIModelRoutingSnapshot _routingSnapshot;
    private readonly OpenAIEndpointDescriptor _endpoint;
    private readonly OpenAITransportDescriptor _transport;
    private readonly IAgentKernelFactory _kernelFactory;
    private readonly ILogger<AgentChatCompletionProvider> _logger;
    private readonly int _maximumCachedModelClients;
    private readonly object _contextSync = new();
    private readonly Dictionary<string, AgentKernelInstance> _contexts =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TaskCompletionSource<AgentKernelInstance>> _pendingCreations =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public AgentChatCompletionProvider(
        IOpenAIModelCatalog modelCatalog,
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        OpenAITransportDescriptor transport,
        IAgentKernelFactory kernelFactory,
        ILogger<AgentChatCompletionProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(modelCatalog);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(kernelFactory);
        ArgumentNullException.ThrowIfNull(logger);
        var routingSnapshot = OpenAIModelRoutingSnapshot.Capture(options);
        options.ValidateProductionRanges();
        if (modelCatalog is IOpenAIModelRoutingSnapshotSource source &&
            !routingSnapshot.Matches(source.RoutingSnapshot))
        {
            throw new InvalidOperationException(
                "The OpenAI model catalog routing policy does not match the frozen provider routing policy.");
        }
        if (!string.Equals(
                endpoint.EndpointFingerprint,
                kernelFactory.EndpointFingerprint,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The OpenAI kernel factory endpoint identity does not match the frozen process endpoint identity.");
        }
        if (!string.Equals(
                transport.TransportFingerprint,
                kernelFactory.TransportFingerprint,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The OpenAI kernel factory transport identity does not match the frozen process transport identity.");
        }

        _modelCatalog = modelCatalog;
        _routingSnapshot = routingSnapshot;
        _endpoint = endpoint;
        _transport = transport;
        _kernelFactory = kernelFactory;
        _logger = logger;
        _maximumCachedModelClients = options.MaxCachedModelClients;
    }

    internal AgentChatCompletionProvider(
        IOpenAIModelCatalog modelCatalog,
        OpenAIOptions options,
        IAgentKernelFactory kernelFactory,
        ILogger<AgentChatCompletionProvider> logger)
        : this(
            modelCatalog,
            options,
            OpenAIEndpointPolicy.Resolve(options.Endpoint),
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy),
            kernelFactory,
            logger)
    {
    }

    public string EndpointFingerprint => _endpoint.EndpointFingerprint;
    public string TransportFingerprint => _transport.TransportFingerprint;

    OpenAIModelRoutingSnapshot IOpenAIModelRoutingSnapshotSource.RoutingSnapshot => _routingSnapshot;

    public async Task<AgentChatCompletionContext> GetAsync(
        AgentModelRequest request,
        IReadOnlyCollection<string> excludedModelIds,
        CancellationToken cancellationToken)
    {
        // A live catalog owns cancellation reporting, including its original exception.
        // Closed providers must still reject admission before invoking that catalog.
        ThrowIfUnavailable(cancellationToken, checkLiveCancellation: false);
        IReadOnlyList<OpenAIModelRouter.Candidate> route;
        try
        {
            var catalog = await _modelCatalog.GetModelsAsync(cancellationToken);
            ThrowIfUnavailable(cancellationToken);
            route = _routingSnapshot.Route(catalog.Models, request);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (
            !string.IsNullOrWhiteSpace(_routingSnapshot.ModelId) &&
            ex is HttpRequestException or InvalidDataException or JsonException or TaskCanceledException or TimeoutException)
        {
            ThrowIfUnavailable(cancellationToken);
            route =
            [
                new OpenAIModelRouter.Candidate(
                    _routingSnapshot.ModelId.Trim(),
                    "catalog-unavailable-configured-fallback",
                    int.MaxValue,
                    string.Empty)
            ];
            // Dependency exceptions can contain provider-controlled reason phrases, JSON paths,
            // inner exceptions or credentials. Do not publish the raw object to any logging sink.
            var failureKind = ex switch
            {
                HttpRequestException => "http",
                InvalidDataException => "invalid-data",
                JsonException => "invalid-json",
                TaskCanceledException => "provider-canceled",
                TimeoutException => "timeout",
                _ => "unknown"
            };
            var httpStatusCode = ex is HttpRequestException { StatusCode: { } status } &&
                (int)status is >= 100 and <= 599 ? (int?)status : null;
            TryLog(() => _logger.LogWarning(
                "Model discovery failed ({FailureKind}, HTTP {HttpStatusCode}); {Purpose} is using configured fallback model {ModelId}.",
                failureKind,
                httpStatusCode,
                request.Purpose,
                _routingSnapshot.ModelId.Trim()));
        }

        ThrowIfUnavailable(cancellationToken);
        var excluded = excludedModelIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = route.FirstOrDefault(item => !excluded.Contains(item.ModelId));
        if (candidate is null)
        {
            throw new InvalidOperationException(
                $"No untried provider model remains for {request.Purpose}. Attempted: {string.Join(", ", excluded)}.");
        }

        var selected = await GetPinnedAsync(candidate.ModelId, candidate.Reason, cancellationToken);
        ThrowIfUnavailable(cancellationToken);
        TryLog(() => _logger.LogInformation(
            "Agent model route: purpose={Purpose}, responseType={ResponseType}, promptCharacters={PromptCharacters}, model={ModelId}, reason={SelectionReason}, excluded={ExcludedCount}.",
            request.Purpose,
            request.ResponseType,
            request.PromptCharacters,
            selected.ModelId,
            selected.SelectionReason,
            excluded.Count));
        ThrowIfUnavailable(cancellationToken);
        return selected;
    }

    public Task<AgentChatCompletionContext> GetPinnedAsync(
        string modelId,
        string selectionReason,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedModelId = NormalizeBoundedRequired(
            modelId,
            OpenAIOptions.MaximumModelIdCharacters,
            "Pinned model ID",
            nameof(modelId));
        var normalizedSelectionReason = NormalizeBoundedRequired(
            selectionReason,
            OpenAIOptions.MaximumModelSelectionReasonCharacters,
            "Pinned selection reason",
            nameof(selectionReason));
        var cacheKey = $"{_endpoint.EndpointFingerprint}:{normalizedModelId}";

        TaskCompletionSource<AgentKernelInstance> pending;
        var ownsCreation = false;
        lock (_contextSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_contexts.TryGetValue(cacheKey, out var cached))
                return Task.FromResult(cached.Context with { SelectionReason = normalizedSelectionReason });

            if (!_pendingCreations.TryGetValue(cacheKey, out pending!))
            {
                if (_contexts.Count + _pendingCreations.Count >= _maximumCachedModelClients)
                {
                    throw new InvalidOperationException(
                        $"The process-scoped OpenAI model client cache reached its configured " +
                        $"OpenAI:{nameof(OpenAIOptions.MaxCachedModelClients)} limit of {_maximumCachedModelClients}; " +
                        "refusing to create another provider transport. Roll the Worker after reviewing the model routing change.");
                }

                pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingCreations.Add(cacheKey, pending);
                ownsCreation = true;
            }
        }

        // Register this caller's wait before invoking external synchronous code. Shared creation
        // belongs to the provider; cancelling one caller must not cancel another caller's client.
        var result = AwaitCreationAsync(pending.Task, normalizedSelectionReason, cancellationToken);
        if (ownsCreation)
            CreatePending(cacheKey, normalizedModelId, normalizedSelectionReason, pending);
        return result;
    }

    private async Task<AgentChatCompletionContext> AwaitCreationAsync(
        Task<AgentKernelInstance> creation,
        string selectionReason,
        CancellationToken cancellationToken)
    {
        var instance = await creation.WaitAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfUnavailable(cancellationToken);
        return instance.Context with { SelectionReason = selectionReason };
    }

    private void CreatePending(
        string cacheKey,
        string modelId,
        string selectionReason,
        TaskCompletionSource<AgentKernelInstance> pending)
    {
        AgentKernelInstance instance;
        try
        {
            // Never hold the cache lock across a factory callback. Its synchronous API cannot
            // be forcibly cancelled, but it must not block shutdown or unrelated cache access.
            instance = _kernelFactory.Create(modelId, selectionReason);
        }
        catch (Exception ex)
        {
            lock (_contextSync)
            {
                _pendingCreations.Remove(cacheKey);
                RejectCreation(pending, ex);
            }
            return;
        }

        lock (_contextSync)
        {
            if (!_disposed)
            {
                _pendingCreations.Remove(cacheKey);
                _contexts.Add(cacheKey, instance);
                pending.TrySetResult(instance);
                return;
            }
        }

        // Shutdown already rejected the shared completion. This late transport was never
        // published, so the creating path alone owns cleanup, outside the cache lock.
        DisposeTransport(instance);
    }

    public void Dispose()
    {
        AgentKernelInstance[] instances;
        lock (_contextSync)
        {
            if (_disposed)
                return;
            _disposed = true;
            instances = [.. _contexts.Values];
            _contexts.Clear();
            foreach (var pending in _pendingCreations.Values)
                RejectCreation(pending, new ObjectDisposedException(nameof(AgentChatCompletionProvider)));
            _pendingCreations.Clear();
        }

        foreach (var instance in instances)
            DisposeTransport(instance);
    }

    private void ThrowIfUnavailable(CancellationToken cancellationToken, bool checkLiveCancellation = true)
    {
        lock (_contextSync)
        {
            if (checkLiveCancellation || _disposed)
                cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    private static void RejectCreation(TaskCompletionSource<AgentKernelInstance> pending, Exception error)
    {
        pending.TrySetException(error);
        // Every waiter might have cancelled. Observe the provider-owned fault independently
        // while preserving its original exception for any remaining shared waiters.
        _ = pending.Task.Exception;
    }

    private void DisposeTransport(AgentKernelInstance instance)
    {
        try
        {
            instance.TransportLifetime.Dispose();
        }
        catch (Exception)
        {
            // Transport exceptions may contain credentials or provider-controlled exception graphs.
            // Keep the cleanup warning, but never pass the raw exception or inspect its properties.
            TryLog(() => _logger.LogWarning(
                "OpenAI model client transport disposal failed during provider shutdown."));
        }
    }

    private static string NormalizeBoundedRequired(
        string value,
        int maximumCharacters,
        string displayName,
        string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        var normalized = value.Trim();
        if (normalized.Length == 0)
            throw new ArgumentException($"{displayName} is required.", parameterName);
        if (normalized.Length > maximumCharacters)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"{displayName} cannot exceed {maximumCharacters} characters.");
        }
        if (normalized.Any(char.IsControl))
            throw new ArgumentException($"{displayName} cannot contain control characters.", parameterName);
        return normalized;
    }

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // Routing, fallback, and transport cleanup must not depend on diagnostic sink behavior.
            // Caller cancellation is checked outside this diagnostic-only boundary.
        }
    }
}
