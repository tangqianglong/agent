using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    [Theory]
    [InlineData(RetainedGitReferenceStatus.DeletionDispatched)]
    [InlineData(RetainedGitReferenceStatus.Completed)]
    [InlineData(RetainedGitReferenceStatus.ManualRecovery)]
    public async Task SqlDurableCommitOnly_NonPendingRegistrationReceipt_RequiresManualRecovery(
        RetainedGitReferenceStatus status)
    {
        await AssertUnsafeRegistrationReceiptRequiresManualRecoveryAsync(definition =>
        {
            var baseline = RecordingRetainedGitReferenceStore
                .CreateRegistrationResult(definition, idempotentReplay: true)
                .Snapshot;
            var dispatchedAt = definition.ExpiresAt.AddSeconds(1);
            var snapshot = status switch
            {
                RetainedGitReferenceStatus.DeletionDispatched => baseline with
                {
                    Status = status,
                    Revision = 1,
                    AttemptCount = 1,
                    NextAttemptAt = dispatchedAt.AddMinutes(2),
                    UpdatedAt = dispatchedAt,
                    DispatchedAt = dispatchedAt
                },
                RetainedGitReferenceStatus.Completed => baseline with
                {
                    Status = status,
                    Revision = 2,
                    AttemptCount = 1,
                    NextAttemptAt = dispatchedAt.AddMinutes(2),
                    LastFailureCode = "reference-deleted",
                    UpdatedAt = dispatchedAt.AddSeconds(1),
                    DispatchedAt = dispatchedAt,
                    CompletedAt = dispatchedAt.AddSeconds(1)
                },
                RetainedGitReferenceStatus.ManualRecovery => baseline with
                {
                    Status = status,
                    Revision = 1,
                    LastFailureCode = "reference-moved",
                    UpdatedAt = dispatchedAt,
                    ManualRecoveryAt = dispatchedAt
                },
                _ => throw new ArgumentOutOfRangeException(nameof(status))
            };
            return new RetainedGitReferenceRegistrationResult(snapshot, IdempotentReplay: true);
        });
    }

    [Theory]
    [InlineData(PendingReceiptDrift.Revision)]
    [InlineData(PendingReceiptDrift.AttemptCount)]
    [InlineData(PendingReceiptDrift.NextAttemptAt)]
    [InlineData(PendingReceiptDrift.LastFailureCode)]
    [InlineData(PendingReceiptDrift.UpdatedAt)]
    [InlineData(PendingReceiptDrift.DispatchedAt)]
    [InlineData(PendingReceiptDrift.CompletedAt)]
    [InlineData(PendingReceiptDrift.ManualRecoveryAt)]
    public async Task SqlDurableCommitOnly_DriftedPendingLifecycleReceipt_RequiresManualRecovery(
        PendingReceiptDrift drift)
    {
        await AssertUnsafeRegistrationReceiptRequiresManualRecoveryAsync(definition =>
        {
            var baseline = RecordingRetainedGitReferenceStore
                .CreateRegistrationResult(definition, idempotentReplay: true)
                .Snapshot;
            var driftedAt = definition.CreatedAt.AddSeconds(1);
            var snapshot = drift switch
            {
                PendingReceiptDrift.Revision => baseline with { Revision = 1 },
                PendingReceiptDrift.AttemptCount => baseline with { AttemptCount = 1 },
                PendingReceiptDrift.NextAttemptAt => baseline with
                { NextAttemptAt = definition.ExpiresAt.AddSeconds(1) },
                PendingReceiptDrift.LastFailureCode => baseline with
                { LastFailureCode = "unexpected-state" },
                PendingReceiptDrift.UpdatedAt => baseline with { UpdatedAt = driftedAt },
                PendingReceiptDrift.DispatchedAt => baseline with { DispatchedAt = driftedAt },
                PendingReceiptDrift.CompletedAt => baseline with { CompletedAt = driftedAt },
                PendingReceiptDrift.ManualRecoveryAt => baseline with { ManualRecoveryAt = driftedAt },
                _ => throw new ArgumentOutOfRangeException(nameof(drift))
            };
            return new RetainedGitReferenceRegistrationResult(snapshot, IdempotentReplay: true);
        });
    }

    [Fact]
    public async Task SqlDurableCommitOnly_ExpiredFrozenIntent_FailsClosedBeforeLedgerRegistration()
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore();
        var now = new DateTimeOffset(2026, 8, 28, 8, 0, 0, TimeSpan.Zero);
        var createdAt = now.AddDays(-2);
        var job = CreateCommitOnlyApprovalJob();
        var checkpoint = Assert.IsType<ApprovalCheckpoint>(job.Result?.Approval);
        PrepareCommitOnlyRecoveryCheckpoint(job, checkpoint, createdAt, contractVersion: 1);
        checkpoint.RetainedBranchRetentionId = checkpoint.DecisionOperationId;
        checkpoint.RetainedBranchExpiresAt = now.AddSeconds(-1);
        await jobStore.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(
            orchestrator,
            git,
            workspaces,
            retainedGitReferenceStore: retentionStore);
        using var manager = CreateManager(
            services,
            jobStore,
            "sql-commit-retention-expired-intent-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            timeProvider: new FixedTimeProvider(now),
            commitRetentionOptions: new AgentCommitRetentionOptions { Enabled = true, RetentionHours = 168 });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None));
        var failed = await manager.GetAsync(job.JobId, CancellationToken.None);

        Assert.Contains("already expired", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, retentionStore.RegisterCalls);
        Assert.Equal(0, workspaces.ArchiveCalls);
        Assert.Equal(AgentJobStatus.Failed, failed?.Status);
        Assert.Equal("recovery-required", failed?.Result?.Approval?.Decision);
        Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
    }

    private async Task AssertUnsafeRegistrationReceiptRequiresManualRecoveryAsync(
        Func<RetainedGitReferenceDefinition, RetainedGitReferenceRegistrationResult> receiptFactory)
    {
        var jobStore = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var retentionStore = new RecordingRetainedGitReferenceStore
        {
            RegistrationResultFactory = receiptFactory
        };
        var now = new DateTimeOffset(2026, 8, 28, 8, 30, 0, TimeSpan.Zero);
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
            $"sql-commit-retention-receipt-{Guid.NewGuid():N}",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            timeProvider: new FixedTimeProvider(now),
            commitRetentionOptions: new AgentCommitRetentionOptions { Enabled = true, RetentionHours = 168 });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None));
        var failed = await manager.GetAsync(job.JobId, CancellationToken.None);

        Assert.Contains("durable identity", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, retentionStore.RegisterCalls);
        Assert.Equal(1, workspaces.ArchiveCalls);
        Assert.Equal(AgentJobStatus.Failed, failed?.Status);
        Assert.Equal("recovery-required", failed?.Result?.Approval?.Decision);
        Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
    }

    public enum PendingReceiptDrift
    {
        Revision,
        AttemptCount,
        NextAttemptAt,
        LastFailureCode,
        UpdatedAt,
        DispatchedAt,
        CompletedAt,
        ManualRecoveryAt
    }
}
