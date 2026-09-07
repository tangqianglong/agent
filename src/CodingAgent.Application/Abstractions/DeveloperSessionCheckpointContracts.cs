using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Application.Abstractions;

public enum DeveloperSessionCheckpointState : byte
{
    Prepared = 0,
    Materialized = 1,
    Completed = 2,
    ManualRecovery = 3,
    Aborted = 4
}

/// <summary>
/// Durable logical identity for one Developer candidate session. Physical worker paths and source
/// content are intentionally excluded: takeover reconstructs into a new isolated physical copy.
/// </summary>
public sealed record DeveloperSessionCheckpointDefinition
{
    public required Guid JobId { get; init; }
    public required Guid RunId { get; init; }
    public required Guid RunAttemptId { get; init; }
    public required int AttemptNo { get; init; }
    public required Guid SessionId { get; init; }
    public required Guid SessionGeneration { get; init; }
    public required Guid ParentWorkspaceId { get; init; }
    public required Guid ParentWorkspaceGeneration { get; init; }
    public required string NodeKeyHash { get; init; }
    public required string ParentBaselineFingerprint { get; init; }
    public required short FingerprintSchemaVersion { get; init; }
    public required DurableToolSessionContract? ToolSessionContract { get; init; }
}

/// <summary>
/// Immutable serialized result committed atomically with the Completed checkpoint transition.
/// PatchPayload is private recovery data and must never be copied to public events or telemetry.
/// </summary>
public sealed record DeveloperSessionCompletionArtifact
{
    public required short SchemaVersion { get; init; }
    public required string PatchPayload { get; init; }
    public required string PatchHash { get; init; }
}

public sealed record DeveloperSessionCheckpointSnapshot
{
    public required DeveloperSessionCheckpointDefinition Definition { get; init; }
    public required DeveloperSessionCheckpointState State { get; init; }
    public required string LastLeaseOwner { get; init; }
    public required long LastFencingToken { get; init; }
    public DeveloperSessionCompletionArtifact? CompletionArtifact { get; init; }
    public string? ManualRecoveryReason { get; init; }
    public string? TerminationReason { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Fenced checkpoint for a logical Developer session baseline. The store never persists a physical
/// session directory. A new worker must materialize a fresh copy and replay verified side effects.
/// </summary>
public interface IDeveloperSessionCheckpointStore
{
    bool IsDurabilityEnabled { get; }

    Task<DeveloperSessionCheckpointSnapshot?> GetExistingAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken = default);

    Task<DeveloperSessionCheckpointSnapshot> GetOrCreateAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionCheckpointDefinition definition,
        CancellationToken cancellationToken = default);

    Task<DeveloperSessionCheckpointSnapshot> MarkMaterializedAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken = default);

    Task<DeveloperSessionCheckpointSnapshot> MarkCompletedAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        DeveloperSessionCompletionArtifact artifact,
        CancellationToken cancellationToken = default);

    Task<DeveloperSessionCheckpointSnapshot> MarkAbortedAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        string reasonCode,
        CancellationToken cancellationToken = default);

    Task<DeveloperSessionCheckpointSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        string reasonCode,
        CancellationToken cancellationToken = default);
}

public sealed class DisabledDeveloperSessionCheckpointStore : IDeveloperSessionCheckpointStore
{
    public static DisabledDeveloperSessionCheckpointStore Instance { get; } = new();

    public bool IsDurabilityEnabled => false;

    private DisabledDeveloperSessionCheckpointStore() { }

    public Task<DeveloperSessionCheckpointSnapshot?> GetExistingAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<DeveloperSessionCheckpointSnapshot> GetOrCreateAsync(AgentJournalExecutionLease lease, DeveloperSessionCheckpointDefinition definition, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<DeveloperSessionCheckpointSnapshot> MarkMaterializedAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<DeveloperSessionCheckpointSnapshot> MarkCompletedAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, DeveloperSessionCompletionArtifact artifact, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<DeveloperSessionCheckpointSnapshot> MarkAbortedAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, string reasonCode, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<DeveloperSessionCheckpointSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, string reasonCode, CancellationToken cancellationToken = default) =>
        throw Disabled();

    private static InvalidOperationException Disabled() =>
        new("Durable Developer session checkpointing is disabled for this host.");
}

public class DeveloperSessionCheckpointException(string message, Exception? innerException = null)
    : DurableOperationException(message, innerException);

public sealed class DeveloperSessionCheckpointConcurrencyException(string message)
    : DeveloperSessionCheckpointException(message);

public sealed class DeveloperSessionCompletionArtifactIntegrityException(string message, Exception? innerException = null)
    : DeveloperSessionCheckpointException(message, innerException);

public sealed class DeveloperToolSessionContractIntegrityException(string message, Exception? innerException = null)
    : DeveloperSessionCheckpointException(message, innerException);

public sealed class DeveloperToolSessionContractCompatibilityException(string message)
    : DeveloperSessionCheckpointException(message);

public sealed class DeveloperSessionBaselineDriftException(
    string expectedFingerprint,
    string actualFingerprint)
    : DeveloperSessionCheckpointException(
        $"Developer parent workspace baseline drifted: expected {expectedFingerprint}, actual {actualFingerprint}.")
{
    public string ExpectedFingerprint { get; } = expectedFingerprint;
    public string ActualFingerprint { get; } = actualFingerprint;
}

public interface IDeveloperSessionBaselineFingerprintProvider
{
    short SchemaVersion { get; }
    Task<string> ComputeAsync(string workspaceRoot, CancellationToken cancellationToken);
}
