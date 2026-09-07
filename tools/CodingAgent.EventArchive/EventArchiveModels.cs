using CodingAgent.Domain.Models;
using CodingAgent.EventRetention;

namespace CodingAgent.EventArchive;

public enum EventArchiveProvider
{
    File,
    SqlServer
}

public enum EventArchiveOperation
{
    Create,
    Verify,
    VerifyEvidence,
    RecordCustody,
    VerifyCustody
}

public sealed record EventArchiveOptions(
    EventArchiveOperation Operation,
    EventArchiveProvider Provider,
    string? SourcePath,
    string ConnectionStringEnvironmentVariable,
    string? PlanPath,
    string ArchivePath,
    string KeyEnvironmentVariable,
    DateTimeOffset? FromUtc,
    DateTimeOffset? CutoffUtc,
    int MaxPlanAgeHours,
    int MaxJobs,
    int PageSize,
    int MaxEventsPerJob,
    int MaxSnapshotBytes,
    int TimeoutSeconds,
    bool Json,
    string? MembershipBindingKeyEnvironmentVariable = null,
    bool ShowHelp = false,
    string? EvidencePath = null,
    string? EvidenceKeyEnvironmentVariable = null,
    string? VerifierPolicyPath = null,
    string? VerifierPolicySha256 = null,
    string? StorageObservationPath = null,
    string? StorageObservationSha256 = null,
    string? CustodyReceiptPath = null,
    string? CustodyKeyEnvironmentVariable = null,
    DateTimeOffset? MinimumRetentionUntilUtc = null,
    int MaximumObservationAgeMinutes = 60);

public sealed record EventArchiveManifest(
    string SchemaVersion,
    Guid ArchiveId,
    DateTimeOffset CreatedAtUtc,
    string Provider,
    string EligibilityTimestampSource,
    bool SourceMutationEnabled,
    bool RestoreMutationEnabled,
    EventArchiveWindow Window,
    EventArchivePlanEvidence PlanEvidence,
    EventArchiveEncryption Encryption,
    EventArchiveContent Content,
    IReadOnlyList<EventArchiveSegment> Segments,
    IReadOnlyList<string> Limitations,
    string ManifestAuthenticationHmacSha256);

public sealed record EventArchiveWindow(
    DateTimeOffset? FromUtc,
    DateTimeOffset CutoffUtc,
    int MaxJobs,
    int PageSize,
    int MaxEventsPerJob,
    int MaxSnapshotBytes);

public sealed record EventArchivePlanEvidence(
    string SchemaVersion,
    string ArtifactSha256,
    DateTimeOffset GeneratedAtUtc,
    DateTimeOffset CutoffUtc,
    bool IntegrityClean);

public sealed record EventArchiveEncryption(
    string Algorithm,
    string KeyDerivation,
    string Compression,
    string KeyId);

public sealed record EventArchiveContent(
    int Jobs,
    long Events,
    int SucceededJobs,
    int FailedJobs,
    int CancelledJobs,
    long PlaintextBytes,
    long CompressedBytes,
    long CiphertextBytes,
    string SourceSnapshotHmacSha256);

public sealed record EventArchiveSegment(
    int Index,
    string FileName,
    long EventCount,
    long LastEventSequence,
    long PlaintextBytes,
    long CompressedBytes,
    long CiphertextBytes,
    string PlaintextHmacSha256,
    string CompressedHmacSha256,
    string CiphertextSha256,
    string NonceBase64,
    string TagBase64);

public sealed record EventArchiveVerificationReport(
    string SchemaVersion,
    Guid ArchiveId,
    bool ReadOnly,
    bool RestoreMutationEnabled,
    int Jobs,
    long Events,
    long PlaintextBytes,
    long CompressedBytes,
    long CiphertextBytes,
    EventArchiveVerificationIntegrity Integrity);

public sealed record EventArchiveVerificationEvidence(
    string SchemaVersion,
    Guid EvidenceId,
    DateTimeOffset VerifiedAtUtc,
    EventArchiveVerificationSubject Subject,
    EventArchiveVerifierIdentity Verifier,
    EventArchiveVerificationReport Verification,
    IReadOnlyList<string> Limitations,
    EventArchiveVerificationEvidenceAuthentication Authentication);

public sealed record EventArchiveVerificationSubject(
    Guid ArchiveId,
    string ManifestSchemaVersion,
    string ManifestSha256,
    string ArchiveContentTreeSha256,
    int ArchiveContentTreeEntries,
    string ArchiveKeyId);

public sealed record EventArchiveVerifierIdentity(
    string VerificationSchemaVersion,
    string AssemblyName,
    string InformationalVersion,
    string ArtifactName,
    string ArtifactSha256);

public sealed record EventArchiveVerificationEvidenceAuthentication(
    bool IsAuthenticated,
    string Algorithm,
    string? KeyId,
    string? EvidenceHmacSha256);

public sealed record EventArchiveVerificationEvidenceCheckReport(
    string SchemaVersion,
    Guid EvidenceId,
    Guid ArchiveId,
    bool ReadOnly,
    bool EvidenceAuthenticated,
    EventArchiveVerificationEvidenceCompatibility Compatibility,
    EventArchiveVerificationEvidenceCheckIntegrity Integrity);

public sealed record EventArchiveVerificationEvidenceCompatibility(
    string Mode,
    string PolicySchemaVersion,
    Guid? PolicyId,
    string TrustRootSha256,
    DateTimeOffset? ValidFromUtc,
    DateTimeOffset? ValidUntilUtc,
    bool PolicyTimeWindowValid,
    bool EvidenceSchemaAllowed,
    bool ManifestSchemaAllowed,
    bool VerificationSchemaAllowed,
    bool VerifierArtifactAllowed,
    bool IsSatisfied);

public sealed record EventArchiveVerificationEvidencePolicy(
    string SchemaVersion,
    Guid PolicyId,
    DateTimeOffset ValidFromUtc,
    DateTimeOffset ValidUntilUtc,
    bool RequireAuthenticatedEvidence,
    IReadOnlyList<string> EvidenceSchemaVersions,
    IReadOnlyList<string> ManifestSchemaVersions,
    IReadOnlyList<string> VerificationSchemaVersions,
    IReadOnlyList<EventArchiveVerifierIdentity> AllowedVerifiers,
    IReadOnlyList<string> Limitations);

public sealed record EventArchiveVerificationEvidenceCheckIntegrity(
    bool EvidenceAuthenticationValid,
    bool ManifestSha256Matches,
    bool ArchiveContentTreeSha256Matches,
    bool ArchiveContentTreeEntryCountMatches,
    bool ManifestArchiveIdMatches,
    bool ManifestArchiveKeyIdMatches,
    bool IsClean);

public sealed record EventArchiveVerificationIntegrity(
    int ManifestErrors,
    int MissingSegments,
    int UnexpectedEntries,
    int SegmentMetadataMismatches,
    int CiphertextHashMismatches,
    int AuthenticationFailures,
    int PlaintextIntegrityFailures,
    int MalformedRecords,
    int DuplicateJobIds,
    long MissingSequences,
    long DuplicateOrOutOfOrderEvents,
    long EventJobIdMismatches,
    long TimestampRegressions,
    long EventCountMismatches,
    long LastSequenceMismatches,
    int IneligibleJobs,
    bool AggregateMismatch,
    bool SourceSnapshotFingerprintMismatch,
    bool IsClean);

internal sealed record EventArchiveManifestUnsigned(
    string SchemaVersion,
    Guid ArchiveId,
    DateTimeOffset CreatedAtUtc,
    string Provider,
    string EligibilityTimestampSource,
    bool SourceMutationEnabled,
    bool RestoreMutationEnabled,
    EventArchiveWindow Window,
    EventArchivePlanEvidence PlanEvidence,
    EventArchiveEncryption Encryption,
    EventArchiveContent Content,
    IReadOnlyList<EventArchiveSegment> Segments,
    IReadOnlyList<string> Limitations);

internal sealed record EventArchiveEnvelope(
    string SchemaVersion,
    DateTimeOffset EligibilityTimestampUtc,
    AgentJobSnapshot Snapshot);

internal sealed record EventArchiveCandidate(
    Guid JobId,
    AgentJobStatus Status,
    DateTimeOffset EligibilityTimestampUtc,
    long EventCount,
    long MinimumSequence,
    long MaximumSequence,
    long LastEventSequence,
    string JobMetadataDigest);

internal sealed record EventArchiveJobObservation(
    DateTimeOffset EligibilityTimestampUtc,
    AgentJobSnapshot Snapshot);

internal sealed record EventArchivePlan(
    EventArchivePlanEvidence Evidence,
    string Provider,
    string EligibilityTimestampSource,
    DateTimeOffset CutoffUtc,
    long EligibleJobs,
    long EligibleEvents,
    EventRetentionMembershipBinding? MembershipBinding);

internal sealed record EventArchiveCreateResult(
    EventArchiveManifest Manifest,
    string ManifestSha256,
    long PlanEligibleJobs,
    long PlanEligibleEvents);

internal sealed record EventArchiveValidationCounters
{
    public int ManifestErrors { get; set; }
    public int MissingSegments { get; set; }
    public int UnexpectedEntries { get; set; }
    public int SegmentMetadataMismatches { get; set; }
    public int CiphertextHashMismatches { get; set; }
    public int AuthenticationFailures { get; set; }
    public int PlaintextIntegrityFailures { get; set; }
    public int MalformedRecords { get; set; }
    public int DuplicateJobIds { get; set; }
    public long MissingSequences { get; set; }
    public long DuplicateOrOutOfOrderEvents { get; set; }
    public long EventJobIdMismatches { get; set; }
    public long TimestampRegressions { get; set; }
    public long EventCountMismatches { get; set; }
    public long LastSequenceMismatches { get; set; }
    public int IneligibleJobs { get; set; }
    public bool AggregateMismatch { get; set; }
    public bool SourceSnapshotFingerprintMismatch { get; set; }
}

internal sealed record EventArchiveVerificationEvidenceUnsigned(
    string SchemaVersion,
    Guid EvidenceId,
    DateTimeOffset VerifiedAtUtc,
    EventArchiveVerificationSubject Subject,
    EventArchiveVerifierIdentity Verifier,
    EventArchiveVerificationReport Verification,
    IReadOnlyList<string> Limitations);

internal sealed record EventArchiveVerificationResult(
    EventArchiveVerificationReport Report,
    DateTimeOffset VerifiedAtUtc,
    string ManifestSchemaVersion,
    string ManifestSha256,
    string ArchiveContentTreeSha256,
    int ArchiveContentTreeEntries,
    string ArchiveKeyId);

