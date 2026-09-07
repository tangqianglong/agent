namespace CodingAgent.EventArchive;

public sealed record EventArchiveStorageObservation(
    string SchemaVersion,
    Guid ObservationId,
    DateTimeOffset ObservedAtUtc,
    EventArchiveVerificationSubject Subject,
    EventArchiveStorageObjectIdentity StorageObject,
    EventArchiveStorageRetention Retention,
    EventArchiveStorageObserver Observer,
    IReadOnlyList<string> Limitations);

public sealed record EventArchiveStorageObjectIdentity(
    string Provider,
    string LocatorSha256,
    string AccountIdentitySha256,
    string ObjectVersionKind,
    string ObjectVersion,
    string ETag,
    long ContentLengthBytes,
    string ObjectSha256,
    string ProviderMetadataSha256);

public sealed record EventArchiveStorageRetention(
    string Mode,
    bool LockEnabled,
    DateTimeOffset RetainUntilUtc,
    bool LegalHoldInEffect);

public sealed record EventArchiveStorageObserver(
    string IdentitySha256,
    string ToolName,
    string ToolVersion,
    bool AuthenticatedProviderApi);

public sealed record EventArchiveCustodyEvidenceReference(
    Guid EvidenceId,
    string SchemaVersion,
    string ArtifactSha256,
    string AuthenticationKeyId,
    EventArchiveVerificationEvidenceCompatibility Compatibility);

public sealed record EventArchiveCustodyStorageReference(
    Guid ObservationId,
    string SchemaVersion,
    string ArtifactSha256,
    DateTimeOffset ObservedAtUtc,
    EventArchiveStorageObjectIdentity StorageObject,
    EventArchiveStorageRetention Retention,
    EventArchiveStorageObserver Observer);

public sealed record EventArchiveCustodyReceipt(
    string SchemaVersion,
    Guid ReceiptId,
    DateTimeOffset IssuedAtUtc,
    bool ReadOnly,
    bool ArchiveMutationEnabled,
    bool StorageMutationEnabled,
    EventArchiveVerificationSubject Subject,
    EventArchiveCustodyEvidenceReference Evidence,
    EventArchiveCustodyStorageReference Storage,
    DateTimeOffset RequiredRetentionUntilUtc,
    int MaximumObservationAgeMinutes,
    EventArchiveVerifierIdentity Recorder,
    IReadOnlyList<string> Limitations,
    EventArchiveCustodyReceiptAuthentication Authentication);

public sealed record EventArchiveCustodyReceiptAuthentication(
    bool IsAuthenticated,
    string Algorithm,
    string KeyId,
    string ReceiptHmacSha256);

public sealed record EventArchiveCustodyReceiptCheckReport(
    string SchemaVersion,
    Guid ReceiptId,
    Guid ArchiveId,
    bool ReadOnly,
    bool ReceiptAuthenticated,
    EventArchiveVerificationEvidenceCheckReport EvidenceCheck,
    EventArchiveCustodyReceiptCheckIntegrity Integrity);

public sealed record EventArchiveCustodyReceiptCheckIntegrity(
    bool ReceiptArtifactSha256Matches,
    bool EvidenceArtifactSha256Matches,
    bool StorageObservationSha256Matches,
    bool ReceiptSubjectMatches,
    bool ReceiptEvidenceMatches,
    bool ReceiptStorageMatches,
    bool RetentionRequirementSatisfied,
    bool ObservationFresh,
    bool RecorderIdentityMatches,
    bool ReceiptAuthenticationValid,
    bool IsClean);

internal sealed record EventArchiveCustodyReceiptUnsigned(
    string SchemaVersion,
    Guid ReceiptId,
    DateTimeOffset IssuedAtUtc,
    bool ReadOnly,
    bool ArchiveMutationEnabled,
    bool StorageMutationEnabled,
    EventArchiveVerificationSubject Subject,
    EventArchiveCustodyEvidenceReference Evidence,
    EventArchiveCustodyStorageReference Storage,
    DateTimeOffset RequiredRetentionUntilUtc,
    int MaximumObservationAgeMinutes,
    EventArchiveVerifierIdentity Recorder,
    IReadOnlyList<string> Limitations);
