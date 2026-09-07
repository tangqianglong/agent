using CodingAgent.Application.ActionJournal;

namespace CodingAgent.ReplayContractPreflight;

public static class ReplayContractManifestProtocol
{
    public const string CurrentSchemaVersion = "coding-agent-replay-contract-manifest/v2";
    public const int MaximumManifestBytes = 1024 * 1024;
    public const int MaximumContracts = 256;
    public const int MaximumVersionValues = 64;
}

public static class ReplayContractPreflightReportProtocol
{
    public const string CurrentSchemaVersion = "coding-agent-replay-contract-preflight/v2";
}

public static class ReplayWriterArtifactIdentityProtocol
{
    public const short CurrentSchemaVersion = AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion;
    public const int Sha256HexLength = 64;
}

public static class ReplayContractPreflightLimits
{
    public const int MaximumAggregateGroupsPerResultSet = 10_000;
}

public sealed class ReplayContractManifest
{
    public string SchemaVersion { get; init; } = string.Empty;
    public string ManifestId { get; init; } = string.Empty;
    public string TargetOrchestratorVersion { get; init; } = string.Empty;
    public string TargetWorkerVersion { get; init; } = string.Empty;
    public IReadOnlyList<short> SupportedJournalSchemaVersions { get; init; } = [];
    public IReadOnlyList<string> CompatibleOrchestratorVersions { get; init; } = [];
    public IReadOnlyList<string> CompatibleMinimumWorkerVersions { get; init; } = [];
    public IReadOnlyList<string> CompatibleSourceWorkerVersions { get; init; } = [];
    public IReadOnlyList<ReplayContractManifestEntry> Contracts { get; init; } = [];
    public IReadOnlyList<ReplayLlmContractManifestEntry> LlmContracts { get; init; } = [];
}

public sealed class ReplayContractManifestEntry
{
    public string ContractId { get; init; } = string.Empty;
    public string NodeType { get; init; } = string.Empty;
    public string NodeHandlerVersion { get; init; } = string.Empty;
    public short NodeSchemaVersion { get; init; }
    public string ActionType { get; init; } = string.Empty;
    public string ActionHandlerVersion { get; init; } = string.Empty;
    public short ActionSchemaVersion { get; init; }
    public IReadOnlyList<string> AllowedReplayClasses { get; init; } = [];
    public string ObservationType { get; init; } = string.Empty;
    public short ReceiptSchemaVersion { get; init; }
    public ReplayCommandExecutionContract? CommandExecutionContract { get; init; }
}

public sealed class ReplayCommandExecutionContract
{
    public short SchemaVersion { get; init; }
    public short EnvironmentSchemaVersion { get; init; }
    public string Backend { get; init; } = string.Empty;
    public string EnvironmentDescriptorContractId { get; init; } = string.Empty;
    public string BackendContractId { get; init; } = string.Empty;
    public string LifecycleContractId { get; init; } = string.Empty;
    public string CaptureContractId { get; init; } = string.Empty;
    public string RoutingContractId { get; init; } = string.Empty;
    public string ToolContractId { get; init; } = string.Empty;
    public short ToolArtifactSchemaVersion { get; init; }
    public string ToolArtifactBinding { get; init; } = string.Empty;
}

public sealed class ReplayLlmContractManifestEntry
{
    public string ContractId { get; init; } = string.Empty;
    public string ActionType { get; init; } = string.Empty;
    public string HandlerVersion { get; init; } = string.Empty;
    public string ResponseContractId { get; init; } = string.Empty;
    public int ResponseContractVersion { get; init; }
    public string ParserVersion { get; init; } = string.Empty;
    public string ValidatorVersion { get; init; } = string.Empty;
}

public sealed record ReplayContractManifestEnvelope(
    ReplayContractManifest Manifest,
    string Sha256);

public enum ReplayContractManifestFailureCode
{
    ManifestReadFailed,
    ManifestTooLarge,
    ManifestChangedDuringRead,
    InvalidUtf8Json,
    DuplicateJsonProperty,
    UnknownJsonProperty,
    InvalidManifest
}

public sealed class ReplayContractManifestException(
    ReplayContractManifestFailureCode failureCode,
    Exception? innerException = null)
    : Exception("Replay contract manifest could not be loaded.", innerException)
{
    public ReplayContractManifestFailureCode FailureCode { get; } = failureCode;
}

public sealed record ReplayRunAggregateRecord(
    byte? RunStatus,
    string? OrchestratorVersion,
    string? MinimumWorkerVersion,
    string? RunWorkerVersion,
    short? JournalSchemaVersion,
    long Count,
    short? WriterArtifactSchemaVersion = null,
    string? WriterArtifactSha256 = null,
    short? DeploymentRouteSchemaVersion = null,
    string? DeploymentRouteSha256 = null);
public sealed record ReplayNodeAggregateRecord(
    byte? RunStatus,
    string? OrchestratorVersion,
    string? MinimumWorkerVersion,
    string? RunWorkerVersion,
    short? JournalSchemaVersion,
    string? NodeType,
    byte? NodeStatus,
    string? NodeHandlerVersion,
    short? NodeSchemaVersion,
    long Count,
    short? WriterArtifactSchemaVersion = null,
    string? WriterArtifactSha256 = null);

public sealed record ReplayActionAggregateRecord(
    byte? RunStatus,
    string? OrchestratorVersion,
    string? MinimumWorkerVersion,
    string? RunWorkerVersion,
    short? JournalSchemaVersion,
    string? NodeType,
    byte? NodeStatus,
    string? NodeHandlerVersion,
    short? NodeSchemaVersion,
    string? ActionType,
    byte? ActionStatus,
    byte? ReplayClass,
    int? DispatchCount,
    string? ActionWorkerVersion,
    string? ActionHandlerVersion,
    short? ActionSchemaVersion,
    short? ExpectedReceiptSchemaVersion,
    bool? HasExternalIdentity,
    long? ObservationCount,
    int? MinimumObservationSequence,
    int? MaximumObservationSequence,
    string? MinimumObservationType,
    string? MaximumObservationType,
    short? MinimumReceiptSchemaVersion,
    short? MaximumReceiptSchemaVersion,
    string? MinimumObservationWorkerVersion,
    string? MaximumObservationWorkerVersion,
    long Count,
    short? WriterArtifactSchemaVersion = null,
    string? WriterArtifactSha256 = null,
    short? PreparedWriterArtifactSchemaVersion = null,
    string? PreparedWriterArtifactSha256 = null,
    short? DispatchWriterArtifactSchemaVersion = null,
    string? DispatchWriterArtifactSha256 = null,
    short? MinimumObservationWriterArtifactSchemaVersion = null,
    short? MaximumObservationWriterArtifactSchemaVersion = null,
    string? MinimumObservationWriterArtifactSha256 = null,
    string? MaximumObservationWriterArtifactSha256 = null,
    long? MissingObservationWriterArtifactIdentityCount = null,
    long? PartialObservationWriterArtifactIdentityCount = null,
    long? UnsupportedObservationWriterArtifactIdentitySchemaCount = null,
    long? InvalidObservationWriterArtifactIdentityDigestCount = null,
    short? CommandExecutionContractSchemaVersion = null,
    short? CommandEnvironmentSchemaVersion = null,
    string? CommandExecutionBackend = null,
    string? CommandEnvironmentDescriptorContractId = null,
    string? CommandBackendContractId = null,
    string? CommandLifecycleContractId = null,
    string? CommandCaptureContractId = null,
    string? CommandRoutingContractId = null,
    string? CommandToolContractId = null,
    short? CommandToolArtifactSchemaVersion = null,
    string? CommandToolArtifactSha256 = null,
    long? MissingCommandExecutionContractCount = 0,
    long? PartialCommandExecutionContractCount = 0,
    long? InvalidCommandEnvironmentDigestCount = 0,
    long? MissingCommandTargetEnvironmentContractCount = 0,
    long? PartialCommandTargetEnvironmentContractCount = 0,
    long? InvalidCommandTargetEnvironmentContractCount = 0,
    long? CommandTargetEnvironmentMismatchCount = 0);

public sealed record ReplayDeveloperToolSessionAggregateRecord(
    long RecordCount,
    long MissingContractCount,
    long PartialContractCount,
    long InvalidContractCount,
    long UnsupportedContractCount)
{
    public static ReplayDeveloperToolSessionAggregateRecord Empty { get; } = new(0, 0, 0, 0, 0);
}

public sealed record ReplayLlmOperationAggregateRecord(
    byte? RunStatus,
    string? OrchestratorVersion,
    string? MinimumWorkerVersion,
    string? RunWorkerVersion,
    short? JournalSchemaVersion,
    byte? OperationStatus,
    string? ActionType,
    string? HandlerVersion,
    string? ResponseContractId,
    int? ResponseContractVersion,
    string? ParserVersion,
    string? ValidatorVersion,
    long Count,
    short? WriterArtifactSchemaVersion = null,
    string? WriterArtifactSha256 = null);

public sealed record ReplayContractScanSnapshot(
    IReadOnlyList<ReplayRunAggregateRecord> Runs,
    IReadOnlyList<ReplayNodeAggregateRecord> Nodes,
    IReadOnlyList<ReplayActionAggregateRecord> Actions,
    ReplayDeveloperToolSessionAggregateRecord DeveloperToolSessions,
    IReadOnlyList<ReplayLlmOperationAggregateRecord> LlmOperations)
{
    public ReplayContractScanSnapshot(
        IReadOnlyList<ReplayRunAggregateRecord> runs,
        IReadOnlyList<ReplayNodeAggregateRecord> nodes,
        IReadOnlyList<ReplayActionAggregateRecord> actions)
        : this(runs, nodes, actions, ReplayDeveloperToolSessionAggregateRecord.Empty, [])
    {
    }

    public ReplayContractScanSnapshot(
        IReadOnlyList<ReplayRunAggregateRecord> runs,
        IReadOnlyList<ReplayNodeAggregateRecord> nodes,
        IReadOnlyList<ReplayActionAggregateRecord> actions,
        ReplayDeveloperToolSessionAggregateRecord developerToolSessions)
        : this(runs, nodes, actions, developerToolSessions, [])
    {
    }
}

public interface IReplayContractRecordSource
{
    Task<ReplayContractScanSnapshot> ReadAsync(
        CommandTargetEnvironmentFingerprint targetEnvironment,
        CancellationToken cancellationToken = default);
}

public enum ReplayContractScanFailureCode
{
    SourceConfigurationInvalid,
    ConnectionFailed,
    TransactionFailed,
    QueryFailed,
    ResultLimitExceeded,
    InvalidSourceShape,
    Cancelled
}

public sealed class ReplayContractScanException(
    ReplayContractScanFailureCode failureCode,
    Exception? innerException = null)
    : Exception("Replay contract scan did not complete.", innerException)
{
    public ReplayContractScanFailureCode FailureCode { get; } = failureCode;
}

public enum ReplayContractPreflightIssueCode
{
    InvalidRunAggregate,
    ActiveRunCompatibilityUnprovable,
    MissingDeploymentRouteIdentity,
    PartialDeploymentRouteIdentity,
    InvalidDeploymentRouteIdentity,
    DeploymentRouteMismatch,
    MissingWriterArtifactIdentity,
    UnsupportedWriterArtifactIdentitySchema,
    InvalidWriterArtifactIdentity,
    InvalidNodeAggregate,
    InvalidActionAggregate,
    InvalidLlmOperationAggregate,
    RunAttemptNotRunning,
    UnsupportedOrchestratorVersion,
    UnsupportedMinimumWorkerVersion,
    UnsupportedSourceWorkerVersion,
    UnsupportedJournalSchemaVersion,
    UnsupportedNodeContract,
    UnsupportedActionContract,
    UnsupportedLlmOperationContract,
    UnsupportedReplayClass,
    MissingExpectedReceiptContract,
    ExpectedReceiptContractMismatch,
    MissingCommandExecutionContract,
    PartialCommandExecutionContract,
    InvalidCommandExecutionContract,
    UnsupportedCommandExecutionContract,
    UnexpectedCommandExecutionContract,
    MissingCommandTargetEnvironmentContract,
    PartialCommandTargetEnvironmentContract,
    InvalidCommandTargetEnvironmentContract,
    CommandTargetEnvironmentMismatch,
    MissingCommandToolArtifactIdentity,
    PartialCommandToolArtifactIdentity,
    InvalidCommandToolArtifactIdentity,
    CommandToolArtifactMismatch,
    MissingDeveloperToolSessionContract,
    PartialDeveloperToolSessionContract,
    InvalidDeveloperToolSessionContract,
    UnsupportedDeveloperToolSessionContract,
    ActionParentNodeNotActive,
    PreparedActionLifecycleInvalid,
    DispatchedActionLifecycleInvalid,
    ObservedActionLifecycleInvalid,
    ObservationContractMismatch,
    MissingOperationPrepareWriterArtifactIdentity,
    UnsupportedOperationPrepareWriterArtifactIdentitySchema,
    InvalidOperationPrepareWriterArtifactIdentity,
    MissingOperationDispatchWriterArtifactIdentity,
    UnsupportedOperationDispatchWriterArtifactIdentitySchema,
    InvalidOperationDispatchWriterArtifactIdentity,
    MissingObservationWriterArtifactIdentity,
    UnsupportedObservationWriterArtifactIdentitySchema,
    InvalidObservationWriterArtifactIdentity,
    WriterArtifactCompatibilityInvalidSourceIdentity,
    WriterArtifactCompatibilityInvalidTargetIdentity,
    WriterArtifactCompatibilityInvalidPhase,
    WriterArtifactCompatibilityEvaluationTimeNotUtc,
    WriterArtifactCompatibilityReviewedPolicyRequired,
    WriterArtifactCompatibilityPolicyTargetMismatch,
    WriterArtifactCompatibilityPolicyNotYetValid,
    WriterArtifactCompatibilityPolicyExpired,
    WriterArtifactCompatibilityGrantNotFound
}

public sealed record ReplayContractPreflightIssue(
    ReplayContractPreflightIssueCode Code,
    long Count,
    string Description,
    string Remediation);

public sealed record ReplayContractPreflightReport(
    string SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    string ManifestId,
    string ManifestSha256,
    string TargetOrchestratorVersion,
    string TargetWorkerVersion,
    bool ScanCompleted,
    string? ScanFailureCode,
    long RunGroupsScanned,
    long RunRecordsScanned,
    long CompatibleRunRecords,
    long NodeGroupsScanned,
    long NodeRecordsScanned,
    long CompatibleNodeRecords,
    long ActionGroupsScanned,
    long ActionRecordsScanned,
    long CompatibleActionRecords,
    long LlmOperationGroupsScanned,
    long LlmOperationRecordsScanned,
    long CompatibleLlmOperationRecords,
    long DeveloperToolSessionRecordsScanned,
    long CompatibleDeveloperToolSessionRecords,
    IReadOnlyList<ReplayContractPreflightIssue> Issues);
