namespace CodingAgent.DeveloperSessionResultPreflight;

public static class DeveloperSessionResultPreflightReportProtocol
{
    public const string CurrentSchemaVersion =
        "coding-agent-developer-session-result-preflight/v1";
}

public static class DeveloperSessionResultPreflightLimits
{
    public const long MaximumPatchPayloadBytes =
        (long)CodingAgent.Application.Abstractions.DeveloperSessionCompletionArtifactProtocol.MaximumPatchPayloadCharacters *
        sizeof(char);
}

public sealed record DeveloperSessionResultRecord
{
    public Guid? CheckpointSessionId { get; init; }
    public Guid? CheckpointSessionGeneration { get; init; }
    public byte? CheckpointState { get; init; }
    public Guid? ResultSessionId { get; init; }
    public Guid? ResultSessionGeneration { get; init; }
    public short? SchemaVersion { get; init; }
    public long? PatchPayloadByteLength { get; init; }
    public string? PatchPayload { get; init; }
    public string? PatchHash { get; init; }
}

public interface IDeveloperSessionResultRecordSource
{
    IAsyncEnumerable<DeveloperSessionResultRecord> ReadAsync(
        CancellationToken cancellationToken = default);
}

public enum DeveloperSessionResultScanFailureCode
{
    SourceConfigurationInvalid,
    ConnectionFailed,
    QueryFailed,
    TransactionFailed
}

public sealed class DeveloperSessionResultScanException(
    DeveloperSessionResultScanFailureCode failureCode,
    Exception? innerException = null)
    : Exception("Developer completion-result scan did not complete.", innerException)
{
    public DeveloperSessionResultScanFailureCode FailureCode { get; } = failureCode;
}

public enum DeveloperSessionResultPreflightIssueCode
{
    InvalidScanRecord,
    MissingCheckpoint,
    MissingCompletionResult,
    UnexpectedCompletionResult,
    InvalidCheckpointIdentity,
    InvalidCheckpointState,
    InvalidResultEnvelope,
    OversizedResultPayload,
    SessionIdentityMismatch,
    SessionGenerationMismatch,
    UnsupportedArtifactSchema,
    InvalidCompletionArtifact
}

public sealed record DeveloperSessionResultSchemaCount(
    short? SchemaVersion,
    long Count);

public sealed record DeveloperSessionResultPreflightIssue(
    DeveloperSessionResultPreflightIssueCode Code,
    long Count,
    string Description,
    string Remediation);

public sealed record DeveloperSessionResultPreflightReport(
    string SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    bool ScanCompleted,
    string? ScanFailureCode,
    long RecordsScanned,
    long CheckpointsScanned,
    long CompletionResultsScanned,
    long CompletedCheckpoints,
    long CompatibleCompletedResults,
    IReadOnlyList<DeveloperSessionResultSchemaCount> SchemaDistribution,
    IReadOnlyList<DeveloperSessionResultPreflightIssue> Issues);
