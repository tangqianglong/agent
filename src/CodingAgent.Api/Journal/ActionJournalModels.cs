namespace CodingAgent.Api.Journal;

public enum RunAttemptStatus : byte
{
    Running = 0,
    Succeeded = 1,
    Failed = 2,
    ManualRecovery = 3,
    Cancelled = 4
}

public enum NodeExecutionStatus : byte
{
    Prepared = 0,
    Running = 1,
    Verified = 2,
    Failed = 3,
    ManualRecovery = 4,
    Cancelled = 5
}

public enum ActionOperationStatus : byte
{
    Prepared = 0,
    Dispatched = 1,
    Observed = 2,
    Verified = 3,
    Failed = 4,
    ManualRecovery = 5
}

public enum ActionReplayClass : byte
{
    Never = 0,
    VerifyThenRetry = 1,
    ReplaySafe = 2
}

public sealed record ActionJournalLease(
    Guid JobId,
    string LeaseOwner,
    long FencingToken,
    string WorkerVersion,
    string OrchestratorVersion);

public sealed record RunAttemptDefinition(
    Guid RunAttemptId,
    int AttemptNo,
    Guid RunId,
    string InputHash,
    string OrchestratorVersion,
    string MinimumWorkerVersion,
    short JournalSchemaVersion = 1,
    short? WriterArtifactSchemaVersion = null,
    string? WriterArtifactSha256 = null)
{
    /// <summary>
    /// Requested wall-clock budget used only when the durable run attempt is first inserted.
    /// Attaching an existing attempt always returns its frozen SQL deadline and never recomputes it.
    /// The compatibility default preserves existing callers until the job host passes its configured value.
    /// </summary>
    public int MaxRunDurationSeconds { get; init; } = 3600;
}

public sealed record RunAttemptLlmBudget(
    int MaxLlmDispatches,
    long MaxLlmInputTokens,
    long MaxLlmOutputTokens,
    long MaxLlmTotalTokens);

public sealed record RunAttemptHandle(
    Guid RunAttemptId,
    Guid JobId,
    int AttemptNo,
    Guid RunId,
    RunAttemptStatus Status,
    RunAttemptStatus? FinalizationTargetStatus = null)
{
    /// <summary>SQL Server start time frozen with the durable deadline.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>Immutable SQL Server deadline frozen when the run attempt is first inserted.</summary>
    public DateTimeOffset? DeadlineAt { get; init; }

    /// <summary>
    /// Authoritative whole-second budget reconstructed from the persisted StartedAt and DeadlineAt values.
    /// SQL-backed handles reject non-integral or out-of-range persisted durations instead of rounding.
    /// </summary>
    public int? MaxRunDurationSeconds { get; init; }

    /// <summary>SQL Server UTC time observed by the statement returning this handle.</summary>
    public DateTimeOffset? ServerNow { get; init; }

    /// <summary>
    /// SQL-authoritative LLM budget when token-accounting version 1 has already been frozen.
    /// Null means the clean version-0 state: the first authorized dispatch must atomically freeze it.
    /// </summary>
    public RunAttemptLlmBudget? FrozenLlmBudget { get; init; }
}

public sealed record RunAttemptFinalization(RunAttemptStatus TargetStatus);
public sealed record RunAttemptTransition(RunAttemptStatus TargetStatus);

/// <summary>
/// Result of fencing and terminalizing unfinished physical action operations before a run attempt
/// is allowed to become terminal. A Prepared operation is known not to have crossed the dispatch
/// boundary and can therefore fail deterministically. Dispatched and Observed operations retain
/// possible or unverified side-effect evidence and are quarantined for manual recovery.
/// </summary>
public sealed record RunAttemptActionConvergence(
    int PreparedFailedCount,
    int DispatchedManualRecoveryCount,
    int ObservedManualRecoveryCount,
    int ExistingFinalizationFailureCount,
    int ExistingManualRecoveryCount)
{
    public int NewlyTerminalizedCount =>
        PreparedFailedCount + DispatchedManualRecoveryCount + ObservedManualRecoveryCount;

    public int ManualRecoveryCount =>
        DispatchedManualRecoveryCount + ObservedManualRecoveryCount + ExistingManualRecoveryCount;

    public bool RequiresManualRecovery(RunAttemptStatus requestedTargetStatus) =>
        ManualRecoveryCount > 0 ||
        requestedTargetStatus == RunAttemptStatus.Succeeded &&
        (PreparedFailedCount > 0 || ExistingFinalizationFailureCount > 0);
}

/// <summary>
/// Result of terminalizing unfinished durable LLM operations after a RunAttempt finalization
/// target has been frozen. Prepared operations are known not to have crossed the provider
/// dispatch boundary and are failed deterministically. Dispatched and RawObserved operations
/// retain an unknown provider outcome or unverified response and therefore require quarantine.
/// </summary>
public sealed record RunAttemptLlmOperationConvergence(
    int PreparedFailedCount,
    int DispatchedManualRecoveryCount,
    int RawObservedManualRecoveryCount,
    int ExistingFinalizationFailureCount,
    int ExistingManualRecoveryCount)
{
    public int NewlyTerminalizedCount =>
        PreparedFailedCount + DispatchedManualRecoveryCount + RawObservedManualRecoveryCount;

    public int ManualRecoveryCount =>
        DispatchedManualRecoveryCount + RawObservedManualRecoveryCount + ExistingManualRecoveryCount;

    public bool RequiresManualRecovery(RunAttemptStatus requestedTargetStatus) =>
        ManualRecoveryCount > 0 ||
        requestedTargetStatus == RunAttemptStatus.Succeeded &&
        (PreparedFailedCount > 0 || ExistingFinalizationFailureCount > 0);
}
/// <summary>
/// Result of terminalizing unfinished durable Developer sessions after a RunAttempt finalization
/// target has been frozen. Prepared sessions have not materialized a physical candidate and are
/// aborted deterministically. Materialized sessions may contain uncommitted filesystem effects and
/// therefore require manual recovery.
/// </summary>
public sealed record RunAttemptDeveloperSessionConvergence(
    int PreparedAbortedCount,
    int MaterializedManualRecoveryCount,
    int ExistingFinalizationAbortCount,
    int ExistingManualRecoveryCount)
{
    public int NewlyTerminalizedCount =>
        PreparedAbortedCount + MaterializedManualRecoveryCount;

    public int ManualRecoveryCount =>
        MaterializedManualRecoveryCount + ExistingManualRecoveryCount;

    public bool RequiresManualRecovery(RunAttemptStatus requestedTargetStatus) =>
        ManualRecoveryCount > 0 ||
        requestedTargetStatus == RunAttemptStatus.Succeeded &&
        (PreparedAbortedCount > 0 || ExistingFinalizationAbortCount > 0);
}

public sealed record NodeExecutionDefinition(
    Guid NodeExecutionId,
    Guid RunAttemptId,
    string NodeKey,
    string NodeType,
    string InputHash,
    string HandlerVersion,
    short SchemaVersion = 1,
    int NodeAttemptNo = 1);

public sealed record NodeExecutionHandle(
    Guid NodeExecutionId,
    Guid RunAttemptId,
    string NodeKey,
    NodeExecutionStatus Status);

public sealed record ActionOperationDefinition(
    Guid OperationId,
    Guid NodeExecutionId,
    string ActionKey,
    string ActionType,
    ActionReplayClass ReplayClass,
    string InputHash,
    string HandlerVersion,
    short SchemaVersion = 1,
    string? InputRef = null);

public sealed record ActionOperationHandle(
    Guid OperationId,
    Guid NodeExecutionId,
    ActionOperationStatus Status,
    int DispatchCount,
    int EventSequence);

public sealed class ActionOperationTransition
{
    public required ActionOperationStatus TargetStatus { get; init; }
    public string? ExternalIdentity { get; init; }
    public string? OutputHash { get; init; }
    public string? OutputRef { get; init; }
    public string? VerificationHash { get; init; }
    public string? VerificationRef { get; init; }
    public string? FailureClass { get; init; }
    public string? RetryDisposition { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorRef { get; init; }
    public string? PublicSummary { get; init; }
    public string? PayloadHash { get; init; }
    public string? PayloadRef { get; init; }
}

public sealed record VerifiedActionOutput(
    Guid OperationId,
    string OutputHash,
    string? OutputRef,
    string VerificationHash,
    string? VerificationRef);

public sealed record ActionOperationEvent(
    long JournalEventId,
    Guid JobId,
    Guid RunAttemptId,
    Guid NodeExecutionId,
    Guid OperationId,
    int OperationSequence,
    string EventType,
    ActionOperationStatus? FromStatus,
    ActionOperationStatus ToStatus,
    string WorkerId,
    string WorkerVersion,
    long FencingToken,
    DateTimeOffset CreatedAt);

public sealed class ActionJournalLeaseRejectedException(string message) : InvalidOperationException(message);

public sealed class ActionJournalDeadlineExceededException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public sealed class ActionJournalDeterminismException(string message) : InvalidOperationException(message);

public sealed class ActionJournalTransitionException(string message) : InvalidOperationException(message);

public sealed class ActionJournalIntegrityException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public sealed class ActionJournalVersionIncompatibilityException(string message) : InvalidOperationException(message);

public sealed class ActionJournalUnknownDispatchException(string message) : InvalidOperationException(message);
