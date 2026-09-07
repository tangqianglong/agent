namespace CodingAgent.DeveloperSessionCleanupPreflight;

public static class DeveloperSessionCleanupRollbackPreflightReportProtocol
{
    public const string CurrentSchemaVersion =
        "coding-agent-developer-session-cleanup-rollback-preflight/v1";
}

public static class DeveloperSessionCleanupRollbackPreflightLimits
{
    public const int DefaultMaximumEntries = 100_000;
    public const int MaximumAllowedEntries = 1_000_000;
    public const int DefaultStabilityDelayMilliseconds = 1_000;
    public const int MaximumStabilityDelayMilliseconds = 60_000;
    public const int MaximumCustodyRecordBytes = 16 * 1024;
    public const int MaximumPendingCursorBytes = 128;
    public const int MaximumAdministrativeCursorBytes = 256;
}

public enum DeveloperSessionCleanupRollbackScanFailureCode
{
    WorkspaceRootMissing,
    UnsafeWorkspaceRoot,
    UnsafeAdministrativeLayout,
    EntryLimitExceeded,
    EnumerationFailed,
    SnapshotChangedDuringScan,
    UnexpectedFailure
}

public sealed class DeveloperSessionCleanupRollbackScanException(
    DeveloperSessionCleanupRollbackScanFailureCode failureCode,
    Exception? innerException = null)
    : Exception("Developer-session cleanup rollback scan did not complete.", innerException)
{
    public DeveloperSessionCleanupRollbackScanFailureCode FailureCode { get; } = failureCode;
}

public enum DeveloperSessionCleanupRollbackPreflightIssueCode
{
    ActiveSessionEntries,
    QuarantineEntries,
    PendingCustodyRecords,
    ProcessingCustodyRecords,
    SettlingCustodyRecords,
    PreparedSettlementArtifacts,
    ExhaustedCustodyRecords,
    InvalidCursorArtifacts,
    UnknownAdministrativeArtifacts
}

public sealed record DeveloperSessionCleanupRollbackPreflightIssue(
    DeveloperSessionCleanupRollbackPreflightIssueCode Code,
    long Count,
    string Description,
    string Remediation);

public sealed record DeveloperSessionCleanupRollbackPreflightReport(
    string SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    bool ScanCompleted,
    string? ScanFailureCode,
    bool StableSnapshot,
    long EntriesScanned,
    long ActiveSessionEntries,
    long QuarantineEntries,
    long PendingCustodyRecords,
    long ProcessingCustodyRecords,
    long SettlingCustodyRecords,
    long PreparedSettlementArtifacts,
    long ExhaustedCustodyRecords,
    long CursorArtifacts,
    long InvalidCursorArtifacts,
    long UnknownAdministrativeArtifacts,
    IReadOnlyList<DeveloperSessionCleanupRollbackPreflightIssue> Issues);

public sealed record DeveloperSessionCleanupRollbackPreflightOptions(
    string WorkspaceRoot,
    int MaximumEntries,
    TimeSpan StabilityDelay,
    bool Json,
    bool ShowHelp);
