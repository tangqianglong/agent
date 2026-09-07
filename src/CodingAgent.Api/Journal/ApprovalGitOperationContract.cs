using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Utilities;

namespace CodingAgent.Api.Journal;

/// <summary>
/// Stable ActionOperation identity and receipt contract for the approval cherry-pick side effect.
/// The contract binds the operation to immutable Git evidence without persisting source contents or
/// physical repository paths in the journal.
/// </summary>
public static class ApprovalGitOperationContract
{
    public const string NodeType = "approval/git-integration";
    public const string ActionType = "git/cherry-pick";
    public const string HandlerVersion = "approval-git-integration/v1";
    public const short SchemaVersion = 1;
    public const string ReceiptContractVersion = "approval-git-integration-receipt/v1";
    public const string VerificationContractVersion = "approval-git-integration-verification/v1";

    public static ApprovalGitPreparedOperation Create(ApprovalGitOperationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ValidateInput(input);

        var sourceIdentityHash = HashUtf8(input.SourceIdentity);
        var envelope = new OperationInputEnvelope(
            ActionType,
            HandlerVersion,
            new ApprovalGitSemanticInput(
                input.DecisionOperationId,
                input.BaseHeadSha.ToLowerInvariant(),
                input.CandidateCommitSha.ToLowerInvariant(),
                input.CandidateParentSha.ToLowerInvariant(),
                input.CandidateTreeSha.ToLowerInvariant(),
                input.CandidateMessageHash.ToLowerInvariant(),
                input.CandidatePatchSetHash.ToLowerInvariant(),
                input.CandidatePostTreeHash.ToLowerInvariant(),
                input.CandidateAffectedPathsHash.ToLowerInvariant()),
            new ApprovalGitEnvironmentFingerprint(
                sourceIdentityHash,
                input.RunAttemptId),
            new ApprovalGitVerificationContract(
                ApprovalGitEvidence.DecisionVersion,
                ApprovalGitEvidence.CandidateVersion,
                ApprovalGitEvidence.IntegrationVersion,
                RequireExactSourceTrailer: true,
                RequireFrozenBaseParent: true));

        var nodeKey = $"approval-decision/{input.DecisionOperationId:N}";
        var actionKey = "repository-integrate";
        var identity = OperationIdentity.CreateOperation(
            input.JobId,
            input.AttemptNo,
            nodeKey,
            actionKey,
            envelope);
        if (identity.Node.RunAttempt.RunAttemptId != input.RunAttemptId)
        {
            throw new ArgumentException(
                "Approval Git RunAttemptId does not match the deterministic JobId/AttemptNo identity.",
                nameof(input));
        }

        return new ApprovalGitPreparedOperation(
            identity,
            new NodeExecutionDefinition(
                identity.Node.NodeExecutionId,
                input.RunAttemptId,
                identity.Node.NodeKey,
                NodeType,
                identity.Input.InputHash,
                HandlerVersion,
                SchemaVersion),
            new ActionOperationDefinition(
                identity.OperationId,
                identity.Node.NodeExecutionId,
                identity.ActionKey,
                ActionType,
                ActionReplayClass.VerifyThenRetry,
                identity.Input.InputHash,
                HandlerVersion,
                SchemaVersion,
                $"job://{input.JobId:N}/approval/{input.DecisionOperationId:N}"),
            $"git-cherry-pick://{sourceIdentityHash}/{identity.OperationId:N}");
    }

    public static ApprovalGitReceiptHashes CreateReceiptHashes(
        ApprovalGitPreparedOperation operation,
        ApprovalGitIntegrationReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.DecisionOperationId == Guid.Empty ||
            receipt.DecisionOperationId != operation.Identity.NodeKeyDecisionOperationId())
        {
            throw new ArgumentException(
                "Approval Git receipt decision operation identity does not match the prepared operation.",
                nameof(receipt));
        }
        if (receipt.OperationId != operation.Identity.OperationId)
            throw new ArgumentException("Approval Git receipt OperationId does not match the prepared operation.", nameof(receipt));
        if (!ApprovalGitEvidence.IsFullObjectId(receipt.CandidateCommitSha) ||
            !ApprovalGitEvidence.IsFullObjectId(receipt.IntegrationHeadSha) ||
            !ApprovalGitEvidence.IsFullObjectId(receipt.ParentSha) ||
            !ApprovalGitEvidence.IsFullObjectId(receipt.TreeSha) ||
            !ApprovalGitEvidence.IsSha256(receipt.MessageHash) ||
            !ApprovalGitEvidence.IsSha256(receipt.IdentityHash))
        {
            throw new ArgumentException("Approval Git receipt contains invalid Git evidence.", nameof(receipt));
        }

        var canonicalReceipt = new ApprovalGitCanonicalReceipt(
            ReceiptContractVersion,
            receipt.DecisionOperationId,
            receipt.OperationId,
            receipt.CandidateCommitSha.ToLowerInvariant(),
            receipt.IntegrationHeadSha.ToLowerInvariant(),
            receipt.ParentSha.ToLowerInvariant(),
            receipt.TreeSha.ToLowerInvariant(),
            receipt.MessageHash.ToLowerInvariant(),
            receipt.IdentityHash.ToLowerInvariant());
        var outputHash = HashCanonical(canonicalReceipt);
        var verificationHash = HashCanonical(new ApprovalGitCanonicalVerification(
            VerificationContractVersion,
            receipt.OperationId,
            outputHash,
            receipt.IntegrationHeadSha.ToLowerInvariant(),
            receipt.IdentityHash.ToLowerInvariant(),
            RequireExactSourceTrailer: true,
            RequireFrozenBaseParent: true));
        return new ApprovalGitReceiptHashes(outputHash, verificationHash);
    }

    private static void ValidateInput(ApprovalGitOperationInput input)
    {
        if (input.JobId == Guid.Empty || input.AttemptNo <= 0 || input.RunAttemptId == Guid.Empty ||
            input.DecisionOperationId == Guid.Empty)
            throw new ArgumentException("Approval Git operation contains an invalid durable identity.", nameof(input));
        ArgumentException.ThrowIfNullOrWhiteSpace(input.SourceIdentity);
        if (input.SourceIdentity.Length > 4096 || input.SourceIdentity.Any(char.IsControl))
            throw new ArgumentException("Approval Git source identity is invalid.", nameof(input));
        foreach (var objectId in new[]
                 {
                     input.BaseHeadSha,
                     input.CandidateCommitSha,
                     input.CandidateParentSha,
                     input.CandidateTreeSha
                 })
        {
            if (!ApprovalGitEvidence.IsFullObjectId(objectId))
                throw new ArgumentException("Approval Git operation contains an invalid Git object ID.", nameof(input));
        }
        foreach (var hash in new[]
                 {
                     input.CandidateMessageHash,
                     input.CandidatePatchSetHash,
                     input.CandidatePostTreeHash,
                     input.CandidateAffectedPathsHash
                 })
        {
            if (!ApprovalGitEvidence.IsSha256(hash))
                throw new ArgumentException("Approval Git operation contains an invalid SHA-256 evidence value.", nameof(input));
        }
        if (!string.Equals(input.BaseHeadSha, input.CandidateParentSha, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Approval Git candidate parent must equal the frozen base HEAD.", nameof(input));
    }

    private static string HashCanonical<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(CanonicalJsonV1.SerializeToUtf8Bytes(value))).ToLowerInvariant();

    private static string HashUtf8(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record ApprovalGitSemanticInput(
        Guid DecisionOperationId,
        string BaseHeadSha,
        string CandidateCommitSha,
        string CandidateParentSha,
        string CandidateTreeSha,
        string CandidateMessageHash,
        string CandidatePatchSetHash,
        string CandidatePostTreeHash,
        string CandidateAffectedPathsHash);

    private sealed record ApprovalGitEnvironmentFingerprint(
        string SourceIdentityHash,
        Guid RunAttemptId);

    private sealed record ApprovalGitVerificationContract(
        int DecisionJournalVersion,
        int CandidateEvidenceVersion,
        int IntegrationEvidenceVersion,
        bool RequireExactSourceTrailer,
        bool RequireFrozenBaseParent);

    private sealed record ApprovalGitCanonicalReceipt(
        string ContractVersion,
        Guid DecisionOperationId,
        Guid OperationId,
        string CandidateCommitSha,
        string IntegrationHeadSha,
        string ParentSha,
        string TreeSha,
        string MessageHash,
        string IdentityHash);

    private sealed record ApprovalGitCanonicalVerification(
        string ContractVersion,
        Guid OperationId,
        string OutputHash,
        string IntegrationHeadSha,
        string IdentityHash,
        bool RequireExactSourceTrailer,
        bool RequireFrozenBaseParent);

    private static Guid NodeKeyDecisionOperationId(this PreparedOperationIdentity identity)
    {
        const string prefix = "approval-decision/";
        if (!identity.Node.NodeKey.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(identity.Node.NodeKey[prefix.Length..], "N", out var decisionOperationId))
            throw new InvalidOperationException("Prepared approval Git operation has an invalid node identity.");
        return decisionOperationId;
    }
}

public sealed record ApprovalGitOperationInput(
    Guid JobId,
    int AttemptNo,
    Guid RunAttemptId,
    Guid DecisionOperationId,
    string SourceIdentity,
    string BaseHeadSha,
    string CandidateCommitSha,
    string CandidateParentSha,
    string CandidateTreeSha,
    string CandidateMessageHash,
    string CandidatePatchSetHash,
    string CandidatePostTreeHash,
    string CandidateAffectedPathsHash);

public sealed record ApprovalGitPreparedOperation(
    PreparedOperationIdentity Identity,
    NodeExecutionDefinition NodeDefinition,
    ActionOperationDefinition OperationDefinition,
    string ExternalIdentity);

public sealed record ApprovalGitIntegrationReceipt(
    Guid DecisionOperationId,
    Guid OperationId,
    string CandidateCommitSha,
    string IntegrationHeadSha,
    string ParentSha,
    string TreeSha,
    string MessageHash,
    string IdentityHash);

public sealed record ApprovalGitReceiptHashes(string OutputHash, string VerificationHash);
