namespace CodingAgent.Api.CommitRetention;

public enum RetainedGitReferenceStatus : byte
{
    Pending = 0,
    DeletionDispatched = 1,
    Completed = 2,
    ManualRecovery = 3
}

public sealed record RetainedGitReferenceDefinition(
    Guid RetentionId,
    Guid JobId,
    Guid RunId,
    Guid RunAttemptId,
    Guid WorkspaceId,
    Guid WorkspaceGeneration,
    string RepositoryIdentity,
    string SourceLockIdentity,
    string ReferenceName,
    string ExpectedObjectId,
    DateTimeOffset ExpiresAt,
    DateTimeOffset CreatedAt);

public sealed record RetainedGitReferenceCursor(
    DateTimeOffset ReadyAt,
    Guid RetentionId);

public sealed record RetainedGitReferenceSnapshot(
    RetainedGitReferenceDefinition Definition,
    RetainedGitReferenceStatus Status,
    long Revision,
    int AttemptCount,
    DateTimeOffset NextAttemptAt,
    string? LastFailureCode,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DispatchedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? ManualRecoveryAt)
{
    public RetainedGitReferenceCursor Cursor => new(NextAttemptAt, Definition.RetentionId);
}

public sealed record RetainedGitReferenceRegistrationResult(
    RetainedGitReferenceSnapshot Snapshot,
    bool IdempotentReplay);

public sealed record RetainedGitReferenceHealthSnapshot(
    int ReadyCount,
    int ManualRecoveryCount,
    DateTimeOffset? OldestReadyAt,
    DateTimeOffset ObservedAt);

public interface IRetainedGitReferenceStore
{
    Task<RetainedGitReferenceRegistrationResult> RegisterAsync(
        RetainedGitReferenceDefinition definition,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(
        RetainedGitReferenceCursor? after,
        DateTimeOffset now,
        int pageSize,
        CancellationToken cancellationToken);

    Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(
        Guid retentionId,
        long expectedRevision,
        DateTimeOffset now,
        DateTimeOffset dispatchRecoveryAt,
        CancellationToken cancellationToken);

    Task<bool> TryScheduleRetryAsync(
        Guid retentionId,
        long expectedRevision,
        DateTimeOffset now,
        DateTimeOffset nextAttemptAt,
        string failureCode,
        CancellationToken cancellationToken);

    Task<bool> TryCompleteAsync(
        Guid retentionId,
        long expectedRevision,
        DateTimeOffset now,
        string completionCode,
        CancellationToken cancellationToken);

    Task<bool> TryMarkManualRecoveryAsync(
        Guid retentionId,
        long expectedRevision,
        DateTimeOffset now,
        string failureCode,
        CancellationToken cancellationToken);

    Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(
        DateTimeOffset now,
        int readyCountLimit,
        CancellationToken cancellationToken);
}

public sealed class RetainedGitReferenceIntegrityException(
    string message,
    Exception? innerException = null) : InvalidOperationException(message, innerException);

public sealed class RetainedGitReferenceStoreUnavailableException(
    string message,
    Exception? innerException = null) : InvalidOperationException(message, innerException);
