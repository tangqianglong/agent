using System.Text.Json.Serialization;

namespace CodingAgent.LlmTokenLedgerAudit;

public static class LlmTokenLedgerAuditProtocol
{
    public const string CurrentSchemaVersion = "coding-agent-llm-token-ledger-audit/v2";
    public const string DatasetSchemaVersion = "coding-agent-llm-token-ledger-dataset/v2";
    public const string RecoveryHandlerVersion = "semantic-kernel-json/v10";
    public const string CanonicalJsonContract = "coding-agent-canonical-json/v1";
    public const int MaximumIssueExamples = 128;
    public const int MaximumExamplesPerIssueCode = 4;
}

public enum LlmTokenLedgerAuditMode
{
    Online,
    Quiescent
}

public enum LlmTokenLedgerIssueSeverity
{
    Error
}

public enum LlmTokenLedgerIssueCode
{
    IdentityHasMutationPermissions,
    DuplicateRunAttemptRow,
    DuplicateOperationRow,
    DuplicateDispatchRow,
    DuplicateTokenReservationRecoveryRow,
    DuplicateTokenReservationRecoveryDispatch,
    InvalidRunAttemptInvariant,
    InvalidRunBudgetInvariant,
    UnknownRunTokenAccountingVersion,
    RunAuthorizedDispatchesMismatchOperationAggregate,
    RunAuthorizedDispatchesMismatchDispatchRows,
    RunReservedTokensMismatch,
    RunConsumedTokensMismatch,
    OperationMissingRunAttempt,
    InvalidOperationDispatchInvariant,
    OperationAuthorizedDispatchesMismatch,
    OperationDispatchSequenceMismatch,
    OperationWinnerDispatchInvalid,
    DispatchMissingOperation,
    DispatchMissingRunAttempt,
    UnknownDispatchTokenAccountingVersion,
    DispatchAccountingVersionMismatch,
    InvalidLegacyDispatchAccounting,
    InvalidVersionOneDispatchAccounting,
    InvalidHeldDispatchAccounting,
    InvalidSettledDispatchAccounting,
    InvalidReleasedDispatchAccounting,
    ReleasedDispatchMissingRecoveryEvidence,
    ReleasedDispatchRecoveryMismatch,
    InvalidRecoveryEvidence,
    OrphanRecoveryEvidence,
    RecoveryReservationChainMismatch,
    QuiescentRunningAttempt,
    QuiescentHeldReservation
}

public sealed record LlmTokenLedgerPermissionSnapshot(
    IReadOnlyList<string> EffectiveMutationPermissions)
{
    [JsonIgnore]
    public bool IsSelectOnly => EffectiveMutationPermissions.Count == 0;
}

public sealed record LlmTokenLedgerRunAttemptRecord(
    Guid RunAttemptId,
    byte Status,
    int MaxLlmDispatches,
    int AuthorizedLlmDispatches,
    short LlmTokenAccountingVersion,
    long MaxLlmInputTokens,
    long MaxLlmOutputTokens,
    long MaxLlmTotalTokens,
    long ReservedLlmInputTokens,
    long ReservedLlmOutputTokens,
    long ReservedLlmTotalTokens,
    long ConsumedLlmInputTokens,
    long ConsumedLlmOutputTokens,
    long ConsumedLlmTotalTokens,
    DateTimeOffset DeadlineAt,
    long FencingToken);

public sealed record LlmTokenLedgerOperationRecord(
    Guid OperationId,
    Guid? RunAttemptId,
    bool RunAttemptExists,
    byte Status,
    int AuthorizedDispatches,
    int? WinnerDispatchNo,
    string HandlerVersion,
    string InputHash,
    string? FailureClass,
    string? ErrorCode,
    long LastFencingToken);

public sealed record LlmTokenLedgerDispatchRecord(
    Guid OperationId,
    int DispatchNo,
    Guid? RunAttemptId,
    bool OperationExists,
    bool RunAttemptExists,
    byte Status,
    short LlmTokenAccountingVersion,
    byte? TokenAccountingState,
    long? ReservedInputTokens,
    long? ReservedOutputTokens,
    long? ReservedTotalTokens,
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens,
    DateTimeOffset? TokenUsageSettledAt,
    DateTimeOffset AuthorizedAt,
    string RequestHash,
    string? FailureClass,
    string? ErrorCode,
    long LastFencingToken);

public sealed record LlmTokenReservationRecoveryRecord(
    Guid RecoveryId,
    Guid RunAttemptId,
    Guid OperationId,
    int DispatchNo,
    short RecoveryContractVersion,
    string HandlerVersion,
    string OperationInputHash,
    string RequestHash,
    long ExpectedRunAttemptFencingToken,
    long ExpectedDispatchFencingToken,
    long ReservedInputTokens,
    long ReservedOutputTokens,
    long ReservedTotalTokens,
    long RunReservedInputTokensBefore,
    long RunReservedOutputTokensBefore,
    long RunReservedTotalTokensBefore,
    long RunReservedInputTokensAfter,
    long RunReservedOutputTokensAfter,
    long RunReservedTotalTokensAfter,
    string FailureClass,
    string ErrorCode,
    string ApprovalEvidenceSha256,
    string ChangeTicketSha256,
    string ActorSha256,
    DateTimeOffset ApprovalIssuedAt,
    DateTimeOffset ApprovalExpiresAt,
    DateTimeOffset AppliedAt);

public sealed record LlmTokenLedgerSourceSnapshot(
    DateTimeOffset CapturedAtUtc,
    string DatabaseName,
    LlmTokenLedgerPermissionSnapshot Permissions,
    IReadOnlyList<LlmTokenLedgerRunAttemptRecord> RunAttempts,
    IReadOnlyList<LlmTokenLedgerOperationRecord> Operations,
    IReadOnlyList<LlmTokenLedgerDispatchRecord> Dispatches,
    IReadOnlyList<LlmTokenReservationRecoveryRecord> Recoveries);


public interface ILlmTokenLedgerSource
{
    Task<LlmTokenLedgerSourceSnapshot> ReadAsync(
        string connectionStringEnvironmentVariable,
        int commandTimeoutSeconds,
        int maximumRowsPerResultSet,
        CancellationToken cancellationToken);
}

public sealed record LlmTokenTriple(
    decimal Input,
    decimal Output,
    decimal Total)
{
    public static LlmTokenTriple Zero { get; } = new(0, 0, 0);

    public LlmTokenTriple Add(long input, long output, long total) =>
        new(Input + input, Output + output, Total + total);

    public LlmTokenTriple Add(long? input, long? output, long? total) =>
        input.HasValue && output.HasValue && total.HasValue
            ? Add(input.Value, output.Value, total.Value)
            : this;
}

public sealed record LlmTokenLedgerRowCounts(
    int RunAttempts,
    int Operations,
    int Dispatches,
    int VersionZeroRunAttempts,
    int VersionOneRunAttempts,
    int VersionZeroDispatches,
    int VersionOneDispatches,
    int HeldDispatches,
    int SettledDispatches,
    int ReleasedDispatches,
    int RecoveryEvidenceRows,
    int RunningRunAttempts,
    int ManualRecoveryRunAttempts,
    int ManualRecoveryOperations,
    int ManualRecoveryDispatches);

public sealed record LlmTokenLedgerAggregateTotals(
    long AuthorizedDispatchesOnRunAttempts,
    long AuthorizedDispatchesOnOperations,
    LlmTokenTriple ReservedOnRunAttempts,
    LlmTokenTriple HeldDispatchReservations,
    LlmTokenTriple ConsumedOnRunAttempts,
    LlmTokenTriple SettledDispatchUsage);

public sealed record LlmTokenLedgerExposureSummary(
    int UnresolvedHeldDispatches,
    LlmTokenTriple UnresolvedHeldReservations,
    int ExpiredRunningAttemptHeldDispatches,
    LlmTokenTriple ExpiredRunningAttemptHeldReservations,
    int TerminalAttemptHeldDispatches,
    LlmTokenTriple TerminalAttemptHeldReservations,
    int LegacyRunAttempts,
    int LegacyDispatches);

public sealed record LlmTokenLedgerIssueSummary(
    LlmTokenLedgerIssueCode Code,
    LlmTokenLedgerIssueSeverity Severity,
    long Count);

public sealed record LlmTokenLedgerIssueExample(
    LlmTokenLedgerIssueCode Code,
    string EntityKind,
    string EntityIdentitySha256);

public sealed record LlmTokenLedgerIdentityPolicy(
    bool SelectOnly,
    int EffectiveMutationPermissionCount,
    IReadOnlyList<string> EffectiveMutationPermissions);

public sealed record LlmTokenLedgerAuditReport(
    string SchemaVersion,
    string CanonicalJsonContract,
    DateTimeOffset GeneratedAtUtc,
    LlmTokenLedgerAuditMode Mode,
    string Source,
    string DatabaseIdentitySha256,
    string DatasetSha256,
    LlmTokenLedgerIdentityPolicy IdentityPolicy,
    LlmTokenLedgerRowCounts Rows,
    LlmTokenLedgerAggregateTotals Totals,
    LlmTokenLedgerExposureSummary Exposure,
    IReadOnlyList<LlmTokenLedgerIssueSummary> Issues,
    IReadOnlyList<LlmTokenLedgerIssueExample> IssueExamples,
    bool Passed);

public enum LlmTokenLedgerSourceFailureCode
{
    MissingConnectionString,
    InvalidConnectionString,
    ImpersonatedServerExecutionContext,
    SnapshotIsolationUnavailable,
    UnsupportedEngineEdition,
    SourceContextChangedDuringRead,
    ExcessiveMetadataVisibilityPermissions,
    PermissionSetChangedDuringRead,
    QueryFailed,
    InvalidSourceShape
}

public sealed class LlmTokenLedgerSourceException(
    LlmTokenLedgerSourceFailureCode failureCode,
    Exception? innerException = null)
    : Exception("The LLM token ledger snapshot could not be read.", innerException)
{
    public LlmTokenLedgerSourceFailureCode FailureCode { get; } = failureCode;
}

public sealed class LlmTokenLedgerLimitExceededException(string resultSet, int maximumRows)
    : Exception($"The {resultSet} result set exceeded the configured maximum of {maximumRows} rows.")
{
    public string ResultSet { get; } = resultSet;
    public int MaximumRows { get; } = maximumRows;
}

public sealed record LlmTokenLedgerAuditOptions(
    LlmTokenLedgerAuditMode Mode,
    string ConnectionStringEnvironmentVariable,
    int TimeoutSeconds,
    int MaximumRowsPerResultSet,
    string? EvidencePath,
    bool Json,
    bool ShowHelp);

public sealed record LlmTokenLedgerEvidencePublication(
    string Path,
    string Sha256,
    long ByteLength);
