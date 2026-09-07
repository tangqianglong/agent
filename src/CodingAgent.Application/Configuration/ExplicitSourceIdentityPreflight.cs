using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Configuration;

public enum ExplicitSourceIdentityIssueCode
{
    InvalidRequestSourceIdentity,
    MissingApprovalCheckpoint,
    InvalidCheckpointSourceIdentity,
    SourceIdentityMismatch
}

public sealed record ExplicitSourceIdentityIssue(
    Guid JobId,
    AgentJobStatus Status,
    ExplicitSourceIdentityIssueCode Code,
    string Message,
    string Remediation);

/// <summary>
/// Read-only compatibility inspection shared by Worker startup and the offline/SQL preflight tool.
/// It never invents or writes an identity because doing so without the authoritative source registry
/// could bind a legacy job to the wrong distributed mutation lock.
/// </summary>
public static class ExplicitSourceIdentityPreflight
{
    public static IReadOnlyList<ExplicitSourceIdentityIssue> Inspect(IEnumerable<AgentRunJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return jobs.Select(Inspect).Where(issue => issue is not null).Cast<ExplicitSourceIdentityIssue>().ToArray();
    }

    public static ExplicitSourceIdentityIssue? Inspect(AgentRunJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.IsTerminal)
            return null;

        string requestIdentity;
        try
        {
            requestIdentity = SourceMutationIdentity.Normalize(job.Request.SourceIdentity ?? throw new ArgumentException(
                "sourceIdentity is missing."));
        }
        catch (ArgumentException exception)
        {
            return new ExplicitSourceIdentityIssue(
                job.JobId,
                job.Status,
                ExplicitSourceIdentityIssueCode.InvalidRequestSourceIdentity,
                $"Non-terminal job {job.JobId} is incompatible with Explicit source-lock mode: {exception.Message}",
                "Drain Workers and migrate, complete, reject, or isolate the legacy job before startup.");
        }

        if (job.Status is not (AgentJobStatus.AwaitingApproval or
            AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting))
        {
            return null;
        }

        var checkpoint = job.Result?.Approval;
        if (checkpoint is null)
        {
            return new ExplicitSourceIdentityIssue(
                job.JobId,
                job.Status,
                ExplicitSourceIdentityIssueCode.MissingApprovalCheckpoint,
                $"Non-terminal decision job {job.JobId} has no approval checkpoint.",
                "Complete, reject, or isolate the legacy decision job before startup.");
        }

        string checkpointIdentity;
        try
        {
            checkpointIdentity = SourceMutationIdentity.Normalize(
                checkpoint.SourceLockIdentity ?? throw new ArgumentException("SourceLockIdentity is missing."));
        }
        catch (ArgumentException exception)
        {
            return new ExplicitSourceIdentityIssue(
                job.JobId,
                job.Status,
                ExplicitSourceIdentityIssueCode.InvalidCheckpointSourceIdentity,
                $"Decision job {job.JobId} is incompatible with Explicit source-lock mode: {exception.Message}",
                "Complete, reject, or isolate the legacy approval checkpoint before startup.");
        }

        if (string.Equals(requestIdentity, checkpointIdentity, StringComparison.Ordinal))
            return null;

        return new ExplicitSourceIdentityIssue(
            job.JobId,
            job.Status,
            ExplicitSourceIdentityIssueCode.SourceIdentityMismatch,
            $"Decision job {job.JobId} request sourceIdentity does not match its approval checkpoint.",
            "Do not rewrite SQL payloads in place; isolate the job and reconcile it against the authoritative source registry.");
    }
}
