namespace CodingAgent.LlmTokenReservationRecovery;

internal sealed record LlmTokenReservationRecoveryApproval(
    string SchemaVersion,
    short RecoveryContractVersion,
    string TransportVersion,
    string HandlerVersion,
    string ReplayManifestSha256,
    Guid RecoveryId,
    Guid RunAttemptId,
    Guid OperationId,
    int DispatchNo,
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
    DateTimeOffset ApprovalExpiresAt);

internal sealed record LlmTokenReservationRecoveryApprovalDocument(
    LlmTokenReservationRecoveryApproval Approval,
    string Sha256,
    byte[] CanonicalBytes);

internal sealed record LlmTokenReservationRecoveryPublisherAttestation(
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

internal sealed record LlmTokenReservationRecoveryDatabaseResult(
    bool WasApplied,
    Guid RecoveryId,
    DateTimeOffset AppliedAt);

internal sealed record LlmTokenReservationRecoveryEvidence(
    string SchemaVersion,
    string ApprovalEnvelopeSha256,
    bool WasApplied,
    Guid RecoveryId,
    DateTimeOffset AppliedAt);
