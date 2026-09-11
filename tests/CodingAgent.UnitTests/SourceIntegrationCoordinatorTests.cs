using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class SourceIntegrationCoordinatorTests
{
    private const string PreTreeHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PostTreeHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string PartialTreeHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string ValidationHash = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
    private const string BaseCommitSha = "1111111111111111111111111111111111111111";
    private const string IntegrationCommitSha = "2222222222222222222222222222222222222222";
    private const string DriftCommitSha = "3333333333333333333333333333333333333333";

    [Fact]
    public async Task ExecuteAsync_WithoutCommit_CompletesFullPath()
    {
        var fixture = CreateFixture(commitRequested: false);
        var validation = SuccessfulValidation();
        var validationCalls = 0;

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ =>
            {
                validationCalls++;
                return Task.FromResult(validation);
            },
            CancellationToken.None);

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.Completed, result.TerminalState);
        Assert.Same(validation, result.Validation);
        Assert.Null(result.CommitSha);
        Assert.Equal(SourceIntegrationState.Completed, snapshot.State);
        Assert.Equal(PostTreeHash, snapshot.PatchAppliedTreeHash);
        Assert.Equal(PostTreeHash, snapshot.CompletionTreeHash);
        Assert.NotNull(snapshot.ValidationHash);
        Assert.Equal(1, validationCalls);
        Assert.Single(fixture.PatchApplier.AppliedPatches);
        Assert.True(fixture.SourceMutationLease.EnsureCalls >= 1);
        Assert.Equal(0, fixture.Git.CommitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WithCommit_CommitsFullPathWithDurableTrailer()
    {
        var fixture = CreateFixture(commitRequested: true);
        var validation = SuccessfulValidation();

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(validation),
            CancellationToken.None);

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
        Assert.Same(validation, result.Validation);
        Assert.Equal(IntegrationCommitSha, result.CommitSha);
        Assert.Equal(SourceIntegrationState.Committed, snapshot.State);
        Assert.Equal(IntegrationCommitSha, snapshot.CommitSha);
        Assert.Equal(1, fixture.Git.CommitCalls);
        Assert.True(fixture.SourceMutationLease.EnsureCalls >= 2);
        Assert.Contains(
            $"Coding-Agent-Run-Attempt: {fixture.Execution.Lease.RunAttemptId:N}",
            Assert.Single(fixture.Git.CommitMessages),
            StringComparison.Ordinal);
        Assert.Equal(["src/Example.cs"], Assert.Single(fixture.Git.CommitPaths));
    }

    [Fact]
    public async Task ExecuteAsync_WithAtomicReferenceUpdate_PersistsCandidateBeforePublishingReference()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        var validation = SuccessfulValidation();
        fixture.Journal.AfterTransitionAsync = (transition, _, _) =>
            transition.TargetState == SourceIntegrationState.RefUpdatePending
                ? Task.FromException(new InvalidOperationException("Injected crash after durable publication intent."))
                : Task.CompletedTask;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(validation),
                CancellationToken.None));

        var pending = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RefUpdatePending, pending.State);
        Assert.Equal(IntegrationCommitSha, pending.CommitSha);
        Assert.Equal(BaseCommitSha, fixture.Git.ReferenceObjectId);
        Assert.Equal(1, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
        Assert.Equal(0, fixture.Git.CommitCalls);

        fixture.Journal.AfterTransitionAsync = null;
        var validationCalls = 0;
        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ =>
            {
                validationCalls++;
                return Task.FromResult(validation);
            },
            CancellationToken.None);

        var committed = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
        Assert.Equal(IntegrationCommitSha, result.CommitSha);
        Assert.Equal(SourceIntegrationState.Committed, committed.State);
        Assert.Equal(IntegrationCommitSha, fixture.Git.ReferenceObjectId);
        Assert.Equal(1, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(1, fixture.Git.CompareExchangeCalls);
        Assert.Equal(0, fixture.Git.CommitCalls);
        Assert.Equal(0, validationCalls);
        Assert.Contains(
            $"Coding-Agent-Run-Attempt: {fixture.Execution.Lease.RunAttemptId:N}",
            Assert.Single(fixture.Git.CommitObjectMessages),
            StringComparison.Ordinal);
        Assert.Equal(["src/Example.cs"], Assert.Single(fixture.Git.CommitObjectPaths));
    }

    [Fact]
    public async Task ExecuteAsync_AtomicDetachedHeadDefinitionIsRejectedBeforeJournalOrMutation()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        var execution = fixture.Execution with { TargetReferenceName = "HEAD" };

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Coordinator.ExecuteAsync(
                execution,
                _ => Task.FromResult(SuccessfulValidation()),
                CancellationToken.None));

        Assert.Contains("detached HEAD", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Journal.GetOrCreateCalls);
        Assert.Equal(0, fixture.Fingerprint.ObserveCalls);
        Assert.Empty(fixture.PatchApplier.AppliedPatchSets);
        Assert.Equal(0, fixture.SourceMutationLease.EnsureCalls);
        Assert.Equal(0, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAtomicWorktreeBranchDriftsAtPrepared_QuarantinesBeforePatchMutation()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        fixture.Git.CurrentReference = "refs/heads/feature";
        var validationCalls = 0;

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ =>
                {
                    validationCalls++;
                    return Task.FromResult(SuccessfulValidation());
                },
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("target-worktree-reference-drift", snapshot.ManualRecoveryReason);
        Assert.Equal(0, validationCalls);
        Assert.Empty(fixture.PatchApplier.AppliedPatchSets);
        Assert.Equal(0, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
        Assert.Equal(BaseCommitSha, fixture.Git.ReferenceObjectId);
    }

    [Fact]
    public async Task ExecuteAsync_WhenPatchApplyingTakeoverFindsAtomicWorktreeBranchDrift_DoesNotResumePatch()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        await SeedAsync(fixture, fixture.Execution.Lease, SourceIntegrationState.PatchApplying);
        fixture.Git.CurrentReference = "refs/heads/feature";

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not run after branch drift."),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("target-worktree-reference-drift", snapshot.ManualRecoveryReason);
        Assert.Empty(fixture.PatchApplier.AppliedPatchSets);
        Assert.Equal(0, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAtomicWorktreeBranchDriftsImmediatelyBeforePatchDispatch_Quarantines()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        fixture.Git.CurrentReferenceResults.Enqueue("refs/heads/main");
        fixture.Git.CurrentReferenceResults.Enqueue("refs/heads/main");
        fixture.Git.CurrentReferenceResults.Enqueue("refs/heads/feature");

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not run after branch drift."),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("target-worktree-reference-drift", snapshot.ManualRecoveryReason);
        Assert.Equal(3, fixture.Git.GetCurrentReferenceCalls);
        Assert.Empty(fixture.PatchApplier.AppliedPatchSets);
        Assert.Equal(0, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAtomicWorktreeBranchDriftsImmediatelyBeforeRollbackDispatch_Quarantines()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.CurrentReferenceResults.Enqueue("refs/heads/main");
        fixture.Git.CurrentReferenceResults.Enqueue("refs/heads/main");
        fixture.Git.CurrentReferenceResults.Enqueue("refs/heads/feature");

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(FailedValidation()),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("target-worktree-reference-drift", snapshot.ManualRecoveryReason);
        Assert.Equal(3, fixture.Git.GetCurrentReferenceCalls);
        Assert.Empty(fixture.PatchApplier.AppliedPatchSets);
        Assert.Equal(0, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAtomicWorktreeBranchDriftsBeforeCommitObject_QuarantinesWithoutCandidate()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.CommitObjectCreating);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.CurrentReference = "refs/heads/feature";

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not replay before candidate creation."),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("target-worktree-reference-drift", snapshot.ManualRecoveryReason);
        Assert.Equal(0, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
        Assert.Equal(BaseCommitSha, fixture.Git.ReferenceObjectId);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAtomicWorktreeBranchDriftsBeforeReferenceCas_QuarantinesWithoutPublishing()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.CommitObjectCreating,
            SourceIntegrationState.RefUpdatePending);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.CurrentReference = "refs/heads/feature";

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not replay before reference CAS."),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("target-worktree-reference-drift", snapshot.ManualRecoveryReason);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
        Assert.Equal(BaseCommitSha, fixture.Git.ReferenceObjectId);
    }

    [Fact]
    public async Task ExecuteAsync_WhenWorktreeBranchDriftsAfterSuccessfulCas_QuarantinesPublishedIntent()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.CommitObjectCreating,
            SourceIntegrationState.RefUpdatePending);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.OnCompareExchangeAsync = _ =>
        {
            fixture.Git.ReferenceObjectId = IntegrationCommitSha;
            fixture.Git.CurrentReference = "refs/heads/feature";
            return Task.FromResult(new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Updated,
                ReferenceName = "refs/heads/main",
                ObservedObjectId = IntegrationCommitSha
            });
        };

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not replay after publication intent."),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("target-worktree-reference-drift", snapshot.ManualRecoveryReason);
        Assert.Equal(IntegrationCommitSha, snapshot.CommitSha);
        Assert.Equal(IntegrationCommitSha, fixture.Git.ReferenceObjectId);
        Assert.Equal(1, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAtomicReferenceAlreadyPublished_ReconcilesWithoutSecondCas()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.CommitObjectCreating,
            SourceIntegrationState.RefUpdatePending);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.ReferenceObjectId = IntegrationCommitSha;

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => throw new InvalidOperationException("Validation must not replay after publication intent."),
            CancellationToken.None);

        Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
        Assert.Equal(IntegrationCommitSha, result.CommitSha);
        Assert.Equal(0, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAtomicTargetReferenceDrifts_QuarantinesWithoutCas()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.CommitObjectCreating,
            SourceIntegrationState.RefUpdatePending);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.ReferenceObjectId = DriftCommitSha;

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not replay after publication intent."),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("ref-update-conflict", snapshot.ManualRecoveryReason);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAtomicCasFailsAndReferenceRemainsBase_LeavesRetryableIntent()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.CommitObjectCreating,
            SourceIntegrationState.RefUpdatePending);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.OnCompareExchangeAsync = _ => Task.FromResult(new GitReferenceUpdateResult
        {
            Status = GitReferenceUpdateStatus.Failed,
            ReferenceName = "refs/heads/main",
            ObservedObjectId = BaseCommitSha,
            StandardError = "transient update-ref failure"
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not replay after publication intent."),
                CancellationToken.None));

        var pending = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RefUpdatePending, pending.State);
        Assert.Equal(IntegrationCommitSha, pending.CommitSha);
        Assert.Equal(BaseCommitSha, fixture.Git.ReferenceObjectId);

        fixture.Git.OnCompareExchangeAsync = null;
        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => throw new InvalidOperationException("Validation must not replay after publication intent."),
            CancellationToken.None);

        Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
        Assert.Equal(IntegrationCommitSha, fixture.Git.ReferenceObjectId);
        Assert.Equal(2, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenPatchApplyingAlreadyHasPostTree_ReconcilesWithoutReapplying()
    {
        var fixture = CreateFixture(commitRequested: false);
        await SeedAsync(fixture, fixture.Execution.Lease, SourceIntegrationState.PatchApplying);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        var validationCalls = 0;

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ =>
            {
                validationCalls++;
                return Task.FromResult(SuccessfulValidation());
            },
            CancellationToken.None);

        Assert.Equal(SourceIntegrationState.Completed, result.TerminalState);
        Assert.Empty(fixture.PatchApplier.AppliedPatches);
        Assert.Equal(1, validationCalls);
        Assert.Equal(SourceIntegrationState.Completed, (await ReadSnapshotAsync(fixture)).State);
    }

    [Fact]
    public async Task ExecuteAsync_WhenPatchApplyingTreeIsPartial_ResumesDurablePatchSet()
    {
        var fixture = CreateFixture(commitRequested: false);
        await SeedAsync(fixture, fixture.Execution.Lease, SourceIntegrationState.PatchApplying);
        fixture.Fingerprint.ObservedTreeHash = PartialTreeHash;
        var validationCalls = 0;

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ =>
            {
                validationCalls++;
                return Task.FromResult(SuccessfulValidation());
            },
            CancellationToken.None);

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.Completed, result.TerminalState);
        Assert.Equal(SourceIntegrationState.Completed, snapshot.State);
        var request = Assert.Single(fixture.PatchApplier.AppliedPatchSets);
        Assert.Equal(SourceIntegrationMutationPhase.Apply, request.Phase);
        Assert.Equal(
            $"source-integration/apply/{fixture.Fingerprint.Fingerprint.PatchSetHash}",
            request.Context.NodeKey);
        Assert.Single(fixture.PatchApplier.AppliedPatches);
        Assert.Equal(1, validationCalls);
    }

    [Fact]
    public async Task ExecuteAsync_AfterProcessExitWithPartialApply_NewCoordinatorResumes()
    {
        var fixture = CreateFixture(commitRequested: false);
        var injected = false;
        fixture.PatchApplier.OnApplyAsync = (_, _) =>
        {
            if (!injected)
            {
                injected = true;
                fixture.Fingerprint.ObservedTreeHash = PartialTreeHash;
                throw new IOException("Injected process exit after one durable child operation.");
            }

            fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<IOException>(() => fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(SuccessfulValidation()),
            CancellationToken.None));
        Assert.Equal(SourceIntegrationState.PatchApplying, (await ReadSnapshotAsync(fixture)).State);

        var takeoverPatchApplier = new FakePatchApplier(fixture.Fingerprint);
        var takeover = new SourceIntegrationCoordinator(
            fixture.Journal,
            fixture.Fingerprint,
            takeoverPatchApplier,
            fixture.Git,
            NullLogger<SourceIntegrationCoordinator>.Instance);
        var result = await takeover.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(SuccessfulValidation()),
            CancellationToken.None);

        Assert.Equal(SourceIntegrationState.Completed, result.TerminalState);
        Assert.Equal(SourceIntegrationState.Completed, (await ReadSnapshotAsync(fixture)).State);
        var takeoverRequest = Assert.Single(takeoverPatchApplier.AppliedPatchSets);
        Assert.Equal(SourceIntegrationMutationPhase.Apply, takeoverRequest.Phase);
        Assert.Equal(
            fixture.PatchApplier.AppliedPatchSets.Single().Context.NodeKey,
            takeoverRequest.Context.NodeKey);
    }

    [Fact]
    public async Task ExecuteAsync_AfterProcessExitWithPartialRollback_NewCoordinatorResumes()
    {
        var fixture = CreateFixture(commitRequested: false);
        var rollbackInterrupted = false;
        fixture.PatchApplier.OnApplyAsync = (patch, _) =>
        {
            if (!patch.WorkItemId.StartsWith("rollback/", StringComparison.Ordinal))
            {
                fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
                return Task.CompletedTask;
            }

            if (!rollbackInterrupted)
            {
                rollbackInterrupted = true;
                fixture.Fingerprint.ObservedTreeHash = PartialTreeHash;
                throw new IOException("Injected process exit during durable rollback.");
            }

            fixture.Fingerprint.ObservedTreeHash = PreTreeHash;
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<IOException>(() => fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(FailedValidation()),
            CancellationToken.None));
        Assert.Equal(SourceIntegrationState.RollingBack, (await ReadSnapshotAsync(fixture)).State);

        var takeoverPatchApplier = new FakePatchApplier(fixture.Fingerprint);
        var takeover = new SourceIntegrationCoordinator(
            fixture.Journal,
            fixture.Fingerprint,
            takeoverPatchApplier,
            fixture.Git,
            NullLogger<SourceIntegrationCoordinator>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => takeover.ExecuteAsync(
            fixture.Execution,
            _ => throw new InvalidOperationException("Validation must not replay during rollback recovery."),
            CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        Assert.Equal(PreTreeHash, snapshot.RollbackTreeHash);
        Assert.Equal(SourceIntegrationMutationPhase.Rollback,
            Assert.Single(takeoverPatchApplier.AppliedPatchSets).Phase);
    }

    [Fact]
    public async Task ExecuteAsync_WhenChildFileOperationIsManualRecovery_QuarantinesParent()
    {
        var fixture = CreateFixture(commitRequested: false);
        fixture.PatchApplier.OnApplyPatchSetAsync = (_, _) =>
            throw new DurableOperationUnknownDispatchException("Injected child manual recovery.");

        var exception = await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(SuccessfulValidation()),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Contains("patch-child-operation-unknown", exception.Message, StringComparison.Ordinal);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("patch-child-operation-unknown", snapshot.ManualRecoveryReason);
    }

    [Fact]
    public async Task ExecuteAsync_WhenPatchSetReturnsWithoutPostTree_FailsClosedAtTreeBarrier()
    {
        var fixture = CreateFixture(commitRequested: false);
        fixture.PatchApplier.OnApplyPatchSetAsync = (_, _) =>
        {
            fixture.Fingerprint.ObservedTreeHash = PartialTreeHash;
            return Task.CompletedTask;
        };

        var exception = await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(SuccessfulValidation()),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Contains("patch-post-tree-mismatch", exception.Message, StringComparison.Ordinal);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("patch-post-tree-mismatch", snapshot.ManualRecoveryReason);
    }

    [Fact]
    public async Task ExecuteAsync_WhenValidationFails_AppliesInversePatchAndEndsRolledBack()
    {
        var fixture = CreateFixture(commitRequested: false);
        var failedValidation = FailedValidation();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(failedValidation),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Contains("rolled back", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        Assert.Equal(PreTreeHash, snapshot.RollbackTreeHash);
        Assert.Equal(PreTreeHash, fixture.Fingerprint.ObservedTreeHash);
        Assert.Equal(2, fixture.PatchApplier.AppliedPatches.Count);

        var inverse = fixture.PatchApplier.AppliedPatches[1];
        Assert.Equal("rollback/work-1", inverse.WorkItemId);
        var inverseChange = Assert.Single(inverse.Changes);
        Assert.Equal(PatchOperation.Update, inverseChange.Operation);
        Assert.Equal("after", inverseChange.OriginalContent);
        Assert.Equal("before", inverseChange.NewContent);
        Assert.Equal(0, fixture.Git.CommitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WithHigherFencingToken_TakesOverExistingCheckpoint()
    {
        var fixture = CreateFixture(commitRequested: false);
        var oldLease = fixture.Execution.Lease with
        {
            LeaseOwner = "worker-old",
            FencingToken = fixture.Execution.Lease.FencingToken - 1
        };
        await SeedAsync(fixture, oldLease, SourceIntegrationState.PatchApplying);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(SuccessfulValidation()),
            CancellationToken.None);

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.Completed, result.TerminalState);
        Assert.Equal(fixture.Execution.Lease, snapshot.LastLease);
        Assert.Equal(fixture.Execution.Lease.FencingToken, snapshot.LastFencingToken);
        Assert.Empty(fixture.PatchApplier.AppliedPatches);
        await Assert.ThrowsAsync<SourceIntegrationConcurrencyException>(() =>
            fixture.Journal.AcquireAsync(oldLease, snapshot.Definition));
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("stderr")]
    [InlineData("stderr-space")]
    [InlineData("stderr-null")]
    [InlineData("nonzero-exit")]
    [InlineData("null-exit")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("timedout")]
    [InlineData("null-result")]
    [InlineData("null-output")]
    public async Task GitMessageAdmission_CommittingMarkerRequiresTrustedExecutionBeforeReconciliation(string defect)
    {
        var fixture = CreateFixture(commitRequested: true);
        await SeedAsync(fixture, fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying, SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating, SourceIntegrationState.Validated, SourceIntegrationState.Committing);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.HeadSha = IntegrationCommitSha;
        var message = $"Integrate generated changes\n\nCoding-Agent-Run-Attempt: {fixture.Execution.Lease.RunAttemptId:N}\n";
        var response = new CommandResult { Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = message };
        switch (defect)
        {
            case "healthy": break;
            case "stderr": response.StandardError = "warning: message read incomplete"; break;
            case "stderr-space": response.StandardError = " "; break;
            case "stderr-null": response.StandardError = null!; break;
            case "nonzero-exit": response.ExitCode = 128; break;
            case "null-exit": response.ExitCode = null; break;
            case "failed": response.Status = CommandExecutionStatus.Failed; break;
            case "cancelled": response.Status = CommandExecutionStatus.Cancelled; break;
            case "timedout": response.Status = CommandExecutionStatus.TimedOut; break;
            case "null-result": response = null!; break;
            case "null-output": response.StandardOutput = null!; break;
            default: throw new ArgumentOutOfRangeException(nameof(defect));
        }
        // This coordinator fixture uses virtual C:\repo. Do not create it or claim real ShellTool composition here.
        // Canonical ShellTool admission is covered independently and in the persisted approval endpoint tests.
        var shell = new ControlledCommitMessageShell(response);
        fixture.Git.MessageReader = new GitTool(shell);
        if (defect == "healthy")
        {
            var result = await fixture.Coordinator.ExecuteAsync(fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not replay from Committing."), CancellationToken.None);
            Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
            Assert.Equal(IntegrationCommitSha, result.CommitSha);
            Assert.Null(result.Validation);
            Assert.Equal(SourceIntegrationState.Committed, (await ReadSnapshotAsync(fixture)).State);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
                fixture.Coordinator.ExecuteAsync(fixture.Execution,
                    _ => throw new InvalidOperationException("Validation must not replay from Committing."), CancellationToken.None));
            Assert.Contains("commit-head-drift", exception.Message, StringComparison.Ordinal);
            var snapshot = await ReadSnapshotAsync(fixture);
            Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
            Assert.Equal("commit-head-drift", snapshot.ManualRecoveryReason);
            Assert.Equal(PostTreeHash, snapshot.ManualRecoveryObservedTreeHash);
        }
        Assert.Equal(defect == "healthy" ? 2 : 1, shell.Calls);
        Assert.Equal(0, fixture.Git.CommitCalls);
        Assert.Equal(0, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
        Assert.Empty(fixture.PatchApplier.AppliedPatchSets);
        Assert.Empty(fixture.PatchApplier.AppliedPatches);
        Assert.Equal(0, fixture.PatchApplier.RollbackCalls);
    }

    private sealed class ControlledCommitMessageShell(CommandResult result) : IShellTool
    {
        public int Calls { get; private set; }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Assert.Equal("git", command.FileName);
            Assert.Equal(new[] { "log", "-1", "--format=%B" }, command.Arguments);
            Assert.Equal(@"C:\repo", command.WorkingDirectory);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task ExecuteAsync_WhenCommittingHeadAlreadyHasTrailer_ReconcilesWithoutSecondCommit()
    {
        var fixture = CreateFixture(commitRequested: true);
        await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.Committing);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.HeadSha = IntegrationCommitSha;
        fixture.Git.HeadMessage =
            $"Integrate generated changes{Environment.NewLine}{Environment.NewLine}" +
            $"Coding-Agent-Run-Attempt: {fixture.Execution.Lease.RunAttemptId:N}";

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => throw new InvalidOperationException("Validation must not be replayed from Committing."),
            CancellationToken.None);

        Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
        Assert.Equal(IntegrationCommitSha, result.CommitSha);
        Assert.Null(result.Validation);
        Assert.Equal(0, fixture.Git.CommitCalls);
        Assert.Equal(SourceIntegrationState.Committed, (await ReadSnapshotAsync(fixture)).State);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCommittingHeadDriftsWithoutTrailer_QuarantinesForManualRecovery()
    {
        var fixture = CreateFixture(commitRequested: true);
        await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.Committing);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.HeadSha = DriftCommitSha;
        fixture.Git.HeadMessage = "unrelated commit";

        var exception = await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not be replayed from Committing."),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Contains("commit-head-drift", exception.Message, StringComparison.Ordinal);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("commit-head-drift", snapshot.ManualRecoveryReason);
        Assert.Equal(PostTreeHash, snapshot.ManualRecoveryObservedTreeHash);
        Assert.Equal(0, fixture.Git.CommitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenTerminalTreeDrifts_PersistsManualRecoveryWithoutReplayingSideEffects()
    {
        var fixture = CreateFixture(commitRequested: false);
        var completed = await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.Completed);
        fixture.Fingerprint.ObservedTreeHash = PartialTreeHash;

        var exception = await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not be replayed from a terminal state."),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Contains("terminal-tree-evidence-drift", exception.Message, StringComparison.Ordinal);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("terminal-tree-evidence-drift", snapshot.ManualRecoveryReason);
        Assert.Equal(PartialTreeHash, snapshot.ManualRecoveryObservedTreeHash);
        Assert.Equal(PostTreeHash, snapshot.CompletionTreeHash);
        Assert.Equal(completed.ValidationHash, snapshot.ValidationHash);
        Assert.Equal(completed.Revision + 1, snapshot.Revision);
        Assert.Empty(fixture.PatchApplier.AppliedPatches);
        Assert.Equal(0, fixture.Git.CommitCalls);

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not replay after quarantine."),
                CancellationToken.None));
        Assert.Empty(fixture.PatchApplier.AppliedPatches);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCommittedReferenceDrifts_PersistsManualRecoveryAndPreservesCommitReceipt()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdates: true);
        var committed = await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.CommitObjectCreating,
            SourceIntegrationState.RefUpdatePending,
            SourceIntegrationState.Committed);
        fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
        fixture.Git.ReferenceObjectId = DriftCommitSha;

        var exception = await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not be replayed from a terminal state."),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Contains("terminal-commit-reference-drift", exception.Message, StringComparison.Ordinal);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("terminal-commit-reference-drift", snapshot.ManualRecoveryReason);
        Assert.Equal(PostTreeHash, snapshot.ManualRecoveryObservedTreeHash);
        Assert.Equal(committed.CommitSha, snapshot.CommitSha);
        Assert.Equal(committed.ValidationHash, snapshot.ValidationHash);
        Assert.Equal(committed.PatchAppliedTreeHash, snapshot.PatchAppliedTreeHash);
        Assert.Equal(0, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
        Assert.Equal(0, fixture.Git.CommitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenRolledBackTreeDrifts_PersistsManualRecoveryAndPreservesRollbackReceipt()
    {
        var fixture = CreateFixture(commitRequested: false);
        var rolledBack = await SeedAsync(
            fixture,
            fixture.Execution.Lease,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.RollingBack,
            SourceIntegrationState.RolledBack);
        fixture.Fingerprint.ObservedTreeHash = PartialTreeHash;

        var exception = await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not replay from a rollback receipt."),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Contains("terminal-rollback-tree-drift", exception.Message, StringComparison.Ordinal);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("terminal-rollback-tree-drift", snapshot.ManualRecoveryReason);
        Assert.Equal(PartialTreeHash, snapshot.ManualRecoveryObservedTreeHash);
        Assert.Equal(rolledBack.RollbackTreeHash, snapshot.RollbackTreeHash);
        Assert.Equal(rolledBack.PatchAppliedTreeHash, snapshot.PatchAppliedTreeHash);
        Assert.Equal(rolledBack.Revision + 1, snapshot.Revision);
        Assert.Empty(fixture.PatchApplier.AppliedPatches);
        Assert.Equal(0, fixture.Git.CommitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAlreadyCancelledBeforePreparation_PersistsRolledBackPreTree()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var fixture = CreateFixture(commitRequested: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(SuccessfulValidation()),
                cancellation.Token));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        Assert.Equal(PreTreeHash, snapshot.RollbackTreeHash);
        Assert.Empty(fixture.PatchApplier.AppliedPatches);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledBeforePatchMutation_PersistsRolledBackPreTree()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: false);
        fixture.PatchApplier.OnApplyAsync = (_, token) =>
        {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(SuccessfulValidation()),
                cancellation.Token));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        Assert.Equal(PreTreeHash, snapshot.RollbackTreeHash);
        Assert.Equal(PreTreeHash, fixture.Fingerprint.ObservedTreeHash);
        Assert.Single(fixture.PatchApplier.AppliedPatches);
        Assert.DoesNotContain(
            fixture.PatchApplier.AppliedPatches,
            patch => patch.WorkItemId.StartsWith("rollback/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledAfterPatchReachedPostTree_UsesIndependentTokenToRollBack()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: false);
        fixture.PatchApplier.OnApplyAsync = (patch, token) =>
        {
            if (!patch.WorkItemId.StartsWith("rollback/", StringComparison.Ordinal))
            {
                fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }

            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);
            fixture.Fingerprint.ObservedTreeHash = PreTreeHash;
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(SuccessfulValidation()),
                cancellation.Token));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        Assert.Equal(PreTreeHash, snapshot.RollbackTreeHash);
        Assert.Equal(2, fixture.PatchApplier.AppliedPatches.Count);
        Assert.StartsWith("rollback/", fixture.PatchApplier.AppliedPatches[1].WorkItemId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledWithPartialPatchTree_DurablyRollsBack()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: false);
        fixture.PatchApplier.OnApplyAsync = (patch, token) =>
        {
            if (patch.WorkItemId.StartsWith("rollback/", StringComparison.Ordinal))
            {
                fixture.Fingerprint.ObservedTreeHash = PreTreeHash;
                return Task.CompletedTask;
            }

            fixture.Fingerprint.ObservedTreeHash = PartialTreeHash;
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(SuccessfulValidation()),
                cancellation.Token));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        Assert.Equal(PreTreeHash, snapshot.RollbackTreeHash);
        Assert.Equal(
            [SourceIntegrationMutationPhase.Apply, SourceIntegrationMutationPhase.Rollback],
            fixture.PatchApplier.AppliedPatchSets.Select(item => item.Phase));
    }

    [Fact]
    public async Task ExecuteAsync_WhenValidationThrowsCancellation_RollsBackPostTree()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                token =>
                {
                    cancellation.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult(SuccessfulValidation());
                },
                cancellation.Token));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        Assert.Equal(PreTreeHash, fixture.Fingerprint.ObservedTreeHash);
        Assert.Equal(2, fixture.PatchApplier.AppliedPatches.Count);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledAfterValidationBeforeValidatedCheckpoint_RollsBack()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: false);
        var validation = SuccessfulValidation();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ =>
                {
                    cancellation.Cancel();
                    return Task.FromResult(validation);
                },
                cancellation.Token));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        Assert.Null(snapshot.ValidationHash);
        Assert.Equal(PreTreeHash, fixture.Fingerprint.ObservedTreeHash);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledAfterValidatedCheckpoint_CompletesInsteadOfDowngrading()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: false);
        var validation = SuccessfulValidation();
        fixture.Journal.AfterTransitionAsync = (transition, _, token) =>
        {
            if (transition.TargetState == SourceIntegrationState.Validated)
            {
                fixture.Journal.AfterTransitionAsync = null;
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }

            return Task.CompletedTask;
        };

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(validation),
            cancellation.Token);

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.Completed, result.TerminalState);
        Assert.Same(validation, result.Validation);
        Assert.Equal(SourceIntegrationState.Completed, snapshot.State);
        Assert.Equal(PostTreeHash, snapshot.CompletionTreeHash);
        Assert.DoesNotContain(
            fixture.PatchApplier.AppliedPatches,
            patch => patch.WorkItemId.StartsWith("rollback/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledBeforeInverseRollback_RetriesWithIndependentToken()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: false);
        var inverseAttempts = 0;
        fixture.PatchApplier.OnApplyAsync = (patch, token) =>
        {
            if (!patch.WorkItemId.StartsWith("rollback/", StringComparison.Ordinal))
            {
                fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
                return Task.CompletedTask;
            }

            inverseAttempts++;
            if (inverseAttempts == 1)
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }

            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);
            fixture.Fingerprint.ObservedTreeHash = PreTreeHash;
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(FailedValidation()),
                cancellation.Token));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        Assert.Equal(2, inverseAttempts);
        Assert.Equal(3, fixture.PatchApplier.AppliedPatches.Count);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledAfterInverseReachedPreTree_PersistsRollbackWithoutDuplicateInverse()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: false);
        var inverseAttempts = 0;
        fixture.PatchApplier.OnApplyAsync = (patch, token) =>
        {
            if (!patch.WorkItemId.StartsWith("rollback/", StringComparison.Ordinal))
            {
                fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
                return Task.CompletedTask;
            }

            inverseAttempts++;
            fixture.Fingerprint.ObservedTreeHash = PreTreeHash;
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(FailedValidation()),
                cancellation.Token));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        Assert.Equal(1, inverseAttempts);
        Assert.Equal(2, fixture.PatchApplier.AppliedPatches.Count);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledBeforeCommitSideEffect_CompletesCommitWithIndependentToken()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: true);
        fixture.Git.OnCommitAsync = (message, _, token) =>
        {
            if (fixture.Git.CommitCalls == 1)
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }

            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);
            fixture.Git.HeadSha = IntegrationCommitSha;
            fixture.Git.HeadMessage = message;
            return Task.FromResult(SuccessfulCommand("commit"));
        };

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(SuccessfulValidation()),
            cancellation.Token);

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
        Assert.Equal(IntegrationCommitSha, result.CommitSha);
        Assert.Equal(SourceIntegrationState.Committed, snapshot.State);
        Assert.Equal(2, fixture.Git.CommitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledAfterCommitSideEffect_ReconcilesWithoutSecondCommit()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: true);
        fixture.Git.OnCommitAsync = (message, _, token) =>
        {
            fixture.Git.HeadSha = IntegrationCommitSha;
            fixture.Git.HeadMessage = message;
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(SuccessfulCommand("commit"));
        };

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(SuccessfulValidation()),
            cancellation.Token);

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
        Assert.Equal(IntegrationCommitSha, result.CommitSha);
        Assert.Equal(SourceIntegrationState.Committed, snapshot.State);
        Assert.Equal(1, fixture.Git.CommitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledAfterCompletedCheckpoint_ReturnsCompleted()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: false);
        fixture.Journal.AfterTransitionAsync = (transition, _, token) =>
        {
            if (transition.TargetState == SourceIntegrationState.Completed)
            {
                fixture.Journal.AfterTransitionAsync = null;
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }

            return Task.CompletedTask;
        };

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(SuccessfulValidation()),
            cancellation.Token);

        Assert.Equal(SourceIntegrationState.Completed, result.TerminalState);
        Assert.Equal(SourceIntegrationState.Completed, (await ReadSnapshotAsync(fixture)).State);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCancelledAfterCommittedCheckpoint_ReturnsCommitted()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = CreateFixture(commitRequested: true);
        fixture.Journal.AfterTransitionAsync = (transition, _, token) =>
        {
            if (transition.TargetState == SourceIntegrationState.Committed)
            {
                fixture.Journal.AfterTransitionAsync = null;
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }

            return Task.CompletedTask;
        };

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(SuccessfulValidation()),
            cancellation.Token);

        Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
        Assert.Equal(IntegrationCommitSha, result.CommitSha);
        Assert.Equal(SourceIntegrationState.Committed, (await ReadSnapshotAsync(fixture)).State);
        Assert.Equal(1, fixture.Git.CommitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenSourceMutationLeaseIsLostBeforePatch_DoesNotWriteOrSettle()
    {
        var fixture = CreateFixture(commitRequested: false);
        fixture.SourceMutationLease.FailOnEnsureCall = 1;

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(SuccessfulValidation()),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.PatchApplying, snapshot.State);
        Assert.Empty(fixture.PatchApplier.AppliedPatches);
        Assert.Equal(0, fixture.PatchApplier.RollbackCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenWorktreeCustodyIsRequired_AcquiresBeforePatchDispatch()
    {
        var fixture = CreateFixture(
            commitRequested: true,
            atomicReferenceUpdates: true,
            requireWorktreeCustody: true);
        fixture.PatchApplier.OnApplyPatchSetAsync = (_, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            fixture.Git.OrderedEvents.Add("patch.dispatch");
            fixture.Fingerprint.ObservedTreeHash = PostTreeHash;
            return Task.CompletedTask;
        };

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(SuccessfulValidation()),
            CancellationToken.None);

        Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
        Assert.Equal(1, fixture.Git.AcquireCustodyCalls);
        Assert.True(fixture.Git.Custody.EnsureCalls > 0);
        Assert.True(
            fixture.Git.OrderedEvents.IndexOf("custody.acquire") <
            fixture.Git.OrderedEvents.IndexOf("patch.dispatch"));
        Assert.Equal(1, fixture.Git.Custody.DisposeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenPreparedCustodyIsUnavailable_RemainsPreparedWithoutPatchMutation()
    {
        var fixture = CreateFixture(
            commitRequested: true,
            atomicReferenceUpdates: true,
            requireWorktreeCustody: true);
        fixture.Git.OnAcquireCustodyAsync = _ =>
            Task.FromException<IGitWorktreeCustodyLease>(
                new GitWorktreeCustodyUnavailableException("Injected custody contention."));

        await Assert.ThrowsAsync<GitWorktreeCustodyUnavailableException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(SuccessfulValidation()),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.Prepared, snapshot.State);
        Assert.Null(snapshot.ManualRecoveryReason);
        Assert.Equal(1, fixture.Git.AcquireCustodyCalls);
        Assert.Empty(fixture.PatchApplier.AppliedPatchSets);
        Assert.Empty(fixture.PatchApplier.AppliedPatches);
        Assert.Equal(0, fixture.PatchApplier.RollbackCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenPatchApplyingTakeoverCannotAcquireCustody_QuarantinesWithoutMutation()
    {
        var fixture = CreateFixture(
            commitRequested: true,
            atomicReferenceUpdates: true,
            requireWorktreeCustody: true);
        await SeedAsync(fixture, fixture.Execution.Lease, SourceIntegrationState.PatchApplying);
        fixture.Git.OnAcquireCustodyAsync = _ =>
            Task.FromException<IGitWorktreeCustodyLease>(
                new GitWorktreeCustodyUnavailableException("Injected custody contention."));

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(SuccessfulValidation()),
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("source-worktree-custody-unavailable", snapshot.ManualRecoveryReason);
        Assert.Equal(1, fixture.Git.AcquireCustodyCalls);
        Assert.Empty(fixture.PatchApplier.AppliedPatchSets);
        Assert.Empty(fixture.PatchApplier.AppliedPatches);
        Assert.Equal(0, fixture.PatchApplier.RollbackCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCustodyIsLostDuringValidation_QuarantinesWithoutRollbackOrPublication()
    {
        var fixture = CreateFixture(
            commitRequested: true,
            atomicReferenceUpdates: true,
            requireWorktreeCustody: true);

        await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ =>
                {
                    fixture.Git.Custody.Lose();
                    return Task.FromResult(SuccessfulValidation());
                },
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("source-worktree-custody-lost", snapshot.ManualRecoveryReason);
        Assert.Equal(0, fixture.PatchApplier.RollbackCalls);
        Assert.Equal(0, fixture.Git.CreateCommitObjectCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WithCustody_OrdersHeadGuardAroundCasBeforeCommittedCheckpoint()
    {
        var fixture = CreateFixture(
            commitRequested: true,
            atomicReferenceUpdates: true,
            requireWorktreeCustody: true);
        fixture.Journal.AfterTransitionAsync = (transition, _, _) =>
        {
            if (transition.TargetState == SourceIntegrationState.Committed)
                fixture.Git.OrderedEvents.Add("journal.committed");
            return Task.CompletedTask;
        };

        var result = await fixture.Coordinator.ExecuteAsync(
            fixture.Execution,
            _ => Task.FromResult(SuccessfulValidation()),
            CancellationToken.None);

        Assert.Equal(SourceIntegrationState.Committed, result.TerminalState);
        var releaseIndex = fixture.Git.OrderedEvents.IndexOf("custody.release-head");
        var casIndex = fixture.Git.OrderedEvents.IndexOf("git.compare-exchange");
        var reacquireIndex = fixture.Git.OrderedEvents.IndexOf("custody.reacquire-head");
        var committedIndex = fixture.Git.OrderedEvents.IndexOf("journal.committed");
        Assert.True(releaseIndex >= 0);
        Assert.True(releaseIndex < casIndex);
        Assert.True(casIndex < reacquireIndex);
        Assert.True(reacquireIndex < committedIndex);
        Assert.Equal(1, fixture.Git.Custody.ReleaseHeadCalls);
        Assert.Equal(1, fixture.Git.Custody.ReacquireHeadCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenHeadGuardReacquireFailsAfterCas_PreservesCandidateAndDoesNotRepublish()
    {
        var fixture = CreateFixture(
            commitRequested: true,
            atomicReferenceUpdates: true,
            requireWorktreeCustody: true);
        fixture.Git.Custody.FailReacquire = true;

        await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => Task.FromResult(SuccessfulValidation()),
                CancellationToken.None));

        var quarantined = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.ManualRecovery, quarantined.State);
        Assert.Equal("source-worktree-custody-lost", quarantined.ManualRecoveryReason);
        Assert.Equal(IntegrationCommitSha, quarantined.CommitSha);
        Assert.Equal(IntegrationCommitSha, fixture.Git.ReferenceObjectId);
        Assert.Equal(1, fixture.Git.CompareExchangeCalls);
        Assert.Equal(1, fixture.Git.Custody.ReacquireHeadCalls);

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                _ => throw new InvalidOperationException("Validation must not replay from quarantine."),
                CancellationToken.None));

        Assert.Equal(1, fixture.Git.CompareExchangeCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenSourceLeaseAndCustodyAreLostTogether_PrioritizesSourceLeaseLoss()
    {
        var fixture = CreateFixture(
            commitRequested: true,
            atomicReferenceUpdates: true,
            requireWorktreeCustody: true);

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
            fixture.Coordinator.ExecuteAsync(
                fixture.Execution,
                cancellationToken =>
                {
                    fixture.SourceMutationLease.Lose();
                    fixture.Git.Custody.Lose();
                    return Task.FromCanceled<ValidationSummary>(cancellationToken);
                },
                CancellationToken.None));

        var snapshot = await ReadSnapshotAsync(fixture);
        Assert.Equal(SourceIntegrationState.Validating, snapshot.State);
        Assert.Null(snapshot.ManualRecoveryReason);
        Assert.Equal(0, fixture.PatchApplier.RollbackCalls);
        Assert.Equal(0, fixture.Git.CompareExchangeCalls);
    }

    private static Fixture CreateFixture(
        bool commitRequested,
        bool atomicReferenceUpdates = false,
        bool requireWorktreeCustody = false)
    {
        var lease = new AgentJournalExecutionLease(
            JobId: Guid.Parse("11111111-1111-1111-1111-111111111111"),
            RunId: Guid.Parse("22222222-2222-2222-2222-222222222222"),
            RunAttemptId: Guid.Parse("33333333-3333-3333-3333-333333333333"),
            AttemptNo: 1,
            LeaseOwner: "worker-current",
            FencingToken: 20,
            WorkerVersion: "worker-v1",
            OrchestratorVersion: "orchestrator-v1",
            MaxLlmDispatches: 10);
        var patch = new CodePatch
        {
            WorkItemId = "work-1",
            AuthorRole = "developer",
            Summary = "Update example",
            Changes =
            [
                new FilePatch
                {
                    FilePath = "src/Example.cs",
                    Operation = PatchOperation.Update,
                    OriginalContent = "before",
                    NewContent = "after",
                    Reason = "test"
                }
            ]
        };
        var fingerprint = new FakeFingerprintProvider
        {
            Fingerprint = new SourceIntegrationFingerprint
            {
                PatchSetHash = new string('e', 64),
                PreTreeHash = PreTreeHash,
                PostTreeHash = PostTreeHash,
                AffectedPaths = ["src/Example.cs"]
            },
            ObservedTreeHash = PreTreeHash
        };
        var patchApplier = new FakePatchApplier(fingerprint);
        var sourceMutationLease = new FakeProjectLockLease();
        var git = new FakeGitTool
        {
            SupportsAtomicReferenceUpdates = atomicReferenceUpdates,
            SupportsWorktreeCustody = requireWorktreeCustody,
            HeadSha = commitRequested ? BaseCommitSha : null,
            CurrentReference = commitRequested && atomicReferenceUpdates ? "refs/heads/main" : null,
            ReferenceObjectId = commitRequested && atomicReferenceUpdates ? BaseCommitSha : null,
            CommitSha = IntegrationCommitSha
        };
        var journal = new HookedSourceIntegrationJournal(new LocalSourceIntegrationJournal());
        var coordinator = new SourceIntegrationCoordinator(
            journal,
            fingerprint,
            patchApplier,
            git,
            NullLogger<SourceIntegrationCoordinator>.Instance,
            new SourceMutationLockOptions
            {
                RequireGitWorktreeCustody = requireWorktreeCustody,
                GitWorktreeCustodyAcquireTimeoutSeconds = 10
            });
        var execution = new SourceIntegrationExecution
        {
            Lease = lease,
            SourceMutationLease = sourceMutationLease,
            SourceId = Guid.Parse("44444444-4444-4444-4444-444444444444"),
            SourceGeneration = Guid.Parse("55555555-5555-5555-5555-555555555555"),
            ProjectPath = "C:\\repo",
            Patches = [patch],
            CommitRequested = commitRequested,
            BaseCommitSha = commitRequested ? BaseCommitSha : null,
            TargetReferenceName = commitRequested && atomicReferenceUpdates ? "refs/heads/main" : null,
            CommitMessage = "Integrate generated changes"
        };

        return new Fixture(journal, fingerprint, patchApplier, sourceMutationLease, git, coordinator, execution);
    }

    private static async Task<SourceIntegrationSnapshot> SeedAsync(
        Fixture fixture,
        AgentJournalExecutionLease lease,
        params SourceIntegrationState[] states)
    {
        var definition = DefinitionFor(fixture.Execution);
        var snapshot = await fixture.Journal.GetOrCreateAsync(lease, definition);
        foreach (var state in states)
        {
            snapshot = await fixture.Journal.TransitionAsync(
                lease,
                Transition(definition, lease, snapshot.State, state));
        }

        return snapshot;
    }

    private static Task<SourceIntegrationSnapshot> ReadSnapshotAsync(Fixture fixture) =>
        fixture.Journal.GetOrCreateAsync(fixture.Execution.Lease, DefinitionFor(fixture.Execution));

    private static SourceIntegrationDefinition DefinitionFor(SourceIntegrationExecution execution) =>
        new()
        {
            JobId = execution.Lease.JobId,
            RunId = execution.Lease.RunId,
            RunAttemptId = execution.Lease.RunAttemptId,
            AttemptNo = execution.Lease.AttemptNo,
            SourceId = execution.SourceId,
            SourceGeneration = execution.SourceGeneration,
            PreTreeHash = PreTreeHash,
            PostTreeHash = PostTreeHash,
            PatchSetHash = new string('e', 64),
            CommitRequested = execution.CommitRequested,
            BaseCommitSha = execution.BaseCommitSha,
            TargetReferenceName = execution.TargetReferenceName
        };

    private static SourceIntegrationTransition Transition(
        SourceIntegrationDefinition definition,
        AgentJournalExecutionLease lease,
        SourceIntegrationState expected,
        SourceIntegrationState target) =>
        new()
        {
            Definition = definition,
            Lease = lease,
            ExpectedState = expected,
            TargetState = target,
            ObservedTreeHash = target switch
            {
                SourceIntegrationState.PatchApplied or
                SourceIntegrationState.Validated or
                SourceIntegrationState.Committed or
                SourceIntegrationState.Completed => PostTreeHash,
                SourceIntegrationState.RolledBack => PreTreeHash,
                _ => null
            },
            ValidationHash = target == SourceIntegrationState.Validated ? ValidationHash : null,
            CommitSha = target is SourceIntegrationState.RefUpdatePending or SourceIntegrationState.Committed
                ? IntegrationCommitSha
                : null
        };

    private static ValidationSummary SuccessfulValidation() =>
        new()
        {
            Restore = SuccessfulCommand("restore"),
            Build = SuccessfulCommand("build"),
            Test = SuccessfulCommand("test")
        };

    private static ValidationSummary FailedValidation() =>
        new()
        {
            Restore = SuccessfulCommand("restore"),
            Build = new CommandResult
            {
                Status = CommandExecutionStatus.Failed,
                FileName = "dotnet",
                Arguments = "build",
                ExitCode = 1,
                StandardError = "build failed"
            },
            Test = SuccessfulCommand("test")
        };

    private static CommandResult SuccessfulCommand(string arguments) =>
        new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = arguments,
            ExitCode = 0
        };

    private sealed record Fixture(
        HookedSourceIntegrationJournal Journal,
        FakeFingerprintProvider Fingerprint,
        FakePatchApplier PatchApplier,
        FakeProjectLockLease SourceMutationLease,
        FakeGitTool Git,
        SourceIntegrationCoordinator Coordinator,
        SourceIntegrationExecution Execution);

    private sealed class HookedSourceIntegrationJournal(LocalSourceIntegrationJournal inner)
        : ISourceIntegrationJournal
    {
        public Func<SourceIntegrationTransition, SourceIntegrationSnapshot, CancellationToken, Task>?
            AfterTransitionAsync
        { get; set; }

        public bool IsDurable => inner.IsDurable;
        public int GetOrCreateCalls { get; private set; }

        public Task<SourceIntegrationSnapshot> GetOrCreateAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationDefinition definition,
            CancellationToken cancellationToken = default)
        {
            GetOrCreateCalls++;
            return inner.GetOrCreateAsync(lease, definition, cancellationToken);
        }

        public Task<SourceIntegrationSnapshot> AcquireAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationDefinition definition,
            CancellationToken cancellationToken = default) =>
            inner.AcquireAsync(lease, definition, cancellationToken);

        public async Task<SourceIntegrationSnapshot> TransitionAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationTransition transition,
            CancellationToken cancellationToken = default)
        {
            var snapshot = await inner.TransitionAsync(lease, transition, cancellationToken);
            if (AfterTransitionAsync is not null)
                await AfterTransitionAsync(transition, snapshot, cancellationToken);
            return snapshot;
        }

        public Task<SourceIntegrationSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationTransition transition,
            CancellationToken cancellationToken = default) =>
            inner.MarkManualRecoveryAsync(lease, transition, cancellationToken);
    }

    private sealed class FakeProjectLockLease : IProjectLockLease
    {
        private readonly CancellationTokenSource _lost = new();

        public int EnsureCalls { get; private set; }
        public int? FailOnEnsureCall { get; set; }
        public CancellationToken LeaseLostToken => _lost.Token;

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCalls++;
            if (FailOnEnsureCall == EnsureCalls)
            {
                _lost.Cancel();
                throw new ProjectLockLeaseLostException("Injected source mutation lease loss.");
            }

            if (_lost.IsCancellationRequested)
                throw new ProjectLockLeaseLostException("Injected source mutation lease is no longer active.");
            return ValueTask.CompletedTask;
        }

        public void Lose() => _lost.Cancel();

        public ValueTask DisposeAsync()
        {
            _lost.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeFingerprintProvider : ISourceIntegrationFingerprintProvider
    {
        public required SourceIntegrationFingerprint Fingerprint { get; init; }
        public required string ObservedTreeHash { get; set; }
        public int ObserveCalls { get; private set; }

        public SourceIntegrationFingerprint Create(IReadOnlyList<CodePatch> patches)
        {
            Assert.NotEmpty(patches);
            return Fingerprint;
        }

        public Task<string> ObserveTreeHashAsync(
            string projectPath,
            IReadOnlyList<string> affectedPaths,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObserveCalls++;
            Assert.Equal("C:\\repo", projectPath);
            Assert.Equal(Fingerprint.AffectedPaths, affectedPaths);
            return Task.FromResult(ObservedTreeHash);
        }
    }

    private sealed class FakePatchApplier(FakeFingerprintProvider fingerprint) : IPatchApplier
    {
        public List<CodePatch> AppliedPatches { get; } = [];
        public List<PatchSetMutationRequest> AppliedPatchSets { get; } = [];
        public Func<CodePatch, CancellationToken, Task>? OnApplyAsync { get; set; }
        public Func<PatchSetMutationRequest, CancellationToken, Task>? OnApplyPatchSetAsync { get; set; }
        public int RollbackCalls { get; private set; }

        public async Task ApplyPatchSetAsync(
            PatchSetMutationRequest request,
            IProjectLockLease mutationLease,
            CancellationToken cancellationToken)
        {
            AppliedPatchSets.Add(request);
            if (OnApplyPatchSetAsync is not null)
            {
                await OnApplyPatchSetAsync(request, cancellationToken);
                return;
            }

            foreach (var patch in request.Patches)
            {
                await mutationLease.EnsureActiveAsync(cancellationToken);
                await ApplyAsync(
                    request.ProjectPath,
                    patch,
                    request.AllowedPaths,
                    cancellationToken);
            }
        }

        public async Task<PatchRollbackToken> ApplyAsync(
            string projectPath,
            CodePatch patch,
            IReadOnlyCollection<string> allowedPaths,
            CancellationToken cancellationToken)
        {
            Assert.Equal("C:\\repo", projectPath);
            Assert.Equal(["src/Example.cs"], allowedPaths);
            AppliedPatches.Add(patch);
            if (OnApplyAsync is not null)
            {
                await OnApplyAsync(patch, cancellationToken);
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                fingerprint.ObservedTreeHash = patch.WorkItemId.StartsWith("rollback/", StringComparison.Ordinal)
                    ? PreTreeHash
                    : PostTreeHash;
            }

            return new PatchRollbackToken { ProjectPath = projectPath };
        }

        public Task RollbackAsync(PatchRollbackToken token, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RollbackCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeGitWorktreeCustodyLease : IGitWorktreeCustodyLease
    {
        private readonly List<string> _orderedEvents;
        private readonly CancellationTokenSource _lost = new();
        private readonly CancellationToken _lostToken;
        private bool _disposed;

        public FakeGitWorktreeCustodyLease(List<string> orderedEvents)
        {
            _orderedEvents = orderedEvents;
            _lostToken = _lost.Token;
        }

        public int EnsureCalls { get; private set; }
        public int ReleaseHeadCalls { get; private set; }
        public int ReacquireHeadCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public bool FailReacquire { get; set; }
        public CancellationToken CustodyLostToken => _lostToken;

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCalls++;
            _orderedEvents.Add("custody.ensure");
            if (_disposed || _lost.IsCancellationRequested)
                throw new GitWorktreeCustodyLostException("Injected Git worktree custody loss.");
            return ValueTask.CompletedTask;
        }

        public Task ReleaseHeadReferenceGuardAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReleaseHeadCalls++;
            _orderedEvents.Add("custody.release-head");
            if (_disposed || _lost.IsCancellationRequested)
                throw new GitWorktreeCustodyLostException("Injected Git worktree custody loss before HEAD guard release.");
            return Task.CompletedTask;
        }

        public Task ReacquireHeadReferenceGuardAsync(
            string expectedReferenceName,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("refs/heads/main", expectedReferenceName);
            ReacquireHeadCalls++;
            _orderedEvents.Add("custody.reacquire-head");
            if (FailReacquire)
            {
                Lose();
                throw new GitWorktreeCustodyLostException("Injected failure to reacquire the HEAD guard.");
            }
            if (_disposed || _lost.IsCancellationRequested)
                throw new GitWorktreeCustodyLostException("Injected Git worktree custody loss before HEAD guard reacquisition.");
            return Task.CompletedTask;
        }

        public void Lose()
        {
            if (!_lost.IsCancellationRequested)
                _lost.Cancel();
        }

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            _orderedEvents.Add("custody.dispose");
            _disposed = true;
            _lost.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeGitTool : IGitTool
    {
        public FakeGitTool()
        {
            Custody = new FakeGitWorktreeCustodyLease(OrderedEvents);
        }

        public bool SupportsAtomicReferenceUpdates { get; init; }
        public bool SupportsWorktreeCustody { get; init; }
        public string? HeadSha { get; set; }
        public string? HeadMessage { get; set; }
        public string? CurrentReference { get; set; }
        public Queue<string?> CurrentReferenceResults { get; } = new();
        public string? ReferenceObjectId { get; set; }
        public string CommitSha { get; init; } = IntegrationCommitSha;
        public CommandResult CommitResult { get; set; } = SuccessfulCommand("commit");
        public GitCommitObjectResult CommitObjectResult { get; set; } = new()
        {
            Status = CommandExecutionStatus.Succeeded,
            CommitObjectId = IntegrationCommitSha
        };
        public Func<string, IReadOnlyCollection<string>, CancellationToken, Task<CommandResult>>? OnCommitAsync { get; set; }
        public Func<CancellationToken, Task<GitReferenceUpdateResult>>? OnCompareExchangeAsync { get; set; }
        public Func<CancellationToken, Task<IGitWorktreeCustodyLease>>? OnAcquireCustodyAsync { get; set; }
        public int CommitCalls { get; private set; }
        public int GetCurrentReferenceCalls { get; private set; }
        public int CreateCommitObjectCalls { get; private set; }
        public int CompareExchangeCalls { get; private set; }
        public int AcquireCustodyCalls { get; private set; }
        public List<string> CommitMessages { get; } = [];
        public List<IReadOnlyCollection<string>> CommitPaths { get; } = [];
        public List<string> CommitObjectMessages { get; } = [];
        public List<IReadOnlyCollection<string>> CommitObjectPaths { get; } = [];
        public List<string> OrderedEvents { get; } = [];
        public FakeGitWorktreeCustodyLease Custody { get; }

        public async Task<IGitWorktreeCustodyLease> AcquireWorktreeCustodyAsync(
            string projectPath,
            string expectedReferenceName,
            IProjectLockLease mutationLease,
            TimeSpan acquisitionTimeout,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("C:\\repo", projectPath);
            Assert.Equal("refs/heads/main", expectedReferenceName);
            Assert.Equal(TimeSpan.FromSeconds(10), acquisitionTimeout);
            AcquireCustodyCalls++;
            OrderedEvents.Add("custody.acquire");
            if (OnAcquireCustodyAsync is not null)
                return await OnAcquireCustodyAsync(cancellationToken);
            return Custody;
        }

        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(HeadSha);
        }

        public IGitTool? MessageReader { get; set; }

        public Task<string?> GetHeadCommitMessageAsync(string projectPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return MessageReader?.GetHeadCommitMessageAsync(projectPath, cancellationToken) ?? Task.FromResult(HeadMessage);
        }

        public Task<string?> GetCurrentReferenceAsync(string projectPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(@"C:\repo", projectPath);
            GetCurrentReferenceCalls++;
            return Task.FromResult(
                CurrentReferenceResults.Count > 0
                    ? CurrentReferenceResults.Dequeue()
                    : CurrentReference);
        }

        public Task<string?> GetReferenceObjectIdAsync(
            string projectPath,
            string referenceName,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(@"C:\repo", projectPath);
            Assert.Equal("refs/heads/main", referenceName);
            return Task.FromResult(ReferenceObjectId);
        }

        public Task<GitCommitObjectResult> CreateCommitObjectAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            string parentObjectId,
            IProjectLockLease mutationLease,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CreateCommitObjectCalls++;
            CommitObjectMessages.Add(message);
            CommitObjectPaths.Add(relativePaths.ToArray());
            Assert.Equal(@"C:\repo", projectPath);
            Assert.Equal(BaseCommitSha, parentObjectId);
            return Task.FromResult(CommitObjectResult);
        }

        public async Task<GitReferenceUpdateResult> CompareExchangeReferenceAsync(
            string projectPath,
            string referenceName,
            string newObjectId,
            string expectedOldObjectId,
            IProjectLockLease mutationLease,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CompareExchangeCalls++;
            OrderedEvents.Add("git.compare-exchange");
            Assert.Equal(@"C:\repo", projectPath);
            Assert.Equal("refs/heads/main", referenceName);
            Assert.Equal(IntegrationCommitSha, newObjectId);
            Assert.Equal(BaseCommitSha, expectedOldObjectId);
            if (OnCompareExchangeAsync is not null)
                return await OnCompareExchangeAsync(cancellationToken);

            if (string.Equals(ReferenceObjectId, newObjectId, StringComparison.Ordinal))
            {
                return new GitReferenceUpdateResult
                {
                    Status = GitReferenceUpdateStatus.AlreadyUpdated,
                    ReferenceName = referenceName,
                    ObservedObjectId = ReferenceObjectId
                };
            }
            if (!string.Equals(ReferenceObjectId, expectedOldObjectId, StringComparison.Ordinal))
            {
                return new GitReferenceUpdateResult
                {
                    Status = GitReferenceUpdateStatus.Conflict,
                    ReferenceName = referenceName,
                    ObservedObjectId = ReferenceObjectId
                };
            }

            ReferenceObjectId = newObjectId;
            HeadSha = newObjectId;
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Updated,
                ReferenceName = referenceName,
                ObservedObjectId = newObjectId
            };
        }

        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(SuccessfulCommand("diff"));

        public async Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CommitCalls++;
            CommitMessages.Add(message);
            CommitPaths.Add(relativePaths.ToArray());
            if (OnCommitAsync is not null)
                return await OnCommitAsync(message, relativePaths, cancellationToken);

            if (CommitResult.IsSuccess)
            {
                HeadSha = CommitSha;
                HeadMessage = message;
            }

            return CommitResult;
        }
    }
}
