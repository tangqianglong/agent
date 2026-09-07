using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelCatalogSoftDeadlineContextTests
{
    private static readonly AsyncLocal<string?> RequestState = new();
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;

    // Use the actual private deadline coroutine/controller, not a replacement cancellation algorithm.
    // Completed tasks make the initial synchronous-entry boundary deterministic, without timer sleeps.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task ActualSoftDeadline_InitialAndResumedEntryAreDetached_AndCallbacksRetainOwnership(
        bool deadlineComplete, bool suppressFlow, bool callbackThrows)
    {
        var logger = new ContextLogger();
        using var controller = new CancellationHarness(logger);
        using var callbackRelease = new ManualResetEventSlim();
        var callback = new TaskCompletionSource<AmbientSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackError = new InvalidOperationException("fixture callback error");
        var calls = 0;
        // Do not restore a captured fixture scope: inspect the cancellation callback executor itself.
        using var registration = controller.Token.UnsafeRegister(_ =>
        {
            Interlocked.Increment(ref calls);
            callback.TrySetResult(Capture(logger));
            if (!callbackRelease.Wait(Bound))
                throw new TimeoutException("fixture callback release was not signaled");
            if (callbackThrows)
                throw callbackError;
        }, null);
        var deadline = new TaskCompletionSource();
        var request = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (deadlineComplete)
            deadline.SetResult();
        Task? signal = null;
        try
        {
            signal = InCaller(logger, "soft-register", suppressFlow,
                () => controller.RunSoftAsync(deadline.Task, request.Task));
            if (!deadlineComplete)
            {
                Assert.False(callback.Task.IsCompleted);
                InCaller(logger, "soft-complete", false, () => deadline.TrySetResult());
            }
            await signal.WaitAsync(Bound);
            var ambient = await callback.Task.WaitAsync(Bound);
            var cancellationTask = controller.CancellationTask;
            Assert.NotNull(cancellationTask);
            Assert.False(cancellationTask.IsCompleted);
            Assert.True(controller.Token.IsCancellationRequested);
            Assert.False(request.Task.IsCompleted);
            InCaller(logger, "repeat-signal", false, () => { controller.Signal(); return true; });
            Assert.Same(cancellationTask, controller.CancellationTask);
            Assert.Equal(1, Volatile.Read(ref calls));

            request.SetResult();
            controller.Release();
            Assert.False(cancellationTask.IsCompleted);
            _ = controller.Source.Token; // Release cannot dispose the source while its callback is active.
            callbackRelease.Set();
            if (callbackThrows)
            {
                var error = await Assert.ThrowsAsync<AggregateException>(() => cancellationTask.WaitAsync(Bound));
                Assert.Same(callbackError, Assert.Single(error.Flatten().InnerExceptions));
                var entry = await logger.Returned.Task.WaitAsync(Bound);
                Assert.Equal(LogLevel.Warning, entry.Level);
                Assert.Contains("cancellation callback failed", entry.Message);
                AssertDetached(entry.Ambient);
            }
            else
            {
                await cancellationTask.WaitAsync(Bound);
                Assert.Empty(logger.Events);
            }
            await WaitForDisposedAsync(controller.Source);
            AssertDetached(ambient);
        }
        finally
        {
            callbackRelease.Set();
            deadline.TrySetResult();
            await ObserveAsync(signal);
            await ObserveAsync(controller.CancellationTask);
            request.TrySetResult();
            controller.Release();
            await WaitForDisposedAsync(controller.Source);
        }
    }

    // The real fault observer can register after CancelAsync has already failed. Unsafe callback
    // registration above cannot alone expose this race; invoke this actual observer deterministically.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task ActualCancellationFaultObserver_NeverUsesRegisteringOrCompletingCallerContext(
        bool antecedentComplete, bool suppressFlow, bool loggerThrows)
    {
        var logger = new ContextLogger(loggerThrows);
        var failure = new InvalidOperationException("fixture observed cancellation failure");
        var cancellation = new TaskCompletionSource(); // Deliberately allow synchronous continuation.
        if (antecedentComplete)
            cancellation.SetException(failure);
        try
        {
            InCaller(logger, "fault-register", suppressFlow, () =>
            {
                CancellationHarness.ObserveFault(cancellation.Task, logger);
                return true;
            });
            if (!antecedentComplete)
            {
                Assert.Empty(logger.Events);
                InCaller(logger, "fault-complete", false, () => cancellation.TrySetException(failure));
            }
            var entry = await logger.Returned.Task.WaitAsync(Bound);
            var observed = await Assert.ThrowsAsync<InvalidOperationException>(() => cancellation.Task.WaitAsync(Bound));
            Assert.Same(failure, observed);
            Assert.Same(entry, Assert.Single(logger.Events));
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.Contains("cancellation callback failed", entry.Message);
            Assert.Same(failure, Assert.Single(Assert.IsType<AggregateException>(entry.Exception).Flatten().InnerExceptions));
            AssertDetached(entry.Ambient);
        }
        finally
        {
            cancellation.TrySetException(failure);
            await ObserveAsync(cancellation.Task);
        }
    }

    [Theory]
    [InlineData("success", false)]
    [InlineData("success", true)]
    [InlineData("failure", false)]
    [InlineData("failure", true)]
    [InlineData("canceled", false)]
    [InlineData("canceled", true)]
    public async Task ActualSoftDeadline_AlreadySettledPhysicalRequestNeverSignalsCancellation(
        string state, bool deadlineComplete)
    {
        var logger = new ContextLogger();
        using var controller = new CancellationHarness(logger);
        var calls = 0;
        using var registration = controller.Token.UnsafeRegister(_ => Interlocked.Increment(ref calls), null);
        var request = new TaskCompletionSource();
        if (state == "failure")
            request.SetException(new InvalidOperationException("fixture request failure"));
        else if (state == "canceled")
            request.SetCanceled();
        else
            request.SetResult();
        var deadline = new TaskCompletionSource();
        if (deadlineComplete)
            deadline.SetResult();
        Task? signal = null;
        try
        {
            signal = InCaller(logger, "settled-request", false,
                () => controller.RunSoftAsync(deadline.Task, request.Task));
            InCaller(logger, "settled-deadline", false, () => deadline.TrySetResult());
            await signal.WaitAsync(Bound);
            Assert.False(controller.Token.IsCancellationRequested);
            Assert.Null(controller.CancellationTask);
            Assert.Equal(0, Volatile.Read(ref calls));
            Assert.Empty(logger.Events);
        }
        finally
        {
            deadline.TrySetResult();
            await ObserveAsync(signal);
            await ObserveAsync(request.Task);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ActualSoftDeadline_CanceledOrFaultedDeadlinePreservesCompletionSemantics(
        bool deadlineFaults, bool deadlineComplete)
    {
        var logger = new ContextLogger();
        using var controller = new CancellationHarness(logger);
        var deadlineError = new InvalidOperationException("fixture deadline failure");
        var deadline = new TaskCompletionSource();
        var request = new TaskCompletionSource();
        var calls = 0;
        using var registration = controller.Token.UnsafeRegister(_ => Interlocked.Increment(ref calls), null);
        void CompleteDeadline()
        {
            if (deadlineFaults)
                deadline.TrySetException(deadlineError);
            else
                deadline.TrySetCanceled();
        }
        if (deadlineComplete)
            CompleteDeadline();
        Task? signal = null;
        try
        {
            signal = InCaller(logger, "deadline-terminal", false,
                () => controller.RunSoftAsync(deadline.Task, request.Task));
            InCaller(logger, "deadline-terminal-complete", false, () => { CompleteDeadline(); return true; });
            if (deadlineFaults)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => signal.WaitAsync(Bound));
                Assert.Same(deadlineError, error);
            }
            else
            {
                await signal.WaitAsync(Bound);
            }
            Assert.False(controller.Token.IsCancellationRequested);
            Assert.Null(controller.CancellationTask);
            Assert.Equal(0, Volatile.Read(ref calls));
            Assert.Empty(logger.Events);
            Assert.False(request.Task.IsCompleted);
        }
        finally
        {
            CompleteDeadline();
            await ObserveAsync(signal);
            request.TrySetResult();
        }
    }

    private static T InCaller<T>(ContextLogger logger, string name, bool suppressFlow, Func<T> action)
    {
        var before = Capture(logger);
        var flowBefore = ExecutionContext.IsFlowSuppressed();
        var previous = RequestState.Value;
        T result;
        try
        {
            RequestState.Value = "soft-test:" + name;
            using var activity = new Activity("soft-test:" + name).Start();
            using var scope = logger.BeginScope("soft-test:" + name);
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

    private static async Task WaitForDisposedAsync(CancellationTokenSource source)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (true)
        {
            try { _ = source.Token; }
            catch (ObjectDisposedException) { return; }
            await Task.Delay(10, bound.Token);
        }
    }

    private static async Task ObserveAsync(Task? task)
    {
        if (task is null)
            return;
        try { await task.WaitAsync(Bound); }
        catch (Exception) when (task.IsCompleted) { _ = task.Exception; }
    }

    private sealed record AmbientSnapshot(string? Request, Activity? Activity, string Scopes);
    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception, AmbientSnapshot Ambient);

    private sealed class ContextLogger(bool throws = false) : ILogger<OpenAIModelCatalogService>
    {
        public LoggerExternalScopeProvider Scopes { get; } = new();
        public ConcurrentQueue<LogEntry> Events { get; } = new();
        public TaskCompletionSource<LogEntry> Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => Scopes.Push(state);
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var entry = new LogEntry(level, formatter(state, exception), exception, Capture(this));
            Events.Enqueue(entry);
            try
            {
                if (throws)
                    throw new InvalidOperationException("fixture diagnostic provider failure");
            }
            finally
            {
                Returned.TrySetResult(entry);
            }
        }
    }

    private sealed class CancellationHarness : IDisposable
    {
        private static readonly Type OwnerType = typeof(OpenAIModelCatalogService);
        private static readonly Type ControllerType = OwnerType.GetNestedType("RefreshCancellationController", BindingFlags.NonPublic)!;
        private readonly object _controller;
        private readonly object _sync;
        public CancellationTokenSource Source { get; }
        public CancellationToken Token { get; }
        public CancellationHarness(ContextLogger logger)
        {
            _controller = Activator.CreateInstance(ControllerType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object[] { logger }, null)!;
            _sync = ControllerType.GetField("_sync", PrivateInstance)!.GetValue(_controller)!;
            Source = (CancellationTokenSource)ControllerType.GetField("_source", PrivateInstance)!.GetValue(_controller)!;
            Token = Source.Token;
        }
        public Task? CancellationTask
        {
            get
            {
                lock (_sync)
                    return (Task?)ControllerType.GetField("_cancellationTask", PrivateInstance)!.GetValue(_controller);
            }
        }
        public Task RunSoftAsync(Task deadline, Task request) =>
            (Task)OwnerType.GetMethod("SignalSoftCancellationAsync", PrivateStatic)!.Invoke(null, new[] { (object)deadline, request, _controller })!;
        public static void ObserveFault(Task task, ContextLogger logger) =>
            ControllerType.GetMethod("ObserveCancellationInBackground", PrivateStatic)!.Invoke(null, new object[] { task, logger });
        public void Signal() => ControllerType.GetMethod("Signal")!.Invoke(_controller, null);
        public void Release() => ControllerType.GetMethod("ReleaseAfterRequestSettlement")!.Invoke(_controller, null);
        public void Dispose() => Release();
    }
}
