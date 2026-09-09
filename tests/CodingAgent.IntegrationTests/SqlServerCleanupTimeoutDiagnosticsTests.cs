using System.Reflection;
using CodingAgent.Api.Coordination;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class SqlServerCleanupTimeoutDiagnosticsTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("release", "dispatch-pending")]
    [InlineData("release", "invoking-provider")]
    [InlineData("release", "awaiting-provider")]
    [InlineData("session-dispose", "dispatch-pending")]
    [InlineData("session-dispose", "invoking-provider")]
    [InlineData("session-dispose", "awaiting-provider")]
    public async Task PendingProvider_TimeoutFreezesPhaseAndLastObservedStageBeforeAbort(
        string phase, string stage)
    {
        var time = new DeadlineTimeProvider();
        var providerEntered = Completion();
        var pending = Completion();
        using var unblock = new ManualResetEventSlim();
        Task Provider()
        {
            providerEntered.TrySetResult();
            if (stage == "invoking-provider")
                Assert.True(unblock.Wait(Watchdog));
            return pending.Task;
        }
        var session = new Session(time, phase, Provider);
        var dispatcher = new ObservedDispatcher(phase, stage == "dispatch-pending");
        var lease = CreateLease(session, time, dispatcher);
        var dispose = lease.DisposeAsync().AsTask();
        try
        {
            if (stage == "dispatch-pending")
                await dispatcher.Queued.Task.WaitAsync(Watchdog);
            else if (stage == "invoking-provider")
                await providerEntered.Task.WaitAsync(Watchdog);
            else
                await dispatcher.Returned.Task.WaitAsync(Watchdog);
            time.Expire();
            var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose.WaitAsync(Watchdog));
            var diagnostics = AssertSnapshot(exception, phase, stage,
                phase == "release" ? 140 : 100);
            Assert.Equal(TimeSpan.FromMilliseconds(700).Ticks, time.GetTimestamp());
            Assert.Equal(1, session.AbortCount);
            Assert.False(pending.Task.IsCompleted);
            if (stage == "dispatch-pending")
                Assert.False(providerEntered.Task.IsCompleted);
            Assert.Same(exception, await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => lease.DisposeAsync().AsTask()));
            unblock.Set();
            pending.TrySetResult();
            dispatcher.AllowDispatch.TrySetResult();
            await dispatcher.Settled.Task.WaitAsync(Watchdog);
            time.Advance(500);
            Assert.Same(diagnostics, AssertSnapshot(exception, phase, stage,
                phase == "release" ? 140 : 100));
            Assert.Same(exception, await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => lease.DisposeAsync().AsTask()));
            if (stage == "dispatch-pending")
                Assert.False(providerEntered.Task.IsCompleted);
        }
        finally
        {
            unblock.Set();
            pending.TrySetResult();
            dispatcher.AllowDispatch.TrySetResult();
            time.Expire();
            _ = await Record.ExceptionAsync(() => dispose.WaitAsync(Watchdog));
            await dispatcher.Settled.Task.WaitAsync(Watchdog);
        }
    }

    [Theory]
    [InlineData("release", "success")]
    [InlineData("release", "fault")]
    [InlineData("release", "throw")]
    [InlineData("session-dispose", "success")]
    [InlineData("session-dispose", "fault")]
    [InlineData("session-dispose", "throw")]
    public async Task LateProviderCompletion_UsesOriginalPhaseStartAndPreservesCause(
        string phase, string outcome)
    {
        var time = new DeadlineTimeProvider();
        var cause = new IOException("diagnostic fixture provider failure");
        Task Provider()
        {
            time.Advance(phase == "release" ? 140 : 100);
            if (outcome == "throw")
                throw cause;
            return outcome == "fault" ? Task.FromException(cause) : Task.CompletedTask;
        }
        var session = new Session(time, phase, Provider);
        var lease = CreateLease(session, time, InlineDispatcher.Instance);
        var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
            () => lease.DisposeAsync().AsTask().WaitAsync(Watchdog));
        AssertSnapshot(exception, phase, outcome == "success" ? "completed" : "failed",
            phase == "release" ? 140 : 100);
        Assert.Equal(0, time.CallbackCount);
        Assert.Equal(1, time.TimerCount);
        Assert.Equal(1, session.AbortCount);
        Assert.Equal(TimeSpan.FromMilliseconds(700).Ticks, time.GetTimestamp());
        if (outcome != "success")
            Assert.Same(cause, exception.InnerException);
        Assert.Same(exception, await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
            () => lease.DisposeAsync().AsTask()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommandGate_ReportsPendingOrLateCompletionWithoutInvokingProvider(bool lateSuccess)
    {
        var time = new DeadlineTimeProvider();
        var entered = Completion();
        var pending = Completion();
        var gate = new Gate(() =>
        {
            if (lateSuccess)
                time.Advance(200);
            entered.TrySetResult();
            return lateSuccess ? Task.CompletedTask : pending.Task;
        });
        var session = new Session(time, "release", () => throw new InvalidOperationException("must not run"));
        var lease = CreateLease(session, time, InlineDispatcher.Instance, gate);
        var dispose = lease.DisposeAsync().AsTask();
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            if (!lateSuccess)
                time.Expire();
            var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose.WaitAsync(Watchdog));
            AssertSnapshot(exception, "command-gate", lateSuccess ? "completed" : "waiting", 200);
            Assert.Equal(lateSuccess ? 1 : 0, gate.ReleaseCount);
            Assert.Equal(0, session.ReleaseCount);
            Assert.Equal(0, session.DisposeCount);
            Assert.Equal(1, session.AbortCount);
        }
        finally
        {
            pending.TrySetResult();
            time.Expire();
            _ = await Record.ExceptionAsync(() => dispose.WaitAsync(Watchdog));
        }
    }

    [Fact]
    public void LegacyExceptionConstructor_RemainsAvailableWithoutFabricatedDiagnostics()
    {
        var cause = new IOException("legacy cause");
        var constructor = typeof(ProjectLockCleanupTimeoutException).GetConstructor(
            [typeof(string), typeof(string), typeof(TimeSpan), typeof(Exception)]);
        Assert.NotNull(constructor);
        var exception = Assert.IsType<ProjectLockCleanupTimeoutException>(
            constructor.Invoke(["legacy message", "release", Budget, cause]));
        Assert.Equal("legacy message", exception.Message);
        Assert.Equal("release", exception.Phase);
        Assert.Equal(Budget, exception.CleanupTimeout);
        Assert.Same(cause, exception.InnerException);
        var property = typeof(ProjectLockCleanupTimeoutException).GetProperty("Diagnostics");
        if (property is not null)
            Assert.Null(property.GetValue(exception));
    }

    [Fact]
    public void GlobalDispatcherMetricAssertions_RequireExclusiveProcessTelemetryScheduling()
    {
        static string CollectionName(Type type)
        {
            var metadata = Assert.Single(type.CustomAttributes,
                attribute => attribute.AttributeType == typeof(CollectionAttribute));
            return Assert.IsType<string>(Assert.Single(metadata.ConstructorArguments).Value);
        }
        Assert.Equal(ProcessTelemetryCollection.Name, CollectionName(typeof(SqlServerProjectLockLeaseTests)));
        Assert.Equal(ProcessTelemetryCollection.Name, CollectionName(typeof(SqlServerCleanupTimeoutDiagnosticsTests)));
        var definition = typeof(ProcessTelemetryCollection).GetCustomAttribute<CollectionDefinitionAttribute>();
        Assert.NotNull(definition);
        Assert.True(definition.DisableParallelization);
    }

    private static object AssertSnapshot(ProjectLockCleanupTimeoutException exception,
        string phase, string stage, int phaseMilliseconds)
    {
        Assert.Equal(phase, exception.Phase);
        Assert.Equal(Budget, exception.CleanupTimeout);
        var diagnostics = ReadOnlyProperty(exception, "Diagnostics");
        Assert.True(diagnostics.GetType().IsSealed);
        Assert.Equal(Budget, Assert.IsType<TimeSpan>(ReadOnlyProperty(diagnostics, "CleanupElapsed")));
        Assert.Equal(TimeSpan.FromMilliseconds(phaseMilliseconds),
            Assert.IsType<TimeSpan>(ReadOnlyProperty(diagnostics, "PhaseElapsed")));
        Assert.Equal(stage, Assert.IsType<string>(ReadOnlyProperty(diagnostics, "OperationStage")));
        Assert.Contains("server-side release is unconfirmed", exception.Message, StringComparison.Ordinal);
        Assert.Contains($"LastObservedOperationStage='{stage}'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("CleanupElapsed='00:00:00.2000000'", exception.Message, StringComparison.Ordinal);
        Assert.Contains($"PhaseElapsed='{TimeSpan.FromMilliseconds(phaseMilliseconds):c}'",
            exception.Message, StringComparison.Ordinal);
        return diagnostics;
    }

    private static object ReadOnlyProperty(object value, string name)
    {
        var property = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(property);
        Assert.Null(property.SetMethod);
        var result = property.GetValue(value);
        Assert.NotNull(result);
        return result;
    }

    private static SqlServerProjectLockLease CreateLease(Session session, DeadlineTimeProvider time,
        ISqlServerProjectLockCleanupDispatcher dispatcher, Gate? gate = null) =>
        new(session, "coding-agent:test:cleanup-diagnostics", TimeSpan.FromMinutes(1), Budget,
            gate ?? new Gate(() => { time.Advance(60); return Task.CompletedTask; }), dispatcher, time);

    private static TaskCompletionSource Completion() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Gate(Func<Task> wait) : ISqlServerProjectLockCommandGate
    {
        public int ReleaseCount { get; private set; }
        public Task WaitAsync(CancellationToken cancellationToken) => wait();
        public void Release() => ReleaseCount++;
    }

    private sealed class Session(DeadlineTimeProvider time, string phase, Func<Task> provider)
        : ISqlServerProjectLockSession
    {
        public event Action? ConnectionLost { add { } remove { } }
        public bool IsOpen { get; private set; } = true;
        public int AbortCount { get; private set; }
        public int ReleaseCount { get; private set; }
        public int DisposeCount { get; private set; }
        public Task ProbeOwnershipAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken cancellationToken)
        {
            ReleaseCount++;
            if (phase == "release")
                return provider();
            time.Advance(40);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return new ValueTask(provider());
        }
        public void Abort()
        {
            AbortCount++;
            IsOpen = false;
            time.Advance(500);
        }
    }

    private sealed class InlineDispatcher : ISqlServerProjectLockCleanupDispatcher
    {
        public static readonly InlineDispatcher Instance = new();
        public Task RunAsync(Func<Task> operation, string phase) => operation();
    }

    private sealed class ObservedDispatcher(string targetPhase, bool queueTarget)
        : ISqlServerProjectLockCleanupDispatcher
    {
        private readonly BoundedLongRunningSqlServerProjectLockCleanupDispatcher _inner = new(1);
        public TaskCompletionSource Queued { get; } = Completion();
        public TaskCompletionSource AllowDispatch { get; } = Completion();
        public TaskCompletionSource Returned { get; } = Completion();
        public TaskCompletionSource Settled { get; } = Completion();
        public Task RunAsync(Func<Task> operation, string phase)
        {
            if (phase != targetPhase)
                return operation();
            var dispatched = _inner.RunAsync(async () =>
            {
                if (queueTarget)
                {
                    Queued.TrySetResult();
                    await AllowDispatch.Task;
                }
                var task = operation();
                Returned.TrySetResult();
                await task;
            }, phase);
            // Settle the entire real dispatcher task, including its admission/gauge cleanup,
            // not just the provider delegate; do not leak activity into another test fixture.
            _ = dispatched.ContinueWith(completed =>
            {
                _ = completed.Exception;
                Settled.TrySetResult();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return dispatched;
        }
    }

    private sealed class DeadlineTimeProvider : TimeProvider
    {
        private long _timestamp;
        private DeadlineTimer? _timer;
        public int CallbackCount { get; private set; }
        public int TimerCount { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _timestamp);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Budget, dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            Assert.Null(_timer);
            TimerCount++;
            return _timer = new DeadlineTimer(() => { CallbackCount++; callback(state); });
        }
        public void Advance(int milliseconds) => Interlocked.Add(ref _timestamp, TimeSpan.FromMilliseconds(milliseconds).Ticks);
        public void Expire()
        {
            if (GetTimestamp() < Budget.Ticks)
                Interlocked.Exchange(ref _timestamp, Budget.Ticks);
            _timer?.Fire();
        }
        private sealed class DeadlineTimer(Action callback) : ITimer
        {
            private int _disposed;
            public void Fire() { if (Volatile.Read(ref _disposed) == 0) callback(); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
