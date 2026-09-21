using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Application.Abstractions;

/// <summary>
/// Durable source-integration phases. States ending in <see cref="Committed"/>,
/// <see cref="Completed"/>, <see cref="RolledBack"/>, or <see cref="ManualRecovery"/> are terminal.
/// </summary>
public enum SourceIntegrationState : short
{
    Prepared = 0,
    PatchApplying = 1,
    PatchApplied = 2,
    Validating = 3,
    Validated = 4,
    Committing = 5,
    Committed = 6,
    RollingBack = 7,
    RolledBack = 8,
    ManualRecovery = 9,
    Completed = 10,
    CommitObjectCreating = 11,
    RefUpdatePending = 12
}

/// <summary>
/// Immutable identity and deterministic input for integrating one patch set into one source
/// incarnation. Every hash is a lowercase SHA-256 value and is frozen at creation time.
/// </summary>
public sealed record SourceIntegrationDefinition
{
    public required Guid JobId { get; init; }
    public required Guid RunId { get; init; }
    public required Guid RunAttemptId { get; init; }
    public required int AttemptNo { get; init; }
    public required Guid SourceId { get; init; }
    public required Guid SourceGeneration { get; init; }
    public required string PreTreeHash { get; init; }
    public required string PostTreeHash { get; init; }
    public required string PatchSetHash { get; init; }
    public bool CommitRequested { get; init; }
    public string? BaseCommitSha { get; init; }
    public string? TargetReferenceName { get; init; }
}

/// <summary>
/// Complete deterministic payload for one state transition. The embedded lease must exactly match
/// the separately supplied execution lease, preventing a payload created under one fence from being
/// replayed under another fence. Side-effect completion states carry verifiable tree, validation,
/// and commit evidence. Exact retries are idempotent; altered retries are rejected.
/// </summary>
public sealed record SourceIntegrationTransition
{
    public required SourceIntegrationDefinition Definition { get; init; }
    public required AgentJournalExecutionLease Lease { get; init; }
    public required SourceIntegrationState ExpectedState { get; init; }
    public required SourceIntegrationState TargetState { get; init; }
    public string? ObservedTreeHash { get; init; }
    public string? ValidationHash { get; init; }
    public string? CommitSha { get; init; }
    public string? ReasonCode { get; init; }
}

/// <summary>
/// Durable checkpoint for one source-integration operation. LastLease captures the full lease, not
/// only its fencing token, so same-fence owner or protocol drift fails closed.
/// </summary>
public sealed record SourceIntegrationSnapshot
{
    public required SourceIntegrationDefinition Definition { get; init; }
    public required SourceIntegrationState State { get; init; }
    public required AgentJournalExecutionLease LastLease { get; init; }
    public required long Revision { get; init; }
    public SourceIntegrationTransition? LastTransition { get; init; }
    public string? PatchAppliedTreeHash { get; init; }
    public string? ValidationHash { get; init; }
    public string? CommitSha { get; init; }
    public string? RollbackTreeHash { get; init; }
    public string? CompletionTreeHash { get; init; }
    public string? ManualRecoveryReason { get; init; }
    public string? ManualRecoveryObservedTreeHash { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }

    public string LastLeaseOwner => LastLease.LeaseOwner;
    public long LastFencingToken => LastLease.FencingToken;
}

/// <summary>
/// Fenced persistence boundary for source integration. A higher fencing token must first acquire an
/// existing checkpoint before it can transition it. Implementations must compare immutable
/// definitions and transition payloads with ordinal, byte-for-byte semantics.
/// </summary>
public interface ISourceIntegrationJournal
{
    bool IsDurable { get; }

    Task<SourceIntegrationSnapshot> GetOrCreateAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationDefinition definition,
        CancellationToken cancellationToken = default);

    Task<SourceIntegrationSnapshot> AcquireAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationDefinition definition,
        CancellationToken cancellationToken = default);

    Task<SourceIntegrationSnapshot> TransitionAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationTransition transition,
        CancellationToken cancellationToken = default);

    Task<SourceIntegrationSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationTransition transition,
        CancellationToken cancellationToken = default);
}

public class SourceIntegrationJournalException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public sealed class SourceIntegrationDeterminismException(string message, Exception? innerException = null)
    : SourceIntegrationJournalException(message, innerException);

public sealed class SourceIntegrationConcurrencyException(string message, Exception? innerException = null)
    : SourceIntegrationJournalException(message, innerException);

public sealed class SourceIntegrationTransitionException(string message, Exception? innerException = null)
    : SourceIntegrationJournalException(message, innerException);

public sealed class SourceIntegrationRevisionExhaustedException(Exception? innerException = null)
    : SourceIntegrationJournalException(PublicMessage, innerException)
{
    public const string FailureCode = "source_integration_revision_exhausted";
    public const string PublicMessage =
        "The persisted source integration revision capacity is exhausted.";
}

public sealed class SourceIntegrationManualRecoveryException(string message, Exception? innerException = null)
    : DurableOperationException(message, innerException);

