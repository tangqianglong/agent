using System.Diagnostics.Metrics;
using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class RetainedGitReferenceReaperTests
{
    [Fact]
    public async Task SweepAsync_WhenReferenceMatches_CompareDeletesAndCompletes()
    {
        var fixture = CreateFixture(GitInspectionStatus.Found);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.Completed);
        Assert.Equal(1, fixture.Git.DeleteCalls);
        Assert.Equal(RetainedGitReferenceStatus.Completed, fixture.Store.Current.Status);
    }

    [Fact]
    public async Task SweepAsync_WhenReferenceIsMissing_CompletesIdempotentlyWithoutDelete()
    {
        var fixture = CreateFixture(GitInspectionStatus.Missing);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.Missing);
        Assert.Equal(0, fixture.Git.DeleteCalls);
        Assert.Equal(RetainedGitReferenceStatus.Completed, fixture.Store.Current.Status);
    }

    [Fact]
    public async Task SweepAsync_WhenReferenceMoved_FailsClosedToManualRecovery()
    {
        var fixture = CreateFixture(GitInspectionStatus.Found, observedObjectId: new string('c', 40));

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.ManualRecovery);
        Assert.Equal(0, fixture.Git.DeleteCalls);
        Assert.Equal(RetainedGitReferenceStatus.ManualRecovery, fixture.Store.Current.Status);
        Assert.Equal("reference-moved", fixture.Store.Current.LastFailureCode);
    }

    [Fact]
    public async Task SweepAsync_AfterIndeterminateDelete_ReconcilesMissingReferenceOnNextDispatch()
    {
        var fixture = CreateFixture(GitInspectionStatus.Found, indeterminateDelete: true, retryDelaySeconds: 1);

        var first = await fixture.Reaper.SweepAsync(CancellationToken.None);
        fixture.Store.MakeReady();
        var second = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, first.Retried);
        Assert.Equal(1, second.Missing);
        Assert.Equal(1, fixture.Git.DeleteCalls);
        Assert.Equal(RetainedGitReferenceStatus.Completed, fixture.Store.Current.Status);
    }

    [Fact]
    public async Task SweepAsync_WhenApprovalIdentityDrifts_QuarantinesWithoutGitAccess()
    {
        var fixture = CreateFixture(GitInspectionStatus.Found, driftApprovalIdentity: true);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.ManualRecovery);
        Assert.Equal(0, fixture.Git.InspectCalls);
        Assert.Equal(0, fixture.Git.DeleteCalls);
        Assert.Equal("approval-identity-drift", fixture.Store.Current.LastFailureCode);
    }

    [Fact]
    public async Task SweepAsync_WhenV2CandidateExpiresBeforeDecision_RequiresManualRecoveryWithoutGitAccess()
    {
        var fixture = CreateFixture(
            GitInspectionStatus.Found,
            contractVersion: 2,
            decision: null,
            jobStatus: AgentJobStatus.AwaitingApproval);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.ManualRecovery);
        Assert.Equal(0, fixture.Git.InspectCalls);
        Assert.Equal(0, fixture.Git.DeleteCalls);
        Assert.Equal("approval-candidate-expired", fixture.Store.Current.LastFailureCode);
    }

    [Fact]
    public async Task SweepAsync_WhenV2CandidateRequiresRecovery_RequiresManualRecoveryWithoutGitAccess()
    {
        var fixture = CreateFixture(
            GitInspectionStatus.Found,
            contractVersion: 2,
            decision: "recovery-required",
            jobStatus: AgentJobStatus.Failed);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.ManualRecovery);
        Assert.Equal(0, fixture.Git.InspectCalls);
        Assert.Equal(0, fixture.Git.DeleteCalls);
        Assert.Equal("approval-recovery-required", fixture.Store.Current.LastFailureCode);
    }

    [Fact]
    public async Task SweepAsync_BoundsPageAndBatchSize()
    {
        var fixture = CreateFixture(GitInspectionStatus.Missing, batchSize: 1, queryPageSize: 1);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.Examined);
        Assert.Equal([1], fixture.Store.PageSizes);
    }

    [Fact]
    public async Task SweepAsync_HostileMetricListenerCannotStopLaterCandidatesOrAlterDurableResults()
    {
        using var fixture = CreateFixture(
            GitInspectionStatus.Missing,
            batchSize: 3,
            queryPageSize: 3,
            candidateCount: 3);
        var callbackCount = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.CommitRetentionReaperMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            Interlocked.Increment(ref callbackCount);
            throw new InvalidOperationException("simulated hostile retained-reference reaper listener");
        });
        listener.Start();

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new RetainedGitReferenceSweepResult(3, 0, 3, 0, 0, 0, 0), result);
        Assert.Equal(3, fixture.Store.ClaimInvocations.Count);
        Assert.All(
            fixture.Store.Snapshots,
            snapshot => Assert.Equal(RetainedGitReferenceStatus.Completed, snapshot.Status));
        Assert.True(Volatile.Read(ref callbackCount) >= 3);
    }

    private static Fixture CreateFixture(
        GitInspectionStatus initialStatus,
        string? observedObjectId = null,
        bool indeterminateDelete = false,
        bool driftApprovalIdentity = false,
        int retryDelaySeconds = 5,
        int batchSize = 32,
        int queryPageSize = 32,
        int candidateCount = 1,
        int contractVersion = 1,
        string? decision = "approved",
        AgentJobStatus jobStatus = AgentJobStatus.Succeeded)
    {
        var now = DateTimeOffset.UtcNow;
        var expected = new string('b', 40);
        var retained = new List<RetainedGitReferenceSnapshot>(candidateCount);
        var jobSnapshots = new List<AgentJobSnapshot>(candidateCount);
        for (var ordinal = 0; ordinal < candidateCount; ordinal++)
        {
            var branchName = candidateCount == 1 ? "agent/test" : $"agent/test-{ordinal:D2}";
            var definition = new RetainedGitReferenceDefinition(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                new string('a', 64), "tenant/repository", $"refs/heads/{branchName}", expected,
                now.AddMinutes(-1), now.AddHours(-1));
            retained.Add(new RetainedGitReferenceSnapshot(
                definition, RetainedGitReferenceStatus.Pending, 0, 0, definition.ExpiresAt, null,
                definition.CreatedAt, null, null, null));
            var approval = new ApprovalCheckpoint
            {
                RepositoryRoot = @"F:\repository",
                SourceLockIdentity = definition.SourceLockIdentity,
                TemporaryBranch = driftApprovalIdentity && ordinal == 0 ? "agent/drift" : branchName,
                CommitSha = expected,
                WorkspaceRunId = definition.RunId,
                WorkspaceRunAttemptId = definition.RunAttemptId,
                WorkspaceId = definition.WorkspaceId,
                WorkspaceGeneration = definition.WorkspaceGeneration,
                WorkspaceRepositoryIdentity = definition.RepositoryIdentity,
                RetainedBranchContractVersion = contractVersion,
                RetainedBranchRetentionId = definition.RetentionId,
                RetainedBranchCreatedAt = contractVersion == 2 ? definition.CreatedAt : null,
                RetainedBranchExpiresAt = definition.ExpiresAt,
                DecisionStartedAt = contractVersion == 1 ? definition.CreatedAt : null,
                Decision = decision
            };
            var job = new AgentRunJob
            {
                JobId = definition.JobId,
                Status = jobStatus,
                Result = new AgentRunResult
                {
                    RunId = definition.RunId,
                    Status = jobStatus == AgentJobStatus.AwaitingApproval
                        ? AgentRunStatus.AwaitingApproval
                        : jobStatus == AgentJobStatus.Succeeded
                            ? AgentRunStatus.Succeeded
                            : AgentRunStatus.Failed,
                    Approval = approval
                }
            };
            jobSnapshots.Add(new AgentJobSnapshot(job, []));
        }

        var store = new FakeStore(retained);
        var jobs = new FakeJobStore(jobSnapshots);
        var git = new FakeGitTool(initialStatus, observedObjectId ?? expected, indeterminateDelete);
        var services = new ServiceCollection()
            .AddSingleton<IProjectLockProvider>(new FakeProjectLockProvider())
            .AddSingleton<IGitTool>(git)
            .BuildServiceProvider();
        var options = new AgentCommitRetentionOptions
        {
            Enabled = true,
            RetentionHours = 1,
            BatchSize = batchSize,
            QueryPageSize = queryPageSize,
            RetryBaseDelaySeconds = retryDelaySeconds,
            RetryMaxDelaySeconds = retryDelaySeconds,
            MaxAttempts = 3,
            DispatchRecoveryDelaySeconds = 30,
            CommandTimeoutSeconds = 5
        };
        var reaper = new RetainedGitReferenceReaper(
            store, jobs, services.GetRequiredService<IServiceScopeFactory>(), options,
            TimeProvider.System, NullLogger<RetainedGitReferenceReaper>.Instance);
        return new Fixture(reaper, store, git, services);
    }

    private sealed record Fixture(
        RetainedGitReferenceReaper Reaper,
        FakeStore Store,
        FakeGitTool Git,
        ServiceProvider Services) : IDisposable
    {
        public void Dispose() => Services.Dispose();
    }

    private sealed class FakeStore(IEnumerable<RetainedGitReferenceSnapshot> current) : IRetainedGitReferenceStore
    {
        private readonly Dictionary<Guid, RetainedGitReferenceSnapshot> _current =
            current.ToDictionary(snapshot => snapshot.Definition.RetentionId);

        public RetainedGitReferenceSnapshot Current => _current.Values.Single();
        public IReadOnlyList<RetainedGitReferenceSnapshot> Snapshots =>
            _current.Values.OrderBy(snapshot => snapshot.Cursor.ReadyAt)
                .ThenBy(snapshot => snapshot.Cursor.RetentionId)
                .ToArray();
        public List<int> PageSizes { get; } = [];
        public List<Guid> ClaimInvocations { get; } = [];

        public void MakeReady()
        {
            var snapshot = Current;
            _current[snapshot.Definition.RetentionId] = snapshot with
            {
                NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1)
            };
        }

        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(
            RetainedGitReferenceDefinition definition, CancellationToken cancellationToken) =>
            Task.FromResult(new RetainedGitReferenceRegistrationResult(Current, true));

        public Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(
            RetainedGitReferenceCursor? after, DateTimeOffset now, int pageSize,
            CancellationToken cancellationToken)
        {
            PageSizes.Add(pageSize);
            var eligible = _current.Values
                .Where(snapshot =>
                    snapshot.Status is RetainedGitReferenceStatus.Pending or
                        RetainedGitReferenceStatus.DeletionDispatched &&
                    snapshot.NextAttemptAt <= now &&
                    (after is null || RetainedGitReferenceReaper.CompareCursors(snapshot.Cursor, after) > 0))
                .OrderBy(snapshot => snapshot.Cursor.ReadyAt)
                .ThenBy(snapshot => snapshot.Cursor.RetentionId)
                .Take(pageSize)
                .ToArray();
            return Task.FromResult<IReadOnlyList<RetainedGitReferenceSnapshot>>(eligible);
        }

        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(
            Guid retentionId, long expectedRevision, DateTimeOffset now, DateTimeOffset dispatchRecoveryAt,
            CancellationToken cancellationToken)
        {
            ClaimInvocations.Add(retentionId);
            if (!_current.TryGetValue(retentionId, out var snapshot) ||
                snapshot.Revision != expectedRevision ||
                snapshot.NextAttemptAt > now ||
                snapshot.Status is not (RetainedGitReferenceStatus.Pending or
                    RetainedGitReferenceStatus.DeletionDispatched))
            {
                return Task.FromResult<RetainedGitReferenceSnapshot?>(null);
            }

            snapshot = snapshot with
            {
                Status = RetainedGitReferenceStatus.DeletionDispatched,
                Revision = snapshot.Revision + 1,
                AttemptCount = snapshot.AttemptCount + 1,
                NextAttemptAt = dispatchRecoveryAt,
                UpdatedAt = now,
                DispatchedAt = now,
                LastFailureCode = null
            };
            _current[retentionId] = snapshot;
            return Task.FromResult<RetainedGitReferenceSnapshot?>(snapshot);
        }

        public Task<bool> TryScheduleRetryAsync(
            Guid retentionId, long expectedRevision, DateTimeOffset now, DateTimeOffset nextAttemptAt,
            string failureCode, CancellationToken cancellationToken) =>
            Task.FromResult(Transition(retentionId, expectedRevision, snapshot => snapshot with
            {
                Revision = snapshot.Revision + 1,
                UpdatedAt = now,
                NextAttemptAt = nextAttemptAt,
                LastFailureCode = failureCode
            }));

        public Task<bool> TryCompleteAsync(
            Guid retentionId, long expectedRevision, DateTimeOffset now, string completionCode,
            CancellationToken cancellationToken) =>
            Task.FromResult(Transition(retentionId, expectedRevision, snapshot => snapshot with
            {
                Status = RetainedGitReferenceStatus.Completed,
                Revision = snapshot.Revision + 1,
                UpdatedAt = now,
                CompletedAt = now,
                LastFailureCode = completionCode
            }));

        public Task<bool> TryMarkManualRecoveryAsync(
            Guid retentionId, long expectedRevision, DateTimeOffset now, string failureCode,
            CancellationToken cancellationToken) =>
            Task.FromResult(Transition(retentionId, expectedRevision, snapshot => snapshot with
            {
                Status = RetainedGitReferenceStatus.ManualRecovery,
                Revision = snapshot.Revision + 1,
                UpdatedAt = now,
                ManualRecoveryAt = now,
                LastFailureCode = failureCode
            }));

        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(
            DateTimeOffset now, int readyCountLimit, CancellationToken cancellationToken) =>
            Task.FromResult(new RetainedGitReferenceHealthSnapshot(0, 0, null, now));

        private bool Transition(
            Guid id, long revision, Func<RetainedGitReferenceSnapshot, RetainedGitReferenceSnapshot> transition)
        {
            if (!_current.TryGetValue(id, out var snapshot) || snapshot.Revision != revision)
                return false;
            _current[id] = transition(snapshot);
            return true;
        }
    }

    private sealed class FakeJobStore(IReadOnlyList<AgentJobSnapshot> snapshots) : IAgentJobStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(snapshots);
        public Task SaveAsync(AgentJobSnapshot value, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeProjectLockProvider : IProjectLockProvider
    {
        public ValueTask<IProjectLockLease> AcquireAsync(
            ProjectLockRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IProjectLockLease>(new Lease());

        private sealed class Lease : IProjectLockLease
        {
            public CancellationToken LeaseLostToken => CancellationToken.None;
            public ValueTask EnsureActiveAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeGitTool(
        GitInspectionStatus initialStatus,
        string observedObjectId,
        bool indeterminateDelete) : IGitTool
    {
        private GitInspectionStatus _status = initialStatus;
        private string _objectId = observedObjectId;
        public int InspectCalls { get; private set; }
        public int DeleteCalls { get; private set; }

        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(true);
        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(_objectId);
        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded });
        public Task<CommandResult> CommitAsync(
            string projectPath, string message, IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Rejected });

        public Task<GitReferenceInspectionResult> InspectReferenceAsync(
            string repositoryRoot, string referenceName, CancellationToken cancellationToken)
        {
            InspectCalls++;
            return Task.FromResult(new GitReferenceInspectionResult
            {
                Status = _status,
                ReferenceName = referenceName,
                ObjectId = _status == GitInspectionStatus.Found ? _objectId : null
            });
        }

        public Task<GitReferenceUpdateResult> DeleteReferenceIfMatchesAsync(
            string repositoryRoot, string referenceName, string expectedObjectId,
            CancellationToken cancellationToken)
        {
            DeleteCalls++;
            if (!string.Equals(_objectId, expectedObjectId, StringComparison.Ordinal))
            {
                return Task.FromResult(new GitReferenceUpdateResult
                {
                    Status = GitReferenceUpdateStatus.Conflict,
                    ReferenceName = referenceName,
                    ObservedObjectId = _objectId
                });
            }
            _status = GitInspectionStatus.Missing;
            if (indeterminateDelete)
                throw new CommandProcessOutcomeIndeterminateException("simulated indeterminate delete");
            return Task.FromResult(new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Updated,
                ReferenceName = referenceName,
                ObservedObjectId = expectedObjectId
            });
        }
    }
}
