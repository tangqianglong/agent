using CodingAgent.EventArchive;

namespace CodingAgent.EventArchiveRestore;

public enum EventArchiveRestoreOperation
{
    Restore,
    RecoverEvidence,
    VerifyEvidence
}

public enum EventArchiveRestoreTargetProvider
{
    File,
    SqlServer
}

public sealed record EventArchiveRestoreOptions(
    EventArchiveRestoreOperation Operation,
    string ArchivePath,
    string ArchiveKeyEnvironmentVariable,
    EventArchiveRestoreTargetProvider TargetProvider,
    string? TargetPath,
    string ConnectionStringEnvironmentVariable,
    string? ExpectedDatabase,
    string? TargetMarkerSha256EnvironmentVariable,
    string EvidencePath,
    string EvidenceKeyEnvironmentVariable,
    string? RuntimePolicyPath,
    string? RuntimeObservationEnvelopePath,
    string? RuntimeObservationTrustBundlePath,
    string? RuntimeObservationTrustBundleSha256,
    long RuntimeObservationMinimumSequence,
    long RuntimeObservationMinimumTrustBundleSequence,
    int MaxJobs,
    int MaxEventsPerJob,
    int MaxSnapshotBytes,
    int TimeoutSeconds,
    bool Json,
    bool ShowHelp = false);

public sealed record EventArchiveRestoreEvidence(
    string SchemaVersion,
    Guid RestoreId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    EventArchiveRestoreSubject Subject,
    EventArchiveRestoreTarget Target,
    EventArchiveRestoreExecution Execution,
    EventArchiveVerificationReport PreflightVerification,
    EventArchiveRestoreIntegrity Integrity,
    IReadOnlyList<string> Limitations,
    EventArchiveRestorePublication? Publication,
    EventArchiveRestoreEvidenceAuthentication Authentication,
    EventArchiveRestoreRuntimePolicy? RuntimePolicy = null,
    EventArchiveRestoreRuntimeObservation? RuntimeObservation = null);

public sealed record EventArchiveRestoreSubject(
    Guid ArchiveId,
    string ManifestSchemaVersion,
    string ManifestSha256,
    string ArchiveContentTreeSha256,
    int ArchiveContentTreeEntries,
    string ArchiveKeyId);

public sealed record EventArchiveRestoreTarget(
    string Provider,
    string IdentityHmacSha256,
    string IntentMarkerSha256,
    bool InitiallyEmpty,
    bool ExistingRowsMutationEnabled,
    bool SchemaMutationEnabled);

public sealed record EventArchiveRestoreExecution(
    bool ArchiveReadOnly,
    bool SourceMutationEnabled,
    bool TargetMutationEnabled,
    bool Transactional,
    bool AtomicPublish,
    int FullArchiveReadPasses,
    int Jobs,
    long Events,
    string ExpectedSemanticHmacSha256,
    string RestoredSemanticHmacSha256);

public sealed record EventArchiveRestoreIntegrity(
    bool PreflightVerificationClean,
    bool ArchiveStableAcrossPasses,
    bool TargetInitiallyEmpty,
    bool RestoredJobCountMatches,
    bool RestoredEventCountMatches,
    bool RestoredSemanticHmacMatches,
    bool IsClean);

public sealed record EventArchiveRestoreRuntimePolicy(
    string SchemaVersion,
    string ImageDigestSha256,
    string ToolArtifactSha256,
    string SandboxPolicySha256,
    string EnvironmentPolicySha256,
    string EgressPolicySha256,
    string WorkloadIdentitySha256,
    string PolicyAttestationSha256,
    string BundleSha256,
    string ClaimsSha256);

public sealed record EventArchiveRestoreRuntimeObservation(
    string SchemaVersion,
    Guid ObservationId,
    long ObservationSequence,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string ObserverType,
    string SourceDocumentSha256,
    string EnvelopeSha256,
    string PayloadSha256,
    string TrustBundleSha256,
    long TrustBundleSequence,
    string SigningKeyId,
    string RuntimePolicyBundleSha256,
    string RuntimePolicyClaimsSha256,
    EventArchiveRestoreRuntimeObservationChecks Checks);

public sealed record EventArchiveRestoreRuntimeObservationChecks(
    bool ImageDigestObserved,
    bool ToolArtifactVerified,
    bool SandboxPolicyObserved,
    bool EnvironmentPolicyObserved,
    bool EgressPolicyObserved,
    bool WorkloadIdentityVerified,
    bool PolicyAttestationVerified,
    bool ReadOnlyMountProbePassed,
    bool SentinelSecretProbePassed,
    bool DenyEgressProbePassed);

public sealed record EventArchiveRestorePublication(
    string Mode,
    string PreparedReceiptSchemaVersion,
    string PreparedReceiptSha256,
    bool PreparedReceiptAuthenticationValid,
    DateTimeOffset? TargetCommittedAtUtc,
    DateTimeOffset PostCommitTargetVerifiedAtUtc,
    DateTimeOffset EvidencePublishedAtUtc,
    bool RecoveryCommandReadOnly,
    EventArchiveRestoreRuntimePolicy? PublicationRuntimePolicy = null,
    int? RuntimePolicyReadPasses = null,
    bool? RuntimePolicyStableAcrossPasses = null,
    EventArchiveRestoreRuntimeObservation? PublicationRuntimeObservation = null,
    int? RuntimeObservationReadPasses = null,
    bool? RuntimeObservationStableAcrossPasses = null);

public sealed record EventArchiveRestoreEvidenceAuthentication(
    string Algorithm,
    string KeyId,
    string EvidenceHmacSha256);

public sealed record EventArchiveRestoreEvidenceCheckReport(
    string SchemaVersion,
    Guid RestoreId,
    Guid ArchiveId,
    bool ReadOnly,
    bool AuthenticationValid,
    bool IntegrityClean,
    bool PreparedReceiptRequired,
    bool PreparedReceiptValid,
    bool PublicationValid,
    bool RuntimePolicyRequired,
    bool RuntimePolicyValid,
    bool RuntimeObservationRequired,
    bool RuntimeObservationValid,
    bool IsClean);

public sealed record EventArchiveRestorePreparedReceipt(
    string SchemaVersion,
    Guid RestoreId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset PreparedAtUtc,
    EventArchiveRestoreSubject Subject,
    EventArchiveRestoreTarget Target,
    EventArchiveRestoreExecution Execution,
    EventArchiveVerificationReport PreflightVerification,
    EventArchiveRestoreIntegrity Integrity,
    IReadOnlyList<string> Limitations,
    EventArchiveRestoreEvidenceAuthentication Authentication,
    EventArchiveRestoreRuntimePolicy? RuntimePolicy = null,
    EventArchiveRestoreRuntimeObservation? RuntimeObservation = null);

internal sealed record EventArchiveRestoreEvidenceUnsigned(
    string SchemaVersion,
    Guid RestoreId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    EventArchiveRestoreSubject Subject,
    EventArchiveRestoreTarget Target,
    EventArchiveRestoreExecution Execution,
    EventArchiveVerificationReport PreflightVerification,
    EventArchiveRestoreIntegrity Integrity,
    IReadOnlyList<string> Limitations,
    EventArchiveRestorePublication Publication,
    EventArchiveRestoreRuntimePolicy RuntimePolicy,
    EventArchiveRestoreRuntimeObservation RuntimeObservation);

internal sealed record EventArchiveRestoreEvidenceUnsignedV3(
    string SchemaVersion,
    Guid RestoreId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    EventArchiveRestoreSubject Subject,
    EventArchiveRestoreTarget Target,
    EventArchiveRestoreExecution Execution,
    EventArchiveVerificationReport PreflightVerification,
    EventArchiveRestoreIntegrity Integrity,
    IReadOnlyList<string> Limitations,
    EventArchiveRestorePublication Publication,
    EventArchiveRestoreRuntimePolicy RuntimePolicy);

internal sealed record EventArchiveRestoreEvidenceUnsignedV2(
    string SchemaVersion,
    Guid RestoreId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    EventArchiveRestoreSubject Subject,
    EventArchiveRestoreTarget Target,
    EventArchiveRestoreExecution Execution,
    EventArchiveVerificationReport PreflightVerification,
    EventArchiveRestoreIntegrity Integrity,
    IReadOnlyList<string> Limitations,
    EventArchiveRestorePublicationV2 Publication);

internal sealed record EventArchiveRestoreEvidenceUnsignedV1(
    string SchemaVersion,
    Guid RestoreId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    EventArchiveRestoreSubject Subject,
    EventArchiveRestoreTarget Target,
    EventArchiveRestoreExecution Execution,
    EventArchiveVerificationReport PreflightVerification,
    EventArchiveRestoreIntegrity Integrity,
    IReadOnlyList<string> Limitations);

internal sealed record EventArchiveRestorePublicationV2(
    string Mode,
    string PreparedReceiptSchemaVersion,
    string PreparedReceiptSha256,
    bool PreparedReceiptAuthenticationValid,
    DateTimeOffset? TargetCommittedAtUtc,
    DateTimeOffset PostCommitTargetVerifiedAtUtc,
    DateTimeOffset EvidencePublishedAtUtc,
    bool RecoveryCommandReadOnly);

internal sealed record EventArchiveRestorePreparedReceiptUnsigned(
    string SchemaVersion,
    Guid RestoreId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset PreparedAtUtc,
    EventArchiveRestoreSubject Subject,
    EventArchiveRestoreTarget Target,
    EventArchiveRestoreExecution Execution,
    EventArchiveVerificationReport PreflightVerification,
    EventArchiveRestoreIntegrity Integrity,
    IReadOnlyList<string> Limitations,
    EventArchiveRestoreRuntimePolicy RuntimePolicy,
    EventArchiveRestoreRuntimeObservation RuntimeObservation);

internal sealed record EventArchiveRestorePreparedReceiptUnsignedV2(
    string SchemaVersion,
    Guid RestoreId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset PreparedAtUtc,
    EventArchiveRestoreSubject Subject,
    EventArchiveRestoreTarget Target,
    EventArchiveRestoreExecution Execution,
    EventArchiveVerificationReport PreflightVerification,
    EventArchiveRestoreIntegrity Integrity,
    IReadOnlyList<string> Limitations,
    EventArchiveRestoreRuntimePolicy RuntimePolicy);

internal sealed record EventArchiveRestorePreparedReceiptUnsignedV1(
    string SchemaVersion,
    Guid RestoreId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset PreparedAtUtc,
    EventArchiveRestoreSubject Subject,
    EventArchiveRestoreTarget Target,
    EventArchiveRestoreExecution Execution,
    EventArchiveVerificationReport PreflightVerification,
    EventArchiveRestoreIntegrity Integrity,
    IReadOnlyList<string> Limitations);

internal sealed record EventArchiveRestoreRuntimePolicyBundle(
    string SchemaVersion,
    string ImageDigestSha256,
    string ToolArtifactSha256,
    string SandboxPolicySha256,
    string EnvironmentPolicySha256,
    string EgressPolicySha256,
    string WorkloadIdentitySha256,
    string PolicyAttestationSha256);

internal sealed record EventArchiveRestoreVerifiedPreparedReceipt(
    EventArchiveRestorePreparedReceipt Receipt,
    string FileSha256);

internal sealed record EventArchiveRestoreArchivePassResult(
    EventArchiveManifest Manifest,
    string ManifestSha256,
    string ArchiveContentTreeSha256,
    int ArchiveContentTreeEntries,
    IReadOnlyList<EventArchiveRestoreSemanticEntry> SemanticEntries,
    int Jobs,
    long Events);

internal sealed record EventArchiveRestoreSemanticEntry(
    Guid JobId,
    DateTimeOffset EligibilityTimestampUtc,
    string SnapshotHmacSha256,
    long EventCount);

internal sealed record EventArchiveRestoreTargetReadback(
    IReadOnlyList<EventArchiveRestoreSemanticEntry> SemanticEntries,
    int Jobs,
    long Events);
