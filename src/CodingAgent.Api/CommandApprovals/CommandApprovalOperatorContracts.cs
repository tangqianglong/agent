using CodingAgent.Api.Configuration;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.Api.CommandApprovals;

public sealed record CommandApprovalOperatorSummary(
    Guid ApprovalId,
    Guid JobId,
    Guid RunId,
    Guid RunAttemptId,
    Guid NodeExecutionId,
    Guid OperationId,
    DurableCommandApprovalStatus Status,
    string RequestReasonCode,
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset UpdatedAt,
    bool IsExpired,
    AgentJobStatus JobStatus,
    DateTimeOffset JobUpdatedAt);

public sealed record CommandApprovalOperatorDetail(
    Guid ApprovalId,
    Guid JobId,
    Guid RunId,
    Guid RunAttemptId,
    Guid NodeExecutionId,
    Guid OperationId,
    DurableCommandApprovalStatus Status,
    short ProjectScopeSchemaVersion,
    string ProjectScopeSha256,
    short RequestSchemaVersion,
    short CommandFingerprintSchemaVersion,
    string CommandFingerprintSha256,
    short WorkspaceFingerprintSchemaVersion,
    string WorkspaceFingerprintSha256,
    short HardPolicySchemaVersion,
    string HardPolicySha256,
    short AuthorizationPolicySchemaVersion,
    string AuthorizationPolicySha256,
    short ExecutionEnvironmentSchemaVersion,
    string ExecutionEnvironmentSha256,
    short TargetEnvironmentSchemaVersion,
    string TargetEnvironmentSha256,
    short ToolArtifactSchemaVersion,
    string ToolArtifactSha256,
    string OperationInputHash,
    string RequestReasonCode,
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? DecisionAt,
    string? DecisionActorSha256,
    string? DecisionAuthorizationSha256,
    string? DecisionReasonCode,
    DateTimeOffset? ConsumedAt,
    DateTimeOffset UpdatedAt,
    bool IsExpired,
    AgentJobStatus JobStatus,
    DateTimeOffset JobUpdatedAt);

public sealed record CommandApprovalOperatorPage(
    IReadOnlyList<CommandApprovalOperatorSummary> Items,
    string? NextCursor);

public sealed record CommandApprovalDecisionRequest(
    Guid JobId,
    Guid RunId,
    Guid RunAttemptId,
    Guid NodeExecutionId,
    Guid OperationId,
    DateTimeOffset ExpectedUpdatedAt,
    string ReasonCode);

public sealed record CommandApprovalDecisionResponse(
    Guid ApprovalId,
    Guid OperationId,
    DurableCommandApprovalStatus Status,
    DateTimeOffset DecisionAt,
    DateTimeOffset UpdatedAt,
    bool IdempotentReplay,
    AgentJobStatus JobStatus,
    DateTimeOffset JobUpdatedAt,
    bool Requeued);

internal sealed record CommandApprovalListCursor(DateTimeOffset RequestedAt, Guid ApprovalId);

public sealed record CommandApprovalDecisionCommand(
    Guid ApprovalId,
    Guid JobId,
    Guid RunId,
    Guid RunAttemptId,
    Guid NodeExecutionId,
    Guid OperationId,
    DateTimeOffset ExpectedUpdatedAt,
    DurableCommandApprovalStatus DecisionStatus,
    string ReasonCode,
    short ProjectScopeSchemaVersion,
    string ProjectScopeSha256,
    short AuthorizationContractVersion,
    CommandApprovalOperatorRole AuthorizationRole,
    string ActorSha256,
    string AuthorizationSha256,
    string IdempotencyKey,
    string? Ticket);
