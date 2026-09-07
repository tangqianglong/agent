using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.IntegrationTests;

// This partial class reuses the existing production-path fixtures without changing their bytes.
public sealed partial class RetainedGitReferenceReaperProductionTests
{
    public static IEnumerable<object[]> ClaimReceiptDriftCases()
    {
        string[] cases =
        [
            "retention-id", "job-id", "run-id", "run-attempt-id", "workspace-id", "generation",
            "repository", "lock", "reference", "object-id", "expires", "created", "whole-definition",
            "null-definition", "pending", "completed", "manual", "unknown-status", "revision-stale",
            "revision-skipped", "revision-negative", "attempt-stale", "attempt-skipped", "attempt-negative",
            "dispatch-missing", "updated-drift", "recovery-short", "recovery-long", "recovery-past",
            "failure-code", "completed-marker", "manual-marker"
        ];
        return cases.Select(value => new object[] { value });
    }

    [Theory]
    [MemberData(nameof(ClaimReceiptDriftCases))]
    public async Task ClaimReceipt_DriftIsRejectedBeforeAnyDownstreamWork(string drift)
    {
        using var fixture = CreateReceiptFixture(drift);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new RetainedGitReferenceSweepResult(1, 0, 0, 0, 0, 0, 1), result);
        Assert.Equal(1, fixture.Store.ClaimCalls);
        AssertReceiptNoDownstreamWork(fixture);
    }

    [Theory]
    [InlineData("revision-negative")]
    [InlineData("revision-overflow")]
    [InlineData("attempt-negative")]
    [InlineData("candidate-terminal")]
    public async Task ClaimReceipt_InvalidCandidateCannotAuthorizeDeletion(string corruption)
    {
        using var fixture = CreateReceiptFixture(candidateCorruption: corruption);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.IntegrityErrors);
        Assert.Equal(0, result.Completed);
        AssertReceiptNoDownstreamWork(fixture);
    }

    [Theory]
    [InlineData(false, -600)]
    [InlineData(false, 0)]
    [InlineData(false, 600)]
    [InlineData(true, -600)]
    [InlineData(true, 0)]
    [InlineData(true, 600)]
    public async Task ClaimReceipt_ExactTransitionUsesDatabaseClockAndAllowsDispatchRecovery(
        bool previouslyDispatched, int serverClockOffsetSeconds)
    {
        using var fixture = CreateReceiptFixture(previouslyDispatched: previouslyDispatched,
            serverClockOffsetSeconds: serverClockOffsetSeconds);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new RetainedGitReferenceSweepResult(1, 1, 0, 0, 0, 0, 0), result);
        Assert.Equal(1, fixture.Jobs.LoadCalls);
        Assert.Equal(1, fixture.Locks.AcquireCalls);
        Assert.Equal(1, fixture.Git.DeleteCalls);
        var transition = Assert.Single(fixture.Store.Transitions);
        Assert.Equal(("complete", fixture.Store.Candidates[0].Definition.RetentionId,
            fixture.Store.Candidates[0].Revision + 1), transition);
        var claim = Assert.Single(fixture.Store.Claims);
        Assert.Equal((fixture.Store.Candidates[0].Definition.RetentionId,
            fixture.Store.Candidates[0].Revision, Now, Now.AddSeconds(120)), claim);
        // Equal immutable value, different record instance: reference equality is not authority.
        Assert.Equal(fixture.Store.Candidates[0].Definition, fixture.Store.LastClaim!.Definition);
        Assert.NotSame(fixture.Store.Candidates[0].Definition, fixture.Store.LastClaim.Definition);
    }

    [Fact]
    public async Task ClaimReceipt_NullRemainsACompareAndSwapConflict()
    {
        using var fixture = CreateReceiptFixture(returnNull: true);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new RetainedGitReferenceSweepResult(1, 0, 0, 0, 0, 1, 0), result);
        AssertReceiptNoDownstreamWork(fixture);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("null")]
    [InlineData("reference")]
    public async Task ClaimReceipt_CancellationAfterClaimRejectsEvenLateOrConflictingReceipt(string shape)
    {
        using var cancellation = new CancellationTokenSource();
        using var fixture = CreateReceiptFixture(shape == "reference" ? shape : null,
            returnNull: shape == "null", afterClaim: cancellation.Cancel);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Reaper.SweepAsync(cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal(1, fixture.Store.ClaimCalls);
        AssertReceiptNoDownstreamWork(fixture);
    }

    [Fact]
    public async Task ClaimReceipt_CorruptFirstReceiptDoesNotStarveNextCandidateOrMutateWrongRecord()
    {
        using var fixture = CreateReceiptFixture("whole-definition", candidateCount: 2);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new RetainedGitReferenceSweepResult(2, 1, 0, 0, 0, 0, 1), result);
        Assert.Equal(2, fixture.Store.ClaimCalls);
        Assert.Equal(1, fixture.Jobs.LoadCalls);
        Assert.Equal(1, fixture.Locks.AcquireCalls);
        Assert.Equal(1, fixture.Git.DeleteCalls);
        var transition = Assert.Single(fixture.Store.Transitions);
        Assert.Equal(("complete", fixture.Store.Candidates[1].Definition.RetentionId,
            fixture.Store.Candidates[1].Revision + 1), transition);
    }

    private static void AssertReceiptNoDownstreamWork(ReceiptFixture fixture)
    {
        Assert.Equal(0, fixture.Jobs.LoadCalls);
        Assert.Equal(0, fixture.Locks.AcquireCalls);
        Assert.Equal(0, fixture.Git.InspectCalls);
        Assert.Equal(0, fixture.Git.DeleteCalls);
        Assert.Empty(fixture.Store.Transitions);
    }

    private static ReceiptFixture CreateReceiptFixture(
        string? drift = null, bool previouslyDispatched = false, int serverClockOffsetSeconds = 0,
        bool returnNull = false, Action? afterClaim = null, int candidateCount = 1,
        string? candidateCorruption = null)
    {
        var candidates = Enumerable.Range(0, candidateCount).Select(i =>
            CreateSnapshot(CreateDefinition($"agent/receipt-{i}", Now.AddMinutes(-2).AddSeconds(i),
                Guid.NewGuid())) with
            {
                Status = previouslyDispatched ? RetainedGitReferenceStatus.DeletionDispatched :
                    RetainedGitReferenceStatus.Pending,
                Revision = 7,
                AttemptCount = 3,
                LastFailureCode = previouslyDispatched ? "delete-outcome-indeterminate" : null,
                DispatchedAt = previouslyDispatched ? Now.AddMinutes(-5) : null
            }).ToArray();
        candidates[0] = candidateCorruption switch
        {
            "revision-negative" => candidates[0] with { Revision = -1 },
            "revision-overflow" => candidates[0] with { Revision = long.MaxValue },
            "attempt-negative" => candidates[0] with { AttemptCount = -1 },
            "candidate-terminal" => candidates[0] with { Status = RetainedGitReferenceStatus.Completed },
            _ => candidates[0]
        };
        var store = new ReceiptProbeStore(candidates, (candidate, now, recovery) =>
        {
            if (returnNull) return null;
            var serverNow = now.AddSeconds(serverClockOffsetSeconds);
            var receipt = candidate with
            {
                Definition = candidate.Definition with { },
                Status = RetainedGitReferenceStatus.DeletionDispatched,
                Revision = unchecked(candidate.Revision + 1),
                AttemptCount = candidate.AttemptCount + 1,
                NextAttemptAt = serverNow + (recovery - now),
                LastFailureCode = null,
                UpdatedAt = serverNow,
                DispatchedAt = serverNow
            };
            return candidate == candidates[0] && drift is not null ? DriftReceipt(receipt, drift) : receipt;
        }, afterClaim);
        var jobs = new ReceiptJobStore(store);
        var locks = new ReceiptLockProvider();
        var oid = drift == "object-id" ? new string('c', 40) : candidates[0].Definition.ExpectedObjectId;
        var git = new ScenarioGitTool(GitMode.Found, oid);
        var services = CreateServices(git, locks);
        var reaper = CreateReaper(store, jobs, services, new AgentCommitRetentionOptions
        {
            Enabled = true,
            BatchSize = candidateCount,
            QueryPageSize = 1,
            MaxAttempts = 20,
            DispatchRecoveryDelaySeconds = 120,
            CommandTimeoutSeconds = 5
        });
        return new ReceiptFixture(reaper, store, jobs, locks, git, services);
    }

    private static RetainedGitReferenceSnapshot DriftReceipt(RetainedGitReferenceSnapshot receipt, string drift)
    {
        var d = receipt.Definition;
        return drift switch
        {
            "retention-id" => receipt with { Definition = d with { RetentionId = Guid.NewGuid() } },
            "job-id" => receipt with { Definition = d with { JobId = Guid.NewGuid() } },
            "run-id" => receipt with { Definition = d with { RunId = Guid.NewGuid() } },
            "run-attempt-id" => receipt with { Definition = d with { RunAttemptId = Guid.NewGuid() } },
            "workspace-id" => receipt with { Definition = d with { WorkspaceId = Guid.NewGuid() } },
            "generation" => receipt with { Definition = d with { WorkspaceGeneration = Guid.NewGuid() } },
            "repository" => receipt with { Definition = d with { RepositoryIdentity = new string('d', 64) } },
            "lock" => receipt with { Definition = d with { SourceLockIdentity = "other/repository" } },
            "reference" => receipt with { Definition = d with { ReferenceName = "refs/heads/other" } },
            "object-id" => receipt with { Definition = d with { ExpectedObjectId = new string('c', 40) } },
            "expires" => receipt with { Definition = d with { ExpiresAt = d.ExpiresAt.AddHours(24) } },
            "created" => receipt with { Definition = d with { CreatedAt = d.CreatedAt.AddSeconds(1) } },
            "whole-definition" => receipt with { Definition = CreateDefinition("agent/other", Now.AddHours(24), Guid.NewGuid()) },
            "null-definition" => receipt with { Definition = null! },
            "pending" => receipt with { Status = RetainedGitReferenceStatus.Pending },
            "completed" => receipt with { Status = RetainedGitReferenceStatus.Completed },
            "manual" => receipt with { Status = RetainedGitReferenceStatus.ManualRecovery },
            "unknown-status" => receipt with { Status = (RetainedGitReferenceStatus)255 },
            "revision-stale" => receipt with { Revision = receipt.Revision - 1 },
            "revision-skipped" => receipt with { Revision = receipt.Revision + 1 },
            "revision-negative" => receipt with { Revision = -1 },
            "attempt-stale" => receipt with { AttemptCount = receipt.AttemptCount - 1 },
            "attempt-skipped" => receipt with { AttemptCount = receipt.AttemptCount + 1 },
            "attempt-negative" => receipt with { AttemptCount = -1 },
            "dispatch-missing" => receipt with { DispatchedAt = null },
            "updated-drift" => receipt with { UpdatedAt = receipt.UpdatedAt.AddSeconds(1) },
            "recovery-short" => receipt with { NextAttemptAt = receipt.NextAttemptAt.AddSeconds(-1) },
            "recovery-long" => receipt with { NextAttemptAt = receipt.NextAttemptAt.AddSeconds(1) },
            "recovery-past" => receipt with { NextAttemptAt = receipt.UpdatedAt.AddSeconds(-1) },
            "failure-code" => receipt with { LastFailureCode = "untrusted" },
            "completed-marker" => receipt with { CompletedAt = Now },
            "manual-marker" => receipt with { ManualRecoveryAt = Now },
            _ => throw new ArgumentOutOfRangeException(nameof(drift))
        };
    }

    private sealed record ReceiptFixture(RetainedGitReferenceReaper Reaper, ReceiptProbeStore Store,
        ReceiptJobStore Jobs, ReceiptLockProvider Locks, ScenarioGitTool Git, ServiceProvider Services) : IDisposable
    {
        public void Dispose() => Services.Dispose();
    }

    // Deliberately returns a self-consistent alternate Job: downstream approval checks alone
    // cannot establish that a claim belongs to the candidate requested in this sweep.
    private sealed class ReceiptJobStore(ReceiptProbeStore store) : IAgentJobStore
    {
        public int LoadCalls { get; private set; }
        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            LoadCalls++;
            return Task.FromResult<AgentJobSnapshot?>(CreateJobSnapshot(store.LastClaim!.Definition));
        }
        public Task InitializeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ReceiptLockProvider : IProjectLockProvider
    {
        public int AcquireCalls { get; private set; }
        public ValueTask<IProjectLockLease> AcquireAsync(ProjectLockRequest request, CancellationToken cancellationToken)
        {
            AcquireCalls++;
            return new StableProjectLockProvider().AcquireAsync(request, cancellationToken);
        }
    }

    private sealed class ReceiptProbeStore(
        RetainedGitReferenceSnapshot[] candidates,
        Func<RetainedGitReferenceSnapshot, DateTimeOffset, DateTimeOffset, RetainedGitReferenceSnapshot?> responder,
        Action? afterClaim) : IRetainedGitReferenceStore
    {
        public RetainedGitReferenceSnapshot[] Candidates => candidates;
        public RetainedGitReferenceSnapshot? LastClaim { get; private set; }
        public int ClaimCalls { get; private set; }
        public List<(Guid Id, long Revision, DateTimeOffset Now, DateTimeOffset Recovery)> Claims { get; } = [];
        public List<(string Kind, Guid Id, long Revision)> Transitions { get; } = [];
        public Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(RetainedGitReferenceCursor? after,
            DateTimeOffset now, int pageSize, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RetainedGitReferenceSnapshot>>(candidates.Where(candidate => after is null ||
                RetainedGitReferenceReaper.CompareCursors(candidate.Cursor, after) > 0).Take(pageSize).ToArray());
        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(Guid retentionId, long expectedRevision,
            DateTimeOffset now, DateTimeOffset dispatchRecoveryAt, CancellationToken cancellationToken)
        {
            ClaimCalls++;
            Claims.Add((retentionId, expectedRevision, now, dispatchRecoveryAt));
            var candidate = candidates.Single(value => value.Definition.RetentionId == retentionId);
            Assert.Equal(candidate.Revision, expectedRevision);
            LastClaim = responder(candidate, now, dispatchRecoveryAt);
            afterClaim?.Invoke();
            return Task.FromResult(LastClaim);
        }
        public Task<bool> TryCompleteAsync(Guid retentionId, long expectedRevision, DateTimeOffset now,
            string completionCode, CancellationToken cancellationToken) => Record("complete", retentionId, expectedRevision);
        public Task<bool> TryMarkManualRecoveryAsync(Guid retentionId, long expectedRevision, DateTimeOffset now,
            string failureCode, CancellationToken cancellationToken) => Record("manual", retentionId, expectedRevision);
        public Task<bool> TryScheduleRetryAsync(Guid retentionId, long expectedRevision, DateTimeOffset now,
            DateTimeOffset nextAttemptAt, string failureCode, CancellationToken cancellationToken) =>
            Record("retry", retentionId, expectedRevision);
        private Task<bool> Record(string kind, Guid retentionId, long expectedRevision)
        {
            Transitions.Add((kind, retentionId, expectedRevision));
            return Task.FromResult(true);
        }
        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(RetainedGitReferenceDefinition definition,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(DateTimeOffset now, int readyCountLimit,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
