using System.Collections;
using System.Reflection;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    public static IEnumerable<object[]> LeaseRenewalSettlementCases()
    {
        foreach (var synchronous in new[] { false, true })
        foreach (var response in new[] { "renewed", "fault", "cancel" })
        foreach (var renewalFirst in new[] { false, true })
            yield return [synchronous, response, renewalFirst];
    }

    [Theory]
    [MemberData(nameof(LeaseRenewalSettlementCases))]
    public async Task LeaseRenewalSettlement_ExpiryRetiresTimerOnlyAfterBothOwnersSettle(
        bool synchronous, string response, bool renewalFirst)
    {
        var clock = new ShutdownDisposalClock();
        var store = new RenewalSettlementStore(synchronous);
        var orchestrator = new UncooperativeOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, "renewal-settlement", timeProvider: clock);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        try
        {
            await manager.StartAsync(CancellationToken.None);
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var jobs = Assert.IsAssignableFrom<IDictionary>(ReadPrivateFieldValue(manager, "_jobs"));
            var state = jobs[created.JobId];
            Assert.NotNull(state);
            var lease = ReadRenewalSettlementProperty(state, "LeaseDeadline");
            var cancellation = Assert.IsType<CancellationTokenSource>(
                ReadRenewalSettlementProperty(state, "Cancellation"));
            registration = cancellation.Token.Register(() =>
            {
                callbackEntered.TrySetResult();
                releaseCallback.Task.GetAwaiter().GetResult();
            });
            await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var savedBeforeExpiry = store.Inner.SaveLeasedCalls;

            clock.Advance(TimeSpan.FromSeconds(10), dispatchDeadline: true);
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(cancellation.IsCancellationRequested);
            Assert.Equal(1, clock.LiveTimers);
            Assert.False(store.Returned.Task.IsCompleted);

            if (renewalFirst)
            {
                store.Release(response);
                await store.Returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(ReadRenewalCancellationPending(lease));
                Assert.Equal(1, clock.LiveTimers);
                releaseCallback.TrySetResult();
            }
            else
            {
                releaseCallback.TrySetResult();
                // Wait for the manager's actual settlement under its lock, not just token
                // cancellation. This makes premature disposal a deterministic failure.
                await WaitUntilAsync(() => !ReadRenewalCancellationPending(lease), TimeSpan.FromSeconds(3));
                Assert.False(store.Returned.Task.IsCompleted);
                Assert.Equal(1, clock.LiveTimers);
                store.Release(response);
            }

            await store.Returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitUntilAsync(() => clock.LiveTimers == 0, TimeSpan.FromSeconds(3));
            // Resource settlement must neither await an uncooperative run nor revive its lease.
            Assert.Equal(1, ReadPrivateInt(manager, "_activeWorkerExecutions"));
            Assert.Equal(1, store.RenewalCalls);
            Assert.Equal(savedBeforeExpiry, store.Inner.SaveLeasedCalls);
            orchestrator.Release(new AgentRunResult { Status = AgentRunStatus.Succeeded });
            await WaitUntilAsync(() => ReadPrivateInt(manager, "_activeWorkerExecutions") == 0,
                TimeSpan.FromSeconds(3));
            var persisted = await store.Inner.LoadJobAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(AgentJobStatus.Running, persisted.Job.Status);
            Assert.Equal(savedBeforeExpiry, store.Inner.SaveLeasedCalls);
            Assert.Equal(0, store.Inner.FailedSaveLeasedCalls);
            Assert.False(store.Inner.HasEvent(created.JobId, "job.interrupted"));
        }
        finally
        {
            releaseCallback.TrySetResult();
            store.Release("renewed");
            orchestrator.Release(new AgentRunResult { Status = AgentRunStatus.Succeeded });
            await registration.DisposeAsync();
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(0, clock.LiveTimers);
    }

    private static object ReadRenewalSettlementProperty(object owner, string name)
    {
        var property = owner.GetType().GetProperty(name);
        Assert.NotNull(property);
        var value = property.GetValue(owner);
        Assert.NotNull(value);
        return value;
    }

    private static bool ReadRenewalCancellationPending(object lease)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var sync = lease.GetType().GetField("_syncRoot", flags);
        var pending = lease.GetType().GetField("_cancellationPending", flags);
        Assert.NotNull(sync);
        Assert.NotNull(pending);
        var gate = sync.GetValue(lease);
        Assert.NotNull(gate);
        lock (gate) return Assert.IsType<bool>(pending.GetValue(lease));
    }

    private sealed class RenewalSettlementStore(bool synchronous) : IAgentJobStore
    {
        private readonly TaskCompletionSource<AgentJobLeaseRenewalStatus> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _renewalCalls;
        public InMemoryDurableLeaseStore Inner { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RenewalCalls => Volatile.Read(ref _renewalCalls);
        public bool SupportsDistributedLeases => true;
        public Task InitializeAsync(CancellationToken token) => Inner.InitializeAsync(token);
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken token) => Inner.LoadAsync(token);
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken token) => Inner.SaveAsync(snapshot, token);
        public Task<AgentJobCreateResult> TryCreateIdempotentAsync(AgentJobSnapshot snapshot, int maximum,
            int attempts, CancellationToken token) => Inner.TryCreateIdempotentAsync(snapshot, maximum, attempts, token);
        public Task<AgentJobLease?> TryClaimNextAsync(string owner, TimeSpan duration, CancellationToken token) =>
            Inner.TryClaimNextAsync(owner, duration, token);
        public Task<bool> SaveLeasedAsync(AgentJobSnapshot snapshot, string owner, long fence,
            bool release, CancellationToken token) => Inner.SaveLeasedAsync(snapshot, owner, fence, release, token);
        public Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(Guid id, string owner, long fence,
            TimeSpan duration, CancellationToken token)
        {
            Interlocked.Increment(ref _renewalCalls);
            Entered.TrySetResult();
            if (!synchronous) return CompleteAsync();
            try { return Task.FromResult(_release.Task.GetAwaiter().GetResult()); }
            finally { Returned.TrySetResult(); }
        }
        private async Task<AgentJobLeaseRenewalStatus> CompleteAsync()
        {
            try { return await _release.Task; }
            finally { Returned.TrySetResult(); }
        }
        public void Release(string response)
        {
            if (response == "fault") _release.TrySetException(new IOException("Late renewal failure."));
            else _release.TrySetResult(response == "cancel"
                ? AgentJobLeaseRenewalStatus.CancellationRequested : AgentJobLeaseRenewalStatus.Renewed);
        }
    }
}
