using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelCatalogExecutionContextTests
{
    private static readonly AsyncLocal<string?> RequestState = new();
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task SharedRefresh_DoesNotInheritEitherCallerContext(
        bool suppressFlow, bool cancelFirstCaller, bool synchronousTransport)
    {
        var logger = new ContextLogger();
        using var releaseSync = new ManualResetEventSlim();
        var releaseAsync = NewSignal();
        var entered = NewSignal();
        var snapshots = new ConcurrentQueue<AmbientSnapshot>();
        var calls = 0;
        var transportToken = CancellationToken.None;
        using var handler = new Handler(async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            transportToken = token;
            snapshots.Enqueue(Capture(logger));
            entered.TrySetResult();
            if (synchronousTransport)
            {
                if (!releaseSync.Wait(Bound))
                    throw new TimeoutException("fixture synchronous transport release was not signaled");
            }
            else
            {
                await releaseAsync.Task.WaitAsync(Bound);
            }
            snapshots.Enqueue(Capture(logger));
            return Response();
        });
        using var service = CreateService(handler, logger, TimeSpan.FromSeconds(30));
        using var callerCancellation = new CancellationTokenSource();
        Task<OpenAIModelCatalog>? first = null;
        Task<OpenAIModelCatalog>? second = null;
        Task? physical = null;
        try
        {
            first = InCaller(logger, "first", suppressFlow,
                () => service.GetModelsAsync(callerCancellation.Token));
            await entered.Task.WaitAsync(Bound);
            physical = PhysicalRequest(service);
            second = InCaller(logger, "second", false,
                () => service.GetModelsAsync(CancellationToken.None));
            if (cancelFirstCaller)
            {
                callerCancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Bound));
                Assert.False(transportToken.IsCancellationRequested);
                Assert.False(physical.IsCompleted);
            }
            releaseSync.Set();
            releaseAsync.TrySetResult();
            var result = await second.WaitAsync(Bound);
            if (!cancelFirstCaller)
                Assert.Same(result, await first.WaitAsync(Bound));
            await physical.WaitAsync(Bound);
            await WaitForSettlementAsync(service);
            var cached = await InCaller(logger, "cached", false,
                () => service.GetModelsAsync(CancellationToken.None)).WaitAsync(Bound);
            Assert.Same(result, cached);
            Assert.Equal(new[] { "gpt-5.5" }, result.Models);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal(2, snapshots.Count);
            Assert.All(snapshots, AssertDetached);
            AssertDetached(Assert.Single(logger.Events).Ambient);
        }
        finally
        {
            releaseSync.Set();
            releaseAsync.TrySetResult();
            await ObserveAsync(physical);
            await ObserveAsync(first);
            await ObserveAsync(second);
            if (physical is not null)
                await WaitForSettlementAsync(service);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SoftDeadline_CallbackAndFaultObserverAreDetached_AndKeepPhysicalOwnership(
        bool suppressFlow, bool throwingCallback)
    {
        var logger = new ContextLogger();
        var release = NewSignal();
        var entered = NewSignal();
        var callback = new TaskCompletionSource<AmbientSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var handler = new Handler(async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            using var registration = token.Register(() =>
            {
                callback.TrySetResult(Capture(logger));
                if (throwingCallback)
                    throw new InvalidOperationException("fixture cancellation callback failure");
            });
            entered.TrySetResult();
            await release.Task.WaitAsync(Bound);
            throw new InvalidOperationException("fixture physical request settled");
        });
        using var service = CreateService(handler, logger, TimeSpan.FromSeconds(1));
        Task<OpenAIModelCatalog>? first = null;
        Task? physical = null;
        try
        {
            first = InCaller(logger, "deadline-origin", suppressFlow,
                () => service.GetModelsAsync(CancellationToken.None));
            await entered.Task.WaitAsync(Bound);
            physical = PhysicalRequest(service);
            var callbackContext = await callback.Task.WaitAsync(Bound);
            await Assert.ThrowsAsync<TimeoutException>(() => first.WaitAsync(Bound));
            await Assert.ThrowsAsync<TimeoutException>(() => InCaller(logger, "deadline-second", false,
                () => service.GetModelsAsync(CancellationToken.None)).WaitAsync(Bound));
            Assert.False(physical.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Same(physical, PhysicalRequest(service));
            release.TrySetResult();
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => physical.WaitAsync(Bound));
            Assert.Equal("fixture physical request settled", failure.Message);
            await WaitForSettlementAsync(service);
            if (throwingCallback)
            {
                var diagnostic = await logger.FirstEvent.Task.WaitAsync(Bound);
                Assert.Equal(LogLevel.Warning, diagnostic.Level);
                Assert.Contains("cancellation callback failed", diagnostic.Message);
                AssertDetached(diagnostic.Ambient);
            }
            else
            {
                Assert.Empty(logger.Events);
            }
            AssertDetached(callbackContext);
        }
        finally
        {
            release.TrySetResult();
            await ObserveAsync(physical);
            await ObserveAsync(first);
            if (physical is not null)
                await WaitForSettlementAsync(service);
        }
    }

    // Exercise the real private observer deterministically: public transport timing cannot guarantee
    // that an antecedent is already complete when observer registration happens under the lock.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task ActualSettlementObserver_NeverRunsInRegisteringOrCompletingCallerContext(
        bool antecedentComplete, bool suppressFlow, bool throwingCallback)
    {
        var logger = new ContextLogger();
        using var handler = new Handler((_, _) => throw new InvalidOperationException("transport must not run"));
        using var service = CreateService(handler, logger, TimeSpan.FromSeconds(30));
        using var deadline = new CancellationTokenSource();
        var callback = new TaskCompletionSource<AmbientSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        // UnsafeRegister deliberately captures no fixture context: measure the actual cleanup executor.
        using var registration = deadline.Token.UnsafeRegister(_ =>
        {
            callback.TrySetResult(Capture(logger));
            if (throwingCallback)
                throw new InvalidOperationException("fixture deadline cancellation failure");
        }, null);
        // Allow inline continuations so the regression also exposes the completing caller's context.
        var request = new TaskCompletionSource<OpenAIModelCatalog>();
        if (antecedentComplete)
            request.SetException(new InvalidOperationException("fixture completed request"));
        var type = typeof(OpenAIModelCatalogService);
        var controllerType = type.GetNestedType("RefreshCancellationController", BindingFlags.NonPublic)!;
        var controller = Activator.CreateInstance(controllerType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { logger }, null)!;
        var operationType = type.GetNestedType("RefreshOperation", BindingFlags.NonPublic)!;
        var operation = Activator.CreateInstance(operationType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { request.Task, Task.CompletedTask, deadline, controller }, null)!;
        type.GetField("_refreshOperation", PrivateInstance)!.SetValue(service, operation);
        var observe = type.GetMethod("ObserveRefreshSettlement", PrivateInstance)!;
        try
        {
            InCaller(logger, "observer-register", suppressFlow, () =>
            {
                observe.Invoke(service, new[] { operation });
                return true;
            });
            if (!antecedentComplete)
            {
                Assert.False(callback.Task.IsCompleted);
                InCaller(logger, "observer-complete", false, () =>
                    request.TrySetException(new InvalidOperationException("fixture pending request")));
            }
            var context = await callback.Task.WaitAsync(Bound);
            await ObserveAsync(request.Task);
            await WaitForSettlementAsync(service);
            Assert.True(deadline.IsCancellationRequested);
            if (throwingCallback)
            {
                var diagnostic = Assert.Single(logger.Events);
                Assert.Equal(LogLevel.Critical, diagnostic.Level);
                Assert.Contains("could not cancel its internal deadline timers", diagnostic.Message);
                AssertDetached(diagnostic.Ambient);
            }
            else
            {
                Assert.Empty(logger.Events);
            }
            AssertDetached(context);
        }
        finally
        {
            request.TrySetException(new InvalidOperationException("fixture final cleanup"));
            await ObserveAsync(request.Task);
            await WaitForSettlementAsync(service);
        }
    }

    private static OpenAIModelCatalogService CreateService(
        HttpMessageHandler handler, ContextLogger logger, TimeSpan timeout) =>
        new(new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1",
            ApiKey = "fixture-only-secret",
            ModelId = "gpt-5.5"
        }, handler, logger, timeout, TimeSpan.FromMilliseconds(200));

    private static HttpResponseMessage Response() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"data":[{"id":"gpt-5.5"}]}""", Encoding.UTF8, "application/json")
    };

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static T InCaller<T>(ContextLogger logger, string name, bool suppressFlow, Func<T> action)
    {
        var before = Capture(logger);
        var flowBefore = ExecutionContext.IsFlowSuppressed();
        var previous = RequestState.Value;
        T result;
        try
        {
            RequestState.Value = "catalog-test:" + name;
            using var activity = new Activity("catalog-test:" + name).Start();
            using var scope = logger.BeginScope("catalog-test:" + name);
            var current = Capture(logger);
            if (suppressFlow && !flowBefore)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    result = action();
                    Assert.True(ExecutionContext.IsFlowSuppressed());
                    Assert.Equal(current, Capture(logger));
                }
            }
            else
            {
                result = action();
                Assert.Equal(flowBefore, ExecutionContext.IsFlowSuppressed());
                Assert.Equal(current, Capture(logger));
            }
        }
        finally
        {
            RequestState.Value = previous;
        }
        Assert.Equal(flowBefore, ExecutionContext.IsFlowSuppressed());
        Assert.Equal(before, Capture(logger));
        return result;
    }

    private static AmbientSnapshot Capture(ContextLogger logger)
    {
        var scopes = new List<string>();
        logger.Scopes.ForEachScope((scope, values) => values.Add(scope?.ToString() ?? "<null>"), scopes);
        return new AmbientSnapshot(RequestState.Value, Activity.Current, string.Join("|", scopes));
    }

    private static void AssertDetached(AmbientSnapshot snapshot)
    {
        Assert.Null(snapshot.Request);
        Assert.Null(snapshot.Activity);
        Assert.Equal(string.Empty, snapshot.Scopes);
    }

    private static object? CurrentOperation(OpenAIModelCatalogService service)
    {
        var type = typeof(OpenAIModelCatalogService);
        var sync = type.GetField("_refreshSync", PrivateInstance)!.GetValue(service)!;
        lock (sync)
            return type.GetField("_refreshOperation", PrivateInstance)!.GetValue(service);
    }

    private static Task PhysicalRequest(OpenAIModelCatalogService service)
    {
        var operation = CurrentOperation(service);
        Assert.NotNull(operation);
        return (Task)operation.GetType().GetProperty("RequestTask")!.GetValue(operation)!;
    }

    private static async Task WaitForSettlementAsync(OpenAIModelCatalogService service)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (CurrentOperation(service) is not null)
            await Task.Delay(10, bound.Token);
    }

    private static async Task ObserveAsync(Task? task)
    {
        if (task is null)
            return;
        try
        {
            await task.WaitAsync(Bound);
        }
        catch (Exception) when (task.IsCompleted)
        {
            _ = task.Exception;
        }
    }

    private sealed record AmbientSnapshot(string? Request, Activity? Activity, string Scopes);
    private sealed record LogEntry(LogLevel Level, string Message, AmbientSnapshot Ambient);

    private sealed class ContextLogger : ILogger<OpenAIModelCatalogService>
    {
        public LoggerExternalScopeProvider Scopes { get; } = new();
        public ConcurrentQueue<LogEntry> Events { get; } = new();
        public TaskCompletionSource<LogEntry> FirstEvent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => Scopes.Push(state);
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var entry = new LogEntry(level, formatter(state, exception), Capture(this));
            Events.Enqueue(entry);
            FirstEvent.TrySetResult(entry);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }
}
