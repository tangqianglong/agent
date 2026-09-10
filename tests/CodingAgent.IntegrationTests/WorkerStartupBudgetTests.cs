namespace CodingAgent.IntegrationTests;

public sealed class WorkerStartupBudgetTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(2);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutDuringInitialization_CancelsWriterAndStopsWaiting(bool cooperative)
    {
        var clock = new ManualClock();
        var write = Signal();
        var ready = Signal();
        CancellationToken observed = default;
        var pending = WorkerStartupBudget.InitializeAsync(token =>
        {
            observed = token;
            return cooperative ? write.Task.WaitAsync(token) : write.Task;
        }, ready.Task, Budget, clock);
        clock.Advance(Budget);
        try
        {
            Assert.True(await SettledAsync(pending), "Startup ignored its initialization deadline.");
            await Assert.ThrowsAsync<TimeoutException>(() => pending);
            Assert.True(observed.IsCancellationRequested);
            if (!cooperative) Assert.False(write.Task.IsCompleted);
            Assert.Equal(0, clock.ActiveTimers);
        }
        finally
        {
            // A deadline ends the wait, not custody of uncooperative I/O.
            write.TrySetResult();
            ready.TrySetResult();
            await ObserveAsync(pending);
        }
    }

    [Fact]
    public async Task DeadlineIsSharedBetweenInitializationAndReadiness()
    {
        var clock = new ManualClock();
        var write = Signal();
        var ready = Signal();
        var pending = WorkerStartupBudget.InitializeAsync(_ => write.Task, ready.Task, Budget, clock);
        clock.Advance(TimeSpan.FromSeconds(4));
        write.TrySetResult();
        clock.Advance(TimeSpan.FromSeconds(1));
        try
        {
            Assert.True(await SettledAsync(pending), "Readiness reset the startup budget.");
            await Assert.ThrowsAsync<TimeoutException>(() => pending);
        }
        finally
        {
            ready.TrySetResult();
            await ObserveAsync(pending);
        }
    }

    [Fact]
    public async Task ReadinessTimeout_UsesTheStartupDeadline()
    {
        var clock = new ManualClock();
        var ready = Signal();
        var pending = WorkerStartupBudget.InitializeAsync(_ => Task.CompletedTask, ready.Task, Budget, clock);
        clock.Advance(Budget);
        try
        {
            Assert.True(await SettledAsync(pending));
            await Assert.ThrowsAsync<TimeoutException>(() => pending);
            Assert.Equal(0, clock.ActiveTimers);
        }
        finally { ready.TrySetResult(); await ObserveAsync(pending); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlreadyCanceled_DoesNotInvokeInitialization(bool lifetimeCancellation)
    {
        using var lifetime = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        (lifetimeCancellation ? lifetime : caller).Cancel();
        var calls = 0;
        var clock = new ManualClock();
        var pending = WorkerStartupBudget.InitializeAsync(_ =>
        {
            calls++;
            return Task.CompletedTask;
        }, Task.CompletedTask, Budget, clock, lifetime.Token, caller.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, calls);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CancellationDuringStartup_IsPrompt(bool lifetimeCancellation, bool duringWriting)
    {
        using var lifetime = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var clock = new ManualClock();
        var write = Signal();
        var ready = Signal();
        CancellationToken observed = default;
        var pending = WorkerStartupBudget.InitializeAsync(token =>
        {
            observed = token;
            return duringWriting ? write.Task : Task.CompletedTask;
        }, ready.Task, Budget, clock, lifetime.Token, caller.Token);
        (lifetimeCancellation ? lifetime : caller).Cancel();
        try
        {
            Assert.True(await SettledAsync(pending), "Startup did not observe caller/lifetime cancellation.");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.True(observed.IsCancellationRequested);
            Assert.Equal(0, clock.ActiveTimers);
        }
        finally
        {
            write.TrySetResult();
            ready.TrySetResult();
            await ObserveAsync(pending);
        }
    }

    [Fact]
    public async Task SuccessfulStartup_DisposesItsDeadlineTimer()
    {
        var clock = new ManualClock();
        var write = Signal();
        var ready = Signal();
        var pending = WorkerStartupBudget.InitializeAsync(_ => write.Task, ready.Task, Budget, clock);
        clock.Advance(TimeSpan.FromSeconds(4));
        write.TrySetResult();
        ready.TrySetResult();
        await pending.WaitAsync(TestDeadline);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task InitializationFailure_IsPreservedWithoutWaitingForReadiness()
    {
        var error = new IOException("Synthetic initialization failure.");
        var clock = new ManualClock();
        var pending = WorkerStartupBudget.InitializeAsync(_ => Task.FromException(error), Signal().Task, Budget, clock);
        Assert.Same(error, await Record.ExceptionAsync(() => pending));
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task ReadinessFailure_IsPreserved()
    {
        var error = new InvalidOperationException("Synthetic readiness failure.");
        var clock = new ManualClock();
        var pending = WorkerStartupBudget.InitializeAsync(_ => Task.CompletedTask, Task.FromException(error), Budget, clock);
        Assert.Same(error, await Record.ExceptionAsync(() => pending));
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task InitializationCompletingAfterDeadline_CannotReportReady()
    {
        var clock = new ManualClock();
        var write = Signal();
        var pending = WorkerStartupBudget.InitializeAsync(_ => write.Task, Task.CompletedTask, Budget, clock);
        clock.Advance(Budget);
        write.TrySetResult();
        Assert.True(await SettledAsync(pending));
        await Assert.ThrowsAsync<TimeoutException>(() => pending);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task UnrelatedOperationCancellation_IsNotMisclassifiedAsStartupTimeout()
    {
        var error = new OperationCanceledException("Synthetic writer cancellation.");
        var clock = new ManualClock();
        var pending = WorkerStartupBudget.InitializeAsync(_ => Task.FromException(error), Task.CompletedTask, Budget, clock);
        Assert.Same(error, await Record.ExceptionAsync(() => pending));
        Assert.Equal(0, clock.ActiveTimers);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task<bool> SettledAsync(Task task) => await Task.WhenAny(task, Task.Delay(TestDeadline)) == task;
    private static async Task ObserveAsync(Task task)
    {
        try { await task.WaitAsync(TestDeadline); }
        catch (Exception) { }
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (_gate) return _ticks; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
        internal int ActiveTimers { get { lock (_gate) return _timers.Count(t => !t.Disposed && t.Due >= 0); } }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                var timer = new ManualTimer(this, callback, state);
                timer.Change(dueTime, period);
                _timers.Add(timer);
                return timer;
            }
        }
        internal void Advance(TimeSpan elapsed)
        {
            ManualTimer[] due;
            lock (_gate)
            {
                _ticks += elapsed.Ticks;
                due = _timers.Where(t => !t.Disposed && t.Due >= 0 && t.Due <= _ticks).ToArray();
                foreach (var timer in due) timer.Due = -1;
            }
            foreach (var timer in due) timer.Fire();
        }
        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            internal bool Disposed;
            internal long Due = -1;
            internal void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan) throw new InvalidOperationException("Only one-shot timers are expected.");
                lock (clock._gate)
                {
                    if (Disposed) return false;
                    Due = dueTime == Timeout.InfiniteTimeSpan ? -1 : clock._ticks + dueTime.Ticks;
                    return true;
                }
            }
            public void Dispose() { lock (clock._gate) { Disposed = true; Due = -1; } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
