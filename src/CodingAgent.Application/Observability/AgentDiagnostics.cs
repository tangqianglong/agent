using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Observability;

/// <summary>
/// Stable, payload-free diagnostics surface. OpenTelemetry or any Activity/Meter listener can subscribe
/// without prompts, source code, command arguments, credentials, or model responses entering telemetry.
/// </summary>
public static class AgentDiagnostics
{
    public const string SourceName = "CodingAgent";
    public const string OpenAIRequestBodyLimitRejectionMetricName =
        "coding_agent.openai_request_body_limit.rejections";
    public const string OpenAIResponseBodyLimitRejectionMetricName =
        "coding_agent.openai_response_body_limit.rejections";
    public const string OpenAIRequestBufferAdmissionRejectionMetricName =
        "coding_agent.openai_request_buffer.admission_rejections";
    public const string OpenAIRequestBufferBytesReservedMetricName =
        "coding_agent.openai_request_buffer.bytes_reserved";
    public const string OpenAIRequestBufferBytesQueuedMetricName =
        "coding_agent.openai_request_buffer.bytes_queued";
    public const string OpenAIRequestBufferWaitersMetricName =
        "coding_agent.openai_request_buffer.waiters";
    public const string OpenAIRequestBufferAdmissionWaitMetricName =
        "coding_agent.openai_request_buffer.admission_wait";
    public const string OpenAIResponseBufferAdmissionRejectionMetricName =
        "coding_agent.openai_response_buffer.admission_rejections";
    public const string OpenAIResponseBufferBytesReservedMetricName =
        "coding_agent.openai_response_buffer.bytes_reserved";
    public const string OpenAIResponseBufferWaitersMetricName =
        "coding_agent.openai_response_buffer.waiters";
    public const string OpenAIResponseBufferAdmissionWaitMetricName =
        "coding_agent.openai_response_buffer.admission_wait";
    public const string PromptMemoryAdmissionRejectionMetricName =
        "coding_agent.prompt_memory.admission_rejections";
    public const string RunOverloadProjectionMetricName =
        "coding_agent.run_overload.projections";
    public const string JobRetryDeferralMetricName =
        "coding_agent.job_retry.deferrals";
    public const string JobRetryAttemptLimitRejectionMetricName =
        "coding_agent.job_retry.attempt_limit_rejections";
    public const string JobsCreatedMetricName =
        "coding_agent.jobs.created";
    public const string JobLocalAdmissionUnavailableMetricName =
        "coding_agent.job_submission.local_admission_unavailable";
    public const string RunFinalizationRecoveryMetricName =
        "coding_agent.run_finalization.recoveries";
    public const string RunAttemptSnapshotReconciliationMetricName =
        "coding_agent.run_attempt.snapshot_reconciliations";
    public const string RunAttemptSnapshotPersistenceFailureMetricName =
        "coding_agent.run_attempt.snapshot_persistence_failures";
    public const string LlmTokensSettledMetricName =
        "coding_agent.llm_tokens.settled";
    public const string LlmTokenBudgetExhaustionMetricName =
        "coding_agent.llm_token_budget.exhaustions";
    public const string LlmTokenUsageMissingMetricName =
        "coding_agent.llm_token_usage.missing";
    public const string LlmTokenUsageInvalidMetricName =
        "coding_agent.llm_token_usage.invalid";
    public const string LlmTokenSettlementConflictMetricName =
        "coding_agent.llm_token_settlement.conflicts";
    public const string LlmTokenSettlementErrorMetricName =
        "coding_agent.llm_token_settlement.errors";
    public const string PromptMemoryCharactersReservedMetricName =
        "coding_agent.prompt_memory.characters_reserved";
    public const string PromptMemoryCharactersQueuedMetricName =
        "coding_agent.prompt_memory.characters_queued";
    public const string PromptMemoryWaitersMetricName =
        "coding_agent.prompt_memory.waiters";
    public const string PromptMemoryAdmissionWaitMetricName =
        "coding_agent.prompt_memory.admission_wait";
    public const string HttpCorrelationIdResolutionMetricName =
        "coding_agent.http.correlation_id.resolutions";
    public const string HttpRequestBodyRejectionMetricName =
        "coding_agent.http.request_body.rejections";
    public const string JobEventStreamsActiveMetricName =
        "coding_agent.job_events.streams.active";
    public const string JobEventStreamsRejectedMetricName =
        "coding_agent.job_events.streams.rejected";
    public const string JobEventStreamsClosedMetricName =
        "coding_agent.job_events.streams.closed";
    public const string JobEventCursorResolutionMetricName =
        "coding_agent.job_events.cursor.resolutions";
    public const string CommandApprovalExpiryReaperMetricName =
        "coding_agent.command_approval_expiry.reaper";
    public const string CommitRetentionReaperMetricName =
        "coding_agent.commit_retention.reaper";
    public const string DeveloperSessionCleanupAttemptMetricName =
        "coding_agent.developer_session_cleanup.attempts";
    public const string DeveloperSessionCleanupQuarantinedMetricName =
        "coding_agent.developer_session_cleanup.quarantined";
    public const string DeveloperSessionCleanupReaperMetricName =
        "coding_agent.developer_session_cleanup.reaper";
    public const string DeveloperSessionCleanupCustodyIntegrityMetricName =
        "coding_agent.developer_session_cleanup.custody_integrity";
    public const string CommandReconciliationPublicationMetricName =
        "coding_agent.command_reconciliation.publication";
    public const string CommandReconciliationPublicationPendingMetricName =
        "coding_agent.command_reconciliation.publication_pending";
    public const string CommandReconciliationAttemptMetricName =
        "coding_agent.command_reconciliation.attempts";
    public const string CommandReconciliationDurationMetricName =
        "coding_agent.command_reconciliation.duration";
    public const string CommandExternalCleanupAttemptMetricName =
        "coding_agent.command_external_cleanup.attempts";
    public const string CommandProcessSettlementMetricName =
        "coding_agent.command_process_settlement.attempts";
    public const string LeaseLossMetricName =
        "coding_agent.leases.lost";
    public const string JobRunsCompletedMetricName =
        "coding_agent.job_runs.completed";
    public const string JobRunDurationMetricName =
        "coding_agent.job_run.duration";
    public const string QueueWaitDurationMetricName =
        "coding_agent.queue.wait";
    public const string OpenTelemetryPipelineHeartbeatMetricName =
        "coding_agent.opentelemetry.pipeline.heartbeat";
    public const string OpenTelemetrySelfDiagnosticEventMetricName =
        "coding_agent.opentelemetry.self_diagnostics.events";
    public const string OpenTelemetryDroppedItemMetricName =
        "coding_agent.opentelemetry.items_dropped";
    public const string SqlProjectLockCleanupDispatchInUseMetricName =
        "coding_agent.sql_project_lock.cleanup_dispatch.in_use";
    public const string SqlProjectLockCleanupDispatchRejectionMetricName =
        "coding_agent.sql_project_lock.cleanup_dispatch.rejections";
    public const string SqlProjectLockTerminalAbortPendingMetricName =
        "coding_agent.sql_project_lock.terminal_abort.pending";
    public const string SqlProjectLockTerminalAbortCompletionMetricName =
        "coding_agent.sql_project_lock.terminal_abort.completions";
    public const string SqlDeadlockRetryMetricName =
        "coding_agent.sql.deadlock.retries";
    public const string SqlDeadlockRetryDelayMetricName =
        "coding_agent.sql.deadlock.retry_delay";
    public const string SqlDeadlockExhaustionMetricName =
        "coding_agent.sql.deadlock.exhaustions";
    public const string RestrictedWorkspaceMaterializationAttemptMetricName =
        "coding_agent.restricted_workspace.materialization.attempts";
    public const string RestrictedWorkspaceMaterializationDurationMetricName =
        "coding_agent.restricted_workspace.materialization.duration";
    public const string RestrictedWorkspaceMaterializationEntriesMetricName =
        "coding_agent.restricted_workspace.materialization.entries_observed";
    public const string RestrictedWorkspaceMaterializationFilesMetricName =
        "coding_agent.restricted_workspace.materialization.files_observed";
    public const string RestrictedWorkspaceMaterializationBytesMetricName =
        "coding_agent.restricted_workspace.materialization.bytes_completed";
    public static readonly ActivitySource ActivitySource = new(SourceName, "1.0.0");
    public static readonly Meter Meter = new(SourceName, "1.0.0");

    public static readonly Counter<long> HttpCorrelationIdResolutions =
        Meter.CreateCounter<long>(HttpCorrelationIdResolutionMetricName);
    public static readonly Counter<long> HttpRequestBodyRejections =
        Meter.CreateCounter<long>(HttpRequestBodyRejectionMetricName);
    public static readonly ObservableGauge<long> OpenTelemetryPipelineHeartbeat =
        Meter.CreateObservableGauge<long>(
            OpenTelemetryPipelineHeartbeatMetricName,
            static () => 1,
            "{heartbeat}",
            "Collection-time liveness marker for backend OTLP metrics freshness checks.");
    public static readonly Counter<long> OpenTelemetrySelfDiagnosticEvents =
        Meter.CreateCounter<long>(OpenTelemetrySelfDiagnosticEventMetricName);
    public static readonly Counter<long> OpenTelemetryDroppedItems =
        Meter.CreateCounter<long>(OpenTelemetryDroppedItemMetricName, "{item}");
    public static readonly ObservableGauge<long> SelfDiagnosticDispatchRetained =
        Meter.CreateObservableGauge<long>(
            "coding_agent.opentelemetry.self_diagnostics.dispatch.retained",
            static () => ObserveSelfDiagnosticDispatch(static state => state.Retained),
            "{record}",
            "Process-wide self-diagnostic dispatch retained; fixed metrics/logs plane, all listener instances combined.");
    public static readonly ObservableGauge<long> SelfDiagnosticDispatchActive =
        Meter.CreateObservableGauge<long>(
            "coding_agent.opentelemetry.self_diagnostics.dispatch.active",
            static () => ObserveSelfDiagnosticDispatch(static state => state.Active),
            "{record}",
            "Process-wide self-diagnostic dispatch active; fixed metrics/logs plane, all listener instances combined.");
    public static readonly ObservableCounter<long> SelfDiagnosticDispatchDelivered =
        Meter.CreateObservableCounter<long>(
            "coding_agent.opentelemetry.self_diagnostics.dispatch.delivered",
            static () => ObserveSelfDiagnosticDispatch(static state => state.Delivered),
            "{record}",
            "Process-wide self-diagnostic dispatch delivered; fixed metrics/logs plane, all listener instances combined.");
    public static readonly ObservableCounter<long> SelfDiagnosticDispatchDropped =
        Meter.CreateObservableCounter<long>(
            "coding_agent.opentelemetry.self_diagnostics.dispatch.dropped",
            static () => ObserveSelfDiagnosticDispatch(static state => state.Dropped),
            "{record}",
            "Process-wide self-diagnostic dispatch dropped; fixed metrics/logs plane, all listener instances combined.");
    public static readonly ObservableCounter<long> SelfDiagnosticDispatchFaulted =
        Meter.CreateObservableCounter<long>(
            "coding_agent.opentelemetry.self_diagnostics.dispatch.faulted",
            static () => ObserveSelfDiagnosticDispatch(static state => state.Faulted),
            "{record}",
            "Process-wide self-diagnostic dispatch faulted; fixed metrics/logs plane, all listener instances combined.");
    public static readonly ObservableCounter<long> SelfDiagnosticDispatchRecursiveRejected =
        Meter.CreateObservableCounter<long>(
            "coding_agent.opentelemetry.self_diagnostics.dispatch.recursive_rejected",
            static () => ObserveSelfDiagnosticDispatch(static state => state.RecursiveRejected),
            "{record}",
            "Process-wide self-diagnostic dispatch recursive_rejected; fixed metrics/logs plane, all listener instances combined.");
    public static readonly ObservableCounter<long> SqlProjectLockCleanupDispatchRejections =
        Meter.CreateObservableCounter<long>(
            SqlProjectLockCleanupDispatchRejectionMetricName,
            ObserveSqlProjectLockCleanupDispatchRejections,
            "{operation}",
            "Process-lifetime SQL project-lock cleanup dispatch rejections by fixed phase; observed without invoking listeners on the cleanup path.");
    public static readonly Counter<long> RestrictedWorkspaceMaterializationAttempts =
        Meter.CreateCounter<long>(
            RestrictedWorkspaceMaterializationAttemptMetricName,
            "{attempt}",
            "Restricted-copy workspace materialization attempts by fixed mode, outcome, and reason.");
    private static readonly InstrumentAdvice<double> RestrictedWorkspaceMaterializationDurationAdvice = new()
    {
        HistogramBucketBoundaries = Array.AsReadOnly<double>(
            [0, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 900])
    };
    private static readonly InstrumentAdvice<long> RestrictedWorkspaceMaterializationEntryAdvice = new()
    {
        HistogramBucketBoundaries = Array.AsReadOnly<long>(
            [0, 1, 10, 100, 1_000, 10_000, 50_000, 100_000, 250_000])
    };
    private static readonly InstrumentAdvice<long> RestrictedWorkspaceMaterializationFileAdvice = new()
    {
        HistogramBucketBoundaries = Array.AsReadOnly<long>(
            [0, 1, 10, 100, 1_000, 10_000, 50_000, 100_000])
    };
    private static readonly InstrumentAdvice<long> RestrictedWorkspaceMaterializationByteAdvice = new()
    {
        HistogramBucketBoundaries = Array.AsReadOnly<long>(
            [0, 4_096, 65_536, 1_048_576, 16_777_216, 67_108_864, 268_435_456, 512_000_000, 1_000_000_000, 5_000_000_000])
    };
    public static readonly Histogram<double> RestrictedWorkspaceMaterializationDurationSeconds =
        Meter.CreateHistogram<double>(
            RestrictedWorkspaceMaterializationDurationMetricName,
            unit: "s",
            description: "Restricted-copy workspace materialization duration by fixed mode, outcome, and reason.",
            tags: null,
            advice: RestrictedWorkspaceMaterializationDurationAdvice);
    public static readonly Histogram<long> RestrictedWorkspaceMaterializationEntriesObserved =
        Meter.CreateHistogram<long>(
            RestrictedWorkspaceMaterializationEntriesMetricName,
            unit: "{entry}",
            description: "Source-tree entries counted before a restricted-copy workspace attempt settled.",
            tags: null,
            advice: RestrictedWorkspaceMaterializationEntryAdvice);
    public static readonly Histogram<long> RestrictedWorkspaceMaterializationFilesObserved =
        Meter.CreateHistogram<long>(
            RestrictedWorkspaceMaterializationFilesMetricName,
            unit: "{file}",
            description: "Source files counted before a restricted-copy workspace attempt settled.",
            tags: null,
            advice: RestrictedWorkspaceMaterializationFileAdvice);
    public static readonly Histogram<long> RestrictedWorkspaceMaterializationBytesCompleted =
        Meter.CreateHistogram<long>(
            RestrictedWorkspaceMaterializationBytesMetricName,
            unit: "By",
            description: "Bytes from fully completed source files before a restricted-copy workspace attempt settled.",
            tags: null,
            advice: RestrictedWorkspaceMaterializationByteAdvice);
    private static readonly Counter<long> JobsCreated =
        Meter.CreateCounter<long>(
            JobsCreatedMetricName,
            "{job}",
            "Successfully committed job submissions by fixed storage authority.");
    private static readonly Counter<long> JobRunsCompleted =
        Meter.CreateCounter<long>(JobRunsCompletedMetricName);
    private static readonly Counter<long> LeaseLosses =
        Meter.CreateCounter<long>(
            LeaseLossMetricName,
            "{lease}",
            "Durable job lease-loss fencing and authority-reconciliation observations.");
    public static readonly Counter<long> SourceMutationLeaseRecoveries =
        Meter.CreateCounter<long>("coding_agent.source_mutation_lease.recoveries");
    public static readonly Histogram<double> SourceMutationLeaseRecoveryDelayMilliseconds =
        Meter.CreateHistogram<double>("coding_agent.source_mutation_lease.recovery_delay", "ms");
    public static readonly Counter<long> SourceMutationLeaseRecoveryExhausted =
        Meter.CreateCounter<long>("coding_agent.source_mutation_lease.recovery_exhausted");
    public static readonly Counter<long> DeveloperReceiptSigningRecoveries =
        Meter.CreateCounter<long>("coding_agent.developer_receipt_signing.recoveries");
    public static readonly Histogram<double> DeveloperReceiptSigningRecoveryDelayMilliseconds =
        Meter.CreateHistogram<double>("coding_agent.developer_receipt_signing.recovery_delay", "ms");
    public static readonly Counter<long> DeveloperReceiptSigningRecoveryExhausted =
        Meter.CreateCounter<long>("coding_agent.developer_receipt_signing.recovery_exhausted");
    public static readonly Counter<long> DeveloperReceiptSigningProviderDeadlines =
        Meter.CreateCounter<long>("coding_agent.developer_receipt_signing.provider_deadlines");
    public static readonly Counter<long> DeveloperReceiptSigningProviderAbandonments =
        Meter.CreateCounter<long>("coding_agent.developer_receipt_signing.provider_abandonments");
    public static readonly Counter<long> DeveloperReceiptSigningProviderAdmissionRejections =
        Meter.CreateCounter<long>("coding_agent.developer_receipt_signing.provider_admission_rejections");
    public static readonly Counter<long> DeveloperReceiptSigningProviderCapacityTransitions =
        Meter.CreateCounter<long>("coding_agent.developer_receipt_signing.provider_capacity_transitions");
    public static readonly Counter<long> DeveloperReceiptSigningProviderAvailabilityTransitions =
        Meter.CreateCounter<long>(
            "coding_agent.developer_receipt_signing.provider_availability_transitions");
    public static readonly Counter<long> DeveloperReceiptSigningProviderCapacityInvariantFailures =
        Meter.CreateCounter<long>("coding_agent.developer_receipt_signing.provider_capacity_invariant_failures");
    private static readonly Counter<long> RunFinalizationRecoveries =
        Meter.CreateCounter<long>(
            RunFinalizationRecoveryMetricName,
            "{recovery}",
            "Observed durable run-finalization recovery schedules and persistence failures.");
    private static readonly Counter<long> RunAttemptSnapshotReconciliations =
        Meter.CreateCounter<long>(
            RunAttemptSnapshotReconciliationMetricName,
            "{reconciliation}",
            "Observed terminal RunAttempt snapshot reconciliations.");
    private static readonly Counter<long> RunAttemptSnapshotPersistenceFailures =
        Meter.CreateCounter<long>(
            RunAttemptSnapshotPersistenceFailureMetricName,
            "{failure}",
            "Observed authoritative RunAttempt snapshot persistence failures.");
    private static readonly Counter<long> SqlDeadlockRetries =
        Meter.CreateCounter<long>(
            SqlDeadlockRetryMetricName,
            "{retry}",
            "SQL Server deadlock retries that crossed the delay boundary and will start another database-only attempt.");
    private static readonly Histogram<double> SqlDeadlockRetryDelayMilliseconds =
        Meter.CreateHistogram<double>(
            SqlDeadlockRetryDelayMetricName,
            "ms",
            "Bounded delay completed before a SQL Server deadlock retry starts.");
    private static readonly Counter<long> SqlDeadlockExhaustions =
        Meter.CreateCounter<long>(
            SqlDeadlockExhaustionMetricName,
            "{exhaustion}",
            "SQL Server deadlock victims that reached the configured total-attempt boundary.");
    public static readonly Counter<long> DurableClaimErrors =
        Meter.CreateCounter<long>(
            "coding_agent.durable_claim.errors",
            "{failure}",
            "Durable work-claim failures by fixed worker kind and reason.");
    public static readonly Counter<long> WorkerRuntimeAdmissionDenied =
        Meter.CreateCounter<long>("coding_agent.worker.runtime_admission.denied");
    public static readonly Histogram<double> WorkerRuntimeAdmissionRetryDelayMilliseconds =
        Meter.CreateHistogram<double>("coding_agent.worker.runtime_admission.retry_delay", "ms");
    public static readonly Histogram<double> WorkerRuntimeAdmissionRefreshDelayMilliseconds =
        Meter.CreateHistogram<double>("coding_agent.worker.runtime_admission.refresh_delay", "ms");
    public static readonly Counter<long> WorkerDeploymentRouteAdmissionChecks =
        Meter.CreateCounter<long>("coding_agent.worker.deployment_route_admission.checks");
    public static readonly Histogram<double> WorkerDeploymentRouteAdmissionDurationMilliseconds =
        Meter.CreateHistogram<double>("coding_agent.worker.deployment_route_admission.duration", "ms");
    public static readonly Counter<long> DockerRuntimeOperationAdmissionDenied =
        Meter.CreateCounter<long>("coding_agent.docker.runtime_operation_admission.denied");
    public static readonly Histogram<double> DurableClaimBackoffMilliseconds =
        Meter.CreateHistogram<double>(
            "coding_agent.durable_claim.backoff",
            "ms",
            "Durable work-claim retry delay by fixed worker kind and reason.");

    private static long _workerActiveJobsRun;
    private static long _workerActiveJobsDecision;
    private static long _workerDraining;
    private static long _jobEventStreamsActive;
    private static long _jobEventStreamsRejected;
    private static long _jobEventStreamsClosedApplicationStopping;
    private static long _jobEventStreamsClosedClientCancelled;
    private static long _jobEventStreamsClosedError;
    private static long _jobEventStreamsClosedJobMissing;
    private static long _jobEventStreamsClosedTerminal;
    private static long _jobEventCursorResolutionsMissing;
    private static long _jobEventCursorResolutionsAfter;
    private static long _jobEventCursorResolutionsLastEventId;
    private static long _jobEventCursorResolutionsMatchingBoth;
    private static long _jobEventCursorResolutionsInvalidAfter;
    private static long _jobEventCursorResolutionsInvalidLastEventId;
    private static long _jobEventCursorResolutionsConflict;
    private static long _developerSessionCleanupDeleted;
    private static long _developerSessionCleanupRetry;
    private static long _developerSessionCleanupQuarantinedRenamed;
    private static long _developerSessionCleanupQuarantinedOriginal;
    private static long _developerSessionCleanupReaperClaimLost;
    private static long _developerSessionCleanupReaperDeleted;
    private static long _developerSessionCleanupReaperExhausted;
    private static long _developerSessionCleanupReaperRetry;
    private static long _developerSessionCleanupReaperInvalid;
    private static long _developerSessionCleanupReaperInvalidQuarantine;
    private static long _developerSessionCleanupReaperQuarantineDisappeared;
    private static long _developerSessionCleanupReaperReconciled;
    private static long _developerSessionCleanupReaperQuarantineReconcileFailed;
    private static long _developerSessionCleanupReaperStaleRecoveryMetadataFailed;
    private static long _developerSessionCleanupReaperStalePreparedDeleteFailed;
    private static long _developerSessionCleanupReaperStaleClaimRace;
    private static long _developerSessionCleanupReaperStaleClaimTransitionFailed;
    private static long _developerSessionCleanupReaperClaimRace;
    private static long _developerSessionCleanupReaperClaimMoveFailed;
    private static long _developerSessionCleanupReaperSettlementConflict;
    private static long _developerSessionCleanupReaperSettlementPrepareFailed;
    private static long _developerSessionCleanupReaperSettlementPublishFailed;
    private static long _developerSessionCleanupReaperSettlementDestinationReadFailed;
    private static long _developerSessionCleanupReaperSettlementMoveFailed;
    private static long _developerSessionCleanupReaperSettlementTimestampRefreshFailed;
    private static long _developerSessionCleanupReaperSettlementClaimLost;
    private static long _developerSessionCleanupReaperPendingRecordReadRace;
    private static long _developerSessionCleanupReaperPendingRecordReadFailed;
    private static long _developerSessionCleanupReaperStaleClaimReadRace;
    private static long _developerSessionCleanupReaperStaleClaimReadFailed;
    private static long _developerSessionCleanupReaperStaleDestinationReadRace;
    private static long _developerSessionCleanupReaperStaleDestinationReadFailed;
    private static long _developerSessionCleanupReaperPendingScanEnumerationFailed;
    private static long _developerSessionCleanupReaperAdministrativeScanEnumerationFailed;
    private static long _developerSessionCleanupReaperAdministrativeScanCursorReadFailed;
    private static long _developerSessionCleanupReaperAdministrativeScanCursorWriteFailed;
    private static long _developerSessionCleanupReaperScanCursorReadFailed;
    private static long _developerSessionCleanupReaperScanCursorWriteFailed;
    private static long _developerSessionCleanupReaperCorruptMoveFailed;
    private static long _developerSessionCleanupReaperCorrupt;
    private static long _developerSessionCleanupReaperCorruptClaim;
    private static long _developerSessionCleanupReaperReaperLeaseUnavailable;
    private static long _developerSessionCleanupReaperSweepError;
    private static long _developerSessionCleanupCustodyIntegrityLegacyRead;
    private static long _developerSessionCleanupCustodyIntegrityChecksumInvalid;
    private static long _developerSessionCleanupCustodyIntegrityUnsupportedSchema;

    public static readonly ObservableGauge<long> WorkerActiveJobs =
        Meter.CreateObservableGauge<long>("coding_agent.worker.active_jobs", ObserveWorkerActiveJobs);
    public static readonly ObservableGauge<long> WorkerDraining =
        Meter.CreateObservableGauge<long>("coding_agent.worker.draining", ObserveWorkerDraining);
    public static readonly Counter<long> WorkerDrainForced =
        Meter.CreateCounter<long>("coding_agent.worker.drain.forced");
    public static readonly Histogram<double> WorkerDrainDurationMilliseconds =
        Meter.CreateHistogram<double>("coding_agent.worker.drain.duration", "ms");
    private static readonly Histogram<double> QueueWaitMilliseconds =
        Meter.CreateHistogram<double>(QueueWaitDurationMetricName, "ms");
    private static readonly Histogram<double> JobRunMilliseconds =
        Meter.CreateHistogram<double>(JobRunDurationMetricName, "ms");
    public static readonly Histogram<double> JobStoreStartupProjectionMilliseconds =
        Meter.CreateHistogram<double>("coding_agent.job_store.startup_projection.duration", "ms");
    public static readonly Histogram<long> JobStoreStartupProjectionJobs =
        Meter.CreateHistogram<long>("coding_agent.job_store.startup_projection.jobs");
    public static readonly Histogram<long> JobStoreStartupProjectionEvents =
        Meter.CreateHistogram<long>("coding_agent.job_store.startup_projection.events");
    public static readonly Counter<long> JobStoreStartupProjectionErrors =
        Meter.CreateCounter<long>("coding_agent.job_store.startup_projection.errors");
    public static readonly Counter<long> JobCacheTerminalEvictions =
        Meter.CreateCounter<long>("coding_agent.job_cache.terminal_evictions");
    public static readonly Histogram<double> JobEventPageReadMilliseconds =
        Meter.CreateHistogram<double>("coding_agent.job_events.page_read.duration", "ms");
    public static readonly Histogram<long> JobEventPageSize =
        Meter.CreateHistogram<long>("coding_agent.job_events.page_read.size");
    public static readonly Counter<long> JobEventPageReadErrors =
        Meter.CreateCounter<long>("coding_agent.job_events.page_read.errors");
    public static readonly ObservableGauge<long> JobEventStreamsActive =
        Meter.CreateObservableGauge<long>(
            JobEventStreamsActiveMetricName,
            ObserveJobEventStreamsActive,
            "{stream}",
            "Current authenticated SSE job-event streams admitted by this API process.");
    public static readonly ObservableCounter<long> JobEventStreamsRejected =
        Meter.CreateObservableCounter<long>(
            JobEventStreamsRejectedMetricName,
            ObserveJobEventStreamsRejected,
            "{stream}",
            "Process-lifetime SSE job-event stream capacity rejections, observed without invoking listeners on the HTTP rejection path.");
    public static readonly ObservableCounter<long> JobEventStreamsClosed =
        Meter.CreateObservableCounter<long>(
            JobEventStreamsClosedMetricName,
            ObserveJobEventStreamsClosed,
            "{stream}",
            "Process-lifetime SSE stream closures by fixed outcome, collected without invoking listeners during finalization.");
    public static readonly ObservableCounter<long> JobEventCursorResolutions =
        Meter.CreateObservableCounter<long>(
            JobEventCursorResolutionMetricName,
            ObserveJobEventCursorResolutions,
            "{request}",
            "Process-lifetime SSE cursor resolutions by fixed outcome, collected without invoking listeners during request validation.");
    private static readonly ObservableCounter<long> DeveloperSessionCleanupAttempts =
        Meter.CreateObservableCounter<long>(
            DeveloperSessionCleanupAttemptMetricName,
            ObserveDeveloperSessionCleanupAttempts,
            "{attempt}",
            "Process-lifetime immediate workspace deletion attempts, collected without invoking listeners during cleanup.");
    private static readonly ObservableCounter<long> DeveloperSessionCleanupQuarantined =
        Meter.CreateObservableCounter<long>(
            DeveloperSessionCleanupQuarantinedMetricName,
            ObserveDeveloperSessionCleanupQuarantined,
            "{custody}",
            "Process-lifetime durable cleanup custody registrations, collected without invoking listeners during handoff.");
    private static readonly ObservableCounter<long> DeveloperSessionCleanupReaper =
        Meter.CreateObservableCounter<long>(
            DeveloperSessionCleanupReaperMetricName,
            ObserveDeveloperSessionCleanupReaper,
            "{outcome}",
            "Process-lifetime cleanup Reaper outcomes, collected without invoking listeners during custody processing.");
    private static readonly ObservableCounter<long> DeveloperSessionCleanupCustodyIntegrity =
        Meter.CreateObservableCounter<long>(
            DeveloperSessionCleanupCustodyIntegrityMetricName,
            ObserveDeveloperSessionCleanupCustodyIntegrity,
            "{record}",
            "Process-lifetime cleanup CustodyIntegrity outcomes, collected without invoking listeners during custody processing.");
    private static readonly Counter<long> CommandApprovalExpiryReaper =
        Meter.CreateCounter<long>(
            CommandApprovalExpiryReaperMetricName,
            "{outcome}",
            "Command-approval expiry reconciliation by finite durable outcome.");
    private static readonly Counter<long> CommitRetentionReaper =
        Meter.CreateCounter<long>(
            CommitRetentionReaperMetricName,
            "{outcome}",
            "Retained Git reference reconciliation by finite durable outcome.");
    public static readonly Counter<long> DeveloperStepStoreOperations =
        Meter.CreateCounter<long>("coding_agent.developer_step_store.operations");
    public static readonly Counter<long> DeveloperStepStoreErrors =
        Meter.CreateCounter<long>("coding_agent.developer_step_store.errors");
    public static readonly Histogram<double> DeveloperStepStoreDurationMilliseconds =
        Meter.CreateHistogram<double>("coding_agent.developer_step_store.duration", "ms");
    public static readonly Histogram<long> DeveloperStepJournalRounds =
        Meter.CreateHistogram<long>("coding_agent.developer_step_store.journal_rounds", "{round}");
    public static readonly Counter<long> CommandExecutions = Meter.CreateCounter<long>("coding_agent.commands.executed");
    public static readonly Histogram<double> CommandMilliseconds = Meter.CreateHistogram<double>("coding_agent.command.duration", "ms");
    private static readonly CommandReconciliationMetricPublisher ReconciliationPublisher =
        new(RecordCommandReconciliationOnPublisher);
    private static readonly ObservableCounter<long> CommandReconciliationPublication =
        Meter.CreateObservableCounter<long>(CommandReconciliationPublicationMetricName,
            ObserveCommandReconciliationPublication, "{observation}", "Bounded reconciliation publication outcomes.");
    private static readonly ObservableGauge<int> CommandReconciliationPublicationPending =
        Meter.CreateObservableGauge<int>(CommandReconciliationPublicationPendingMetricName,
            () => ReconciliationPublisher.Pending, "{observation}", "Retained reconciliation samples including the active callback.");

    private static readonly Counter<long> CommandReconciliationAttempts =
        Meter.CreateCounter<long>(
            CommandReconciliationAttemptMetricName,
            "{attempt}",
            "Durable command reconciliation attempts by fixed terminal observation.");
    private static readonly Histogram<double> CommandReconciliationDurationMilliseconds =
        Meter.CreateHistogram<double>(
            CommandReconciliationDurationMetricName,
            "ms",
            "Durable command reconciliation latency by fixed terminal observation.");
    // Fixed process-lifetime totals; verified receipts must not invoke measurement callbacks.
    private static long _commandExternalCleanupCompleted;
    private static long _commandExternalCleanupFailed;
    private static long _commandExternalCleanupTimeout;
    private static readonly ObservableCounter<long> CommandExternalCleanupAttempts =
        Meter.CreateObservableCounter<long>(
            CommandExternalCleanupAttemptMetricName,
            ObserveCommandExternalCleanupAttempts,
            "{attempt}",
            "Best-effort exact-identity external cleanup after an authoritative command receipt.");
    // Fixed process-lifetime totals; command execution must not invoke measurement callbacks.
    private static long _commandProcessTerminated;
    private static long _commandProcessTerminationUnconfirmed;
    private static long _commandProcessOutputReadLimitExceeded;
    private static long _commandProcessOutputDrainTimeout;
    private static long _commandProcessOutputDrainFailed;
    private static long _commandProcessCleanupCompleted;
    private static long _commandProcessCleanupFailed;
    private static long _commandProcessCleanupTimeout;
    private static readonly ObservableCounter<long> CommandProcessSettlements =
        Meter.CreateObservableCounter<long>(
            CommandProcessSettlementMetricName,
            ObserveCommandProcessSettlements,
            "{attempt}",
            "Bounded local command process termination, output-drain, and cleanup settlement outcomes.");
    public const string OperatorRevocationLookupsMetricName = "coding_agent.operator_revocation.lookups";
    public const string OperatorRevocationInFlightMetricName = "coding_agent.operator_revocation.in_flight";
    // Publish on the existing startup-owned Meter, never from the revocation source's cold path.
    private static readonly ObservableCounter<long> OperatorRevocationLookups =
        Meter.CreateObservableCounter<long>(OperatorRevocationLookupsMetricName,
            ObserveOperatorRevocationLookups, "{lookup}",
            "Process-lifetime central revocation lookups by terminal phase and outcome; not authorization decisions.");
    private static readonly ObservableGauge<long> OperatorRevocationInFlight =
        Meter.CreateObservableGauge<long>(OperatorRevocationInFlightMetricName,
            ObserveOperatorRevocationInFlight, "{lookup}",
            "Central revocation calls queueing or admitted through actual query cleanup; sampled, non-atomic transitions.");

    public static readonly Counter<long> LlmProviderRequestAbandonments =
        Meter.CreateCounter<long>("coding_agent.llm_provider_request.abandonments");
    // These counters are operational observations, never the token-accounting authority. SQL
    // reservation/settlement remains authoritative even when metrics are disabled or export fails.
    // Call sites may attach only the documented fixed low-cardinality tags: token.type or budget.type.
    private static readonly Counter<long> LlmTokensSettled =
        Meter.CreateCounter<long>(
            LlmTokensSettledMetricName,
            "{token}",
            "Provider token usage durably settled in SQL, split only by token.type=input|output|total.");
    private static readonly Counter<long> LlmTokenBudgetExhaustions =
        Meter.CreateCounter<long>(
            LlmTokenBudgetExhaustionMetricName,
            "{exhaustion}",
            "Durable token-budget authorization or settlement exhaustion, split only by budget.type=input|output|total.");
    private static readonly Counter<long> LlmTokenUsageMissing =
        Meter.CreateCounter<long>(
            LlmTokenUsageMissingMetricName,
            "{occurrence}",
            "Provider responses rejected because authoritative token usage was missing.");
    private static readonly Counter<long> LlmTokenUsageInvalid =
        Meter.CreateCounter<long>(
            LlmTokenUsageInvalidMetricName,
            "{occurrence}",
            "Provider token usage rejected as invalid by the durable accounting contract.");
    private static readonly Counter<long> LlmTokenSettlementConflicts =
        Meter.CreateCounter<long>(
            LlmTokenSettlementConflictMetricName,
            "{conflict}",
            "Conflicting replay of an already settled durable LLM dispatch.");
    private static readonly Counter<long> LlmTokenSettlementErrors =
        Meter.CreateCounter<long>(
            LlmTokenSettlementErrorMetricName,
            "{error}",
            "Durable LLM token settlement errors requiring fail-closed handling.");
    public static readonly Counter<long> OpenAIRequestBodyLimitRejections =
        Meter.CreateCounter<long>(
            OpenAIRequestBodyLimitRejectionMetricName,
            "{rejection}",
            "OpenAI-compatible provider requests rejected before network dispatch by fixed detection mode.");
    public static readonly Counter<long> OpenAIResponseBodyLimitRejections =
        Meter.CreateCounter<long>(
            OpenAIResponseBodyLimitRejectionMetricName,
            "{rejection}",
            "OpenAI-compatible provider responses rejected before SDK buffering by fixed detection mode.");
    public static readonly Counter<long> OpenAIRequestBufferAdmissionRejections =
        Meter.CreateCounter<long>(
            OpenAIRequestBufferAdmissionRejectionMetricName,
            "{rejection}",
            "OpenAI-compatible provider request buffers rejected or cancelled by fixed admission reason.");
    public static readonly Counter<long> OpenAIResponseBufferAdmissionRejections =
        Meter.CreateCounter<long>(
            OpenAIResponseBufferAdmissionRejectionMetricName,
            "{rejection}",
            "OpenAI-compatible provider response buffers rejected or cancelled by fixed admission reason.");
    public static readonly Counter<long> PromptMemoryAdmissionRejections =
        Meter.CreateCounter<long>(
            PromptMemoryAdmissionRejectionMetricName,
            "{rejection}",
            "Agent prompt-memory reservations rejected or cancelled by fixed admission reason.");

    public static readonly Counter<long> RunOverloadProjections =
        Meter.CreateCounter<long>(
            RunOverloadProjectionMetricName,
            "{projection}",
            "Sanitized prompt-memory overload projections by fixed API surface and reason.");
    public static readonly Counter<long> JobRetryDeferrals =
        Meter.CreateCounter<long>(
            JobRetryDeferralMetricName,
            "{deferral}",
            "Explicit durable retries deferred by a fixed sanitized overload reason.");
    public static readonly Counter<long> JobRetryAttemptLimitRejections =
        Meter.CreateCounter<long>(
            JobRetryAttemptLimitRejectionMetricName,
            "{rejection}",
            "Explicit retries rejected because the configured lineage attempt budget is exhausted.");
    private static readonly Counter<long> JobLocalAdmissionUnavailable =
        Meter.CreateCounter<long>(
            JobLocalAdmissionUnavailableMetricName,
            "{submission}",
            "Local submissions rejected after durable arbitration because no coordinated process slot was available.");
    private static readonly IReadOnlyList<double> AdmissionWaitHistogramBoundariesSeconds =
        Array.AsReadOnly<double>([0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]);
    private static readonly InstrumentAdvice<double> AdmissionWaitHistogramAdvice = new()
    {
        HistogramBucketBoundaries = AdmissionWaitHistogramBoundariesSeconds
    };

    public static readonly Histogram<double> OpenAIRequestBufferAdmissionWait =
        Meter.CreateHistogram<double>(
            OpenAIRequestBufferAdmissionWaitMetricName,
            unit: "s",
            description: "Time spent actually queued for OpenAI-compatible request-buffer admission by fixed terminal outcome.",
            tags: null,
            advice: AdmissionWaitHistogramAdvice);
    public static readonly Histogram<double> OpenAIResponseBufferAdmissionWait =
        Meter.CreateHistogram<double>(
            OpenAIResponseBufferAdmissionWaitMetricName,
            unit: "s",
            description: "Time spent actually queued for OpenAI-compatible response-buffer admission by fixed terminal outcome.",
            tags: null,
            advice: AdmissionWaitHistogramAdvice);
    public static readonly Histogram<double> PromptMemoryAdmissionWait =
        Meter.CreateHistogram<double>(
            PromptMemoryAdmissionWaitMetricName,
            unit: "s",
            description: "Time spent actually queued for agent prompt-memory admission by fixed terminal outcome.",
            tags: null,
            advice: AdmissionWaitHistogramAdvice);

    private static long _openAIRequestBufferBytesReserved;
    private static long _openAIRequestBufferBytesQueued;
    private static long _openAIRequestBufferWaiters;
    private static long _openAIResponseBufferBytesReserved;
    private static long _openAIResponseBufferWaiters;
    private static long _promptMemoryCharactersReserved;
    private static long _promptMemoryCharactersQueued;
    private static long _promptMemoryWaiters;
    private static long _llmProviderSlotsInUseDurable;
    private static long _llmProviderSlotsInUseLegacy;
    private static long _llmProviderSlotsRetainedDurableHardDeadline;
    private static long _llmProviderSlotsRetainedDurableCallerCancelled;
    private static long _llmProviderSlotsRetainedLegacyHardDeadline;
    private static long _llmProviderSlotsRetainedLegacyCallerCancelled;
    private static long _developerReceiptSigningProviderSlotsInUse;
    private static long _developerReceiptSigningProviderSlotsRetainedHardDeadline;
    private static long _developerReceiptSigningProviderSlotsRetainedCallerCancelled;
    private static long _developerReceiptSigningProviderSlotsRetainedBoundaryFailure;
    private static long _developerReceiptSigningProviderSlotsRetainedCancellationDrain;
    private static long _sqlProjectLockCleanupDispatchInUse;
    private static long _sqlProjectLockCleanupDispatchRejectionsRelease;
    private static long _sqlProjectLockCleanupDispatchRejectionsSessionDispose;

    public static readonly ObservableGauge<long> OpenAIRequestBufferBytesReserved =
        Meter.CreateObservableGauge<long>(
            OpenAIRequestBufferBytesReservedMetricName,
            ObserveOpenAIRequestBufferBytesReserved,
            "By",
            "Current process-wide bytes reserved for materialized OpenAI-compatible request bodies.");
    public static readonly ObservableGauge<long> OpenAIRequestBufferBytesQueued =
        Meter.CreateObservableGauge<long>(
            OpenAIRequestBufferBytesQueuedMetricName,
            ObserveOpenAIRequestBufferBytesQueued,
            "By",
            "Current process-wide requested bytes represented by waiters queued for OpenAI-compatible request-buffer admission.");
    public static readonly ObservableGauge<long> OpenAIRequestBufferWaiters =
        Meter.CreateObservableGauge<long>(
            OpenAIRequestBufferWaitersMetricName,
            ObserveOpenAIRequestBufferWaiters,
            "{waiter}",
            "Current process-wide waiters queued for OpenAI-compatible request-buffer admission.");
    public static readonly ObservableGauge<long> OpenAIResponseBufferBytesReserved =
        Meter.CreateObservableGauge<long>(
            OpenAIResponseBufferBytesReservedMetricName,
            ObserveOpenAIResponseBufferBytesReserved,
            "By",
            "Current conservative process-wide bytes reserved for OpenAI-compatible response buffering.");
    public static readonly ObservableGauge<long> OpenAIResponseBufferWaiters =
        Meter.CreateObservableGauge<long>(
            OpenAIResponseBufferWaitersMetricName,
            ObserveOpenAIResponseBufferWaiters,
            "{waiter}",
            "Current process-wide waiters queued for OpenAI-compatible response-buffer admission.");
    public static readonly ObservableGauge<long> PromptMemoryCharactersReserved =
        Meter.CreateObservableGauge<long>(
            PromptMemoryCharactersReservedMetricName,
            ObservePromptMemoryCharactersReserved,
            "{character}",
            "Current process-wide characters reserved for agent prompt materialization.");
    public static readonly ObservableGauge<long> PromptMemoryCharactersQueued =
        Meter.CreateObservableGauge<long>(
            PromptMemoryCharactersQueuedMetricName,
            ObservePromptMemoryCharactersQueued,
            "{character}",
            "Current process-wide requested characters represented by prompt-memory admission waiters.");
    public static readonly ObservableGauge<long> PromptMemoryWaiters =
        Meter.CreateObservableGauge<long>(
            PromptMemoryWaitersMetricName,
            ObservePromptMemoryWaiters,
            "{waiter}",
            "Current process-wide waiters queued for agent prompt-memory admission.");
    public static readonly ObservableGauge<long> LlmProviderSlotsInUse =
        Meter.CreateObservableGauge<long>(
            "coding_agent.llm_provider_slots.in_use",
            ObserveLlmProviderSlotsInUse,
            "{slot}");
    public static readonly ObservableGauge<long> LlmProviderSlotsAbandonedRetained =
        Meter.CreateObservableGauge<long>(
            "coding_agent.llm_provider_slots.abandoned_retained",
            ObserveLlmProviderSlotsAbandonedRetained,
            "{slot}");
    public static readonly ObservableGauge<long> DeveloperReceiptSigningProviderSlotsInUse =
        Meter.CreateObservableGauge<long>(
            "coding_agent.developer_receipt_signing.provider_slots.in_use",
            ObserveDeveloperReceiptSigningProviderSlotsInUse,
            "{slot}");
    public static readonly ObservableGauge<long> DeveloperReceiptSigningProviderSlotsAbandonedRetained =
        Meter.CreateObservableGauge<long>(
            "coding_agent.developer_receipt_signing.provider_slots.abandoned_retained",
            ObserveDeveloperReceiptSigningProviderSlotsAbandonedRetained,
            "{slot}");
    public static readonly ObservableGauge<long> SqlProjectLockCleanupDispatchInUse =
        Meter.CreateObservableGauge<long>(
            SqlProjectLockCleanupDispatchInUseMetricName,
            ObserveSqlProjectLockCleanupDispatchInUse,
            "{operation}",
            "Current process-wide SQL project-lock cleanup provider operations holding bounded dispatcher admission.");

    public static readonly ObservableGauge<long> SqlProjectLockTerminalAbortPending =
        Meter.CreateObservableGauge<long>(
            SqlProjectLockTerminalAbortPendingMetricName,
            static () => AgentSqlTerminalAbortDiagnostics.Read().Pending,
            "{operation}",
            "Process-wide terminal SQL aborts queued or running until Close/finally-Dispose settles; not confirmed server release.");
    public static readonly ObservableCounter<long> SqlProjectLockTerminalAbortCompletions =
        Meter.CreateObservableCounter<long>(
            SqlProjectLockTerminalAbortCompletionMetricName,
            ObserveSqlProjectLockTerminalAbortCompletions,
            "{operation}",
            "Process-lifetime terminal SQL abort completions by fixed completed/failed outcome; completed is not a SQL release receipt.");

    // Keep this completion receipt after every static instrument/field initializer.
    public static readonly bool InstrumentsInitialized = true;

    public static bool TryRecordRestrictedWorkspaceMaterialization(
        string mode,
        string outcome,
        string reason,
        double durationSeconds,
        int entriesObserved,
        int filesObserved,
        long bytesCompleted)
    {
        if (!IsStableRestrictedWorkspaceMaterialization(mode, outcome, reason) ||
            !double.IsFinite(durationSeconds) ||
            durationSeconds < 0 ||
            entriesObserved < 0 ||
            filesObserved < 0 ||
            bytesCompleted < 0)
        {
            return false;
        }

        var tags = new TagList
        {
            { "mode", mode },
            { "outcome", outcome },
            { "reason", reason }
        };
        var recorded = true;
        try
        {
            RestrictedWorkspaceMaterializationAttempts.Add(1, tags);
        }
        catch
        {
            // Workspace cleanup, durable custody, and the original failure remain authoritative.
            recorded = false;
        }

        try
        {
            RestrictedWorkspaceMaterializationDurationSeconds.Record(durationSeconds, tags);
        }
        catch
        {
            recorded = false;
        }

        try
        {
            RestrictedWorkspaceMaterializationEntriesObserved.Record(entriesObserved, tags);
        }
        catch
        {
            recorded = false;
        }

        try
        {
            RestrictedWorkspaceMaterializationFilesObserved.Record(filesObserved, tags);
        }
        catch
        {
            recorded = false;
        }

        try
        {
            RestrictedWorkspaceMaterializationBytesCompleted.Record(bytesCompleted, tags);
        }
        catch
        {
            recorded = false;
        }

        return recorded;
    }

    // Never synchronously call a measurement observer from saturated cleanup: catching
    // observer exceptions cannot contain an observer that blocks. Totals are collected later,
    // without a task/queue per rejection, and the existing CAS helper refuses overflow.
    public static bool TryRecordSqlProjectLockCleanupDispatchRejection(string phase) => phase switch
    {
        "release" => TryAdjustNonNegative(ref _sqlProjectLockCleanupDispatchRejectionsRelease, 1),
        "session-dispose" => TryAdjustNonNegative(ref _sqlProjectLockCleanupDispatchRejectionsSessionDispose, 1),
        _ => false
    };

    public static bool TryRecordSqlDeadlockRetry(string component, int attempt, TimeSpan delay)
    {
        if (!IsStableSqlDeadlockComponent(component) ||
            attempt is < 2 or > 10 ||
            delay < TimeSpan.Zero ||
            !double.IsFinite(delay.TotalMilliseconds))
        {
            return false;
        }

        var tags = new TagList
        {
            { "component", component },
            { "attempt", attempt }
        };
        var recorded = true;
        try
        {
            SqlDeadlockRetries.Add(1, tags);
        }
        catch
        {
            // Retry execution remains authoritative if an in-process telemetry observer fails.
            recorded = false;
        }

        try
        {
            SqlDeadlockRetryDelayMilliseconds.Record(delay.TotalMilliseconds, tags);
        }
        catch
        {
            // Retry execution remains authoritative if an in-process telemetry observer fails.
            recorded = false;
        }

        return recorded;
    }

    public static bool TryRecordSqlDeadlockExhaustion(string component, int attempt)
    {
        if (!IsStableSqlDeadlockComponent(component) || attempt is < 1 or > 10)
            return false;

        try
        {
            SqlDeadlockExhaustions.Add(
                1,
                new KeyValuePair<string, object?>("component", component),
                new KeyValuePair<string, object?>("attempt", attempt));
            return true;
        }
        catch
        {
            // The terminal SQL deadlock remains authoritative if an in-process telemetry observer fails.
            return false;
        }
    }

    // Immediate cleanup and durable custody handoff must not execute measurement callbacks.
    // These fixed process-lifetime totals are read-only during collection, including zero-valued series.
    public static bool TryRecordDeveloperSessionCleanupAttempt(string outcome) => outcome switch
    {
        "deleted" => TryAdjustNonNegative(ref _developerSessionCleanupDeleted, 1),
        "retry" => TryAdjustNonNegative(ref _developerSessionCleanupRetry, 1),
        _ => false
    };

    public static bool TryRecordDeveloperSessionCleanupQuarantined(bool renamed) => renamed
        ? TryAdjustNonNegative(ref _developerSessionCleanupQuarantinedRenamed, 1)
        : TryAdjustNonNegative(ref _developerSessionCleanupQuarantinedOriginal, 1);

    private static Measurement<long>[] ObserveDeveloperSessionCleanupAttempts() =>
    [
        new(Volatile.Read(ref _developerSessionCleanupDeleted),
            new KeyValuePair<string, object?>("outcome", "deleted")),
        new(Volatile.Read(ref _developerSessionCleanupRetry),
            new KeyValuePair<string, object?>("outcome", "retry"))
    ];

    private static Measurement<long>[] ObserveDeveloperSessionCleanupQuarantined() =>
    [
        new(Volatile.Read(ref _developerSessionCleanupQuarantinedOriginal),
            new KeyValuePair<string, object?>("renamed", false)),
        new(Volatile.Read(ref _developerSessionCleanupQuarantinedRenamed),
            new KeyValuePair<string, object?>("renamed", true))
    ];

    // Recording must not invoke measurement callbacks while cleanup owns record gates or fenced claims.
    public static bool TryRecordDeveloperSessionCleanupReaperOutcome(string outcome) => outcome switch
    {
        "claim-lost" => TryAdjustNonNegative(ref _developerSessionCleanupReaperClaimLost, 1),
        "deleted" => TryAdjustNonNegative(ref _developerSessionCleanupReaperDeleted, 1),
        "exhausted" => TryAdjustNonNegative(ref _developerSessionCleanupReaperExhausted, 1),
        "retry" => TryAdjustNonNegative(ref _developerSessionCleanupReaperRetry, 1),
        "invalid" => TryAdjustNonNegative(ref _developerSessionCleanupReaperInvalid, 1),
        "invalid-quarantine" => TryAdjustNonNegative(ref _developerSessionCleanupReaperInvalidQuarantine, 1),
        "quarantine-disappeared" => TryAdjustNonNegative(ref _developerSessionCleanupReaperQuarantineDisappeared, 1),
        "reconciled" => TryAdjustNonNegative(ref _developerSessionCleanupReaperReconciled, 1),
        "quarantine-reconcile-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperQuarantineReconcileFailed, 1),
        "stale-recovery-metadata-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleRecoveryMetadataFailed, 1),
        "stale-prepared-delete-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStalePreparedDeleteFailed, 1),
        "stale-claim-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimRace, 1),
        "stale-claim-transition-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimTransitionFailed, 1),
        "claim-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperClaimRace, 1),
        "claim-move-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperClaimMoveFailed, 1),
        "settlement-conflict" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementConflict, 1),
        "settlement-prepare-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementPrepareFailed, 1),
        "settlement-publish-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementPublishFailed, 1),
        "settlement-destination-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementDestinationReadFailed, 1),
        "settlement-move-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementMoveFailed, 1),
        "settlement-timestamp-refresh-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementTimestampRefreshFailed, 1),
        "settlement-claim-lost" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementClaimLost, 1),
        "pending-record-read-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingRecordReadRace, 1),
        "pending-record-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingRecordReadFailed, 1),
        "stale-claim-read-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimReadRace, 1),
        "stale-claim-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimReadFailed, 1),
        "stale-destination-read-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleDestinationReadRace, 1),
        "stale-destination-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleDestinationReadFailed, 1),
        "pending-scan-enumeration-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingScanEnumerationFailed, 1),
        "administrative-scan-enumeration-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperAdministrativeScanEnumerationFailed, 1),
        "administrative-scan-cursor-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperAdministrativeScanCursorReadFailed, 1),
        "administrative-scan-cursor-write-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperAdministrativeScanCursorWriteFailed, 1),
        "scan-cursor-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperScanCursorReadFailed, 1),
        "scan-cursor-write-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperScanCursorWriteFailed, 1),
        "corrupt-move-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperCorruptMoveFailed, 1),
        "corrupt" => TryAdjustNonNegative(ref _developerSessionCleanupReaperCorrupt, 1),
        "corrupt-claim" => TryAdjustNonNegative(ref _developerSessionCleanupReaperCorruptClaim, 1),
        "reaper-lease-unavailable" => TryAdjustNonNegative(ref _developerSessionCleanupReaperReaperLeaseUnavailable, 1),
        "sweep-error" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSweepError, 1),
        _ => false
    };

    public static bool TryRecordDeveloperSessionCleanupCustodyIntegrity(string outcome) => outcome switch
    {
        "legacy-read" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityLegacyRead, 1),
        "checksum-invalid" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid, 1),
        "unsupported-schema" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityUnsupportedSchema, 1),
        _ => false
    };

    private static Measurement<long>[] ObserveDeveloperSessionCleanupReaper() =>
    [
        new(Volatile.Read(ref _developerSessionCleanupReaperClaimLost),
            new KeyValuePair<string, object?>("outcome", "claim-lost")),
        new(Volatile.Read(ref _developerSessionCleanupReaperDeleted),
            new KeyValuePair<string, object?>("outcome", "deleted")),
        new(Volatile.Read(ref _developerSessionCleanupReaperExhausted),
            new KeyValuePair<string, object?>("outcome", "exhausted")),
        new(Volatile.Read(ref _developerSessionCleanupReaperRetry),
            new KeyValuePair<string, object?>("outcome", "retry")),
        new(Volatile.Read(ref _developerSessionCleanupReaperInvalid),
            new KeyValuePair<string, object?>("outcome", "invalid")),
        new(Volatile.Read(ref _developerSessionCleanupReaperInvalidQuarantine),
            new KeyValuePair<string, object?>("outcome", "invalid-quarantine")),
        new(Volatile.Read(ref _developerSessionCleanupReaperQuarantineDisappeared),
            new KeyValuePair<string, object?>("outcome", "quarantine-disappeared")),
        new(Volatile.Read(ref _developerSessionCleanupReaperReconciled),
            new KeyValuePair<string, object?>("outcome", "reconciled")),
        new(Volatile.Read(ref _developerSessionCleanupReaperQuarantineReconcileFailed),
            new KeyValuePair<string, object?>("outcome", "quarantine-reconcile-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperStaleRecoveryMetadataFailed),
            new KeyValuePair<string, object?>("outcome", "stale-recovery-metadata-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperStalePreparedDeleteFailed),
            new KeyValuePair<string, object?>("outcome", "stale-prepared-delete-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperStaleClaimRace),
            new KeyValuePair<string, object?>("outcome", "stale-claim-race")),
        new(Volatile.Read(ref _developerSessionCleanupReaperStaleClaimTransitionFailed),
            new KeyValuePair<string, object?>("outcome", "stale-claim-transition-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperClaimRace),
            new KeyValuePair<string, object?>("outcome", "claim-race")),
        new(Volatile.Read(ref _developerSessionCleanupReaperClaimMoveFailed),
            new KeyValuePair<string, object?>("outcome", "claim-move-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperSettlementConflict),
            new KeyValuePair<string, object?>("outcome", "settlement-conflict")),
        new(Volatile.Read(ref _developerSessionCleanupReaperSettlementPrepareFailed),
            new KeyValuePair<string, object?>("outcome", "settlement-prepare-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperSettlementPublishFailed),
            new KeyValuePair<string, object?>("outcome", "settlement-publish-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperSettlementDestinationReadFailed),
            new KeyValuePair<string, object?>("outcome", "settlement-destination-read-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperSettlementMoveFailed),
            new KeyValuePair<string, object?>("outcome", "settlement-move-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperSettlementTimestampRefreshFailed),
            new KeyValuePair<string, object?>("outcome", "settlement-timestamp-refresh-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperSettlementClaimLost),
            new KeyValuePair<string, object?>("outcome", "settlement-claim-lost")),
        new(Volatile.Read(ref _developerSessionCleanupReaperPendingRecordReadRace),
            new KeyValuePair<string, object?>("outcome", "pending-record-read-race")),
        new(Volatile.Read(ref _developerSessionCleanupReaperPendingRecordReadFailed),
            new KeyValuePair<string, object?>("outcome", "pending-record-read-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperStaleClaimReadRace),
            new KeyValuePair<string, object?>("outcome", "stale-claim-read-race")),
        new(Volatile.Read(ref _developerSessionCleanupReaperStaleClaimReadFailed),
            new KeyValuePair<string, object?>("outcome", "stale-claim-read-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperStaleDestinationReadRace),
            new KeyValuePair<string, object?>("outcome", "stale-destination-read-race")),
        new(Volatile.Read(ref _developerSessionCleanupReaperStaleDestinationReadFailed),
            new KeyValuePair<string, object?>("outcome", "stale-destination-read-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperPendingScanEnumerationFailed),
            new KeyValuePair<string, object?>("outcome", "pending-scan-enumeration-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperAdministrativeScanEnumerationFailed),
            new KeyValuePair<string, object?>("outcome", "administrative-scan-enumeration-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperAdministrativeScanCursorReadFailed),
            new KeyValuePair<string, object?>("outcome", "administrative-scan-cursor-read-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperAdministrativeScanCursorWriteFailed),
            new KeyValuePair<string, object?>("outcome", "administrative-scan-cursor-write-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperScanCursorReadFailed),
            new KeyValuePair<string, object?>("outcome", "scan-cursor-read-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperScanCursorWriteFailed),
            new KeyValuePair<string, object?>("outcome", "scan-cursor-write-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperCorruptMoveFailed),
            new KeyValuePair<string, object?>("outcome", "corrupt-move-failed")),
        new(Volatile.Read(ref _developerSessionCleanupReaperCorrupt),
            new KeyValuePair<string, object?>("outcome", "corrupt")),
        new(Volatile.Read(ref _developerSessionCleanupReaperCorruptClaim),
            new KeyValuePair<string, object?>("outcome", "corrupt-claim")),
        new(Volatile.Read(ref _developerSessionCleanupReaperReaperLeaseUnavailable),
            new KeyValuePair<string, object?>("outcome", "reaper-lease-unavailable")),
        new(Volatile.Read(ref _developerSessionCleanupReaperSweepError),
            new KeyValuePair<string, object?>("outcome", "sweep-error"))
    ];

    private static Measurement<long>[] ObserveDeveloperSessionCleanupCustodyIntegrity() =>
    [
        new(Volatile.Read(ref _developerSessionCleanupCustodyIntegrityLegacyRead),
            new KeyValuePair<string, object?>("outcome", "legacy-read")),
        new(Volatile.Read(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid),
            new KeyValuePair<string, object?>("outcome", "checksum-invalid")),
        new(Volatile.Read(ref _developerSessionCleanupCustodyIntegrityUnsupportedSchema),
            new KeyValuePair<string, object?>("outcome", "unsupported-schema"))
    ];

    public static bool TryRecordCommandReconciliation(
        string outcome,
        double durationMilliseconds)
    {
        var stableOutcome = outcome switch
        {
            "completed" => "completed",
            "running" => "running",
            "not_found" => "not_found",
            "unsupported" => "unsupported",
            "identity_conflict" => "identity_conflict",
            "unavailable" => "unavailable",
            "invalid" => "invalid",
            _ => null
        };
        if (stableOutcome is null ||
            !double.IsFinite(durationMilliseconds) ||
            durationMilliseconds < 0)
            return false;

        return ReconciliationPublisher.TryPublish(stableOutcome, durationMilliseconds);
    }

    internal static int ReconciliationPublicationPending => ReconciliationPublisher.Pending;

    private static Measurement<long>[] ObserveCommandReconciliationPublication() =>
    [
        new(ReconciliationPublisher.Published, new KeyValuePair<string, object?>("outcome", "published")),
        new(ReconciliationPublisher.Failed, new KeyValuePair<string, object?>("outcome", "failure")),
        new(ReconciliationPublisher.Rejected, new KeyValuePair<string, object?>("outcome", "rejected"))
    ];

    private static bool RecordCommandReconciliationOnPublisher(string stableOutcome, double durationMilliseconds)
    {
        var attemptRecorded = false;
        try
        {
            CommandReconciliationAttempts.Add(
                1,
                new KeyValuePair<string, object?>("outcome", stableOutcome));
            attemptRecorded = true;
        }
        catch
        {
            // Durable reconciliation state remains authoritative if an in-process observer fails.
        }

        var durationRecorded = false;
        try
        {
            CommandReconciliationDurationMilliseconds.Record(
                durationMilliseconds,
                new KeyValuePair<string, object?>("outcome", stableOutcome));
            durationRecorded = true;
        }
        catch
        {
            // A second instrument is isolated independently so one observer cannot suppress both signals.
        }

        return attemptRecorded && durationRecorded;
    }

    // Verified receipts and durable cleanup fallback remain authoritative.
    // Writers only adjust fixed totals; collection cannot hold the cleanup-token settlement path.
    public static bool TryRecordCommandExternalCleanup(string outcome) => outcome switch
    {
        "completed" => TryAdjustNonNegative(ref _commandExternalCleanupCompleted, 1),
        "failure" => TryAdjustNonNegative(ref _commandExternalCleanupFailed, 1),
        "timeout" => TryAdjustNonNegative(ref _commandExternalCleanupTimeout, 1),
        _ => false
    };

    private static Measurement<long>[] ObserveCommandExternalCleanupAttempts() =>
    [
        new(Volatile.Read(ref _commandExternalCleanupCompleted),
            new KeyValuePair<string, object?>("outcome", "completed")),
        new(Volatile.Read(ref _commandExternalCleanupFailed),
            new KeyValuePair<string, object?>("outcome", "failure")),
        new(Volatile.Read(ref _commandExternalCleanupTimeout),
            new KeyValuePair<string, object?>("outcome", "timeout"))
    ];

    public static bool TryRecordLeaseLoss()
    {
        try
        {
            LeaseLosses.Add(1);
            return true;
        }
        catch
        {
            // Durable fencing and authority reconciliation remain authoritative if an
            // in-process telemetry observer fails synchronously.
            return false;
        }
    }

    public static bool TryRecordQueueWait(
        double elapsedMilliseconds,
        bool hasLease)
    {
        if (!double.IsFinite(elapsedMilliseconds) || elapsedMilliseconds < 0)
            return false;

        try
        {
            QueueWaitMilliseconds.Record(
                elapsedMilliseconds,
                new KeyValuePair<string, object?>("lease", hasLease));
            return true;
        }
        catch
        {
            // Queue/admission state remains authoritative if an in-process telemetry
            // observer fails synchronously before worker settlement begins.
            return false;
        }
    }

    public static bool TryRecordJobRunCompletion(
        AgentJobStatus status,
        double elapsedMilliseconds)
    {
        var stableStatus = status switch
        {
            AgentJobStatus.Queued => "Queued",
            AgentJobStatus.Running => "Running",
            AgentJobStatus.AwaitingApproval => "AwaitingApproval",
            AgentJobStatus.Succeeded => "Succeeded",
            AgentJobStatus.Failed => "Failed",
            AgentJobStatus.Cancelled => "Cancelled",
            AgentJobStatus.ApprovalIntegrating => "ApprovalIntegrating",
            AgentJobStatus.Rejecting => "Rejecting",
            _ => null
        };
        if (stableStatus is null || !double.IsFinite(elapsedMilliseconds) || elapsedMilliseconds < 0)
            return false;

        var durationRecorded = false;
        try
        {
            JobRunMilliseconds.Record(
                elapsedMilliseconds,
                new KeyValuePair<string, object?>("status", stableStatus));
            durationRecorded = true;
        }
        catch
        {
            // Admission release and durable job state remain authoritative if an
            // in-process duration observer fails synchronously.
        }

        var completionRecorded = false;
        try
        {
            JobRunsCompleted.Add(
                1,
                new KeyValuePair<string, object?>("status", stableStatus));
            completionRecorded = true;
        }
        catch
        {
            // Attempt the counter independently so one hostile observer cannot suppress
            // the other measurement or alter worker settlement.
        }

        return durationRecorded && completionRecorded;
    }

    // Process exit, output settlement, cleanup, and the returned result remain authoritative.
    // Writers only adjust fixed atomic totals; collector callbacks cannot delay execution or lease release.
    public static bool TryRecordCommandProcessSettlement(string outcome) => outcome switch
    {
        "terminated" => TryAdjustNonNegative(ref _commandProcessTerminated, 1),
        "termination-unconfirmed" => TryAdjustNonNegative(ref _commandProcessTerminationUnconfirmed, 1),
        "output-read-limit-exceeded" => TryAdjustNonNegative(ref _commandProcessOutputReadLimitExceeded, 1),
        "output-drain-timeout" => TryAdjustNonNegative(ref _commandProcessOutputDrainTimeout, 1),
        "output-drain-failed" => TryAdjustNonNegative(ref _commandProcessOutputDrainFailed, 1),
        "cleanup-completed" => TryAdjustNonNegative(ref _commandProcessCleanupCompleted, 1),
        "cleanup-failed" => TryAdjustNonNegative(ref _commandProcessCleanupFailed, 1),
        "cleanup-timeout" => TryAdjustNonNegative(ref _commandProcessCleanupTimeout, 1),
        _ => false
    };

    private static IEnumerable<Measurement<long>> ObserveOperatorRevocationLookups()
    {
        string[] phases = ["queue", "query"];
        string[] outcomes = ["succeeded", "deadline", "caller_canceled", "unavailable"];
        for (var phase = 0; phase < phases.Length; phase++)
            for (var outcome = 0; outcome < outcomes.Length; outcome++)
                yield return new Measurement<long>(
                    AgentOperatorRevocationDiagnostics.ReadCompleted(
                        (AgentOperatorRevocationDiagnostics.Phase)phase, (AgentOperatorRevocationDiagnostics.Outcome)outcome),
                    new KeyValuePair<string, object?>("phase", phases[phase]),
                    new KeyValuePair<string, object?>("outcome", outcomes[outcome]));
    }

    private static Measurement<long>[] ObserveOperatorRevocationInFlight() =>
    [
        new(AgentOperatorRevocationDiagnostics.ReadInFlight(AgentOperatorRevocationDiagnostics.Phase.Queue),
            new KeyValuePair<string, object?>("phase", "queue")),
        new(AgentOperatorRevocationDiagnostics.ReadInFlight(AgentOperatorRevocationDiagnostics.Phase.Query),
            new KeyValuePair<string, object?>("phase", "query"))
    ];

    private static Measurement<long>[] ObserveCommandProcessSettlements() =>
    [
        new(Volatile.Read(ref _commandProcessTerminated),
            new KeyValuePair<string, object?>("outcome", "terminated")),
        new(Volatile.Read(ref _commandProcessTerminationUnconfirmed),
            new KeyValuePair<string, object?>("outcome", "termination-unconfirmed")),
        new(Volatile.Read(ref _commandProcessOutputReadLimitExceeded),
            new KeyValuePair<string, object?>("outcome", "output-read-limit-exceeded")),
        new(Volatile.Read(ref _commandProcessOutputDrainTimeout),
            new KeyValuePair<string, object?>("outcome", "output-drain-timeout")),
        new(Volatile.Read(ref _commandProcessOutputDrainFailed),
            new KeyValuePair<string, object?>("outcome", "output-drain-failed")),
        new(Volatile.Read(ref _commandProcessCleanupCompleted),
            new KeyValuePair<string, object?>("outcome", "cleanup-completed")),
        new(Volatile.Read(ref _commandProcessCleanupFailed),
            new KeyValuePair<string, object?>("outcome", "cleanup-failed")),
        new(Volatile.Read(ref _commandProcessCleanupTimeout),
            new KeyValuePair<string, object?>("outcome", "cleanup-timeout"))
    ];

    public static bool TryRecordCommandApprovalExpiryReaperOutcome(
        string outcome,
        int? sqlErrorNumber = null)
    {
        var stableOutcome = outcome switch
        {
            "expired-requeued" => "expired-requeued",
            "idempotent-replay" => "idempotent-replay",
            "split-state-repaired" => "split-state-repaired",
            "conflict" => "conflict",
            "integrity-error" => "integrity-error",
            "sweep-error" => "sweep-error",
            _ => null
        };
        if (stableOutcome is null)
            return false;

        var stableSqlErrorNumber = stableOutcome switch
        {
            "conflict" when sqlErrorNumber is 51221 or 51222 or 51223 => sqlErrorNumber,
            "integrity-error" when sqlErrorNumber is 51220 or 51224 or 51225 or 51226 or 51227 => sqlErrorNumber,
            "conflict" or "integrity-error" => null,
            _ when sqlErrorNumber is null => 0,
            _ => null
        };
        if (stableSqlErrorNumber is null)
            return false;

        try
        {
            if (stableSqlErrorNumber == 0)
            {
                CommandApprovalExpiryReaper.Add(
                    1,
                    new KeyValuePair<string, object?>("outcome", stableOutcome));
            }
            else
            {
                CommandApprovalExpiryReaper.Add(
                    1,
                    new KeyValuePair<string, object?>("outcome", stableOutcome),
                    new KeyValuePair<string, object?>("sql.error_number", stableSqlErrorNumber.Value));
            }
            return true;
        }
        catch
        {
            // Durable expiry/requeue state remains authoritative if an in-process telemetry observer fails.
            return false;
        }
    }

    public static bool TryRecordCommitRetentionReaperOutcome(string outcome)
    {
        var stableOutcome = outcome switch
        {
            "deleted" => "deleted",
            "already-missing" => "already-missing",
            "retry-scheduled" => "retry-scheduled",
            "manual-recovery" => "manual-recovery",
            "claim-conflict" => "claim-conflict",
            "integrity-error" => "integrity-error",
            "sweep-error" => "sweep-error",
            _ => null
        };
        if (stableOutcome is null)
            return false;

        try
        {
            CommitRetentionReaper.Add(
                1,
                new KeyValuePair<string, object?>("outcome", stableOutcome));
            return true;
        }
        catch
        {
            // Durable retention state and compare-and-delete outcome remain authoritative if telemetry fails.
            return false;
        }
    }

    public static bool TryRecordHttpCorrelationIdResolution(string outcome)
    {
        var stableOutcome = outcome switch
        {
            "accepted" => "accepted",
            "generated_missing" => "generated_missing",
            "generated_invalid" => "generated_invalid",
            "generated_multiple" => "generated_multiple",
            _ => null
        };
        if (stableOutcome is null)
            return false;

        try
        {
            HttpCorrelationIdResolutions.Add(
                1,
                new KeyValuePair<string, object?>("outcome", stableOutcome));
            return true;
        }
        catch
        {
            // A hostile in-process telemetry observer must never change HTTP request semantics.
            return false;
        }
    }

    public static bool TryRecordHttpRequestBodyRejection(string reason)
    {
        var stableReason = reason switch
        {
            "declared-too-large" => "declared-too-large",
            "streamed-too-large" => "streamed-too-large",
            "unsupported-content-encoding" => "unsupported-content-encoding",
            "request-body-rate-timeout" => "request-body-rate-timeout",
            "buffer-capacity" => "buffer-capacity",
            _ => null
        };
        if (stableReason is null)
            return false;

        try
        {
            HttpRequestBodyRejections.Add(
                1,
                new KeyValuePair<string, object?>("reason", stableReason));
            return true;
        }
        catch
        {
            // A hostile in-process telemetry observer must never change HTTP request semantics.
            return false;
        }
    }

    public static bool TryRecordLlmTokensSettled(string tokenType, long tokens)
    {
        if (tokens <= 0 || tokenType is not ("input" or "output" or "total"))
            return false;

        try
        {
            LlmTokensSettled.Add(
                tokens,
                new KeyValuePair<string, object?>("token.type", tokenType));
            return true;
        }
        catch
        {
            // SQL settlement remains authoritative if an in-process telemetry observer fails.
            return false;
        }
    }

    public static bool TryRecordLlmTokenBudgetExhaustion(string budgetType)
    {
        if (budgetType is not ("input" or "output" or "total"))
            return false;

        try
        {
            LlmTokenBudgetExhaustions.Add(
                1,
                new KeyValuePair<string, object?>("budget.type", budgetType));
            return true;
        }
        catch
        {
            // SQL authorization/settlement remains authoritative if telemetry fails.
            return false;
        }
    }

    public static bool TryRecordLlmTokenUsageMissing() =>
        TryRecordLlmTokenAccountingOccurrence(LlmTokenUsageMissing);

    public static bool TryRecordLlmTokenUsageInvalid() =>
        TryRecordLlmTokenAccountingOccurrence(LlmTokenUsageInvalid);

    public static bool TryRecordLlmTokenSettlementConflict() =>
        TryRecordLlmTokenAccountingOccurrence(LlmTokenSettlementConflicts);

    public static bool TryRecordLlmTokenSettlementError() =>
        TryRecordLlmTokenAccountingOccurrence(LlmTokenSettlementErrors);

    public static bool TryRecordRunOverloadProjection(
        string surface,
        AgentPromptMemoryAdmissionFailure failure)
    {
        var stableSurface = surface switch
        {
            "synchronous" => "synchronous",
            "durable" => "durable",
            _ => null
        };
        if (stableSurface is null)
            return false;

        var reason = failure switch
        {
            AgentPromptMemoryAdmissionFailure.QueueFull => "queue-full",
            AgentPromptMemoryAdmissionFailure.CapacityTimeout => "capacity-timeout",
            _ => null
        };
        if (reason is null)
            return false;

        try
        {
            RunOverloadProjections.Add(
                1,
                new KeyValuePair<string, object?>("surface", stableSurface),
                new KeyValuePair<string, object?>("reason", reason));
            return true;
        }
        catch
        {
            // A hostile in-process telemetry observer must never change overload projection semantics.
            return false;
        }
    }
    public static bool TryRecordJobRetryDeferral(AgentPromptMemoryAdmissionFailure failure)
    {
        var reason = failure switch
        {
            AgentPromptMemoryAdmissionFailure.QueueFull => "queue-full",
            AgentPromptMemoryAdmissionFailure.CapacityTimeout => "capacity-timeout",
            _ => null
        };
        if (reason is null)
            return false;

        try
        {
            JobRetryDeferrals.Add(
                1,
                new KeyValuePair<string, object?>("reason", reason));
            return true;
        }
        catch
        {
            // Telemetry observers must not alter the authoritative retry-not-before decision.
            return false;
        }
    }

    public static bool TryRecordJobRetryAttemptLimitRejection()
    {
        try
        {
            JobRetryAttemptLimitRejections.Add(1);
            return true;
        }
        catch
        {
            // Telemetry observers must not alter the authoritative retry-attempt budget decision.
            return false;
        }
    }

    public static bool TryRecordJobCreated(string storage)
    {
        if (storage is not ("durable" or "local"))
            return false;

        try
        {
            JobsCreated.Add(
                1,
                new KeyValuePair<string, object?>("storage", storage));
            return true;
        }
        catch
        {
            // The committed store write, cache publication, queue signal, and admission ownership
            // remain authoritative if an in-process metric observer fails synchronously.
            return false;
        }
    }

    public static bool TryRecordJobLocalAdmissionUnavailable()
    {
        try
        {
            JobLocalAdmissionUnavailable.Add(1);
            return true;
        }
        catch
        {
            // The coordinated store/admission disposition and stable queue-full contract remain
            // authoritative if an in-process metric observer fails synchronously.
            return false;
        }
    }

    public static bool TryChangeWorkerActiveJobs(string workerKind, long delta) => workerKind switch
    {
        "run" => TryAdjustNonNegative(ref _workerActiveJobsRun, delta),
        "decision" => TryAdjustNonNegative(ref _workerActiveJobsDecision, delta),
        _ => false
    };

    public static bool TryChangeWorkerDraining(long delta) =>
        TryAdjustNonNegative(ref _workerDraining, delta);

    public static bool TryChangeJobEventStreamsActive(long delta) =>
        TryAdjustNonNegative(ref _jobEventStreamsActive, delta);

    // An already-initialized HTTP rejection path must not execute listener callbacks.
    // Collection reads one cumulative total without resetting it or queuing work per rejection.
    public static bool TryRecordJobEventStreamRejected() =>
        TryAdjustNonNegative(ref _jobEventStreamsRejected, 1);

    private static Measurement<long> ObserveJobEventStreamsRejected() =>
        new(Volatile.Read(ref _jobEventStreamsRejected));

    // Finalization must return to the outer limiter without running measurement observers.
    // Only the five fixed cumulative totals are mutated; collection never resets them.
    public static bool TryRecordJobEventStreamClosed(string outcome) => outcome switch
    {
        "application_stopping" => TryAdjustNonNegative(ref _jobEventStreamsClosedApplicationStopping, 1),
        "client_cancelled" => TryAdjustNonNegative(ref _jobEventStreamsClosedClientCancelled, 1),
        "error" => TryAdjustNonNegative(ref _jobEventStreamsClosedError, 1),
        "job_missing" => TryAdjustNonNegative(ref _jobEventStreamsClosedJobMissing, 1),
        "terminal" => TryAdjustNonNegative(ref _jobEventStreamsClosedTerminal, 1),
        _ => false
    };

    private static Measurement<long>[] ObserveJobEventStreamsClosed() =>
    [
        new(Volatile.Read(ref _jobEventStreamsClosedApplicationStopping),
            new KeyValuePair<string, object?>("outcome", "application_stopping")),
        new(Volatile.Read(ref _jobEventStreamsClosedClientCancelled),
            new KeyValuePair<string, object?>("outcome", "client_cancelled")),
        new(Volatile.Read(ref _jobEventStreamsClosedError),
            new KeyValuePair<string, object?>("outcome", "error")),
        new(Volatile.Read(ref _jobEventStreamsClosedJobMissing),
            new KeyValuePair<string, object?>("outcome", "job_missing")),
        new(Volatile.Read(ref _jobEventStreamsClosedTerminal),
            new KeyValuePair<string, object?>("outcome", "terminal"))
    ];

    // Cursor validation must return without running measurement callbacks while a limiter permit is held.
    // Fixed cumulative values contain no cursor text; collection is read-only and never resets them.
    public static bool TryRecordJobEventCursorResolution(string outcome) => outcome switch
    {
        "missing" => TryAdjustNonNegative(ref _jobEventCursorResolutionsMissing, 1),
        "after" => TryAdjustNonNegative(ref _jobEventCursorResolutionsAfter, 1),
        "last_event_id" => TryAdjustNonNegative(ref _jobEventCursorResolutionsLastEventId, 1),
        "matching_both" => TryAdjustNonNegative(ref _jobEventCursorResolutionsMatchingBoth, 1),
        "invalid_after" => TryAdjustNonNegative(ref _jobEventCursorResolutionsInvalidAfter, 1),
        "invalid_last_event_id" => TryAdjustNonNegative(ref _jobEventCursorResolutionsInvalidLastEventId, 1),
        "conflict" => TryAdjustNonNegative(ref _jobEventCursorResolutionsConflict, 1),
        _ => false
    };

    private static Measurement<long>[] ObserveJobEventCursorResolutions() =>
    [
        new(Volatile.Read(ref _jobEventCursorResolutionsMissing),
            new KeyValuePair<string, object?>("outcome", "missing")),
        new(Volatile.Read(ref _jobEventCursorResolutionsAfter),
            new KeyValuePair<string, object?>("outcome", "after")),
        new(Volatile.Read(ref _jobEventCursorResolutionsLastEventId),
            new KeyValuePair<string, object?>("outcome", "last_event_id")),
        new(Volatile.Read(ref _jobEventCursorResolutionsMatchingBoth),
            new KeyValuePair<string, object?>("outcome", "matching_both")),
        new(Volatile.Read(ref _jobEventCursorResolutionsInvalidAfter),
            new KeyValuePair<string, object?>("outcome", "invalid_after")),
        new(Volatile.Read(ref _jobEventCursorResolutionsInvalidLastEventId),
            new KeyValuePair<string, object?>("outcome", "invalid_last_event_id")),
        new(Volatile.Read(ref _jobEventCursorResolutionsConflict),
            new KeyValuePair<string, object?>("outcome", "conflict"))
    ];

    private static Measurement<long>[] ObserveWorkerActiveJobs() =>
    [
        new(
            Volatile.Read(ref _workerActiveJobsRun),
            new KeyValuePair<string, object?>("worker.kind", "run")),
        new(
            Volatile.Read(ref _workerActiveJobsDecision),
            new KeyValuePair<string, object?>("worker.kind", "decision"))
    ];

    private static Measurement<long> ObserveWorkerDraining() =>
        new(Volatile.Read(ref _workerDraining));

    private static Measurement<long> ObserveJobEventStreamsActive() =>
        new(Volatile.Read(ref _jobEventStreamsActive));

    public static bool TryChangeOpenAIRequestBufferBytesReserved(long delta) =>
        TryAdjustNonNegativeBy(ref _openAIRequestBufferBytesReserved, delta);

    public static bool TryChangeOpenAIRequestBufferBytesQueued(long delta) =>
        TryAdjustNonNegativeBy(ref _openAIRequestBufferBytesQueued, delta);

    public static bool TryChangeOpenAIRequestBufferWaiters(long delta) =>
        TryAdjustNonNegative(ref _openAIRequestBufferWaiters, delta);

    public static bool TryChangeOpenAIResponseBufferBytesReserved(long delta) =>
        TryAdjustNonNegativeBy(ref _openAIResponseBufferBytesReserved, delta);

    public static bool TryChangeOpenAIResponseBufferWaiters(long delta) =>
        TryAdjustNonNegative(ref _openAIResponseBufferWaiters, delta);

    public static bool TryChangePromptMemoryCharactersReserved(long delta) =>
        TryAdjustNonNegativeBy(ref _promptMemoryCharactersReserved, delta);

    public static bool TryChangePromptMemoryCharactersQueued(long delta) =>
        TryAdjustNonNegativeBy(ref _promptMemoryCharactersQueued, delta);

    public static bool TryChangePromptMemoryWaiters(long delta) =>
        TryAdjustNonNegative(ref _promptMemoryWaiters, delta);

    public static bool TryChangeLlmProviderSlotsInUse(string mode, long delta) => mode switch
    {
        "durable" => TryAdjustNonNegative(ref _llmProviderSlotsInUseDurable, delta),
        "legacy" => TryAdjustNonNegative(ref _llmProviderSlotsInUseLegacy, delta),
        _ => false
    };

    public static bool TryChangeLlmProviderSlotsAbandonedRetained(string mode, string reason, long delta) =>
        (mode, reason) switch
        {
            ("durable", "hard-deadline") =>
                TryAdjustNonNegative(ref _llmProviderSlotsRetainedDurableHardDeadline, delta),
            ("durable", "caller-cancelled") =>
                TryAdjustNonNegative(ref _llmProviderSlotsRetainedDurableCallerCancelled, delta),
            ("legacy", "hard-deadline") =>
                TryAdjustNonNegative(ref _llmProviderSlotsRetainedLegacyHardDeadline, delta),
            ("legacy", "caller-cancelled") =>
                TryAdjustNonNegative(ref _llmProviderSlotsRetainedLegacyCallerCancelled, delta),
            _ => false
        };

    public static bool TryChangeDeveloperReceiptSigningProviderSlotsInUse(long delta) =>
        TryAdjustNonNegative(ref _developerReceiptSigningProviderSlotsInUse, delta);

    public static bool TryChangeSqlProjectLockCleanupDispatchInUse(long delta) =>
        TryAdjustNonNegative(ref _sqlProjectLockCleanupDispatchInUse, delta);

    public static bool TryChangeDeveloperReceiptSigningProviderSlotsAbandonedRetained(
        string reason,
        long delta) => reason switch
        {
            "hard-deadline" => TryAdjustNonNegative(
                ref _developerReceiptSigningProviderSlotsRetainedHardDeadline,
                delta),
            "caller-cancelled" => TryAdjustNonNegative(
                ref _developerReceiptSigningProviderSlotsRetainedCallerCancelled,
                delta),
            "boundary-failure" => TryAdjustNonNegative(
                ref _developerReceiptSigningProviderSlotsRetainedBoundaryFailure,
                delta),
            "cancellation-drain" => TryAdjustNonNegative(
                ref _developerReceiptSigningProviderSlotsRetainedCancellationDrain,
                delta),
            _ => false
        };

    private static Measurement<long> ObserveOpenAIRequestBufferBytesReserved() =>
        new(Volatile.Read(ref _openAIRequestBufferBytesReserved));

    private static Measurement<long> ObserveOpenAIRequestBufferBytesQueued() =>
        new(Volatile.Read(ref _openAIRequestBufferBytesQueued));

    private static Measurement<long> ObserveOpenAIRequestBufferWaiters() =>
        new(Volatile.Read(ref _openAIRequestBufferWaiters));

    private static Measurement<long> ObserveOpenAIResponseBufferBytesReserved() =>
        new(Volatile.Read(ref _openAIResponseBufferBytesReserved));

    private static Measurement<long> ObserveOpenAIResponseBufferWaiters() =>
        new(Volatile.Read(ref _openAIResponseBufferWaiters));

    private static Measurement<long> ObservePromptMemoryCharactersReserved() =>
        new(Volatile.Read(ref _promptMemoryCharactersReserved));

    private static Measurement<long> ObservePromptMemoryCharactersQueued() =>
        new(Volatile.Read(ref _promptMemoryCharactersQueued));

    private static Measurement<long> ObservePromptMemoryWaiters() =>
        new(Volatile.Read(ref _promptMemoryWaiters));

    private static Measurement<long>[] ObserveLlmProviderSlotsInUse() =>
    [
        new(
            Volatile.Read(ref _llmProviderSlotsInUseDurable),
            new KeyValuePair<string, object?>("mode", "durable")),
        new(
            Volatile.Read(ref _llmProviderSlotsInUseLegacy),
            new KeyValuePair<string, object?>("mode", "legacy"))
    ];

    private static Measurement<long>[] ObserveLlmProviderSlotsAbandonedRetained() =>
    [
        new(
            Volatile.Read(ref _llmProviderSlotsRetainedDurableHardDeadline),
            new KeyValuePair<string, object?>("mode", "durable"),
            new KeyValuePair<string, object?>("reason", "hard-deadline")),
        new(
            Volatile.Read(ref _llmProviderSlotsRetainedDurableCallerCancelled),
            new KeyValuePair<string, object?>("mode", "durable"),
            new KeyValuePair<string, object?>("reason", "caller-cancelled")),
        new(
            Volatile.Read(ref _llmProviderSlotsRetainedLegacyHardDeadline),
            new KeyValuePair<string, object?>("mode", "legacy"),
            new KeyValuePair<string, object?>("reason", "hard-deadline")),
        new(
            Volatile.Read(ref _llmProviderSlotsRetainedLegacyCallerCancelled),
            new KeyValuePair<string, object?>("mode", "legacy"),
            new KeyValuePair<string, object?>("reason", "caller-cancelled"))
    ];

    private static Measurement<long> ObserveDeveloperReceiptSigningProviderSlotsInUse() =>
        new(Volatile.Read(ref _developerReceiptSigningProviderSlotsInUse));

    private static Measurement<long>[] ObserveSqlProjectLockTerminalAbortCompletions()
    {
        var snapshot = AgentSqlTerminalAbortDiagnostics.Read();
        return
        [
            new(snapshot.Completed, new KeyValuePair<string, object?>("outcome", "completed")),
            new(snapshot.Failed, new KeyValuePair<string, object?>("outcome", "failed"))
        ];
    }

    private static Measurement<long>[] ObserveSqlProjectLockCleanupDispatchRejections() =>
    [
        new(
            Volatile.Read(ref _sqlProjectLockCleanupDispatchRejectionsRelease),
            new KeyValuePair<string, object?>("phase", "release")),
        new(
            Volatile.Read(ref _sqlProjectLockCleanupDispatchRejectionsSessionDispose),
            new KeyValuePair<string, object?>("phase", "session-dispose"))
    ];

    private static Measurement<long> ObserveSqlProjectLockCleanupDispatchInUse() =>
        new(Volatile.Read(ref _sqlProjectLockCleanupDispatchInUse));

    private static Measurement<long>[] ObserveDeveloperReceiptSigningProviderSlotsAbandonedRetained() =>
    [
        new(
            Volatile.Read(ref _developerReceiptSigningProviderSlotsRetainedHardDeadline),
            new KeyValuePair<string, object?>("reason", "hard-deadline")),
        new(
            Volatile.Read(ref _developerReceiptSigningProviderSlotsRetainedCallerCancelled),
            new KeyValuePair<string, object?>("reason", "caller-cancelled")),
        new(
            Volatile.Read(ref _developerReceiptSigningProviderSlotsRetainedBoundaryFailure),
            new KeyValuePair<string, object?>("reason", "boundary-failure")),
        new(
            Volatile.Read(ref _developerReceiptSigningProviderSlotsRetainedCancellationDrain),
            new KeyValuePair<string, object?>("reason", "cancellation-drain"))
    ];

    public static bool TryRecordJobStoreStartupProjectionDuration(double elapsedMilliseconds, in TagList tags)
    {
        try
        {
            JobStoreStartupProjectionMilliseconds.Record(elapsedMilliseconds, tags);
            return true;
        }
        catch
        {
            // Projection storage, materialization and cancellation remain authoritative.
            return false;
        }
    }

    public static bool TryRecordJobStoreStartupProjectionJobs(long jobs, in TagList tags)
    {
        try
        {
            JobStoreStartupProjectionJobs.Record(jobs, tags);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRecordJobStoreStartupProjectionEvents(long events, in TagList tags)
    {
        try
        {
            JobStoreStartupProjectionEvents.Record(events, tags);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRecordJobStoreStartupProjectionError(in TagList tags)
    {
        try
        {
            JobStoreStartupProjectionErrors.Add(1, tags);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static DiagnosticActivity? StartJobRun() => StartDiagnosticActivity("agent.job.run");

    private static DiagnosticActivity? StartDiagnosticActivity(string name)
    {
        var activity = new DiagnosticActivity(name);
        return activity.IsActive ? activity : null;
    }

    /// <summary>Owns a best-effort trace without allowing listener failures to control execution.</summary>
    public sealed class DiagnosticActivity : IDisposable
    {
        private readonly Activity? _parent = Activity.Current;
        private Activity? _activity;
        internal bool IsActive => _activity is not null;

        internal DiagnosticActivity(string name)
        {
            try
            {
                // Acquire ownership before Start: CurrentChanged/ActivityStarted can throw after activation.
                _activity = ActivitySource.CreateActivity(name, ActivityKind.Internal);
                _activity?.Start();
            }
            catch
            {
                Dispose();
            }
        }

        public void SetTag(string key, object? value)
        {
            try { _activity?.SetTag(key, value); }
            catch { /* Diagnostics must not replace the execution outcome. */ }
        }

        public void SetStatus(ActivityStatusCode status, string? description = null)
        {
            try { _activity?.SetStatus(status, description); }
            catch { /* Never emit fallback diagnostics through the failing subscriber. */ }
        }

        public void Dispose()
        {
            var activity = Interlocked.Exchange(ref _activity, null);
            if (activity is null)
                return;

            try
            {
                activity.Dispose();
            }
            catch
            {
                // ActivityStopped can throw before Activity restores its previous Current.
            }
            finally
            {
                if (ReferenceEquals(Activity.Current, activity))
                {
                    try
                    {
                        Activity.Current = _parent;
                    }
                    catch
                    {
                        // The setter restores Current before calling CurrentChanged subscribers.
                    }
                }
            }
        }
    }

    public static JobStoreStartupProjectionActivity? StartJobStoreStartupProjection(int maxEventsPerJob)
    {
        var projection = new JobStoreStartupProjectionActivity(maxEventsPerJob);
        return projection.IsActive ? projection : null;
    }

    /// <summary>Owns only startup-projection tracing; listener failures must not control startup.</summary>
    public sealed class JobStoreStartupProjectionActivity : IDisposable
    {
        private readonly DiagnosticActivity? _activity;
        internal bool IsActive => _activity?.IsActive == true;

        internal JobStoreStartupProjectionActivity(int maxEventsPerJob)
        {
            _activity = StartDiagnosticActivity("agent.job_store.startup_projection");
            _activity?.SetTag("agent.job_store.max_events_per_job", maxEventsPerJob);
        }

        public void SetSuccess(int jobs, long events)
        {
            _activity?.SetTag("agent.job_store.job_count", jobs);
            _activity?.SetTag("agent.job_store.event_count", events);
            _activity?.SetStatus(ActivityStatusCode.Ok);
        }

        public void SetCancelled() => _activity?.SetTag("outcome", "cancelled");

        public void SetError(string errorType)
        {
            _activity?.SetTag("error.type", errorType);
            _activity?.SetStatus(ActivityStatusCode.Error, "startup_projection_failed");
        }

        public void Dispose() => _activity?.Dispose();
    }

    public static bool TryRecordJobEventPageReadDuration(double elapsedMilliseconds, in TagList tags)
    {
        try
        {
            JobEventPageReadMilliseconds.Record(elapsedMilliseconds, tags);
            return true;
        }
        catch
        {
            // Observers cannot change the authoritative read outcome or replace its exception.
            return false;
        }
    }

    public static bool TryRecordJobEventPageSize(long size, in TagList tags)
    {
        try
        {
            JobEventPageSize.Record(size, tags);
            return true;
        }
        catch
        {
            // A successfully materialized page remains available if telemetry delivery fails.
            return false;
        }
    }

    public static bool TryRecordJobEventPageReadError(in TagList tags)
    {
        try
        {
            JobEventPageReadErrors.Add(1, tags);
            return true;
        }
        catch
        {
            // Preserve the original storage or materialization failure without fallback logging.
            return false;
        }
    }

    public static bool TryRecordDeveloperReceiptSigningRecovery()
    {
        try
        {
            DeveloperReceiptSigningRecoveries.Add(1);
            return true;
        }
        catch
        {
            // Observer failures cannot prevent persistence of the authoritative recovery decision.
            return false;
        }
    }

    public static bool TryRecordDeveloperReceiptSigningRecoveryDelay(
        double delayMilliseconds,
        int recoveryAttempt)
    {
        try
        {
            DeveloperReceiptSigningRecoveryDelayMilliseconds.Record(
                delayMilliseconds,
                new KeyValuePair<string, object?>("attempt", recoveryAttempt));
            return true;
        }
        catch
        {
            // The selected backoff remains authoritative even if an observer cannot record it.
            return false;
        }
    }

    public static bool TryRecordDeveloperReceiptSigningRecoveryExhausted()
    {
        try
        {
            DeveloperReceiptSigningRecoveryExhausted.Add(1);
            return true;
        }
        catch
        {
            // Diagnostic failure cannot bypass the exhausted policy's ManualRecovery transition.
            return false;
        }
    }

    public static bool TryRecordRunFinalizationRecovery(
        string status,
        string? reason = null)
    {
        var stableStatus = GetStableTerminalRunAttemptStatus(status);
        if (stableStatus is null || reason is not (null or "snapshot_persistence"))
            return false;

        try
        {
            if (reason is null)
            {
                RunFinalizationRecoveries.Add(
                    1,
                    new KeyValuePair<string, object?>("target_status", stableStatus));
            }
            else
            {
                RunFinalizationRecoveries.Add(
                    1,
                    new KeyValuePair<string, object?>("target_status", stableStatus),
                    new KeyValuePair<string, object?>("reason", reason));
            }
            return true;
        }
        catch
        {
            // The frozen target, fencing lease, and persisted recovery snapshot remain authoritative
            // if an in-process metric observer fails synchronously.
            return false;
        }
    }

    public static bool TryRecordRunAttemptSnapshotReconciliation(string status)
    {
        var stableStatus = GetStableTerminalRunAttemptStatus(status);
        if (stableStatus is null)
            return false;

        try
        {
            RunAttemptSnapshotReconciliations.Add(
                1,
                new KeyValuePair<string, object?>("status", stableStatus));
            return true;
        }
        catch
        {
            // The terminal RunAttempt and committed Job snapshot remain authoritative if telemetry fails.
            return false;
        }
    }

    public static bool TryRecordRunAttemptSnapshotPersistenceFailure(
        string stage,
        string status)
    {
        if (stage is not ("finalization" or "terminal"))
            return false;
        var stableStatus = GetStableTerminalRunAttemptStatus(status);
        if (stableStatus is null)
            return false;

        try
        {
            RunAttemptSnapshotPersistenceFailures.Add(
                1,
                new KeyValuePair<string, object?>("stage", stage),
                new KeyValuePair<string, object?>("status", stableStatus));
            return true;
        }
        catch
        {
            // The original persistence failure and its stable typed exception remain authoritative.
            return false;
        }
    }

    private static string? GetStableTerminalRunAttemptStatus(string status) => status switch
    {
        "Succeeded" => "Succeeded",
        "Failed" => "Failed",
        "ManualRecovery" => "ManualRecovery",
        "Cancelled" => "Cancelled",
        _ => null
    };

    private static bool IsStableRestrictedWorkspaceMaterialization(
        string mode,
        string outcome,
        string reason)
    {
        if (mode is not ("legacy" or "durable"))
            return false;

        return (outcome, reason) switch
        {
            ("completed", "none") => true,
            ("cancelled", "cancelled") => true,
            ("rejected", "tree-entry-limit" or
                "file-count-limit" or
                "file-byte-limit" or
                "total-byte-limit" or
                "reparse-point" or
                "source-containment" or
                "security-boundary") => true,
            ("failed", "enumeration-failure" or "io-failure" or "unexpected") => true,
            _ => false
        };
    }

    private static bool IsStableSqlDeadlockComponent(string component) =>
        component is
            "action-journal" or
            "command-operation-store" or
            "command-approval-resolver" or
            "llm-operation-store" or
            "workspace-checkpoint-store" or
            "developer-session-checkpoint-store" or
            "developer-session-step-store" or
            "agent-job-store" or
            "conversation-memory" or
            "source-integration-journal" or
            "command-approval-expiry-reaper" or
            "commit-retention-reaper";

    private static bool TryRecordLlmTokenAccountingOccurrence(Counter<long> counter)
    {
        try
        {
            counter.Add(1);
            return true;
        }
        catch
        {
            // SQL token accounting remains authoritative if telemetry fails.
            return false;
        }
    }

    private static IEnumerable<Measurement<long>> ObserveSelfDiagnosticDispatch(
        Func<AgentSelfDiagnosticDispatchDiagnostics.Snapshot, long> select)
    {
        yield return new(select(AgentSelfDiagnosticDispatchDiagnostics.Read(AgentSelfDiagnosticDispatchDiagnostics.Plane.Metrics)),
            new KeyValuePair<string, object?>("plane", "metrics"));
        yield return new(select(AgentSelfDiagnosticDispatchDiagnostics.Read(AgentSelfDiagnosticDispatchDiagnostics.Plane.Logs)),
            new KeyValuePair<string, object?>("plane", "logs"));
    }

    private static bool TryAdjustNonNegative(ref long current, long delta)
    {
        if (delta is not (1 or -1))
            return false;

        return TryAdjustNonNegativeBy(ref current, delta);
    }

    private static bool TryAdjustNonNegativeBy(ref long current, long delta)
    {
        while (true)
        {
            var observed = Volatile.Read(ref current);
            if (delta < 0 && (delta == long.MinValue || observed < -delta))
                return false;
            if (delta > 0 && observed > long.MaxValue - delta)
                return false;

            var updated = observed + delta;
            if (Interlocked.CompareExchange(ref current, updated, observed) == observed)
                return true;
        }
    }
}
