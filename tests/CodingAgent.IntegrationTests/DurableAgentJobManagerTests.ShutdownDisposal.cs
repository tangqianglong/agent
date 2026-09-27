using System.Collections.Concurrent;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    [Theory]
    [InlineData(0, false, true)]
    [InlineData(9999, false, true)]
    [InlineData(10000, false, false)]
    [InlineData(10000, true, false)]
    [InlineData(10001, true, false)]
    [InlineData(-1, false, false)]
    public async Task Dispose_ActiveRunSettlementRetainsOnlyTheOriginalLeaseBudget(
        int elapsedMilliseconds, bool dispatchDeadline, bool mayRequeue)
    {
        var clock = new ShutdownDisposalClock();
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new UncooperativeOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services, store, "dispose-lease-budget-node", heartbeatSeconds: 30,
            shutdownDrainSeconds: 30, shutdownFinalizationReserveSeconds: 30,
            timeProvider: clock);
        Task? stop = null;
        try
        {
            await manager.StartAsync(CancellationToken.None);
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stop = manager.StopAsync(CancellationToken.None);
            Assert.False(stop.IsCompleted);

            manager.Dispose();
            await stop.WaitAsync(TimeSpan.FromSeconds(3));
            await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, clock.LiveTimers);
            Assert.Equal(0, store.RenewLeaseCalls);
            var savedBeforeSettlement = store.SaveLeasedCalls;

            clock.Advance(TimeSpan.FromMilliseconds(elapsedMilliseconds), dispatchDeadline);
            if (dispatchDeadline)
            {
                // Even an orchestrator that never settles must not retain an expired timer.
                await WaitUntilAsync(() => clock.LiveTimers == 0, TimeSpan.FromSeconds(3));
                Assert.Equal(1, ReadPrivateInt(manager, "_activeWorkerExecutions"));
            }
            orchestrator.Release(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await WaitUntilAsync(
                () => ReadPrivateInt(manager, "_activeWorkerExecutions") == 0,
                TimeSpan.FromSeconds(3));

            var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(mayRequeue ? AgentJobStatus.Queued : AgentJobStatus.Running, persisted.Job.Status);
            Assert.Equal(mayRequeue, store.HasEvent(created.JobId, "job.interrupted"));
            Assert.Equal(!mayRequeue, store.HasActiveLease(created.JobId));
            Assert.Equal(savedBeforeSettlement + (mayRequeue ? 1 : 0), store.SaveLeasedCalls);
            Assert.Equal(0, store.FailedSaveLeasedCalls);
            Assert.Equal(0, store.RenewLeaseCalls);
            Assert.Equal(0, clock.LiveTimers);
            Assert.False(persisted.Job.IsTerminal);
        }
        finally
        {
            orchestrator.Release(new AgentRunResult { Status = AgentRunStatus.Succeeded });
            manager.Dispose();
            if (stop is not null) await stop.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitUntilAsync(
                () => ReadPrivateInt(manager, "_activeWorkerExecutions") == 0,
                TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task Dispose_ActiveRunSettlementCannotOverwriteAReplacementWorkersFence()
    {
        var clock = new ShutdownDisposalClock();
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new UncooperativeOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services, store, "dispose-losing-worker", heartbeatSeconds: 30,
            shutdownDrainSeconds: 30, shutdownFinalizationReserveSeconds: 30,
            timeProvider: clock);
        Task? stop = null;
        try
        {
            await manager.StartAsync(CancellationToken.None);
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stop = manager.StopAsync(CancellationToken.None);
            manager.Dispose();
            await stop.WaitAsync(TimeSpan.FromSeconds(3));
            await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, clock.LiveTimers);

            store.ExpireLease(created.JobId);
            var winner = store.ForceTakeover(created.JobId, "dispose-winning-worker", TimeSpan.FromSeconds(10));
            winner.Snapshot.Job.Status = AgentJobStatus.Succeeded;
            winner.Snapshot.Job.RunStatus = AgentRunStatus.Succeeded;
            winner.Snapshot.Job.CompletedAt = DateTimeOffset.UtcNow;
            winner.Snapshot.Job.CurrentMessage = "replacement worker completed after disposal";
            Assert.True(await store.SaveLeasedAsync(
                winner.Snapshot, winner.LeaseOwner, winner.FencingToken,
                releaseLease: true, CancellationToken.None));
            var failuresBeforeSettlement = store.FailedSaveLeasedCalls;

            orchestrator.Release(new AgentRunResult { Status = AgentRunStatus.Succeeded });
            await WaitUntilAsync(
                () => ReadPrivateInt(manager, "_activeWorkerExecutions") == 0,
                TimeSpan.FromSeconds(3));
            var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(AgentJobStatus.Succeeded, persisted.Job.Status);
            Assert.Equal("replacement worker completed after disposal", persisted.Job.CurrentMessage);
            Assert.False(store.HasEvent(created.JobId, "job.interrupted"));
            Assert.Equal(failuresBeforeSettlement + 1, store.FailedSaveLeasedCalls);
            Assert.Equal(0, store.RenewLeaseCalls);
            Assert.Equal(0, clock.LiveTimers);
        }
        finally
        {
            orchestrator.Release(new AgentRunResult { Status = AgentRunStatus.Succeeded });
            manager.Dispose();
            if (stop is not null) await stop.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitUntilAsync(
                () => ReadPrivateInt(manager, "_activeWorkerExecutions") == 0,
                TimeSpan.FromSeconds(3));
        }
    }

    private sealed class ShutdownDisposalClock : TimeProvider
    {
        private long _timestamp = TimeSpan.TicksPerDay;
        private readonly ConcurrentBag<DeadlineTimer> _timers = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public int LiveTimers => _timers.Count(timer => !timer.IsDisposed);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new DeadlineTimer(this, callback, state);
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan elapsed, bool dispatchDeadline)
        {
            Interlocked.Add(ref _timestamp, elapsed.Ticks);
            if (dispatchDeadline)
                foreach (var timer in _timers) timer.FireIfDue();
        }

        private sealed class DeadlineTimer(ShutdownDisposalClock clock, TimerCallback callback, object? state) : ITimer
        {
            private readonly object _sync = new();
            private long _due = long.MaxValue;
            private bool _disposed;
            public bool IsDisposed { get { lock (_sync) return _disposed; } }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                lock (_sync)
                {
                    if (_disposed) return false;
                    _due = dueTime == Timeout.InfiniteTimeSpan
                        ? long.MaxValue : clock.GetTimestamp() + dueTime.Ticks;
                    return true;
                }
            }

            public void FireIfDue()
            {
                lock (_sync)
                {
                    if (_disposed || clock.GetTimestamp() < _due) return;
                    _due = long.MaxValue;
                }
                callback(state);
            }

            public void Dispose() { lock (_sync) _disposed = true; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
