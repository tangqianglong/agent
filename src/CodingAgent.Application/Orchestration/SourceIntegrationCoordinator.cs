using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Application.Orchestration;

/// <summary>
/// Fenced, replayable coordinator for the only phase that mutates the caller's source tree. Every
/// state transition is persisted before/after its side effect and recovery is based on semantic
/// affected-path evidence rather than process-local rollback tokens.
/// </summary>
public sealed class SourceIntegrationCoordinator(
    ISourceIntegrationJournal journal,
    ISourceIntegrationFingerprintProvider fingerprintProvider,
    IPatchApplier patchApplier,
    IGitTool gitTool,
    ILogger<SourceIntegrationCoordinator> logger,
    SourceMutationLockOptions? sourceMutationLockOptions = null)
{
    public bool IsDurable => journal.IsDurable;

    private static readonly TimeSpan CancellationSettlementTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CancellationQuarantineTimeout = TimeSpan.FromSeconds(5);
    private readonly SourceMutationLockOptions _sourceMutationLockOptions =
        sourceMutationLockOptions ?? new SourceMutationLockOptions();

    public async Task<SourceIntegrationExecutionResult> ExecuteAsync(
        SourceIntegrationExecution execution,
        Func<CancellationToken, Task<ValidationSummary>> validateAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(validateAsync);
        ValidateExecution(execution);
        var sourceLeaseLostToken = execution.SourceMutationLease.LeaseLostToken;
        using var leaseCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            sourceLeaseLostToken);
        cancellationToken = leaseCancellation.Token;
        IGitWorktreeCustodyLease? custody = null;
        CancellationTokenRegistration custodyLostRegistration = default;
        var custodyLost = 0;
        SourceIntegrationSnapshot? snapshot = null;

        var fingerprint = fingerprintProvider.Create(execution.Patches);
        var definition = new SourceIntegrationDefinition
        {
            JobId = execution.Lease.JobId,
            RunId = execution.Lease.RunId,
            RunAttemptId = execution.Lease.RunAttemptId,
            AttemptNo = execution.Lease.AttemptNo,
            SourceId = execution.SourceId,
            SourceGeneration = execution.SourceGeneration,
            PreTreeHash = fingerprint.PreTreeHash,
            PostTreeHash = fingerprint.PostTreeHash,
            PatchSetHash = fingerprint.PatchSetHash,
            CommitRequested = execution.CommitRequested,
            BaseCommitSha = execution.CommitRequested ? execution.BaseCommitSha!.ToLowerInvariant() : null,
            TargetReferenceName = execution.CommitRequested ? execution.TargetReferenceName : null
        };

        ValidationSummary? validation = null;
        try
        {
            snapshot = await journal.GetOrCreateAsync(execution.Lease, definition, cancellationToken);
            if (RequiresWorktreeCustody(snapshot) && snapshot.State != SourceIntegrationState.Prepared)
            {
                custody = await AcquireWorktreeCustodyAsync(
                    execution,
                    fingerprint,
                    snapshot,
                    quarantineOnFailure: true,
                    cancellationToken);
                custodyLostRegistration = RegisterCustodyLoss(custody, leaseCancellation, () =>
                    Interlocked.Exchange(ref custodyLost, 1));
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (custody is not null)
                    await custody.EnsureActiveAsync(cancellationToken);
                switch (snapshot.State)
                {
                    case SourceIntegrationState.Prepared:
                        {
                            var observed = await ObserveAsync(execution, fingerprint, cancellationToken);
                            if (!string.Equals(observed, definition.PreTreeHash, StringComparison.Ordinal))
                            {
                                await ThrowManualRecoveryAsync(
                                    execution,
                                    snapshot,
                                    observed,
                                    "prepared-tree-drift",
                                    cancellationToken);
                            }

                            if (execution.CommitRequested)
                                await RequireBaseReferenceAsync(execution, snapshot, observed, cancellationToken);

                            if (RequiresWorktreeCustody(snapshot) && custody is null)
                            {
                                custody = await AcquireWorktreeCustodyAsync(
                                    execution,
                                    fingerprint,
                                    snapshot,
                                    quarantineOnFailure: false,
                                    cancellationToken);
                                custodyLostRegistration = RegisterCustodyLoss(custody, leaseCancellation, () =>
                                    Interlocked.Exchange(ref custodyLost, 1));
                                await custody.EnsureActiveAsync(cancellationToken);

                                observed = await ObserveAsync(execution, fingerprint, cancellationToken);
                                await custody.EnsureActiveAsync(cancellationToken);
                                if (!string.Equals(observed, definition.PreTreeHash, StringComparison.Ordinal))
                                {
                                    await ThrowManualRecoveryAsync(
                                        execution,
                                        snapshot,
                                        observed,
                                        "prepared-tree-drift",
                                        cancellationToken);
                                }

                                if (execution.CommitRequested)
                                    await RequireBaseReferenceAsync(execution, snapshot, observed, cancellationToken);
                            }

                            snapshot = await TransitionAsync(
                                execution,
                                snapshot,
                                SourceIntegrationState.PatchApplying,
                                cancellationToken);
                            continue;
                        }

                    case SourceIntegrationState.PatchApplying:
                        snapshot = await ReconcileOrApplyAsync(execution, fingerprint, snapshot, custody, cancellationToken);
                        continue;

                    case SourceIntegrationState.PatchApplied:
                        {
                            var observed = await RequirePostTreeAsync(
                                execution,
                                fingerprint,
                                snapshot,
                                custody,
                                "patch-applied-tree-drift",
                                cancellationToken);
                            await RequireTargetWorktreeReferenceAsync(
                                execution,
                                snapshot,
                                observed,
                                cancellationToken);
                            snapshot = await TransitionAsync(
                                execution,
                                snapshot,
                                SourceIntegrationState.Validating,
                                cancellationToken);
                            continue;
                        }

                    case SourceIntegrationState.Validating:
                        {
                            var observed = await RequirePostTreeAsync(
                                execution,
                                fingerprint,
                                snapshot,
                                custody,
                                "validating-tree-drift",
                                cancellationToken);
                            await RequireTargetWorktreeReferenceAsync(
                                execution,
                                snapshot,
                                observed,
                                cancellationToken);
                            if (custody is not null)
                                await custody.EnsureActiveAsync(cancellationToken);
                            validation = await validateAsync(cancellationToken);
                            if (custody is not null)
                                await custody.EnsureActiveAsync(cancellationToken);
                            if (!validation.IsSuccessful)
                            {
                                await RollBackAsync(execution, fingerprint, snapshot, custody, cancellationToken);
                                throw new InvalidOperationException(
                                    "Source integration validation failed and the affected paths were rolled back.");
                            }

                            snapshot = await TransitionAsync(
                                execution,
                                snapshot,
                                SourceIntegrationState.Validated,
                                cancellationToken,
                                observed,
                                validationHash: ComputeValidationHash(validation));
                            continue;
                        }

                    case SourceIntegrationState.Validated:
                        {
                            var observed = await RequirePostTreeAsync(
                                execution,
                                fingerprint,
                                snapshot,
                                custody,
                                "validated-tree-drift",
                                cancellationToken);
                            if (!execution.CommitRequested)
                            {
                                snapshot = await TransitionAsync(
                                    execution,
                                    snapshot,
                                    SourceIntegrationState.Completed,
                                    cancellationToken,
                                    observed);
                                continue;
                            }

                            await RequireBaseReferenceAsync(execution, snapshot, observed, cancellationToken);
                            snapshot = await TransitionAsync(
                                execution,
                                snapshot,
                                snapshot.Definition.TargetReferenceName is not null &&
                                gitTool.SupportsAtomicReferenceUpdates
                                    ? SourceIntegrationState.CommitObjectCreating
                                    : SourceIntegrationState.Committing,
                                cancellationToken);
                            continue;
                        }

                    case SourceIntegrationState.Committing:
                        snapshot = await ReconcileOrCommitAsync(execution, fingerprint, snapshot, cancellationToken);
                        continue;

                    case SourceIntegrationState.CommitObjectCreating:
                        snapshot = await ReconcileOrCreateCommitObjectAsync(
                            execution,
                            fingerprint,
                            snapshot,
                            custody,
                            cancellationToken);
                        continue;

                    case SourceIntegrationState.RefUpdatePending:
                        snapshot = await ReconcileOrPublishReferenceAsync(
                            execution,
                            fingerprint,
                            snapshot,
                            custody,
                            cancellationToken);
                        continue;

                    case SourceIntegrationState.RollingBack:
                        await RollBackAsync(execution, fingerprint, snapshot, custody, cancellationToken);
                        throw new InvalidOperationException("Source integration was rolled back after a previous failure.");

                    case SourceIntegrationState.RolledBack:
                        {
                            var observed = await ObserveAsync(execution, fingerprint, cancellationToken);
                            if (!string.Equals(observed, definition.PreTreeHash, StringComparison.Ordinal))
                            {
                                await ThrowManualRecoveryAsync(
                                    execution,
                                    snapshot,
                                    observed,
                                    "terminal-rollback-tree-drift",
                                    cancellationToken);
                            }

                            throw new InvalidOperationException(
                                "Source integration was already rolled back and cannot resume forward progress.");
                        }

                    case SourceIntegrationState.Completed:
                    case SourceIntegrationState.Committed:
                        return await VerifyTerminalSuccessAsync(
                            execution,
                            fingerprint,
                            snapshot,
                            validation,
                            cancellationToken);

                    case SourceIntegrationState.ManualRecovery:
                        throw new SourceIntegrationManualRecoveryException(
                            $"Source integration is quarantined for manual recovery: {snapshot.ManualRecoveryReason ?? "unknown"}.");

                    default:
                        throw new SourceIntegrationManualRecoveryException(
                            $"Source integration contains unsupported state value {(short)snapshot.State}.");
                }
            }
        }
        catch (OperationCanceledException cancellationException) when (sourceLeaseLostToken.IsCancellationRequested)
        {
            throw new ProjectLockLeaseLostException(
                "The source mutation lease was lost during durable source integration; settlement was stopped to prevent stale-worker writes.",
                cancellationException);
        }
        catch (OperationCanceledException cancellationException) when (Volatile.Read(ref custodyLost) != 0)
        {
            await QuarantineCustodyLossAsync(
                execution,
                snapshot,
                cancellationException);
            throw new GitWorktreeCustodyLostException(
                "Git worktree custody was lost during durable source integration.",
                cancellationException);
        }
        catch (GitWorktreeCustodyLostException custodyException)
        {
            await QuarantineCustodyLossAsync(
                execution,
                snapshot,
                custodyException);
            throw;
        }
        catch (OperationCanceledException cancellationException)
        {
            logger.LogWarning(
                cancellationException,
                "Settling cancelled source integration for run attempt {RunAttemptId}",
                execution.Lease.RunAttemptId);

            using var settlementTimeout = new CancellationTokenSource(CancellationSettlementTimeout);
            try
            {
                var settled = await SettleCancellationAsync(
                    execution,
                    fingerprint,
                    definition,
                    validation,
                    custody,
                    settlementTimeout.Token);
                if (settled is not null)
                    return settled;
            }
            catch (SourceIntegrationManualRecoveryException)
            {
                throw;
            }
            catch (SourceIntegrationConcurrencyException)
            {
                throw;
            }
            catch (Exception settlementException)
            {
                logger.LogError(
                    settlementException,
                    "Cancellation settlement failed for run attempt {RunAttemptId}; quarantining the integration",
                    execution.Lease.RunAttemptId);

                var quarantinedTerminal = await QuarantineFailedSettlementAsync(
                    execution,
                    fingerprint,
                    definition,
                    validation,
                    settlementException);
                if (quarantinedTerminal is not null)
                    return quarantinedTerminal;
            }

            throw;
        }
        finally
        {
            custodyLostRegistration.Dispose();
            if (custody is not null)
            {
                try
                {
                    await custody.DisposeAsync();
                }
                catch (Exception custodyDisposeException)
                {
                    logger.LogError(
                        custodyDisposeException,
                        "Failed to release Git worktree custody for run attempt {RunAttemptId}",
                        execution.Lease.RunAttemptId);
                }
            }
        }
    }

    private async Task<SourceIntegrationExecutionResult?> SettleCancellationAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationDefinition definition,
        ValidationSummary? validation,
        IGitWorktreeCustodyLease? custody,
        CancellationToken settlementToken)
    {
        var snapshot = await journal.GetOrCreateAsync(execution.Lease, definition, settlementToken);
        while (true)
        {
            switch (snapshot.State)
            {
                case SourceIntegrationState.Prepared:
                    await SettleToRolledBackAsync(
                        execution,
                        fingerprint,
                        snapshot,
                        custody,
                        "cancellation-prepared-tree-unknown",
                        settlementToken);
                    return null;

                case SourceIntegrationState.PatchApplying:
                case SourceIntegrationState.PatchApplied:
                    await SettleToRolledBackAsync(
                        execution,
                        fingerprint,
                        snapshot,
                        custody,
                        "cancellation-patch-tree-unknown",
                        settlementToken);
                    return null;

                case SourceIntegrationState.Validating:
                    await SettleToRolledBackAsync(
                        execution,
                        fingerprint,
                        snapshot,
                        custody,
                        "cancellation-validation-tree-unknown",
                        settlementToken);
                    return null;

                case SourceIntegrationState.Validated:
                    {
                        var observed = await ObserveAsync(execution, fingerprint, settlementToken);
                        if (string.Equals(observed, fingerprint.PreTreeHash, StringComparison.Ordinal))
                        {
                            await SettleToRolledBackAsync(
                                execution,
                                fingerprint,
                                snapshot,
                                custody,
                                "cancellation-validated-tree-unknown",
                                settlementToken);
                            return null;
                        }

                        if (!string.Equals(observed, fingerprint.PostTreeHash, StringComparison.Ordinal))
                        {
                            await ThrowManualRecoveryAsync(
                                execution,
                                snapshot,
                                observed,
                                "cancellation-validated-tree-unknown",
                                settlementToken);
                        }

                        if (!execution.CommitRequested)
                        {
                            snapshot = await TransitionAsync(
                                execution,
                                snapshot,
                                SourceIntegrationState.Completed,
                                settlementToken,
                                observed);
                            continue;
                        }

                        await RequireBaseReferenceAsync(execution, snapshot, observed, settlementToken);
                        snapshot = await TransitionAsync(
                            execution,
                            snapshot,
                            snapshot.Definition.TargetReferenceName is not null &&
                            gitTool.SupportsAtomicReferenceUpdates
                                ? SourceIntegrationState.CommitObjectCreating
                                : SourceIntegrationState.Committing,
                            settlementToken);
                        continue;
                    }

                case SourceIntegrationState.Committing:
                    {
                        var observed = await ObserveAsync(execution, fingerprint, settlementToken);
                        if (!string.Equals(observed, fingerprint.PostTreeHash, StringComparison.Ordinal))
                        {
                            await ThrowManualRecoveryAsync(
                                execution,
                                snapshot,
                                observed,
                                "cancellation-commit-tree-unknown",
                                settlementToken);
                        }

                        snapshot = await ReconcileOrCommitAsync(
                            execution,
                            fingerprint,
                            snapshot,
                            settlementToken);
                        continue;
                    }

                case SourceIntegrationState.CommitObjectCreating:
                    snapshot = await ReconcileOrCreateCommitObjectAsync(
                        execution,
                        fingerprint,
                        snapshot,
                        custody,
                        settlementToken);
                    continue;

                case SourceIntegrationState.RefUpdatePending:
                    snapshot = await ReconcileOrPublishReferenceAsync(
                        execution,
                        fingerprint,
                        snapshot,
                        custody,
                        settlementToken);
                    continue;

                case SourceIntegrationState.RollingBack:
                    await SettleToRolledBackAsync(
                        execution,
                        fingerprint,
                        snapshot,
                        custody,
                        "cancellation-rollback-tree-unknown",
                        settlementToken);
                    return null;

                case SourceIntegrationState.RolledBack:
                    {
                        var observed = await ObserveAsync(execution, fingerprint, settlementToken);
                        if (!string.Equals(observed, fingerprint.PreTreeHash, StringComparison.Ordinal))
                        {
                            await ThrowManualRecoveryAsync(
                                execution,
                                snapshot,
                                observed,
                                "terminal-rollback-tree-drift",
                                settlementToken);
                        }

                        return null;
                    }

                case SourceIntegrationState.Completed:
                case SourceIntegrationState.Committed:
                    return await VerifyTerminalSuccessAsync(
                        execution,
                        fingerprint,
                        snapshot,
                        validation,
                        settlementToken);

                case SourceIntegrationState.ManualRecovery:
                    throw new SourceIntegrationManualRecoveryException(
                        $"Source integration is quarantined for manual recovery: {snapshot.ManualRecoveryReason ?? "unknown"}.");

                default:
                    throw new SourceIntegrationManualRecoveryException(
                        $"Source integration contains unsupported state value {(short)snapshot.State}.");
            }
        }
    }

    private async Task SettleToRolledBackAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationSnapshot snapshot,
        IGitWorktreeCustodyLease? custody,
        string unknownTreeReason,
        CancellationToken settlementToken)
    {
        var observed = await ObserveAsync(execution, fingerprint, settlementToken);
        if (snapshot.State == SourceIntegrationState.Prepared)
        {
            await RequireTargetWorktreeReferenceAsync(
                execution,
                snapshot,
                observed,
                settlementToken);
            if (!string.Equals(observed, fingerprint.PreTreeHash, StringComparison.Ordinal))
            {
                await ThrowManualRecoveryAsync(
                    execution,
                    snapshot,
                    observed,
                    unknownTreeReason,
                    settlementToken);
            }

            snapshot = await TransitionAsync(
                execution,
                snapshot,
                SourceIntegrationState.PatchApplying,
                settlementToken);
            snapshot = await TransitionAsync(
                execution,
                snapshot,
                SourceIntegrationState.RollingBack,
                settlementToken);
            await TransitionAsync(
                execution,
                snapshot,
                SourceIntegrationState.RolledBack,
                settlementToken,
                observed);
            return;
        }

        // PatchApplying/Validating/RollingBack can legitimately contain a per-file durable prefix.
        // The rollback patch-set accepts each affected file in either its canonical post-state or
        // semantic pre-state and therefore recovers partial apply and partial rollback in one path.
        await RollBackAsync(execution, fingerprint, snapshot, custody, settlementToken);
    }

    private async Task<SourceIntegrationExecutionResult> VerifyTerminalSuccessAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationSnapshot snapshot,
        ValidationSummary? validation,
        CancellationToken cancellationToken)
    {
        var observed = await ObserveAsync(execution, fingerprint, cancellationToken);
        if (!string.Equals(observed, fingerprint.PostTreeHash, StringComparison.Ordinal))
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "terminal-tree-evidence-drift",
                cancellationToken);
        }

        if (snapshot.State == SourceIntegrationState.Committed)
            await RequireCommitEvidenceAsync(execution, snapshot, observed, cancellationToken);

        return new SourceIntegrationExecutionResult(validation, snapshot.CommitSha, snapshot.State);
    }

    private async Task<SourceIntegrationExecutionResult?> QuarantineFailedSettlementAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationDefinition definition,
        ValidationSummary? validation,
        Exception settlementException)
    {
        using var quarantineTimeout = new CancellationTokenSource(CancellationQuarantineTimeout);
        try
        {
            var snapshot = await journal.GetOrCreateAsync(
                execution.Lease,
                definition,
                quarantineTimeout.Token);
            if (snapshot.State is SourceIntegrationState.Completed or SourceIntegrationState.Committed)
            {
                return await VerifyTerminalSuccessAsync(
                    execution,
                    fingerprint,
                    snapshot,
                    validation,
                    quarantineTimeout.Token);
            }

            if (snapshot.State == SourceIntegrationState.RolledBack)
            {
                var observedRollback = await ObserveAsync(execution, fingerprint, quarantineTimeout.Token);
                if (string.Equals(observedRollback, fingerprint.PreTreeHash, StringComparison.Ordinal))
                    return null;

                await ThrowManualRecoveryAsync(
                    execution,
                    snapshot,
                    observedRollback,
                    "terminal-rollback-tree-drift",
                    quarantineTimeout.Token,
                    settlementException);
            }

            if (snapshot.State == SourceIntegrationState.ManualRecovery)
            {
                throw new SourceIntegrationManualRecoveryException(
                    $"Source integration is quarantined for manual recovery: {snapshot.ManualRecoveryReason ?? "unknown"}.",
                    settlementException);
            }

            string? observed = null;
            try
            {
                observed = await ObserveAsync(execution, fingerprint, quarantineTimeout.Token);
            }
            catch (Exception observationException) when (observationException is not OperationCanceledException)
            {
                settlementException = new AggregateException(settlementException, observationException);
            }

            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "cancellation-settlement-failed",
                quarantineTimeout.Token,
                settlementException);
            return null;
        }
        catch (SourceIntegrationManualRecoveryException)
        {
            throw;
        }
        catch (Exception quarantineException)
        {
            throw new SourceIntegrationManualRecoveryException(
                "Cancellation settlement failed and the source integration could not be durably quarantined.",
                new AggregateException(settlementException, quarantineException));
        }
    }

    private async Task<SourceIntegrationSnapshot> ReconcileOrApplyAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationSnapshot snapshot,
        IGitWorktreeCustodyLease? custody,
        CancellationToken cancellationToken)
    {
        var observed = await ObserveAsync(execution, fingerprint, cancellationToken);
        await RequireTargetWorktreeReferenceAsync(
            execution,
            snapshot,
            observed,
            cancellationToken);
        if (string.Equals(observed, fingerprint.PostTreeHash, StringComparison.Ordinal))
        {
            return await TransitionAsync(
                execution,
                snapshot,
                SourceIntegrationState.PatchApplied,
                cancellationToken,
                observed);
        }

        var context = SourceIntegrationDurableOperationContextFactory.Create(
            execution.SourceId,
            execution.SourceGeneration,
            fingerprint.PatchSetHash,
            SourceIntegrationMutationPhase.Apply);
        try
        {
            await execution.SourceMutationLease.EnsureActiveAsync(cancellationToken);
            await EnsureCustodyActiveAsync(custody, cancellationToken);
            await RequireTargetWorktreeReferenceAsync(
                execution,
                snapshot,
                observed,
                cancellationToken);
            await patchApplier.ApplyPatchSetAsync(
                new PatchSetMutationRequest(
                    context,
                    execution.ProjectPath,
                    execution.Patches,
                    fingerprint.AffectedPaths,
                    SourceIntegrationMutationPhase.Apply),
                execution.SourceMutationLease,
                cancellationToken);
            await EnsureCustodyActiveAsync(custody, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ProjectLockLeaseLostException)
        {
            throw;
        }
        catch (GitWorktreeCustodyLostException)
        {
            throw;
        }
        catch (SourceIntegrationManualRecoveryException)
        {
            throw;
        }
        catch (PatchSetStateConflictException exception)
        {
            observed = await ObserveAsync(execution, fingerprint, CancellationToken.None);
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "patch-file-state-conflict",
                CancellationToken.None,
                exception);
        }
        catch (DurableOperationUnknownDispatchException exception)
        {
            observed = await ObserveAsync(execution, fingerprint, CancellationToken.None);
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "patch-child-operation-unknown",
                CancellationToken.None,
                exception);
        }
        catch (DurableOperationDeterminismException exception)
        {
            observed = await ObserveAsync(execution, fingerprint, CancellationToken.None);
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "patch-child-operation-determinism",
                CancellationToken.None,
                exception);
        }
        catch (DurableOperationIntegrityException exception)
        {
            observed = await ObserveAsync(execution, fingerprint, CancellationToken.None);
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "patch-child-operation-integrity",
                CancellationToken.None,
                exception);
        }
        catch (Exception exception)
        {
            observed = await ObserveAsync(execution, fingerprint, CancellationToken.None);
            if (string.Equals(observed, fingerprint.PostTreeHash, StringComparison.Ordinal))
            {
                logger.LogWarning(
                    exception,
                    "Patch application raised after post-tree became durable for run attempt {RunAttemptId}",
                    execution.Lease.RunAttemptId);
            }
            else
            {
                // A durable per-file prefix is recoverable on the next coordinator invocation. Keep
                // PatchApplying instead of quarantining solely because the aggregate tree is partial.
                logger.LogWarning(
                    exception,
                    "Patch application interrupted before the post-tree barrier for run attempt {RunAttemptId}; durable replay may resume it",
                    execution.Lease.RunAttemptId);
                throw;
            }
        }

        await EnsureCustodyActiveAsync(custody, cancellationToken);
        observed = await ObserveAsync(execution, fingerprint, cancellationToken);
        await EnsureCustodyActiveAsync(custody, cancellationToken);
        await RequireTargetWorktreeReferenceAsync(
            execution,
            snapshot,
            observed,
            cancellationToken);
        if (!string.Equals(observed, fingerprint.PostTreeHash, StringComparison.Ordinal))
            await ThrowManualRecoveryAsync(execution, snapshot, observed, "patch-post-tree-mismatch", cancellationToken);

        return await TransitionAsync(
            execution,
            snapshot,
            SourceIntegrationState.PatchApplied,
            cancellationToken,
            observed);
    }

    private async Task RollBackAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationSnapshot snapshot,
        IGitWorktreeCustodyLease? custody,
        CancellationToken cancellationToken)
    {
        if (snapshot.State != SourceIntegrationState.RollingBack)
        {
            snapshot = await TransitionAsync(
                execution,
                snapshot,
                SourceIntegrationState.RollingBack,
                cancellationToken);
        }

        await EnsureCustodyActiveAsync(custody, cancellationToken);
        var observed = await ObserveAsync(execution, fingerprint, cancellationToken);
        await EnsureCustodyActiveAsync(custody, cancellationToken);
        await RequireTargetWorktreeReferenceAsync(
            execution,
            snapshot,
            observed,
            cancellationToken);
        if (string.Equals(observed, fingerprint.PreTreeHash, StringComparison.Ordinal))
        {
            await TransitionAsync(
                execution,
                snapshot,
                SourceIntegrationState.RolledBack,
                cancellationToken,
                observed);
            return;
        }

        var context = SourceIntegrationDurableOperationContextFactory.Create(
            execution.SourceId,
            execution.SourceGeneration,
            fingerprint.PatchSetHash,
            SourceIntegrationMutationPhase.Rollback);
        try
        {
            await execution.SourceMutationLease.EnsureActiveAsync(cancellationToken);
            await EnsureCustodyActiveAsync(custody, cancellationToken);
            await RequireTargetWorktreeReferenceAsync(
                execution,
                snapshot,
                observed,
                cancellationToken);
            await patchApplier.ApplyPatchSetAsync(
                new PatchSetMutationRequest(
                    context,
                    execution.ProjectPath,
                    CreateInversePatches(execution.Patches),
                    fingerprint.AffectedPaths,
                    SourceIntegrationMutationPhase.Rollback),
                execution.SourceMutationLease,
                cancellationToken);
            await EnsureCustodyActiveAsync(custody, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ProjectLockLeaseLostException)
        {
            throw;
        }
        catch (GitWorktreeCustodyLostException)
        {
            throw;
        }
        catch (SourceIntegrationManualRecoveryException)
        {
            throw;
        }
        catch (PatchSetStateConflictException exception)
        {
            observed = await ObserveAsync(execution, fingerprint, CancellationToken.None);
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "rollback-file-state-conflict",
                CancellationToken.None,
                exception);
        }
        catch (DurableOperationUnknownDispatchException exception)
        {
            observed = await ObserveAsync(execution, fingerprint, CancellationToken.None);
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "rollback-child-operation-unknown",
                CancellationToken.None,
                exception);
        }
        catch (DurableOperationDeterminismException exception)
        {
            observed = await ObserveAsync(execution, fingerprint, CancellationToken.None);
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "rollback-child-operation-determinism",
                CancellationToken.None,
                exception);
        }
        catch (DurableOperationIntegrityException exception)
        {
            observed = await ObserveAsync(execution, fingerprint, CancellationToken.None);
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "rollback-child-operation-integrity",
                CancellationToken.None,
                exception);
        }
        catch (Exception exception)
        {
            observed = await ObserveAsync(execution, fingerprint, CancellationToken.None);
            if (string.Equals(observed, fingerprint.PreTreeHash, StringComparison.Ordinal))
            {
                logger.LogWarning(
                    exception,
                    "Rollback raised after pre-tree became durable for run attempt {RunAttemptId}",
                    execution.Lease.RunAttemptId);
            }
            else
            {
                // Leave RollingBack durable state intact. The inverse patch-set can resume any
                // prefix where files are independently in canonical post or semantic pre state.
                logger.LogWarning(
                    exception,
                    "Rollback interrupted before the pre-tree barrier for run attempt {RunAttemptId}; durable replay may resume it",
                    execution.Lease.RunAttemptId);
                throw;
            }
        }

        await EnsureCustodyActiveAsync(custody, cancellationToken);
        observed = await ObserveAsync(execution, fingerprint, cancellationToken);
        await EnsureCustodyActiveAsync(custody, cancellationToken);
        await RequireTargetWorktreeReferenceAsync(
            execution,
            snapshot,
            observed,
            cancellationToken);
        if (!string.Equals(observed, fingerprint.PreTreeHash, StringComparison.Ordinal))
            await ThrowManualRecoveryAsync(execution, snapshot, observed, "rollback-post-tree-mismatch", cancellationToken);

        await TransitionAsync(
            execution,
            snapshot,
            SourceIntegrationState.RolledBack,
            cancellationToken,
            observed);
    }

    private async Task<SourceIntegrationSnapshot> ReconcileOrCreateCommitObjectAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationSnapshot snapshot,
        IGitWorktreeCustodyLease? custody,
        CancellationToken cancellationToken)
    {
        var observed = await RequirePostTreeAsync(
            execution,
            fingerprint,
            snapshot,
            custody,
            "commit-object-tree-drift",
            cancellationToken);
        if (!gitTool.SupportsAtomicReferenceUpdates)
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "atomic-git-capability-unavailable",
                cancellationToken);
        }

        var targetReference = snapshot.Definition.TargetReferenceName;
        if (targetReference is null)
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observed,
                "target-reference-missing",
                cancellationToken);
        }

        await RequireBaseReferenceAsync(execution, snapshot, observed, cancellationToken);
        var message = CreateIntegrationCommitMessage(execution);
        await execution.SourceMutationLease.EnsureActiveAsync(cancellationToken);
        await EnsureCustodyActiveAsync(custody, cancellationToken);
        await RequireTargetWorktreeReferenceAsync(
            execution,
            snapshot,
            observed,
            cancellationToken);
        var result = await gitTool.CreateCommitObjectAsync(
            execution.ProjectPath,
            message,
            fingerprint.AffectedPaths,
            snapshot.Definition.BaseCommitSha!,
            execution.SourceMutationLease,
            cancellationToken);
        await EnsureCustodyActiveAsync(custody, cancellationToken);
        if (!result.IsSuccess || result.CommitObjectId is null || !IsGitObjectId(result.CommitObjectId))
        {
            throw new InvalidOperationException(
                "Git commit-object creation failed before reference publication: " +
                (result.StandardError ?? "no canonical commit object ID was returned"));
        }

        return await TransitionAsync(
            execution,
            snapshot,
            SourceIntegrationState.RefUpdatePending,
            cancellationToken,
            commitSha: result.CommitObjectId.ToLowerInvariant());
    }

    private async Task<SourceIntegrationSnapshot> ReconcileOrPublishReferenceAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationSnapshot snapshot,
        IGitWorktreeCustodyLease? custody,
        CancellationToken cancellationToken)
    {
        var observedTree = await RequirePostTreeAsync(
            execution,
            fingerprint,
            snapshot,
            custody,
            "ref-update-pending-tree-drift",
            cancellationToken);
        if (!gitTool.SupportsAtomicReferenceUpdates)
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observedTree,
                "atomic-git-capability-unavailable",
                cancellationToken);
        }

        var targetReference = snapshot.Definition.TargetReferenceName;
        var baseCommitSha = snapshot.Definition.BaseCommitSha;
        var candidateCommitSha = snapshot.CommitSha;
        if (targetReference is null || baseCommitSha is null || candidateCommitSha is null ||
            !IsGitObjectId(candidateCommitSha))
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observedTree,
                "ref-update-intent-invalid",
                cancellationToken);
        }

        await RequireTargetWorktreeReferenceAsync(
            execution,
            snapshot,
            observedTree,
            cancellationToken);

        var current = await gitTool.GetReferenceObjectIdAsync(
            execution.ProjectPath,
            targetReference!,
            cancellationToken);
        if (string.Equals(current, candidateCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            return await CompletePublishedReferenceAsync(
                execution,
                fingerprint,
                snapshot,
                custody,
                candidateCommitSha!,
                cancellationToken);
        }
        if (current is not null &&
            !string.Equals(current, baseCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observedTree,
                "ref-update-conflict",
                cancellationToken);
        }

        await execution.SourceMutationLease.EnsureActiveAsync(cancellationToken);
        await EnsureCustodyActiveAsync(custody, cancellationToken);
        await RequireTargetWorktreeReferenceAsync(
            execution,
            snapshot,
            observedTree,
            cancellationToken);
        GitReferenceUpdateResult update;
        if (custody is null)
        {
            update = await gitTool.CompareExchangeReferenceAsync(
                execution.ProjectPath,
                targetReference!,
                candidateCommitSha!,
                baseCommitSha!,
                execution.SourceMutationLease,
                cancellationToken);
        }
        else
        {
            await custody.ReleaseHeadReferenceGuardAsync(cancellationToken);
            try
            {
                update = await gitTool.CompareExchangeReferenceAsync(
                    execution.ProjectPath,
                    targetReference!,
                    candidateCommitSha!,
                    baseCommitSha!,
                    execution.SourceMutationLease,
                    cancellationToken);
            }
            finally
            {
                await custody.ReacquireHeadReferenceGuardAsync(targetReference!, cancellationToken);
            }

            await custody.EnsureActiveAsync(cancellationToken);
        }

        var reconciled = await gitTool.GetReferenceObjectIdAsync(
            execution.ProjectPath,
            targetReference!,
            cancellationToken);
        if (string.Equals(reconciled, candidateCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            return await CompletePublishedReferenceAsync(
                execution,
                fingerprint,
                snapshot,
                custody,
                candidateCommitSha!,
                cancellationToken);
        }
        if (reconciled is not null &&
            !string.Equals(reconciled, baseCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observedTree,
                "ref-update-conflict",
                cancellationToken,
                new InvalidOperationException(update.StandardError ?? "Git reference changed concurrently."));
        }
        if (reconciled is null)
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observedTree,
                "ref-update-indeterminate",
                cancellationToken,
                new InvalidOperationException(update.StandardError ?? "Git reference publication could not be reconciled."));
        }

        if (update.Status is GitReferenceUpdateStatus.Updated or GitReferenceUpdateStatus.AlreadyUpdated)
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observedTree,
                "ref-update-postcondition-mismatch",
                cancellationToken,
                new InvalidOperationException("Git reported reference publication success, but the reference returned to its base object ID."));
        }

        throw new InvalidOperationException(
            "Git reference compare-and-swap did not publish the durable candidate and is safe to retry: " +
            (update.StandardError ?? update.Status.ToString()));
    }

    private async Task<SourceIntegrationSnapshot> CompletePublishedReferenceAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationSnapshot snapshot,
        IGitWorktreeCustodyLease? custody,
        string candidateCommitSha,
        CancellationToken cancellationToken)
    {
        var observedTree = await RequirePostTreeAsync(
            execution,
            fingerprint,
            snapshot,
            custody,
            "committed-tree-drift",
            cancellationToken);
        await RequireTargetWorktreeReferenceAsync(
            execution,
            snapshot,
            observedTree,
            cancellationToken);
        return await TransitionAsync(
            execution,
            snapshot,
            SourceIntegrationState.Committed,
            cancellationToken,
            observedTree,
            commitSha: candidateCommitSha.ToLowerInvariant());
    }

    private async Task<SourceIntegrationSnapshot> ReconcileOrCommitAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var observed = await RequirePostTreeAsync(
            execution,
            fingerprint,
            snapshot,
            custody: null,
            "committing-tree-drift",
            cancellationToken);
        var existingCommit = await FindIntegrationHeadAsync(execution, cancellationToken);
        if (existingCommit is null)
        {
            var head = await gitTool.GetHeadShaAsync(execution.ProjectPath, cancellationToken);
            if (!string.Equals(head, execution.BaseCommitSha, StringComparison.OrdinalIgnoreCase))
                await ThrowManualRecoveryAsync(execution, snapshot, observed, "commit-head-drift", cancellationToken);

            var message = CreateIntegrationCommitMessage(execution);
            await execution.SourceMutationLease.EnsureActiveAsync(cancellationToken);
            var commit = await gitTool.CommitAsync(
                execution.ProjectPath,
                message,
                fingerprint.AffectedPaths,
                execution.SourceMutationLease,
                cancellationToken);
            if (!commit.IsSuccess)
            {
                existingCommit = await FindIntegrationHeadAsync(execution, CancellationToken.None);
                if (existingCommit is null)
                {
                    await ThrowManualRecoveryAsync(
                        execution,
                        snapshot,
                        observed,
                        "commit-command-failed",
                        CancellationToken.None,
                        new InvalidOperationException(commit.StandardError));
                }
            }
            else
            {
                existingCommit = await FindIntegrationHeadAsync(execution, cancellationToken);
            }
        }

        if (existingCommit is null)
            await ThrowManualRecoveryAsync(execution, snapshot, observed, "commit-evidence-missing", cancellationToken);

        observed = await RequirePostTreeAsync(
            execution,
            fingerprint,
            snapshot,
            custody: null,
            "committed-tree-drift",
            cancellationToken);
        return await TransitionAsync(
            execution,
            snapshot,
            SourceIntegrationState.Committed,
            cancellationToken,
            observed,
            commitSha: existingCommit);
    }

    private bool RequiresWorktreeCustody(SourceIntegrationSnapshot snapshot) =>
        _sourceMutationLockOptions.RequireGitWorktreeCustody &&
        snapshot.Definition.CommitRequested &&
        snapshot.Definition.TargetReferenceName is not null &&
        snapshot.State is
            SourceIntegrationState.Prepared or
            SourceIntegrationState.PatchApplying or
            SourceIntegrationState.PatchApplied or
            SourceIntegrationState.Validating or
            SourceIntegrationState.Validated or
            SourceIntegrationState.CommitObjectCreating or
            SourceIntegrationState.RefUpdatePending or
            SourceIntegrationState.RollingBack;

    private async Task<IGitWorktreeCustodyLease> AcquireWorktreeCustodyAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationSnapshot snapshot,
        bool quarantineOnFailure,
        CancellationToken cancellationToken)
    {
        var targetReference = snapshot.Definition.TargetReferenceName;
        if (!RequiresWorktreeCustody(snapshot) || targetReference is null)
            throw new InvalidOperationException("Git worktree custody was requested outside a supported durable source-integration state.");

        GitWorktreeCustodyUnavailableException unavailable;
        try
        {
            await execution.SourceMutationLease.EnsureActiveAsync(cancellationToken);
            if (!gitTool.SupportsWorktreeCustody)
            {
                throw new GitWorktreeCustodyUnavailableException(
                    "The configured Git tool does not support required worktree custody.");
            }

            var timeoutSeconds = _sourceMutationLockOptions.GitWorktreeCustodyAcquireTimeoutSeconds;
            if (timeoutSeconds is < 1 or > 300)
            {
                throw new GitWorktreeCustodyUnavailableException(
                    "Git worktree custody acquisition timeout must be between 1 and 300 seconds.");
            }

            var acquired = await gitTool.AcquireWorktreeCustodyAsync(
                execution.ProjectPath,
                targetReference,
                execution.SourceMutationLease,
                TimeSpan.FromSeconds(timeoutSeconds),
                cancellationToken);
            try
            {
                await acquired.EnsureActiveAsync(cancellationToken);
                return acquired;
            }
            catch
            {
                await acquired.DisposeAsync();
                throw;
            }
        }
        catch (ProjectLockLeaseLostException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (GitWorktreeCustodyUnavailableException exception)
        {
            unavailable = exception;
        }
        catch (GitWorktreeCustodyLostException exception)
        {
            unavailable = new GitWorktreeCustodyUnavailableException(
                "Git worktree custody was lost while it was being acquired.",
                exception);
        }

        if (!quarantineOnFailure)
            throw unavailable;

        string? observed = null;
        Exception evidence = unavailable;
        try
        {
            observed = await ObserveAsync(execution, fingerprint, cancellationToken);
        }
        catch (Exception observationException) when (observationException is not OperationCanceledException)
        {
            evidence = new AggregateException(unavailable, observationException);
        }

        await ThrowManualRecoveryAsync(
            execution,
            snapshot,
            observed,
            "source-worktree-custody-unavailable",
            cancellationToken,
            evidence);
        throw unavailable;
    }

    private static CancellationTokenRegistration RegisterCustodyLoss(
        IGitWorktreeCustodyLease custody,
        CancellationTokenSource linkedCancellation,
        Action markLost) =>
        custody.CustodyLostToken.Register(() =>
        {
            markLost();
            try
            {
                linkedCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        });

    private async Task QuarantineCustodyLossAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationSnapshot? snapshot,
        Exception custodyException)
    {
        if (snapshot is null ||
            snapshot.State is
                SourceIntegrationState.Completed or
                SourceIntegrationState.Committed or
                SourceIntegrationState.RolledBack or
                SourceIntegrationState.ManualRecovery)
        {
            return;
        }

        using var quarantineTimeout = new CancellationTokenSource(CancellationQuarantineTimeout);
        var observed = snapshot.LastTransition?.ObservedTreeHash ??
            snapshot.PatchAppliedTreeHash ??
            snapshot.RollbackTreeHash ??
            snapshot.CompletionTreeHash;
        try
        {
            await journal.MarkManualRecoveryAsync(
                execution.Lease,
                new SourceIntegrationTransition
                {
                    Definition = snapshot.Definition,
                    Lease = execution.Lease,
                    ExpectedState = snapshot.State,
                    TargetState = SourceIntegrationState.ManualRecovery,
                    ObservedTreeHash = observed,
                    ReasonCode = "source-worktree-custody-lost"
                },
                quarantineTimeout.Token);
            logger.LogError(
                custodyException,
                "Git worktree custody was lost for run attempt {RunAttemptId}; durable source integration was quarantined",
                execution.Lease.RunAttemptId);
        }
        catch (Exception quarantineException)
        {
            throw new SourceIntegrationManualRecoveryException(
                "Git worktree custody was lost and the source integration could not be durably quarantined.",
                new AggregateException(custodyException, quarantineException));
        }

    }

    private async Task<string?> FindIntegrationHeadAsync(
        SourceIntegrationExecution execution,
        CancellationToken cancellationToken)
    {
        var head = await gitTool.GetHeadShaAsync(execution.ProjectPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(head) ||
            string.Equals(head, execution.BaseCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var message = await gitTool.GetHeadCommitMessageAsync(execution.ProjectPath, cancellationToken);
        var marker = CreateCommitMarker(execution.Lease.RunAttemptId);
        var hasMarker = message?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(marker, StringComparer.Ordinal) == true;
        return hasMarker && IsGitObjectId(head) ? head.ToLowerInvariant() : null;
    }

    private async Task RequireBaseReferenceAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationSnapshot snapshot,
        string observedTreeHash,
        CancellationToken cancellationToken)
    {
        var targetReference = snapshot.Definition.TargetReferenceName;
        await RequireTargetWorktreeReferenceAsync(
            execution,
            snapshot,
            observedTreeHash,
            cancellationToken);
        var current = targetReference is null
            ? await gitTool.GetHeadShaAsync(execution.ProjectPath, cancellationToken)
            : await gitTool.GetReferenceObjectIdAsync(execution.ProjectPath, targetReference, cancellationToken);
        if (!string.Equals(current, snapshot.Definition.BaseCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observedTreeHash,
                targetReference is null ? "base-head-drift" : "base-reference-drift",
                cancellationToken);
        }
    }

    private async Task RequireTargetWorktreeReferenceAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationSnapshot snapshot,
        string? observedTreeHash,
        CancellationToken cancellationToken)
    {
        var targetReference = snapshot.Definition.TargetReferenceName;
        if (targetReference is null)
            return;

        var currentReference = await gitTool.GetCurrentReferenceAsync(
            execution.ProjectPath,
            cancellationToken);
        if (!string.Equals(currentReference, targetReference, StringComparison.Ordinal))
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observedTreeHash,
                "target-worktree-reference-drift",
                cancellationToken);
        }
    }

    private async Task RequireCommitEvidenceAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationSnapshot snapshot,
        string observedTreeHash,
        CancellationToken cancellationToken)
    {
        var targetReference = snapshot.Definition.TargetReferenceName;
        var current = targetReference is null
            ? await FindIntegrationHeadAsync(execution, cancellationToken)
            : await gitTool.GetReferenceObjectIdAsync(execution.ProjectPath, targetReference, cancellationToken);
        if (!string.Equals(current, snapshot.CommitSha, StringComparison.OrdinalIgnoreCase))
        {
            await ThrowManualRecoveryAsync(
                execution,
                snapshot,
                observedTreeHash,
                "terminal-commit-reference-drift",
                cancellationToken);
        }
    }

    private async Task<string> RequirePostTreeAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        SourceIntegrationSnapshot snapshot,
        IGitWorktreeCustodyLease? custody,
        string reasonCode,
        CancellationToken cancellationToken)
    {
        await EnsureCustodyActiveAsync(custody, cancellationToken);
        var observed = await ObserveAsync(execution, fingerprint, cancellationToken);
        await EnsureCustodyActiveAsync(custody, cancellationToken);
        if (!string.Equals(observed, fingerprint.PostTreeHash, StringComparison.Ordinal))
            await ThrowManualRecoveryAsync(execution, snapshot, observed, reasonCode, cancellationToken);
        return observed;
    }

    private static ValueTask EnsureCustodyActiveAsync(
        IGitWorktreeCustodyLease? custody,
        CancellationToken cancellationToken) =>
        custody is null ? ValueTask.CompletedTask : custody.EnsureActiveAsync(cancellationToken);

    private Task<string> ObserveAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationFingerprint fingerprint,
        CancellationToken cancellationToken) =>
        fingerprintProvider.ObserveTreeHashAsync(
            execution.ProjectPath,
            fingerprint.AffectedPaths,
            cancellationToken);

    private Task<SourceIntegrationSnapshot> TransitionAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationSnapshot snapshot,
        SourceIntegrationState target,
        CancellationToken cancellationToken,
        string? observedTreeHash = null,
        string? validationHash = null,
        string? commitSha = null) =>
        journal.TransitionAsync(
            execution.Lease,
            new SourceIntegrationTransition
            {
                Definition = snapshot.Definition,
                Lease = execution.Lease,
                ExpectedState = snapshot.State,
                TargetState = target,
                ObservedTreeHash = observedTreeHash,
                ValidationHash = validationHash,
                CommitSha = commitSha
            },
            cancellationToken);

    private async Task ThrowManualRecoveryAsync(
        SourceIntegrationExecution execution,
        SourceIntegrationSnapshot snapshot,
        string? observedTreeHash,
        string reasonCode,
        CancellationToken cancellationToken,
        Exception? innerException = null)
    {
        try
        {
            await journal.MarkManualRecoveryAsync(
                execution.Lease,
                new SourceIntegrationTransition
                {
                    Definition = snapshot.Definition,
                    Lease = execution.Lease,
                    ExpectedState = snapshot.State,
                    TargetState = SourceIntegrationState.ManualRecovery,
                    ObservedTreeHash = observedTreeHash,
                    ReasonCode = reasonCode
                },
                cancellationToken);
        }
        catch (SourceIntegrationConcurrencyException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception journalException)
        {
            throw new SourceIntegrationManualRecoveryException(
                $"Source integration requires manual recovery ({reasonCode}), but quarantine persistence failed.",
                new AggregateException(innerException is null ? [journalException] : [innerException, journalException]));
        }

        throw new SourceIntegrationManualRecoveryException(
            $"Source integration requires manual recovery: {reasonCode}.",
            innerException);
    }

    private static IReadOnlyList<CodePatch> CreateInversePatches(IReadOnlyList<CodePatch> patches)
    {
        var inverse = new List<CodePatch>(patches.Count);
        for (var patchIndex = patches.Count - 1; patchIndex >= 0; patchIndex--)
        {
            var source = patches[patchIndex];
            var changes = new List<FilePatch>(source.Changes.Count);
            for (var changeIndex = source.Changes.Count - 1; changeIndex >= 0; changeIndex--)
            {
                var change = source.Changes[changeIndex];
                changes.Add(change.Operation switch
                {
                    PatchOperation.Create => new FilePatch
                    {
                        FilePath = change.FilePath,
                        Operation = PatchOperation.Delete,
                        OriginalContent = change.NewContent,
                        OriginalContentHash = HashText(change.NewContent!),
                        Reason = "Durable source-integration rollback"
                    },
                    PatchOperation.Update => new FilePatch
                    {
                        FilePath = change.FilePath,
                        Operation = PatchOperation.Update,
                        OriginalContent = change.NewContent,
                        OriginalContentHash = HashText(change.NewContent!),
                        NewContent = change.OriginalContent,
                        Reason = "Durable source-integration rollback"
                    },
                    PatchOperation.Delete => new FilePatch
                    {
                        FilePath = change.FilePath,
                        Operation = PatchOperation.Create,
                        NewContent = change.OriginalContent,
                        Reason = "Durable source-integration rollback"
                    },
                    _ => throw new ArgumentOutOfRangeException(nameof(change.Operation), change.Operation, "Unknown patch operation.")
                });
            }

            inverse.Add(new CodePatch
            {
                WorkItemId = "rollback/" + source.WorkItemId,
                AuthorRole = "SourceIntegrationCoordinator",
                Summary = "Deterministic inverse patch",
                Changes = changes
            });
        }
        return inverse;
    }

    private static string ComputeValidationHash(ValidationSummary validation) =>
        Convert.ToHexString(SHA256.HashData(CanonicalJsonV1.SerializeToUtf8Bytes(validation))).ToLowerInvariant();

    private static string HashText(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static string CreateCommitMarker(Guid runAttemptId) =>
        $"Coding-Agent-Run-Attempt: {runAttemptId:N}";

    private static string CreateIntegrationCommitMessage(SourceIntegrationExecution execution) =>
        execution.CommitMessage.TrimEnd() + Environment.NewLine + Environment.NewLine +
        CreateCommitMarker(execution.Lease.RunAttemptId);

    private static bool IsGitObjectId(string value) =>
        value.Length is 40 or 64 && value.All(Uri.IsHexDigit);

    private void ValidateExecution(SourceIntegrationExecution execution)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(execution.ProjectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(execution.CommitMessage);
        ArgumentNullException.ThrowIfNull(execution.SourceMutationLease);
        if (execution.SourceId == Guid.Empty || execution.SourceGeneration == Guid.Empty)
            throw new ArgumentException("Source integration identity cannot be empty.", nameof(execution));
        if (execution.Patches.Count == 0)
            throw new ArgumentException("Source integration patch set cannot be empty.", nameof(execution));
        if (execution.CommitRequested)
        {
            if (execution.BaseCommitSha is null || !IsGitObjectId(execution.BaseCommitSha))
                throw new ArgumentException("Durable source commit requires a base Git object ID.", nameof(execution));
            if (execution.TargetReferenceName is not null)
                ValidateTargetReferenceName(execution.TargetReferenceName);
            if (gitTool.SupportsAtomicReferenceUpdates && execution.TargetReferenceName is null)
            {
                throw new ArgumentException(
                    "Atomic durable source commit requires a frozen target Git reference.",
                    nameof(execution));
            }
        }
        else if (execution.BaseCommitSha is not null || execution.TargetReferenceName is not null)
        {
            throw new ArgumentException(
                "Base commit and target reference must be null when commit is not requested.",
                nameof(execution));
        }
    }

    private static void ValidateTargetReferenceName(string referenceName)
    {
        if (string.IsNullOrWhiteSpace(referenceName) ||
            !referenceName.StartsWith("refs/heads/", StringComparison.Ordinal) ||
            referenceName.Length > 1024 ||
            referenceName.Contains("..", StringComparison.Ordinal) ||
            referenceName.Contains("@{", StringComparison.Ordinal) ||
            referenceName.EndsWith(".", StringComparison.Ordinal) ||
            referenceName.EndsWith("/", StringComparison.Ordinal) ||
            referenceName.Any(character =>
                char.IsControl(character) || char.IsWhiteSpace(character) ||
                character is '~' or '^' or ':' or '?' or '*' or '[' or '\\') ||
            !referenceName.Split('/').All(segment =>
                segment.Length > 0 &&
                !segment.StartsWith(".", StringComparison.Ordinal) &&
                !segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                "Target reference must be a canonical refs/heads/* name; detached HEAD is not a durable publication target.",
                nameof(referenceName));
        }
    }
}

public sealed record SourceIntegrationExecution
{
    public required AgentJournalExecutionLease Lease { get; init; }
    public required IProjectLockLease SourceMutationLease { get; init; }
    public required Guid SourceId { get; init; }
    public required Guid SourceGeneration { get; init; }
    public required string ProjectPath { get; init; }
    public required IReadOnlyList<CodePatch> Patches { get; init; }
    public required bool CommitRequested { get; init; }
    public string? BaseCommitSha { get; init; }
    public string? TargetReferenceName { get; init; }
    public required string CommitMessage { get; init; }
}

public sealed record SourceIntegrationExecutionResult(
    ValidationSummary? Validation,
    string? CommitSha,
    SourceIntegrationState TerminalState);
