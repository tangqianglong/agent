using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    [Fact]
    public async Task SqlDurableCandidate_PersistsV2RetentionBeforePublishingAwaitingApproval()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new CandidateApprovalOrchestrator(leaseAccessor);
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var observedRegistrations = 0;
        var retentionStore = new RecordingRetainedGitReferenceStore
        {
            RegistrationObserver = _ => Assert.Equal(
                Interlocked.Increment(ref observedRegistrations) == 1 ? 0 : 1,
                jobStore.AwaitingApprovalSaveLeasedCalls)
        };

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            executionLeaseAccessor: leaseAccessor,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-candidate-retention-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            commitRetentionOptions: CreateEnabledCommitRetentionOptions(retentionHours: 72));
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var request = CreateRequest();
            request.CommitChanges = true;
            request.RequireHumanApproval = true;
            request.ApprovalMode = ApprovalIntegrationMode.CommitOnly;

            var created = await manager.CreateAsync(request, null, CancellationToken.None);
            var awaiting = await WaitForAsync(
                manager,
                created.JobId,
                job => job.Status == AgentJobStatus.AwaitingApproval,
                TimeSpan.FromSeconds(5));
            var checkpoint = Assert.IsType<ApprovalCheckpoint>(awaiting.Result?.Approval);
            var definition = Assert.Single(retentionStore.Registrations);
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Equal(2, checkpoint.RetainedBranchContractVersion);
            Assert.Equal(definition.RetentionId, checkpoint.RetainedBranchRetentionId);
            Assert.Equal(definition.CreatedAt, checkpoint.RetainedBranchCreatedAt);
            Assert.Equal(definition.ExpiresAt, checkpoint.RetainedBranchExpiresAt);
            Assert.Equal(TimeSpan.FromHours(72), definition.ExpiresAt - definition.CreatedAt);
            Assert.Equal(created.JobId, definition.JobId);
            Assert.Equal(checkpoint.WorkspaceRunId, definition.RunId);
            Assert.Equal(checkpoint.WorkspaceRunAttemptId, definition.RunAttemptId);
            Assert.Equal(checkpoint.WorkspaceId, definition.WorkspaceId);
            Assert.Equal(checkpoint.WorkspaceGeneration, definition.WorkspaceGeneration);
            Assert.Equal(checkpoint.WorkspaceRepositoryIdentity, definition.RepositoryIdentity);
            Assert.Equal(checkpoint.SourceLockIdentity, definition.SourceLockIdentity);
            Assert.Equal($"refs/heads/{checkpoint.TemporaryBranch}", definition.ReferenceName);
            Assert.Equal(checkpoint.CommitSha, definition.ExpectedObjectId);
            Assert.Equal(1, jobStore.AwaitingApprovalSaveLeasedCalls);
            Assert.Contains(events, item => item.Progress.EventType == "job.awaiting-approval");
            Assert.Equal(0, workspaces.QuarantineCalls);

            var completed = await manager.ApproveAsync(
                created.JobId,
                ApprovalIntegrationMode.CommitOnly,
                CancellationToken.None);

            Assert.NotNull(completed);
            Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
            var completedCheckpoint = Assert.IsType<ApprovalCheckpoint>(completed.Result?.Approval);
            Assert.Equal(checkpoint.RetainedBranchContractVersion, completedCheckpoint.RetainedBranchContractVersion);
            Assert.Equal(checkpoint.RetainedBranchRetentionId, completedCheckpoint.RetainedBranchRetentionId);
            Assert.Equal(checkpoint.RetainedBranchCreatedAt, completedCheckpoint.RetainedBranchCreatedAt);
            Assert.Equal(checkpoint.RetainedBranchExpiresAt, completedCheckpoint.RetainedBranchExpiresAt);
            var registrations = retentionStore.Registrations;
            Assert.Equal(2, registrations.Count);
            Assert.Equal(registrations[0], registrations[1]);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlDurableCandidate_UnavailableRetentionStore_FailsClosedAndPreservesV2Identity()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new CandidateApprovalOrchestrator(leaseAccessor);
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore
        {
            RegisterFailure = new RetainedGitReferenceStoreUnavailableException("database unavailable")
        };

        await using var services = CreateServices(
            orchestrator,
            workspaces: workspaces,
            executionLeaseAccessor: leaseAccessor,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-candidate-retention-unavailable-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            commitRetentionOptions: CreateEnabledCommitRetentionOptions());
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var request = CreateRequest();
            request.CommitChanges = true;
            request.RequireHumanApproval = true;
            var created = await manager.CreateAsync(request, null, CancellationToken.None);
            var failed = await WaitForAsync(
                manager,
                created.JobId,
                job => job.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var checkpoint = Assert.IsType<ApprovalCheckpoint>(failed.Result?.Approval);
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Equal("recovery-required", checkpoint.Decision);
            Assert.Equal(2, checkpoint.RetainedBranchContractVersion);
            Assert.NotNull(checkpoint.RetainedBranchRetentionId);
            Assert.NotNull(checkpoint.RetainedBranchCreatedAt);
            Assert.NotNull(checkpoint.RetainedBranchExpiresAt);
            Assert.Equal(1, retentionStore.RegisterCalls);
            Assert.Equal(0, jobStore.AwaitingApprovalSaveLeasedCalls);
            Assert.DoesNotContain(events, item => item.Progress.EventType == "job.awaiting-approval");
            Assert.Equal(1, workspaces.QuarantineCalls);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlDurableCandidate_DriftedRetentionReceipt_FailsClosedAndPreservesV2Identity()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new CandidateApprovalOrchestrator(leaseAccessor);
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore
        {
            RegistrationResultFactory = definition =>
                RecordingRetainedGitReferenceStore.CreateRegistrationResult(
                    definition with { ExpectedObjectId = new string('d', 40) },
                    idempotentReplay: true)
        };

        await using var services = CreateServices(
            orchestrator,
            workspaces: workspaces,
            executionLeaseAccessor: leaseAccessor,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-candidate-retention-drift-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            commitRetentionOptions: CreateEnabledCommitRetentionOptions());
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var request = CreateRequest();
            request.CommitChanges = true;
            request.RequireHumanApproval = true;
            var created = await manager.CreateAsync(request, null, CancellationToken.None);
            var failed = await WaitForAsync(
                manager,
                created.JobId,
                job => job.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var checkpoint = Assert.IsType<ApprovalCheckpoint>(failed.Result?.Approval);
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Equal("recovery-required", checkpoint.Decision);
            Assert.Equal(2, checkpoint.RetainedBranchContractVersion);
            Assert.NotNull(checkpoint.RetainedBranchRetentionId);
            Assert.NotNull(checkpoint.RetainedBranchCreatedAt);
            Assert.NotNull(checkpoint.RetainedBranchExpiresAt);
            Assert.Single(retentionStore.Registrations);
            Assert.Equal(0, jobStore.AwaitingApprovalSaveLeasedCalls);
            Assert.DoesNotContain(events, item => item.Progress.EventType == "job.awaiting-approval");
            Assert.Equal(1, workspaces.QuarantineCalls);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SqlDurableCandidate_CherryPickOrReject_PreservesV2RetentionIdentity(bool approve)
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new CandidateApprovalOrchestrator(leaseAccessor);
        var git = new CountingApprovalGitTool
        {
            Head = "ac2cba30b3280cefa03412d53b127505e20f757d",
            IntegratedTree = new string('1', 40)
        };
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore();

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            executionLeaseAccessor: leaseAccessor,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            $"sql-candidate-retention-decision-{approve}",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            commitRetentionOptions: CreateEnabledCommitRetentionOptions());
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var request = CreateRequest();
            request.CommitChanges = true;
            request.RequireHumanApproval = true;
            request.ApprovalMode = ApprovalIntegrationMode.CherryPick;
            var created = await manager.CreateAsync(request, null, CancellationToken.None);
            var awaiting = await WaitForAsync(
                manager,
                created.JobId,
                job => job.Status == AgentJobStatus.AwaitingApproval,
                TimeSpan.FromSeconds(5));
            var checkpoint = Assert.IsType<ApprovalCheckpoint>(awaiting.Result?.Approval);
            var contractVersion = checkpoint.RetainedBranchContractVersion;
            var retentionId = checkpoint.RetainedBranchRetentionId;
            var createdAt = checkpoint.RetainedBranchCreatedAt;
            var expiresAt = checkpoint.RetainedBranchExpiresAt;

            var completed = approve
                ? await manager.ApproveAsync(
                    created.JobId,
                    ApprovalIntegrationMode.CherryPick,
                    CancellationToken.None)
                : await manager.RejectAsync(created.JobId, CancellationToken.None);

            Assert.NotNull(completed);
            Assert.True(completed.IsTerminal);
            var completedCheckpoint = Assert.IsType<ApprovalCheckpoint>(completed.Result?.Approval);
            Assert.Equal(approve ? "approved" : "rejected", completedCheckpoint.Decision);
            Assert.Equal(2, contractVersion);
            Assert.Equal(contractVersion, completedCheckpoint.RetainedBranchContractVersion);
            Assert.Equal(retentionId, completedCheckpoint.RetainedBranchRetentionId);
            Assert.Equal(createdAt, completedCheckpoint.RetainedBranchCreatedAt);
            Assert.Equal(expiresAt, completedCheckpoint.RetainedBranchExpiresAt);
            Assert.Single(retentionStore.Registrations);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlDurableCandidate_SafeToRetryPreservesV2RetentionIdentity()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new CandidateApprovalOrchestrator(leaseAccessor);
        var git = new CountingApprovalGitTool { RepositorySafetyFailure = "unsafe repository" };
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore();

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            executionLeaseAccessor: leaseAccessor,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-candidate-retention-safe-retry",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            commitRetentionOptions: CreateEnabledCommitRetentionOptions());
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var request = CreateRequest();
            request.CommitChanges = true;
            request.RequireHumanApproval = true;
            request.ApprovalMode = ApprovalIntegrationMode.CherryPick;
            var created = await manager.CreateAsync(request, null, CancellationToken.None);
            var awaiting = await WaitForAsync(
                manager,
                created.JobId,
                job => job.Status == AgentJobStatus.AwaitingApproval,
                TimeSpan.FromSeconds(5));
            var checkpoint = Assert.IsType<ApprovalCheckpoint>(awaiting.Result?.Approval);
            var retentionId = checkpoint.RetainedBranchRetentionId;
            var createdAt = checkpoint.RetainedBranchCreatedAt;
            var expiresAt = checkpoint.RetainedBranchExpiresAt;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
                created.JobId,
                ApprovalIntegrationMode.CherryPick,
                CancellationToken.None));
            var retryable = await manager.GetAsync(created.JobId, CancellationToken.None);
            var retryCheckpoint = Assert.IsType<ApprovalCheckpoint>(retryable?.Result?.Approval);

            Assert.Contains("checkout", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(AgentJobStatus.AwaitingApproval, retryable?.Status);
            Assert.Null(retryCheckpoint.Decision);
            Assert.Null(retryCheckpoint.DecisionOperationId);
            Assert.Null(retryCheckpoint.DecisionStartedAt);
            Assert.Null(retryCheckpoint.DecisionExecutionStartedAt);
            Assert.Null(retryCheckpoint.DecisionPhase);
            Assert.Equal(2, retryCheckpoint.RetainedBranchContractVersion);
            Assert.Equal(retentionId, retryCheckpoint.RetainedBranchRetentionId);
            Assert.Equal(createdAt, retryCheckpoint.RetainedBranchCreatedAt);
            Assert.Equal(expiresAt, retryCheckpoint.RetainedBranchExpiresAt);
            Assert.Single(retentionStore.Registrations);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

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
        Assert.Null(checkpoint.RetainedBranchCreatedAt);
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
        Assert.Null(completed.Result?.Approval?.RetainedBranchCreatedAt);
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
        checkpoint.RetainedBranchCreatedAt = DateTimeOffset.UtcNow.AddDays(-1);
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
        Assert.Null(completed.Result?.Approval?.RetainedBranchCreatedAt);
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
    private sealed class CandidateApprovalOrchestrator(IAgentExecutionLeaseAccessor leaseAccessor) : IAgentOrchestrator
    {
        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(
                new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(
                new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lease = leaseAccessor.Current
                ?? throw new InvalidOperationException("The durable execution lease was not installed.");
            if (lease.RunId != executionContext.RunId ||
                lease.RunAttemptId != executionContext.RunAttemptId ||
                lease.AttemptNo != executionContext.AttemptNo)
            {
                throw new InvalidOperationException("The durable execution lease drifted from its execution context.");
            }

            var workspaceId = OperationIdentity.CreateNodeExecutionId(
                executionContext.RunId,
                "candidate-approval-workspace/v1");
            var workspaceGeneration = OperationIdentity.CreateNodeExecutionId(
                executionContext.RunAttemptId,
                "candidate-approval-generation/v1");
            var sourceIdentity = request.SourceIdentity
                ?? throw new InvalidOperationException("Candidate approval requires a durable source identity.");
            var worktreePath = Path.Combine(
                Path.GetTempPath(),
                "coding-agent-candidate-approval",
                lease.JobId.ToString("N"));
            const string commitSha = "2a169e47115d952745ea78291a2c341187046086";

            return Task.FromResult(new AgentRunResult
            {
                RunId = executionContext.RunId,
                ConversationId = request.ConversationId ?? Guid.Empty,
                ResourceOwner = request.ResourceOwner,
                Status = AgentRunStatus.AwaitingApproval,
                CommitSha = commitSha,
                Approval = new ApprovalCheckpoint
                {
                    RepositoryRoot = request.ProjectPath,
                    SourcePath = request.ProjectPath,
                    SourceLockIdentity = sourceIdentity,
                    WorktreePath = worktreePath,
                    TemporaryBranch = $"coding-agent/candidate-{lease.JobId:N}",
                    BaseHeadSha = "ac2cba30b3280cefa03412d53b127505e20f757d",
                    SourceStatus = "clean",
                    CommitSha = commitSha,
                    IntegrationMode = request.ApprovalMode,
                    WorkspaceCheckpointManaged = true,
                    WorkspaceJobId = lease.JobId,
                    WorkspaceRunId = executionContext.RunId,
                    WorkspaceRunAttemptId = executionContext.RunAttemptId,
                    WorkspaceAttemptNo = executionContext.AttemptNo,
                    WorkspaceId = workspaceId,
                    WorkspaceGeneration = workspaceGeneration,
                    WorkspaceMarkerRoot = worktreePath,
                    WorkspaceMarkerHash = new string('b', 64),
                    WorkspaceSourceIdentity = sourceIdentity,
                    WorkspaceRepositoryIdentity = "repository-sha256:" + new string('2', 64),
                    WorkspaceProjectRelativePath = "."
                }
            });
        }
    }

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
        public Action<RetainedGitReferenceDefinition>? RegistrationObserver { get; init; }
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
            RegistrationObserver?.Invoke(definition);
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
