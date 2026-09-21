using CodingAgent.Api.Hosting;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;

namespace CodingAgent.Api.CommitRetention;

public sealed record RetainedGitReferenceSweepResult(
    int Examined,
    int Completed,
    int Missing,
    int Retried,
    int ManualRecovery,
    int Conflicts,
    int IntegrityErrors);

/// <summary>
/// Reconciles expired CommitOnly branches from a durable dispatch ledger. Every destructive action
/// is protected by the repository mutation lock and Git's compare-and-delete primitive.
/// </summary>
public sealed class RetainedGitReferenceReaper(
    IRetainedGitReferenceStore store,
    IAgentJobStore jobs,
    IServiceScopeFactory scopeFactory,
    AgentCommitRetentionOptions options,
    TimeProvider timeProvider,
    ILogger<RetainedGitReferenceReaper> logger,
    IHostApplicationLifetime? applicationLifetime = null) : BackgroundService
{
    // Options are shared mutable objects. Admit a private policy once, before any I/O;
    // a later setter must not alter the bounds of an in-flight destructive sweep.
    private readonly ReaperPolicy _policy = ReaperPolicy.Capture(options);
    private RetainedGitReferenceCursor? _resumeAfter;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_policy.Enabled)
        {
            TryLog(() => logger.LogInformation("CommitOnly retained Git reference reaper is disabled"));
            return;
        }

        // Wait inside ExecuteAsync, never StartAsync: the Host cannot publish ApplicationStarted
        // until every hosted StartAsync/StartedAsync has completed. Hostless callers own admission.
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, applicationLifetime?.ApplicationStopping ?? CancellationToken.None);
        stoppingToken = runCancellation.Token;
        if (!await ReaperStartupBarrier.WaitAsync(
                applicationLifetime?.ApplicationStarted ?? new CancellationToken(canceled: true),
                stoppingToken).ConfigureAwait(false))
            return;

        await jobs.InitializeAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await SweepAsync(stoppingToken);
                if (result.Examined > 0)
                {
                    TryLog(() => logger.LogInformation(
                        "Retained Git reference sweep completed: examined={Examined}, completed={Completed}, missing={Missing}, retried={Retried}, manualRecovery={ManualRecovery}, conflicts={Conflicts}, integrityErrors={IntegrityErrors}",
                        result.Examined,
                        result.Completed,
                        result.Missing,
                        result.Retried,
                        result.ManualRecovery,
                        result.Conflicts,
                        result.IntegrityErrors));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                RecordOutcome("sweep-error");
                TryLog(() => logger.LogError(exception, "Retained Git reference sweep failed; the next bounded sweep will retry"));
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_policy.PollIntervalSeconds), timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task<RetainedGitReferenceSweepResult> SweepAsync(CancellationToken cancellationToken)
    {
        if (!_policy.Enabled)
            return new RetainedGitReferenceSweepResult(0, 0, 0, 0, 0, 0, 0);

        var now = timeProvider.GetUtcNow();
        var startingCursor = _resumeAfter;
        var cursor = startingCursor;
        var wrapped = false;
        var stopAfterWrappedBoundary = false;
        var examined = 0;
        var completed = 0;
        var missing = 0;
        var retried = 0;
        var manualRecovery = 0;
        var conflicts = 0;
        var integrityErrors = 0;
        RetainedGitReferenceCursor? lastExamined = null;

        while (examined < _policy.BatchSize && !stopAfterWrappedBoundary)
        {
            var requested = Math.Min(_policy.QueryPageSize, _policy.BatchSize - examined);
            var page = await store.ListReadyAsync(cursor, now, requested, cancellationToken);
            if (page.Count == 0)
            {
                if (!wrapped && startingCursor is not null)
                {
                    cursor = null;
                    wrapped = true;
                    continue;
                }
                break;
            }

            foreach (var candidate in page)
            {
                if (wrapped && startingCursor is not null && CompareCursors(candidate.Cursor, startingCursor) > 0)
                {
                    stopAfterWrappedBoundary = true;
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                examined++;
                cursor = candidate.Cursor;
                lastExamined = cursor;
                try
                {
                    var outcome = await ReconcileAsync(candidate, now, cancellationToken);
                    switch (outcome)
                    {
                        case ReconcileOutcome.Completed: completed++; break;
                        case ReconcileOutcome.Missing: missing++; break;
                        case ReconcileOutcome.Retried: retried++; break;
                        case ReconcileOutcome.ManualRecovery: manualRecovery++; break;
                        case ReconcileOutcome.Conflict: conflicts++; break;
                    }
                    RecordOutcome(ToMetricOutcome(outcome));
                }
                catch (RetainedGitReferenceIntegrityException exception)
                {
                    integrityErrors++;
                    RecordOutcome("integrity-error");
                    TryLog(() => logger.LogError(exception,
                        "Retained Git reference {RetentionId} failed a durable integrity check",
                        candidate.Definition.RetentionId));
                }

                if (examined == _policy.BatchSize)
                    break;
            }

            if (stopAfterWrappedBoundary || examined == _policy.BatchSize)
                break;
            if (page.Count < requested)
            {
                if (!wrapped && startingCursor is not null)
                {
                    cursor = null;
                    wrapped = true;
                }
                else break;
            }
        }

        _resumeAfter = examined == 0 ? null : lastExamined;
        return new RetainedGitReferenceSweepResult(
            examined, completed, missing, retried, manualRecovery, conflicts, integrityErrors);
    }

    private async Task<ReconcileOutcome> ReconcileAsync(
        RetainedGitReferenceSnapshot candidate,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (candidate.AttemptCount >= _policy.MaxAttempts)
        {
            var marked = await store.TryMarkManualRecoveryAsync(
                candidate.Definition.RetentionId,
                candidate.Revision,
                now,
                "attempts-exhausted",
                cancellationToken);
            return marked ? ReconcileOutcome.ManualRecovery : ReconcileOutcome.Conflict;
        }

        var dispatchRecoveryAt = now.AddSeconds(_policy.DispatchRecoveryDelaySeconds);
        var claimed = await store.TryClaimDeletionAsync(
            candidate.Definition.RetentionId,
            candidate.Revision,
            now,
            dispatchRecoveryAt,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (claimed is null)
            return ReconcileOutcome.Conflict;

        // A self-consistent receipt for some other approval is not authority to delete it.
        // Reject before Job reads, scope/lock acquisition, Git or any receipt-based writeback.
        ValidateClaimReceipt(candidate, claimed, dispatchRecoveryAt - now);

        var leaseLostToken = CancellationToken.None;
        try
        {
            var admission = await ResolveApprovalDeletionAdmissionAsync(claimed, cancellationToken);
            if (admission.ManualRecoveryFailureCode is { } failureCode)
                return await MarkManualRecoveryAsync(claimed, now, failureCode, cancellationToken);

            var repositoryRoot = admission.RepositoryRoot;
            using var scope = scopeFactory.CreateScope();
            var locks = scope.ServiceProvider.GetRequiredService<IProjectLockProvider>();
            var git = scope.ServiceProvider.GetRequiredService<IGitTool>();
            await using var projectLock = await locks.AcquireAsync(
                new ProjectLockRequest(repositoryRoot, claimed.Definition.SourceLockIdentity),
                cancellationToken);
            leaseLostToken = projectLock.LeaseLostToken;
            using var commandTimeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                leaseLostToken);
            commandTimeout.CancelAfter(TimeSpan.FromSeconds(_policy.CommandTimeoutSeconds));
            var commandToken = commandTimeout.Token;

            await projectLock.EnsureActiveAsync(commandToken);
            var safety = await git.ValidateRepositorySafetyAsync(repositoryRoot, commandToken);
            if (!safety.IsSuccess)
                return await RetryOrQuarantineAsync(claimed, now, "repository-safety-check-failed", commandToken);

            var before = await git.InspectReferenceAsync(
                repositoryRoot,
                claimed.Definition.ReferenceName,
                commandToken);
            if (before.Status == GitInspectionStatus.Missing)
            {
                var transitioned = await store.TryCompleteAsync(
                    claimed.Definition.RetentionId,
                    claimed.Revision,
                    now,
                    "reference-already-missing",
                    commandToken);
                return transitioned ? ReconcileOutcome.Missing : ReconcileOutcome.Conflict;
            }
            if (before.Status == GitInspectionStatus.Failed)
                return await RetryOrQuarantineAsync(claimed, now, "reference-inspection-failed", commandToken);
            if (!string.Equals(before.ObjectId, claimed.Definition.ExpectedObjectId, StringComparison.Ordinal))
                return await MarkManualRecoveryAsync(claimed, now, "reference-moved", commandToken);

            GitReferenceUpdateResult deletion;
            try
            {
                deletion = await git.DeleteReferenceIfMatchesAsync(
                    repositoryRoot,
                    claimed.Definition.ReferenceName,
                    claimed.Definition.ExpectedObjectId,
                    commandToken);
            }
            catch (CommandProcessOutcomeIndeterminateException)
            {
                using var reconciliation = CreateReconciliationDeadline();
                return await RetryOrQuarantineAsync(
                    claimed, now, "delete-outcome-indeterminate", reconciliation.Token);
            }

            if (deletion.Status == GitReferenceUpdateStatus.Conflict)
                return await MarkManualRecoveryAsync(claimed, now, "reference-moved", commandToken);
            if (deletion.Status is GitReferenceUpdateStatus.Failed or GitReferenceUpdateStatus.Indeterminate)
                return await RetryOrQuarantineAsync(claimed, now, "delete-command-failed", commandToken);

            using var postDeleteReconciliation = CreateReconciliationDeadline();
            var reconciliationToken = postDeleteReconciliation.Token;
            var after = await git.InspectReferenceAsync(
                repositoryRoot,
                claimed.Definition.ReferenceName,
                reconciliationToken);
            if (after.Status == GitInspectionStatus.Missing)
            {
                var transitioned = await store.TryCompleteAsync(
                    claimed.Definition.RetentionId,
                    claimed.Revision,
                    timeProvider.GetUtcNow(),
                    "reference-deleted",
                    reconciliationToken);
                return transitioned ? ReconcileOutcome.Completed : ReconcileOutcome.Conflict;
            }
            if (after.Status == GitInspectionStatus.Found &&
                !string.Equals(after.ObjectId, claimed.Definition.ExpectedObjectId, StringComparison.Ordinal))
            {
                return await MarkManualRecoveryAsync(
                    claimed, timeProvider.GetUtcNow(), "reference-moved", reconciliationToken);
            }

            return await RetryOrQuarantineAsync(
                claimed,
                timeProvider.GetUtcNow(),
                "delete-outcome-unverified",
                reconciliationToken);
        }
        catch (RetainedGitReferenceIntegrityException exception)
        {
            TryLog(() => logger.LogError(
                exception,
                "Retained Git reference {RetentionId} drifted from its durable Job approval identity",
                claimed.Definition.RetentionId));
            using var reconciliation = CreateReconciliationDeadline();
            return await MarkManualRecoveryAsync(
                claimed, timeProvider.GetUtcNow(), "approval-identity-drift", reconciliation.Token);
        }
        catch (ProjectLockLeaseLostException)
        {
            using var reconciliation = CreateReconciliationDeadline();
            return await RetryOrQuarantineAsync(
                claimed, timeProvider.GetUtcNow(), "source-lease-lost", reconciliation.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown and explicit caller cancellation must stop the sweep. Leaving the
            // claimed row in DeletionDispatched is deliberate: its recovery timestamp makes the
            // next worker reconcile the exact ref/object pair without inventing a timeout result.
            throw;
        }
        catch (OperationCanceledException) when (leaseLostToken.IsCancellationRequested)
        {
            using var reconciliation = CreateReconciliationDeadline();
            return await RetryOrQuarantineAsync(
                claimed, timeProvider.GetUtcNow(), "source-lease-lost", reconciliation.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            using var reconciliation = CreateReconciliationDeadline();
            return await RetryOrQuarantineAsync(
                claimed, timeProvider.GetUtcNow(), "command-timeout", reconciliation.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            TryLog(() => logger.LogWarning(
                exception,
                "Retained Git reference {RetentionId} reconciliation failed and will be retried",
                claimed.Definition.RetentionId));
            using var reconciliation = CreateReconciliationDeadline();
            return await RetryOrQuarantineAsync(
                claimed, timeProvider.GetUtcNow(), "reconciliation-failed", reconciliation.Token);
        }
    }

    private static void ValidateClaimReceipt(
        RetainedGitReferenceSnapshot candidate,
        RetainedGitReferenceSnapshot claimed,
        TimeSpan dispatchRecoveryDelay)
    {
        // Claim SQL uses its own clock. Bind relative recovery duration and receipt-internal
        // timestamps, never equality with the caller's wall clock or last sweep timestamp.
        if (candidate.Status is not (RetainedGitReferenceStatus.Pending or RetainedGitReferenceStatus.DeletionDispatched) ||
            candidate.Revision is < 0 or long.MaxValue ||
            candidate.AttemptCount is < 0 or int.MaxValue ||
            claimed.Definition is null || claimed.Definition != candidate.Definition ||
            claimed.Status != RetainedGitReferenceStatus.DeletionDispatched ||
            claimed.Revision != candidate.Revision + 1 ||
            claimed.AttemptCount != candidate.AttemptCount + 1 ||
            claimed.DispatchedAt is null || claimed.UpdatedAt != claimed.DispatchedAt ||
            claimed.NextAttemptAt - claimed.UpdatedAt != dispatchRecoveryDelay ||
            claimed.LastFailureCode is not null ||
            claimed.CompletedAt is not null || claimed.ManualRecoveryAt is not null)
        {
            // The claim may already be committed. Do not quarantine, retry or complete using
            // an untrusted identity/revision; durable dispatch recovery owns that outcome.
            throw new RetainedGitReferenceIntegrityException(
                "The retained Git reference deletion claim does not match its candidate transition.");
        }
    }

    private async Task<ApprovalDeletionAdmission> ResolveApprovalDeletionAdmissionAsync(
        RetainedGitReferenceSnapshot retained,
        CancellationToken cancellationToken)
    {
        var snapshot = await jobs.LoadJobAsync(retained.Definition.JobId, cancellationToken) ??
            throw new RetainedGitReferenceIntegrityException("The retained Git reference points to a missing Job snapshot.");
        var approval = snapshot.Job.Result?.Approval ??
            throw new RetainedGitReferenceIntegrityException("The retained Git reference Job has no approval checkpoint.");
        var expected = retained.Definition;
        var referenceName = $"refs/heads/{approval.TemporaryBranch}";
        var createdAt = approval.RetainedBranchContractVersion switch
        {
            1 when approval.DecisionStartedAt is DateTimeOffset decisionStartedAt => decisionStartedAt,
            2 when approval.RetainedBranchCreatedAt is DateTimeOffset candidateCreatedAt => candidateCreatedAt,
            1 => throw new RetainedGitReferenceIntegrityException(
                "The legacy retained Git reference checkpoint is missing its decision start timestamp."),
            2 => throw new RetainedGitReferenceIntegrityException(
                "The candidate-time retained Git reference checkpoint is missing its frozen creation timestamp."),
            _ => throw new RetainedGitReferenceIntegrityException(
                "The retained Git reference checkpoint has an unsupported contract version.")
        };
        if (snapshot.Job.Result?.RunId != expected.RunId ||
            approval.WorkspaceRunId != expected.RunId ||
            approval.WorkspaceRunAttemptId != expected.RunAttemptId ||
            approval.WorkspaceId != expected.WorkspaceId ||
            approval.WorkspaceGeneration != expected.WorkspaceGeneration ||
            approval.RetainedBranchRetentionId != expected.RetentionId ||
            approval.RetainedBranchExpiresAt != expected.ExpiresAt ||
            createdAt != expected.CreatedAt ||
            !string.Equals(approval.WorkspaceRepositoryIdentity, expected.RepositoryIdentity, StringComparison.Ordinal) ||
            !string.Equals(approval.SourceLockIdentity, expected.SourceLockIdentity, StringComparison.Ordinal) ||
            !string.Equals(referenceName, expected.ReferenceName, StringComparison.Ordinal) ||
            !string.Equals(approval.CommitSha, expected.ExpectedObjectId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(approval.RepositoryRoot))
        {
            throw new RetainedGitReferenceIntegrityException(
                "The retained Git reference identity does not match its durable approval checkpoint.");
        }

        if (approval.RetainedBranchContractVersion == 2)
        {
            if (string.Equals(approval.Decision, "recovery-required", StringComparison.Ordinal))
                return new ApprovalDeletionAdmission(approval.RepositoryRoot, "approval-recovery-required");
            if (snapshot.Job.Status == AgentJobStatus.AwaitingApproval || approval.Decision is null)
                return new ApprovalDeletionAdmission(approval.RepositoryRoot, "approval-candidate-expired");
            if (!string.Equals(approval.Decision, "approved", StringComparison.Ordinal) &&
                !string.Equals(approval.Decision, "rejected", StringComparison.Ordinal))
            {
                throw new RetainedGitReferenceIntegrityException(
                    "The candidate-time retained Git reference checkpoint has an unsupported approval decision.");
            }
        }

        return new ApprovalDeletionAdmission(approval.RepositoryRoot, ManualRecoveryFailureCode: null);
    }

    private async Task<ReconcileOutcome> RetryOrQuarantineAsync(
        RetainedGitReferenceSnapshot retained,
        DateTimeOffset now,
        string failureCode,
        CancellationToken cancellationToken)
    {
        if (retained.AttemptCount >= _policy.MaxAttempts)
            return await MarkManualRecoveryAsync(retained, now, "attempts-exhausted", cancellationToken);
        var exponent = Math.Min(30, Math.Max(0, retained.AttemptCount - 1));
        var delaySeconds = Math.Min(
            _policy.RetryMaxDelaySeconds,
            _policy.RetryBaseDelaySeconds * Math.Pow(2, exponent));
        var transitioned = await store.TryScheduleRetryAsync(
            retained.Definition.RetentionId,
            retained.Revision,
            now,
            now.AddSeconds(delaySeconds),
            failureCode,
            cancellationToken);
        return transitioned ? ReconcileOutcome.Retried : ReconcileOutcome.Conflict;
    }

    private async Task<ReconcileOutcome> MarkManualRecoveryAsync(
        RetainedGitReferenceSnapshot retained,
        DateTimeOffset now,
        string failureCode,
        CancellationToken cancellationToken)
    {
        var transitioned = await store.TryMarkManualRecoveryAsync(
            retained.Definition.RetentionId,
            retained.Revision,
            now,
            failureCode,
            cancellationToken);
        return transitioned ? ReconcileOutcome.ManualRecovery : ReconcileOutcome.Conflict;
    }

    private CancellationTokenSource CreateReconciliationDeadline()
    {
        var deadline = new CancellationTokenSource();
        deadline.CancelAfter(TimeSpan.FromSeconds(_policy.CommandTimeoutSeconds));
        return deadline;
    }

    private sealed record ReaperPolicy(
        bool Enabled,
        int PollIntervalSeconds,
        int BatchSize,
        int QueryPageSize,
        int RetryBaseDelaySeconds,
        int RetryMaxDelaySeconds,
        int MaxAttempts,
        int DispatchRecoveryDelaySeconds,
        int CommandTimeoutSeconds)
    {
        internal static ReaperPolicy Capture(AgentCommitRetentionOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            var policy = new ReaperPolicy(
                options.Enabled, options.PollIntervalSeconds, options.BatchSize, options.QueryPageSize,
                options.RetryBaseDelaySeconds, options.RetryMaxDelaySeconds, options.MaxAttempts,
                options.DispatchRecoveryDelaySeconds, options.CommandTimeoutSeconds);

            // Validate the captured values (not the mutable source), including disabled
            // instances and direct construction outside the Host's options validation.
            if (policy.PollIntervalSeconds is < 1 or > 3_600)
                throw new ArgumentOutOfRangeException(nameof(options.PollIntervalSeconds));
            if (policy.BatchSize is < 1 or > 5_000)
                throw new ArgumentOutOfRangeException(nameof(options.BatchSize));
            if (policy.QueryPageSize is < 1 or > AgentCommitRetentionOptions.SqlMaximumPageSize)
                throw new ArgumentOutOfRangeException(nameof(options.QueryPageSize));
            if (policy.QueryPageSize > policy.BatchSize)
                throw new ArgumentException("QueryPageSize must not exceed BatchSize.", nameof(options));
            if (policy.RetryBaseDelaySeconds is < 1 or > 3_600)
                throw new ArgumentOutOfRangeException(nameof(options.RetryBaseDelaySeconds));
            if (policy.RetryMaxDelaySeconds < policy.RetryBaseDelaySeconds || policy.RetryMaxDelaySeconds > 86_400)
                throw new ArgumentOutOfRangeException(nameof(options.RetryMaxDelaySeconds));
            if (policy.MaxAttempts is < 1 or > 1_000)
                throw new ArgumentOutOfRangeException(nameof(options.MaxAttempts));
            if (policy.DispatchRecoveryDelaySeconds is < 1 or > 86_400)
                throw new ArgumentOutOfRangeException(nameof(options.DispatchRecoveryDelaySeconds));
            if (policy.CommandTimeoutSeconds is < 1 or > 300)
                throw new ArgumentOutOfRangeException(nameof(options.CommandTimeoutSeconds));
            if (policy.DispatchRecoveryDelaySeconds <= policy.CommandTimeoutSeconds)
                throw new ArgumentException("DispatchRecoveryDelaySeconds must exceed CommandTimeoutSeconds.", nameof(options));
            return policy;
        }
    }

    internal static int CompareCursors(RetainedGitReferenceCursor left, RetainedGitReferenceCursor right)
    {
        var timestamp = left.ReadyAt.CompareTo(right.ReadyAt);
        return timestamp != 0 ? timestamp : left.RetentionId.CompareTo(right.RetentionId);
    }

    private static string ToMetricOutcome(ReconcileOutcome outcome) => outcome switch
    {
        ReconcileOutcome.Completed => "deleted",
        ReconcileOutcome.Missing => "already-missing",
        ReconcileOutcome.Retried => "retry-scheduled",
        ReconcileOutcome.ManualRecovery => "manual-recovery",
        ReconcileOutcome.Conflict => "claim-conflict",
        _ => "unknown"
    };

    private static void TryLog(Action diagnostic)
    {
        try
        {
            diagnostic();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            // Diagnostic provider failures (including provider-owned cancellation) must not
            // skip durable recovery, starve later candidates or fault the hosted sweep.
            // Never include store/Git work here or recursively log this failure. This guard
            // isolates exceptions only; a non-cooperative synchronous logger may still block.
        }
    }

    private static void RecordOutcome(string outcome) =>
        AgentDiagnostics.TryRecordCommitRetentionReaperOutcome(outcome);

    private sealed record ApprovalDeletionAdmission(
        string RepositoryRoot,
        string? ManualRecoveryFailureCode);

    private enum ReconcileOutcome
    {
        Completed,
        Missing,
        Retried,
        ManualRecovery,
        Conflict
    }
}
