using System.Collections.Concurrent;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class ReadinessDeadlineOwnershipTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(HealthStatus.Healthy)]
    [InlineData(HealthStatus.Degraded)]
    [InlineData(HealthStatus.Unhealthy)]
    public async Task SettledReport_ReleasesTimerBeforeReopeningAdmission(HealthStatus status)
    {
        using var clock = new TrackingClock();
        using var lifetime = new Lifetime();
        var runner = new Runner(_ => Task.FromResult(Report(status)));
        using var coordinator = Create(runner, clock, lifetime);
        var report = await coordinator.CheckAsync().WaitAsync(TestTimeout);
        await WaitUntil(() => !coordinator.ExecutionInFlight);
        Assert.Equal(status, report.Status);
        Assert.Equal(1, clock.Created);
        Assert.Equal(0, clock.Active);
        Assert.Equal(1, clock.Timers.Single().DisposeCalls);
        Assert.False(runner.Token.IsCancellationRequested);
        Assert.Equal(TimeSpan.FromSeconds(6), clock.Timers.Single().DueTime);
        Assert.Equal(Timeout.InfiniteTimeSpan, clock.Timers.Single().Period);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRunner_StillReleasesItsTimer(bool synchronous)
    {
        using var clock = new TrackingClock();
        using var lifetime = new Lifetime();
        var runner = new Runner(_ => synchronous
            ? throw new InvalidOperationException("private-runner-value")
            : Task.FromException<HealthReport>(new InvalidOperationException("private-runner-value")));
        using var coordinator = Create(runner, clock, lifetime);
        var report = await coordinator.CheckAsync().WaitAsync(TestTimeout);
        await WaitUntil(() => !coordinator.ExecutionInFlight);
        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.DoesNotContain("private-runner-value", report.Entries.Values.Single().Description!);
        Assert.Equal(0, clock.Active);
        Assert.Equal(1, clock.Timers.Single().DisposeCalls);
    }

    [Fact]
    public async Task RepeatedFastFlights_HaveNoCumulativeTimerRetention()
    {
        using var clock = new TrackingClock();
        using var lifetime = new Lifetime();
        var runner = new Runner(_ => Task.FromResult(Report()));
        using var coordinator = Create(runner, clock, lifetime);
        for (var i = 0; i < 128; i++)
        {
            Assert.Equal(HealthStatus.Healthy, (await coordinator.CheckAsync().WaitAsync(TestTimeout)).Status);
            await WaitUntil(() => !coordinator.ExecutionInFlight);
            Assert.Equal(0, clock.Active);
        }
        Assert.Equal(128, runner.Calls);
        Assert.Equal(128, clock.Created);
        Assert.Equal(1, clock.MaximumActive);
        Assert.All(clock.Timers, timer => Assert.Equal(1, timer.DisposeCalls));
    }

    [Fact]
    public async Task SharedWaiters_OwnOneTimerAndDoNotCancelRunnerOnSuccess()
    {
        var release = new TaskCompletionSource<HealthReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clock = new TrackingClock();
        using var lifetime = new Lifetime();
        var runner = new Runner(_ => release.Task);
        using var coordinator = Create(runner, clock, lifetime);
        try
        {
            var requests = Enumerable.Range(0, 32).Select(_ => coordinator.CheckAsync()).ToArray();
            await runner.Started.Task.WaitAsync(TestTimeout);
            Assert.Equal(32, coordinator.ActiveWaiterCount);
            Assert.Equal(1, clock.Created);
            Assert.Equal(1, clock.Active);
            var expected = Report();
            release.TrySetResult(expected);
            var reports = await Task.WhenAll(requests).WaitAsync(TestTimeout);
            Assert.All(reports, report => Assert.Same(expected, report));
            await WaitUntil(() => !coordinator.ExecutionInFlight);
            Assert.Equal(0, clock.Active);
            Assert.Equal(0, coordinator.ActiveWaiterCount);
            Assert.False(runner.Token.IsCancellationRequested);
        }
        finally { release.TrySetResult(Report()); }
    }

    [Fact]
    public async Task CallerCancellation_DoesNotRetireSharedDeadlineEarly()
    {
        var release = new TaskCompletionSource<HealthReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clock = new TrackingClock();
        using var lifetime = new Lifetime();
        using var caller = new CancellationTokenSource();
        var runner = new Runner(_ => release.Task);
        using var coordinator = Create(runner, clock, lifetime);
        try
        {
            var cancelled = coordinator.CheckAsync(caller.Token);
            await runner.Started.Task.WaitAsync(TestTimeout);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.Equal(1, clock.Active);
            Assert.Equal(0, clock.Timers.Single().DisposeCalls);
            Assert.False(runner.Token.IsCancellationRequested);
            var replacement = coordinator.CheckAsync();
            release.TrySetResult(Report());
            Assert.Equal(HealthStatus.Healthy, (await replacement.WaitAsync(TestTimeout)).Status);
            await WaitUntil(() => !coordinator.ExecutionInFlight);
            Assert.Equal(1, runner.Calls);
            Assert.Equal(0, clock.Active);
        }
        finally { release.TrySetResult(Report()); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadlineOrStopping_RetainsPhysicalSlotAndEventuallyReleasesTimer(bool stopping)
    {
        var release = new TaskCompletionSource<HealthReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clock = new TrackingClock();
        using var lifetime = new Lifetime();
        var runner = new Runner(_ => release.Task);
        using var coordinator = Create(runner, clock, lifetime);
        try
        {
            var request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TestTimeout);
            if (stopping) lifetime.StopApplication();
            else { clock.Advance(TimeSpan.FromSeconds(6)); clock.Fire(); }
            Assert.Equal(HealthStatus.Unhealthy, (await request.WaitAsync(TestTimeout)).Status);
            Assert.True(coordinator.ExecutionInFlight);
            Assert.True(runner.Token.IsCancellationRequested);
            Assert.Equal(1, runner.Calls);
            release.TrySetResult(Report());
            await WaitUntil(() => !coordinator.ExecutionInFlight);
            Assert.Equal(0, clock.Active);
            Assert.Equal(1, clock.Timers.Single().DisposeCalls);
        }
        finally { release.TrySetResult(Report()); }
    }

    [Theory]
    [InlineData(CleanupMode.BlockSynchronously)]
    [InlineData(CleanupMode.BlockAsynchronously)]
    public async Task BlockedTimerCleanup_DoesNotBlockOriginalReportOrReplayHealthy(CleanupMode mode)
    {
        using var clock = new TrackingClock(mode);
        using var lifetime = new Lifetime();
        var runner = new Runner(_ => Task.FromResult(Report()));
        using var coordinator = Create(runner, clock, lifetime);
        try
        {
            var first = await coordinator.CheckAsync().WaitAsync(TestTimeout);
            Assert.Equal(HealthStatus.Healthy, first.Status);
            await clock.CleanupEntered.Task.WaitAsync(TestTimeout);
            Assert.True(coordinator.ExecutionInFlight);
            var next = await Task.WhenAll(Enumerable.Range(0, 128).Select(_ => coordinator.CheckAsync()))
                .WaitAsync(TestTimeout);
            Assert.All(next, report =>
            {
                Assert.Equal(HealthStatus.Unhealthy, report.Status);
                Assert.Equal("Readiness aggregate failed closed.", report.Entries["readiness-coordinator"].Description);
                Assert.NotSame(first, report);
            });
            Assert.Equal(1, runner.Calls);
            Assert.Equal(1, clock.Created);
            Assert.Equal(0, coordinator.ActiveWaiterCount);
            Assert.False(runner.Token.IsCancellationRequested);
            clock.Fire(); // A racing deadline callback must not replace the settled result.
            Assert.Equal(HealthStatus.Healthy, first.Status);
        }
        finally { clock.ReleaseCleanup(); }
        await WaitUntil(() => !coordinator.ExecutionInFlight);
        Assert.Equal(0, clock.Active);
        Assert.Equal(HealthStatus.Healthy, (await coordinator.CheckAsync().WaitAsync(TestTimeout)).Status);
        await WaitUntil(() => !coordinator.ExecutionInFlight);
        Assert.Equal(2, runner.Calls);
        Assert.Equal(0, clock.Active);
        Assert.All(clock.Timers, timer => Assert.Equal(1, timer.DisposeCalls));
    }

    [Theory]
    [InlineData(CleanupMode.ThrowSynchronously)]
    [InlineData(CleanupMode.ThrowAsynchronously)]
    public async Task FailedTimerCleanup_FailsClosedWithoutRetryOrNewTimer(CleanupMode mode)
    {
        using var clock = new TrackingClock(mode);
        using var lifetime = new Lifetime();
        var runner = new Runner(_ => Task.FromResult(Report()));
        using var coordinator = Create(runner, clock, lifetime);
        Assert.Equal(HealthStatus.Healthy, (await coordinator.CheckAsync().WaitAsync(TestTimeout)).Status);
        await clock.CleanupEntered.Task.WaitAsync(TestTimeout);
        await Task.Delay(50);
        var reports = await Task.WhenAll(Enumerable.Range(0, 128).Select(_ => coordinator.CheckAsync())).WaitAsync(TestTimeout);
        Assert.All(reports, report => Assert.Equal(HealthStatus.Unhealthy, report.Status));
        Assert.True(coordinator.ExecutionInFlight);
        Assert.Equal(1, runner.Calls);
        Assert.Equal(1, clock.Created);
        Assert.Equal(1, clock.Timers.Single().DisposeCalls);
        Assert.Equal(0, coordinator.ActiveWaiterCount);
    }

    [Fact]
    public async Task ApplicationStoppingDuringCleanup_RemainsPermanentlyClosed()
    {
        using var clock = new TrackingClock(CleanupMode.BlockAsynchronously);
        using var lifetime = new Lifetime();
        var runner = new Runner(_ => Task.FromResult(Report()));
        using var coordinator = Create(runner, clock, lifetime);
        try
        {
            Assert.Equal(HealthStatus.Healthy, (await coordinator.CheckAsync().WaitAsync(TestTimeout)).Status);
            await clock.CleanupEntered.Task.WaitAsync(TestTimeout);
            lifetime.StopApplication();
            var stopped = await coordinator.CheckAsync().WaitAsync(TestTimeout);
            Assert.Equal(AgentReadinessCoordinator.ApplicationStoppingDescription,
                stopped.Entries["readiness-coordinator"].Description);
        }
        finally { clock.ReleaseCleanup(); }
        await WaitUntil(() => !coordinator.ExecutionInFlight);
        Assert.Equal(HealthStatus.Unhealthy, (await coordinator.CheckAsync()).Status);
        Assert.Equal(1, runner.Calls);
        Assert.Equal(0, clock.Active);
    }

    private static AgentReadinessCoordinator Create(Runner runner, TimeProvider clock, Lifetime lifetime) =>
        new(runner, new AgentReadinessOptions { HardDeadlineSeconds = 6, MaximumConcurrentWaiters = 256 },
            clock, NullLogger<AgentReadinessCoordinator>.Instance, lifetime);

    private static HealthReport Report(HealthStatus status = HealthStatus.Healthy) =>
        new(new Dictionary<string, HealthReportEntry>(), status, TimeSpan.Zero);

    private static async Task WaitUntil(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (!predicate()) await Task.Delay(1, timeout.Token);
    }

    private sealed class Runner(Func<CancellationToken, Task<HealthReport>> run) : IAgentReadinessCheckRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public CancellationToken Token { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Token = cancellationToken;
            Started.TrySetResult();
            return run(cancellationToken);
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() => _stopping.Dispose();
    }

    public enum CleanupMode { Normal, BlockSynchronously, BlockAsynchronously, ThrowSynchronously, ThrowAsynchronously }

    private sealed class TrackingClock(CleanupMode mode = CleanupMode.Normal) : TimeProvider, IDisposable
    {
        private long _timestamp;
        private readonly ManualResetEventSlim _synchronousRelease = new();
        private readonly TaskCompletionSource _asynchronousRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<TrackedTimer> Timers { get; } = new();
        public TaskCompletionSource CleanupEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Created => Timers.Count;
        public int Active => Timers.Count(timer => !timer.Released);
        public int MaximumActive { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _timestamp, elapsed.Ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TrackedTimer(this, callback, state, dueTime, period);
            Timers.Enqueue(timer);
            MaximumActive = Math.Max(MaximumActive, Active);
            return timer;
        }
        public void Fire() { foreach (var timer in Timers) timer.Fire(); }
        public void ReleaseCleanup() { _synchronousRelease.Set(); _asynchronousRelease.TrySetResult(); }
        public void Dispose()
        {
            ReleaseCleanup();
            // No actual system timers are allocated by this fake. Do not simulate callbacks during
            // fixture cleanup: assertions concern explicit provider ownership, not fake GC behavior.
        }
        private ValueTask Release(TrackedTimer timer)
        {
            CleanupEntered.TrySetResult();
            if (mode == CleanupMode.BlockSynchronously) _synchronousRelease.Wait();
            if (mode == CleanupMode.ThrowSynchronously) throw new InvalidOperationException("private-timer-value");
            if (mode == CleanupMode.ThrowAsynchronously)
                return new ValueTask(Task.FromException(new InvalidOperationException("private-timer-value")));
            if (mode == CleanupMode.BlockAsynchronously) return new ValueTask(ReleaseLater(timer));
            timer.MarkReleased();
            return ValueTask.CompletedTask;
        }
        private async Task ReleaseLater(TrackedTimer timer)
        {
            await _asynchronousRelease.Task;
            timer.MarkReleased();
        }
        public sealed class TrackedTimer(TrackingClock owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) : ITimer
        {
            private int _released, _fired, _disposeCalls;
            public TimeSpan DueTime => dueTime;
            public TimeSpan Period => period;
            public int DisposeCalls => Volatile.Read(ref _disposeCalls);
            public bool Released => Volatile.Read(ref _released) != 0;
            public void MarkReleased() => Volatile.Write(ref _released, 1);
            public void Fire()
            {
                if (!Released && Interlocked.Exchange(ref _fired, 1) == 0) callback(state);
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _disposeCalls);
                return owner.Release(this);
            }
        }
    }
}
