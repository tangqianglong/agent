using System.Collections.Concurrent;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    public static IEnumerable<object[]> ClaimResponseAdmissionCases()
    {
        foreach (var path in new[] { "run", "recovery", "begin", "resume", "idempotent" })
        foreach (var asynchronous in new[] { false, true })
        foreach (var (age, wallHours) in new[]
        {
            (0, 0), (9999, 0), (10000, 0), (10001, 0), (-1, 0),
            (1, 24), (1, -24), (10000, -24)
        })
            yield return [path, age, wallHours, asynchronous];
    }

    [Theory]
    [MemberData(nameof(ClaimResponseAdmissionCases))]
    public async Task ClaimResponseAdmission_ChargesProviderLatencyBeforeAnyExecution(
        string path, int ageMilliseconds, int wallHours, bool asynchronous)
    {
        var inner = new InMemoryDurableLeaseStore();
        var job = await SeedClaimAdmissionJobAsync(inner, path);
        var clock = new ClaimAdmissionClock();
        var store = new ClaimAdmissionStore(inner, clock, path, ageMilliseconds, wallHours, asynchronous);
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(services, store, "claim-admission", timeProvider: clock);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            AgentRunJob? returned = null;
            var failure = await Record.ExceptionAsync(async () =>
            {
                if (path is "run" or "recovery")
                    await store.NextPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
                else if (path == "idempotent")
                {
                    var submitted = await manager.ApproveAsync(job.JobId, ApprovalIntegrationMode.CherryPick,
                        "claim-admission-key", AgentResourceOwner.LocalDevelopment, CancellationToken.None);
                    Assert.Equal(AgentJobDecisionDisposition.Submitted, submitted.Disposition);
                    returned = submitted.Job;
                }
                else
                    returned = await manager.ApproveAsync(job.JobId, ApprovalIntegrationMode.CherryPick,
                        CancellationToken.None);
            });
            // All observations precede StopAsync: drain cannot manufacture safety or hide a stale write.
            Assert.Equal(1, store.DelayedResponses);
            Assert.Equal(TimeSpan.FromSeconds(10), store.RequestedDuration);
            var persisted = await inner.LoadJobAsync(job.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            var expired = ageMilliseconds < 0 || ageMilliseconds >= 10000;
            if (expired)
            {
                Assert.True(store.Writes.IsEmpty,
                    "A stale claim response reached persistence before lease admission rejected it.");
                Assert.Equal(0, store.UnfencedWrites);
                Assert.Equal(0, store.Renewals);
                Assert.Equal(0, orchestrator.CallCount);
                Assert.Equal(0, git.CherryPickCalls);
                Assert.Equal(0, workspaces.DeleteCalls);
                Assert.Equal(store.ClaimedSnapshotJson, JsonSerializer.Serialize(persisted));
                if (path is "begin" or "resume")
                    Assert.IsType<InvalidOperationException>(failure);
                else
                    Assert.Null(failure);
                if (path == "idempotent")
                    Assert.Equal(AgentJobStatus.ApprovalIntegrating, returned?.Status);
            }
            else
            {
                Assert.Null(failure);
                Assert.Equal(AgentJobStatus.Succeeded, persisted.Job.Status);
                Assert.NotEmpty(store.Writes);
                Assert.Equal(path == "run" ? 1 : 0, orchestrator.CallCount);
                Assert.Equal(path == "run" ? 0 : 1, git.CherryPickCalls);
                Assert.Equal(path == "run" ? 0 : 1, workspaces.DeleteCalls);
            }

            if (path == "idempotent")
            {
                var replay = await manager.ApproveAsync(job.JobId, ApprovalIntegrationMode.CherryPick,
                    "claim-admission-key", AgentResourceOwner.LocalDevelopment, CancellationToken.None);
                Assert.Equal(AgentJobDecisionDisposition.ExactReplay, replay.Disposition);
                Assert.Equal(persisted.Job.Status, replay.Job?.Status);
                Assert.Equal(1, store.DelayedResponses);
            }
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData("run")]
    [InlineData("recovery")]
    public async Task ClaimResponseAdmission_RejectedResponseDoesNotPoisonTheNextHealthyClaim(string path)
    {
        var inner = new InMemoryDurableLeaseStore();
        var stale = await SeedClaimAdmissionJobAsync(inner, path);
        var healthy = await SeedClaimAdmissionJobAsync(inner, path);
        var clock = new ClaimAdmissionClock();
        var store = new ClaimAdmissionStore(inner, clock, path, 10000, -24, asynchronous: true)
        {
            ContinueClaims = true
        };
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(services, store, "claim-admission-next", timeProvider: clock);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var completed = await WaitForAsync(manager, healthy.JobId, job => job.IsTerminal, TimeSpan.FromSeconds(5));
            Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
            Assert.DoesNotContain(stale.JobId, store.Writes);
            Assert.Contains(healthy.JobId, store.Writes);
            Assert.Equal(path == "run" ? 1 : 0, orchestrator.CallCount);
            Assert.Equal(path == "run" ? 0 : 1, git.CherryPickCalls);
            var retained = await inner.LoadJobAsync(stale.JobId, CancellationToken.None);
            Assert.Equal(store.ClaimedSnapshotJson, JsonSerializer.Serialize(retained));
            Assert.Equal(0, store.UnfencedWrites);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task<AgentRunJob> SeedClaimAdmissionJobAsync(InMemoryDurableLeaseStore store, string path)
    {
        var job = path == "run"
            ? new AgentRunJob { Request = CreateRequest(), Status = AgentJobStatus.Queued }
            : CreateAwaitingApprovalJob();
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);
        if (path is "recovery" or "resume")
        {
            await using var services = CreateServices(new CountingOrchestrator());
            using var api = CreateManager(services, store, "claim-intent-api", role: AgentHostRole.Api);
            await api.StartAsync(CancellationToken.None);
            try
            {
                var intent = await api.ApproveAsync(job.JobId, ApprovalIntegrationMode.CherryPick, CancellationToken.None);
                Assert.Equal(AgentJobStatus.ApprovalIntegrating, intent?.Status);
            }
            finally
            {
                await api.StopAsync(CancellationToken.None);
            }
        }
        return job;
    }

    private sealed class ClaimAdmissionClock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerDay;
        private long _wallTicks;
        private readonly DateTimeOffset _utc = DateTimeOffset.UtcNow;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => _utc.AddTicks(Interlocked.Read(ref _wallTicks));
        public void Advance(int milliseconds, int wallHours)
        {
            Interlocked.Add(ref _ticks, TimeSpan.FromMilliseconds(milliseconds).Ticks);
            Interlocked.Add(ref _wallTicks, TimeSpan.FromHours(wallHours).Ticks);
        }
    }

    // Real in-memory fencing/persistence and real public manager workflows; only response latency is synthetic.
    // Inner expiry uses its own UTC clock. It will still accept writes: the manager must reject conservatively,
    // not rely on SaveLeased rejection or equate the provider's UTC with the consumer's UTC.
    private sealed class ClaimAdmissionStore(InMemoryDurableLeaseStore inner, ClaimAdmissionClock clock,
        string path, int ageMilliseconds, int wallHours, bool asynchronous) : IAgentJobStore
    {
        private int _responses;
        private int _unfencedWrites;
        private int _renewals;
        private AgentJobDecisionSubmission? _submission;
        public bool ContinueClaims { get; init; }
        public bool SupportsDistributedLeases => true;
        public bool SupportsDurableDecisionIdempotency => path == "idempotent";
        public ConcurrentQueue<Guid> Writes { get; } = new();
        public TaskCompletionSource NextPoll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DelayedResponses => Volatile.Read(ref _responses);
        public int UnfencedWrites => Volatile.Read(ref _unfencedWrites);
        public int Renewals => Volatile.Read(ref _renewals);
        public string? ClaimedSnapshotJson { get; private set; }
        public TimeSpan RequestedDuration { get; private set; }
        public Task InitializeAsync(CancellationToken token) => inner.InitializeAsync(token);
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken token) => inner.LoadAsync(token);
        public Task<AgentJobSnapshot?> LoadJobAsync(Guid id, CancellationToken token) => inner.LoadJobAsync(id, token);
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken token)
        {
            Interlocked.Increment(ref _unfencedWrites);
            return inner.SaveAsync(snapshot, token);
        }
        public Task<bool> SaveLeasedAsync(AgentJobSnapshot snapshot, string owner, long fence,
            bool release, CancellationToken token)
        {
            Writes.Enqueue(snapshot.Job.JobId);
            return inner.SaveLeasedAsync(snapshot, owner, fence, release, token);
        }
        public Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(Guid id, string owner, long fence,
            TimeSpan duration, CancellationToken token)
        {
            Interlocked.Increment(ref _renewals);
            return inner.RenewLeaseAsync(id, owner, fence, duration, token);
        }
        public async Task<AgentJobLease?> TryClaimNextAsync(string owner, TimeSpan duration, CancellationToken token)
        {
            if (path != "run" || !AllowNextPoll()) return null;
            return await CompleteResponseAsync(await inner.TryClaimNextAsync(owner, duration, token), duration);
        }
        public async Task<AgentJobLease?> TryClaimNextDecisionAsync(string owner, TimeSpan duration, CancellationToken token)
        {
            if (path != "recovery" || !AllowNextPoll()) return null;
            return await CompleteResponseAsync(await inner.TryClaimNextDecisionAsync(owner, duration, token), duration);
        }
        private bool AllowNextPoll()
        {
            if (DelayedResponses == 0) return true;
            NextPoll.TrySetResult();
            return ContinueClaims;
        }
        public async Task<AgentJobLease?> TryBeginDecisionAsync(AgentJobSnapshot snapshot, string owner,
            TimeSpan duration, CancellationToken token) =>
            await CompleteResponseAsync(await inner.TryBeginDecisionAsync(snapshot, owner, duration, token), duration);
        public async Task<AgentJobLease?> TryClaimDecisionAsync(Guid id, string owner, TimeSpan duration,
            CancellationToken token) =>
            await CompleteResponseAsync(await inner.TryClaimDecisionAsync(id, owner, duration, token), duration);
        private async Task<AgentJobLease?> CompleteResponseAsync(AgentJobLease? lease, TimeSpan duration)
        {
            if (lease is null || Interlocked.CompareExchange(ref _responses, 1, 0) != 0) return lease;
            RequestedDuration = duration;
            ClaimedSnapshotJson = JsonSerializer.Serialize(lease.Snapshot);
            if (asynchronous) await Task.Yield();
            clock.Advance(ageMilliseconds, wallHours);
            return lease;
        }
        public async Task<AgentJobDecisionStoreResult> SubmitDecisionAsync(AgentJobDecisionSubmission submission,
            CancellationToken token)
        {
            // Single caller fixture: keep durable intent and exact replay; no cross-principal concurrency claim.
            var current = await inner.LoadJobAsync(submission.JobId, token);
            if (current is null || current.Owner != submission.Owner) return AgentJobDecisionStoreResult.NotFound();
            if (_submission is not null)
                return _submission.Idempotency == submission.Idempotency
                    ? AgentJobDecisionStoreResult.ExactReplay(current)
                    : AgentJobDecisionStoreResult.IdempotencyConflict();
            var candidate = submission.Candidate;
            if (candidate is null) return AgentJobDecisionStoreResult.DecisionConflict(current);
            candidate = candidate with { DecisionIdempotency = submission.Idempotency };
            if (!await inner.TrySubmitDecisionAsync(candidate, token)) return AgentJobDecisionStoreResult.DecisionConflict(current);
            _submission = submission;
            return AgentJobDecisionStoreResult.Submitted((await inner.LoadJobAsync(submission.JobId, token))!);
        }
    }
}
