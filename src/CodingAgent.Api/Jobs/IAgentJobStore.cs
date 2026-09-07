using CodingAgent.Api.Configuration;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.Api.Jobs;

/// <summary>后台任务快照、事件和可选分布式租约的持久化边界。</summary>
public interface IAgentJobStore
{
    bool SupportsDistributedLeases => false;
    bool SupportsDurableCancellationIdempotency => false;
    bool SupportsDurableDecisionIdempotency => false;

    Task InitializeAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Loads only the snapshots needed to reconstruct process-local startup state. Durable stores may
    /// omit terminal history because individual jobs remain available through <see cref="LoadJobAsync"/>.
    /// </summary>
    Task<IReadOnlyList<AgentJobSnapshot>> LoadStartupAsync(CancellationToken cancellationToken) =>
        LoadAsync(cancellationToken);

    Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken);

    async Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken) =>
        (await LoadAsync(cancellationToken)).FirstOrDefault(snapshot => snapshot.Job.JobId == jobId);

    async Task<IReadOnlyList<AgentJobEvent>> LoadEventsAsync(
        Guid jobId,
        long afterSequence,
        CancellationToken cancellationToken) =>
        (await LoadJobAsync(jobId, cancellationToken))?.Events
            .Where(item => item.Sequence > afterSequence)
            .ToArray() ?? [];

    /// <summary>
    /// Reads one bounded ascending event page. Stores with server-side paging should override this
    /// method so large historical trajectories never have to be materialized before truncation.
    /// </summary>
    async Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken)
    {
        if (maxCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Event page size must be positive.");

        return (await LoadEventsAsync(jobId, afterSequence, cancellationToken))
            .OrderBy(item => item.Sequence)
            .Take(maxCount)
            .ToArray();
    }

    /// <summary>
    /// Reads one bounded event page only when the durable job belongs to the supplied stable owner.
    /// Durable stores should override this method so the owner predicate and page read share one
    /// server-side query rather than exposing an owner-check/read time-of-check gap.
    /// </summary>
    async Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        AgentResourceOwner owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (maxCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Event page size must be positive.");

        var snapshot = await LoadJobAsync(jobId, cancellationToken);
        if (snapshot is null || snapshot.Owner != owner) return [];
        return await LoadEventPageAsync(jobId, afterSequence, maxCount, cancellationToken);
    }

    async Task<bool> TryCreateAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        CancellationToken cancellationToken)
    {
        await SaveAsync(snapshot, cancellationToken);
        return true;
    }
    async Task<AgentJobCreateResult> TryCreateIdempotentAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        CancellationToken cancellationToken)
    {
        if (snapshot.Idempotency is not null)
            throw new NotSupportedException($"{GetType().Name} does not implement atomic idempotent job creation.");
        if (snapshot.Job.ParentJobId is not null)
        {
            throw new NotSupportedException(
                $"{GetType().Name} does not implement atomic retry successor creation.");
        }

        return await TryCreateAsync(snapshot, maxActiveJobs, cancellationToken)
            ? AgentJobCreateResult.Created(snapshot)
            : AgentJobCreateResult.CapacityExceeded();
    }

    async Task<AgentJobCreateResult> TryCreateIdempotentAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        int maxAttemptsPerLineage,
        CancellationToken cancellationToken)
    {
        if (maxAttemptsPerLineage <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxAttemptsPerLineage));
        if (snapshot.Job.ParentJobId is not null)
        {
            throw new NotSupportedException(
                $"{GetType().Name} does not implement policy-aware atomic retry creation.");
        }

        return await TryCreateIdempotentAsync(snapshot, maxActiveJobs, cancellationToken);
    }

    /// <summary>
    /// Atomically performs stable create arbitration, acquires one process-local admission
    /// reservation, and persists the new job. Non-durable stores used by AgentJobManager must
    /// override this method so a persisted queued job can never exist without a matching local slot.
    /// </summary>
    Task<AgentJobCreateResult> TryCreateIdempotentWithAdmissionAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        int maxAttemptsPerLineage,
        AgentJobCreateAdmissionReservation admission,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not implement coordinated local admission and job creation.");


    Task<AgentJobLease?> TryClaimNextAsync(
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken) =>
        Task.FromResult<AgentJobLease?>(null);
    Task<AgentJobLease?> TryBeginDecisionAsync(
        AgentJobSnapshot snapshot,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken) =>
        Task.FromResult<AgentJobLease?>(null);
    Task<bool> TrySubmitDecisionAsync(
        AgentJobSnapshot snapshot,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);

    Task<AgentJobDecisionStoreResult> SubmitDecisionAsync(
        AgentJobDecisionSubmission submission,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not implement durable approve/reject idempotency.");

    Task<AgentJobLease?> TryClaimDecisionAsync(
        Guid jobId,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken) =>
        Task.FromResult<AgentJobLease?>(null);

    Task<AgentJobLease?> TryClaimNextDecisionAsync(
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken) =>
        Task.FromResult<AgentJobLease?>(null);

    Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(
        Guid jobId,
        string leaseOwner,
        long fencingToken,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken) =>
        Task.FromResult(AgentJobLeaseRenewalStatus.Lost);

    async Task<bool> SaveLeasedAsync(
        AgentJobSnapshot snapshot,
        string leaseOwner,
        long fencingToken,
        bool releaseLease,
        CancellationToken cancellationToken)
    {
        await SaveAsync(snapshot, cancellationToken);
        return true;
    }

    /// <summary>
    /// Atomically creates or replays one exact command approval request, persists the command wait
    /// snapshot/event, and releases the active execution lease. Durable stores must fence this
    /// transition against the supplied journal lease; the default implementation fails closed.
    /// </summary>
    Task<AgentCommandApprovalSuspensionResult> SuspendForCommandApprovalAsync(
        AgentJobSnapshot snapshot,
        AgentJournalExecutionLease lease,
        AgentCommandApprovalSuspension request,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not implement atomic durable command approval suspension.");

    Task<bool> RequestCancellationAsync(Guid jobId, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    async Task<AgentJobCancellationResult> RequestCancellationAsync(
        Guid jobId,
        AgentJobCancellationIdempotency? idempotency,
        CancellationToken cancellationToken)
    {
        if (idempotency is not null)
        {
            throw new NotSupportedException(
                $"{GetType().Name} does not implement durable cancellation idempotency.");
        }

        return await RequestCancellationAsync(jobId, cancellationToken)
            ? AgentJobCancellationResult.Accepted()
            : AgentJobCancellationResult.TerminalReplay();
    }


    /// <summary>
    /// Atomically requests cancellation only when the durable job belongs to the supplied stable
    /// owner. Production durable stores must override this boundary so missing and cross-owner jobs
    /// converge to the same NotFound/idempotency transaction without a preflight existence leak.
    /// </summary>
    async Task<AgentJobCancellationResult> RequestCancellationAsync(
        Guid jobId,
        AgentResourceOwner owner,
        AgentJobCancellationIdempotency? idempotency,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var snapshot = await LoadJobAsync(jobId, cancellationToken);
        if (snapshot is null || snapshot.Owner != owner)
            return AgentJobCancellationResult.NotFound();
        return await RequestCancellationAsync(jobId, idempotency, cancellationToken);
    }
}

public sealed record AgentJobDecisionSubmission(
    Guid JobId,
    AgentResourceOwner Owner,
    AgentJobDecisionIdempotency Idempotency,
    AgentJobSnapshot? Candidate);

public enum AgentJobDecisionDisposition
{
    Submitted = 0,
    ExactReplay = 1,
    NotFound = 2,
    DecisionConflict = 3,
    IdempotencyConflict = 4
}

public sealed record AgentJobDecisionStoreResult(
    AgentJobDecisionDisposition Disposition,
    AgentJobSnapshot? Snapshot = null)
{
    public static AgentJobDecisionStoreResult Submitted(AgentJobSnapshot snapshot) =>
        new(AgentJobDecisionDisposition.Submitted, snapshot);
    public static AgentJobDecisionStoreResult ExactReplay(AgentJobSnapshot snapshot) =>
        new(AgentJobDecisionDisposition.ExactReplay, snapshot);
    public static AgentJobDecisionStoreResult NotFound() =>
        new(AgentJobDecisionDisposition.NotFound);
    public static AgentJobDecisionStoreResult DecisionConflict(AgentJobSnapshot? snapshot = null) =>
        new(AgentJobDecisionDisposition.DecisionConflict, snapshot);
    public static AgentJobDecisionStoreResult IdempotencyConflict() =>
        new(AgentJobDecisionDisposition.IdempotencyConflict);
}

public sealed record AgentJobDecisionSubmissionResult(
    AgentRunJob? Job,
    AgentJobDecisionDisposition Disposition)
{
    public bool Replayed => Disposition == AgentJobDecisionDisposition.ExactReplay;
}

/// <summary>Only caller-key and canonical request SHA-256 digests cross the durable boundary.</summary>
public sealed record AgentJobCancellationIdempotency(string KeyHash, string RequestHash);

public enum AgentJobCancellationDisposition
{
    Accepted = 0,
    ExactReplay = 1,
    NotFound = 2,
    TerminalReplay = 3
}

public sealed record AgentJobCancellationResult(
    AgentJobCancellationDisposition Disposition,
    Guid? RequestId = null,
    AgentJobStatus? JobStatus = null,
    DateTimeOffset? JobUpdatedAt = null)
{
    public bool WasAccepted => Disposition == AgentJobCancellationDisposition.Accepted;
    public bool IsExactReplay => Disposition == AgentJobCancellationDisposition.ExactReplay;

    public static AgentJobCancellationResult Accepted(
        Guid? requestId = null,
        AgentJobStatus? jobStatus = null,
        DateTimeOffset? jobUpdatedAt = null) =>
        new(AgentJobCancellationDisposition.Accepted, requestId, jobStatus, jobUpdatedAt);

    public static AgentJobCancellationResult ExactReplay(
        Guid? requestId = null,
        AgentJobStatus? jobStatus = null,
        DateTimeOffset? jobUpdatedAt = null) =>
        new(AgentJobCancellationDisposition.ExactReplay, requestId, jobStatus, jobUpdatedAt);

    public static AgentJobCancellationResult NotFound() =>
        new(AgentJobCancellationDisposition.NotFound);

    public static AgentJobCancellationResult TerminalReplay(
        Guid? requestId = null,
        AgentJobStatus? jobStatus = null,
        DateTimeOffset? jobUpdatedAt = null) =>
        new(AgentJobCancellationDisposition.TerminalReplay, requestId, jobStatus, jobUpdatedAt);
}

public sealed record AgentJobCancellationSubmissionResult(
    AgentRunJob? Job,
    AgentJobCancellationDisposition Disposition)
{
    public bool Replayed => Disposition == AgentJobCancellationDisposition.ExactReplay;
}

public enum AgentJobCreateDisposition
{
    Created,
    Replayed,
    Conflict,
    SuccessorExists,
    RetryAttemptLimitExceeded,
    CapacityExceeded,
    AdmissionDenied,
    LocalAdmissionUnavailable
}

/// <summary>
/// One-shot bridge between a non-durable store's atomic create lock and the manager's process-local
/// capacity semaphore. The store acquires it only after replay/conflict/topology/policy/capacity
/// arbitration, and releases it if persistence does not commit.
/// </summary>
public sealed class AgentJobCreateAdmissionReservation
{
    private readonly Func<bool> _tryAcquire;
    private readonly Action _release;
    private int _attempted;
    private int _held;

    public AgentJobCreateAdmissionReservation(Func<bool> tryAcquire, Action release)
    {
        _tryAcquire = tryAcquire ?? throw new ArgumentNullException(nameof(tryAcquire));
        _release = release ?? throw new ArgumentNullException(nameof(release));
    }

    public bool IsHeld => Volatile.Read(ref _held) == 1;

    public bool TryAcquire()
    {
        if (Interlocked.Exchange(ref _attempted, 1) != 0)
            throw new InvalidOperationException("A local job-create admission reservation is one-shot.");
        if (!_tryAcquire()) return false;
        Volatile.Write(ref _held, 1);
        return true;
    }

    public void Release()
    {
        if (Interlocked.Exchange(ref _held, 0) == 1)
            _release();
    }
}

public sealed record AgentJobCreateResult(
    AgentJobCreateDisposition Disposition,
    AgentJobSnapshot? Snapshot = null)
{
    public static AgentJobCreateResult Created(AgentJobSnapshot snapshot) =>
        new(AgentJobCreateDisposition.Created, snapshot);
    public static AgentJobCreateResult Replayed(AgentJobSnapshot snapshot) =>
        new(AgentJobCreateDisposition.Replayed, snapshot);
    public static AgentJobCreateResult Conflict() => new(AgentJobCreateDisposition.Conflict);
    public static AgentJobCreateResult SuccessorExists(AgentJobSnapshot snapshot) =>
        new(AgentJobCreateDisposition.SuccessorExists, snapshot);
    public static AgentJobCreateResult RetryAttemptLimitExceeded() =>
        new(AgentJobCreateDisposition.RetryAttemptLimitExceeded);
    public static AgentJobCreateResult CapacityExceeded() => new(AgentJobCreateDisposition.CapacityExceeded);
    public static AgentJobCreateResult AdmissionDenied() => new(AgentJobCreateDisposition.AdmissionDenied);
    public static AgentJobCreateResult LocalAdmissionUnavailable() =>
        new(AgentJobCreateDisposition.LocalAdmissionUnavailable);
}

/// <summary>SQL Worker 对一个任务的独占、带 fencing token 的限时所有权。</summary>
public sealed record AgentJobLease(
    AgentJobSnapshot Snapshot,
    string LeaseOwner,
    long FencingToken,
    DateTimeOffset LeaseExpiresAt,
    bool CancellationRequested);

public enum AgentJobLeaseRenewalStatus
{
    Renewed,
    CancellationRequested,
    Lost
}

/// <summary>
/// Safe metadata required to create one durable command approval request. Raw argv, workspace
/// paths, and environment values are deliberately absent; only canonical identities and digests
/// may cross the job-store boundary.
/// </summary>
public sealed record AgentCommandApprovalSuspension
{
    public AgentCommandApprovalSuspension(
        Guid approvalId,
        Guid operationId,
        short projectScopeSchemaVersion,
        string projectScopeSha256,
        DurableCommandApprovalBinding binding,
        TimeSpan approvalDuration,
        string requestReasonCode,
        string actorSha256,
        string idempotencyKeySha256,
        string? ticketSha256 = null)
    {
        if (approvalId == Guid.Empty)
            throw new ArgumentException("ApprovalId cannot be empty.", nameof(approvalId));
        if (operationId == Guid.Empty)
            throw new ArgumentException("OperationId cannot be empty.", nameof(operationId));
        if (projectScopeSchemaVersion != AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion)
            throw new ArgumentOutOfRangeException(nameof(projectScopeSchemaVersion));
        if (!AgentCommandApprovalOperatorOptions.IsCanonicalLowerSha256(projectScopeSha256))
            throw new ArgumentException("ProjectScopeSha256 must be a canonical lowercase SHA-256.", nameof(projectScopeSha256));
        if (approvalDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(approvalDuration), "Approval duration must be positive.");

        ApprovalId = approvalId;
        OperationId = operationId;
        ProjectScopeSchemaVersion = projectScopeSchemaVersion;
        ProjectScopeSha256 = projectScopeSha256;
        Binding = binding ?? throw new ArgumentNullException(nameof(binding));
        ApprovalDuration = approvalDuration;
        RequestReasonCode = ValidateReasonCode(requestReasonCode, nameof(requestReasonCode));
        ActorSha256 = ValidateSha256(actorSha256, nameof(actorSha256));
        IdempotencyKeySha256 = ValidateSha256(idempotencyKeySha256, nameof(idempotencyKeySha256));
        TicketSha256 = ticketSha256 is null ? null : ValidateSha256(ticketSha256, nameof(ticketSha256));
    }

    public Guid ApprovalId { get; }
    public Guid OperationId { get; }
    public short ProjectScopeSchemaVersion { get; }
    public string ProjectScopeSha256 { get; }
    public DurableCommandApprovalBinding Binding { get; }
    public TimeSpan ApprovalDuration { get; }
    public string RequestReasonCode { get; }
    public string ActorSha256 { get; }
    public string IdempotencyKeySha256 { get; }
    public string? TicketSha256 { get; }

    private static string ValidateReasonCode(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (value.Length is < 1 or > 128 || value.Any(character =>
                character is not (>= 'a' and <= 'z') and
                not (>= '0' and <= '9') and
                not '.' and not '_' and not ':' and not '-'))
        {
            throw new ArgumentException(
                "Approval reason codes must be canonical and at most 128 characters.",
                parameterName);
        }
        return value;
    }

    private static string ValidateSha256(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (value.Length != 64 || value.Any(character =>
                character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
        {
            throw new ArgumentException(
                "Approval digests must be canonical lowercase SHA-256 values.",
                parameterName);
        }
        return value;
    }
}

public sealed record AgentCommandApprovalSuspensionResult(
    Guid ApprovalId,
    Guid OperationId,
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt,
    bool IdempotentReplay);

public sealed class AgentJobLeaseLostException(Guid jobId, long fencingToken)
    : InvalidOperationException($"Agent job {jobId} lease/fencing token {fencingToken} is no longer valid.");
