namespace CodingAgent.Application.Abstractions;

public sealed record DeveloperSessionCleanupSweepResult(
    int ReconciledRecords,
    int DeletedWorkspaces,
    int RetriedRecords,
    int ExhaustedRecords);

public sealed record DeveloperSessionCleanupStatus(
    int PendingRecords,
    int ProcessingRecords,
    int ExhaustedRecords,
    int CorruptRecords,
    DateTimeOffset? OldestPendingCreatedAt,
    bool InspectionTruncated = false,
    int LegacyActiveRecords = 0,
    int IntegrityProtectedActiveRecords = 0);

/// <summary>
/// Owns physical Developer-session cleanup. Durable logical session checkpoints intentionally do not
/// contain physical paths; this local store tracks only bounded, worker-local cleanup custody.
/// </summary>
public interface IDeveloperSessionWorkspaceCleanup
{
    Task CleanupAsync(string workingPath, CancellationToken cancellationToken);

    Task<DeveloperSessionCleanupSweepResult> ReapAsync(CancellationToken cancellationToken);

    Task<DeveloperSessionCleanupStatus> InspectAsync(CancellationToken cancellationToken);
}

public sealed class DeveloperSessionCleanupException(string message, Exception? innerException = null)
    : IOException(message, innerException);
