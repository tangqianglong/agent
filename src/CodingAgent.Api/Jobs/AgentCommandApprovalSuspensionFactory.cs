using System.Security.Cryptography;
using CodingAgent.Api.Configuration;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Api.Jobs;

internal static class AgentCommandApprovalSuspensionFactory
{
    internal const string RequestReasonCode = "command.approval.required";
    private const string ActorContract = "command-approval-request-actor/v1";
    private const string SuspensionContract = "command-approval-suspension/v2";

    public static AgentCommandApprovalSuspension Create(
        DurableCommandApprovalWaitException exception,
        TimeSpan approvalDuration,
        string sourceIdentity)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var projectScopeSha256 = SourceMutationIdentity.ComputeDigest(sourceIdentity);

        var approvalId = OperationIdentity.CreateCommandApprovalId(exception.OperationId);
        var actorSha256 = ComputeCanonicalSha256(new
        {
            Contract = ActorContract,
            exception.Lease.WorkerVersion,
            exception.Lease.OrchestratorVersion
        });
        var binding = exception.Binding;
        var idempotencyKeySha256 = ComputeCanonicalSha256(new
        {
            Contract = SuspensionContract,
            ApprovalId = FormatCanonicalGuid(approvalId),
            JobId = FormatCanonicalGuid(exception.Lease.JobId),
            RunId = FormatCanonicalGuid(exception.Lease.RunId),
            RunAttemptId = FormatCanonicalGuid(exception.Lease.RunAttemptId),
            exception.Lease.AttemptNo,
            OperationId = FormatCanonicalGuid(exception.OperationId),
            ProjectScopeSchemaVersion = AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion,
            ProjectScopeSha256 = projectScopeSha256,
            Binding = new
            {
                binding.RequestSchemaVersion,
                binding.CommandFingerprintSchemaVersion,
                binding.CommandFingerprintSha256,
                binding.WorkspaceFingerprintSchemaVersion,
                binding.WorkspaceFingerprintSha256,
                binding.HardPolicySchemaVersion,
                binding.HardPolicySha256,
                binding.AuthorizationPolicySchemaVersion,
                binding.AuthorizationPolicySha256,
                binding.ExecutionEnvironmentSchemaVersion,
                binding.ExecutionEnvironmentSha256,
                binding.TargetEnvironmentSchemaVersion,
                binding.TargetEnvironmentSha256,
                binding.ToolArtifactSchemaVersion,
                binding.ToolArtifactSha256,
                binding.OperationInputHash
            }
        });

        return new AgentCommandApprovalSuspension(
            approvalId,
            exception.OperationId,
            AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion,
            projectScopeSha256,
            binding,
            approvalDuration,
            RequestReasonCode,
            actorSha256,
            idempotencyKeySha256);
    }

    private static string ComputeCanonicalSha256(object value) =>
        Convert.ToHexString(SHA256.HashData(CanonicalJsonV1.SerializeToUtf8Bytes(value))).ToLowerInvariant();

    private static string FormatCanonicalGuid(Guid value) => value.ToString("D").ToLowerInvariant();
}
