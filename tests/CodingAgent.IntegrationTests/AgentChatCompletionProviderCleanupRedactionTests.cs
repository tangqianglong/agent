using System.Collections.Concurrent;
using System.Net;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class AgentChatCompletionProviderCleanupRedactionTests
{
    private const string Marker = "synthetic-cleanup-secret-755";
    private const string Warning = "OpenAI model client transport disposal failed during provider shutdown.";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoggerFactoryControl_ReceivesRawExceptionEvenWhenItsSinkThrows(bool sinkThrows)
    {
        var entries = new ConcurrentQueue<Entry>();
        using var logs = CreateLogs(entries, sinkThrows);
        var failure = CreateFailure("graph")!;
        var error = Record.Exception(() => logs.CreateLogger<AgentChatCompletionProvider>()
            .LogWarning(failure, Warning));
        Assert.Same(failure, Assert.Single(entries).Exception);
        Assert.Contains(Marker, failure.ToString(), StringComparison.Ordinal);
        if (sinkThrows) Assert.IsType<AggregateException>(error);
        else Assert.Null(error);
    }

    [Theory]
    [InlineData(false, "none", false)]
    [InlineData(false, "none", true)]
    [InlineData(true, "none", false)]
    [InlineData(true, "none", true)]
    [InlineData(false, "graph", false)]
    [InlineData(false, "graph", true)]
    [InlineData(true, "graph", false)]
    [InlineData(true, "graph", true)]
    [InlineData(false, "opaque", false)]
    [InlineData(false, "opaque", true)]
    [InlineData(true, "opaque", false)]
    [InlineData(true, "opaque", true)]
    public async Task ActualTransportCleanup_EmitsOnlyFixedWarningAndRetainsLifetimeOwnership(
        bool lateCreation, string failureShape, bool sinkThrows)
    {
        var entries = new ConcurrentQueue<Entry>();
        using var logs = CreateLogs(entries, sinkThrows);
        var options = new OpenAIOptions
        {
            ApiKey = Marker,
            Endpoint = "https://provider.example/v1",
            ModelId = "model-a",
            MaxCachedModelClients = 2
        };
        var handlers = new ConcurrentQueue<CleanupHandler>();
        var inner = new AgentKernelFactory(options, NullLogger<OpenAICompatibilityHandler>.Instance, () =>
        {
            var handler = new CleanupHandler(CreateFailure(failureShape));
            handlers.Enqueue(handler);
            return handler;
        });
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new GatedFactory(inner, lateCreation, entered, gate);
        using var provider = new AgentChatCompletionProvider(new UnexpectedCatalog(), options, factory,
            logs.CreateLogger<AgentChatCompletionProvider>());
        var first = await provider.GetPinnedAsync("model-a", "first", CancellationToken.None);
        Assert.NotNull(first.ChatCompletionService);
        Assert.Same(first.Kernel, (await provider.GetPinnedAsync("MODEL-A", "reuse", CancellationToken.None)).Kernel);
        Task<AgentChatCompletionContext>? creating = null;
        Task<AgentChatCompletionContext>? joined = null;
        try
        {
            if (lateCreation)
            {
                creating = Task.Factory.StartNew(
                    () => provider.GetPinnedAsync("model-b", "late", CancellationToken.None),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
                await entered.Task.WaitAsync(Limit);
                joined = provider.GetPinnedAsync("MODEL-B", "join", CancellationToken.None);
                Assert.False(joined.IsCompleted);
                Assert.Equal(2, handlers.Count);
                Assert.All(handlers, handler => Assert.Equal(0, handler.DisposeCount));
            }
            else
            {
                var second = await provider.GetPinnedAsync("model-b", "second", CancellationToken.None);
                Assert.NotSame(first.Kernel, second.Kernel);
                Assert.NotNull(second.ChatCompletionService);
            }

            Assert.Null(Record.Exception(provider.Dispose));
            Assert.Null(Record.Exception(provider.Dispose));
            Assert.Throws<ObjectDisposedException>(() => { _ = provider.GetPinnedAsync("model-a", "closed", CancellationToken.None); });
            if (lateCreation)
            {
                Assert.IsType<ObjectDisposedException>(await Record.ExceptionAsync(() => joined!.WaitAsync(Limit)));
                Assert.Equal(1, handlers.ElementAt(0).DisposeCount);
                Assert.Equal(0, handlers.ElementAt(1).DisposeCount);
                Assert.False(creating!.IsCompleted);
                gate.Set();
                Assert.IsType<ObjectDisposedException>(await Record.ExceptionAsync(() => creating.WaitAsync(Limit)));
            }

            Assert.Equal(2, factory.Calls);
            Assert.Equal(2, handlers.Count);
            Assert.All(handlers, handler =>
            {
                Assert.Equal(1, handler.DisposeCount);
                Assert.Equal(0, handler.SendCount);
                if (handler.Failure is OpaqueFailure opaque) Assert.Equal(0, opaque.Reads);
                if (failureShape == "graph")
                {
                    Assert.Equal(Marker + "-value", handler.Failure!.Data[Marker + "-key"]);
                    Assert.Equal(Marker + "-inner", handler.Failure.InnerException!.Message);
                }
            });
            var captured = entries.ToArray();
            Assert.Equal(failureShape == "none" ? 0 : 2, captured.Length);
            foreach (var entry in captured)
            {
                Assert.Equal(typeof(AgentChatCompletionProvider).FullName, entry.Category);
                Assert.Equal(LogLevel.Warning, entry.Level);
                Assert.Equal(0, entry.EventId.Id);
                Assert.Null(entry.EventId.Name);
                Assert.Null(entry.Exception);
                Assert.Equal(Warning, entry.Message);
                var field = Assert.Single(entry.Fields);
                Assert.Equal("{OriginalFormat}", field.Key);
                Assert.Equal(Warning, Assert.IsType<string>(field.Value));
                Assert.DoesNotContain(Marker, entry.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            gate.Set();
            if (creating is not null) await Record.ExceptionAsync(() => creating.WaitAsync(Limit));
            if (joined is not null) await Record.ExceptionAsync(() => joined.WaitAsync(Limit));
            provider.Dispose();
        }
    }

    private static Exception? CreateFailure(string shape)
    {
        if (shape == "none") return null;
        if (shape == "opaque") return new OpaqueFailure();
        var failure = new HttpRequestException(Marker + "-message",
            new InvalidOperationException(Marker + "-inner"), HttpStatusCode.ServiceUnavailable)
        {
            HelpLink = "https://provider.example/" + Marker,
            Source = Marker + "-source"
        };
        failure.Data[Marker + "-key"] = Marker + "-value";
        return failure;
    }

    private static ILoggerFactory CreateLogs(ConcurrentQueue<Entry> entries, bool sinkThrows) =>
        LoggerFactory.Create(builder => builder.ClearProviders().SetMinimumLevel(LogLevel.Trace)
            .AddProvider(new CaptureProvider(entries, sinkThrows)));

    private sealed record Entry(string Category, LogLevel Level, EventId EventId, Exception? Exception,
        string Message, KeyValuePair<string, object?>[] Fields);

    private sealed class CaptureProvider(ConcurrentQueue<Entry> entries, bool sinkThrows) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, entries, sinkThrows);
        public void Dispose() { }
    }

    private sealed class CaptureLogger(string category, ConcurrentQueue<Entry> entries, bool sinkThrows) : ILogger
    {
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var fields = ((IEnumerable<KeyValuePair<string, object?>>)(object)state!).ToArray();
            entries.Enqueue(new(category, logLevel, eventId, exception, formatter(state, exception), fields));
            if (sinkThrows) throw new InvalidOperationException("synthetic sink failure");
        }
    }

    private sealed class CleanupHandler(Exception? failure) : HttpMessageHandler
    {
        private int _disposeCount;
        private int _sendCount;
        public Exception? Failure => failure;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public int SendCount => Volatile.Read(ref _sendCount);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCount);
            throw new InvalidOperationException("This fixture must not send network requests.");
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            Interlocked.Increment(ref _disposeCount);
            if (failure is not null) throw failure;
        }
    }

    private sealed class GatedFactory(IAgentKernelFactory inner, bool block,
        TaskCompletionSource entered, ManualResetEventSlim gate) : IAgentKernelFactory
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string EndpointFingerprint => inner.EndpointFingerprint;
        public string TransportFingerprint => inner.TransportFingerprint;
        public AgentKernelInstance Create(string modelId, string selectionReason)
        {
            Interlocked.Increment(ref _calls);
            var instance = inner.Create(modelId, selectionReason);
            if (block && modelId == "model-b")
            {
                entered.TrySetResult();
                if (!gate.Wait(Limit))
                {
                    try { instance.TransportLifetime.Dispose(); } catch { }
                    throw new TimeoutException("Fixture creation gate was not released.");
                }
            }
            return instance;
        }
    }

    private sealed class UnexpectedCatalog : IOpenAIModelCatalog
    {
        public Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Pinned client creation must not query the catalog.");
    }

    private sealed class OpaqueFailure : Exception
    {
        public int Reads { get; private set; }
        public override string Message { get { Reads++; throw new InvalidOperationException("Do not inspect exception messages."); } }
        public override string ToString() { Reads++; throw new InvalidOperationException("Do not render exception graphs."); }
    }
}
