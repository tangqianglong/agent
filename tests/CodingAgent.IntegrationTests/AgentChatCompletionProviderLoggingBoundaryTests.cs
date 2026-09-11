using System.Collections.Concurrent;
using System.Net;
using System.Security;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;

namespace CodingAgent.IntegrationTests;

public sealed class AgentChatCompletionProviderLoggingBoundaryTests
{
    private static readonly AgentModelRequest Request = new(AgentModelPurpose.Coding, 100, "LoggingBoundaryReply");

    [Fact]
    public void ActualLoggerFactory_PropagatesSinkFailure()
    {
        var failure = new IOException("synthetic sink unavailable");
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(new CallbackProvider(_ => throw failure)));
        var logger = factory.CreateLogger<AgentChatCompletionProvider>();
        var error = Assert.Throws<AggregateException>(() => logger.LogInformation("logging boundary control"));
        Assert.Same(failure, Assert.Single(error.InnerExceptions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RouteAndCacheReuse_StayAvailableWhenFactoryLoggerFails(bool fallback)
    {
        var entries = new ConcurrentQueue<LogEntry>();
        using var logFactory = FailingLogFactory(entries);
        var options = Options();
        var catalog = new Catalog(fallback ? new HttpRequestException("catalog offline") : null);
        var kernels = new RecordingFactory(options);
        using var provider = Create(catalog, options, kernels, logFactory.CreateLogger<AgentChatCompletionProvider>());

        var first = await GetAsync(provider);
        var second = await GetAsync(provider);

        Assert.Equal(fallback ? "gpt-5.5" : "gpt-5.6", first.ModelId);
        Assert.Same(first.Kernel, second.Kernel);
        Assert.Equal(1, kernels.Calls);
        Assert.Equal(2, catalog.Calls);
        Assert.Equal(2, entries.Count(entry => entry.Level == LogLevel.Information));
        Assert.Equal(fallback ? 2 : 0, entries.Count(entry => entry.Level == LogLevel.Warning));
        Assert.All(entries.Where(entry => entry.Level == LogLevel.Information), entry =>
        {
            Assert.Equal(first.ModelId, entry.Fields["ModelId"]);
            Assert.Equal(Request.Purpose, entry.Fields["Purpose"]);
            Assert.Equal(Request.PromptCharacters, entry.Fields["PromptCharacters"]);
            Assert.Equal(Request.ResponseType, entry.Fields["ResponseType"]);
            Assert.Equal(first.SelectionReason, entry.Fields["SelectionReason"]);
            Assert.DoesNotContain(options.ApiKey, entry.Text, StringComparison.Ordinal);
        });
        if (fallback)
        {
            Assert.Equal("catalog-unavailable-configured-fallback", first.SelectionReason);
            Assert.All(entries.Where(entry => entry.Level == LogLevel.Warning), entry =>
            {
                Assert.Null(entry.Error);
                Assert.Equal("http", entry.Fields["FailureKind"]);
            });
        }
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("timeout")]
    [InlineData("cancellation")]
    public async Task DiagnosticExceptionShape_DoesNotBecomeProviderFailure(string shape)
    {
        var options = Options();
        var kernels = new RecordingFactory(options);
        var catalog = new Catalog();
        var logger = new CallbackLogger(_ => throw DiagnosticFailure(shape));
        using var provider = Create(catalog, options, kernels, logger);
        var result = await GetAsync(provider);
        Assert.Equal("gpt-5.6", result.ModelId);
        Assert.Equal(1, catalog.Calls);
        Assert.Equal(1, kernels.Calls);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("data")]
    [InlineData("json")]
    [InlineData("task-canceled")]
    [InlineData("timeout")]
    public async Task AllowedCatalogFailures_StillFallbackWhenWarningSinkFails(string kind)
    {
        var original = CatalogFailure(kind);
        var warnings = new ConcurrentQueue<LogEntry>();
        var options = Options();
        var kernels = new RecordingFactory(options);
        var logger = new CallbackLogger(entry =>
        {
            if (entry.Level != LogLevel.Warning) return;
            warnings.Enqueue(entry);
            throw new IOException("synthetic warning sink failure");
        });
        using var provider = Create(new Catalog(original), options, kernels, logger);
        var result = await GetAsync(provider);
        Assert.Equal("gpt-5.5", result.ModelId);
        Assert.Equal("catalog-unavailable-configured-fallback", result.SelectionReason);
        var warning = Assert.Single(warnings);
        Assert.Null(warning.Error);
        Assert.Equal(kind switch
        {
            "http" => "http",
            "data" => "invalid-data",
            "json" => "invalid-json",
            "task-canceled" => "provider-canceled",
            "timeout" => "timeout",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        }, warning.Fields["FailureKind"]);
        Assert.Equal(1, kernels.Calls);
    }

    [Theory]
    [InlineData("integrity")]
    [InlineData("security")]
    [InlineData("disposed")]
    public async Task NonFallbackCatalogFailures_RemainAuthoritative(string kind)
    {
        Exception original = kind switch
        {
            "integrity" => new InvalidOperationException("catalog integrity denial"),
            "security" => new SecurityException("catalog security denial"),
            "disposed" => new ObjectDisposedException("catalog"),
            _ => throw new InvalidOperationException("Unknown case.")
        };
        var options = Options();
        var kernels = new RecordingFactory(options);
        using var provider = Create(new Catalog(original), options, kernels, AlwaysFailingLogger());
        Assert.Same(original, await Record.ExceptionAsync(() => GetAsync(provider)));
        Assert.Equal(0, kernels.Calls);
    }

    [Fact]
    public async Task MissingConfiguredFallback_RemainsFailClosed()
    {
        var options = Options();
        options.ModelId = string.Empty;
        var original = new HttpRequestException("catalog offline without fallback");
        var kernels = new RecordingFactory(options);
        using var provider = Create(new Catalog(original), options, kernels, AlwaysFailingLogger());
        Assert.Same(original, await Record.ExceptionAsync(() => GetAsync(provider)));
        Assert.Equal(0, kernels.Calls);
    }

    [Fact]
    public async Task ExcludedCandidates_RemainFailClosed()
    {
        var options = Options();
        var kernels = new RecordingFactory(options);
        using var provider = Create(new Catalog(), options, kernels, AlwaysFailingLogger());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAsync(Request,
            ["gpt-5.5", "gpt-5.6"], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("No untried provider model remains", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, kernels.Calls);
    }

    [Fact]
    public async Task KernelFactoryFailure_RemainsAuthoritative()
    {
        var original = new IOException("synthetic kernel construction failure");
        var options = Options();
        var kernels = new RecordingFactory(options) { Failure = original };
        using var provider = Create(new Catalog(), options, kernels, AlwaysFailingLogger());
        Assert.Same(original, await Record.ExceptionAsync(() => GetAsync(provider)));
        Assert.Equal(1, kernels.Calls);
        Assert.Empty(kernels.Lifetimes);
    }

    [Fact]
    public async Task CacheCapacityRejection_RemainsFailClosed()
    {
        var options = Options();
        options.MaxCachedModelClients = 1;
        var kernels = new RecordingFactory(options);
        using var provider = Create(new Catalog(), options, kernels, AlwaysFailingLogger());
        var pinned = await provider.GetPinnedAsync("gpt-5.5", "test-pin", CancellationToken.None);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GetAsync(provider));
        Assert.Contains("MaxCachedModelClients", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, kernels.Calls);
        Assert.Same(pinned.Kernel, (await provider.GetPinnedAsync("gpt-5.5", "reuse", CancellationToken.None)).Kernel);
    }

    [Fact]
    public async Task CallerCancellationFromCatalog_PreservesOriginalToken()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var original = new OperationCanceledException(caller.Token);
        var options = Options();
        var kernels = new RecordingFactory(options);
        using var provider = Create(new Catalog(original), options, kernels, AlwaysFailingLogger());
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetAsync(provider, caller.Token));
        Assert.Same(original, error);
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(0, kernels.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CancellationDuringLogging_PreservesCallerToken(bool warning, bool throwsForeignCancellation)
    {
        using var caller = new CancellationTokenSource();
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        var options = Options();
        var kernels = new RecordingFactory(options);
        var logger = new CallbackLogger(entry =>
        {
            if (entry.Level != (warning ? LogLevel.Warning : LogLevel.Information)) return;
            caller.Cancel();
            if (throwsForeignCancellation) throw new OperationCanceledException(foreign.Token);
        });
        using var provider = Create(new Catalog(warning ? new HttpRequestException("catalog offline") : null),
            options, kernels, logger);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetAsync(provider, caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(warning ? 0 : 1, kernels.Calls);
    }

    [Fact]
    public async Task ConcurrentRoutes_ReuseTransportDespiteSinkFailure()
    {
        var options = Options();
        var kernels = new RecordingFactory(options);
        using var provider = Create(new Catalog(), options, kernels, AlwaysFailingLogger());
        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => GetAsync(provider)))).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(results, result => Assert.Equal("gpt-5.6", result.ModelId));
        Assert.All(results, result => Assert.Same(results[0].Kernel, result.Kernel));
        Assert.Equal(1, kernels.Calls);
    }

    [Fact]
    public async Task Disposal_StillAttemptsAllTransportsWhenSinkAndTransportThrow()
    {
        var options = Options();
        var kernels = new RecordingFactory(options) { ThrowOnDispose = true };
        var warnings = 0;
        var logger = new CallbackLogger(entry =>
        {
            if (entry.Level == LogLevel.Warning) Interlocked.Increment(ref warnings);
            throw new IOException("synthetic disposal sink failure");
        });
        using var provider = Create(new Catalog(), options, kernels, logger);
        await provider.GetPinnedAsync("gpt-5.5", "first", CancellationToken.None);
        await provider.GetPinnedAsync("gpt-5.6", "second", CancellationToken.None);
        provider.Dispose();
        provider.Dispose();
        Assert.Equal(2, warnings);
        Assert.Equal(2, kernels.Lifetimes.Count);
        Assert.All(kernels.Lifetimes, lifetime => Assert.Equal(1, lifetime.DisposeCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SemanticKernelCompletion_SinkFaultDoesNotPreventDispatch(bool fallback)
    {
        var entries = new ConcurrentQueue<LogEntry>();
        using var logFactory = FailingLogFactory(entries);
        var options = Options();
        options.JsonRetryCount = 2;
        options.RetryBaseDelayMilliseconds = 0;
        var catalog = new Catalog(fallback ? new HttpRequestException("catalog offline") : null);
        var handlers = new ConcurrentQueue<CompletionHandler>();
        var factory = new AgentKernelFactory(options, NullLogger<OpenAICompatibilityHandler>.Instance, () =>
        {
            var handler = new CompletionHandler();
            handlers.Enqueue(handler);
            return handler;
        });
        using var provider = Create(catalog, options, factory, logFactory.CreateLogger<AgentChatCompletionProvider>());
        var budget = new AgentExecutionBudget();
        using var run = budget.BeginRun(Guid.NewGuid(), 2);
        var client = new SemanticKernelJsonClient(provider, options, new AgentOptions(), budget,
            NullLogger<SemanticKernelJsonClient>.Instance);

        var reply = await client.CompleteAsync<Reply>(AgentModelPurpose.Coding, "Return JSON", "hello",
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("ok", reply.Value);
        Assert.Equal(1, catalog.Calls);
        Assert.Equal(1, budget.GetCurrent()!.ConsumedLlmCalls);
        var handler = Assert.Single(handlers);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(fallback ? "gpt-5.5" : "gpt-5.6", handler.Model);
        provider.Dispose();
        Assert.Equal(1, handler.DisposeCount);
        // Real SemanticKernel/OpenAI adapter with an in-memory handler; no live
        // provider, remote completion, or durable-journal acceptance is claimed.
    }

    private static Task<AgentChatCompletionContext> GetAsync(AgentChatCompletionProvider provider,
        CancellationToken token = default) => provider.GetAsync(Request, [], token).WaitAsync(TimeSpan.FromSeconds(5));

    private static OpenAIOptions Options() => new()
    {
        Endpoint = "https://provider.example/v1", ApiKey = "synthetic-logging-boundary-key", ModelId = "gpt-5.5"
    };

    private static AgentChatCompletionProvider Create(IOpenAIModelCatalog catalog, OpenAIOptions options,
        IAgentKernelFactory factory, ILogger<AgentChatCompletionProvider> logger) => new(catalog, options, factory, logger);

    private static CallbackLogger AlwaysFailingLogger() => new(_ => throw new IOException("synthetic sink failure"));

    private static ILoggerFactory FailingLogFactory(ConcurrentQueue<LogEntry> healthyEntries) =>
        LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace)
            .AddProvider(new CallbackProvider(_ => throw new IOException("synthetic sink failure")))
            .AddProvider(new CallbackProvider(healthyEntries.Enqueue)));

    private static Exception DiagnosticFailure(string shape) => shape switch
    {
        "transport" => new HttpRequestException("logger, not provider transport"),
        "timeout" => new TimeoutException("logger, not provider deadline"),
        "cancellation" => new OperationCanceledException(new CancellationToken(true)),
        _ => throw new InvalidOperationException("Unknown test shape.")
    };

    private static Exception CatalogFailure(string kind) => kind switch
    {
        "http" => new HttpRequestException("catalog offline"),
        "data" => new InvalidDataException("catalog data rejected"),
        "json" => new JsonException("catalog JSON rejected"),
        "task-canceled" => new TaskCanceledException("catalog internal timeout, caller not canceled"),
        "timeout" => new TimeoutException("catalog hard deadline"),
        _ => throw new InvalidOperationException("Unknown test failure.")
    };

    private sealed record LogEntry(LogLevel Level, Exception? Error, string Text,
        IReadOnlyDictionary<string, object?> Fields);

    private sealed class CallbackLogger(Action<LogEntry> callback) : ILogger<AgentChatCompletionProvider>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var fields = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>();
            callback(new(logLevel, exception, formatter(state, exception), fields));
        }
    }

    private sealed class CallbackProvider(Action<LogEntry> callback) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CallbackLogger(callback);
        public void Dispose() { }
    }

    private sealed class Catalog(Exception? failure = null) : IOpenAIModelCatalog
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Exception? Failure => failure;
        public Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return failure is not null ? Task.FromException<OpenAIModelCatalog>(failure)
                : Task.FromResult(new OpenAIModelCatalog("https://provider.example/v1", "gpt-5.5", true,
                    "gpt-5.6", true, "test-catalog", ["gpt-5.5", "gpt-5.6"], DateTimeOffset.UtcNow));
        }
    }

    private sealed class RecordingFactory(OpenAIOptions options) : IAgentKernelFactory
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Exception? Failure { get; init; }
        public bool ThrowOnDispose { get; init; }
        public ConcurrentQueue<Lifetime> Lifetimes { get; } = new();
        public string EndpointFingerprint => OpenAIEndpointPolicy.Resolve(options.Endpoint).EndpointFingerprint;
        public string TransportFingerprint => OpenAITransportPolicy.Resolve(null, false).TransportFingerprint;
        public AgentKernelInstance Create(string modelId, string selectionReason)
        {
            Interlocked.Increment(ref _calls);
            if (Failure is not null) throw Failure;
            var lifetime = new Lifetime(ThrowOnDispose);
            Lifetimes.Enqueue(lifetime);
            return new(new(modelId, selectionReason, Kernel.CreateBuilder().Build(), null!), lifetime);
        }
    }

    private sealed class Lifetime(bool throws) : IDisposable
    {
        private int _disposed;
        public int DisposeCount => Volatile.Read(ref _disposed);
        public void Dispose()
        {
            Interlocked.Increment(ref _disposed);
            if (throws) throw new IOException("synthetic transport disposal failure");
        }
    }

    private sealed record Reply(string Value);

    private sealed class CompletionHandler : HttpMessageHandler
    {
        private int _calls;
        private int _disposed;
        public int Calls => Volatile.Read(ref _calls);
        public int DisposeCount => Volatile.Read(ref _disposed);
        public string? Model { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Model = document.RootElement.GetProperty("model").GetString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    id = "chatcmpl-boundary", @object = "chat.completion", created = 0, model = Model,
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = "{\"value\":\"ok\"}" }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 }
                }), Encoding.UTF8, "application/json")
            };
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Interlocked.Increment(ref _disposed);
            base.Dispose(disposing);
        }
    }
}
