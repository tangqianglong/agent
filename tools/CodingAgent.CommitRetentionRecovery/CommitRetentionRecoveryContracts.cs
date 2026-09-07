namespace CodingAgent.CommitRetentionRecovery;

internal sealed record CommitRetentionRecoveryApproval(
    string SchemaVersion,
    short RecoveryContractVersion,
    string TransportVersion,
    string HandlerVersion,
    string ReplayManifestSha256,
    Guid RecoveryId,
    Guid RetentionId,
    long ExpectedRevision,
    Guid JobId,
    Guid RunId,
    Guid RunAttemptId,
    Guid WorkspaceId,
    Guid WorkspaceGeneration,
    string RepositoryIdentity,
    string SourceLockIdentity,
    string ReferenceName,
    string ExpectedObjectId,
    long ExpectedAdmissionControlVersion,
    string AdmissionFreezeEvidenceSha256,
    string WorkerDrainEvidenceSha256,
    string WorkerFenceEvidenceSha256,
    string ApprovalEvidenceSha256,
    string ChangeTicketSha256,
    string ActorSha256,
    DateTimeOffset ApprovalIssuedAt,
    DateTimeOffset ApprovalExpiresAt);

internal sealed record CommitRetentionRecoveryApprovalDocument(
    CommitRetentionRecoveryApproval Approval,
    string Sha256,
    byte[] CanonicalBytes);

internal sealed record CommitRetentionRecoveryPublisherAttestation(
    string SchemaVersion,
    string Publisher,
    string Repository,
    string WorkflowRef,
    string WorkflowSha256,
    long RunId,
    int RunAttempt,
    string ProtectedEnvironment,
    string ApprovalEnvelopeSha256,
    Guid RecoveryId,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    string MacSha256);

internal enum CommitRetentionRecoveryObservationStatus : byte
{
    NotObserved = 0,
    Missing = 1,
    Found = 2,
    Failed = 3
}

internal enum CommitRetentionRecoveryDeleteStatus : byte
{
    NotAttempted = 0,
    Updated = 1,
    AlreadyUpdated = 2,
    Conflict = 3,
    Failed = 4,
    Indeterminate = 5
}

internal sealed record CommitRetentionRecoveryObservation(
    CommitRetentionRecoveryObservationStatus BeforeStatus,
    string? BeforeObjectId,
    CommitRetentionRecoveryDeleteStatus DeleteStatus,
    CommitRetentionRecoveryObservationStatus AfterStatus,
    string? AfterObjectId,
    string OutcomeCode,
    bool Completed);

internal sealed record CommitRetentionRecoveryDatabaseResult(
    bool WasRecorded,
    Guid RecoveryId,
    Guid RetentionId,
    long ResultingRevision,
    byte ResultingStatus,
    DateTimeOffset RecordedAt,
    CommitRetentionRecoveryObservation Observation);

internal sealed record CommitRetentionRecoveryEvidence(
    string SchemaVersion,
    string ApprovalEnvelopeSha256,
    Guid RecoveryId,
    Guid RetentionId,
    string RepositoryIdentity,
    string ReferenceName,
    string ExpectedObjectId,
    bool WasRecorded,
    long ResultingRevision,
    byte ResultingStatus,
    DateTimeOffset RecordedAt,
    CommitRetentionRecoveryObservationStatus BeforeStatus,
    string? BeforeObjectId,
    CommitRetentionRecoveryDeleteStatus DeleteStatus,
    CommitRetentionRecoveryObservationStatus AfterStatus,
    string? AfterObjectId,
    string OutcomeCode,
    bool Completed);
