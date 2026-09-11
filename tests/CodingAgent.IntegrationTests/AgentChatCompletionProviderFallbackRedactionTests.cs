using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;

namespace CodingAgent.IntegrationTests;

public sealed class AgentChatCompletionProviderFallbackRedactionTests
{
    private const string Marker = "provider-secret-sentinel-655";
    private static readonly AgentModelRequest Request = new(AgentModelPurpose.Coding, 100, "SafeReply");

    [Theory]
    [InlineData("http-reason")]
    [InlineData("json-path")]
    public async Task ActualCatalog_PropagatesProviderControlledEvidence(string shape)
    {
        var options = Options();
        using var handler = new ResponseHandler(shape);
        using var catalog = CreateCatalog(options, handler);
        var error = await Record.ExceptionAsync(() => catalog.GetModelsAsync(CancellationToken.None));

        Assert.NotNull(error);
        Assert.Contains(Marker, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(shape == "http-reason" ? typeof(HttpRequestException) : typeof(JsonException), error.GetType());
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("http-reason", false)]
    [InlineData("http-reason", true)]
    [InlineData("json-path", false)]
    [InlineData("json-path", true)]
    public async Task ActualCatalogFallback_OnlyPublishesSafeDiagnosticFields(string shape, bool sinkThrows)
    {
        var options = Options();
        using var handler = new ResponseHandler(shape);
        using var catalog = CreateCatalog(options, handler);
        var spy = new CatalogSpy(catalog);
        var entries = new ConcurrentQueue<LogEntry>();
        using var logs = CreateLogs(entries, sinkThrows);
        var kernels = new KernelFactory(options);
        using var provider = new AgentChatCompletionProvider(spy, options, kernels,
            logs.CreateLogger<AgentChatCompletionProvider>());

        var result = await GetAsync(provider);
        Assert.Equal("gpt-5.5", result.ModelId);
        Assert.Equal("catalog-unavailable-configured-fallback", result.SelectionReason);
        Assert.Contains(Marker, Assert.IsAssignableFrom<Exception>(spy.Failure).ToString(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, kernels.Calls);
        AssertSafeWarning(Assert.Single(entries, e => e.Level == LogLevel.Warning),
            shape == "http-reason" ? "http" : "invalid-json", shape == "http-reason" ? 503 : null);
        Assert.Single(entries, e => e.Level == LogLevel.Information);
        Assert.Same(result.Kernel, (await provider.GetPinnedAsync("gpt-5.5", "cache-control", CancellationToken.None)).Kernel);
        Assert.Equal(1, kernels.Calls);
    }

    [Theory]
    [InlineData("http", "http")]
    [InlineData("data", "invalid-data")]
    [InlineData("json", "invalid-json")]
    [InlineData("task-canceled", "provider-canceled")]
    [InlineData("timeout", "timeout")]
    public async Task AllowedFailureKinds_DoNotPublishExceptionGraphs(string shape, string kind)
    {
        var inner = new InvalidOperationException(Marker + "-inner");
        Exception failure = shape switch
        {
            "http" => new HttpRequestException(Marker, inner, HttpStatusCode.ServiceUnavailable),
            "data" => new InvalidDataException(Marker, inner),
            "json" => new JsonException(Marker, inner),
            "task-canceled" => new TaskCanceledException(Marker, inner),
            "timeout" => new TimeoutException(Marker, inner),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        failure.Data[Marker + "-key"] = Marker + "-value";
        failure.HelpLink = "https://provider.example/" + Marker;
        var options = Options();
        var entries = new ConcurrentQueue<LogEntry>();
        using var logs = CreateLogs(entries);
        using var provider = new AgentChatCompletionProvider(new FailedCatalog(failure), options, new KernelFactory(options),
            logs.CreateLogger<AgentChatCompletionProvider>());

        Assert.Equal("gpt-5.5", (await GetAsync(provider)).ModelId);
        AssertSafeWarning(Assert.Single(entries, e => e.Level == LogLevel.Warning), kind, shape == "http" ? 503 : null);
        Assert.Same(inner, failure.InnerException);
        Assert.Equal(Marker + "-value", failure.Data[Marker + "-key"]);
    }

    [Theory]
    [InlineData("http-reason")]
    [InlineData("json-path")]
    public async Task ActualCatalogWithoutConfiguredFallback_PreservesFailureWithoutWarning(string shape)
    {
        var options = Options();
        options.ModelId = string.Empty;
        using var handler = new ResponseHandler(shape);
        using var catalog = CreateCatalog(options, handler);
        var spy = new CatalogSpy(catalog);
        var entries = new ConcurrentQueue<LogEntry>();
        using var logs = CreateLogs(entries);
        var kernels = new KernelFactory(options);
        using var provider = new AgentChatCompletionProvider(spy, options, kernels,
            logs.CreateLogger<AgentChatCompletionProvider>());

        var error = await Record.ExceptionAsync(() => GetAsync(provider));
        Assert.NotNull(error);
        Assert.Same(spy.Failure, error);
        Assert.Contains(Marker, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(entries);
        Assert.Equal(0, kernels.Calls);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(99, null)]
    [InlineData(100, 100)]
    [InlineData(599, 599)]
    [InlineData(600, null)]
    [InlineData(-1, null)]
    public async Task HttpStatus_DiagnosticIsBoundedNumericMetadata(int status, int? expected)
    {
        var options = Options();
        var entries = new ConcurrentQueue<LogEntry>();
        using var logs = CreateLogs(entries);
        var failure = new HttpRequestException(Marker, null, (HttpStatusCode)status);
        using var provider = new AgentChatCompletionProvider(new FailedCatalog(failure), options, new KernelFactory(options),
            logs.CreateLogger<AgentChatCompletionProvider>());

        Assert.Equal("gpt-5.5", (await GetAsync(provider)).ModelId);
        AssertSafeWarning(Assert.Single(entries, e => e.Level == LogLevel.Warning), "http", expected);
    }

    [Fact]
    public async Task FailureClassification_DoesNotRenderOrReadExceptionMessages()
    {
        var failure = new UnrenderableHttpException();
        var options = Options();
        var entries = new ConcurrentQueue<LogEntry>();
        using var logs = LoggerFactory.Create(builder => builder.AddProvider(new Sink(entry =>
        {
            entries.Enqueue(entry);
            _ = entry.Error?.ToString();
        })));
        using var provider = new AgentChatCompletionProvider(new FailedCatalog(failure), options, new KernelFactory(options),
            logs.CreateLogger<AgentChatCompletionProvider>());

        Assert.Equal("gpt-5.5", (await GetAsync(provider)).ModelId);
        Assert.Equal(0, failure.Reads);
        AssertSafeWarning(Assert.Single(entries, e => e.Level == LogLevel.Warning), "http", null);
    }

    private static OpenAIOptions Options() => new()
    {
        ApiKey = "synthetic-api-key-not-a-real-credential",
        Endpoint = "https://provider.example/v1",
        ModelId = "gpt-5.5"
    };

    private static OpenAIModelCatalogService CreateCatalog(OpenAIOptions options, HttpMessageHandler handler) =>
        new(options, handler, NullLogger<OpenAIModelCatalogService>.Instance);

    private static Task<AgentChatCompletionContext> GetAsync(AgentChatCompletionProvider provider) =>
        provider.GetAsync(Request, [], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

    private static ILoggerFactory CreateLogs(ConcurrentQueue<LogEntry> entries, bool throws = false) =>
        LoggerFactory.Create(builder => builder.AddProvider(new Sink(entry =>
        {
            entries.Enqueue(entry);
            if (throws) throw new IOException("synthetic sink failure");
        })));

    private static void AssertSafeWarning(LogEntry entry, string kind, int? status)
    {
        Assert.Null(entry.Error);
        Assert.Equal(kind, entry.Fields["FailureKind"]);
        Assert.Equal(status, entry.Fields["HttpStatusCode"]);
        Assert.Equal(Request.Purpose, entry.Fields["Purpose"]);
        Assert.Equal("gpt-5.5", entry.Fields["ModelId"]);
        Assert.Equal(new[] { "FailureKind", "HttpStatusCode", "ModelId", "Purpose", "{OriginalFormat}" },
            entry.Fields.Keys.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Marker, entry.Text, StringComparison.Ordinal);
        Assert.All(entry.Fields.Values, value =>
        {
            Assert.True(value is null or string or int or AgentModelPurpose);
            Assert.DoesNotContain(Marker, value?.ToString() ?? string.Empty, StringComparison.Ordinal);
        });
    }

    private sealed record LogEntry(LogLevel Level, Exception? Error, string Text, Dictionary<string, object?> Fields);

    private sealed class Sink(Action<LogEntry> callback) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(callback);
        public void Dispose() { }
    }

    private sealed class Logger(Action<LogEntry> callback) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var fields = ((IEnumerable<KeyValuePair<string, object?>>)(object)state!).ToDictionary(p => p.Key, p => p.Value);
            callback(new(logLevel, exception, formatter(state, exception), fields));
        }
    }

    private sealed class ResponseHandler(string shape) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal("https://provider.example/v1/models", request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return Task.FromResult(shape == "http-reason"
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { ReasonPhrase = Marker }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[],\"" + Marker + "\":[}", Encoding.UTF8, "application/json")
                });
        }
    }

    private sealed class CatalogSpy(IOpenAIModelCatalog inner) : IOpenAIModelCatalog
    {
        public Exception? Failure { get; private set; }
        public async Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken)
        {
            try { return await inner.GetModelsAsync(cancellationToken); }
            catch (Exception error) { Failure = error; throw; }
        }
    }

    private sealed class FailedCatalog(Exception failure) : IOpenAIModelCatalog
    {
        public Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken) => Task.FromException<OpenAIModelCatalog>(failure);
    }

    private sealed class KernelFactory(OpenAIOptions options) : IAgentKernelFactory
    {
        public int Calls { get; private set; }
        public string EndpointFingerprint => OpenAIEndpointPolicy.Resolve(options.Endpoint).EndpointFingerprint;
        public string TransportFingerprint => OpenAITransportPolicy.Resolve(null, false).TransportFingerprint;
        public AgentKernelInstance Create(string modelId, string selectionReason)
        {
            Calls++;
            return new(new(modelId, selectionReason, Kernel.CreateBuilder().Build(), null!), new Lifetime());
        }
    }

    private sealed class Lifetime : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class UnrenderableHttpException : HttpRequestException
    {
        public int Reads { get; private set; }
        public override string Message { get { Reads++; throw new InvalidOperationException("must not read"); } }
        public override string ToString() { Reads++; throw new InvalidOperationException("must not render"); }
    }
}
