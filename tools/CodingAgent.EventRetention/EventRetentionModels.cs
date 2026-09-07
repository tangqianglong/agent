using System.Text.Json.Serialization;
using CodingAgent.Domain.Models;

namespace CodingAgent.EventRetention;

public enum EventRetentionProvider
{
    File,
    SqlServer
}

public sealed record EventRetentionOptions(
    EventRetentionProvider Provider,
    string? Path,
    string ConnectionStringEnvironmentVariable,
    string OutputPath,
    DateTimeOffset CutoffUtc,
    int MinimumTerminalAgeHours,
    int SampleJobs,
    int PageSize,
    int MaxEventsPerSample,
    int TimeoutSeconds,
    bool Overwrite,
    bool Json,
    string? MembershipBindingKeyEnvironmentVariable = null,
    bool ShowHelp = false);

public sealed record EventRetentionReport(
    string SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    string Provider,
    bool ReadOnly,
    bool DestructiveActionsEnabled,
    EventRetentionPolicy Policy,
    EventRetentionDataset Dataset,
    EventRetentionCandidateSummary Candidates,
    EventRetentionValidationSummary Validation,
    EventRetentionIntegritySummary Integrity,
    IReadOnlyList<string> Limitations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    EventRetentionMembershipBinding? MembershipBinding = null);

public sealed record EventRetentionMembershipBinding(
    string Scheme,
    string KeyId,
    string CandidateSetHmacSha256,
    long CandidateCount);

public sealed record EventRetentionPolicy(
    DateTimeOffset CutoffUtc,
    int MinimumTerminalAgeHours,
    string EligibilityTimestampSource,
    IReadOnlyList<AgentJobStatus> EligibleStatuses,
    int SampleJobs,
    int PageSize,
    int MaxEventsPerSample);

public sealed record EventRetentionDataset(
    long TotalJobs,
    long ActiveJobs,
    long TerminalJobs,
    long TotalEvents,
    long EventPayloadBytes,
    long? PhysicalSnapshotBytes);

public sealed record EventRetentionCandidateSummary(
    long EligibleJobs,
    long EligibleEvents,
    long EligibleEventPayloadBytes,
    long SucceededJobs,
    long FailedJobs,
    long CancelledJobs,
    long TooRecentTerminalJobs,
    long MissingTimestampTerminalJobs);

public sealed record EventRetentionValidationSummary(
    int SampledJobs,
    long ExpectedEvents,
    long EventsRead,
    long PageReads);

public sealed record EventRetentionIntegritySummary(
    int DuplicateJobIds,
    int MalformedJobs,
    long DiscoverySequenceSummaryMismatches,
    long DiscoveryLastSequenceMismatches,
    long DiscoveryEventJobIdMismatches,
    int MissingSampleJobs,
    int NonTerminalSamples,
    int IneligibleSamples,
    int SampleMetadataMismatches,
    long MissingSequences,
    long DuplicateOrOutOfOrderEvents,
    long EventJobIdMismatches,
    long TimestampRegressions,
    long EventCountMismatches,
    long LastSequenceMismatches,
    long OversizedPages,
    long NonAdvancingPages,
    int TruncatedSamples,
    bool SourceChangedDuringPlan,
    bool InsufficientSample,
    bool IsClean);

internal sealed record RetentionCandidate(
    Guid JobId,
    AgentJobStatus Status,
    DateTimeOffset EligibilityTimestamp,
    long EventCount,
    long EventPayloadBytes,
    long MinimumSequence,
    long MaximumSequence,
    long LastEventSequence,
    string JobPayloadDigest);

internal sealed record RetentionDiscoveryIssues(
    int DuplicateJobIds,
    int MalformedJobs,
    long SequenceSummaryMismatches,
    long LastSequenceMismatches,
    long EventJobIdMismatches);

internal sealed record RetentionDiscovery(
    EventRetentionDataset Dataset,
    EventRetentionCandidateSummary Candidates,
    IReadOnlyList<RetentionCandidate> SampleCandidates,
    IReadOnlyList<EventRetentionMembershipCandidate> MembershipCandidates,
    string Fingerprint,
    RetentionDiscoveryIssues Issues);

internal sealed record RetentionJobObservation(
    AgentJobStatus Status,
    DateTimeOffset? EligibilityTimestamp,
    long LastEventSequence,
    string JobPayloadDigest);
