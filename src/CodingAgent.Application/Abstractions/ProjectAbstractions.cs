using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Abstractions;

public interface IProjectIndexer
{
    Task<ProjectIndex> BuildIndexAsync(string projectPath, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectSearchResult>> SearchAsync(ProjectIndex index, string query, int limit, CancellationToken cancellationToken);
}

public interface IProjectMemory
{
    Task SetAsync(string projectPath, ProjectIndex index, CancellationToken cancellationToken);
    Task<ProjectIndex?> GetAsync(string projectPath, CancellationToken cancellationToken);
}

public interface IConversationMemory
{
    Task<ConversationWriteResult> AddIdempotentAsync(
        AgentResourceOwner owner,
        ConversationEntry entry,
        ConversationMessageIdempotency? idempotency,
        CancellationToken cancellationToken) =>
        idempotency is null
            ? AddWithoutIdempotencyAsync(owner, entry, cancellationToken)
            : throw new ConversationIdempotencyUnavailableException();

    Task<ConversationEntry> AddAsync(
        AgentResourceOwner owner,
        ConversationEntry entry,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the newest at most 200 entries for this owner and conversation, ordered by ascending Sequence.
    /// This is a bounded raw-history window; callers apply recipient visibility and prompt limits afterwards.
    /// Use the cursor overload to enumerate history from the beginning instead of this recent context window.
    /// </summary>
    Task<IReadOnlyList<ConversationEntry>> GetAsync(
        AgentResourceOwner owner,
        Guid conversationId,
        CancellationToken cancellationToken);

    /// <summary>Returns an ascending forward page after the exclusive sequence cursor, not a recent window.</summary>
    Task<IReadOnlyList<ConversationEntry>> GetAsync(
        AgentResourceOwner owner,
        Guid conversationId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken);

    Task<ConversationEntry> AddAsync(ConversationEntry entry, CancellationToken cancellationToken) =>
        AddAsync(AgentResourceOwner.LocalDevelopment, entry, cancellationToken);

    Task<IReadOnlyList<ConversationEntry>> GetAsync(Guid conversationId, CancellationToken cancellationToken) =>
        GetAsync(AgentResourceOwner.LocalDevelopment, conversationId, cancellationToken);

    Task<IReadOnlyList<ConversationEntry>> GetAsync(
        Guid conversationId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken) =>
        GetAsync(AgentResourceOwner.LocalDevelopment, conversationId, afterSequence, limit, cancellationToken);

    private async Task<ConversationWriteResult> AddWithoutIdempotencyAsync(
        AgentResourceOwner owner,
        ConversationEntry entry,
        CancellationToken cancellationToken) =>
        new(await AddAsync(owner, entry, cancellationToken), Replayed: false);
}

public sealed record ConversationWriteResult(ConversationEntry Entry, bool Replayed);

public sealed record ConversationMessageIdempotency
{
    public ConversationMessageIdempotency(string keyHash, string requestHash)
    {
        if (!AgentResourceOwner.IsCanonicalLowerSha256(keyHash))
            throw new ArgumentException("Conversation idempotency key hash must be canonical lowercase SHA-256.", nameof(keyHash));
        if (!AgentResourceOwner.IsCanonicalLowerSha256(requestHash))
            throw new ArgumentException("Conversation idempotency request hash must be canonical lowercase SHA-256.", nameof(requestHash));

        KeyHash = keyHash;
        RequestHash = requestHash;
    }

    public string KeyHash { get; }
    public string RequestHash { get; }
}

public sealed class ConversationIdempotencyConflictException()
    : InvalidOperationException("The Idempotency-Key is already associated with a different conversation message.");

public sealed class ConversationIdempotencyUnavailableException()
    : InvalidOperationException("Durable conversation idempotency is unavailable for the configured conversation store.");

public interface IProjectPathValidator
{
    string ValidateAndNormalize(string projectPath);
    string ResolveContainedPath(string projectPath, string relativePath);
}

public interface IWorkspaceManager
{
    Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(Guid runId, string sourcePath, CancellationToken cancellationToken);

    Task<WorkspaceHandle> AcquireIsolatedWorkspaceAsync(
        AgentRunExecutionContext executionContext,
        string sourcePath,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("This workspace manager does not support durable create-or-attach.");

    Task<WorkspaceHandle> AcquireIsolatedWorkspaceAsync(
        AgentRunExecutionContext executionContext,
        AgentJournalExecutionLease lease,
        string sourcePath,
        CancellationToken cancellationToken) =>
        AcquireIsolatedWorkspaceAsync(executionContext, sourcePath, cancellationToken);

    Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken);

    Task DeleteWorkspaceAsync(
        WorkspaceHandle workspace,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken) =>
        DeleteWorkspaceAsync(workspace, cancellationToken);

    /// <summary>
    /// Releases the physical workspace while retaining durable integration artifacts such as
    /// the temporary Git branch and its commit. Implementations must fail closed when this
    /// distinction cannot be guaranteed.
    /// </summary>
    Task ArchiveWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This workspace manager cannot archive a workspace while preserving integration artifacts.");

    Task ArchiveWorkspaceAsync(
        WorkspaceHandle workspace,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("This workspace manager cannot perform fenced workspace archival.");

    /// <summary>
    /// Completes the delete cleanup for a durable run using only its fenced checkpoint identity.
    /// This method is the takeover/recovery entry point after a finalization target has been frozen.
    /// </summary>
    Task<WorkspaceRunFinalizationResult> FinalizeRunWorkspaceAsync(
        AgentRunExecutionContext executionContext,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("This workspace manager cannot finalize a durable run workspace.");

    /// <summary>
    /// Quarantines any non-cleaned durable workspace before the owning RunAttempt becomes
    /// ManualRecovery. A missing checkpoint and an already-cleaned checkpoint are safe no-ops.
    /// </summary>
    Task<WorkspaceRunFinalizationResult> QuarantineRunWorkspaceAsync(
        AgentRunExecutionContext executionContext,
        AgentJournalExecutionLease lease,
        string reasonCode,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("This workspace manager cannot quarantine a durable run workspace.");
}

public enum WorkspaceRunFinalizationResult { NoWorkspace, Cleaned, ManualRecovery }
public enum WorkspaceIsolationKind { RestrictedCopy, GitWorktree }

public sealed class WorkspaceHandle(string rootPath, string sourcePath, bool isTemporary)
{
    public string RootPath { get; init; } = rootPath;
    public string SourcePath { get; init; } = sourcePath;
    public bool IsTemporary { get; init; } = isTemporary;
    public WorkspaceIsolationKind Kind { get; init; } = WorkspaceIsolationKind.RestrictedCopy;
    public string? RepositoryRoot { get; init; }
    public string? WorktreeRoot { get; init; }
    public string? TemporaryBranch { get; init; }
    public string? BaseHeadSha { get; init; }
    public string? SourceBranch { get; init; }
    public string? SourceStatus { get; init; }
    public bool Preserve { get; set; }

    public Guid? JobId { get; init; }
    public Guid? RunId { get; init; }
    public Guid? RunAttemptId { get; init; }
    public int? AttemptNo { get; init; }
    public Guid? WorkspaceId { get; init; }
    public Guid? Generation { get; init; }
    public bool CheckpointManaged { get; init; }
    public string? MarkerRoot { get; init; }
    public string? MarkerHash { get; init; }
    public string? SourceIdentity { get; init; }
    public string ProjectRelativePath { get; init; } = ".";
    public string? RepositoryIdentity { get; init; }
    public string? LastLeaseOwner { get; init; }
    public long? LastFencingToken { get; init; }
    public AgentJournalExecutionLease? CheckpointLease { get; init; }
}

/// <summary>
/// Exclusive lease protecting source and repository mutations. Implementations must fail closed
/// when ownership can no longer be proved; callers must probe immediately before every external
/// filesystem or Git side effect.
/// </summary>
public interface IProjectLockLease : IAsyncDisposable
{
    CancellationToken LeaseLostToken { get; }

    ValueTask EnsureActiveAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Identifies a source mutation scope. <see cref="SourceIdentity"/> is an opaque, stable,
/// tenant-scoped control-plane identity and must identify the shared repository/storage object,
/// not a Worker-local mount path.
/// </summary>
public sealed record ProjectLockRequest(string ProjectPath, string? SourceIdentity = null);

public static class SourceMutationIdentity
{
    public const int MaxLength = 512;

    public static string? NormalizeOptional(string? identity) =>
        identity is null ? null : Normalize(identity);

    public static string Normalize(string identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var trimmed = identity.Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("Source identity cannot be empty or whitespace.", nameof(identity));
        if (trimmed.Length > MaxLength)
            throw new ArgumentException(
                $"Source identity cannot exceed {MaxLength} characters.",
                nameof(identity));
        var normalized = trimmed.Normalize(NormalizationForm.FormC);
        if (normalized.Length > MaxLength)
            throw new ArgumentException(
                $"Source identity cannot exceed {MaxLength} characters.",
                nameof(identity));
        if (normalized.Any(char.IsControl))
            throw new ArgumentException("Source identity cannot contain control characters.", nameof(identity));
        return normalized;
    }

    /// <summary>
    /// Returns a non-reversible, versioned digest input for lock resources. The raw identity never
    /// needs to be sent to SQL Server as an application-lock resource name.
    /// </summary>
    public static string ComputeDigest(string identity)
    {
        var normalized = Normalize(identity);
        var preimage = Encoding.UTF8.GetBytes("explicit\0" + normalized);
        return Convert.ToHexString(SHA256.HashData(preimage)).ToLowerInvariant();
    }
}

public interface IProjectLockProvider
{
    ValueTask<IProjectLockLease> AcquireAsync(
        ProjectLockRequest request,
        CancellationToken cancellationToken);
}

public sealed class ProjectLockLeaseLostException(string message, Exception? innerException = null)
    : DurableOperationException(message, innerException);

public sealed class ProjectLockCleanupTimeoutException(
    string message,
    string phase,
    TimeSpan cleanupTimeout,
    Exception? innerException = null)
    : DurableOperationException(message, innerException)
{
    public string Phase { get; } = phase;

    public TimeSpan CleanupTimeout { get; } = cleanupTimeout;

    public ProjectLockCleanupTimeoutException(
        string message,
        string phase,
        TimeSpan cleanupTimeout,
        Exception? innerException,
        ProjectLockCleanupTimeoutDiagnostics diagnostics)
        : this(message, phase, cleanupTimeout, innerException)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        Diagnostics = diagnostics;
    }

    /// <summary>Null for exceptions constructed without measured cleanup evidence.</summary>
    public ProjectLockCleanupTimeoutDiagnostics? Diagnostics { get; }
}

/// <summary>
/// Immutable monotonic elapsed times and last-observed progress at timeout detection,
/// before terminal abort. Progress is diagnostic evidence, not a proven timeout cause.
/// </summary>
public sealed class ProjectLockCleanupTimeoutDiagnostics(
    TimeSpan cleanupElapsed,
    TimeSpan phaseElapsed,
    string operationStage)
{
    public TimeSpan CleanupElapsed { get; } = cleanupElapsed;

    public TimeSpan PhaseElapsed { get; } = phaseElapsed;

    /// <summary>
    /// Bounded stage: not-started, waiting, dispatch-pending, invoking-provider,
    /// awaiting-provider, completed, or failed. A late worker cannot change this snapshot.
    /// </summary>
    public string OperationStage { get; } = operationStage;
}
