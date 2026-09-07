using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Application.Abstractions;

public enum WorkspaceCheckpointState : short
{
    Creating = 0,
    Active = 1,
    CleanupPending = 2,
    Cleaned = 3,
    ManualRecovery = 4,
    GitWorktreeCreateDispatched = 5,
    GitWorktreeRemovalDispatched = 6,
    GitWorktreeRemoved = 7,
    GitBranchDeletionDispatched = 8
}

public enum WorkspaceCleanupMode : byte
{
    Delete = 0,
    PreserveGitBranch = 1
}

/// <summary>
/// Frozen before cleanup performs any physical side effect. Git cleanup stores the exact branch
/// object ID so takeover can verify, preserve, or compare-and-delete the same branch generation.
/// </summary>
public sealed record WorkspaceCleanupIntent
{
    public required WorkspaceCleanupMode Mode { get; init; }
    public string? GitBranchHeadObjectId { get; init; }
}

/// <summary>
/// Durable identity and immutable creation metadata for one run-attempt workspace. Absolute source
/// paths may be persisted by a trusted checkpoint implementation, but must never be copied into the
/// on-disk workspace marker; SourceIdentity is the marker-safe stable identity.
/// </summary>
public sealed record WorkspaceCheckpointDefinition
{
    public required Guid JobId { get; init; }
    public required Guid RunId { get; init; }
    public required Guid RunAttemptId { get; init; }
    public required int AttemptNo { get; init; }
    public required Guid WorkspaceId { get; init; }
    public required Guid Generation { get; init; }
    public required string CanonicalRoot { get; init; }
    public required string CanonicalSourcePath { get; init; }
    public required string SourceIdentity { get; init; }
    public required WorkspaceIsolationKind Kind { get; init; }
    public required string ProjectRelativePath { get; init; }
    public string? RepositoryRoot { get; init; }
    public string? RepositoryIdentity { get; init; }
    public string? WorktreeRoot { get; init; }
    public string? TemporaryBranch { get; init; }
    public string? BaseHeadSha { get; init; }
    public string? SourceBranch { get; init; }
    public string? SourceStatus { get; init; }
}

public sealed record WorkspaceCheckpointSnapshot
{
    public required WorkspaceCheckpointDefinition Definition { get; init; }
    public required WorkspaceCheckpointState State { get; init; }
    public required string LastLeaseOwner { get; init; }
    public required long LastFencingToken { get; init; }
    public string? MarkerHash { get; init; }
    public WorkspaceCleanupIntent? CleanupIntent { get; init; }
    public string? ManualRecoveryReason { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Durable workspace state machine. Every mutation is explicitly fenced by the job execution lease.
/// A production SQL implementation is intentionally supplied by the hosting layer.
/// </summary>
public interface IWorkspaceCheckpointStore
{
    bool IsDurabilityEnabled { get; }

    Task<WorkspaceCheckpointSnapshot> GetOrCreateAsync(
        AgentJournalExecutionLease lease,
        WorkspaceCheckpointDefinition definition,
        CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpointSnapshot> AcquireAsync(
        AgentJournalExecutionLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpointSnapshot?> TryAcquireAsync(
        AgentJournalExecutionLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpointSnapshot> DispatchGitWorktreeCreationAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpointSnapshot> ActivateAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        string markerHash,
        CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpointSnapshot> BeginCleanupAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        WorkspaceCleanupIntent intent,
        CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpointSnapshot> DispatchGitWorktreeRemovalAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpointSnapshot> ConfirmGitWorktreeRemovedAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpointSnapshot> DispatchGitBranchDeletionAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpointSnapshot> CompleteCleanupAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default);

    Task<WorkspaceCheckpointSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        string reasonCode,
        CancellationToken cancellationToken = default);
}

public sealed class DisabledWorkspaceCheckpointStore : IWorkspaceCheckpointStore
{
    public static DisabledWorkspaceCheckpointStore Instance { get; } = new();

    private DisabledWorkspaceCheckpointStore() { }

    public bool IsDurabilityEnabled => false;

    public Task<WorkspaceCheckpointSnapshot> GetOrCreateAsync(AgentJournalExecutionLease lease, WorkspaceCheckpointDefinition definition, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<WorkspaceCheckpointSnapshot> AcquireAsync(AgentJournalExecutionLease lease, Guid runAttemptId, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<WorkspaceCheckpointSnapshot?> TryAcquireAsync(AgentJournalExecutionLease lease, Guid runAttemptId, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<WorkspaceCheckpointSnapshot> DispatchGitWorktreeCreationAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<WorkspaceCheckpointSnapshot> ActivateAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, string markerHash, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<WorkspaceCheckpointSnapshot> BeginCleanupAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, WorkspaceCleanupIntent intent, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<WorkspaceCheckpointSnapshot> DispatchGitWorktreeRemovalAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<WorkspaceCheckpointSnapshot> ConfirmGitWorktreeRemovedAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<WorkspaceCheckpointSnapshot> DispatchGitBranchDeletionAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<WorkspaceCheckpointSnapshot> CompleteCleanupAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, CancellationToken cancellationToken = default) =>
        throw Disabled();

    public Task<WorkspaceCheckpointSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, string reasonCode, CancellationToken cancellationToken = default) =>
        throw Disabled();

    private static InvalidOperationException Disabled() =>
        new("Durable workspace checkpointing is disabled for this host.");
}

public class WorkspaceCheckpointException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public sealed class WorkspaceCheckpointConcurrencyException(string message)
    : WorkspaceCheckpointException(message);

public sealed class WorkspaceIntegrityException(string message, Exception? innerException = null)
    : IOException(message, innerException);
