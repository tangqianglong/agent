using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.IntegrationTests;

public sealed class ApprovalGitOperationContractTests
{
    [Fact]
    public void Create_SameInputProducesStableIdentityAndDoesNotPersistRawSourceIdentity()
    {
        var input = CreateInput();

        var first = ApprovalGitOperationContract.Create(input);
        var second = ApprovalGitOperationContract.Create(input);

        Assert.Equal(first.Identity.Node.NodeExecutionId, second.Identity.Node.NodeExecutionId);
        Assert.Equal(first.Identity.OperationId, second.Identity.OperationId);
        Assert.Equal(first.Identity.Input.InputHash, second.Identity.Input.InputHash);
        Assert.Equal(first.Identity.Input.CanonicalJson, second.Identity.Input.CanonicalJson);
        Assert.Equal(first.ExternalIdentity, second.ExternalIdentity);
        Assert.Equal($"approval-decision/{input.DecisionOperationId:N}", first.NodeDefinition.NodeKey);
        Assert.Equal(ActionReplayClass.VerifyThenRetry, first.OperationDefinition.ReplayClass);
        Assert.DoesNotContain(input.SourceIdentity, first.Identity.Input.CanonicalJson, StringComparison.Ordinal);
        Assert.DoesNotContain(input.SourceIdentity, first.ExternalIdentity, StringComparison.Ordinal);
        Assert.StartsWith("git-cherry-pick://", first.ExternalIdentity, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_ChangingAnyFrozenEvidenceChangesInputHashAndOperationId()
    {
        var baselineInput = CreateInput();
        var baseline = ApprovalGitOperationContract.Create(baselineInput);
        var variants = new[]
        {
            baselineInput with { DecisionOperationId = Guid.Parse("10000000-0000-0000-0000-000000000009") },
            baselineInput with { SourceIdentity = "source-sha256:" + new string('9', 64) },
            baselineInput with { BaseHeadSha = new string('9', 40), CandidateParentSha = new string('9', 40) },
            baselineInput with { CandidateCommitSha = new string('8', 40) },
            baselineInput with { CandidateTreeSha = new string('7', 40) },
            baselineInput with { CandidateMessageHash = new string('6', 64) },
            baselineInput with { CandidatePatchSetHash = new string('5', 64) },
            baselineInput with { CandidatePostTreeHash = new string('4', 64) },
            baselineInput with { CandidateAffectedPathsHash = new string('3', 64) }
        };

        foreach (var variant in variants)
        {
            var prepared = ApprovalGitOperationContract.Create(variant);
            Assert.NotEqual(baseline.Identity.Input.InputHash, prepared.Identity.Input.InputHash);
            Assert.NotEqual(baseline.Identity.OperationId, prepared.Identity.OperationId);
        }
    }

    [Fact]
    public void Create_RejectsRunAttemptIdentityMismatch()
    {
        var input = CreateInput() with { RunAttemptId = Guid.Parse("20000000-0000-0000-0000-000000000001") };

        var exception = Assert.Throws<ArgumentException>(() => ApprovalGitOperationContract.Create(input));

        Assert.Contains("RunAttemptId", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_RejectsCandidateParentThatDoesNotEqualFrozenBase()
    {
        var input = CreateInput() with { CandidateParentSha = new string('9', 40) };

        var exception = Assert.Throws<ArgumentException>(() => ApprovalGitOperationContract.Create(input));

        Assert.Contains("candidate parent", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateReceiptHashes_SameReceiptIsStableAndAnyIntegrationEvidenceChangeChangesHashes()
    {
        var operation = ApprovalGitOperationContract.Create(CreateInput());
        var baselineReceipt = CreateReceipt(operation);
        var baseline = ApprovalGitOperationContract.CreateReceiptHashes(operation, baselineReceipt);
        var repeated = ApprovalGitOperationContract.CreateReceiptHashes(operation, baselineReceipt);
        var variants = new[]
        {
            baselineReceipt with { CandidateCommitSha = new string('9', 40) },
            baselineReceipt with { IntegrationHeadSha = new string('8', 40) },
            baselineReceipt with { ParentSha = new string('7', 40) },
            baselineReceipt with { TreeSha = new string('6', 40) },
            baselineReceipt with { MessageHash = new string('5', 64) },
            baselineReceipt with { IdentityHash = new string('4', 64) }
        };

        Assert.Equal(baseline, repeated);
        foreach (var variant in variants)
        {
            var changed = ApprovalGitOperationContract.CreateReceiptHashes(operation, variant);
            Assert.NotEqual(baseline.OutputHash, changed.OutputHash);
            Assert.NotEqual(baseline.VerificationHash, changed.VerificationHash);
        }
    }

    [Fact]
    public void CreateReceiptHashes_RejectsDecisionOperationMismatch()
    {
        var operation = ApprovalGitOperationContract.Create(CreateInput());
        var receipt = CreateReceipt(operation) with
        {
            DecisionOperationId = Guid.Parse("30000000-0000-0000-0000-000000000001")
        };

        var exception = Assert.Throws<ArgumentException>(
            () => ApprovalGitOperationContract.CreateReceiptHashes(operation, receipt));

        Assert.Contains("decision operation", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateReceiptHashes_RejectsOperationMismatch()
    {
        var operation = ApprovalGitOperationContract.Create(CreateInput());
        var receipt = CreateReceipt(operation) with
        {
            OperationId = Guid.Parse("40000000-0000-0000-0000-000000000001")
        };

        var exception = Assert.Throws<ArgumentException>(
            () => ApprovalGitOperationContract.CreateReceiptHashes(operation, receipt));

        Assert.Contains("OperationId", exception.Message, StringComparison.Ordinal);
    }

    private static ApprovalGitOperationInput CreateInput()
    {
        var jobId = Guid.Parse("10000000-0000-0000-0000-000000000001");
        const int attemptNo = 1;
        return new ApprovalGitOperationInput(
            jobId,
            attemptNo,
            OperationIdentity.CreateRunAttemptId(jobId, attemptNo),
            Guid.Parse("10000000-0000-0000-0000-000000000002"),
            "source-sha256:" + new string('1', 64),
            new string('a', 40),
            new string('c', 40),
            new string('a', 40),
            new string('2', 40),
            new string('b', 64),
            new string('c', 64),
            new string('d', 64),
            new string('e', 64));
    }

    private static ApprovalGitIntegrationReceipt CreateReceipt(ApprovalGitPreparedOperation operation) => new(
        Guid.ParseExact(operation.NodeDefinition.NodeKey["approval-decision/".Length..], "N"),
        operation.Identity.OperationId,
        new string('c', 40),
        new string('d', 40),
        new string('a', 40),
        new string('2', 40),
        new string('f', 64),
        new string('1', 64));
}
