using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed class ExplicitSourceIdentityPreflightTests
{
    [Fact]
    public void TerminalLegacyJob_DoesNotBlockExplicitMode()
    {
        var job = CreateJob(AgentJobStatus.Succeeded, sourceIdentity: null);

        Assert.Null(ExplicitSourceIdentityPreflight.Inspect(job));
    }

    [Fact]
    public void NonTerminalJob_RequiresValidRequestIdentity()
    {
        var issue = ExplicitSourceIdentityPreflight.Inspect(CreateJob(AgentJobStatus.Queued, sourceIdentity: null));

        Assert.NotNull(issue);
        Assert.Equal(ExplicitSourceIdentityIssueCode.InvalidRequestSourceIdentity, issue.Code);
    }

    [Fact]
    public void DecisionJob_RequiresApprovalCheckpointAndCheckpointIdentity()
    {
        var withoutCheckpoint = CreateJob(AgentJobStatus.AwaitingApproval, "tenant/storage/repo");
        var missingCheckpointIssue = ExplicitSourceIdentityPreflight.Inspect(withoutCheckpoint);

        withoutCheckpoint.Result = new AgentRunResult { Approval = new ApprovalCheckpoint() };
        var missingIdentityIssue = ExplicitSourceIdentityPreflight.Inspect(withoutCheckpoint);

        Assert.Equal(ExplicitSourceIdentityIssueCode.MissingApprovalCheckpoint, missingCheckpointIssue?.Code);
        Assert.Equal(ExplicitSourceIdentityIssueCode.InvalidCheckpointSourceIdentity, missingIdentityIssue?.Code);
    }

    [Fact]
    public void DecisionJob_RejectsMismatchButAcceptsEquivalentNormalization()
    {
        var job = CreateJob(AgentJobStatus.ApprovalIntegrating, " tenant/storage/repo ");
        job.Result = new AgentRunResult
        {
            Approval = new ApprovalCheckpoint { SourceLockIdentity = "tenant/storage/other" }
        };

        var mismatch = ExplicitSourceIdentityPreflight.Inspect(job);
        job.Result.Approval.SourceLockIdentity = "tenant/storage/repo";
        var compatible = ExplicitSourceIdentityPreflight.Inspect(job);

        Assert.Equal(ExplicitSourceIdentityIssueCode.SourceIdentityMismatch, mismatch?.Code);
        Assert.Null(compatible);
    }

    private static AgentRunJob CreateJob(AgentJobStatus status, string? sourceIdentity) => new()
    {
        JobId = Guid.NewGuid(),
        Status = status,
        Request = new AgentRunRequest
        {
            ProjectPath = "/workspace/repo",
            SourceIdentity = sourceIdentity
        }
    };
}
