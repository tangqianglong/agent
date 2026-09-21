using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.Api.Jobs;

/// <summary>Controls durable background job admission, concurrency, recovery, and retention.</summary>
public sealed class AgentJobOptions
{
    public const string SectionName = "AgentJobs";
    public const string EventStreamRateLimitPolicyName = "job-events";
    public const int DefaultShutdownFinalizationReserveSeconds = 30;
    public const int DefaultCommandApprovalTtlSeconds = 86_400;
    public const int DefaultMaxJobPayloadUtf8Bytes = 8_000_000;
    public const int DefaultMaxEventPayloadUtf8Bytes = 1_000_000;
    public const int DefaultMaxReadPayloadUtf8Bytes = 64_000_000;
    public const int DefaultMaxConcurrentSqlPayloadReads = 4;
    public const int MaximumConfiguredConcurrentSqlPayloadReads = 64;
    public const int MaximumConfiguredReadPayloadUtf8Bytes = 256_000_000;
    public const int MaximumConfiguredJobPayloadUtf8Bytes = 32_000_000;
    public const int MaximumConfiguredEventPayloadUtf8Bytes = 8_000_000;

    /// <summary>Maximum serialized UTF-8 bytes for one SQL job, on both read and write. Not a process-memory budget.</summary>
    public int MaxJobPayloadUtf8Bytes { get; set; } = DefaultMaxJobPayloadUtf8Bytes;

    /// <summary>Maximum serialized UTF-8 bytes for one SQL event, on both read and write. Not a read-batch budget.</summary>
    public int MaxEventPayloadUtf8Bytes { get; set; } = DefaultMaxEventPayloadUtf8Bytes;

    // Aggregate wire bytes for one SQL load, including its job and event queries.
    public int MaxReadPayloadUtf8Bytes { get; set; } = DefaultMaxReadPayloadUtf8Bytes;

    /// <summary>Maximum concurrent SQL payload loads/claims per store instance; full capacity rejects without queueing.</summary>
    public int MaxConcurrentSqlPayloadReads { get; set; } = DefaultMaxConcurrentSqlPayloadReads;


    /// <summary>Maximum number of agent runs that may execute concurrently in this process.</summary>
    public int MaxConcurrentJobs { get; set; } = 2;

    /// <summary>Maximum admitted jobs waiting or running. New submissions are rejected when this limit is reached.</summary>
    public int MaxQueueDepth { get; set; } = 100;

    /// <summary>Maximum total attempts in one retry lineage, including the root attempt.</summary>
    public int MaxAttemptsPerLineage { get; set; } = 10;

    /// <summary>Maximum progress events retained per process-local job snapshot.</summary>
    public int MaxEventsPerJob { get; set; } = 5_000;

    /// <summary>Maximum progress events returned by any job store in one SSE poll.</summary>
    public int EventReadBatchSize { get; set; } = 250;

    /// <summary>Maximum SSE event streams admitted concurrently by one API process.</summary>
    public int MaxConcurrentEventStreams { get; set; } = 64;

    /// <summary>Retry-After value returned when the per-process SSE stream budget is exhausted.</summary>
    public int EventStreamRetryAfterSeconds { get; set; } = 1;

    /// <summary>Whether jobs interrupted by an unclean process restart are put back in the queue.</summary>
    public bool RecoverInterruptedJobs { get; set; } = true;

    /// <summary>SQL Worker lease duration. A killed worker can be replaced after this window.</summary>
    public int LeaseDurationSeconds { get; set; } = 90;

    /// <summary>How often a live worker renews its SQL lease and observes cancellation requests.</summary>
    public int LeaseHeartbeatSeconds { get; set; } = 20;

    /// <summary>Lifetime of one exact durable command approval request.</summary>
    public int CommandApprovalTtlSeconds { get; set; } = DefaultCommandApprovalTtlSeconds;

    /// <summary>Delay used when no durable SQL job is currently claimable.</summary>
    public int DurablePollIntervalMilliseconds { get; set; } = 500;

    /// <summary>Maximum delay after repeated durable SQL claim failures.</summary>
    public int DurablePollMaxBackoffSeconds { get; set; } = 30;

    /// <summary>Symmetric jitter applied to idle polling and claim-failure backoff (0 to 0.5).</summary>
    public double DurablePollJitterRatio { get; set; } = 0.2;

    /// <summary>Initial durable delay after a transient Developer receipt signing failure.</summary>
    public int DeveloperReceiptSigningRecoveryInitialBackoffSeconds { get; set; } =
        DeveloperReceiptSigningUnavailableException.DefaultRetryDelaySeconds;

    /// <summary>Maximum durable delay between Developer receipt signing recovery attempts.</summary>
    public int DeveloperReceiptSigningRecoveryMaxBackoffSeconds { get; set; } = 300;

    /// <summary>Maximum automatic Developer receipt signing recoveries before fail-closed ManualRecovery.</summary>
    public int DeveloperReceiptSigningRecoveryMaxAttempts { get; set; } = 5;

    /// <summary>Positive jitter added to signing recovery delays without retrying earlier (0 to 0.5).</summary>
    public double DeveloperReceiptSigningRecoveryJitterRatio { get; set; } = 0.2;

    /// <summary>Initial durable delay after a recoverable source-mutation lease loss.</summary>
    public int SourceLeaseRecoveryInitialBackoffSeconds { get; set; } = 5;

    /// <summary>Maximum durable delay between source-mutation lease recovery attempts.</summary>
    public int SourceLeaseRecoveryMaxBackoffSeconds { get; set; } = 300;

    /// <summary>Maximum automatic source-mutation lease recoveries before fail-closed ManualRecovery.</summary>
    public int SourceLeaseRecoveryMaxAttempts { get; set; } = 5;

    /// <summary>Positive jitter added to source-lease recovery delays without retrying earlier (0 to 0.5).</summary>
    public double SourceLeaseRecoveryJitterRatio { get; set; } = 0.2;

    /// <summary>Positive jitter added to runtime-admission retry delays without retrying earlier (0 to 0.5).</summary>
    public double WorkerAdmissionRetryJitterRatio { get; set; } = 0.2;

    /// <summary>Maximum wall-clock duration of one process-wide Worker admission check.</summary>
    public int WorkerAdmissionCheckTimeoutSeconds { get; set; } = 10;

    /// <summary>Maximum shortening jitter for runtime-admission cache refresh delays (0 to 0.5).</summary>
    public double WorkerAdmissionRefreshJitterRatio { get; set; } = 0.2;

    /// <summary>Maximum time to let active Worker executions finish after claims have stopped.</summary>
    public int ShutdownDrainSeconds { get; set; } = 120;

    /// <summary>Bounded time reserved after forced cancellation for fenced recovery writes and final telemetry.</summary>
    public int ShutdownFinalizationReserveSeconds { get; set; } = DefaultShutdownFinalizationReserveSeconds;

    /// <summary>Optional stable node identifier prefix. An instance-unique suffix is always added.</summary>
    public string WorkerId { get; set; } = Environment.MachineName;
}

public sealed class AgentJobQueueFullException(int capacity)
    : InvalidOperationException($"Agent job queue is at its configured capacity ({capacity}).")
{
    public int Capacity { get; } = capacity;
}

public sealed record AgentJobSubmissionResult(AgentRunJob Job, bool Replayed);

public sealed class AgentJobIdempotencyConflictException()
    : InvalidOperationException("The Idempotency-Key is already associated with a different job submission.");

public sealed class AgentJobDecisionConflictException(Guid jobId, Exception? innerException = null)
    : InvalidOperationException(
        "The job already has a different durable approval decision or is no longer decision-eligible.",
        innerException)
{
    public Guid JobId { get; } = jobId;
}

public sealed class AgentJobDecisionIdempotencyConflictException(Guid jobId, Exception? innerException = null)
    : InvalidOperationException(
        "The Idempotency-Key is already associated with a different approve/reject request.",
        innerException)
{
    public Guid JobId { get; } = jobId;
}

public sealed class AgentJobDecisionIdempotencyUnavailableException()
    : InvalidOperationException(
        "Durable approve/reject idempotency is unavailable for the configured job store.");

public sealed class AgentJobCancellationConflictException(Guid jobId, Exception? innerException = null)
    : InvalidOperationException(
        "Cancellation cannot interrupt an active approval integration or rejection decision. " +
        "Wait for the durable decision to settle, then inspect the authoritative job state.",
        innerException)
{
    public Guid JobId { get; } = jobId;
}

public sealed class AgentJobCancellationIdempotencyConflictException(Guid jobId, Exception? innerException = null)
    : InvalidOperationException(
        "The Idempotency-Key is already associated with a different cancellation request.",
        innerException)
{
    public Guid JobId { get; } = jobId;
}

public sealed class AgentJobCancellationIdempotencyUnavailableException()
    : InvalidOperationException(
        "Durable cancellation idempotency is unavailable for the configured job store.");

public sealed class AgentJobInvalidIdempotencyKeyException(string message)
    : ArgumentException(message);

public sealed class AgentJobInvalidSourceIdentityException(string message)
    : ArgumentException(message);

public sealed class AgentJobFencingTokenExhaustedException()
    : InvalidOperationException("The durable agent job fencing token capacity is exhausted.");
