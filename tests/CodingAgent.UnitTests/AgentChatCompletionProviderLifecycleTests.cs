using System.Collections.Concurrent;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel;

namespace CodingAgent.UnitTests;

public sealed class AgentChatCompletionProviderLifecycleTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProgressLimit = TimeSpan.FromSeconds(3);
    private static readonly AgentModelRequest Request = new(AgentModelPurpose.Coding, 100, "LifecycleReply");

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClosedOrCancelledRoute_DoesNotCallCatalog(bool cancelled, bool fallback)
    {
        using var token = new CancellationTokenSource();
        var catalog = new Catalog(fallback ? new HttpRequestException("synthetic catalog failure") : null);
        var factory = new Factory();
        using var provider = Create(factory, catalog: catalog);
        provider.Dispose();
        if (cancelled) token.Cancel();
        var error = await Error(provider.GetAsync(Request, [], token.Token));
        if (cancelled) Assert.Equal(token.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else Assert.IsType<ObjectDisposedException>(error);
        Assert.Equal(0, catalog.Calls);
        Assert.Equal(0, factory.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CatalogFinishesAfterClose_DoesNotLogFallbackOrCreateTransport(bool cancelled, bool fallback)
    {
        var entered = Signal();
        var release = Signal();
        var catalog = new Catalog(fallback ? new HttpRequestException("synthetic catalog failure") : null)
        {
            Before = async () => { entered.SetResult(); await release.Task.WaitAsync(Limit); }
        };
        var logger = new CallbackLogger();
        var factory = new Factory();
        using var token = new CancellationTokenSource();
        using var provider = Create(factory, catalog: catalog, logger: logger);
        var attempt = provider.GetAsync(Request, [], token.Token);
        try
        {
            await entered.Task.WaitAsync(Limit);
            provider.Dispose();
            if (cancelled) token.Cancel();
        }
        finally { release.TrySetResult(); }
        var error = await Error(attempt);
        if (cancelled) Assert.Equal(token.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else Assert.IsType<ObjectDisposedException>(error);
        Assert.Equal(0, factory.Calls);
        Assert.Equal(0, logger.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReentrantFactoryClose_DiscardsLateTransportExactlyOnce(bool cleanupThrows)
    {
        var logger = new CallbackLogger { Callback = _ => throw new IOException("synthetic sink failure") };
        var factory = new Factory { CleanupThrows = cleanupThrows };
        using var provider = Create(factory, logger: logger);
        factory.Before = _ => provider.Dispose();
        var error = await Error(Invoke(provider, "model-a"));
        provider.Dispose();
        Assert.IsType<ObjectDisposedException>(error);
        Assert.Equal(1, factory.Calls);
        Assert.Equal(1, Assert.Single(factory.Lifetimes).DisposeCount);
        Assert.Equal(cleanupThrows ? 1 : 0, logger.Calls);
        Assert.IsType<ObjectDisposedException>(await Record.ExceptionAsync(() => Invoke(provider, "model-b")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringConstruction_RejectsCallerWithoutDuplicatingSharedTransport(bool warmed)
    {
        using var token = new CancellationTokenSource();
        var factory = new Factory();
        using var provider = Create(factory);
        if (warmed) await Invoke(provider, "seed");
        factory.Before = _ => token.Cancel();
        var error = await Error(Invoke(provider, "model-a", token.Token));
        Assert.Equal(token.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        factory.Before = null;
        var recovered = await Invoke(provider, "model-a");
        Assert.Equal("model-a", recovered.ModelId);
        Assert.Equal(warmed ? 2 : 1, factory.Calls);
        provider.Dispose();
        Assert.All(factory.Lifetimes, lifetime => Assert.Equal(1, lifetime.DisposeCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedFactory_DoesNotHoldShutdownAndLateCleanupCannotChangeRejection(bool cleanupThrows)
    {
        using var gate = new FactoryGate();
        var factory = new Factory { Before = _ => gate.Wait(), CleanupThrows = cleanupThrows };
        var logger = new CallbackLogger { Callback = _ => throw new IOException("synthetic sink failure") };
        using var provider = Create(factory, logger: logger);
        var owner = Start(() => Invoke(provider, "model-a"));
        Task? dispose = null;
        bool closedBeforeRelease = false;
        Exception? ownerError;
        try
        {
            await gate.Entered.Task.WaitAsync(Limit);
            dispose = Task.Run(provider.Dispose);
            closedBeforeRelease = await Completes(dispose);
        }
        finally
        {
            gate.Release.Set();
            ownerError = await Error(owner);
            if (dispose is not null) await dispose.WaitAsync(Limit);
        }
        provider.Dispose();
        Assert.True(closedBeforeRelease, "Provider shutdown waited for an unrelated synchronous factory callback.");
        Assert.IsType<ObjectDisposedException>(ownerError);
        Assert.Equal(1, Assert.Single(factory.Lifetimes).DisposeCount);
        Assert.Equal(cleanupThrows ? 1 : 0, logger.Calls);
    }

    [Fact]
    public async Task JoinedCaller_CanCancelWhileSharedFactoryRemainsBlocked()
    {
        using var gate = new FactoryGate();
        using var token = new CancellationTokenSource();
        var factory = new Factory { Before = _ => gate.Wait() };
        using var provider = Create(factory);
        var owner = Start(() => Invoke(provider, "model-a"));
        Task<AgentChatCompletionContext>? joined = null;
        var returned = Signal();
        bool returnedPromptly = false, cancelledPromptly = false;
        Exception? joinedError = null;
        try
        {
            await gate.Entered.Task.WaitAsync(Limit);
            joined = Start(() =>
            {
                var task = Invoke(provider, "MODEL-A", token.Token);
                returned.TrySetResult();
                return task;
            });
            returnedPromptly = await Completes(returned.Task);
            token.Cancel();
            cancelledPromptly = await Completes(joined);
        }
        finally
        {
            gate.Release.Set();
            await owner.WaitAsync(Limit);
            if (joined is not null) joinedError = await Error(joined);
        }
        Assert.True(returnedPromptly, "GetPinnedAsync synchronously blocked a same-key joiner on the factory lock.");
        Assert.True(cancelledPromptly, "A cancelled shared waiter remained coupled to factory completion.");
        Assert.Equal(token.Token, Assert.IsAssignableFrom<OperationCanceledException>(joinedError).CancellationToken);
        Assert.Equal(1, factory.Calls);
        Assert.Same((await owner).Kernel, (await Invoke(provider, "model-a")).Kernel);
    }

    [Fact]
    public async Task BlockedNewKey_DoesNotBlockCacheHitOrOversubscribeReservedCapacity()
    {
        using var gate = new FactoryGate();
        var factory = new Factory();
        using var provider = Create(factory, capacity: 2);
        var cached = await Invoke(provider, "cached");
        factory.Before = model => { if (model == "blocked") gate.Wait(); };
        var owner = Start(() => Invoke(provider, "blocked"));
        Task<AgentChatCompletionContext>? hit = null, excess = null;
        bool hitPrompt = false, capacityPrompt = false;
        Exception? capacityError = null;
        try
        {
            await gate.Entered.Task.WaitAsync(Limit);
            hit = Start(() => Invoke(provider, "cached"));
            excess = Start(() => Invoke(provider, "excess"));
            hitPrompt = await Completes(hit);
            capacityPrompt = await Completes(excess);
        }
        finally
        {
            gate.Release.Set();
            await owner.WaitAsync(Limit);
            if (hit is not null) await hit.WaitAsync(Limit);
            if (excess is not null) capacityError = await Error(excess);
        }
        Assert.True(hitPrompt, "A warm cache hit waited for another model's construction.");
        Assert.True(capacityPrompt, "A full cache did not reject promptly while a reservation was in flight.");
        Assert.IsType<InvalidOperationException>(capacityError);
        Assert.Same(cached.Kernel, (await hit!).Kernel);
        Assert.Equal(2, factory.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedFactoryFailure_IsObservedOnceAndFreesReservationForRetry(bool foreignCancellation)
    {
        using var gate = new FactoryGate();
        Exception failure = foreignCancellation
            ? new OperationCanceledException(new CancellationToken(true))
            : new IOException("synthetic factory failure");
        var factory = new Factory { Before = _ => gate.Wait(), Failure = failure };
        using var provider = Create(factory, capacity: 1);
        var owner = Start(() => Invoke(provider, "model-a"));
        Task<AgentChatCompletionContext>? joined = null;
        var returned = Signal();
        bool joinedBeforeRelease = false;
        Exception? firstError, secondError = null;
        try
        {
            await gate.Entered.Task.WaitAsync(Limit);
            joined = Start(() =>
            {
                var task = Invoke(provider, "MODEL-A");
                returned.TrySetResult();
                return task;
            });
            joinedBeforeRelease = await Completes(returned.Task);
        }
        finally
        {
            gate.Release.Set();
            firstError = await Error(owner);
            if (joined is not null) secondError = await Error(joined);
        }
        Assert.True(joinedBeforeRelease, "Same-key callers did not share a pending creation.");
        Assert.Same(failure, firstError);
        Assert.Same(failure, secondError);
        Assert.Equal(1, factory.Calls);
        Assert.Empty(factory.Lifetimes);
        factory.Before = null;
        factory.Failure = null;
        Assert.Equal("model-b", (await Invoke(provider, "model-b")).ModelId);
        Assert.Equal(2, factory.Calls);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    public async Task SameKeyConcurrency_SharesOneTransportAndPreservesEachSelectionReason(int callers)
    {
        using var gate = new FactoryGate();
        var factory = new Factory { Before = _ => gate.Wait() };
        using var provider = Create(factory, capacity: 1);
        var owner = Start(() => provider.GetPinnedAsync("shared", "owner", CancellationToken.None));
        var joined = new List<Task<AgentChatCompletionContext>>();
        bool callsReturned = false;
        try
        {
            await gate.Entered.Task.WaitAsync(Limit);
            var signals = Enumerable.Range(0, callers).Select(_ => Signal()).ToArray();
            for (var i = 0; i < callers; i++)
            {
                var index = i;
                joined.Add(Start(() =>
                {
                    var task = provider.GetPinnedAsync(index % 2 == 0 ? " SHARED " : "shared", $" reason-{index} ", CancellationToken.None);
                    signals[index].TrySetResult();
                    return task;
                }));
            }
            callsReturned = await Completes(Task.WhenAll(signals.Select(signal => signal.Task)));
        }
        finally
        {
            gate.Release.Set();
            await owner.WaitAsync(Limit);
            await Task.WhenAll(joined).WaitAsync(Limit);
        }
        Assert.True(callsReturned, "Joining the same pending model creation blocked caller threads.");
        Assert.Equal(1, factory.Calls);
        for (var i = 0; i < callers; i++)
        {
            var selected = await joined[i];
            Assert.Same((await owner).Kernel, selected.Kernel);
            Assert.Equal($"reason-{i}", selected.SelectionReason);
        }
        provider.Dispose();
        Assert.Equal(1, Assert.Single(factory.Lifetimes).DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoggingThatClosesProvider_CannotReturnAlreadyDisposedContext(bool warning)
    {
        var factory = new Factory();
        var catalog = new Catalog(warning ? new HttpRequestException("synthetic fallback") : null);
        var logger = new CallbackLogger();
        using var provider = Create(factory, catalog: catalog, logger: logger);
        logger.Callback = _ => provider.Dispose();
        Assert.IsType<ObjectDisposedException>(await Error(provider.GetAsync(Request, [], CancellationToken.None)));
        Assert.Equal(warning ? 0 : 1, factory.Calls);
        Assert.All(factory.Lifetimes, lifetime => Assert.Equal(1, lifetime.DisposeCount));
    }

    [Fact]
    public async Task FactoryCanReenterAnotherKey_WithoutBreakingCapacityOrLifetimeOwnership()
    {
        var factory = new Factory();
        using var provider = Create(factory, capacity: 2);
        factory.Before = model =>
        {
            if (model == "outer") Assert.Equal("inner", ResolveInFactory(Invoke(provider, "inner")).ModelId);
        };
        Assert.Equal("outer", (await Invoke(provider, "outer")).ModelId);
        Assert.Equal(2, factory.Calls);
        provider.Dispose();
        Assert.All(factory.Lifetimes, lifetime => Assert.Equal(1, lifetime.DisposeCount));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreCancelledPinnedCall_DoesNotConstructOrReturnCachedTransport(bool warmed)
    {
        using var token = new CancellationTokenSource();
        var factory = new Factory();
        using var provider = Create(factory);
        if (warmed) await Invoke(provider, "model-a");
        token.Cancel();
        var error = await Record.ExceptionAsync(() => Invoke(provider, "model-a", token.Token));
        Assert.Equal(token.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.Equal(warmed ? 1 : 0, factory.Calls);
    }

    private static AgentChatCompletionProvider Create(Factory factory, int capacity = 2,
        Catalog? catalog = null, CallbackLogger? logger = null) => new(catalog ?? new Catalog(),
            new OpenAIOptions { ApiKey = "synthetic-lifecycle-key", ModelId = "gpt-5.5", MaxCachedModelClients = capacity },
            factory, logger ?? new CallbackLogger());
    private static Task<AgentChatCompletionContext> Invoke(AgentChatCompletionProvider provider, string model,
        CancellationToken token = default) => provider.GetPinnedAsync(model, "test-route", token);
    private static AgentChatCompletionContext ResolveInFactory(Task<AgentChatCompletionContext> task) => task.GetAwaiter().GetResult();
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task<AgentChatCompletionContext> Start(Func<Task<AgentChatCompletionContext>> action) =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    private static async Task<bool> Completes(Task task) => ReferenceEquals(await Task.WhenAny(task, Task.Delay(ProgressLimit)), task);
    private static Task<Exception?> Error(Task task) => Record.ExceptionAsync(() => task.WaitAsync(Limit));

    private sealed class FactoryGate : IDisposable
    {
        public TaskCompletionSource Entered { get; } = Signal();
        public ManualResetEventSlim Release { get; } = new();
        public void Wait()
        {
            Entered.TrySetResult();
            if (!Release.Wait(Limit)) throw new TimeoutException("Test factory gate was not released.");
        }
        public void Dispose() => Release.Dispose();
    }
    private sealed class Factory : IAgentKernelFactory
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Action<string>? Before { get; set; }
        public Exception? Failure { get; set; }
        public bool CleanupThrows { get; init; }
        public ConcurrentQueue<Lifetime> Lifetimes { get; } = new();
        public string EndpointFingerprint => OpenAIEndpointPolicy.Resolve(null).EndpointFingerprint;
        public string TransportFingerprint => OpenAITransportPolicy.Resolve(null, false).TransportFingerprint;
        public AgentKernelInstance Create(string model, string reason)
        {
            Interlocked.Increment(ref _calls);
            Before?.Invoke(model);
            if (Failure is not null) throw Failure;
            var lifetime = new Lifetime(CleanupThrows);
            Lifetimes.Enqueue(lifetime);
            return new(new(model, reason, Kernel.CreateBuilder().Build(), null!), lifetime);
        }
    }
    private sealed class Lifetime(bool throws) : IDisposable
    {
        private int _disposed;
        public int DisposeCount => Volatile.Read(ref _disposed);
        public void Dispose()
        {
            Interlocked.Increment(ref _disposed);
            if (throws) throw new IOException("Synthetic transport cleanup failure.");
        }
    }
    private sealed class Catalog(Exception? failure = null) : IOpenAIModelCatalog
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Func<Task>? Before { get; init; }
        public async Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (Before is not null) await Before();
            if (failure is not null) throw failure;
            return new("synthetic-catalog", "gpt-5.5", true, "gpt-5.6", true, "lifecycle", ["gpt-5.5", "gpt-5.6"], DateTimeOffset.UtcNow);
        }
    }
    private sealed class CallbackLogger : ILogger<AgentChatCompletionProvider>
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Action<LogLevel>? Callback { get; set; }
        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            Interlocked.Increment(ref _calls);
            Callback?.Invoke(level);
        }
    }
}
