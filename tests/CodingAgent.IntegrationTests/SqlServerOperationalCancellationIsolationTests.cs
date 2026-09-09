using CodingAgent.Api.Coordination;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerOperationalCancellationIsolationTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CustodyWindow = TimeSpan.FromMilliseconds(200);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BlockedProbeCancellation_CannotPreventCustodyTimeout(
        bool monitorProbe, bool throwAfterUnblock)
    {
        using var fixture = new ProbeFixture(monitorProbe, throwAfterUnblock);
        await fixture.StartAsync();
        var dispose = fixture.Lease.DisposeAsync().AsTask();
        try
        {
            await fixture.CallbackEntered.Task.WaitAsync(Watchdog);
            if (!monitorProbe)
                await fixture.Gate.CleanupWaitEntered.Task.WaitAsync(Watchdog);
            fixture.Time.Expire();
            // The same single 200ms custody window must include operational cancellation,
            // not start being enforceable only after arbitrary provider callbacks return.
            var timeout = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose.WaitAsync(Watchdog));
            Assert.Equal(monitorProbe ? "monitor" : "command-gate", timeout.Phase);
            Assert.Equal(CustodyWindow, timeout.CleanupTimeout);
            Assert.True(fixture.Lease.LeaseLostToken.IsCancellationRequested);
            Assert.False(fixture.CallbackFinished.Task.IsCompleted);
            Assert.True(fixture.Session.ProviderToken.IsCancellationRequested);
            Assert.NotNull(fixture.Session.ProviderToken.WaitHandle);
            Assert.Equal(1, fixture.Session.AbortCount);
            Assert.Equal(0, fixture.Session.ReleaseCount);
            Assert.Equal(0, fixture.Session.DisposeCount);
            Assert.Same(timeout, await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => fixture.Lease.DisposeAsync().AsTask()));
            fixture.Unblock.Set();
            await fixture.CallbackFinished.Task.WaitAsync(Watchdog);
            Assert.Same(timeout, await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => fixture.Lease.DisposeAsync().AsTask()));
        }
        finally
        {
            await fixture.FinishAsync(dispose);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConnectionLoss_ReturnsAndPublishesLossWhileProbeCancellationIsBlocked(
        bool monitorProbe, bool throwAfterUnblock)
    {
        using var fixture = new ProbeFixture(monitorProbe, throwAfterUnblock);
        await fixture.StartAsync();
        var trigger = Task.Factory.StartNew(fixture.Session.RaiseConnectionLost,
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await fixture.CallbackEntered.Task.WaitAsync(Watchdog);
            await trigger.WaitAsync(Watchdog);
            Assert.True(fixture.Lease.LeaseLostToken.IsCancellationRequested);
            Assert.False(fixture.CallbackFinished.Task.IsCompleted);
            var lost = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => fixture.Lease.EnsureActiveAsync(CancellationToken.None).AsTask());
            Assert.Null(lost.InnerException);
            Assert.Equal(1, fixture.Session.ProbeCount);
            Assert.Equal(0, fixture.Session.ReleaseCount);
        }
        finally
        {
            fixture.Unblock.Set();
            await trigger.WaitAsync(Watchdog);
            await fixture.FinishAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MonitorProbeFailure_PreservesCauseAndCleansUpWithoutWaitingForItsCallback(
        bool throwAfterUnblock)
    {
        var cause = new IOException("ownership probe failed");
        using var fixture = new ProbeFixture(true, throwAfterUnblock, probeFailure: cause);
        await fixture.StartAsync();
        try
        {
            await fixture.CallbackEntered.Task.WaitAsync(Watchdog);
            await fixture.PublicLoss.Task.WaitAsync(Watchdog);
            var lost = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => fixture.Lease.EnsureActiveAsync(CancellationToken.None).AsTask());
            Assert.Same(cause, lost.InnerException);
            await fixture.Lease.DisposeAsync().AsTask().WaitAsync(Watchdog);
            Assert.False(fixture.CallbackFinished.Task.IsCompleted);
            Assert.NotNull(fixture.Session.ProviderToken.WaitHandle);
            Assert.Equal(0, fixture.Session.AbortCount);
            Assert.Equal(1, fixture.Session.ReleaseCount);
            Assert.Equal(1, fixture.Session.DisposeCount);
        }
        finally
        {
            await fixture.FinishAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CooperativeCallback_LossIsFailClosedBeforeConnectionDispatchReturns(bool monitorProbe)
    {
        using var fixture = new ProbeFixture(monitorProbe, false, blockCallback: false);
        await fixture.StartAsync();
        try
        {
            fixture.Session.RaiseConnectionLost();
            Assert.True(fixture.Lease.LeaseLostToken.IsCancellationRequested);
            if (monitorProbe)
                Assert.True(fixture.Session.ProviderToken.IsCancellationRequested);
            await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => fixture.Lease.EnsureActiveAsync(CancellationToken.None).AsTask());
            await fixture.CallbackFinished.Task.WaitAsync(Watchdog);
            Assert.Equal(1, fixture.Session.ProbeCount);
        }
        finally
        {
            await fixture.FinishAsync();
        }
        Assert.Equal(0, fixture.Session.AbortCount);
        Assert.Equal(1, fixture.Session.ReleaseCount);
        Assert.Equal(1, fixture.Session.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LossCancellation_KeepsTrustedGateCancellationOnInitiatingThread(bool monitorProbe)
    {
        using var fixture = new ProbeFixture(monitorProbe, false);
        await fixture.StartAsync();
        var callbackThread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = fixture.Gate.OperationalToken.Register(
            () => callbackThread.TrySetResult(Environment.CurrentManagedThreadId));
        var trigger = Task.Factory.StartNew(() =>
        {
            var initiatingThread = Environment.CurrentManagedThreadId;
            fixture.Session.RaiseConnectionLost();
            return initiatingThread;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await fixture.CallbackEntered.Task.WaitAsync(Watchdog);
            var initiatingThread = await trigger.WaitAsync(Watchdog);
            // Native gate/timer cancellation must still begin without a ThreadPool worker;
            // only arbitrary provider callbacks belong on asynchronous cancellation delivery.
            Assert.Equal(initiatingThread, await callbackThread.Task.WaitAsync(Watchdog));
            Assert.NotEqual(fixture.Gate.OperationalToken, fixture.Session.ProviderToken);
            Assert.True(fixture.Gate.OperationalToken.IsCancellationRequested);
            Assert.True(fixture.Lease.LeaseLostToken.IsCancellationRequested);
            Assert.False(fixture.CallbackFinished.Task.IsCompleted);
        }
        finally
        {
            fixture.Unblock.Set();
            await trigger.WaitAsync(Watchdog);
            await fixture.FinishAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustodyTimeout_RetainsProbeTokenAfterCallbackSettlesUntilProbeCompletes(bool monitorProbe)
    {
        using var fixture = new ProbeFixture(monitorProbe, false, blockCallback: false);
        await fixture.StartAsync();
        var dispose = fixture.Lease.DisposeAsync().AsTask();
        try
        {
            await fixture.CallbackFinished.Task.WaitAsync(Watchdog);
            if (!monitorProbe)
                await fixture.Gate.CleanupWaitEntered.Task.WaitAsync(Watchdog);
            fixture.Time.Expire();
            var timeout = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose.WaitAsync(Watchdog));
            Assert.Equal(monitorProbe ? "monitor" : "command-gate", timeout.Phase);
            Assert.False(fixture.Session.Pending.Task.IsCompleted);
            Assert.True(fixture.Session.ProviderToken.IsCancellationRequested);
            Assert.NotNull(fixture.Session.ProviderToken.WaitHandle);
            Assert.Equal(1, fixture.Session.AbortCount);
            Assert.Equal(0, fixture.Session.ReleaseCount);
            Assert.Equal(0, fixture.Session.DisposeCount);
            Assert.Same(timeout, await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => fixture.Lease.DisposeAsync().AsTask()));
        }
        finally
        {
            await fixture.FinishAsync(dispose);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SettledProbe_CanReleaseCustodyBeforeItsCancellationCallbackReturns(
        bool monitorProbe, bool throwAfterUnblock)
    {
        using var fixture = new ProbeFixture(monitorProbe, throwAfterUnblock);
        await fixture.StartAsync();
        var trigger = Task.Factory.StartNew(fixture.Session.RaiseConnectionLost,
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await fixture.CallbackEntered.Task.WaitAsync(Watchdog);
            await trigger.WaitAsync(Watchdog);
            fixture.Session.Pending.TrySetResult();
            await fixture.ObserveEnsureLossAsync();
            await fixture.Lease.DisposeAsync().AsTask().WaitAsync(Watchdog);
            Assert.False(fixture.CallbackFinished.Task.IsCompleted);
            Assert.NotNull(fixture.Session.ProviderToken.WaitHandle);
            Assert.Equal(0, fixture.Session.AbortCount);
            Assert.Equal(1, fixture.Session.ReleaseCount);
            Assert.Equal(1, fixture.Session.DisposeCount);
        }
        finally
        {
            fixture.Unblock.Set();
            await trigger.WaitAsync(Watchdog);
            await fixture.FinishAsync();
        }
    }

    private static TaskCompletionSource NewCompletion() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ProbeFixture : IDisposable
    {
        private readonly bool _monitorProbe;
        private readonly CancellationTokenRegistration _publicRegistration;
        private Task? _ensure;
        public ManualResetEventSlim Unblock { get; } = new();
        public TaskCompletionSource CallbackEntered { get; } = NewCompletion();
        public TaskCompletionSource CallbackFinished { get; } = NewCompletion();
        public TaskCompletionSource PublicLoss { get; } = NewCompletion();
        public DeadlineTimeProvider Time { get; } = new();
        public RecordingGate Gate { get; } = new();
        public ProbeSession Session { get; }
        public SqlServerProjectLockLease Lease { get; }

        public ProbeFixture(bool monitorProbe, bool throwAfterUnblock,
            Exception? probeFailure = null, bool blockCallback = true)
        {
            _monitorProbe = monitorProbe;
            Session = new ProbeSession(() =>
            {
                CallbackEntered.TrySetResult();
                try
                {
                    if (blockCallback && !Unblock.Wait(TimeSpan.FromSeconds(20)))
                        throw new TimeoutException("Provider callback watchdog expired.");
                    if (throwAfterUnblock)
                        throw new InvalidOperationException("operational cancellation callback failure");
                }
                finally
                {
                    CallbackFinished.TrySetResult();
                }
            }, probeFailure);
            Lease = new SqlServerProjectLockLease(Session, "coding-agent:test:operational-callback-isolation",
                monitorProbe ? TimeSpan.FromMilliseconds(10) : TimeSpan.FromHours(1), CustodyWindow,
                Gate,
                new BoundedLongRunningSqlServerProjectLockCleanupDispatcher(2), Time);
            _publicRegistration = Lease.LeaseLostToken.Register(() => PublicLoss.TrySetResult());
        }

        public async Task StartAsync()
        {
            if (!_monitorProbe)
                _ensure = Lease.EnsureActiveAsync(CancellationToken.None).AsTask();
            await Session.Entered.Task.WaitAsync(Watchdog);
        }

        public async Task ObserveEnsureLossAsync()
        {
            if (_ensure is not null)
                await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() => _ensure.WaitAsync(Watchdog));
        }

        public async Task FinishAsync(Task? dispose = null)
        {
            Unblock.Set();
            Session.Pending.TrySetResult();
            await CallbackFinished.Task.WaitAsync(Watchdog);
            if (_ensure is not null)
                await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() => _ensure.WaitAsync(Watchdog));
            try { await (dispose ?? Lease.DisposeAsync().AsTask()).WaitAsync(Watchdog); }
            catch (ProjectLockCleanupTimeoutException) { }
        }

        public void Dispose()
        {
            Unblock.Set();
            Session.Pending.TrySetResult();
            Session.Registration.Dispose();
            _publicRegistration.Dispose();
            Unblock.Dispose();
        }
    }

    private sealed class RecordingGate : ISqlServerProjectLockCommandGate
    {
        private readonly SemaphoreSlimProjectLockCommandGate _inner = new();
        private int _waitCount;
        public CancellationToken OperationalToken { get; private set; }
        public TaskCompletionSource CleanupWaitEntered { get; } = NewCompletion();
        public Task WaitAsync(CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref _waitCount);
            if (count == 1)
                OperationalToken = cancellationToken;
            var pending = _inner.WaitAsync(cancellationToken);
            if (count == 2)
                CleanupWaitEntered.TrySetResult();
            return pending;
        }
        public void Release() => _inner.Release();
    }

    private sealed class ProbeSession(Action callback, Exception? probeFailure) : ISqlServerProjectLockSession
    {
        private int _probeCount;
        private int _abortCount;
        private int _releaseCount;
        private int _disposeCount;
        public TaskCompletionSource Entered { get; } = NewCompletion();
        public TaskCompletionSource Pending { get; } = NewCompletion();
        public CancellationToken ProviderToken { get; private set; }
        public CancellationTokenRegistration Registration { get; private set; }
        public int ProbeCount => Volatile.Read(ref _probeCount);
        public int AbortCount => Volatile.Read(ref _abortCount);
        public int ReleaseCount => Volatile.Read(ref _releaseCount);
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool IsOpen { get; private set; } = true;
        public event Action? ConnectionLost;
        public Task ProbeOwnershipAsync(CancellationToken cancellationToken)
        {
            Assert.Equal(1, Interlocked.Increment(ref _probeCount));
            ProviderToken = cancellationToken;
            Registration = cancellationToken.Register(callback);
            Entered.TrySetResult();
            return probeFailure is null ? Pending.Task : Task.FromException(probeFailure);
        }
        public Task ReleaseAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _releaseCount);
            return Task.CompletedTask;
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
        public void RaiseConnectionLost() => ConnectionLost?.Invoke();
    }

    private sealed class DeadlineTimeProvider : TimeProvider
    {
        private long _timestamp;
        private DeadlineTimer? _timer;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _timestamp);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(CustodyWindow, dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            Assert.Null(_timer);
            return _timer = new DeadlineTimer(callback, state);
        }
        public void Expire()
        {
            Interlocked.Exchange(ref _timestamp, CustodyWindow.Ticks);
            Assert.NotNull(_timer);
            _timer.Fire();
        }
        private sealed class DeadlineTimer(TimerCallback callback, object? state) : ITimer
        {
            private int _disposed;
            public void Fire() { if (Volatile.Read(ref _disposed) == 0) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
