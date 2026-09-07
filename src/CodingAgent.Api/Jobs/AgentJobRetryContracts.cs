using CodingAgent.Application.Abstractions;

namespace CodingAgent.Api.Jobs;

/// <summary>
/// A stable, sanitized rejection emitted when an explicit durable retry is attempted before the
/// parent overload result's advertised retry delay has elapsed.
/// </summary>
public sealed class AgentJobRetryDeferredException : InvalidOperationException
{
    public const string FailureCode = "agent_job_retry_deferred";
    public const string PublicDetail =
        "The parent job's advertised retry delay has not elapsed.";

    public AgentJobRetryDeferredException(
        AgentPromptMemoryAdmissionFailure cause,
        TimeSpan retryAfter)
        : base(PublicDetail)
    {
        if (retryAfter <= TimeSpan.Zero || retryAfter == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(retryAfter));

        Cause = cause;
        RetryAfter = retryAfter;
    }

    public AgentPromptMemoryAdmissionFailure Cause { get; }
    public string CauseCode => Cause switch
    {
        AgentPromptMemoryAdmissionFailure.QueueFull =>
            AgentPromptMemoryAdmissionRejectedException.QueueFullFailureCode,
        AgentPromptMemoryAdmissionFailure.CapacityTimeout =>
            AgentPromptMemoryAdmissionRejectedException.CapacityTimeoutFailureCode,
        _ => throw new ArgumentOutOfRangeException(nameof(Cause), Cause, "Unknown retry deferral cause.")
    };
    public TimeSpan RetryAfter { get; }
    public int RetryAfterSeconds => (int)Math.Clamp(
        Math.Ceiling(RetryAfter.TotalSeconds),
        1,
        int.MaxValue);
}


/// <summary>
/// Stable, sanitized rejection used when a durable parent already has its one direct retry
/// successor. Distinct or absent idempotency keys must not fork the retry lineage.
/// </summary>
public sealed class AgentJobRetrySuccessorExistsException : InvalidOperationException
{
    public const string FailureCode = "agent_job_retry_successor_exists";
    public const string PublicDetail =
        "The parent job already has a direct retry successor.";

    public AgentJobRetrySuccessorExistsException(Guid parentJobId, Guid successorJobId)
        : base(PublicDetail)
    {
        if (parentJobId == Guid.Empty)
            throw new ArgumentException("Parent job id cannot be empty.", nameof(parentJobId));
        if (successorJobId == Guid.Empty)
            throw new ArgumentException("Successor job id cannot be empty.", nameof(successorJobId));

        ParentJobId = parentJobId;
        SuccessorJobId = successorJobId;
    }

    public Guid ParentJobId { get; }
    public Guid SuccessorJobId { get; }
}

/// <summary>
/// Stable, sanitized rejection used when creating another successor would exceed the configured
/// total-attempt budget for one retry lineage. The root attempt is included in the budget.
/// </summary>
public sealed class AgentJobRetryAttemptLimitReachedException : InvalidOperationException
{
    public const string FailureCode = "agent_job_retry_attempt_limit_reached";
    public const string PublicDetail =
        "The retry lineage has reached its configured attempt limit.";

    public AgentJobRetryAttemptLimitReachedException(int maxAttemptsPerLineage)
        : base(PublicDetail)
    {
        if (maxAttemptsPerLineage <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxAttemptsPerLineage));

        MaxAttemptsPerLineage = maxAttemptsPerLineage;
    }

    public int MaxAttemptsPerLineage { get; }
}
