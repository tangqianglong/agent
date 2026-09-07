using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    [Fact]
    public async Task SqlDurableCommitOnly_RetentionEnabled_FreezesAndRegistersExactBranchContract()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore();
        var now = new DateTimeOffset(2026, 8, 28, 5, 30, 0, TimeSpan.Zero);
        var job = CreateCommitOnlyApprovalJob();
        await jobStore.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-commit-retention-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            timeProvider: new FixedTimeProvider(now),
            commitRetentionOptions: CreateEnabledCommitRetentionOptions(retentionHours: 72));

        var completed = await manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None);

        Assert.NotNull(completed);
        Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
        var checkpoint = Assert.IsType<ApprovalCheckpoint>(completed.Result?.Approval);
        Assert.Equal(1, checkpoint.RetainedBranchContractVersion);
        Assert.Equal(checkpoint.DecisionOperationId, checkpoint.RetainedBranchRetentionId);
        Assert.Equal(now, checkpoint.DecisionStartedAt);
        Assert.Equal(now.AddHours(72), checkpoint.RetainedBranchExpiresAt);

        var definition = Assert.Single(retentionStore.Registrations);
        Assert.Equal(checkpoint.RetainedBranchRetentionId, definition.RetentionId);
        Assert.Equal(job.JobId, definition.JobId);
        Assert.Equal(checkpoint.WorkspaceRunId, definition.RunId);
        Assert.Equal(checkpoint.WorkspaceRunAttemptId, definition.RunAttemptId);
        Assert.Equal(checkpoint.WorkspaceId, definition.WorkspaceId);
        Assert.Equal(checkpoint.WorkspaceGeneration, definition.WorkspaceGeneration);
        Assert.Equal(checkpoint.WorkspaceRepositoryIdentity, definition.RepositoryIdentity);
        Assert.Equal(checkpoint.SourceLockIdentity, definition.SourceLockIdentity);
        Assert.Equal($"refs/heads/{checkpoint.TemporaryBranch}", definition.ReferenceName);
        Assert.Equal(checkpoint.CommitSha, definition.ExpectedObjectId);
        Assert.Equal(now, definition.CreatedAt);
        Assert.Equal(now.AddHours(72), definition.ExpiresAt);
        Assert.Equal(1, workspaces.ArchiveCalls);
        Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
    }

    [Fact]
    public async Task SqlDurableCommitOnly_DriftedRegistrationReceipt_RequiresManualRecovery()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore
        {
            RegistrationResultFactory = definition =>
                RecordingRetainedGitReferenceStore.CreateRegistrationResult(
                    definition with { ExpectedObjectId = new string('d', 40) },
                    idempotentReplay: true)
        };
        var job = CreateCommitOnlyApprovalJob();
        await jobStore.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-commit-retention-drift-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            commitRetentionOptions: CreateEnabledCommitRetentionOptions());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None));
        var failed = await manager.GetAsync(job.JobId, CancellationToken.None);

        Assert.Contains("durable identity", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AgentJobStatus.Failed, failed?.Status);
        Assert.Equal("recovery-required", failed?.Result?.Approval?.Decision);
        Assert.Equal(1, failed?.Result?.Approval?.RetainedBranchContractVersion);
        Assert.NotNull(failed?.Result?.Approval?.RetainedBranchRetentionId);
        Assert.NotNull(failed?.Result?.Approval?.RetainedBranchExpiresAt);
        Assert.Single(retentionStore.Registrations);
        Assert.Equal(1, workspaces.ArchiveCalls);
        Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
    }

    [Fact]
    public async Task SqlDurableCommitOnly_UnavailableLedger_PreservesFrozenIntentAcrossRetry()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore
        {
            RegisterFailure = new RetainedGitReferenceStoreUnavailableException("database unavailable")
        };
        var now = new DateTimeOffset(2026, 8, 28, 6, 0, 0, TimeSpan.Zero);
        var job = CreateCommitOnlyApprovalJob();
        await jobStore.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-commit-retention-retry-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            timeProvider: new FixedTimeProvider(now),
            commitRetentionOptions: CreateEnabledCommitRetentionOptions(retentionHours: 48));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None));
        var interrupted = await manager.GetAsync(job.JobId, CancellationToken.None);
        var checkpoint = Assert.IsType<ApprovalCheckpoint>(interrupted?.Result?.Approval);
        var frozenRetentionId = checkpoint.RetainedBranchRetentionId;
        var frozenExpiry = checkpoint.RetainedBranchExpiresAt;

        Assert.Contains("temporarily unavailable", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AgentJobStatus.ApprovalIntegrating, interrupted?.Status);
        Assert.Equal(ApprovalDecisionPhase.Prepared, checkpoint.DecisionPhase);
        Assert.Equal(1, checkpoint.RetainedBranchContractVersion);
        Assert.NotNull(frozenRetentionId);
        Assert.Equal(now.AddHours(48), frozenExpiry);
        Assert.Equal(1, retentionStore.RegisterCalls);

        retentionStore.RegisterFailure = null;
        var completed = await manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None);

        Assert.NotNull(completed);
        Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
        Assert.Equal(frozenRetentionId, completed.Result?.Approval?.RetainedBranchRetentionId);
        Assert.Equal(frozenExpiry, completed.Result?.Approval?.RetainedBranchExpiresAt);
        Assert.Equal(2, retentionStore.RegisterCalls);
        var registrations = retentionStore.Registrations;
        Assert.Equal(registrations[0], registrations[1]);
    }

    [Fact]
    public async Task SqlDurableCommitOnly_WorkspaceArchivedRecovery_ReplaysRegistrationWithoutRearchiving()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore { IdempotentReplay = true };
        var now = new DateTimeOffset(2026, 8, 28, 6, 30, 0, TimeSpan.Zero);
        var job = CreateCommitOnlyApprovalJob();
        var checkpoint = Assert.IsType<ApprovalCheckpoint>(job.Result?.Approval);
        PrepareCommitOnlyRecoveryCheckpoint(job, checkpoint, now, contractVersion: 1);
        checkpoint.RetainedBranchRetentionId = checkpoint.DecisionOperationId;
        checkpoint.RetainedBranchExpiresAt = now.AddDays(7);
        await jobStore.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-commit-retention-resume-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            timeProvider: new FixedTimeProvider(now),
            commitRetentionOptions: CreateEnabledCommitRetentionOptions());

        var completed = await manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None);

        Assert.NotNull(completed);
        Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
        Assert.Equal(0, workspaces.ArchiveCalls);
        var replayed = Assert.Single(retentionStore.Registrations);
        Assert.Equal(checkpoint.RetainedBranchRetentionId, replayed.RetentionId);
        Assert.Equal(now, replayed.CreatedAt);
        Assert.Equal(now.AddDays(7), replayed.ExpiresAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task SqlDurableCommitOnly_RetentionEnabled_FailsClosedForLegacyOrOptOutRecovery(int? contractVersion)
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore();
        var now = new DateTimeOffset(2026, 8, 28, 7, 0, 0, TimeSpan.Zero);
        var job = CreateCommitOnlyApprovalJob();
        var checkpoint = Assert.IsType<ApprovalCheckpoint>(job.Result?.Approval);
        PrepareCommitOnlyRecoveryCheckpoint(job, checkpoint, now, contractVersion);
        checkpoint.RetainedBranchRetentionId = null;
        checkpoint.RetainedBranchExpiresAt = null;
        await jobStore.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            $"sql-commit-retention-contract-{contractVersion?.ToString() ?? "legacy"}",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            commitRetentionOptions: CreateEnabledCommitRetentionOptions());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None));
        var failed = await manager.GetAsync(job.JobId, CancellationToken.None);

        Assert.Contains("automatic completion is forbidden", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AgentJobStatus.Failed, failed?.Status);
        Assert.Equal("recovery-required", failed?.Result?.Approval?.Decision);
        Assert.Equal(0, retentionStore.RegisterCalls);
        Assert.Equal(0, workspaces.ArchiveCalls);
        Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
    }

    [Fact]
    public async Task SqlDurableCommitOnly_RetentionEnabledWithoutStore_RequiresManualRecovery()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateCommitOnlyApprovalJob();
        await jobStore.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-commit-retention-missing-store-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            commitRetentionOptions: CreateEnabledCommitRetentionOptions());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None));
        var failed = await manager.GetAsync(job.JobId, CancellationToken.None);

        Assert.Contains("no store is configured", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AgentJobStatus.Failed, failed?.Status);
        Assert.Equal("recovery-required", failed?.Result?.Approval?.Decision);
        Assert.Equal(1, failed?.Result?.Approval?.RetainedBranchContractVersion);
        Assert.NotNull(failed?.Result?.Approval?.RetainedBranchRetentionId);
        Assert.Equal(1, workspaces.ArchiveCalls);
        Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
    }

    [Fact]
    public async Task SqlDurableCommitOnly_RetentionDisabled_PersistsExplicitOptOutWithoutRegistration()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore();
        var job = CreateCommitOnlyApprovalJob();
        await jobStore.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-commit-retention-disabled-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            commitRetentionOptions: new AgentCommitRetentionOptions { Enabled = false });

        var completed = await manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None);

        Assert.NotNull(completed);
        Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
        Assert.Equal(0, completed.Result?.Approval?.RetainedBranchContractVersion);
        Assert.Null(completed.Result?.Approval?.RetainedBranchRetentionId);
        Assert.Null(completed.Result?.Approval?.RetainedBranchExpiresAt);
        Assert.Equal(0, retentionStore.RegisterCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SqlDurableNonCommitOnlyDecision_ClearsStaleRetentionIntent(bool approve)
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        var checkpoint = Assert.IsType<ApprovalCheckpoint>(job.Result?.Approval);
        checkpoint.RetainedBranchContractVersion = 1;
        checkpoint.RetainedBranchRetentionId = Guid.NewGuid();
        checkpoint.RetainedBranchExpiresAt = DateTimeOffset.UtcNow.AddDays(7);
        await jobStore.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            $"sql-non-commit-retention-{approve}",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            commitRetentionOptions: CreateEnabledCommitRetentionOptions());

        var completed = approve
            ? await manager.ApproveAsync(job.JobId, ApprovalIntegrationMode.CherryPick, CancellationToken.None)
            : await manager.RejectAsync(job.JobId, CancellationToken.None);

        Assert.NotNull(completed);
        Assert.True(completed.IsTerminal);
        Assert.Null(completed.Result?.Approval?.RetainedBranchContractVersion);
        Assert.Null(completed.Result?.Approval?.RetainedBranchRetentionId);
        Assert.Null(completed.Result?.Approval?.RetainedBranchExpiresAt);
        Assert.Equal(0, retentionStore.RegisterCalls);
    }

    private static AgentRunJob CreateCommitOnlyApprovalJob()
    {
        var job = CreateAwaitingApprovalJob();
        job.Request.ApprovalMode = ApprovalIntegrationMode.CommitOnly;
        var checkpoint = Assert.IsType<ApprovalCheckpoint>(job.Result?.Approval);
        checkpoint.IntegrationMode = ApprovalIntegrationMode.CommitOnly;
        PopulateDurableWorkspaceIdentity(job);
        checkpoint.SourceLockIdentity = checkpoint.WorkspaceSourceIdentity;
        return job;
    }

    private static void PrepareCommitOnlyRecoveryCheckpoint(
        AgentRunJob job,
        ApprovalCheckpoint checkpoint,
        DateTimeOffset now,
        int? contractVersion)
    {
        job.Status = AgentJobStatus.ApprovalIntegrating;
        job.RunStatus = AgentRunStatus.Integrating;
        checkpoint.DecisionJournalVersion = 1;
        checkpoint.DecisionOperationId = Guid.NewGuid();
        checkpoint.DecisionStartedAt = now;
        checkpoint.DecisionExecutionStartedAt = now;
        checkpoint.DecisionPhase = ApprovalDecisionPhase.WorkspaceArchived;
        checkpoint.RetainedBranchContractVersion = contractVersion;
    }

    private static AgentCommitRetentionOptions CreateEnabledCommitRetentionOptions(int retentionHours = 168) =>
        new()
        {
            Enabled = true,
            RetentionHours = retentionHours
        };

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingRetainedGitReferenceStore : IRetainedGitReferenceStore
    {
        private readonly object _sync = new();
        private readonly List<RetainedGitReferenceDefinition> _registrations = [];
        private int _registerCalls;

        public Exception? RegisterFailure { get; set; }
        public bool IdempotentReplay { get; init; }
        public Func<RetainedGitReferenceDefinition, RetainedGitReferenceRegistrationResult>?
            RegistrationResultFactory
        { get; init; }
        public int RegisterCalls => Volatile.Read(ref _registerCalls);
        public IReadOnlyList<RetainedGitReferenceDefinition> Registrations
        {
            get
            {
                lock (_sync) return _registrations.ToArray();
            }
        }

        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(
            RetainedGitReferenceDefinition definition,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _registerCalls);
            lock (_sync) _registrations.Add(definition);
            if (RegisterFailure is not null)
                return Task.FromException<RetainedGitReferenceRegistrationResult>(RegisterFailure);
            return Task.FromResult(
                RegistrationResultFactory?.Invoke(definition) ??
                CreateRegistrationResult(definition, IdempotentReplay));
        }

        public static RetainedGitReferenceRegistrationResult CreateRegistrationResult(
            RetainedGitReferenceDefinition definition,
            bool idempotentReplay)
        {
            var snapshot = new RetainedGitReferenceSnapshot(
                definition,
                RetainedGitReferenceStatus.Pending,
                Revision: 0,
                AttemptCount: 0,
                NextAttemptAt: definition.ExpiresAt,
                LastFailureCode: null,
                UpdatedAt: definition.CreatedAt,
                DispatchedAt: null,
                CompletedAt: null,
                ManualRecoveryAt: null);
            return new RetainedGitReferenceRegistrationResult(snapshot, idempotentReplay);
        }

        public Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(
            RetainedGitReferenceCursor? after,
            DateTimeOffset now,
            int pageSize,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            DateTimeOffset dispatchRecoveryAt,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> TryScheduleRetryAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            DateTimeOffset nextAttemptAt,
            string failureCode,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> TryCompleteAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            string completionCode,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> TryMarkManualRecoveryAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            string failureCode,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(
            DateTimeOffset now,
            int readyCountLimit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
