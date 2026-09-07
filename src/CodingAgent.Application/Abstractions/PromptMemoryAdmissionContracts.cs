namespace CodingAgent.Application.Abstractions;

/// <summary>
/// Fixed reasons why process-local prompt-memory admission can reject an operation before prompt
/// materialization or provider dispatch.
/// </summary>
public enum AgentPromptMemoryAdmissionFailure
{
    QueueFull,
    CapacityTimeout
}

/// <summary>
/// A retryable, process-local capacity rejection. Internal sizing remains available to trusted code
/// and logs, while API and durable-job projections must use the stable sanitized properties.
/// </summary>
public sealed class AgentPromptMemoryAdmissionRejectedException : InvalidOperationException
{
    public const string QueueFullFailureCode = "agent_prompt_memory_queue_full";
    public const string CapacityTimeoutFailureCode = "agent_prompt_memory_capacity_timeout";
    public const int DefaultRetryAfterSeconds = 5;
    public const string PublicFailureMessage =
        "Execution capacity is temporarily unavailable; retry this job later.";
    public const string PublicProblemDetail =
        "Execution stopped before the rejected prompt operation was dispatched.";

    public AgentPromptMemoryAdmissionRejectedException(
        AgentPromptMemoryAdmissionFailure failure,
        long requestedCharacters,
        long capacityCharacters)
        : this(failure, requestedCharacters, capacityCharacters, TimeSpan.FromSeconds(DefaultRetryAfterSeconds))
    {
    }

    public AgentPromptMemoryAdmissionRejectedException(
        AgentPromptMemoryAdmissionFailure failure,
        long requestedCharacters,
        long capacityCharacters,
        TimeSpan retryAfter)
        : base(CreateInternalMessage(failure, requestedCharacters, capacityCharacters))
    {
        if (requestedCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedCharacters));
        if (capacityCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacityCharacters));
        if (retryAfter <= TimeSpan.Zero || retryAfter == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(retryAfter));

        Failure = failure;
        RequestedCharacters = requestedCharacters;
        CapacityCharacters = capacityCharacters;
        RetryAfter = retryAfter;
    }

    public AgentPromptMemoryAdmissionFailure Failure { get; }
    public string FailureCode => Failure switch
    {
        AgentPromptMemoryAdmissionFailure.QueueFull => QueueFullFailureCode,
        AgentPromptMemoryAdmissionFailure.CapacityTimeout => CapacityTimeoutFailureCode,
        _ => throw UnknownFailure(Failure)
    };
    public string PublicMessage => PublicFailureMessage;
    public TimeSpan RetryAfter { get; }
    public int RetryAfterSeconds => (int)Math.Clamp(
        Math.Ceiling(RetryAfter.TotalSeconds),
        1,
        int.MaxValue);
    public string TelemetryReason => Failure switch
    {
        AgentPromptMemoryAdmissionFailure.QueueFull => "queue-full",
        AgentPromptMemoryAdmissionFailure.CapacityTimeout => "capacity-timeout",
        _ => throw UnknownFailure(Failure)
    };
    public long RequestedCharacters { get; }
    public long CapacityCharacters { get; }

    private static string CreateInternalMessage(
        AgentPromptMemoryAdmissionFailure failure,
        long requestedCharacters,
        long capacityCharacters) => failure switch
        {
            AgentPromptMemoryAdmissionFailure.QueueFull =>
                $"Agent prompt memory admission queue is full while reserving {requestedCharacters} characters " +
                $"from the frozen {capacityCharacters} character process budget before prompt materialization.",
            AgentPromptMemoryAdmissionFailure.CapacityTimeout =>
                $"Agent prompt memory admission timed out while reserving {requestedCharacters} characters " +
                $"from the frozen {capacityCharacters} character process budget before prompt materialization.",
            _ => throw UnknownFailure(failure)
        };

    private static ArgumentOutOfRangeException UnknownFailure(AgentPromptMemoryAdmissionFailure failure) =>
        new(nameof(failure), failure, "Unknown prompt memory admission failure.");
}
