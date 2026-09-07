using CodingAgent.Domain.Models;

namespace CodingAgent.TrajectoryExport;

public enum TrajectoryExportProvider
{
    File,
    SqlServer
}

public enum TrajectoryEventCategory
{
    Job,
    Approval,
    Planning,
    Development,
    Review,
    Validation,
    Integration,
    Selection,
    Other
}

public sealed record TrajectoryExportOptions(
    TrajectoryExportProvider Provider,
    string? Path,
    string ConnectionStringEnvironmentVariable,
    Guid JobId,
    string OutputPath,
    int PageSize,
    int MaxEvents,
    bool Overwrite,
    bool Json,
    bool ShowHelp = false);

public sealed record SanitizedTrajectoryReport(
    string SchemaVersion,
    string RedactionPolicyVersion,
    Guid ExportId,
    DateTimeOffset GeneratedAtUtc,
    string Provider,
    bool ReadOnly,
    SanitizedTrajectoryJob Job,
    IReadOnlyList<SanitizedTrajectoryEvent> Events,
    TrajectoryIntegritySummary Integrity,
    TrajectoryRedactionSummary Redaction,
    IReadOnlyList<string> Limitations);

public sealed record SanitizedTrajectoryJob(
    AgentJobStatus Status,
    AgentRunStatus RunStatus,
    int Attempt,
    bool CancellationRequested,
    bool IsTerminal,
    long DurationMilliseconds,
    bool CommitRequested,
    bool RequiresHumanApproval,
    ApprovalIntegrationMode ApprovalMode,
    SanitizedTrajectoryResult? Result);

public sealed record SanitizedTrajectoryResult(
    AgentRunStatus Status,
    int LlmCalls,
    int ReviewIterations,
    int BuildFixIterations,
    int ChangeCount,
    int ReviewCount,
    int PatchSelectionCount,
    bool HasCommit,
    bool HasFailureReason,
    SanitizedValidationSummary Validation);

public sealed record SanitizedValidationSummary(
    bool IsSuccessful,
    SanitizedCommandSummary? Restore,
    SanitizedCommandSummary? Build,
    SanitizedCommandSummary? Test,
    int QualityGateCount,
    int SuccessfulQualityGates,
    int FailedQualityGates,
    int OtherQualityGates);

public sealed record SanitizedCommandSummary(
    CommandExecutionStatus Status,
    int? ExitCode,
    long DurationMilliseconds,
    int? TotalTests,
    int? PassedTests,
    int? FailedTests,
    int? SkippedTests);

public sealed record SanitizedTrajectoryEvent(
    long Sequence,
    long ElapsedMilliseconds,
    AgentRunStatus Status,
    TrajectoryEventCategory Category,
    int? Attempt,
    bool? Approved);

public sealed record TrajectoryIntegritySummary(
    long ExpectedLastSequence,
    long ObservedLastSequence,
    int EventsExported,
    long MissingSequences,
    int DuplicateOrOutOfOrderEvents,
    int JobIdMismatches,
    int TimestampRegressions,
    int OversizedPages,
    int NonAdvancingPages,
    bool LastSequenceMismatch,
    bool SourceChangedDuringExport,
    bool NonTerminalSource,
    bool InsufficientSample,
    bool MalformedSource,
    bool Truncated,
    bool IsClean);

public sealed record TrajectoryRedactionSummary(
    bool RawTextExcluded,
    IReadOnlyList<string> ExcludedFieldClasses);
