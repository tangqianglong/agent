using CodingAgent.Api.Coordination;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerCleanupCancellationIsolationTests
{
    private static readonly TimeSpan CustodyWindow = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("command-gate")]
    [InlineData("release")]
    public async Task ThrowingProviderCallback_CannotEscapeDeadlineDelivery(string phase)
    {
        var original = new InvalidOperationException("provider cancellation callback failure");
        var callbackRan = NewCompletion();
        using var fixture = new CleanupFixture(phase, () =>
        {
            callbackRan.TrySetResult();
            throw original;
        });
        var dispose = fixture.Lease.DisposeAsync().AsTask();
        try
        {
            await fixture.Entered.Task.WaitAsync(Watchdog);
            // Manual delivery makes an escaping timer exception observable without crashing a test host.
            var deliveryFailure = Record.Exception(() => fixture.Time.Expire());
            Assert.Null(deliveryFailure);
            await callbackRan.Task.WaitAsync(Watchdog);
            var timeout = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose.WaitAsync(Watchdog));
            Assert.Equal(phase, timeout.Phase);
            Assert.Equal(CustodyWindow, timeout.CleanupTimeout);
            Assert.Same(timeout, await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => fixture.Lease.DisposeAsync().AsTask()));
            Assert.True(fixture.ProviderToken.IsCancellationRequested);
            Assert.Equal(1, fixture.Session.AbortCount);
            Assert.Equal(0, fixture.Session.DisposeCount);
        }
        finally
        {
            fixture.Pending.TrySetResult();
            await ObserveAsync(dispose);
        }
    }

    [Theory]
    [InlineData("command-gate", false, false)]
    [InlineData("command-gate", false, true)]
    [InlineData("command-gate", true, false)]
    [InlineData("command-gate", true, true)]
    [InlineData("release", false, false)]
    [InlineData("release", false, true)]
    [InlineData("release", true, false)]
    [InlineData("release", true, true)]
    public async Task BlockingProviderCallback_CannotHoldDeadlineOrPrematurelyDisposeItsToken(
        string phase, bool throwAfterUnblock, bool settleProviderBeforeUnblock)
    {
        using var unblock = new ManualResetEventSlim();
        var callbackEntered = NewCompletion();
        var callbackFinished = NewCompletion();
        using var fixture = new CleanupFixture(phase, () =>
        {
            callbackEntered.TrySetResult();
            try
            {
                if (!unblock.Wait(TimeSpan.FromSeconds(20)))
                    throw new TimeoutException("Callback watchdog expired.");
                if (throwAfterUnblock)
                    throw new InvalidOperationException("late cancellation callback failure");
            }
            finally
            {
                callbackFinished.TrySetResult();
            }
        });
        var dispose = fixture.Lease.DisposeAsync().AsTask();
        Task? delivery = null;
        try
        {
            await fixture.Entered.Task.WaitAsync(Watchdog);
            delivery = Task.Factory.StartNew(fixture.Time.Expire, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await callbackEntered.Task.WaitAsync(Watchdog);
            // A provider callback must not retain the timer thread, regardless of registration order.
            await delivery.WaitAsync(Watchdog);
            var timeout = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose.WaitAsync(Watchdog));
            Assert.Equal(phase, timeout.Phase);
            Assert.Equal(CustodyWindow, timeout.CleanupTimeout);
            Assert.Equal(1, fixture.Session.AbortCount);
            Assert.Equal(0, fixture.Session.DisposeCount);
            Assert.Equal(phase == "release" ? 1 : 0, fixture.Session.ReleaseCount);
            Assert.Equal(phase == "release" ? 1 : 0, fixture.Gate.ReleaseCount);
            Assert.True(fixture.ProviderToken.IsCancellationRequested);
            Assert.Same(timeout, await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => fixture.Lease.DisposeAsync().AsTask()));
            if (settleProviderBeforeUnblock)
            {
                fixture.Pending.TrySetResult();
                await fixture.ProviderSettled.Task.WaitAsync(Watchdog);
            }
            Assert.False(callbackFinished.Task.IsCompleted);
            Assert.NotNull(fixture.ProviderToken.WaitHandle);
            unblock.Set();
            await callbackFinished.Task.WaitAsync(Watchdog);
            Assert.Same(timeout, await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => fixture.Lease.DisposeAsync().AsTask()));
        }
        finally
        {
            unblock.Set();
            fixture.Pending.TrySetResult();
            if (delivery is not null)
                await ObserveAsync(delivery);
            await ObserveAsync(dispose);
        }
    }

    [Theory]
    [InlineData("command-gate")]
    [InlineData("release")]
    public async Task SuccessfulCleanup_DoesNotCancelProviderOrRetainItsToken(string phase)
    {
        var callbacks = 0;
        using var fixture = new CleanupFixture(phase, () => Interlocked.Increment(ref callbacks));
        var dispose = fixture.Lease.DisposeAsync().AsTask();
        await fixture.Entered.Task.WaitAsync(Watchdog);
        fixture.Pending.TrySetResult();
        await dispose.WaitAsync(Watchdog);
        fixture.Time.Expire();
        Assert.Equal(0, Volatile.Read(ref callbacks));
        Assert.False(fixture.ProviderToken.IsCancellationRequested);
        Assert.Throws<ObjectDisposedException>(() => fixture.ProviderToken.WaitHandle);
        Assert.Equal(0, fixture.Session.AbortCount);
        Assert.Equal(1, fixture.Session.ReleaseCount);
        Assert.Equal(1, fixture.Session.DisposeCount);
        Assert.Equal(1, fixture.Gate.ReleaseCount);
    }

    private static TaskCompletionSource NewCompletion() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task ObserveAsync(Task task)
    {
        try { await task.WaitAsync(Watchdog); }
        catch (ProjectLockCleanupTimeoutException) { }
        catch (AggregateException) { } // Only the old implementation lets timer callback faults escape.
    }

    private sealed class CleanupFixture : IDisposable
    {
        private CancellationTokenRegistration _registration;
        public TaskCompletionSource Entered { get; } = NewCompletion();
        public TaskCompletionSource Pending { get; } = NewCompletion();
        public TaskCompletionSource ProviderSettled { get; } = NewCompletion();
        public ManualDeadlineTimeProvider Time { get; } = new();
        public TestSession Session { get; } = new();
        public TestGate Gate { get; } = new();
        public CancellationToken ProviderToken { get; private set; }
        public SqlServerProjectLockLease Lease { get; }

        public CleanupFixture(string phase, Action callback)
        {
            async Task HoldAsync(CancellationToken token)
            {
                ProviderToken = token;
                _registration = token.Register(callback);
                Entered.TrySetResult();
                try { await Pending.Task; }
                finally { ProviderSettled.TrySetResult(); }
            }
            if (phase == "command-gate") Gate.WaitOperation = HoldAsync;
            else Session.ReleaseOperation = HoldAsync;
            Lease = new SqlServerProjectLockLease(Session, "coding-agent:test:cleanup-callback-isolation",
                TimeSpan.FromHours(1), CustodyWindow, Gate,
                new BoundedLongRunningSqlServerProjectLockCleanupDispatcher(2), Time);
        }

        public void Dispose() => _registration.Dispose();
    }

    private sealed class TestGate : ISqlServerProjectLockCommandGate
    {
        private int _releaseCount;
        public int ReleaseCount => Volatile.Read(ref _releaseCount);
        public Func<CancellationToken, Task> WaitOperation { get; set; } = _ => Task.CompletedTask;
        public Task WaitAsync(CancellationToken cancellationToken) => WaitOperation(cancellationToken);
        public void Release() => Interlocked.Increment(ref _releaseCount);
    }

    private sealed class TestSession : ISqlServerProjectLockSession
    {
        private int _abortCount;
        private int _releaseCount;
        private int _disposeCount;
        public int AbortCount => Volatile.Read(ref _abortCount);
        public int ReleaseCount => Volatile.Read(ref _releaseCount);
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool IsOpen { get; private set; } = true;
        public event Action? ConnectionLost { add { } remove { } }
        public Func<CancellationToken, Task> ReleaseOperation { get; set; } = _ => Task.CompletedTask;
        public Task ProbeOwnershipAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _releaseCount);
            return ReleaseOperation(cancellationToken);
        }
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            IsOpen = false;
            return ValueTask.CompletedTask;
        }
        public void Abort()
        {
            Interlocked.Increment(ref _abortCount);
            IsOpen = false;
        }
    }

    private sealed class ManualDeadlineTimeProvider : TimeProvider
    {
        private long _timestamp;
        private ManualTimer? _timer;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _timestamp);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(CustodyWindow, dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            Assert.Null(_timer);
            return _timer = new ManualTimer(callback, state);
        }
        public void Expire()
        {
            Interlocked.Exchange(ref _timestamp, CustodyWindow.Ticks);
            Assert.NotNull(_timer);
            _timer.Fire();
        }
        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private int _disposed;
            public void Fire() { if (Volatile.Read(ref _disposed) == 0) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
