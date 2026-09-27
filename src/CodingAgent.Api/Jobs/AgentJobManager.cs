using CodingAgent.Api.CommitRetention;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using CodingAgent.Application.Observability;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Idempotency;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;

namespace CodingAgent.Api.Jobs;

/// <summary>
/// 支持本地队列和 SQL 租约 Worker 的后台任务管理器。
/// SQL Action Journal 模式下，RunAttempt 的身份、终态和恢复决策均受 fencing token 保护。
/// </summary>
public sealed class AgentJobManager : BackgroundService
{
    private const string OrchestratorProtocolVersion = "agent-orchestrator/v1";
    private const string MinimumOrchestratorProtocolVersion = "agent-orchestrator/v1";
    private const string WorkerProtocolVersion = "coding-agent-worker/v1";
    private const string MinimumWorkerProtocolVersion = "coding-agent-worker/v1";
    private const string ManualRecoveryEventType = "job.manual-recovery-required";
    private const string ApprovalManualRecoveryEventType = "approval.manual-recovery-required";
    private const string CommandApprovalRequestedEventType = "job.command-approval-requested";
    private const string TerminalEvictionPersisted = "persisted";
    private const string TerminalEvictionStoreRead = "store-read";
    private const string TerminalEvictionReplay = "replay";
    private const string TerminalEvictionStartupProjection = "startup-projection";
    private const string TerminalEvictionDecisionReconcile = "decision-reconcile";
    private const string TerminalEvictionCancellationReconcile = "cancellation-reconcile";
    private const string TerminalEvictionAuthorityReconcile = "authority-reconcile";
    private const string TerminalEvictionLeaseRejected = "lease-rejected";

    private readonly ConcurrentDictionary<Guid, ManagedJob> _jobs = new();
    private readonly LocalJobQueue _queue;
    private readonly SemaphoreSlim _admissionSlots;
    private readonly SemaphoreSlim _submissionLock = new(1, 1);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AgentJobManager> _logger;
    private int _leaseHeartbeatDiagnosticActive;
    private readonly IAgentJobStore _store;
    private readonly AgentJobOptions _options;
    private readonly SourceMutationLockOptions _sourceMutationLockOptions;
    private readonly IWorkerExecutionAdmissionGate _workerExecutionAdmissionGate;
    private readonly IAgentSubmissionAdmissionGate _submissionAdmissionGate;
    private readonly TimeProvider _timeProvider;
    private readonly AgentCommitRetentionOptions _commitRetentionOptions;
    private readonly AgentWriterArtifactIdentity _writerArtifactIdentity;
    private readonly IActionJournalRepository? _actionJournalRepository;
    private readonly ILlmRunFinalizationStore? _llmRunFinalizationStore;
    private readonly IDeveloperSessionRunFinalizationStore? _developerSessionRunFinalizationStore;
    private readonly bool _usesDurableLeases;
    private readonly bool _usesDurableRunIdentity;
    private readonly bool _canResumeSourceLeaseLoss;
    private readonly bool _workerEnabled;
    private readonly bool _executeDecisionsInline;
    private readonly string _leaseOwner;
    private readonly TimeSpan _leaseDuration;
    private readonly TimeSpan _leaseHeartbeat;
    private readonly TimeSpan _commandApprovalDuration;
    private readonly TimeSpan _durablePollInterval;
    private readonly TimeSpan _durablePollMaxBackoff;
    private readonly double _durablePollJitterRatio;
    private readonly DeveloperReceiptSigningRecoveryBackoff _developerReceiptSigningRecoveryBackoff;
    private readonly SourceLeaseRecoveryBackoff _sourceLeaseRecoveryBackoff;
    private readonly WorkerAdmissionRetryDelay _workerAdmissionRetryDelay;
    private readonly TimeSpan _shutdownDrain;
    private readonly TimeSpan _shutdownFinalizationReserve;
    private readonly object _executionAdmissionSync = new();
    private readonly CancellationTokenSource _claimCancellation = new();
    private readonly CancellationTokenSource _executionAdmissionCancellation = new();
    private readonly CancellationTokenSource _executionCancellation = new();
    private readonly CancellationTokenSource _drainDeadlineCancellation = new();
    private readonly CancellationTokenSource _finalizationDeadlineCancellation = new();
    private readonly TaskCompletionSource _executionDrainCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenRegistration _drainDeadlineRegistration;
    private readonly CancellationTokenRegistration _finalizationDeadlineRegistration;
    private readonly CancellationTokenRegistration _applicationStoppingRegistration;
    private readonly CancellationToken _applicationStarted;
    private long _shutdownStartedTimestamp;
    private int _activeWorkerExecutions;
    private int _executionAdmissionClosed;
    private Task? _shutdownCoordinatorTask;
    private int _shutdownCoordinatorSettled;
    private int _drainDeadlineExpired;
    private int _finalizationDeadlineExpired;
    private int _forceCancellationStarted;
    private int _drainingMetricActive;
    private static readonly JsonSerializerOptions CanonicalCancellationFingerprintJsonOptions =
        new(JsonSerializerDefaults.Web);
    private readonly JsonSerializerOptions _jsonOptions = FileAgentJobStore.CreateJsonOptions();

    public AgentJobManager(
        IServiceScopeFactory scopeFactory,
        IAgentJobStore store,
        ILogger<AgentJobManager> logger,
        AgentJobOptions options,
        IWorkerExecutionAdmissionGate workerExecutionAdmissionGate,
        IAgentSubmissionAdmissionGate submissionAdmissionGate,
        AgentHostOptions? hostOptions = null,
        AgentActionJournalOptions? actionJournalOptions = null,
        IActionJournalRepository? actionJournalRepository = null,
        ISourceIntegrationJournal? sourceIntegrationJournal = null,
        SourceMutationLockOptions? sourceMutationLockOptions = null,
        AgentWriterArtifactIdentity? writerArtifactIdentity = null,
        IHostApplicationLifetime? applicationLifetime = null,
        ILlmRunFinalizationStore? llmRunFinalizationStore = null,
        IDeveloperSessionRunFinalizationStore? developerSessionRunFinalizationStore = null,
        TimeProvider? timeProvider = null,
        AgentCommitRetentionOptions? commitRetentionOptions = null)
    {
        _scopeFactory = scopeFactory;
        _store = store;
        _logger = logger;
        _options = options;
        // Host-backed instances must not start run/decision workers before every hosted service
        // has started. Direct hostless construction retains its existing caller-owned lifecycle.
        _applicationStarted = applicationLifetime?.ApplicationStarted ?? new CancellationToken(canceled: true);
        _sourceMutationLockOptions = sourceMutationLockOptions ?? new SourceMutationLockOptions();
        _submissionAdmissionGate = submissionAdmissionGate
            ?? throw new ArgumentNullException(nameof(submissionAdmissionGate));
        _workerExecutionAdmissionGate = workerExecutionAdmissionGate
            ?? throw new ArgumentNullException(nameof(workerExecutionAdmissionGate));
        var role = hostOptions?.Role ?? AgentHostRole.Combined;
        _workerEnabled = role is AgentHostRole.Combined or AgentHostRole.Worker;
        var workerExecutionDisabled = ReferenceEquals(
            _workerExecutionAdmissionGate,
            DisabledWorkerExecutionAdmissionGate.Instance);
        if (_workerEnabled && workerExecutionDisabled)
        {
            throw new InvalidOperationException(
                "Worker-enabled host roles cannot use the disabled worker execution admission gate.");
        }
        if (!_workerEnabled && !workerExecutionDisabled)
        {
            throw new InvalidOperationException(
                "API-only hosts require the disabled worker execution admission gate.");
        }
        _timeProvider = timeProvider ?? TimeProvider.System;
        _commitRetentionOptions = commitRetentionOptions ?? new AgentCommitRetentionOptions();
        _writerArtifactIdentity = writerArtifactIdentity ?? AgentWriterArtifactIdentityProvider.Shared;
        if (!AgentWriterArtifactIdentityProtocol.IsValid(_writerArtifactIdentity))
            throw new InvalidOperationException("The Worker writer artifact identity is invalid.");
        _usesDurableLeases = store.SupportsDistributedLeases;
        _usesDurableRunIdentity = _usesDurableLeases && actionJournalOptions?.UsesSqlServer == true;
        _canResumeSourceLeaseLoss = _usesDurableRunIdentity && sourceIntegrationJournal?.IsDurable == true;
        _actionJournalRepository = actionJournalRepository;
        _llmRunFinalizationStore = llmRunFinalizationStore;
        _developerSessionRunFinalizationStore = developerSessionRunFinalizationStore;
        if (_usesDurableRunIdentity && _actionJournalRepository is null)
            throw new InvalidOperationException("SQL Action Journal durable run identity requires IActionJournalRepository.");
        if (_usesDurableRunIdentity && _llmRunFinalizationStore is null)
            throw new InvalidOperationException("SQL Action Journal durable run identity requires ILlmRunFinalizationStore.");
        if (_usesDurableRunIdentity && _developerSessionRunFinalizationStore is null)
            throw new InvalidOperationException(
                "SQL Action Journal durable run identity requires IDeveloperSessionRunFinalizationStore.");
        _executeDecisionsInline = role == AgentHostRole.Combined;
        if (role != AgentHostRole.Combined && !_usesDurableLeases)
            throw new InvalidOperationException("API-only and Worker-only roles require a job store with distributed leases.");
        _leaseOwner = $"{options.WorkerId}:{Environment.ProcessId}:{Guid.NewGuid():N}";
        _leaseDuration = TimeSpan.FromSeconds(options.LeaseDurationSeconds);
        _leaseHeartbeat = TimeSpan.FromSeconds(options.LeaseHeartbeatSeconds);
        _commandApprovalDuration = TimeSpan.FromSeconds(options.CommandApprovalTtlSeconds);
        _durablePollInterval = TimeSpan.FromMilliseconds(options.DurablePollIntervalMilliseconds);
        _durablePollMaxBackoff = TimeSpan.FromSeconds(options.DurablePollMaxBackoffSeconds);
        _durablePollJitterRatio = options.DurablePollJitterRatio;
        _developerReceiptSigningRecoveryBackoff = new DeveloperReceiptSigningRecoveryBackoff(
            TimeSpan.FromSeconds(options.DeveloperReceiptSigningRecoveryInitialBackoffSeconds),
            TimeSpan.FromSeconds(options.DeveloperReceiptSigningRecoveryMaxBackoffSeconds),
            options.DeveloperReceiptSigningRecoveryJitterRatio);
        _sourceLeaseRecoveryBackoff = new SourceLeaseRecoveryBackoff(
            TimeSpan.FromSeconds(options.SourceLeaseRecoveryInitialBackoffSeconds),
            TimeSpan.FromSeconds(options.SourceLeaseRecoveryMaxBackoffSeconds),
            options.SourceLeaseRecoveryJitterRatio);
        _workerAdmissionRetryDelay = new WorkerAdmissionRetryDelay(options.WorkerAdmissionRetryJitterRatio);
        _shutdownDrain = TimeSpan.FromSeconds(options.ShutdownDrainSeconds);
        _shutdownFinalizationReserve = TimeSpan.FromSeconds(options.ShutdownFinalizationReserveSeconds);
        _admissionSlots = new SemaphoreSlim(options.MaxQueueDepth, options.MaxQueueDepth);
        // The semaphore is the sole local capacity authority. The removable FIFO stores at most one
        // entry per queued admitted job, so cancelling before execution can remove the entry before
        // releasing capacity instead of leaving a stale bounded-channel signal behind.
        _queue = new LocalJobQueue();
        if (_workerEnabled)
        {
            _drainDeadlineRegistration = _drainDeadlineCancellation.Token.Register(
                static state => ((AgentJobManager)state!).OnDrainDeadlineElapsed(),
                this);
            _finalizationDeadlineRegistration = _finalizationDeadlineCancellation.Token.Register(
                static state => ((AgentJobManager)state!).OnFinalizationDeadlineElapsed(),
                this);
            if (applicationLifetime is not null)
            {
                _applicationStoppingRegistration = applicationLifetime.ApplicationStopping.Register(
                    static state => ((AgentJobManager)state!).OnApplicationStopping(),
                    this);
            }
        }
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await _store.InitializeAsync(cancellationToken);

        var projectionStarted = Stopwatch.GetTimestamp();
        using var projectionActivity = AgentDiagnostics.StartJobStoreStartupProjection(_options.MaxEventsPerJob);

        IReadOnlyList<AgentJobSnapshot> snapshots;
        try
        {
            snapshots = await _store.LoadStartupAsync(cancellationToken);
            var eventCount = snapshots.Sum(snapshot => (long)(snapshot.Events?.Count ?? 0));
            var tags = new TagList { { "outcome", "success" } };
            var elapsedMilliseconds = Stopwatch.GetElapsedTime(projectionStarted).TotalMilliseconds;
            AgentDiagnostics.TryRecordJobStoreStartupProjectionDuration(elapsedMilliseconds, tags);
            AgentDiagnostics.TryRecordJobStoreStartupProjectionJobs(snapshots.Count, tags);
            AgentDiagnostics.TryRecordJobStoreStartupProjectionEvents(eventCount, tags);
            projectionActivity?.SetSuccess(snapshots.Count, eventCount);
            // Materialization remains authoritative; only the logger invocation is best-effort.
            var loggedJobCount = snapshots.Count;
            TryLog(() => _logger.LogInformation(
                "Loaded {JobCount} startup job snapshots with {EventCount} recent events in {ElapsedMilliseconds:F1} ms",
                loggedJobCount,
                eventCount,
                elapsedMilliseconds));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var tags = new TagList { { "outcome", "cancelled" } };
            AgentDiagnostics.TryRecordJobStoreStartupProjectionDuration(
                Stopwatch.GetElapsedTime(projectionStarted).TotalMilliseconds,
                tags);
            projectionActivity?.SetCancelled();
            throw;
        }
        catch (Exception exception)
        {
            var tags = new TagList { { "outcome", "error" } };
            AgentDiagnostics.TryRecordJobStoreStartupProjectionDuration(
                Stopwatch.GetElapsedTime(projectionStarted).TotalMilliseconds,
                tags);
            AgentDiagnostics.TryRecordJobStoreStartupProjectionError(tags);
            projectionActivity?.SetError(exception.GetType().Name);
            throw;
        }

        foreach (var snapshot in snapshots)
        {
            var job = snapshot.Job;
            ValidatePersistedSourceIdentity(job);
            var events = snapshot.Events ?? [];
            var originalEventCount = events.Count;
            TrimEvents(events);
            var snapshotChanged = events.Count != originalEventCount;

            if (!_usesDurableLeases && job.Status == AgentJobStatus.Running)
            {
                if (_options.RecoverInterruptedJobs)
                {
                    job.Status = AgentJobStatus.Queued;
                    job.RunStatus = AgentRunStatus.Pending;
                    job.StartedAt = null;
                    job.CompletedAt = null;
                    job.Result = null;
                    job.WaitState = null;
                    job.FailureReason = null;
                    job.FailureCode = null;
                    job.RetryAfterSeconds = null;
                    job.CurrentMessage = "服务进程在任务执行期间重启，任务已自动重新入队。";
                }
                else
                {
                    job.Status = AgentJobStatus.Failed;
                    job.RunStatus = AgentRunStatus.Failed;
                    job.CompletedAt = DateTimeOffset.UtcNow;
                    job.WaitState = null;
                    job.FailureReason = "服务进程在任务执行期间重启，任务未自动恢复。请使用重试操作。";
                    job.CurrentMessage = job.FailureReason;
                }
                snapshotChanged = true;
            }

            var state = new ManagedJob(job, events, snapshot.Idempotency, snapshot.Owner, snapshot.DecisionIdempotency);
            if (!_usesDurableLeases && job.Status == AgentJobStatus.Queued)
            {
                if (_admissionSlots.Wait(0))
                {
                    state.SlotHeld = 1;
                }
                else
                {
                    job.Status = AgentJobStatus.Failed;
                    job.RunStatus = AgentRunStatus.Failed;
                    job.CompletedAt = DateTimeOffset.UtcNow;
                    job.WaitState = null;
                    job.FailureReason = $"恢复队列超过配置容量 {_options.MaxQueueDepth}，任务未重新入队。";
                    job.CurrentMessage = job.FailureReason;
                    snapshotChanged = true;
                }
            }

            _jobs[job.JobId] = state;
            EvictDurableTerminalProjection(state, TerminalEvictionStartupProjection);
            if (snapshotChanged && !_usesDurableLeases)
                await _store.SaveAsync(CreateSnapshot(state), cancellationToken);
        }

        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_workerEnabled)
        {
            await base.StopAsync(cancellationToken);
            return;
        }

        CloseExecutionAdmission(out var activeExecutions);

        Task shutdownCoordinator;
        lock (_executionAdmissionSync)
        {
            shutdownCoordinator = _shutdownCoordinatorTask ??=
                CreateShutdownCoordinator(activeExecutions);
        }

        try
        {
            // A cancelled Host caller may stop waiting, but it must not reset or disarm the
            // process-wide signal-anchored coordinator. Later callers join the same task.
            await shutdownCoordinator.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryLog(() => _logger.LogWarning(
                "Worker StopAsync caller stopped waiting while the signal-anchored shutdown coordinator continues in the background"));
        }
    }

    private Task CreateShutdownCoordinator(int activeExecutions)
    {
        var coordinator = CoordinateWorkerShutdownAsync(activeExecutions);
        _ = coordinator.ContinueWith(
            static (task, state) =>
            {
                var manager = (AgentJobManager)state!;
                TryLog(() => manager._logger.LogCritical(
                    task.Exception,
                    "Worker shutdown coordinator faulted; the failure was observed even if no StopAsync caller remained attached"));
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        return coordinator;
    }

    private async Task CoordinateWorkerShutdownAsync(int activeExecutions)
    {
        var elapsedAtStop = GetShutdownElapsed();
        TryLog(() => _logger.LogInformation(
            "Worker shutdown coordinator joined {ElapsedMilliseconds:F0} ms after the shutdown signal; {ActiveExecutions} active executions have {RemainingDrainSeconds:F1} seconds of signal-anchored drain budget remaining",
            elapsedAtStop.TotalMilliseconds,
            activeExecutions,
            Math.Max(0, (_shutdownDrain - elapsedAtStop).TotalSeconds)));

        try
        {
            var drainToken = _drainDeadlineCancellation.Token;

            // BackgroundService.StopAsync cancels its claim-loop token. ApplicationStopping also
            // cancels the independent claim token immediately, while admitted executions and lease
            // heartbeats retain their separate execution token until the signal-anchored deadline.
            var backgroundStop = base.StopAsync(drainToken);
            try
            {
                await Task.WhenAll(backgroundStop, _executionDrainCompletion.Task)
                    .WaitAsync(drainToken);
            }
            catch (OperationCanceledException) when (drainToken.IsCancellationRequested)
            {
                // The checks below distinguish a completed graceful drain from a deadline expiry.
            }

            if (ExecuteTask is { IsCompleted: false } || !_executionDrainCompletion.Task.IsCompleted)
            {
                BeginForcedCancellation("the signal-anchored drain deadline expired");

                var finalizationToken = _finalizationDeadlineCancellation.Token;
                try
                {
                    // The bounded reserve is only for cancellation settlement, fenced requeue/recovery
                    // writes, and telemetry flush. It never extends the original signal-based budget.
                    await base.StopAsync(finalizationToken);
                    await _executionDrainCompletion.Task.WaitAsync(finalizationToken);
                }
                catch (OperationCanceledException) when (finalizationToken.IsCancellationRequested)
                {
                    // Returning at the hard deadline is safer than renewing a lease indefinitely;
                    // fencing and lease expiry let another Worker recover unfinished durable work.
                }

                if (ExecuteTask is { IsCompleted: false } || !_executionDrainCompletion.Task.IsCompleted)
                {
                    TryLog(() => _logger.LogCritical(
                        "Worker shutdown finalization deadline elapsed with {ActiveExecutions} active executions; returning control to the host and relying on lease expiry plus fencing for takeover",
                        Volatile.Read(ref _activeWorkerExecutions)));
                }
            }
        }
        finally
        {
            TryCancel(_executionCancellation, "execution");
            DisarmShutdownDeadlines();
            var duration = GetShutdownElapsed();
            var forced = Volatile.Read(ref _forceCancellationStarted) != 0;
            TryRecordWorkerMetric(
                () => AgentDiagnostics.WorkerDrainDurationMilliseconds.Record(
                    duration.TotalMilliseconds,
                    new KeyValuePair<string, object?>("forced", forced)),
                AgentDiagnostics.WorkerDrainDurationMilliseconds.Name);
            CompleteDrainingMetric();
            TryLog(() => _logger.LogInformation(
                "Worker shutdown drain finished {DrainMilliseconds:F0} ms after the shutdown signal; forced cancellation: {Forced}; finalization deadline expired: {FinalizationDeadlineExpired}",
                duration.TotalMilliseconds,
                forced,
                Volatile.Read(ref _finalizationDeadlineExpired) != 0));

            lock (_executionAdmissionSync)
            {
                _shutdownCoordinatorSettled = 1;
            }
        }
    }

    public override void Dispose()
    {
        _applicationStoppingRegistration.Dispose();
        if (!_workerEnabled)
        {
            base.Dispose();
            return;
        }

        CloseExecutionAdmission(out _);

        // Host disposal can race or precede StopAsync in test and failure paths. Always fence
        // admitted execution, but only cancel deadline tokens when an active coordinator needs its
        // waits released. Cancelling already-disarmed timers would manufacture false deadline expiry.
        TryCancel(_executionCancellation, "execution");
        lock (_executionAdmissionSync)
        {
            if (_shutdownCoordinatorTask is { IsCompleted: false } && _shutdownCoordinatorSettled == 0)
            {
                // Keep the lock while cancelling so the coordinator cannot mark itself settled
                // between this decision and the synchronous cancellation callbacks.
                TryCancel(_drainDeadlineCancellation, "drain-deadline");
                TryCancel(_finalizationDeadlineCancellation, "finalization-deadline");
            }
            else
            {
                DisarmShutdownDeadlines();
            }
        }

        CompleteDrainingMetric();
        // A still-admitted execution owns its lease timer until fenced settlement or expiry.
        // Disposing it here would manufacture lease loss and prevent the shutdown requeue.
        // Execution finally blocks retire settled timers; expiry retires uncooperative ones.
        if (_executionDrainCompletion.Task.IsCompleted)
        {
            foreach (var state in _jobs.Values)
                state.DisposeLeaseDeadline(force: true);
        }
        _drainDeadlineRegistration.Dispose();
        _finalizationDeadlineRegistration.Dispose();
        base.Dispose();
    }

    private void OnApplicationStopping()
    {
        if (!CloseExecutionAdmission(out var activeExecutions))
            return;

        TryLog(() => _logger.LogInformation(
            "Host ApplicationStopping was observed; Worker execution admission and claim I/O closed immediately while {ActiveExecutions} active executions retain heartbeat until the signal-anchored drain deadline",
            activeExecutions));
    }

    private void OnDrainDeadlineElapsed()
    {
        Interlocked.Exchange(ref _drainDeadlineExpired, 1);
        if (!_executionDrainCompletion.Task.IsCompleted)
            BeginForcedCancellation("the signal-anchored drain deadline expired");
    }

    private void OnFinalizationDeadlineElapsed()
    {
        Interlocked.Exchange(ref _finalizationDeadlineExpired, 1);
        if (ExecuteTask is { IsCompleted: false } || !_executionDrainCompletion.Task.IsCompleted)
        {
            TryLog(() => _logger.LogCritical(
                "Worker signal-anchored finalization deadline elapsed with {ActiveExecutions} active executions; shutdown waits will be released",
                Volatile.Read(ref _activeWorkerExecutions)));
        }
    }

    private bool CloseExecutionAdmission(out int activeExecutions)
    {
        lock (_executionAdmissionSync)
        {
            activeExecutions = _activeWorkerExecutions;
            if (_executionAdmissionClosed != 0)
                return false;
            _shutdownStartedTimestamp = Stopwatch.GetTimestamp();
            Volatile.Write(ref _executionAdmissionClosed, 1);
            if (activeExecutions == 0)
                _executionDrainCompletion.TrySetResult();

            // Publish the draining state before a concurrent coordinator can complete and clear it.
            // Otherwise ApplicationStopping could release this lock, lose the race to StopAsync,
            // and increment the process gauge after the coordinator had already attempted cleanup.
            if (Interlocked.CompareExchange(ref _drainingMetricActive, 1, 0) == 0)
                RecordWorkerDrainingChange(1);

            // Deadline scheduling is part of the same linearization point as admission closure.
            // A concurrent StopAsync must not create and settle the coordinator before these
            // signal-anchored timers are armed, otherwise they could be re-armed after disarm.
            ScheduleShutdownDeadlines();
        }
        TryCancel(_claimCancellation, "claim");
        TryCancel(_executionAdmissionCancellation, "execution-admission");
        return true;
    }

    private void ScheduleShutdownDeadlines()
    {
        try
        {
            _drainDeadlineCancellation.CancelAfter(GetRemainingShutdownBudget(_shutdownDrain));
            _finalizationDeadlineCancellation.CancelAfter(GetRemainingShutdownBudget(
                _shutdownDrain + _shutdownFinalizationReserve));
        }
        catch (Exception exception)
        {
            TryLog(() => _logger.LogCritical(
                exception,
                "Worker shutdown deadline scheduling failed; forcing execution cancellation immediately"));
            BeginForcedCancellation("shutdown deadline scheduling failed");
            TryCancel(_finalizationDeadlineCancellation, "finalization-deadline");
        }
    }

    private void DisarmShutdownDeadlines()
    {
        try
        {
            if (!_drainDeadlineCancellation.IsCancellationRequested)
                _drainDeadlineCancellation.CancelAfter(Timeout.InfiniteTimeSpan);
            if (!_finalizationDeadlineCancellation.IsCancellationRequested)
                _finalizationDeadlineCancellation.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Shutdown disposal is idempotent.
        }
    }

    private TimeSpan GetRemainingShutdownBudget(TimeSpan budget)
    {
        var elapsed = GetShutdownElapsed();
        return elapsed >= budget ? TimeSpan.Zero : budget - elapsed;
    }

    private TimeSpan GetShutdownElapsed()
    {
        if (Volatile.Read(ref _executionAdmissionClosed) == 0)
            return TimeSpan.Zero;

        return Stopwatch.GetElapsedTime(Volatile.Read(ref _shutdownStartedTimestamp));
    }

    private void BeginForcedCancellation(string reason)
    {
        if (Interlocked.CompareExchange(ref _forceCancellationStarted, 1, 0) != 0)
            return;

        TryRecordWorkerMetric(
            () => AgentDiagnostics.WorkerDrainForced.Add(1),
            AgentDiagnostics.WorkerDrainForced.Name);
        TryLog(() => _logger.LogWarning(
            "Worker shutdown is forcing cancellation because {Reason}; {ActiveExecutions} active executions must settle within the remaining finalization reserve",
            reason,
            Volatile.Read(ref _activeWorkerExecutions)));
        TryCancel(_executionCancellation, "execution");
    }

    private void CompleteDrainingMetric()
    {
        if (Interlocked.CompareExchange(ref _drainingMetricActive, 0, 1) == 1)
            RecordWorkerDrainingChange(-1);
    }

    private void TryCancel(CancellationTokenSource source, string cancellationDomain)
    {
        try
        {
            source.Cancel();
        }
        catch (Exception exception)
        {
            TryLog(() => _logger.LogCritical(
                exception,
                "Worker {CancellationDomain} cancellation callbacks failed; the cancellation request remains recorded",
                cancellationDomain));
        }
    }

    private string? NormalizeSubmissionSourceIdentity(string? sourceIdentity)
    {
        try
        {
            return _sourceMutationLockOptions.IdentityMode == SourceMutationLockIdentityMode.Explicit
                ? SourceMutationIdentity.Normalize(sourceIdentity ?? throw new ArgumentException(
                    "sourceIdentity is required when SourceMutationLock:IdentityMode=Explicit."))
                : SourceMutationIdentity.NormalizeOptional(sourceIdentity);
        }
        catch (ArgumentException exception)
        {
            throw new AgentJobInvalidSourceIdentityException(exception.Message);
        }
    }

    private void ValidatePersistedSourceIdentity(AgentRunJob job)
    {
        if (_sourceMutationLockOptions.IdentityMode != SourceMutationLockIdentityMode.Explicit)
            return;

        var issue = ExplicitSourceIdentityPreflight.Inspect(job);
        if (issue is not null)
            throw new InvalidOperationException($"{issue.Message} {issue.Remediation}");
    }

    public async Task<AgentRunJob> CreateAsync(
        AgentRunRequest request,
        Guid? parentJobId,
        CancellationToken cancellationToken) =>
        (await CreateAsync(
            request,
            parentJobId,
            idempotencyKey: null,
            AgentResourceOwner.LocalDevelopment,
            cancellationToken)).Job;

    public async Task<AgentRunJob> CreateAsync(
        AgentRunRequest request,
        Guid? parentJobId,
        AgentResourceOwner owner,
        CancellationToken cancellationToken) =>
        (await CreateAsync(request, parentJobId, idempotencyKey: null, owner, cancellationToken)).Job;

    public Task<AgentJobSubmissionResult> CreateAsync(
        AgentRunRequest request,
        Guid? parentJobId,
        string? idempotencyKey,
        CancellationToken cancellationToken) =>
        CreateAsync(
            request,
            parentJobId,
            idempotencyKey,
            AgentResourceOwner.LocalDevelopment,
            cancellationToken);

    public async Task<AgentJobSubmissionResult> CreateAsync(
        AgentRunRequest request,
        Guid? parentJobId,
        string? idempotencyKey,
        AgentResourceOwner owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(owner);
        await _submissionAdmissionGate.EnsureCanSubmitAsync(cancellationToken);
        if (request.ConversationId == Guid.Empty)
            throw new ArgumentException("ConversationId 不能是空 Guid。", nameof(request));
        request.SourceIdentity = NormalizeSubmissionSourceIdentity(request.SourceIdentity);

        // Hash the caller's semantic request before assigning server-generated defaults, otherwise
        // retries that omit ConversationId would conflict with their original request. The stable
        // owner is part of the namespace so two callers may safely reuse the same external key.
        var idempotency = CreateIdempotency(idempotencyKey, request, parentJobId, owner);
        request.ConversationId ??= Guid.NewGuid();

        if (_usesDurableLeases)
            return await CreateCoreAsync(request, parentJobId, idempotency, owner, cancellationToken);

        await _submissionLock.WaitAsync(cancellationToken);
        try
        {
            if (idempotency is not null)
            {
                var cached = FindIdempotentSubmission(idempotency);
                if (cached is not null) return cached;
            }
            return await CreateCoreAsync(request, parentJobId, idempotency, owner, cancellationToken);
        }
        finally
        {
            _submissionLock.Release();
        }
    }

    private async Task<AgentJobSubmissionResult> CreateCoreAsync(
        AgentRunRequest request,
        Guid? parentJobId,
        AgentJobIdempotency? idempotency,
        AgentResourceOwner owner,
        CancellationToken cancellationToken,
        int? explicitAttempt = null)
    {
        var usesAtomicStoreCreate = _usesDurableLeases || idempotency is not null || parentJobId is not null;
        var localAdmissionSlotHeld = false;
        if (!_usesDurableLeases && !usesAtomicStoreCreate)
        {
            if (!_admissionSlots.Wait(0))
                throw new AgentJobQueueFullException(_options.MaxQueueDepth);
            localAdmissionSlotHeld = true;
        }

        var attempt = explicitAttempt ?? 1;
        if (explicitAttempt is null && parentJobId is { } parent)
        {
            var parentState = await GetStateAsync(parent, cancellationToken);
            if (parentState is not null)
            {
                if (parentState.Owner != owner)
                    throw new ActionJournalIntegrityException(
                        $"Retry parent {parent} belongs to a different resource owner.");
                if (parentState.Job.Attempt <= 0)
                    throw new ActionJournalIntegrityException(
                        $"Parent job snapshot {parent} has invalid Attempt={parentState.Job.Attempt}; retry numbering cannot be derived safely.");
                attempt = checked(parentState.Job.Attempt + 1);
            }
        }
        if (attempt <= 0)
            throw new ActionJournalIntegrityException($"Job attempt must be positive, but resolved to {attempt}.");

        var job = new AgentRunJob
        {
            ParentJobId = parentJobId,
            Request = Clone(request),
            Attempt = attempt
        };
        var state = new ManagedJob(job, idempotency: idempotency, owner: owner)
        {
            SlotHeld = localAdmissionSlotHeld ? 1 : 0
        };
        var queuedProgress = new AgentRunProgress
        {
            Status = AgentRunStatus.Pending,
            EventType = "job.queued",
            Message = parentJobId is null ? "任务已进入后台执行队列。" : $"任务已作为第 {attempt} 次尝试重新入队。"
        };

        var submissionCacheEntryAdded = false;
        try
        {
            if (usesAtomicStoreCreate)
            {
                AppendProgressInMemory(state, queuedProgress);
                AgentJobCreateAdmissionReservation? localAdmission = null;
                AgentJobCreateResult createResult;
                if (_usesDurableLeases)
                {
                    createResult = await _store.TryCreateIdempotentAsync(
                        CreateSnapshot(state),
                        _options.MaxQueueDepth,
                        _options.MaxAttemptsPerLineage,
                        cancellationToken);
                }
                else
                {
                    localAdmission = new AgentJobCreateAdmissionReservation(
                        tryAcquire: () =>
                        {
                            if (!_admissionSlots.Wait(0)) return false;
                            Volatile.Write(ref state.SlotHeld, 1);
                            return true;
                        },
                        release: () => ReleaseAdmissionSlot(state));
                    createResult = await _store.TryCreateIdempotentWithAdmissionAsync(
                        CreateSnapshot(state),
                        _options.MaxQueueDepth,
                        _options.MaxAttemptsPerLineage,
                        localAdmission,
                        cancellationToken);
                }
                switch (createResult.Disposition)
                {
                    case AgentJobCreateDisposition.Replayed:
                        ReleaseAdmissionSlot(state);
                        return CacheReplayedSubmission(createResult.Snapshot!, owner);
                    case AgentJobCreateDisposition.Conflict:
                        throw new AgentJobIdempotencyConflictException();
                    case AgentJobCreateDisposition.SuccessorExists:
                        {
                            var successor = createResult.Snapshot
                                ?? throw new InvalidOperationException(
                                    "Retry successor conflicts must identify the persisted successor.");
                            throw new AgentJobRetrySuccessorExistsException(
                                parentJobId ?? throw new InvalidOperationException(
                                    "A retry successor conflict requires a parent job."),
                                successor.Job.JobId);
                        }
                    case AgentJobCreateDisposition.RetryAttemptLimitExceeded:
                        _ = AgentDiagnostics.TryRecordJobRetryAttemptLimitRejection();
                        throw new AgentJobRetryAttemptLimitReachedException(_options.MaxAttemptsPerLineage);
                    case AgentJobCreateDisposition.CapacityExceeded:
                        throw new AgentJobQueueFullException(_options.MaxQueueDepth);
                    case AgentJobCreateDisposition.AdmissionDenied:
                        throw new AgentJobSubmissionUnavailableException(_submissionAdmissionGate.RetryAfter);
                    case AgentJobCreateDisposition.LocalAdmissionUnavailable:
                        _ = AgentDiagnostics.TryRecordJobLocalAdmissionUnavailable();
                        throw new AgentJobQueueFullException(_options.MaxQueueDepth);
                    case AgentJobCreateDisposition.Created:
                        if (!_usesDurableLeases &&
                            (localAdmission?.IsHeld != true || Volatile.Read(ref state.SlotHeld) != 1))
                        {
                            throw new InvalidOperationException(
                                "The local job store reported a committed create without retaining its coordinated admission reservation.");
                        }
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown create disposition {createResult.Disposition}.");
                }

                // A durable worker may claim the newly persisted row and populate the process cache
                // before TryCreateIdempotentAsync returns. The store is the uniqueness authority in
                // that mode, so an existing cache entry is a valid create/claim race, not a JobId
                // collision. Local/idempotent queues cannot race until after this insertion.
                submissionCacheEntryAdded = _jobs.TryAdd(job.JobId, state);
                if (!_usesDurableLeases && !submissionCacheEntryAdded)
                    throw new InvalidOperationException("无法创建唯一的后台任务标识。");

                if (!_usesDurableLeases)
                    _queue.Enqueue(job.JobId);

                _ = AgentDiagnostics.TryRecordJobCreated(
                    _usesDurableLeases ? "durable" : "local");
                return new AgentJobSubmissionResult(Snapshot(state), Replayed: false);
            }

            submissionCacheEntryAdded = _jobs.TryAdd(job.JobId, state);
            if (!submissionCacheEntryAdded)
                throw new InvalidOperationException("无法创建唯一的后台任务标识。");

            await AppendProgressAsync(state, queuedProgress, cancellationToken);
            _queue.Enqueue(job.JobId);
            _ = AgentDiagnostics.TryRecordJobCreated("local");
            return new AgentJobSubmissionResult(Snapshot(state), Replayed: false);
        }
        catch
        {
            if (submissionCacheEntryAdded)
            {
                // Remove only the state inserted by this submission. A durable claim may already
                // have replaced it with a newer fenced state that must remain observable.
                ((ICollection<KeyValuePair<Guid, ManagedJob>>)_jobs).Remove(
                    new KeyValuePair<Guid, ManagedJob>(job.JobId, state));
            }
            ReleaseAdmissionSlot(state);
            throw;
        }
    }

    private AgentJobSubmissionResult? FindIdempotentSubmission(AgentJobIdempotency idempotency)
    {
        var matches = _jobs.Values
            .Where(state => string.Equals(state.Idempotency?.KeyHash, idempotency.KeyHash, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException(
                $"Idempotency digest {idempotency.KeyHash} is associated with multiple cached jobs.");
        if (matches.Length == 0) return null;
        if (!string.Equals(matches[0].Idempotency!.RequestHash, idempotency.RequestHash, StringComparison.Ordinal))
            throw new AgentJobIdempotencyConflictException();
        return new AgentJobSubmissionResult(Snapshot(matches[0]), Replayed: true);
    }

    private AgentJobSubmissionResult CacheReplayedSubmission(
        AgentJobSnapshot snapshot,
        AgentResourceOwner expectedOwner)
    {
        if (snapshot.Owner != expectedOwner)
            throw new ActionJournalIntegrityException(
                $"Idempotent replay for job {snapshot.Job.JobId} crossed a resource-owner boundary.");
        TrimEvents(snapshot.Events);
        var authoritativeJob = _usesDurableLeases ? Clone(snapshot.Job) : null;
        var replayed = new ManagedJob(snapshot.Job, snapshot.Events, snapshot.Idempotency, snapshot.Owner, snapshot.DecisionIdempotency);
        var cached = _jobs.AddOrUpdate(
            snapshot.Job.JobId,
            replayed,
            (_, current) => SelectFresherState(current, replayed));
        EvictDurableTerminalProjection(cached, TerminalEvictionReplay);

        // A durable idempotency transaction returns the authoritative persisted snapshot. The
        // process cache may concurrently contain a leased terminal projection whose fenced write
        // has not committed, so it is safe for local execution but not for the replay response.
        return new AgentJobSubmissionResult(
            authoritativeJob ?? Snapshot(cached),
            Replayed: true);
    }

    private AgentJobIdempotency? CreateIdempotency(
        string? key,
        AgentRunRequest request,
        Guid? parentJobId,
        AgentResourceOwner owner)
    {
        var keyHash = CreateIdempotencyKeyHash(key, owner);
        if (keyHash is null) return null;

        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(
            new SubmissionFingerprint(parentJobId, request),
            _jsonOptions);
        return new AgentJobIdempotency(keyHash, Sha256Hex(requestBytes));
    }

    private AgentJobDecisionIdempotency CreateDecisionIdempotency(
        string key,
        Guid jobId,
        AgentResourceOwner owner,
        ApprovalDecisionKind kind,
        ApprovalIntegrationMode? effectiveMode)
    {
        string keyHash;
        try
        {
            keyHash = PrincipalScopedIdempotency.CreateKeyHash(
                key,
                owner,
                "agent-job-decision-idempotency-key/v1");
        }
        catch (AgentApiInvalidIdempotencyKeyException exception)
        {
            throw new AgentJobInvalidIdempotencyKeyException(exception.Message);
        }

        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(
            new DecisionFingerprint(
                SchemaVersion: 1,
                TenantIdSha256: owner.TenantIdSha256,
                PrincipalIdSha256: owner.PrincipalIdSha256,
                JobId: jobId,
                Action: kind == ApprovalDecisionKind.Approve ? "approve" : "reject",
                IntegrationMode: kind == ApprovalDecisionKind.Approve ? effectiveMode?.ToString() : null),
            CanonicalCancellationFingerprintJsonOptions);
        return new AgentJobDecisionIdempotency(keyHash, Sha256Hex(requestBytes));
    }

    private AgentJobCancellationIdempotency? CreateCancellationIdempotency(
        string? key,
        Guid jobId,
        AgentResourceOwner owner)
    {
        var keyHash = CreateIdempotencyKeyHash(key, owner);
        if (keyHash is null) return null;

        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(
            new CancellationFingerprint(
                SchemaVersion: 1,
                JobId: jobId,
                ReasonCode: "job.cancellation-requested",
                Actor: "system"),
            CanonicalCancellationFingerprintJsonOptions);
        return new AgentJobCancellationIdempotency(keyHash, Sha256Hex(requestBytes));
    }

    private static string? CreateIdempotencyKeyHash(string? key, AgentResourceOwner owner)
    {
        if (key is null) return null;
        if (!PrincipalScopedIdempotency.TryValidate(key, out var error))
            throw new AgentJobInvalidIdempotencyKeyException(error);

        try
        {
            return PrincipalScopedIdempotency.CreateKeyHash(
                key,
                owner,
                "agent-api-idempotency-key/v2");
        }
        catch (AgentApiInvalidIdempotencyKeyException exception)
        {
            throw new AgentJobInvalidIdempotencyKeyException(exception.Message);
        }
    }

    private static string Sha256Hex(ReadOnlySpan<byte> value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    private AgentRunJob? GetLocalSnapshot(Guid jobId) =>
        _jobs.TryGetValue(jobId, out var state) ? Snapshot(state) : null;

    public Task<AgentRunJob?> GetAsync(Guid jobId, CancellationToken cancellationToken) =>
        GetAsync(jobId, AgentResourceOwner.LocalDevelopment, cancellationToken);

    public async Task<AgentRunJob?> GetAsync(
        Guid jobId,
        AgentResourceOwner owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var state = await GetStateAsync(jobId, cancellationToken);
        return state is null || state.Owner != owner ? null : Snapshot(state);
    }

    private IReadOnlyList<AgentJobEvent> GetLocalEvents(Guid jobId, long afterSequence)
    {
        if (!_jobs.TryGetValue(jobId, out var state)) return [];
        lock (state.SyncRoot)
            return state.Events
                .Where(x => x.Sequence > afterSequence)
                .OrderBy(x => x.Sequence)
                .Take(_options.EventReadBatchSize)
                .Select(Clone)
                .ToArray();
    }

    public Task<IReadOnlyList<AgentJobEvent>> GetEventsAsync(
        Guid jobId,
        long afterSequence,
        CancellationToken cancellationToken) =>
        GetEventsAsync(jobId, afterSequence, AgentResourceOwner.LocalDevelopment, cancellationToken);

    public async Task<IReadOnlyList<AgentJobEvent>> GetEventsAsync(
        Guid jobId,
        long afterSequence,
        AgentResourceOwner owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (!_usesDurableLeases)
        {
            var state = await GetStateAsync(jobId, cancellationToken);
            return state is null || state.Owner != owner
                ? []
                : GetLocalEvents(jobId, afterSequence);
        }

        var pageReadStarted = Stopwatch.GetTimestamp();
        try
        {
            var events = (await _store.LoadEventPageAsync(
                    jobId,
                    afterSequence,
                    _options.EventReadBatchSize,
                    owner,
                    cancellationToken))
                .Select(Clone)
                .ToArray();
            var tags = new TagList { { "outcome", "success" } };
            _ = AgentDiagnostics.TryRecordJobEventPageReadDuration(
                Stopwatch.GetElapsedTime(pageReadStarted).TotalMilliseconds,
                tags);
            _ = AgentDiagnostics.TryRecordJobEventPageSize(events.LongLength, tags);
            return events;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var tags = new TagList { { "outcome", "cancelled" } };
            _ = AgentDiagnostics.TryRecordJobEventPageReadDuration(
                Stopwatch.GetElapsedTime(pageReadStarted).TotalMilliseconds,
                tags);
            throw;
        }
        catch (Exception)
        {
            var tags = new TagList { { "outcome", "error" } };
            _ = AgentDiagnostics.TryRecordJobEventPageReadDuration(
                Stopwatch.GetElapsedTime(pageReadStarted).TotalMilliseconds,
                tags);
            _ = AgentDiagnostics.TryRecordJobEventPageReadError(tags);
            throw;
        }
    }

    public async Task<AgentRunJob?> CancelAsync(Guid jobId, CancellationToken cancellationToken) =>
        (await CancelAsync(
            jobId,
            idempotencyKey: null,
            AgentResourceOwner.LocalDevelopment,
            cancellationToken)).Job;

    public async Task<AgentRunJob?> CancelAsync(
        Guid jobId,
        AgentResourceOwner owner,
        CancellationToken cancellationToken) =>
        (await CancelAsync(jobId, idempotencyKey: null, owner, cancellationToken)).Job;

    public Task<AgentJobCancellationSubmissionResult> CancelAsync(
        Guid jobId,
        string? idempotencyKey,
        CancellationToken cancellationToken) =>
        CancelAsync(jobId, idempotencyKey, AgentResourceOwner.LocalDevelopment, cancellationToken);

    public async Task<AgentJobCancellationSubmissionResult> CancelAsync(
        Guid jobId,
        string? idempotencyKey,
        AgentResourceOwner owner,
        CancellationToken cancellationToken)
    {
        if (jobId == Guid.Empty)
            throw new ArgumentException("Agent job cancellation requires a non-empty job identifier.", nameof(jobId));
        ArgumentNullException.ThrowIfNull(owner);

        var idempotency = CreateCancellationIdempotency(idempotencyKey, jobId, owner);
        if (idempotency is not null && !_store.SupportsDurableCancellationIdempotency)
            throw new AgentJobCancellationIdempotencyUnavailableException();

        if (_usesDurableLeases)
        {
            // The owner-aware SQL transaction is the cross-instance linearization point for both
            // cancellation and caller idempotency. It must run without an existence preflight so
            // missing and cross-owner jobs share the same durable NotFound/replay contract.
            _jobs.TryGetValue(jobId, out var cachedState);
            var ownedCachedState = cachedState is not null && cachedState.Owner == owner
                ? cachedState
                : null;
            var result = await _store.RequestCancellationAsync(
                jobId,
                owner,
                idempotency,
                cancellationToken);

            if (result.Disposition == AgentJobCancellationDisposition.NotFound ||
                (result.Disposition == AgentJobCancellationDisposition.ExactReplay &&
                 result.JobStatus is null))
            {
                return new AgentJobCancellationSubmissionResult(null, result.Disposition);
            }

            if (result.WasAccepted && ownedCachedState is not null)
            {
                // Do not mutate process-local state before the durable transaction commits. Once it
                // commits, stop only a lease that belongs to the same stable owner.
                lock (ownedCachedState.SyncRoot)
                {
                    ownedCachedState.Job.CancellationRequested = true;
                    if (!ownedCachedState.Job.IsTerminal)
                        ownedCachedState.Job.CurrentMessage = "已请求取消；正在与持久化状态收敛。";
                }
                if (ownedCachedState.Lease is not null) SignalUserCancellation(ownedCachedState);
            }

            var durableSnapshot = await ReloadAfterCancellationConflictAsync(
                jobId,
                owner,
                CancellationToken.None);
            if (durableSnapshot is null)
            {
                throw new InvalidOperationException(
                    "Durable job disappeared after its owner-aware cancellation transaction returned an existing job result.");
            }

            return new AgentJobCancellationSubmissionResult(
                Clone(durableSnapshot.Job),
                result.Disposition);
        }

        var state = await GetStateAsync(jobId, cancellationToken);
        if (state is null || state.Owner != owner)
        {
            return new AgentJobCancellationSubmissionResult(
                null,
                AgentJobCancellationDisposition.NotFound);
        }

        await _submissionLock.WaitAsync(cancellationToken);
        try
        {
            return await CancelLocalAsync(state, cancellationToken);
        }
        finally
        {
            _submissionLock.Release();
        }
    }

    private async Task<AgentJobCancellationSubmissionResult> CancelLocalAsync(
        ManagedJob state,
        CancellationToken cancellationToken)
    {
        var publishCancellation = false;
        var cancellationPersistencePending = false;
        lock (state.SyncRoot)
        {
            if (!state.Job.IsTerminal)
            {
                SignalUserCancellation(state);
                if (state.Job.Status == AgentJobStatus.Queued)
                {
                    state.Job.Status = AgentJobStatus.Cancelled;
                    state.Job.RunStatus = AgentRunStatus.Cancelled;
                    state.Job.CompletedAt = DateTimeOffset.UtcNow;
                    state.Job.WaitState = null;
                    state.Job.FailureReason = "任务在开始执行前被取消。";
                    state.Job.FailureCode = null;
                    state.Job.RetryAfterSeconds = null;
                    state.Job.CurrentMessage = state.Job.FailureReason;
                    state.Job.CancellationRequested = true;
                    state.LocalQueuedCancellationPersistencePending = 1;
                    publishCancellation = true;
                }
            }

            cancellationPersistencePending = state.LocalQueuedCancellationPersistencePending == 1;
        }

        // Remove the runnable identity first, but retain its admission slot until the terminal
        // snapshot is durable. If persistence fails, retries remain fail closed and can finish the
        // same cancellation without allowing a replacement job to overtake the old queued file.
        if (cancellationPersistencePending)
            _queue.TryRemove(state.Job.JobId);

        if (publishCancellation)
        {
            await AppendProgressAsync(state, new AgentRunProgress
            {
                Status = AgentRunStatus.Cancelled,
                EventType = "job.cancelled",
                Message = "任务在开始执行前被取消。"
            }, CancellationToken.None);
        }
        else
        {
            await PersistAsync(state, cancellationToken);
        }

        if (cancellationPersistencePending)
        {
            lock (state.SyncRoot)
            {
                state.LocalQueuedCancellationPersistencePending = 0;
            }
            ReleaseAdmissionSlot(state);
            await state.DisposeLeaseDeadlineAsync();
        }

        return new AgentJobCancellationSubmissionResult(
            Snapshot(state),
            publishCancellation
                ? AgentJobCancellationDisposition.Accepted
                : AgentJobCancellationDisposition.TerminalReplay);
    }

    public async Task<AgentRunJob?> RetryAsync(Guid jobId, CancellationToken cancellationToken) =>
        (await RetryAsync(
            jobId,
            idempotencyKey: null,
            AgentResourceOwner.LocalDevelopment,
            cancellationToken))?.Job;

    public async Task<AgentRunJob?> RetryAsync(
        Guid jobId,
        AgentResourceOwner owner,
        CancellationToken cancellationToken) =>
        (await RetryAsync(jobId, idempotencyKey: null, owner, cancellationToken))?.Job;

    public Task<AgentJobSubmissionResult?> RetryAsync(
        Guid jobId,
        string? idempotencyKey,
        CancellationToken cancellationToken) =>
        RetryAsync(jobId, idempotencyKey, AgentResourceOwner.LocalDevelopment, cancellationToken);

    public async Task<AgentJobSubmissionResult?> RetryAsync(
        Guid jobId,
        string? idempotencyKey,
        AgentResourceOwner owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        await _submissionAdmissionGate.EnsureCanSubmitAsync(cancellationToken);
        var state = await GetStateAsync(jobId, cancellationToken);
        if (state is null || state.Owner != owner) return null;
        AgentRunRequest request;
        int nextAttempt;
        AgentJobRetryDeferredException? retryDeferral;
        lock (state.SyncRoot)
        {
            if (!state.Job.IsTerminal)
                throw new InvalidOperationException("只能重试已经结束的任务。");
            if (state.Events.Any(item => IsManualRecoveryEvent(item.Progress.EventType)))
            {
                throw new InvalidOperationException(
                    "任务处于 ManualRecovery，禁止普通重试。请先核对未知副作用、修复版本/确定性问题并执行受控恢复。");
            }
            if (state.Job.Attempt <= 0)
                throw new ActionJournalIntegrityException(
                    $"Job snapshot {jobId} has invalid Attempt={state.Job.Attempt}; explicit retry is blocked until the snapshot is repaired.");

            retryDeferral = CreateRetryDeferral(state.Job, _timeProvider.GetUtcNow());
            if (retryDeferral is null)
            {
                nextAttempt = checked(state.Job.Attempt + 1);
                request = Clone(state.Job.Request);
            }
            else
            {
                nextAttempt = 0;
                request = null!;
            }
        }

        if (retryDeferral is not null)
        {
            _ = AgentDiagnostics.TryRecordJobRetryDeferral(retryDeferral.Cause);
            throw retryDeferral;
        }

        var idempotency = CreateIdempotency(idempotencyKey, request, jobId, owner);
        if (_usesDurableLeases)
        {
            return await CreateCoreAsync(
                request,
                jobId,
                idempotency,
                owner,
                cancellationToken,
                explicitAttempt: nextAttempt);
        }

        await _submissionLock.WaitAsync(cancellationToken);
        try
        {
            if (idempotency is not null)
            {
                var cached = FindIdempotentSubmission(idempotency);
                if (cached is not null) return cached;
            }
            return await CreateCoreAsync(
                request,
                jobId,
                idempotency,
                owner,
                cancellationToken,
                explicitAttempt: nextAttempt);
        }
        finally
        {
            _submissionLock.Release();
        }
    }

    private static AgentJobRetryDeferredException? CreateRetryDeferral(
        AgentRunJob job,
        DateTimeOffset nowUtc)
    {
        var cause = job.FailureCode switch
        {
            AgentPromptMemoryAdmissionRejectedException.QueueFullFailureCode =>
                AgentPromptMemoryAdmissionFailure.QueueFull,
            AgentPromptMemoryAdmissionRejectedException.CapacityTimeoutFailureCode =>
                AgentPromptMemoryAdmissionFailure.CapacityTimeout,
            _ => (AgentPromptMemoryAdmissionFailure?)null
        };
        if (cause is null)
            return null;

        if (job.Status != AgentJobStatus.Failed ||
            job.RunStatus != AgentRunStatus.Failed ||
            job.CompletedAt is null ||
            job.RetryAfterSeconds != AgentPromptMemoryAdmissionRejectedException.DefaultRetryAfterSeconds ||
            job.Result is null ||
            job.Result.Status != AgentRunStatus.Failed ||
            !string.Equals(job.Result.FailureCode, job.FailureCode, StringComparison.Ordinal) ||
            job.Result.RetryAfterSeconds != job.RetryAfterSeconds ||
            job.Result.CompletedAt != job.CompletedAt)
        {
            throw new ActionJournalIntegrityException(
                $"Job snapshot {job.JobId} contains an inconsistent prompt-memory overload retry contract; explicit retry is blocked until the snapshot is repaired.");
        }

        DateTimeOffset retryNotBefore;
        try
        {
            retryNotBefore = job.CompletedAt.Value.AddSeconds(job.RetryAfterSeconds.Value);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new ActionJournalIntegrityException(
                $"Job snapshot {job.JobId} contains an invalid prompt-memory overload retry deadline.");
        }

        var remaining = retryNotBefore - nowUtc;
        if (remaining <= TimeSpan.Zero)
            return null;

        var maximumAdvertisedDelay = TimeSpan.FromSeconds(job.RetryAfterSeconds.Value);
        if (remaining > maximumAdvertisedDelay)
            remaining = maximumAdvertisedDelay;
        return new AgentJobRetryDeferredException(cause.Value, remaining);
    }

    public Task<AgentRunJob?> ApproveAsync(
        Guid jobId,
        ApprovalIntegrationMode? requestedMode,
        CancellationToken cancellationToken) =>
        ExecuteDecisionAsync(
            jobId,
            AgentResourceOwner.LocalDevelopment,
            ApprovalDecisionKind.Approve,
            requestedMode,
            cancellationToken);

    public Task<AgentRunJob?> ApproveAsync(
        Guid jobId,
        ApprovalIntegrationMode? requestedMode,
        AgentResourceOwner owner,
        CancellationToken cancellationToken) =>
        ExecuteDecisionAsync(jobId, owner, ApprovalDecisionKind.Approve, requestedMode, cancellationToken);

    public Task<AgentRunJob?> RejectAsync(Guid jobId, CancellationToken cancellationToken) =>
        ExecuteDecisionAsync(
            jobId,
            AgentResourceOwner.LocalDevelopment,
            ApprovalDecisionKind.Reject,
            null,
            cancellationToken);

    public Task<AgentRunJob?> RejectAsync(
        Guid jobId,
        AgentResourceOwner owner,
        CancellationToken cancellationToken) =>
        ExecuteDecisionAsync(jobId, owner, ApprovalDecisionKind.Reject, null, cancellationToken);

    public Task<AgentJobDecisionSubmissionResult> ApproveAsync(
        Guid jobId,
        ApprovalIntegrationMode? requestedMode,
        string? idempotencyKey,
        AgentResourceOwner owner,
        CancellationToken cancellationToken) =>
        ExecuteIdempotentDecisionAsync(
            jobId,
            owner,
            ApprovalDecisionKind.Approve,
            requestedMode,
            idempotencyKey,
            cancellationToken);

    public Task<AgentJobDecisionSubmissionResult> RejectAsync(
        Guid jobId,
        string? idempotencyKey,
        AgentResourceOwner owner,
        CancellationToken cancellationToken) =>
        ExecuteIdempotentDecisionAsync(
            jobId,
            owner,
            ApprovalDecisionKind.Reject,
            requestedMode: null,
            idempotencyKey,
            cancellationToken);

    private async Task<AgentJobDecisionSubmissionResult> ExecuteIdempotentDecisionAsync(
        Guid jobId,
        AgentResourceOwner owner,
        ApprovalDecisionKind kind,
        ApprovalIntegrationMode? requestedMode,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (idempotencyKey is null)
        {
            var legacyJob = await ExecuteDecisionAsync(jobId, owner, kind, requestedMode, cancellationToken);
            return new AgentJobDecisionSubmissionResult(
                legacyJob,
                legacyJob is null
                    ? AgentJobDecisionDisposition.NotFound
                    : AgentJobDecisionDisposition.Submitted);
        }

        if (!PrincipalScopedIdempotency.TryValidate(idempotencyKey, out var keyError))
            throw new AgentJobInvalidIdempotencyKeyException(keyError);
        if (!_store.SupportsDurableDecisionIdempotency)
            throw new AgentJobDecisionIdempotencyUnavailableException();

        ArgumentNullException.ThrowIfNull(owner);
        var state = await GetStateAsync(jobId, cancellationToken);
        if (state is null || state.Owner != owner)
        {
            return new AgentJobDecisionSubmissionResult(
                null,
                AgentJobDecisionDisposition.NotFound);
        }

        await state.DecisionLock.WaitAsync(cancellationToken);
        try
        {
            AgentJobDecisionIdempotency idempotency;
            AgentJobSnapshot? candidate = null;
            lock (state.SyncRoot)
            {
                var checkpoint = GetApprovalCheckpoint(state.Job);
                ApprovalIntegrationMode? effectiveMode = kind == ApprovalDecisionKind.Approve
                    ? requestedMode ?? checkpoint.IntegrationMode
                    : null;
                idempotency = CreateDecisionIdempotency(
                    idempotencyKey,
                    jobId,
                    owner,
                    kind,
                    effectiveMode);

                if (state.Job.Status == AgentJobStatus.AwaitingApproval)
                {
                    ValidateDecisionState(state.Job, checkpoint, kind);
                    ValidateRequestedIntegrationMode(state.Job, checkpoint, kind, requestedMode);
                    var prepared = new ManagedJob(
                        Clone(state.Job),
                        state.Events.Select(Clone).ToList(),
                        state.Idempotency,
                        state.Owner,
                        idempotency);
                    PrepareDecisionIntent(prepared, kind, requestedMode);
                    candidate = CreateSnapshot(prepared);
                }
            }

            var storeResult = await _store.SubmitDecisionAsync(
                new AgentJobDecisionSubmission(jobId, owner, idempotency, candidate),
                cancellationToken);
            switch (storeResult.Disposition)
            {
                case AgentJobDecisionDisposition.NotFound:
                    return new AgentJobDecisionSubmissionResult(null, storeResult.Disposition);
                case AgentJobDecisionDisposition.IdempotencyConflict:
                    throw new AgentJobDecisionIdempotencyConflictException(jobId);
                case AgentJobDecisionDisposition.DecisionConflict:
                    throw new AgentJobDecisionConflictException(jobId);
                case AgentJobDecisionDisposition.Submitted:
                case AgentJobDecisionDisposition.ExactReplay:
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unsupported durable decision disposition {storeResult.Disposition}.");
            }

            var authoritative = storeResult.Snapshot
                ?? throw new InvalidOperationException(
                    "A successful durable decision submission did not return its authoritative snapshot.");
            TrimEvents(authoritative.Events);
            // Cache replacements must retain the per-job decision lock. The local recovery worker
            // enumerates the cache, so publishing a projection with a fresh lock would allow it to
            // repeat workspace/Git side effects while this request still holds the previous lock.
            var authoritativeState = new ManagedJob(
                authoritative.Job,
                authoritative.Events,
                authoritative.Idempotency,
                authoritative.Owner,
                authoritative.DecisionIdempotency,
                state.DecisionLock);
            authoritativeState.FreshDecisionIntent =
                storeResult.Disposition == AgentJobDecisionDisposition.Submitted;
            _jobs.AddOrUpdate(
                jobId,
                authoritativeState,
                (_, current) => current.Lease is null ? authoritativeState : current);

            if (storeResult.Disposition == AgentJobDecisionDisposition.ExactReplay)
            {
                return new AgentJobDecisionSubmissionResult(
                    Clone(authoritative.Job),
                    storeResult.Disposition);
            }

            if (_usesDurableLeases && !_executeDecisionsInline)
            {
                return new AgentJobDecisionSubmissionResult(
                    Clone(authoritative.Job),
                    storeResult.Disposition);
            }

            using var activeExecution = TryBeginWorkerExecution("decision");
            if (activeExecution is null)
            {
                return new AgentJobDecisionSubmissionResult(
                    Clone(authoritative.Job),
                    storeResult.Disposition);
            }

            using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _executionCancellation.Token);
            var executionToken = executionCancellation.Token;
            var executionState = authoritativeState;
            if (_usesDurableLeases)
            {
                var claimStarted = _timeProvider.GetTimestamp();
                var lease = await _store.TryClaimDecisionAsync(
                    jobId,
                    CreateDecisionLeaseOwner(jobId),
                    _leaseDuration,
                    executionToken);
                lease = AdmitLeaseClaimResponse(lease, claimStarted);
                if (lease is null)
                {
                    return new AgentJobDecisionSubmissionResult(
                        Clone(authoritative.Job),
                        storeResult.Disposition);
                }

                executionState = CreateManagedJob(lease, claimStarted);
                executionState.FreshDecisionIntent = true;
                _jobs.AddOrUpdate(
                    jobId,
                    executionState,
                    (_, current) => current.Lease is null ? executionState : current);
            }

            await ProcessDecisionAsync(executionState, executionToken, throwOnFailure: true);
            return new AgentJobDecisionSubmissionResult(
                Snapshot(executionState),
                storeResult.Disposition);
        }
        finally
        {
            state.DecisionLock.Release();
        }
    }

    private async Task<AgentRunJob?> ExecuteDecisionAsync(
        Guid jobId,
        AgentResourceOwner owner,
        ApprovalDecisionKind kind,
        ApprovalIntegrationMode? requestedMode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var state = await GetStateAsync(jobId, cancellationToken);
        if (state is null || state.Owner != owner) return null;
        await state.DecisionLock.WaitAsync(cancellationToken);
        try
        {
            if (_usesDurableLeases && !_executeDecisionsInline)
                return await SubmitDecisionIntentAsync(state, kind, requestedMode, cancellationToken);

            lock (state.SyncRoot)
            {
                var checkpoint = GetApprovalCheckpoint(state.Job);
                if (IsCompletedDecision(state.Job, checkpoint, kind))
                    return Snapshot(state);
            }

            using var activeExecution = TryBeginWorkerExecution("decision");
            if (activeExecution is null)
            {
                throw new InvalidOperationException(
                    "Agent Worker 正在关闭，新的审批执行已停止接纳；审批状态未变更，请稍后由可用实例重试。");
            }

            using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _executionCancellation.Token);
            cancellationToken = executionCancellation.Token;

            if (!_usesDurableLeases)
            {
                var shouldExecute = PrepareLocalDecision(state, kind, requestedMode);
                if (!shouldExecute) return Snapshot(state);
                await PersistAsync(state, cancellationToken);
                await ProcessDecisionAsync(state, cancellationToken, throwOnFailure: true);
                return Snapshot(state);
            }

            AgentJobLease? lease;
            AgentJobSnapshot? candidate = null;
            lock (state.SyncRoot)
            {
                var checkpoint = GetApprovalCheckpoint(state.Job);
                if (IsCompletedDecision(state.Job, checkpoint, kind)) return Snapshot(state);
                ValidateDecisionState(state.Job, checkpoint, kind);
                ValidateRequestedIntegrationMode(state.Job, checkpoint, kind, requestedMode);

                if (state.Job.Status == AgentJobStatus.AwaitingApproval)
                {
                    var prepared = new ManagedJob(Clone(state.Job), state.Events.Select(Clone).ToList(), state.Idempotency, state.Owner, state.DecisionIdempotency);
                    PrepareDecisionIntent(prepared, kind, requestedMode);
                    candidate = CreateSnapshot(prepared);
                }
            }

            var decisionOwner = CreateDecisionLeaseOwner(jobId);
            var claimStarted = _timeProvider.GetTimestamp();
            lease = candidate is not null
                ? await _store.TryBeginDecisionAsync(candidate, decisionOwner, _leaseDuration, cancellationToken)
                : await _store.TryClaimDecisionAsync(jobId, decisionOwner, _leaseDuration, cancellationToken);
            lease = AdmitLeaseClaimResponse(lease, claimStarted);
            if (lease is null)
            {
                var refreshed = await _store.LoadJobAsync(jobId, cancellationToken);
                if (refreshed is null) return null;
                TrimEvents(refreshed.Events);
                var refreshedState = new ManagedJob(
                    refreshed.Job,
                    refreshed.Events,
                    refreshed.Idempotency,
                    refreshed.Owner,
                    refreshed.DecisionIdempotency,
                    state.DecisionLock);
                var cached = _jobs.AddOrUpdate(
                    jobId,
                    refreshedState,
                    (_, current) => current.Lease is null ? refreshedState : current);
                EvictDurableTerminalProjection(cached, TerminalEvictionDecisionReconcile);
                var checkpoint = GetApprovalCheckpoint(refreshed.Job);
                if (IsCompletedDecision(refreshed.Job, checkpoint, kind)) return Clone(refreshed.Job);
                ValidateDecisionState(refreshed.Job, checkpoint, kind);
                ValidateRequestedIntegrationMode(refreshed.Job, checkpoint, kind, requestedMode);
                throw new InvalidOperationException("另一个 Worker 正在处理该审批操作，请稍后重试。");
            }

            var claimed = CreateManagedJob(lease, claimStarted);
            claimed.FreshDecisionIntent = candidate is not null;
            _jobs.AddOrUpdate(jobId, claimed, (_, current) => current.Lease is null ? claimed : current);
            await ProcessDecisionAsync(claimed, cancellationToken, throwOnFailure: true);
            return Snapshot(claimed);
        }
        finally
        {
            state.DecisionLock.Release();
        }
    }

    private async Task<AgentRunJob> SubmitDecisionIntentAsync(
        ManagedJob state,
        ApprovalDecisionKind kind,
        ApprovalIntegrationMode? requestedMode,
        CancellationToken cancellationToken)
    {
        AgentJobSnapshot? candidate = null;
        lock (state.SyncRoot)
        {
            var checkpoint = GetApprovalCheckpoint(state.Job);
            if (IsCompletedDecision(state.Job, checkpoint, kind)) return Snapshot(state);
            ValidateDecisionState(state.Job, checkpoint, kind);
            ValidateRequestedIntegrationMode(state.Job, checkpoint, kind, requestedMode);

            if (state.Job.Status == AgentJobStatus.AwaitingApproval)
            {
                var prepared = new ManagedJob(Clone(state.Job), state.Events.Select(Clone).ToList(), state.Idempotency, state.Owner, state.DecisionIdempotency);
                PrepareDecisionIntent(prepared, kind, requestedMode);
                candidate = CreateSnapshot(prepared);
            }
            else
            {
                return Snapshot(state);
            }
        }

        if (await _store.TrySubmitDecisionAsync(candidate, cancellationToken))
        {
            var submitted = new ManagedJob(
                candidate.Job,
                candidate.Events,
                candidate.Idempotency,
                candidate.Owner,
                candidate.DecisionIdempotency,
                state.DecisionLock);
            _jobs.AddOrUpdate(candidate.Job.JobId, submitted, (_, current) => current.Lease is null ? submitted : current);
            return Clone(candidate.Job);
        }

        var refreshed = await _store.LoadJobAsync(state.Job.JobId, cancellationToken)
            ?? throw new InvalidOperationException("审批意图提交竞争后任务已不存在。");
        TrimEvents(refreshed.Events);
        var refreshedState = new ManagedJob(
            refreshed.Job,
            refreshed.Events,
            refreshed.Idempotency,
            refreshed.Owner,
            refreshed.DecisionIdempotency,
            state.DecisionLock);
        var cached = _jobs.AddOrUpdate(
            state.Job.JobId,
            refreshedState,
            (_, current) => current.Lease is null ? refreshedState : current);
        EvictDurableTerminalProjection(cached, TerminalEvictionDecisionReconcile);
        var refreshedCheckpoint = GetApprovalCheckpoint(refreshed.Job);
        if (IsCompletedDecision(refreshed.Job, refreshedCheckpoint, kind)) return Clone(refreshed.Job);
        ValidateDecisionState(refreshed.Job, refreshedCheckpoint, kind);
        ValidateRequestedIntegrationMode(refreshed.Job, refreshedCheckpoint, kind, requestedMode);
        return Clone(refreshed.Job);
    }
    private bool PrepareLocalDecision(
        ManagedJob state,
        ApprovalDecisionKind kind,
        ApprovalIntegrationMode? requestedMode)
    {
        lock (state.SyncRoot)
        {
            var checkpoint = GetApprovalCheckpoint(state.Job);
            if (IsCompletedDecision(state.Job, checkpoint, kind)) return false;
            ValidateDecisionState(state.Job, checkpoint, kind);
            ValidateRequestedIntegrationMode(state.Job, checkpoint, kind, requestedMode);
            if (state.Job.Status == AgentJobStatus.AwaitingApproval)
                PrepareDecisionIntent(state, kind, requestedMode);
            return true;
        }
    }

    private void PrepareDecisionIntent(
        ManagedJob state,
        ApprovalDecisionKind kind,
        ApprovalIntegrationMode? requestedMode)
    {
        lock (state.SyncRoot)
        {
            var checkpoint = GetApprovalCheckpoint(state.Job);
            var now = _timeProvider.GetUtcNow();
            var decisionOperationId = Guid.NewGuid();
            checkpoint.DecisionOperationId = decisionOperationId;
            checkpoint.DecisionStartedAt = now;
            // Only checkpoints created before candidate evidence existed may use the legacy v1
            // journal. A v2 checkpoint with partial/corrupt evidence must remain v2 so validation
            // fails closed instead of silently downgrading to the weaker tree-only recovery path.
            checkpoint.DecisionJournalVersion = checkpoint.CandidateCommitEvidenceVersion == 0
                ? 1
                : ApprovalGitEvidence.DecisionVersion;
            checkpoint.DecisionExecutionStartedAt = null;
            checkpoint.DecisionPhase = ApprovalDecisionPhase.Prepared;
            checkpoint.Decision = null;
            checkpoint.DecidedAt = null;
            checkpoint.IntegrationHeadSha = null;
            checkpoint.IntegrationCommitEvidenceVersion = null;
            checkpoint.IntegrationCommitParentSha = null;
            checkpoint.IntegrationCommitTreeSha = null;
            checkpoint.IntegrationCommitMessageHash = null;
            checkpoint.IntegrationCommitIdentityHash = null;
            if (kind == ApprovalDecisionKind.Approve)
                checkpoint.IntegrationMode = requestedMode ?? checkpoint.IntegrationMode;

            if (checkpoint.RetainedBranchContractVersion == 2)
            {
                // Candidate-time v2 retention protects the commit before AwaitingApproval is
                // published. Every decision preserves that frozen identity so the reaper can
                // delete only after an approved/rejected durable checkpoint is observable.
            }
            else if (kind == ApprovalDecisionKind.Approve &&
                     checkpoint.IntegrationMode == ApprovalIntegrationMode.CommitOnly)
            {
                checkpoint.RetainedBranchContractVersion = _commitRetentionOptions.Enabled ? 1 : 0;
                checkpoint.RetainedBranchRetentionId = _commitRetentionOptions.Enabled ? decisionOperationId : null;
                checkpoint.RetainedBranchCreatedAt = null;
                checkpoint.RetainedBranchExpiresAt = _commitRetentionOptions.Enabled
                    ? now.AddHours(_commitRetentionOptions.RetentionHours)
                    : null;
            }
            else
            {
                checkpoint.RetainedBranchContractVersion = null;
                checkpoint.RetainedBranchRetentionId = null;
                checkpoint.RetainedBranchCreatedAt = null;
                checkpoint.RetainedBranchExpiresAt = null;
            }

            state.Job.Status = kind == ApprovalDecisionKind.Approve
                ? AgentJobStatus.ApprovalIntegrating
                : AgentJobStatus.Rejecting;
            state.Job.RunStatus = AgentRunStatus.Integrating;
            state.Job.WaitState = null;
            state.Job.FailureReason = null;
            state.Job.FailureCode = null;
            state.Job.RetryAfterSeconds = null;
            state.Job.CurrentMessage = kind == ApprovalDecisionKind.Approve
                ? "审批集成意图已持久化，等待 Worker 执行可恢复的受控集成。"
                : "拒绝意图已持久化，等待 Worker 清理隔离工作区。";
            state.FreshDecisionIntent = true;
            AppendProgressInMemory(state, new AgentRunProgress
            {
                RunId = state.Job.Result?.RunId,
                Status = AgentRunStatus.Integrating,
                EventType = kind == ApprovalDecisionKind.Approve ? "approval.integration.started" : "approval.rejection.started",
                Message = state.Job.CurrentMessage,
                Approved = kind == ApprovalDecisionKind.Approve
            });
        }
    }

    private async Task MarkDecisionExecutionStartedAsync(
        ManagedJob state,
        CancellationToken cancellationToken)
    {
        var persist = false;
        lock (state.SyncRoot)
        {
            if (!IsDecisionExecutionStatus(state.Job.Status)) return;
            var checkpoint = GetApprovalCheckpoint(state.Job);
            state.FreshDecisionIntent = checkpoint.DecisionJournalVersion >= 1 &&
                                        checkpoint.DecisionExecutionStartedAt is null;
            if (checkpoint.DecisionExecutionStartedAt is null)
            {
                checkpoint.DecisionExecutionStartedAt = DateTimeOffset.UtcNow;
                persist = true;
            }
        }

        if (!persist) return;
        try
        {
            // Write-ahead marker: no external Git/workspace side effect may begin before this is durable.
            await PersistAsync(state, cancellationToken);
        }
        catch (AgentJobLeaseLostException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw SafeDecisionFailure("无法持久化审批副作用执行起点，尚未执行任何外部副作用。", exception);
        }
    }
    private async Task ProcessDecisionAsync(
        ManagedJob state,
        CancellationToken cancellationToken,
        bool throwOnFailure)
    {
        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            state.Cancellation.Token);
        var heartbeat = state.Lease is null
            ? Task.CompletedTask
            : RunLeaseHeartbeatAsync(state, heartbeatStop.Token);
        try
        {
            await MarkDecisionExecutionStartedAsync(state, cancellationToken);
            if (state.Job.Status == AgentJobStatus.ApprovalIntegrating)
                await ProcessApprovalIntegrationAsync(state, executionCancellation.Token);
            else if (state.Job.Status == AgentJobStatus.Rejecting)
                await ProcessRejectionAsync(state, executionCancellation.Token);
            else
                return;
        }
        catch (ApprovalDecisionException exception)
        {
            await HandleDecisionFailureAsync(state, exception, CancellationToken.None);
            if (throwOnFailure) throw new InvalidOperationException(exception.Message, exception);
            _logger.LogWarning(exception, "Recoverable approval decision for job {JobId} did not complete", state.Job.JobId);
        }
        catch (ProjectLockLeaseLostException exception)
        {
            var wrapped = RecoveryDecisionFailure(
                "源代码变更租约已丢失；审批意图和已完成阶段均已保留，将由恢复 Worker 在取得新租约后继续。",
                exception);
            await HandleDecisionFailureAsync(state, wrapped, CancellationToken.None);
            if (throwOnFailure) throw new InvalidOperationException(wrapped.Message, exception);
            _logger.LogWarning(
                exception,
                "Source mutation lease was lost while processing durable decision for job {JobId}; recovery was scheduled",
                state.Job.JobId);
        }
        catch (RunAttemptTerminalSnapshotPersistenceException exception)
        {
            _logger.LogWarning(
                exception,
                "Approval RunAttempt {RunAttemptId} is terminal as {RunAttemptStatus}, but its Job snapshot requires takeover reconciliation",
                exception.RunAttemptId,
                exception.Status);
            if (throwOnFailure)
                throw new InvalidOperationException(
                    "审批 RunAttempt 已提交终态，但 Job 快照持久化失败；请等待恢复 Worker 对账。",
                    exception);
        }
        catch (RunAttemptFinalizationSnapshotPersistenceException exception)
        {
            _logger.LogWarning(
                exception,
                "Approval RunAttempt {RunAttemptId} has frozen target {RunAttemptStatus}, but its intermediate Job snapshot requires takeover recovery",
                exception.RunAttemptId,
                exception.Status);
            if (throwOnFailure)
                throw new InvalidOperationException(
                    "审批 RunAttempt 终态已冻结，但中间 Job 快照持久化失败；请等待恢复 Worker 按原终态继续。",
                    exception);
        }
        catch (RunAttemptFinalizationContinuationException exception)
        {
            _logger.LogWarning(
                exception,
                "Approval RunAttempt {RunAttemptId} has frozen target {RunAttemptStatus}; takeover will continue terminal transition without changing the target",
                exception.RunAttemptId,
                exception.Status);
            if (throwOnFailure)
                throw new InvalidOperationException(
                    "审批 RunAttempt 终态已冻结，但终态提交被中断；请等待恢复 Worker 按原终态继续。",
                    exception);
        }
        catch (AgentJobLeaseLostException)
        {
            throw;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref state.LeaseLost) == 1)
        {
            throw new AgentJobLeaseLostException(state.Job.JobId, state.Lease?.FencingToken ?? 0);
        }
        catch (OperationCanceledException exception)
        {
            var wrapped = RecoveryDecisionFailure(
                "审批操作被中断，已保留持久化意图并交由恢复 Worker 继续确认。",
                exception);
            await HandleDecisionFailureAsync(state, wrapped, CancellationToken.None);
            if (throwOnFailure) throw new InvalidOperationException(wrapped.Message, exception);
            _logger.LogWarning(exception, "Approval decision for job {JobId} was interrupted and scheduled for recovery", state.Job.JobId);
        }
        catch (Exception exception)
        {
            var wrapped = new ApprovalDecisionException(
                "审批操作发生无法确认副作用边界的错误，已停止自动重试并要求人工核对。" + exception.Message,
                ApprovalFailureDisposition.ManualRecovery,
                exception);
            try { await HandleDecisionFailureAsync(state, wrapped, CancellationToken.None); }
            catch (AgentJobLeaseLostException) { throw; }
            if (throwOnFailure) throw new InvalidOperationException(wrapped.Message, exception);
            _logger.LogError(exception, "Approval decision recovery for job {JobId} requires manual intervention", state.Job.JobId);
        }
        finally
        {
            heartbeatStop.Cancel();
            try { await heartbeat; }
            catch (OperationCanceledException) when (heartbeatStop.IsCancellationRequested) { }
            await state.DisposeLeaseDeadlineAsync();
        }
    }

    private async Task ProcessApprovalIntegrationAsync(ManagedJob state, CancellationToken cancellationToken)
    {
        ApprovalCheckpoint checkpoint;
        lock (state.SyncRoot) checkpoint = GetApprovalCheckpoint(state.Job);
        ValidateApprovalDecisionPhase(checkpoint);

        if (ApprovalSideEffectsCompleted(checkpoint))
        {
            if (checkpoint.IntegrationMode == ApprovalIntegrationMode.CommitOnly)
            {
                using var retentionScope = _scopeFactory.CreateScope();
                await RegisterRetainedBranchAsync(
                    state,
                    checkpoint,
                    retentionScope.ServiceProvider,
                    cancellationToken);
            }

            await CompleteApprovalAsync(state, cancellationToken);
            return;
        }

        using var sourceMutationScope = _scopeFactory.CreateScope();
        var projectLocks = sourceMutationScope.ServiceProvider.GetRequiredService<IProjectLockProvider>();
        await using var projectLock = await projectLocks.AcquireAsync(
            new ProjectLockRequest(checkpoint.RepositoryRoot, checkpoint.SourceLockIdentity),
            cancellationToken);
        using var sourceLeaseCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            projectLock.LeaseLostToken);
        cancellationToken = sourceLeaseCancellation.Token;
        ApprovalGitJournalState? approvalGitJournal = null;
        try
        {
            await projectLock.EnsureActiveAsync(cancellationToken);

            if (checkpoint.IntegrationMode == ApprovalIntegrationMode.CommitOnly)
            {
                var workspaces = sourceMutationScope.ServiceProvider.GetRequiredService<IWorkspaceManager>();
                try
                {
                    await projectLock.EnsureActiveAsync(cancellationToken);
                    await ArchiveApprovalWorkspaceAsync(state, checkpoint, workspaces, cancellationToken);
                    await projectLock.EnsureActiveAsync(cancellationToken);
                    await RegisterRetainedBranchAsync(
                        state,
                        checkpoint,
                        sourceMutationScope.ServiceProvider,
                        cancellationToken);
                }
                catch (WorkspaceCheckpointConcurrencyException)
                {
                    throw new AgentJobLeaseLostException(
                        state.Job.JobId,
                        state.Lease?.FencingToken ?? 0);
                }
                catch (WorkspaceIntegrityException exception)
                {
                    throw ManualDecisionFailure(
                        "CommitOnly 工作区身份或 marker 校验失败，需要人工核对；待审批分支未被自动删除。",
                        exception);
                }
                catch (WorkspaceCheckpointException exception)
                {
                    throw ManualDecisionFailure(
                        "CommitOnly workspace checkpoint 状态不一致，需要人工核对；待审批分支未被自动删除。",
                        exception);
                }
                catch (NotSupportedException exception)
                {
                    throw ManualDecisionFailure(
                        "当前 workspace manager 无法在保留待审批分支的前提下释放 worktree。",
                        exception);
                }
                catch (ProjectLockLeaseLostException)
                {
                    throw;
                }
                catch (ApprovalDecisionException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw RecoveryDecisionFailure(
                        "释放 CommitOnly worktree 时发生可恢复错误，将由恢复 Worker 重试；待审批分支不会被主动删除。",
                        exception);
                }

                lock (state.SyncRoot)
                {
                    checkpoint.DecisionPhase = ApprovalDecisionPhase.WorkspaceArchived;
                    state.Job.CurrentMessage = "隔离 worktree 已释放，待审批 Commit 与临时分支已保留供用户集成。";
                }
                await AppendProgressAsync(state, new AgentRunProgress
                {
                    RunId = state.Job.Result?.RunId,
                    Status = AgentRunStatus.Integrating,
                    EventType = "approval.workspace-archived",
                    Message = state.Job.CurrentMessage,
                    Approved = true
                }, cancellationToken);

                await CompleteApprovalAsync(state, cancellationToken);
                return;
            }

            var git = sourceMutationScope.ServiceProvider.GetRequiredService<IGitTool>();
            var safety = await git.ValidateRepositorySafetyAsync(checkpoint.RepositoryRoot, cancellationToken);
            if (!safety.IsSuccess)
                throw SafeDecisionFailure("审批集成已拒绝：Git 仓库未通过 checkout 安全检查：" + safety.StandardError);

            ApprovalCandidateEvidence? candidateEvidence = null;
            if (checkpoint.DecisionJournalVersion >= ApprovalGitEvidence.DecisionVersion)
            {
                var fingerprintProvider = sourceMutationScope.ServiceProvider
                    .GetRequiredService<ISourceIntegrationFingerprintProvider>();
                candidateEvidence = await ValidateCandidateCommitEvidenceAsync(
                    state,
                    checkpoint,
                    git,
                    fingerprintProvider,
                    cancellationToken);
                approvalGitJournal = await PrepareApprovalGitJournalAsync(
                    state,
                    checkpoint,
                    cancellationToken);
            }

            if (checkpoint.DecisionPhase == ApprovalDecisionPhase.Prepared)
            {
                var currentHead = await git.GetHeadShaAsync(checkpoint.RepositoryRoot, cancellationToken)
                    ?? throw SafeDecisionFailure("审批集成已拒绝：无法读取原始仓库 HEAD。");
                if (string.Equals(currentHead, checkpoint.BaseHeadSha, StringComparison.OrdinalIgnoreCase))
                {
                    var status = await git.StatusAsync(checkpoint.RepositoryRoot, cancellationToken);
                    if (!status.IsSuccess)
                    {
                        throw state.FreshDecisionIntent
                            ? SafeDecisionFailure("审批集成已拒绝：无法读取原始工作区状态：" + status.StandardError)
                            : RecoveryDecisionFailure("审批恢复暂时无法读取原始工作区状态，已保留持久化意图并等待重试。" + status.StandardError);
                    }
                    if (!string.Equals(status.StandardOutput, checkpoint.SourceStatus, StringComparison.Ordinal))
                    {
                        throw state.FreshDecisionIntent
                            ? SafeDecisionFailure("审批已过期：原始工作区状态在运行后发生变化。")
                            : ManualDecisionFailure("审批恢复发现原始仓库仍位于基线 HEAD，但工作区状态已变化；可能存在未完成的 cherry-pick 或冲突，拒绝自动清除审批意图。");
                    }
                    if (approvalGitJournal?.Handle.Status is
                        ActionOperationStatus.Observed or ActionOperationStatus.Verified)
                    {
                        throw ManualDecisionFailure(
                            "Approval ActionOperation 已观察到集成结果，但仓库回到了冻结基线；拒绝重新执行 cherry-pick。");
                    }
                    if (approvalGitJournal?.Handle.Status == ActionOperationStatus.Dispatched)
                    {
                        throw ManualDecisionFailure(
                            "Approval Git 已持久化为 Dispatched，但仓库仍位于冻结基线；旧 Git process outcome 无法证明，禁止自动重试 cherry-pick。",
                            new ActionJournalUnknownDispatchException(
                                "Approval Git dispatch has no authoritative terminal process receipt."));
                    }

                    if (approvalGitJournal is not null)
                    {
                        approvalGitJournal = await EnsureApprovalGitDispatchedAsync(
                            state,
                            approvalGitJournal,
                            cancellationToken);
                    }
                    state.FreshDecisionIntent = false;
                    await projectLock.EnsureActiveAsync(cancellationToken);
                    CommandResult cherryPick;
                    try
                    {
                        cherryPick = await git.CherryPickAsync(
                            checkpoint.RepositoryRoot,
                            checkpoint.CommitSha,
                            cancellationToken);
                    }
                    catch (CommandProcessOutcomeIndeterminateException exception)
                    {
                        throw ManualDecisionFailure(
                            "Host Git process outcome is indeterminate; automatic abort or retry is forbidden.",
                            exception);
                    }
                    if (!cherryPick.IsSuccess)
                    {
                        await projectLock.EnsureActiveAsync(CancellationToken.None);
                        var abort = await git.AbortCherryPickAsync(checkpoint.RepositoryRoot, CancellationToken.None);
                        if (!abort.IsSuccess)
                            throw ManualDecisionFailure("受控 cherry-pick 失败且无法确认 abort 完成，需要人工核对仓库状态：" + cherryPick.StandardError);
                        throw SafeDecisionFailure("受控 cherry-pick 失败，已成功中止，可修复冲突后重试：" + cherryPick.StandardError);
                    }
                    currentHead = await git.GetHeadShaAsync(checkpoint.RepositoryRoot, cancellationToken)
                        ?? throw RecoveryDecisionFailure("cherry-pick 已执行，但暂时无法读取新的 HEAD，将由恢复 Worker 重新确认。");
                }
                else
                {
                    if (state.FreshDecisionIntent)
                        throw SafeDecisionFailure($"审批已过期：原始仓库 HEAD 已从 {checkpoint.BaseHeadSha} 变化为 {currentHead}，尚未执行集成副作用。");

                    if (candidateEvidence is not null)
                    {
                        await VerifyIntegrationCommitV2Async(
                            checkpoint,
                            currentHead,
                            candidateEvidence.SourceMessage,
                            git,
                            cancellationToken);
                    }
                    else
                    {
                        var currentTree = await git.GetTreeShaAsync(checkpoint.RepositoryRoot, currentHead, cancellationToken);
                        var targetTree = await git.GetTreeShaAsync(checkpoint.RepositoryRoot, checkpoint.CommitSha, cancellationToken);
                        if (currentTree is null || targetTree is null ||
                            !string.Equals(currentTree, targetTree, StringComparison.OrdinalIgnoreCase))
                            throw ManualDecisionFailure($"审批恢复发现原始仓库 HEAD 已从 {checkpoint.BaseHeadSha} 变化为 {currentHead}，且无法证明目标提交已集成。");
                    }
                }

                ApprovalIntegrationEvidence? integrationEvidence = null;
                if (candidateEvidence is not null)
                {
                    integrationEvidence = await VerifyIntegrationCommitV2Async(
                        checkpoint,
                        currentHead,
                        candidateEvidence.SourceMessage,
                        git,
                        cancellationToken);
                }
                else
                {
                    var integratedTree = await git.GetTreeShaAsync(checkpoint.RepositoryRoot, currentHead, cancellationToken);
                    var expectedTree = await git.GetTreeShaAsync(checkpoint.RepositoryRoot, checkpoint.CommitSha, cancellationToken);
                    if (integratedTree is null || expectedTree is null ||
                        !string.Equals(integratedTree, expectedTree, StringComparison.OrdinalIgnoreCase))
                        throw ManualDecisionFailure("cherry-pick 后的仓库树与待审批提交不一致，拒绝自动完成审批。");
                }

                if (approvalGitJournal is not null && integrationEvidence is not null)
                {
                    approvalGitJournal = await EnsureApprovalGitDispatchedAsync(
                        state,
                        approvalGitJournal,
                        cancellationToken);
                    approvalGitJournal = await ObserveAndVerifyApprovalGitAsync(
                        state,
                        checkpoint,
                        approvalGitJournal,
                        currentHead,
                        integrationEvidence,
                        cancellationToken);
                }

                lock (state.SyncRoot)
                {
                    checkpoint.IntegrationHeadSha = currentHead.ToLowerInvariant();
                    if (integrationEvidence is not null)
                    {
                        checkpoint.IntegrationCommitEvidenceVersion = ApprovalGitEvidence.IntegrationVersion;
                        checkpoint.IntegrationCommitParentSha = integrationEvidence.ParentSha;
                        checkpoint.IntegrationCommitTreeSha = integrationEvidence.TreeSha;
                        checkpoint.IntegrationCommitMessageHash = integrationEvidence.MessageHash;
                        checkpoint.IntegrationCommitIdentityHash = integrationEvidence.IdentityHash;
                    }
                    checkpoint.DecisionPhase = ApprovalDecisionPhase.RepositoryIntegrated;
                    state.Job.CurrentMessage = $"目标提交已集成到 {currentHead}，正在清理隔离工作区。";
                }
                try
                {
                    await AppendProgressAsync(state, new AgentRunProgress
                    {
                        RunId = state.Job.Result?.RunId,
                        Status = AgentRunStatus.Integrating,
                        EventType = "approval.repository-integrated",
                        Message = state.Job.CurrentMessage,
                        Approved = true
                    }, cancellationToken);
                }
                catch (AgentJobLeaseLostException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (
                    approvalGitJournal?.Handle.Status == ActionOperationStatus.Verified)
                {
                    throw RecoveryDecisionFailure(
                        "审批 Git ActionOperation 已验证，但 RepositoryIntegrated Job checkpoint 暂时无法持久化；将由恢复 Worker 对账，禁止盲目重复 cherry-pick。",
                        exception);
                }
            }

            if (checkpoint.DecisionPhase == ApprovalDecisionPhase.RepositoryIntegrated)
            {
                var currentHead = await git.GetHeadShaAsync(checkpoint.RepositoryRoot, cancellationToken)
                    ?? throw RecoveryDecisionFailure("目标提交已记录，但暂时无法读取仓库 HEAD，将由恢复 Worker 重试。");
                if (candidateEvidence is not null)
                {
                    var frozenIntegrationEvidence = await ValidateFrozenIntegrationEvidenceAsync(
                        checkpoint,
                        candidateEvidence.SourceMessage,
                        git,
                        cancellationToken);
                    if (approvalGitJournal is not null)
                    {
                        approvalGitJournal = await EnsureApprovalGitDispatchedAsync(
                            state,
                            approvalGitJournal,
                            cancellationToken);
                        approvalGitJournal = await ObserveAndVerifyApprovalGitAsync(
                            state,
                            checkpoint,
                            approvalGitJournal,
                            checkpoint.IntegrationHeadSha!,
                            frozenIntegrationEvidence,
                            cancellationToken);
                    }
                }
                if (!string.Equals(currentHead, checkpoint.IntegrationHeadSha, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(checkpoint.IntegrationHeadSha) ||
                        !await git.IsAncestorAsync(checkpoint.RepositoryRoot, checkpoint.IntegrationHeadSha, currentHead, cancellationToken))
                        throw ManualDecisionFailure("目标提交集成后仓库历史发生非快进变化，需要人工核对后再清理工作区。");
                }

                var workspaces = sourceMutationScope.ServiceProvider.GetRequiredService<IWorkspaceManager>();
                try
                {
                    await projectLock.EnsureActiveAsync(cancellationToken);
                    await DeleteApprovalWorkspaceAsync(state, checkpoint, workspaces, cancellationToken);
                }
                catch (WorkspaceCheckpointConcurrencyException)
                {
                    throw new AgentJobLeaseLostException(
                        state.Job.JobId,
                        state.Lease?.FencingToken ?? 0);
                }
                catch (WorkspaceIntegrityException exception)
                {
                    throw ManualDecisionFailure(
                        "目标提交已集成，但隔离工作区身份或 marker 校验失败，需要人工核对后再清理。",
                        exception);
                }
                catch (WorkspaceCheckpointException exception)
                {
                    throw ManualDecisionFailure(
                        "目标提交已集成，但持久化 workspace checkpoint 状态不一致，需要人工核对后再清理。",
                        exception);
                }
                catch (ProjectLockLeaseLostException)
                {
                    throw;
                }
                catch (ApprovalDecisionException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw RecoveryDecisionFailure("目标提交已集成，但隔离工作区清理失败，将由恢复 Worker 重试。", exception);
                }

                lock (state.SyncRoot)
                {
                    checkpoint.DecisionPhase = ApprovalDecisionPhase.WorkspaceCleaned;
                    state.Job.CurrentMessage = "目标提交已集成，隔离工作区已清理。";
                }
                await AppendProgressAsync(state, new AgentRunProgress
                {
                    RunId = state.Job.Result?.RunId,
                    Status = AgentRunStatus.Integrating,
                    EventType = "approval.workspace-cleaned",
                    Message = state.Job.CurrentMessage,
                    Approved = true
                }, cancellationToken);
            }

            await CompleteApprovalAsync(state, cancellationToken);
        }
        catch (ApprovalDecisionException exception) when (
            exception.Disposition == ApprovalFailureDisposition.ManualRecovery)
        {
            await TryMarkApprovalGitManualRecoveryAsync(
                state,
                approvalGitJournal,
                ContainsException<CommandProcessOutcomeIndeterminateException>(exception)
                    ? "approval-git-process-outcome-indeterminate"
                    : ContainsException<ActionJournalUnknownDispatchException>(exception)
                        ? "approval-git-dispatch-outcome-unknown"
                        : ContainsException<ActionJournalDeadlineExceededException>(exception)
                            ? "approval-git-deadline-exceeded"
                            : "approval-git-evidence-conflict");
            throw;
        }
        catch (OperationCanceledException exception) when (projectLock.LeaseLostToken.IsCancellationRequested)
        {
            throw new ProjectLockLeaseLostException(
                "The source mutation lease was lost while executing a durable approval decision.",
                exception);
        }
    }
    private async Task CompleteApprovalAsync(ManagedJob state, CancellationToken cancellationToken)
    {
        DateTimeOffset decidedAt;
        string completionMessage;
        lock (state.SyncRoot)
        {
            var checkpoint = GetApprovalCheckpoint(state.Job);
            ValidateApprovalDecisionPhase(checkpoint);
            if (!ApprovalSideEffectsCompleted(checkpoint))
            {
                throw ManualDecisionFailure(
                    $"审批操作缺少已持久化的最终副作用阶段：IntegrationMode={checkpoint.IntegrationMode}, DecisionPhase={FormatDecisionPhase(checkpoint.DecisionPhase)}；拒绝自动完成决定。");
            }

            decidedAt = DateTimeOffset.UtcNow;
            completionMessage = checkpoint.IntegrationMode == ApprovalIntegrationMode.CherryPick
                ? "任务已批准并完成可恢复的受控 cherry-pick。"
                : "任务已批准；Commit 保留供用户集成。";
        }
        var terminalRun = await TransitionSettledCurrentRunAttemptAsync(
            state,
            RunAttemptStatus.Succeeded,
            cancellationToken);
        lock (state.SyncRoot)
        {
            var checkpoint = GetApprovalCheckpoint(state.Job);
            checkpoint.Decision = "approved";
            checkpoint.DecidedAt = decidedAt;
            state.Job.Result!.Status = AgentRunStatus.Succeeded;
            state.Job.Result.FailureReason = null;
            state.Job.Result.FailureCode = null;
            state.Job.Result.RetryAfterSeconds = null;
            state.Job.Result.CompletedAt = decidedAt;
            state.Job.Status = AgentJobStatus.Succeeded;
            state.Job.RunStatus = AgentRunStatus.Succeeded;
            state.Job.WaitState = null;
            state.Job.CompletedAt = decidedAt;
            state.Job.FailureReason = null;
            state.Job.FailureCode = null;
            state.Job.RetryAfterSeconds = null;
            state.Job.CurrentMessage = completionMessage;
        }
        var progress = new AgentRunProgress
        {
            RunId = state.Job.Result?.RunId,
            Status = AgentRunStatus.Succeeded,
            EventType = "approval.approved",
            Message = state.Job.CurrentMessage,
            Approved = true
        };
        if (terminalRun is null)
            await AppendProgressAsync(state, progress, cancellationToken);
        else
            await AppendTerminalProgressAsync(
                state,
                ResolveCurrentRunExecutionContext(state, executionContext: null),
                terminalRun.Status,
                progress,
                cancellationToken);
    }

    private async Task ProcessRejectionAsync(ManagedJob state, CancellationToken cancellationToken)
    {
        ApprovalCheckpoint checkpoint;
        lock (state.SyncRoot) checkpoint = GetApprovalCheckpoint(state.Job);
        ValidateRejectionDecisionPhase(checkpoint);

        if (checkpoint.DecisionPhase == ApprovalDecisionPhase.WorkspaceCleaned)
        {
            await CompleteRejectionAsync(state, cancellationToken);
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var projectLocks = scope.ServiceProvider.GetRequiredService<IProjectLockProvider>();
        await using var projectLock = await projectLocks.AcquireAsync(
            new ProjectLockRequest(checkpoint.RepositoryRoot, checkpoint.SourceLockIdentity),
            cancellationToken);
        using var sourceLeaseCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            projectLock.LeaseLostToken);
        cancellationToken = sourceLeaseCancellation.Token;
        try
        {
            await projectLock.EnsureActiveAsync(cancellationToken);
            var workspaces = scope.ServiceProvider.GetRequiredService<IWorkspaceManager>();
            try
            {
                await projectLock.EnsureActiveAsync(cancellationToken);
                await DeleteApprovalWorkspaceAsync(state, checkpoint, workspaces, cancellationToken);
            }
            catch (WorkspaceCheckpointConcurrencyException)
            {
                throw new AgentJobLeaseLostException(
                    state.Job.JobId,
                    state.Lease?.FencingToken ?? 0);
            }
            catch (WorkspaceIntegrityException exception)
            {
                throw ManualDecisionFailure(
                    "隔离工作区身份或 marker 校验失败，拒绝操作需要人工恢复。",
                    exception);
            }
            catch (WorkspaceCheckpointException exception)
            {
                throw ManualDecisionFailure(
                    "持久化 workspace checkpoint 状态不一致，拒绝操作需要人工恢复。",
                    exception);
            }
            catch (ProjectLockLeaseLostException)
            {
                throw;
            }
            catch (ApprovalDecisionException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw RecoveryDecisionFailure("隔离工作区清理失败，已保留拒绝意图并交由恢复 Worker 重试。", exception);
            }

            lock (state.SyncRoot)
            {
                checkpoint.DecisionPhase = ApprovalDecisionPhase.WorkspaceCleaned;
                state.Job.CurrentMessage = "拒绝操作已清理隔离工作区，正在持久化最终决定。";
            }
            await AppendProgressAsync(state, new AgentRunProgress
            {
                RunId = state.Job.Result?.RunId,
                Status = AgentRunStatus.Integrating,
                EventType = "approval.rejection-workspace-cleaned",
                Message = state.Job.CurrentMessage,
                Approved = false
            }, cancellationToken);
        }
        catch (OperationCanceledException exception) when (projectLock.LeaseLostToken.IsCancellationRequested)
        {
            throw new ProjectLockLeaseLostException(
                "The source mutation lease was lost while executing a durable rejection decision.",
                exception);
        }

        await CompleteRejectionAsync(state, cancellationToken);
    }

    private async Task CompleteRejectionAsync(ManagedJob state, CancellationToken cancellationToken)
    {
        DateTimeOffset decidedAt;
        lock (state.SyncRoot)
        {
            var checkpoint = GetApprovalCheckpoint(state.Job);
            if (checkpoint.DecisionPhase != ApprovalDecisionPhase.WorkspaceCleaned)
                throw ManualDecisionFailure("拒绝操作缺少已持久化的 WorkspaceCleaned 阶段，拒绝自动完成决定。");

            decidedAt = DateTimeOffset.UtcNow;
        }
        var terminalRun = await TransitionSettledCurrentRunAttemptAsync(
            state,
            RunAttemptStatus.Cancelled,
            cancellationToken);
        lock (state.SyncRoot)
        {
            var checkpoint = GetApprovalCheckpoint(state.Job);
            checkpoint.Decision = "rejected";
            checkpoint.DecidedAt = decidedAt;
            state.Job.Result!.Status = AgentRunStatus.Cancelled;
            state.Job.Result.FailureReason = "用户拒绝了待审批变更。";
            state.Job.Result.FailureCode = null;
            state.Job.Result.RetryAfterSeconds = null;
            state.Job.Result.CompletedAt = decidedAt;
            state.Job.Status = AgentJobStatus.Cancelled;
            state.Job.RunStatus = AgentRunStatus.Cancelled;
            state.Job.WaitState = null;
            state.Job.CompletedAt = decidedAt;
            state.Job.FailureReason = state.Job.Result.FailureReason;
            state.Job.FailureCode = null;
            state.Job.RetryAfterSeconds = null;
            state.Job.CurrentMessage = state.Job.FailureReason;
        }
        var progress = new AgentRunProgress
        {
            RunId = state.Job.Result?.RunId,
            Status = AgentRunStatus.Cancelled,
            EventType = "approval.rejected",
            Message = state.Job.CurrentMessage,
            Approved = false
        };
        if (terminalRun is null)
            await AppendProgressAsync(state, progress, cancellationToken);
        else
            await AppendTerminalProgressAsync(
                state,
                ResolveCurrentRunExecutionContext(state, executionContext: null),
                terminalRun.Status,
                progress,
                cancellationToken);
    }
    private async Task HandleDecisionFailureAsync(
        ManagedJob state,
        ApprovalDecisionException exception,
        CancellationToken cancellationToken)
    {
        AgentRunExecutionContext? terminalExecutionContext = null;
        RunAttemptHandle? terminalRun = null;
        if (exception.Disposition == ApprovalFailureDisposition.ManualRecovery &&
            _usesDurableRunIdentity &&
            state.Job.Attempt > 0)
        {
            terminalExecutionContext = ResolveCurrentRunExecutionContext(state, executionContext: null);
            await BeginCurrentRunAttemptFinalizationAsync(
                state,
                terminalExecutionContext,
                RunAttemptStatus.ManualRecovery,
                cancellationToken);
            terminalRun = await ResumeCurrentRunFinalizationAsync(
                state,
                terminalExecutionContext,
                RunAttemptStatus.ManualRecovery,
                cancellationToken);
            if (terminalRun is null) return;
        }

        lock (state.SyncRoot)
        {
            var checkpoint = GetApprovalCheckpoint(state.Job);
            switch (exception.Disposition)
            {
                case ApprovalFailureDisposition.SafeToRetry:
                    if (checkpoint.DecisionRetryGeneration == int.MaxValue)
                    {
                        throw new InvalidOperationException(
                            "Approval decision retry generation is exhausted and requires manual recovery.");
                    }
                    checkpoint.DecisionRetryGeneration++;
                    checkpoint.DecisionOperationId = null;
                    checkpoint.DecisionStartedAt = null;
                    checkpoint.DecisionExecutionStartedAt = null;
                    checkpoint.DecisionPhase = null;
                    if (checkpoint.RetainedBranchContractVersion != 2)
                    {
                        checkpoint.RetainedBranchContractVersion = null;
                        checkpoint.RetainedBranchRetentionId = null;
                        checkpoint.RetainedBranchCreatedAt = null;
                        checkpoint.RetainedBranchExpiresAt = null;
                    }
                    checkpoint.IntegrationHeadSha = null;
                    checkpoint.IntegrationCommitEvidenceVersion = null;
                    checkpoint.IntegrationCommitParentSha = null;
                    checkpoint.IntegrationCommitTreeSha = null;
                    checkpoint.IntegrationCommitMessageHash = null;
                    checkpoint.IntegrationCommitIdentityHash = null;
                    state.Job.Status = AgentJobStatus.AwaitingApproval;
                    state.Job.RunStatus = AgentRunStatus.AwaitingApproval;
                    state.Job.WaitState = new AgentJobWaitState { Kind = AgentJobWaitKind.SourceIntegration };
                    state.Job.FailureReason = null;
                    state.Job.FailureCode = null;
                    state.Job.RetryAfterSeconds = null;
                    state.Job.CurrentMessage = exception.Message;
                    break;
                case ApprovalFailureDisposition.RetryRecovery:
                    state.Job.WaitState = null;
                    state.Job.RunStatus = AgentRunStatus.Integrating;
                    state.Job.CurrentMessage = exception.Message;
                    break;
                default:
                    checkpoint.Decision = "recovery-required";
                    checkpoint.DecidedAt = DateTimeOffset.UtcNow;
                    state.Job.Status = AgentJobStatus.Failed;
                    state.Job.RunStatus = AgentRunStatus.Failed;
                    state.Job.WaitState = null;
                    state.Job.CompletedAt = checkpoint.DecidedAt;
                    state.Job.FailureReason = exception.Message;
                    state.Job.FailureCode = null;
                    state.Job.RetryAfterSeconds = null;
                    state.Job.CurrentMessage = exception.Message;
                    if (state.Job.Result is not null)
                    {
                        state.Job.Result.Status = AgentRunStatus.Failed;
                        state.Job.Result.FailureReason = exception.Message;
                        state.Job.Result.FailureCode = null;
                        state.Job.Result.RetryAfterSeconds = null;
                        state.Job.Result.CompletedAt = checkpoint.DecidedAt;
                    }
                    break;
            }
            AppendProgressInMemory(state, new AgentRunProgress
            {
                RunId = state.Job.Result?.RunId,
                Status = state.Job.RunStatus,
                EventType = exception.Disposition switch
                {
                    ApprovalFailureDisposition.SafeToRetry => "approval.retryable-failure",
                    ApprovalFailureDisposition.RetryRecovery => "approval.recovery-scheduled",
                    _ => ApprovalManualRecoveryEventType
                },
                Message = state.Job.CurrentMessage
            });
        }
        if (terminalRun is null || terminalExecutionContext is null)
        {
            await PersistAsync(
                state,
                cancellationToken,
                forceReleaseLease: exception.Disposition != ApprovalFailureDisposition.ManualRecovery || state.Job.Status == AgentJobStatus.Failed);
        }
        else
        {
            await PersistTerminalSnapshotAsync(
                state,
                terminalExecutionContext,
                terminalRun.Status,
                cancellationToken,
                forceReleaseLease: true);
        }
    }

    private async Task<ApprovalGitJournalState?> PrepareApprovalGitJournalAsync(
        ManagedJob state,
        ApprovalCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        if (!_usesDurableRunIdentity) return null;
        var jobLease = state.Lease
            ?? throw new AgentJobLeaseLostException(state.Job.JobId, 0);
        if (checkpoint.DecisionOperationId is not { } decisionOperationId ||
            decisionOperationId == Guid.Empty ||
            checkpoint.WorkspaceRunAttemptId is not { } runAttemptId ||
            runAttemptId == Guid.Empty ||
            string.IsNullOrWhiteSpace(checkpoint.SourceLockIdentity))
        {
            throw ManualDecisionFailure(
                "审批 Git ActionOperation 缺少 decision、RunAttempt 或 source identity。");
        }

        ApprovalGitPreparedOperation prepared;
        try
        {
            prepared = ApprovalGitOperationContract.Create(new ApprovalGitOperationInput(
                state.Job.JobId,
                state.Job.Attempt,
                runAttemptId,
                decisionOperationId,
                checkpoint.SourceLockIdentity,
                checkpoint.BaseHeadSha,
                checkpoint.CommitSha,
                checkpoint.CandidateCommitParentSha!,
                checkpoint.CandidateCommitTreeSha!,
                checkpoint.CandidateCommitMessageHash!,
                checkpoint.CandidateCommitPatchSetHash!,
                checkpoint.CandidateCommitPostTreeHash!,
                checkpoint.CandidateCommitAffectedPathsHash!));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw ManualDecisionFailure(
                "无法构造稳定的审批 Git ActionOperation identity。",
                exception);
        }

        var lease = new ActionJournalLease(
            state.Job.JobId,
            jobLease.LeaseOwner,
            jobLease.FencingToken,
            WorkerProtocolVersion,
            OrchestratorProtocolVersion);
        try
        {
            await _actionJournalRepository!.PrepareNodeExecutionAsync(
                lease,
                prepared.NodeDefinition,
                cancellationToken);
            var handle = await _actionJournalRepository.PrepareActionOperationAsync(
                lease,
                prepared.OperationDefinition,
                cancellationToken);
            return new ApprovalGitJournalState(lease, prepared, handle);
        }
        catch (ActionJournalLeaseRejectedException exception)
        {
            var leaseLost = new AgentJobLeaseLostException(state.Job.JobId, jobLease.FencingToken);
            leaseLost.Data["ActionJournalError"] = exception.Message;
            throw leaseLost;
        }
        catch (Exception exception) when (RequiresApprovalJournalManualRecovery(exception))
        {
            throw ManualDecisionFailure(
                "审批 Git ActionOperation 与持久化 journal 合同冲突。",
                exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw RecoveryDecisionFailure(
                "暂时无法准备审批 Git ActionOperation，将由恢复 Worker 重试。",
                exception);
        }
    }

    private async Task<ApprovalGitJournalState> EnsureApprovalGitDispatchedAsync(
        ManagedJob state,
        ApprovalGitJournalState journal,
        CancellationToken cancellationToken)
    {
        if (journal.Handle.Status is
            ActionOperationStatus.Dispatched or
            ActionOperationStatus.Observed or
            ActionOperationStatus.Verified)
            return journal;
        if (journal.Handle.Status is ActionOperationStatus.Failed or ActionOperationStatus.ManualRecovery)
            throw ManualDecisionFailure(
                $"审批 Git ActionOperation 已处于 {journal.Handle.Status}，禁止继续执行 Git 副作用。");

        try
        {
            var handle = await _actionJournalRepository!.TransitionActionOperationAsync(
                journal.Lease,
                journal.Operation.Identity.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Dispatched,
                    ExternalIdentity = journal.Operation.ExternalIdentity,
                    PublicSummary = "Approval cherry-pick dispatch authorized."
                },
                cancellationToken);
            return journal with { Handle = handle };
        }
        catch (ActionJournalLeaseRejectedException exception)
        {
            var leaseLost = new AgentJobLeaseLostException(
                state.Job.JobId,
                state.Lease?.FencingToken ?? journal.Lease.FencingToken);
            leaseLost.Data["ActionJournalError"] = exception.Message;
            throw leaseLost;
        }
        catch (ActionJournalDeadlineExceededException exception)
        {
            throw ManualDecisionFailure(
                "审批 Git ActionOperation 的 durable run-attempt deadline 已经过期，禁止启动 cherry-pick。",
                exception);
        }
        catch (Exception exception) when (RequiresApprovalJournalManualRecovery(exception))
        {
            throw ManualDecisionFailure(
                "审批 Git ActionOperation dispatch identity 与持久化 journal 冲突。",
                exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw RecoveryDecisionFailure(
                "暂时无法持久化审批 Git dispatch authorization，将由恢复 Worker 重试。",
                exception);
        }
    }

    private async Task<ApprovalGitJournalState> ObserveAndVerifyApprovalGitAsync(
        ManagedJob state,
        ApprovalCheckpoint checkpoint,
        ApprovalGitJournalState journal,
        string integrationHeadSha,
        ApprovalIntegrationEvidence evidence,
        CancellationToken cancellationToken)
    {
        if (checkpoint.DecisionOperationId is not { } decisionOperationId)
            throw ManualDecisionFailure("审批 Git observation 缺少 DecisionOperationId。");

        ApprovalGitReceiptHashes hashes;
        try
        {
            hashes = ApprovalGitOperationContract.CreateReceiptHashes(
                journal.Operation,
                new ApprovalGitIntegrationReceipt(
                    decisionOperationId,
                    journal.Operation.Identity.OperationId,
                    checkpoint.CommitSha,
                    integrationHeadSha,
                    evidence.ParentSha,
                    evidence.TreeSha,
                    evidence.MessageHash,
                    evidence.IdentityHash));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw ManualDecisionFailure(
                "审批 Git integration evidence 无法编码为稳定 observation receipt。",
                exception);
        }

        try
        {
            var current = journal;
            if (current.Handle.Status == ActionOperationStatus.Dispatched)
            {
                var observed = await _actionJournalRepository!.TransitionActionOperationAsync(
                    current.Lease,
                    current.Operation.Identity.OperationId,
                    new ActionOperationTransition
                    {
                        TargetStatus = ActionOperationStatus.Observed,
                        OutputHash = hashes.OutputHash,
                        OutputRef = $"git://commit/{integrationHeadSha.ToLowerInvariant()}",
                        PublicSummary = "Approval cherry-pick result observed."
                    },
                    cancellationToken);
                current = current with { Handle = observed };
            }
            else if (current.Handle.Status == ActionOperationStatus.Observed)
            {
                var observed = await _actionJournalRepository!.TransitionActionOperationAsync(
                    current.Lease,
                    current.Operation.Identity.OperationId,
                    new ActionOperationTransition
                    {
                        TargetStatus = ActionOperationStatus.Observed,
                        OutputHash = hashes.OutputHash,
                        OutputRef = $"git://commit/{integrationHeadSha.ToLowerInvariant()}"
                    },
                    cancellationToken);
                current = current with { Handle = observed };
            }
            else if (current.Handle.Status != ActionOperationStatus.Verified)
            {
                throw new ActionJournalTransitionException(
                    $"Approval Git operation cannot record an observation from {current.Handle.Status}.");
            }

            var verified = await _actionJournalRepository!.TransitionActionOperationAsync(
                current.Lease,
                current.Operation.Identity.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Verified,
                    VerificationHash = hashes.VerificationHash,
                    VerificationRef = $"contract://{ApprovalGitOperationContract.VerificationContractVersion}",
                    PublicSummary = current.Handle.Status == ActionOperationStatus.Verified
                        ? null
                        : "Approval cherry-pick evidence verified."
                },
                cancellationToken);
            current = current with { Handle = verified };

            var persisted = await _actionJournalRepository.GetVerifiedOutputAsync(
                current.Operation.Identity.OperationId,
                cancellationToken);
            if (persisted is null ||
                !string.Equals(persisted.OutputHash, hashes.OutputHash, StringComparison.Ordinal) ||
                !string.Equals(persisted.VerificationHash, hashes.VerificationHash, StringComparison.Ordinal))
            {
                throw new ActionJournalIntegrityException(
                    "Verified approval Git ActionOperation does not match the observable integration receipt.");
            }
            return current;
        }
        catch (ActionJournalLeaseRejectedException exception)
        {
            var leaseLost = new AgentJobLeaseLostException(
                state.Job.JobId,
                state.Lease?.FencingToken ?? journal.Lease.FencingToken);
            leaseLost.Data["ActionJournalError"] = exception.Message;
            throw leaseLost;
        }
        catch (Exception exception) when (RequiresApprovalJournalManualRecovery(exception))
        {
            throw ManualDecisionFailure(
                "审批 Git observation/verification 与持久化 ActionOperation receipt 冲突。",
                exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw RecoveryDecisionFailure(
                "暂时无法持久化审批 Git observation/verification，将由恢复 Worker 重试。",
                exception);
        }
    }

    private async Task TryMarkApprovalGitManualRecoveryAsync(
        ManagedJob state,
        ApprovalGitJournalState? journal,
        string errorCode)
    {
        if (journal is null ||
            journal.Handle.Status is ActionOperationStatus.Failed or ActionOperationStatus.ManualRecovery)
            return;
        try
        {
            await _actionJournalRepository!.TransitionActionOperationAsync(
                journal.Lease,
                journal.Operation.Identity.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.ManualRecovery,
                    FailureClass = "approval-git",
                    RetryDisposition = "operator-required",
                    ErrorCode = errorCode,
                    PublicSummary = "Approval Git evidence requires operator recovery."
                },
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Unable to mark approval Git ActionOperation {OperationId} as ManualRecovery for job {JobId}",
                journal.Operation.Identity.OperationId,
                state.Job.JobId);
        }
    }

    private static bool ContainsException<TException>(Exception exception)
        where TException : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is TException) return true;
        }
        return false;
    }

    private static bool RequiresApprovalJournalManualRecovery(Exception exception) =>
        exception is ActionJournalDeadlineExceededException or
            ActionJournalDeterminismException or
            ActionJournalIntegrityException or
            ActionJournalTransitionException or
            ActionJournalVersionIncompatibilityException or
            ActionJournalUnknownDispatchException;

    private static bool HasCompleteCandidateEvidence(ApprovalCheckpoint checkpoint) =>
        checkpoint.CandidateCommitEvidenceVersion == ApprovalGitEvidence.CandidateVersion &&
        ApprovalGitEvidence.IsFullObjectId(checkpoint.BaseHeadSha) &&
        ApprovalGitEvidence.IsFullObjectId(checkpoint.CommitSha) &&
        ApprovalGitEvidence.IsFullObjectId(checkpoint.CandidateCommitParentSha) &&
        ApprovalGitEvidence.IsFullObjectId(checkpoint.CandidateCommitTreeSha) &&
        ApprovalGitEvidence.IsSha256(checkpoint.CandidateCommitMessageHash) &&
        ApprovalGitEvidence.IsSha256(checkpoint.CandidateCommitPatchSetHash) &&
        ApprovalGitEvidence.IsSha256(checkpoint.CandidateCommitPostTreeHash) &&
        ApprovalGitEvidence.IsSha256(checkpoint.CandidateCommitAffectedPathsHash);

    private static async Task<ApprovalCandidateEvidence> ValidateCandidateCommitEvidenceAsync(
        ManagedJob state,
        ApprovalCheckpoint checkpoint,
        IGitTool git,
        ISourceIntegrationFingerprintProvider fingerprintProvider,
        CancellationToken cancellationToken)
    {
        if (!HasCompleteCandidateEvidence(checkpoint))
            throw ManualDecisionFailure("审批 decision journal v2 缺少完整候选 Commit evidence，拒绝执行 Git 副作用。");
        if (!string.Equals(
                checkpoint.CandidateCommitParentSha,
                checkpoint.BaseHeadSha,
                StringComparison.OrdinalIgnoreCase))
            throw ManualDecisionFailure("候选 Commit evidence 的 parent 与冻结基线不一致。");
        if (state.Job.Result?.Changes is not { Count: > 0 } changes)
            throw ManualDecisionFailure("审批 decision journal v2 缺少可重新计算的冻结 patch set。");

        SourceIntegrationFingerprint fingerprint;
        IReadOnlyList<string> expectedPaths;
        string expectedPathsHash;
        try
        {
            fingerprint = fingerprintProvider.Create(changes);
            expectedPaths = MapApprovalProjectPaths(
                fingerprint.AffectedPaths,
                checkpoint.WorkspaceProjectRelativePath);
            expectedPathsHash = ApprovalGitEvidence.HashPaths(expectedPaths);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw ManualDecisionFailure("无法重新计算候选 Commit patch/path evidence。", exception);
        }

        if (!string.Equals(fingerprint.PatchSetHash, checkpoint.CandidateCommitPatchSetHash, StringComparison.Ordinal) ||
            !string.Equals(fingerprint.PostTreeHash, checkpoint.CandidateCommitPostTreeHash, StringComparison.Ordinal) ||
            !string.Equals(expectedPathsHash, checkpoint.CandidateCommitAffectedPathsHash, StringComparison.Ordinal))
            throw ManualDecisionFailure("候选 Commit 的 patch-set、post-tree 或 affected-path evidence 与冻结 Job 结果不一致。");
        try
        {
            if (!string.Equals(
                    ApprovalGitEvidence.HashPaths(checkpoint.ChangedFiles),
                    expectedPathsHash,
                    StringComparison.Ordinal))
                throw ManualDecisionFailure("审批检查点 ChangedFiles 与候选 affected-path evidence 不一致。");
        }
        catch (ArgumentException exception)
        {
            throw ManualDecisionFailure("审批检查点 ChangedFiles 非法，拒绝执行 Git 副作用。", exception);
        }

        var parent = await git.GetCommitParentShaAsync(
            checkpoint.RepositoryRoot,
            checkpoint.CommitSha,
            cancellationToken);
        if (!string.Equals(parent, checkpoint.CandidateCommitParentSha, StringComparison.OrdinalIgnoreCase))
            throw ManualDecisionFailure("候选 Commit 的实际 parent 与冻结 evidence 不一致。");
        var tree = await git.GetTreeShaAsync(checkpoint.RepositoryRoot, checkpoint.CommitSha, cancellationToken);
        if (!string.Equals(tree, checkpoint.CandidateCommitTreeSha, StringComparison.OrdinalIgnoreCase))
            throw ManualDecisionFailure("候选 Commit 的实际 tree 与冻结 evidence 不一致。");
        var message = await git.GetCommitMessageAsync(
            checkpoint.RepositoryRoot,
            checkpoint.CommitSha,
            cancellationToken);
        if (message is null ||
            !string.Equals(
                ApprovalGitEvidence.HashMessage(message),
                checkpoint.CandidateCommitMessageHash,
                StringComparison.Ordinal))
            throw ManualDecisionFailure("候选 Commit 的实际 message 与冻结 evidence 不一致。");
        var changedPaths = await git.GetChangedFilesBetweenAsync(
            checkpoint.RepositoryRoot,
            checkpoint.BaseHeadSha,
            checkpoint.CommitSha,
            cancellationToken);
        if (changedPaths is null)
            throw ManualDecisionFailure("无法读取候选 Commit 的 changed-path evidence。");
        try
        {
            if (!string.Equals(
                    ApprovalGitEvidence.HashPaths(changedPaths),
                    expectedPathsHash,
                    StringComparison.Ordinal))
                throw ManualDecisionFailure("候选 Commit 的实际 changed paths 与冻结 evidence 不一致。");
        }
        catch (ArgumentException exception)
        {
            throw ManualDecisionFailure("候选 Commit 返回了非法 changed-path evidence。", exception);
        }

        return new ApprovalCandidateEvidence(
            ApprovalGitEvidence.NormalizeMessage(message),
            tree!.ToLowerInvariant(),
            expectedPathsHash);
    }

    private static async Task<ApprovalIntegrationEvidence> VerifyIntegrationCommitV2Async(
        ApprovalCheckpoint checkpoint,
        string integrationHeadSha,
        string sourceMessage,
        IGitTool git,
        CancellationToken cancellationToken)
    {
        if (!ApprovalGitEvidence.IsFullObjectId(integrationHeadSha) ||
            checkpoint.DecisionOperationId is not { } operationId)
            throw ManualDecisionFailure("审批集成结果缺少完整 commit 或 operation identity。");
        var parent = await git.GetCommitParentShaAsync(
            checkpoint.RepositoryRoot,
            integrationHeadSha,
            cancellationToken);
        if (!string.Equals(parent, checkpoint.BaseHeadSha, StringComparison.OrdinalIgnoreCase))
            throw ManualDecisionFailure("审批 cherry-pick 结果的 parent 与冻结基线不一致。");
        var tree = await git.GetTreeShaAsync(checkpoint.RepositoryRoot, integrationHeadSha, cancellationToken);
        if (!string.Equals(tree, checkpoint.CandidateCommitTreeSha, StringComparison.OrdinalIgnoreCase))
            throw ManualDecisionFailure("审批 cherry-pick 结果的 tree 与候选 Commit evidence 不一致。");
        var message = await git.GetCommitMessageAsync(
            checkpoint.RepositoryRoot,
            integrationHeadSha,
            cancellationToken);
        var expectedMessage = ApprovalGitEvidence.BuildCherryPickMessage(sourceMessage, checkpoint.CommitSha);
        if (message is null ||
            !string.Equals(
                ApprovalGitEvidence.NormalizeMessage(message),
                expectedMessage,
                StringComparison.Ordinal))
            throw ManualDecisionFailure("审批 cherry-pick 结果缺少精确的 source commit trailer 或 message 已漂移。");
        var messageHash = ApprovalGitEvidence.HashMessage(message);
        var identityHash = ApprovalGitEvidence.ComputeIntegrationIdentity(
            operationId,
            checkpoint.BaseHeadSha,
            checkpoint.CommitSha,
            integrationHeadSha,
            tree!,
            messageHash);
        return new ApprovalIntegrationEvidence(
            parent!.ToLowerInvariant(),
            tree!.ToLowerInvariant(),
            messageHash,
            identityHash);
    }

    private static async Task<ApprovalIntegrationEvidence> ValidateFrozenIntegrationEvidenceAsync(
        ApprovalCheckpoint checkpoint,
        string sourceMessage,
        IGitTool git,
        CancellationToken cancellationToken)
    {
        if (checkpoint.IntegrationCommitEvidenceVersion != ApprovalGitEvidence.IntegrationVersion ||
            !ApprovalGitEvidence.IsFullObjectId(checkpoint.IntegrationHeadSha) ||
            !ApprovalGitEvidence.IsFullObjectId(checkpoint.IntegrationCommitParentSha) ||
            !ApprovalGitEvidence.IsFullObjectId(checkpoint.IntegrationCommitTreeSha) ||
            !ApprovalGitEvidence.IsSha256(checkpoint.IntegrationCommitMessageHash) ||
            !ApprovalGitEvidence.IsSha256(checkpoint.IntegrationCommitIdentityHash))
            throw ManualDecisionFailure("RepositoryIntegrated 阶段缺少完整的 frozen integration evidence。");

        var observed = await VerifyIntegrationCommitV2Async(
            checkpoint,
            checkpoint.IntegrationHeadSha!,
            sourceMessage,
            git,
            cancellationToken);
        if (!string.Equals(observed.ParentSha, checkpoint.IntegrationCommitParentSha, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(observed.TreeSha, checkpoint.IntegrationCommitTreeSha, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(observed.MessageHash, checkpoint.IntegrationCommitMessageHash, StringComparison.Ordinal) ||
            !string.Equals(observed.IdentityHash, checkpoint.IntegrationCommitIdentityHash, StringComparison.Ordinal))
            throw ManualDecisionFailure("RepositoryIntegrated 阶段的 Git commit 与 frozen integration evidence 不一致。");
        return observed;
    }

    private static IReadOnlyList<string> MapApprovalProjectPaths(
        IReadOnlyList<string> projectPaths,
        string projectRelativePath)
    {
        var prefix = projectRelativePath.Replace('\\', '/').Trim('/');
        if (prefix is "." or "") prefix = string.Empty;
        if (prefix.Length > 0 &&
            (Path.IsPathRooted(prefix) || prefix.Any(char.IsControl) ||
             prefix.Split('/', StringSplitOptions.None).Any(segment => segment.Length == 0 || segment is "." or "..")))
            throw new ArgumentException("Workspace project-relative path is unsafe.", nameof(projectRelativePath));
        return projectPaths
            .Select(path => prefix.Length == 0 ? path.Replace('\\', '/') : $"{prefix}/{path.Replace('\\', '/')}")
            .ToArray();
    }

    private static bool ApprovalSideEffectsCompleted(ApprovalCheckpoint checkpoint) =>
        checkpoint.IntegrationMode switch
        {
            ApprovalIntegrationMode.CommitOnly => checkpoint.DecisionPhase == ApprovalDecisionPhase.WorkspaceArchived,
            ApprovalIntegrationMode.CherryPick => checkpoint.DecisionPhase == ApprovalDecisionPhase.WorkspaceCleaned,
            _ => false
        };

    private static void ValidateApprovalDecisionPhase(ApprovalCheckpoint checkpoint)
    {
        ValidateDecisionJournalIdentity(checkpoint, "审批");
        var valid = checkpoint.IntegrationMode switch
        {
            ApprovalIntegrationMode.CommitOnly => checkpoint.DecisionPhase is
                ApprovalDecisionPhase.Prepared or ApprovalDecisionPhase.WorkspaceArchived,
            ApprovalIntegrationMode.CherryPick => checkpoint.DecisionPhase is
                ApprovalDecisionPhase.Prepared or ApprovalDecisionPhase.RepositoryIntegrated or ApprovalDecisionPhase.WorkspaceCleaned,
            _ => false
        };
        if (!valid)
        {
            throw ManualDecisionFailure(
                $"审批恢复状态无效：IntegrationMode={checkpoint.IntegrationMode}, DecisionPhase={FormatDecisionPhase(checkpoint.DecisionPhase)}；拒绝在无法证明副作用边界时自动完成。");
        }
    }

    private static void ValidateRejectionDecisionPhase(ApprovalCheckpoint checkpoint)
    {
        ValidateDecisionJournalIdentity(checkpoint, "拒绝");
        if (checkpoint.DecisionPhase is not (ApprovalDecisionPhase.Prepared or ApprovalDecisionPhase.WorkspaceCleaned))
        {
            throw ManualDecisionFailure(
                $"拒绝恢复状态无效：DecisionPhase={FormatDecisionPhase(checkpoint.DecisionPhase)}；拒绝在无法证明工作区清理边界时自动完成。");
        }
    }

    private static void ValidateDecisionJournalIdentity(ApprovalCheckpoint checkpoint, string operation)
    {
        if (checkpoint.DecisionJournalVersion is not (1 or ApprovalGitEvidence.DecisionVersion) ||
            checkpoint.DecisionOperationId is null ||
            checkpoint.DecisionStartedAt is null ||
            checkpoint.DecisionExecutionStartedAt is null ||
            checkpoint.DecisionPhase is null)
        {
            throw ManualDecisionFailure(
                $"{operation}恢复缺少完整的 durable decision journal 身份或阶段，拒绝按路径推测并执行副作用。");
        }
    }

    private static string FormatDecisionPhase(ApprovalDecisionPhase? phase) =>
        phase?.ToString() ?? "<null>";
    private static ApprovalCheckpoint GetApprovalCheckpoint(AgentRunJob job)
    {
        ValidateSourceApprovalWait(job);
        return job.Result?.Approval ?? throw new InvalidOperationException("任务没有可审批检查点。");
    }

    private static void ValidateSourceApprovalWait(AgentRunJob job)
    {
        if (job.WaitState?.Kind == AgentJobWaitKind.CommandExecution)
        {
            throw new InvalidOperationException(
                "任务正在等待命令执行审批，不能通过源码集成 approve/reject 接口处理。");
        }

        if (job.Status != AgentJobStatus.AwaitingApproval)
            return;

        if (job.WaitState is null)
        {
            if (job.Result?.Approval is not null)
                return;

            throw new InvalidOperationException(
                "任务的 AwaitingApproval 快照没有等待原因，无法安全路由源码审批。");
        }

        if (job.WaitState.Kind != AgentJobWaitKind.SourceIntegration)
        {
            throw new InvalidOperationException(
                $"任务等待原因 {job.WaitState.Kind} 不能通过源码集成 approve/reject 接口处理。");
        }
    }

    private static bool IsCompletedDecision(
        AgentRunJob job,
        ApprovalCheckpoint checkpoint,
        ApprovalDecisionKind kind)
    {
        if (kind == ApprovalDecisionKind.Approve && checkpoint.Decision == "approved") return true;
        if (kind == ApprovalDecisionKind.Reject && checkpoint.Decision == "rejected") return true;
        if (checkpoint.Decision == "approved") throw new InvalidOperationException("任务已批准，不能再次拒绝。");
        if (checkpoint.Decision == "rejected") throw new InvalidOperationException("任务已被拒绝，不能再次批准。");
        if (job.Status == AgentJobStatus.Failed && checkpoint.Decision == "recovery-required")
            throw new InvalidOperationException("审批副作用状态不明确，需要人工核对仓库和任务审计事件。");
        return false;
    }

    private static void ValidateDecisionState(
        AgentRunJob job,
        ApprovalCheckpoint checkpoint,
        ApprovalDecisionKind kind)
    {
        if (job.Status == AgentJobStatus.AwaitingApproval) return;
        if (kind == ApprovalDecisionKind.Approve && job.Status == AgentJobStatus.ApprovalIntegrating && checkpoint.DecisionOperationId is not null) return;
        if (kind == ApprovalDecisionKind.Reject && job.Status == AgentJobStatus.Rejecting && checkpoint.DecisionOperationId is not null) return;
        if (job.Status is AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting)
            throw new InvalidOperationException("任务正在执行另一个审批决定，不能并发修改。");
        throw new InvalidOperationException("任务当前不在可审批状态。");
    }

    private static void ValidateRequestedIntegrationMode(
        AgentRunJob job,
        ApprovalCheckpoint checkpoint,
        ApprovalDecisionKind kind,
        ApprovalIntegrationMode? requestedMode)
    {
        if (kind != ApprovalDecisionKind.Approve ||
            requestedMode is null ||
            job.Status == AgentJobStatus.AwaitingApproval ||
            checkpoint.IntegrationMode == requestedMode)
            return;

        throw new InvalidOperationException(
            $"审批已按 {checkpoint.IntegrationMode} 模式提交，不能改为 {requestedMode}。");
    }
    private static string CreateDecisionLeaseOwner(Guid jobId) =>
        $"decision:{Environment.ProcessId}:{jobId:N}:{Guid.NewGuid():N}";

    private static string CreateDecisionRecoveryLeaseOwner() =>
        $"decision-recovery:{Environment.ProcessId}:{Guid.NewGuid():N}";

    private static ApprovalDecisionException SafeDecisionFailure(string message, Exception? inner = null) =>
        new(message, ApprovalFailureDisposition.SafeToRetry, inner);

    private static ApprovalDecisionException RecoveryDecisionFailure(string message, Exception? inner = null) =>
        new(message, ApprovalFailureDisposition.RetryRecovery, inner);

    private static ApprovalDecisionException ManualDecisionFailure(string message, Exception? inner = null) =>
        new(message, ApprovalFailureDisposition.ManualRecovery, inner);
    private async Task DeleteApprovalWorkspaceAsync(
        ManagedJob state,
        ApprovalCheckpoint checkpoint,
        IWorkspaceManager workspaces,
        CancellationToken cancellationToken)
    {
        var handle = CreateWorkspaceHandle(checkpoint, _usesDurableRunIdentity);
        var lease = CreateDecisionJournalLease(state, checkpoint);
        if (lease is null)
        {
            await workspaces.DeleteWorkspaceAsync(handle, cancellationToken);
            return;
        }

        await workspaces.DeleteWorkspaceAsync(handle, lease, cancellationToken);
    }

    private async Task PrepareAndRegisterApprovalCandidateRetentionAsync(
        ManagedJob state,
        AgentRunResult result,
        AgentRunExecutionContext? executionContext,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (result.Status != AgentRunStatus.AwaitingApproval) return;

        var checkpoint = result.Approval ??
            throw new RetainedGitReferenceIntegrityException(
                "AwaitingApproval cannot be published without an approval checkpoint.");

        if (!_commitRetentionOptions.Enabled)
        {
            if (checkpoint.RetainedBranchContractVersion is not null and not 0 ||
                checkpoint.RetainedBranchRetentionId is not null ||
                checkpoint.RetainedBranchCreatedAt is not null ||
                checkpoint.RetainedBranchExpiresAt is not null)
            {
                throw new RetainedGitReferenceIntegrityException(
                    "The approval candidate returned a conflicting retained-branch contract while retention is disabled.");
            }

            checkpoint.RetainedBranchContractVersion = 0;
            checkpoint.RetainedBranchRetentionId = null;
            checkpoint.RetainedBranchCreatedAt = null;
            checkpoint.RetainedBranchExpiresAt = null;
            return;
        }

        if (!_usesDurableRunIdentity || executionContext is null)
        {
            throw new RetainedGitReferenceIntegrityException(
                "Candidate-time retained-branch registration requires a durable RunAttempt identity.");
        }
        if (executionContext.DeadlineAtUtc is not DateTimeOffset deadlineAt ||
            executionContext.MaxRunDurationSeconds is not int maxRunDurationSeconds ||
            deadlineAt.Offset != TimeSpan.Zero ||
            maxRunDurationSeconds is < 1 or > 604_800)
        {
            throw new RetainedGitReferenceIntegrityException(
                "Candidate-time retained-branch registration requires the frozen UTC RunAttempt start boundary.");
        }
        if (!checkpoint.WorkspaceCheckpointManaged ||
            checkpoint.WorkspaceJobId != state.Job.JobId ||
            checkpoint.WorkspaceRunId != executionContext.RunId ||
            checkpoint.WorkspaceRunAttemptId != executionContext.RunAttemptId ||
            checkpoint.WorkspaceAttemptNo != executionContext.AttemptNo ||
            executionContext.AttemptNo != state.Job.Attempt ||
            result.RunId != executionContext.RunId ||
            checkpoint.WorkspaceId is not Guid workspaceId || workspaceId == Guid.Empty ||
            checkpoint.WorkspaceGeneration is not Guid workspaceGeneration || workspaceGeneration == Guid.Empty ||
            string.IsNullOrWhiteSpace(checkpoint.RepositoryRoot) ||
            string.IsNullOrWhiteSpace(checkpoint.SourcePath) ||
            string.IsNullOrWhiteSpace(checkpoint.WorktreePath) ||
            string.IsNullOrWhiteSpace(checkpoint.WorkspaceMarkerRoot) ||
            string.IsNullOrWhiteSpace(checkpoint.WorkspaceMarkerHash) ||
            string.IsNullOrWhiteSpace(checkpoint.WorkspaceSourceIdentity) ||
            string.IsNullOrWhiteSpace(checkpoint.WorkspaceRepositoryIdentity) ||
            string.IsNullOrWhiteSpace(checkpoint.WorkspaceProjectRelativePath) ||
            string.IsNullOrWhiteSpace(checkpoint.SourceLockIdentity) ||
            string.IsNullOrWhiteSpace(checkpoint.TemporaryBranch) ||
            string.IsNullOrWhiteSpace(checkpoint.CommitSha) ||
            !string.Equals(result.CommitSha, checkpoint.CommitSha, StringComparison.Ordinal))
        {
            throw new RetainedGitReferenceIntegrityException(
                "The approval candidate does not contain a complete, matching durable workspace identity.");
        }

        var createdAt = deadlineAt - TimeSpan.FromSeconds(maxRunDurationSeconds);
        DateTimeOffset expiresAt;
        try
        {
            expiresAt = createdAt.AddHours(_commitRetentionOptions.RetentionHours);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new RetainedGitReferenceIntegrityException(
                "The approval candidate retained-branch expiry is outside the supported timestamp range.",
                exception);
        }
        var retentionId = OperationIdentity.CreateNodeExecutionId(
            workspaceId,
            $"approval-candidate-retention/v2/{workspaceGeneration:N}");
        var hasFrozenContract =
            checkpoint.RetainedBranchContractVersion is not null ||
            checkpoint.RetainedBranchRetentionId is not null ||
            checkpoint.RetainedBranchCreatedAt is not null ||
            checkpoint.RetainedBranchExpiresAt is not null;
        if (hasFrozenContract &&
            (checkpoint.RetainedBranchContractVersion != 2 ||
             checkpoint.RetainedBranchRetentionId != retentionId ||
             checkpoint.RetainedBranchCreatedAt != createdAt ||
             checkpoint.RetainedBranchExpiresAt != expiresAt))
        {
            throw new RetainedGitReferenceIntegrityException(
                "The approval candidate retained-branch contract drifted during deterministic replay.");
        }

        checkpoint.RetainedBranchContractVersion = 2;
        checkpoint.RetainedBranchRetentionId = retentionId;
        checkpoint.RetainedBranchCreatedAt = createdAt;
        checkpoint.RetainedBranchExpiresAt = expiresAt;

        var store = services.GetService<IRetainedGitReferenceStore>() ??
            throw new RetainedGitReferenceStoreUnavailableException(
                "Candidate-time retained-branch registration requires the durable retention ledger, but no store is configured.");
        var definition = CreateRetainedBranchDefinition(state.Job.JobId, checkpoint);
        await RegisterRetainedBranchDefinitionAsync(store, definition, cancellationToken);
    }

    private async Task RegisterRetainedBranchAsync(
        ManagedJob state,
        ApprovalCheckpoint checkpoint,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        switch (checkpoint.RetainedBranchContractVersion)
        {
            case null when !_commitRetentionOptions.Enabled &&
                           checkpoint.RetainedBranchRetentionId is null &&
                           checkpoint.RetainedBranchCreatedAt is null &&
                           checkpoint.RetainedBranchExpiresAt is null:
                // Legacy local checkpoints created before the retention contract existed remain usable
                // only while the feature is explicitly disabled. Enabled/production workers fail closed.
                return;
            case null:
                throw ManualDecisionFailure(
                    "CommitOnly retained-branch contract version is missing; automatic completion is forbidden.");
            case 0 when !_commitRetentionOptions.Enabled &&
                        checkpoint.RetainedBranchRetentionId is null &&
                        checkpoint.RetainedBranchCreatedAt is null &&
                        checkpoint.RetainedBranchExpiresAt is null:
                return;
            case 0:
                throw ManualDecisionFailure(
                    "CommitOnly was prepared with retention disabled but is executing on a retention-enabled worker; automatic completion is forbidden.");
            case not (1 or 2):
                throw ManualDecisionFailure(
                    "CommitOnly retained-branch contract version is unsupported; automatic completion is forbidden.");
        }

        var store = services.GetService<IRetainedGitReferenceStore>();
        if (store is null)
        {
            throw ManualDecisionFailure(
                "CommitOnly retained-branch intent requires the durable retention ledger, but no store is configured.");
        }

        RetainedGitReferenceDefinition definition;
        try
        {
            definition = CreateRetainedBranchDefinition(state.Job.JobId, checkpoint);
        }
        catch (RetainedGitReferenceIntegrityException exception)
        {
            throw ManualDecisionFailure(
                "CommitOnly retained-branch registration conflicts with durable identity; manual recovery is required.",
                exception);
        }

        if (definition.ExpiresAt <= _timeProvider.GetUtcNow())
        {
            throw ManualDecisionFailure(
                "CommitOnly retained-branch intent has already expired; automatic completion is forbidden.");
        }

        try
        {
            await RegisterRetainedBranchDefinitionAsync(store, definition, cancellationToken);
        }
        catch (RetainedGitReferenceIntegrityException exception)
        {
            throw ManualDecisionFailure(
                "CommitOnly retained-branch registration conflicts with durable identity; manual recovery is required.",
                exception);
        }
        catch (RetainedGitReferenceStoreUnavailableException exception)
        {
            throw RecoveryDecisionFailure(
                "CommitOnly retained-branch registration is temporarily unavailable and will be retried.",
                exception);
        }
    }

    private static RetainedGitReferenceDefinition CreateRetainedBranchDefinition(
        Guid jobId,
        ApprovalCheckpoint checkpoint)
    {
        var createdAt = checkpoint.RetainedBranchContractVersion switch
        {
            1 when checkpoint.DecisionStartedAt is DateTimeOffset decisionStartedAt => decisionStartedAt,
            2 when checkpoint.RetainedBranchCreatedAt is DateTimeOffset candidateCreatedAt => candidateCreatedAt,
            1 => throw new RetainedGitReferenceIntegrityException(
                "The legacy retained-branch intent is missing its decision start timestamp."),
            2 => throw new RetainedGitReferenceIntegrityException(
                "The candidate-time retained-branch intent is missing its frozen creation timestamp."),
            _ => throw new RetainedGitReferenceIntegrityException(
                "The retained-branch contract version cannot produce a durable definition.")
        };

        if (jobId == Guid.Empty ||
            checkpoint.RetainedBranchRetentionId is not Guid retentionId || retentionId == Guid.Empty ||
            checkpoint.RetainedBranchExpiresAt is not DateTimeOffset expiresAt ||
            checkpoint.WorkspaceRunId is not Guid runId || runId == Guid.Empty ||
            checkpoint.WorkspaceRunAttemptId is not Guid runAttemptId || runAttemptId == Guid.Empty ||
            checkpoint.WorkspaceId is not Guid workspaceId || workspaceId == Guid.Empty ||
            checkpoint.WorkspaceGeneration is not Guid workspaceGeneration || workspaceGeneration == Guid.Empty ||
            string.IsNullOrWhiteSpace(checkpoint.WorkspaceRepositoryIdentity) ||
            string.IsNullOrWhiteSpace(checkpoint.SourceLockIdentity) ||
            string.IsNullOrWhiteSpace(checkpoint.TemporaryBranch) ||
            string.IsNullOrWhiteSpace(checkpoint.CommitSha))
        {
            throw new RetainedGitReferenceIntegrityException(
                "The retained-branch intent is incomplete; automatic completion is forbidden.");
        }

        return new RetainedGitReferenceDefinition(
            retentionId,
            jobId,
            runId,
            runAttemptId,
            workspaceId,
            workspaceGeneration,
            checkpoint.WorkspaceRepositoryIdentity,
            checkpoint.SourceLockIdentity,
            $"refs/heads/{checkpoint.TemporaryBranch}",
            checkpoint.CommitSha,
            expiresAt,
            createdAt);
    }

    private async Task RegisterRetainedBranchDefinitionAsync(
        IRetainedGitReferenceStore store,
        RetainedGitReferenceDefinition definition,
        CancellationToken cancellationToken)
    {
        var result = await store.RegisterAsync(definition, cancellationToken);
        if (!IsInitialPendingRetentionReceipt(
                result.Snapshot,
                definition,
                _timeProvider.GetUtcNow()))
        {
            throw new RetainedGitReferenceIntegrityException(
                "The retained Git reference store returned a drifted or non-initial registration receipt.");
        }
    }

    private static bool IsInitialPendingRetentionReceipt(
        RetainedGitReferenceSnapshot snapshot,
        RetainedGitReferenceDefinition definition,
        DateTimeOffset observedAt) =>
        snapshot.Definition == definition &&
        definition.ExpiresAt > observedAt &&
        snapshot.Status == RetainedGitReferenceStatus.Pending &&
        snapshot.Revision == 0 &&
        snapshot.AttemptCount == 0 &&
        snapshot.NextAttemptAt == definition.ExpiresAt &&
        snapshot.LastFailureCode is null &&
        snapshot.UpdatedAt == definition.CreatedAt &&
        snapshot.DispatchedAt is null &&
        snapshot.CompletedAt is null &&
        snapshot.ManualRecoveryAt is null;

    private async Task ArchiveApprovalWorkspaceAsync(
        ManagedJob state,
        ApprovalCheckpoint checkpoint,
        IWorkspaceManager workspaces,
        CancellationToken cancellationToken)
    {
        var handle = CreateWorkspaceHandle(checkpoint, _usesDurableRunIdentity);
        var lease = CreateDecisionJournalLease(state, checkpoint);
        if (lease is null)
        {
            await workspaces.ArchiveWorkspaceAsync(handle, cancellationToken);
            return;
        }

        await workspaces.ArchiveWorkspaceAsync(handle, lease, cancellationToken);
    }
    private AgentJournalExecutionLease? CreateDecisionJournalLease(
        ManagedJob state,
        ApprovalCheckpoint checkpoint)
    {
        if (!_usesDurableRunIdentity) return null;
        var jobLease = state.Lease ??
            throw new AgentJobLeaseLostException(state.Job.JobId, 0);
        if (!checkpoint.WorkspaceCheckpointManaged ||
            checkpoint.WorkspaceJobId is not Guid jobId || jobId == Guid.Empty ||
            checkpoint.WorkspaceRunId is not Guid runId || runId == Guid.Empty ||
            checkpoint.WorkspaceRunAttemptId is not Guid runAttemptId || runAttemptId == Guid.Empty ||
            checkpoint.WorkspaceAttemptNo is not int attemptNo || attemptNo <= 0 ||
            jobId != state.Job.JobId || attemptNo != state.Job.Attempt ||
            state.Job.Result?.RunId != runId)
            throw ManualDecisionFailure(
                "审批检查点缺少与当前任务匹配的 durable workspace/run identity，拒绝按路径执行清理。");

        return new AgentJournalExecutionLease(
            jobId,
            runId,
            runAttemptId,
            attemptNo,
            jobLease.LeaseOwner,
            jobLease.FencingToken,
            WorkerProtocolVersion,
            OrchestratorProtocolVersion,
            MaxLlmDispatches: 1,
            MaxLlmInputTokens: 1,
            MaxLlmOutputTokens: 1,
            MaxLlmTotalTokens: 1);
    }

    private static WorkspaceHandle CreateWorkspaceHandle(
        ApprovalCheckpoint checkpoint,
        bool requireDurableIdentity)
    {
        if (!checkpoint.WorkspaceCheckpointManaged)
        {
            if (requireDurableIdentity)
                throw ManualDecisionFailure(
                    "SQL durable approval checkpoint does not contain fenced workspace identity; automatic path cleanup is forbidden.");

            return new WorkspaceHandle(checkpoint.WorktreePath, checkpoint.SourcePath, true)
            {
                Kind = WorkspaceIsolationKind.GitWorktree,
                RepositoryRoot = checkpoint.RepositoryRoot,
                WorktreeRoot = checkpoint.WorktreePath,
                TemporaryBranch = checkpoint.TemporaryBranch
            };
        }

        if (checkpoint.WorkspaceJobId is not Guid jobId || jobId == Guid.Empty ||
            checkpoint.WorkspaceRunId is not Guid runId || runId == Guid.Empty ||
            checkpoint.WorkspaceRunAttemptId is not Guid runAttemptId || runAttemptId == Guid.Empty ||
            checkpoint.WorkspaceAttemptNo is not int attemptNo || attemptNo <= 0 ||
            checkpoint.WorkspaceId is not Guid workspaceId || workspaceId == Guid.Empty ||
            checkpoint.WorkspaceGeneration is not Guid generation || generation == Guid.Empty ||
            string.IsNullOrWhiteSpace(checkpoint.WorkspaceMarkerRoot) ||
            string.IsNullOrWhiteSpace(checkpoint.WorkspaceMarkerHash) ||
            string.IsNullOrWhiteSpace(checkpoint.WorkspaceSourceIdentity) ||
            string.IsNullOrWhiteSpace(checkpoint.WorkspaceProjectRelativePath))
            throw ManualDecisionFailure(
                "Approval checkpoint contains incomplete durable workspace identity; automatic cleanup is forbidden.");

        return new WorkspaceHandle(checkpoint.WorktreePath, checkpoint.SourcePath, true)
        {
            Kind = WorkspaceIsolationKind.GitWorktree,
            RepositoryRoot = checkpoint.RepositoryRoot,
            WorktreeRoot = checkpoint.WorktreePath,
            TemporaryBranch = checkpoint.TemporaryBranch,
            JobId = jobId,
            RunId = runId,
            RunAttemptId = runAttemptId,
            AttemptNo = attemptNo,
            WorkspaceId = workspaceId,
            Generation = generation,
            CheckpointManaged = true,
            MarkerRoot = checkpoint.WorkspaceMarkerRoot,
            MarkerHash = checkpoint.WorkspaceMarkerHash,
            SourceIdentity = checkpoint.WorkspaceSourceIdentity,
            RepositoryIdentity = checkpoint.WorkspaceRepositoryIdentity,
            ProjectRelativePath = checkpoint.WorkspaceProjectRelativePath
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_workerEnabled)
        {
            _logger.LogInformation("Agent host is running in API-only mode; background workers are disabled.");
            return;
        }

        using var claimCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            _claimCancellation.Token);
        var claimToken = claimCancellation.Token;

        // Wait in ExecuteAsync, never StartAsync: the Host raises ApplicationStarted only after
        // all StartAsync/StartedAsync callbacks return, including concurrently started services.
        if (!await WaitForApplicationStartedAsync(claimToken).ConfigureAwait(false))
            return;

        if (_usesDurableLeases)
        {
            var durableWorkers = Enumerable.Range(1, _options.MaxConcurrentJobs)
                .Select(workerId => RunDurableWorkerAsync(workerId, claimToken))
                .Append(RunDurableDecisionRecoveryWorkerAsync(claimToken))
                .ToArray();
            await Task.WhenAll(durableWorkers);
            return;
        }

        foreach (var queued in _jobs.Values.Where(x => x.Job.Status == AgentJobStatus.Queued))
            _queue.Enqueue(queued.Job.JobId);

        var workers = Enumerable.Range(1, _options.MaxConcurrentJobs)
            .Select(workerId => RunLocalWorkerAsync(workerId, claimToken))
            .Append(RunLocalDecisionRecoveryWorkerAsync(claimToken))
            .ToArray();
        await Task.WhenAll(workers);
    }

    private async Task<bool> WaitForApplicationStartedAsync(CancellationToken claimToken)
    {
        if (!_applicationStarted.IsCancellationRequested)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Registration also observes a signal that raced the check above. No polling,
            // detached worker, inline job execution, or retained callback after this wait settles.
            using var registration = _applicationStarted.UnsafeRegister(
                static state => ((TaskCompletionSource)state!).TrySetResult(), started);
            try
            {
                await started.Task.WaitAsync(claimToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (claimToken.IsCancellationRequested)
            {
                return false;
            }
        }

        // Shutdown wins if both signals are already set. Existing claim/admission/execution
        // fences remain responsible for shutdown racing a later claim or execution.
        return !claimToken.IsCancellationRequested;
    }

    private async Task RunLocalDecisionRecoveryWorkerAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!await WaitForWorkerExecutionAdmissionAsync("local-decision", stoppingToken))
                return;

            foreach (var state in _jobs.Values.Where(item => IsDecisionExecutionStatus(item.Job.Status)))
            {
                if (!await state.DecisionLock.WaitAsync(0, stoppingToken))
                    continue;

                try
                {
                    if (IsDecisionExecutionStatus(state.Job.Status))
                    {
                        using var activeExecution = TryBeginWorkerExecution("decision");
                        if (activeExecution is null) return;
                        await ProcessDecisionAsync(state, _executionCancellation.Token, throwOnFailure: false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception,
                        "Local approval decision recovery failed unexpectedly for job {JobId}",
                        state.Job.JobId);
                }
                finally
                {
                    state.DecisionLock.Release();
                }
            }

            await Task.Delay(_durablePollInterval, stoppingToken);
        }
    }

    private async Task RunLocalWorkerAsync(int workerId, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var jobId = await _queue.DequeueAsync(stoppingToken);
            if (!_jobs.TryGetValue(jobId, out var state))
                continue;
            if (!await WaitForWorkerExecutionAdmissionAsync("local-run", stoppingToken))
                return;
            await ExecuteManagedJobAsync(state, $"local-{workerId}", _executionCancellation.Token);
        }
    }

    private async Task RunDurableWorkerAsync(int workerId, CancellationToken stoppingToken)
    {
        var workerName = $"{_leaseOwner}/worker-{workerId}";
        var claimBackoff = CreateDurableClaimBackoff();
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!await WaitForWorkerExecutionAdmissionAsync("run", stoppingToken))
                break;

            AgentJobLease? lease;
            long claimStarted;
            try
            {
                claimStarted = _timeProvider.GetTimestamp();
                lease = await _store.TryClaimNextAsync(workerName, _leaseDuration, stoppingToken);
                lease = AdmitLeaseClaimResponse(lease, claimStarted);
                claimBackoff.Reset();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                await DelayAfterDurableClaimFailureAsync(
                    "run",
                    workerName,
                    claimBackoff,
                    exception,
                    stoppingToken);
                continue;
            }

            if (lease is null)
            {
                await Task.Delay(claimBackoff.GetIdleDelay(), stoppingToken);
                continue;
            }

            var state = CreateManagedJob(lease, claimStarted);
            _jobs[state.Job.JobId] = state;
            await ExecuteManagedJobAsync(state, workerName, _executionCancellation.Token);
            if (state.Job.Status == AgentJobStatus.Running && state.Lease is null)
            {
                // A recovery path deliberately released the fence while leaving the job runnable.
                // Re-entering the claim loop immediately lets the same worker hot-loop and starves
                // peers that should be able to take over under a fresh fencing token.
                await Task.Delay(claimBackoff.GetIdleDelay(), stoppingToken);
            }
        }
    }

    private async Task RunDurableDecisionRecoveryWorkerAsync(CancellationToken stoppingToken)
    {
        var leaseOwner = CreateDecisionRecoveryLeaseOwner();
        var claimBackoff = CreateDurableClaimBackoff();
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!await WaitForWorkerExecutionAdmissionAsync("decision", stoppingToken))
                break;

            AgentJobLease? lease;
            long claimStarted;
            try
            {
                claimStarted = _timeProvider.GetTimestamp();
                lease = await _store.TryClaimNextDecisionAsync(leaseOwner, _leaseDuration, stoppingToken);
                lease = AdmitLeaseClaimResponse(lease, claimStarted);
                claimBackoff.Reset();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                await DelayAfterDurableClaimFailureAsync(
                    "decision",
                    leaseOwner,
                    claimBackoff,
                    exception,
                    stoppingToken);
                continue;
            }

            if (lease is null)
            {
                await Task.Delay(claimBackoff.GetIdleDelay(), stoppingToken);
                continue;
            }

            var state = CreateManagedJob(lease, claimStarted);
            _jobs.AddOrUpdate(
                state.Job.JobId,
                state,
                (_, current) => current.Lease is null ||
                                current.Lease.FencingToken < lease.FencingToken
                    ? state
                    : current);
            using var activeExecution = TryBeginWorkerExecution("decision");
            if (activeExecution is null)
            {
                await ReleaseUnstartedDecisionClaimAsync(state);
                break;
            }
            try
            {
                await ProcessDecisionAsync(state, _executionCancellation.Token, throwOnFailure: false);
            }
            catch (AgentJobLeaseLostException exception)
            {
                AgentDiagnostics.TryRecordLeaseLoss();
                _logger.LogWarning(exception,
                    "Approval recovery worker lost lease for job {JobId}",
                    state.Job.JobId);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception,
                    "Approval recovery worker failed unexpectedly for job {JobId}",
                    state.Job.JobId);
            }

            if (IsDecisionExecutionStatus(state.Job.Status))
                await Task.Delay(claimBackoff.GetIdleDelay(), stoppingToken);
        }
    }

    private async Task<bool> WaitForWorkerExecutionAdmissionAsync(
        string workerKind,
        CancellationToken stoppingToken)
    {
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            _executionAdmissionCancellation.Token);
        var admissionToken = admission.Token;

        while (!admissionToken.IsCancellationRequested)
        {
            WorkerExecutionAdmissionDecision decision;
            try
            {
                decision = WorkerExecutionAdmissionDecision.FailClosedIfInvalid(
                    await _workerExecutionAdmissionGate.CheckAsync(admissionToken));
            }
            catch (OperationCanceledException) when (admissionToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception exception)
            {
                TryLog(() => _logger.LogError(
                    "Worker runtime admission check failed unexpectedly with {ExceptionType}.",
                    exception.GetType().FullName));
                decision = WorkerExecutionAdmissionDecision.Denied(
                    "runtime-gate-unavailable",
                    TimeSpan.FromSeconds(5));
            }

            if (decision.CanAcceptWork)
                return Volatile.Read(ref _executionAdmissionClosed) == 0;

            var reason = NormalizeWorkerAdmissionReason(decision.ReasonCode);
            var tags = new TagList
            {
                { "worker.kind", workerKind },
                { "reason", reason }
            };
            TryRecordWorkerMetric(
                () => AgentDiagnostics.WorkerRuntimeAdmissionDenied.Add(1, tags),
                AgentDiagnostics.WorkerRuntimeAdmissionDenied.Name);
            var minimumRetryAfter = decision.RetryAfter > TimeSpan.Zero
                ? decision.RetryAfter
                : _durablePollInterval;
            var retryAfter = _workerAdmissionRetryDelay.Apply(minimumRetryAfter);
            TryRecordWorkerMetric(
                () => AgentDiagnostics.WorkerRuntimeAdmissionRetryDelayMilliseconds.Record(
                    retryAfter.TotalMilliseconds,
                    tags),
                AgentDiagnostics.WorkerRuntimeAdmissionRetryDelayMilliseconds.Name);
            try
            {
                await Task.Delay(retryAfter, admissionToken);
            }
            catch (OperationCanceledException) when (admissionToken.IsCancellationRequested)
            {
                return false;
            }
        }

        return false;
    }

    internal static string NormalizeWorkerAdmissionReason(string? reasonCode) =>
        reasonCode switch
        {
            "docker-daemon-identity-mismatch" => reasonCode,
            "docker-daemon-probe-timeout" => reasonCode,
            "docker-daemon-invalid-response" => reasonCode,
            "docker-daemon-invalid-configuration" => reasonCode,
            "docker-daemon-unavailable" => reasonCode,
            "deployment-route-target-mismatch" => reasonCode,
            "deployment-route-target-unavailable" => reasonCode,
            "developer-receipt-authentication-expiring" => reasonCode,
            "developer-receipt-authentication-not-yet-valid" => reasonCode,
            "developer-receipt-authentication-expired" => reasonCode,
            "developer-receipt-authentication-signing-key-inactive" => reasonCode,
            "developer-receipt-authentication-unavailable" => reasonCode,
            "runtime-gate-unavailable" => reasonCode,
            "runtime-gate-invalid-decision" => reasonCode,
            "runtime-gate-timeout" => reasonCode,
            _ => "runtime-gate-denied"
        };

    internal static string NormalizeDurableClaimFailureReason(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception is AgentJobFencingTokenExhaustedException
            ? "fencing-token-exhausted"
            : "claim-failed";
    }

    private DurableClaimBackoff CreateDurableClaimBackoff() =>
        new(_durablePollInterval, _durablePollMaxBackoff, _durablePollJitterRatio);

    private async Task DelayAfterDurableClaimFailureAsync(
        string workerKind,
        string workerName,
        DurableClaimBackoff claimBackoff,
        Exception exception,
        CancellationToken stoppingToken)
    {
        var delay = claimBackoff.GetNextFailureDelay();
        var reason = NormalizeDurableClaimFailureReason(exception);
        var tags = new TagList
        {
            { "worker.kind", workerKind },
            { "reason", reason }
        };
        TryRecordWorkerMetric(
            () => AgentDiagnostics.DurableClaimErrors.Add(1, tags),
            AgentDiagnostics.DurableClaimErrors.Name);
        TryRecordWorkerMetric(
            () => AgentDiagnostics.DurableClaimBackoffMilliseconds.Record(delay.TotalMilliseconds, tags),
            AgentDiagnostics.DurableClaimBackoffMilliseconds.Name);
        TryLog(() => _logger.LogError(
            exception,
            "Durable {WorkerKind} worker {WorkerId} failed to claim work; reason {FailureReason}; consecutive failures {ConsecutiveFailures}; retrying in {BackoffMilliseconds:F0} ms",
            workerKind,
            workerName,
            reason,
            claimBackoff.ConsecutiveFailures,
            delay.TotalMilliseconds));
        await Task.Delay(delay, stoppingToken);
    }

    private ActiveWorkerExecution? TryBeginWorkerExecution(string workerKind)
    {
        lock (_executionAdmissionSync)
        {
            if (_executionAdmissionClosed != 0) return null;
            _activeWorkerExecutions++;
        }

        RecordWorkerActiveJobsChange(workerKind, 1);
        return new ActiveWorkerExecution(this, workerKind);
    }

    private void EndWorkerExecution(string workerKind)
    {
        lock (_executionAdmissionSync)
        {
            _activeWorkerExecutions--;
            if (_executionAdmissionClosed != 0 && _activeWorkerExecutions == 0)
                _executionDrainCompletion.TrySetResult();
        }
        RecordWorkerActiveJobsChange(workerKind, -1);
    }

    private void RecordWorkerActiveJobsChange(string workerKind, long delta)
    {
        if (AgentDiagnostics.TryChangeWorkerActiveJobs(workerKind, delta))
            return;

        TryLog(() => _logger.LogCritical(
            "Worker active-job state rejected an invalid transition for worker kind {WorkerKind}.",
            workerKind));
    }

    private void RecordWorkerDrainingChange(long delta)
    {
        if (AgentDiagnostics.TryChangeWorkerDraining(delta))
            return;

        TryLog(() => _logger.LogCritical("Worker draining state rejected an invalid transition."));
    }

    private void TryRecordWorkerMetric(Action record, string metricName)
    {
        try
        {
            record();
        }
        catch (Exception exception)
        {
            TryLog(() => _logger.LogWarning(
                "Worker telemetry instrument {MetricName} rejected a measurement with {ExceptionType}.",
                metricName,
                exception.GetType().FullName));
        }
    }

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // Logging and telemetry must never break worker admission, ownership, or shutdown drain.
        }
    }

    private async Task ReleaseUnstartedRunClaimAsync(ManagedJob state)
    {
        if (state.Lease is null)
        {
            ReleaseAdmissionSlot(state);
            await state.DisposeLeaseDeadlineAsync();
            return;
        }

        lock (state.SyncRoot)
        {
            state.Job.Status = AgentJobStatus.Queued;
            state.Job.RunStatus = AgentRunStatus.Pending;
            state.Job.StartedAt = null;
            state.Job.CompletedAt = null;
            state.Job.Result = null;
            state.Job.WaitState = null;
            state.Job.FailureReason = null;
            state.Job.FailureCode = null;
            state.Job.RetryAfterSeconds = null;
            state.Job.CurrentMessage = "Worker 正在排空；任务在执行开始前已释放租约并返回队列。";
        }
        try
        {
            await AppendProgressAsync(state, new AgentRunProgress
            {
                Status = AgentRunStatus.Pending,
                EventType = "job.claim-released",
                Message = state.Job.CurrentMessage
            }, CancellationToken.None);
        }
        finally
        {
            await state.DisposeLeaseDeadlineAsync();
        }
    }

    private async Task ReleaseUnstartedDecisionClaimAsync(ManagedJob state)
    {
        try
        {
            await PersistAsync(state, CancellationToken.None, forceReleaseLease: true);
            _logger.LogInformation(
                "Worker is draining; approval decision lease for job {JobId} was released before side effects began",
                state.Job.JobId);
        }
        finally
        {
            await state.DisposeLeaseDeadlineAsync();
        }
    }

    private AgentJobLease? AdmitLeaseClaimResponse(AgentJobLease? lease, long claimStarted)
    {
        if (lease is null) return null;

        // Charge the entire provider call, including synchronous invocation and response delivery.
        // Server LeaseExpiresAt and this process's UTC need not share a clock. A late grant can be
        // conservatively refused: leave the durable lease/intent for expiry and fenced takeover,
        // rather than publishing, executing, or attempting to release an untrusted claim result.
        var elapsed = _timeProvider.GetElapsedTime(claimStarted);
        return elapsed >= TimeSpan.Zero && elapsed < _leaseDuration ? lease : null;
    }

    private ManagedJob CreateManagedJob(AgentJobLease lease, long leaseStarted)
    {
        var snapshot = lease.Snapshot;
        TrimEvents(snapshot.Events);
        var leaseState = new LeaseState(
            lease.LeaseOwner,
            lease.FencingToken,
            leaseStarted,
            _leaseDuration,
            _timeProvider);
        var state = new ManagedJob(snapshot.Job, snapshot.Events, snapshot.Idempotency, snapshot.Owner, snapshot.DecisionIdempotency)
        {
            Lease = leaseState,
            LeaseDeadline = leaseState,
            RequiresFencedPersistence = true,
            SlotHeld = 0
        };
        state.Job.CancellationRequested = lease.CancellationRequested;
        var deadlineActive = leaseState.StartDeadline(
            static callbackState =>
            {
                var deadline = (LeaseDeadlineCallbackState)callbackState!;
                deadline.Manager.OnLeaseDeadlineTimer(deadline.State, deadline.Lease);
            },
            new LeaseDeadlineCallbackState(this, state, leaseState));
        if (!deadlineActive)
            ExpireLeaseOwnership(state, leaseState);
        return state;
    }

    private async Task ExecuteManagedJobAsync(ManagedJob state, string workerName, CancellationToken executionToken)
    {
        using var activeExecution = TryBeginWorkerExecution("run");
        if (activeExecution is null)
        {
            await ReleaseUnstartedRunClaimAsync(state);
            return;
        }

        var runStarted = Stopwatch.GetTimestamp();
        using var activity = AgentDiagnostics.StartJobRun();
        activity?.SetTag("agent.job.id", state.Job.JobId);
        activity?.SetTag("agent.job.attempt", state.Job.Attempt);
        activity?.SetTag("agent.worker.id", workerName);
        activity?.SetTag("agent.lease.enabled", state.Lease is not null);
        AgentDiagnostics.TryRecordQueueWait(
            Math.Max(0, (DateTimeOffset.UtcNow - state.Job.CreatedAt).TotalMilliseconds),
            state.Lease is not null);

        var shouldRun = false;
        var releaseUnstartedAdmission = false;
        var cancellationRequestedAtStart = false;
        var deferCancellationUntilSourceIntegration = false;
        lock (state.SyncRoot)
        {
            if (state.Job.Status is AgentJobStatus.Queued or AgentJobStatus.Running)
            {
                if (state.Job.Status == AgentJobStatus.Running)
                {
                    deferCancellationUntilSourceIntegration =
                        _canResumeSourceLeaseLoss && state.Job.RunStatus == AgentRunStatus.Integrating;
                }
                cancellationRequestedAtStart = state.Job.CancellationRequested;
                state.Job.NextAttemptAt = null;
                state.Job.Status = AgentJobStatus.Running;
                state.Job.RunStatus = AgentRunStatus.Planning;
                state.Job.WaitState = null;
                state.Job.StartedAt ??= DateTimeOffset.UtcNow;
                state.Job.CurrentMessage = $"后台 Worker {workerName} 已开始执行任务。";
                shouldRun = true;
            }
            else
            {
                releaseUnstartedAdmission = state.LocalQueuedCancellationPersistencePending == 0;
            }
        }

        if (!shouldRun)
        {
            if (releaseUnstartedAdmission)
            {
                ReleaseAdmissionSlot(state);
                await state.DisposeLeaseDeadlineAsync();
            }
            return;
        }

        if (cancellationRequestedAtStart)
            SignalUserCancellation(state);

        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(executionToken);
        var heartbeat = state.Lease is null
            ? Task.CompletedTask
            : RunLeaseHeartbeatAsync(state, heartbeatStop.Token, deferCancellationUntilSourceIntegration);
        PreparedRunExecution? preparedRun = null;
        AgentRunExecutionContext? executionContext = null;
        RunAttemptHandle? authoritativeTerminalRun = null;

        try
        {
            try
            {
                preparedRun = await PrepareRunExecutionContextAsync(state, executionToken);
                executionContext = preparedRun?.ExecutionContext;
                if (executionContext is not null)
                {
                    if (deferCancellationUntilSourceIntegration)
                    {
                        executionContext = executionContext with
                        {
                            DeferCancellationUntilSourceIntegration = true,
                            SourceIntegrationCancellationToken = state.Cancellation.Token
                        };
                    }
                    activity?.SetTag("agent.run.id", executionContext.RunId);
                    activity?.SetTag("agent.run_attempt.id", executionContext.RunAttemptId);
                    activity?.SetTag(
                        "agent.cancellation.deferred_to_source_integration",
                        executionContext.DeferCancellationUntilSourceIntegration);
                }
                if (preparedRun is { Status: not RunAttemptStatus.Running })
                {
                    await ReconcileTerminalRunAttemptAsync(state, preparedRun, executionToken);
                    return;
                }
                if (preparedRun?.FinalizationTargetStatus is RunAttemptStatus pendingFinalizationTarget)
                {
                    var finalizedRun = await ResumeCurrentRunFinalizationAsync(
                        state,
                        preparedRun.ExecutionContext,
                        pendingFinalizationTarget,
                        executionToken);
                    if (finalizedRun is not null)
                    {
                        await ReconcileTerminalRunAttemptAsync(
                            state,
                            new PreparedRunExecution(
                                preparedRun.ExecutionContext,
                                finalizedRun.Status,
                                finalizedRun.FinalizationTargetStatus),
                            CancellationToken.None);
                    }
                    return;
                }

                lock (state.SyncRoot)
                {
                    // No terminal or frozen finalization fact exists, so this attempt may replay
                    // from the orchestrator boundary until finer-grained workflow checkpoints exist.
                    state.Job.Result = null;
                    state.Job.WaitState = null;
                    state.Job.CompletedAt = null;
                    state.Job.FailureReason = null;
                    state.Job.FailureCode = null;
                    state.Job.RetryAfterSeconds = null;
                }

                await AppendProgressAsync(state, new AgentRunProgress
                {
                    Status = AgentRunStatus.Planning,
                    EventType = "job.started",
                    Message = $"后台 Worker {workerName} 已开始执行任务。"
                }, executionToken);

                using var scope = _scopeFactory.CreateScope();
                var orchestrator = scope.ServiceProvider.GetRequiredService<IAgentOrchestrator>();
                var reporter = new JobProgressReporter(this, state);
                using var linkedCancellation = deferCancellationUntilSourceIntegration
                    ? CancellationTokenSource.CreateLinkedTokenSource(executionToken, state.LeaseRevocation.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(executionToken, state.Cancellation.Token);
                var request = Clone(state.Job.Request);
                request.ResourceOwner = state.Owner;

                AgentRunResult result;
                if (_usesDurableRunIdentity && executionContext is not null && state.Lease is not null)
                {
                    var leaseAccessor = scope.ServiceProvider.GetRequiredService<IAgentExecutionLeaseAccessor>();
                    var agentOptions = scope.ServiceProvider.GetRequiredService<AgentOptions>();
                    var runBudget = CaptureDurableLlmRunBudget(state, agentOptions);
                    using var journalLeaseScope = leaseAccessor.Push(new AgentJournalExecutionLease(
                        state.Job.JobId,
                        executionContext.RunId,
                        executionContext.RunAttemptId,
                        executionContext.AttemptNo,
                        state.Lease.LeaseOwner,
                        state.Lease.FencingToken,
                        WorkerProtocolVersion,
                        OrchestratorProtocolVersion,
                        MaxLlmDispatches: runBudget.MaxLlmDispatches,
                        MaxLlmInputTokens: runBudget.MaxLlmInputTokens,
                        MaxLlmOutputTokens: runBudget.MaxLlmOutputTokens,
                        MaxLlmTotalTokens: runBudget.MaxLlmTotalTokens));
                    result = await orchestrator.RunAsync(request, executionContext, reporter, linkedCancellation.Token);
                }
                else if (executionContext is null)
                {
                    result = await orchestrator.RunAsync(request, reporter, linkedCancellation.Token);
                }
                else
                {
                    result = await orchestrator.RunAsync(request, executionContext, reporter, linkedCancellation.Token);
                }

                if (Volatile.Read(ref state.LeaseLost) == 1)
                    throw new AgentJobLeaseLostException(state.Job.JobId, state.Lease?.FencingToken ?? 0);

                var durableSourceTerminal =
                    result.DurableSourceIntegrationTerminal && result.Status == AgentRunStatus.Succeeded;
                if (executionToken.IsCancellationRequested && !durableSourceTerminal)
                {
                    await RequeueInterruptedJobAsync(state);
                    return;
                }

                // Once source integration is durably Completed/Committed, host shutdown cannot turn
                // the authoritative success fact back into a queued/cancelled RunAttempt. Persist with
                // the current fence and an independent token; a real lease takeover still rejects it.
                try
                {
                    await PrepareAndRegisterApprovalCandidateRetentionAsync(
                        state,
                        result,
                        executionContext,
                        scope.ServiceProvider,
                        executionToken);
                }
                catch (Exception exception) when (RequiresManualRecovery(exception))
                {
                    // Keep the frozen candidate identity available to finalization/manual recovery.
                    // The Job remains Running, so AwaitingApproval is never published without a
                    // matching durable retention receipt.
                    lock (state.SyncRoot) state.Job.Result = result;
                    throw;
                }

                var terminalPersistenceToken = durableSourceTerminal
                    ? CancellationToken.None
                    : executionToken;
                var runAttemptStatus = MapRunAttemptOutcome(result.Status);
                if (runAttemptStatus is not null)
                {
                    if (_usesDurableRunIdentity && executionContext is not null)
                    {
                        await BeginCurrentRunAttemptFinalizationAsync(
                            state,
                            executionContext,
                            runAttemptStatus.Value,
                            terminalPersistenceToken);
                        lock (state.SyncRoot)
                        {
                            // Cancellation settlement has an exact no-result projection. Avoid
                            // persisting the orchestrator's Cancelled result in the intermediate
                            // finalization snapshot when the durable request is already visible.
                            state.Job.Result =
                                result.Status == AgentRunStatus.Cancelled && state.Job.CancellationRequested
                                    ? null
                                    : result;
                            state.Job.Status = AgentJobStatus.Running;
                            state.Job.WaitState = null;
                            state.Job.CompletedAt = null;
                            state.Job.FailureReason = null;
                            state.Job.FailureCode = null;
                            state.Job.RetryAfterSeconds = null;
                            state.Job.CurrentMessage = "Orchestrator 已完成；正在执行可恢复的工作区清理并提交 RunAttempt 终态。";
                        }
                        await AppendRunFinalizationProgressAsync(
                            state,
                            executionContext,
                            runAttemptStatus.Value,
                            new AgentRunProgress
                            {
                                RunId = result.RunId,
                                Status = AgentRunStatus.Integrating,
                                EventType = "job.run-finalization-started",
                                Message = state.Job.CurrentMessage
                            },
                            terminalPersistenceToken);

                        var finalizedRun = await ResumeCurrentRunFinalizationAsync(
                            state,
                            executionContext,
                            runAttemptStatus.Value,
                            terminalPersistenceToken);
                        if (finalizedRun is null) return;
                        authoritativeTerminalRun = finalizedRun;
                        if (finalizedRun.Status == RunAttemptStatus.ManualRecovery)
                        {
                            await ReconcileTerminalRunAttemptAsync(
                                state,
                                new PreparedRunExecution(
                                    executionContext,
                                    finalizedRun.Status,
                                    finalizedRun.FinalizationTargetStatus),
                                CancellationToken.None);
                            return;
                        }
                    }
                    else
                    {
                        authoritativeTerminalRun = await TransitionCurrentRunAttemptAsync(
                            state,
                            executionContext,
                            runAttemptStatus.Value,
                            terminalPersistenceToken);
                    }
                }

                bool cancellationAcknowledgement;
                lock (state.SyncRoot)
                {
                    cancellationAcknowledgement =
                        result.Status == AgentRunStatus.Cancelled && state.Job.CancellationRequested;
                    if (result.Status != AgentRunStatus.Failed)
                    {
                        result.FailureCode = null;
                        result.RetryAfterSeconds = null;
                    }
                    // A durable cancellation receipt is acknowledged by one exact terminal
                    // job.cancelled projection. It deliberately carries no execution result so the
                    // SQL invariant can distinguish cancellation settlement from an ordinary
                    // orchestrator terminal result (including an unsolicited Cancelled result).
                    state.Job.Result = cancellationAcknowledgement ? null : result;
                    state.Job.RunStatus = result.Status;
                    state.Job.CompletedAt = result.Status == AgentRunStatus.AwaitingApproval
                        ? null
                        : result.CompletedAt ?? DateTimeOffset.UtcNow;
                    state.Job.FailureReason = result.FailureReason;
                    state.Job.FailureCode = result.FailureCode;
                    state.Job.RetryAfterSeconds = result.RetryAfterSeconds;
                    state.Job.Status = result.Status switch
                    {
                        AgentRunStatus.Succeeded => AgentJobStatus.Succeeded,
                        AgentRunStatus.AwaitingApproval => AgentJobStatus.AwaitingApproval,
                        AgentRunStatus.Cancelled => AgentJobStatus.Cancelled,
                        _ => AgentJobStatus.Failed
                    };
                    state.Job.WaitState = result.Status == AgentRunStatus.AwaitingApproval && result.Approval is not null
                        ? new AgentJobWaitState { Kind = AgentJobWaitKind.SourceIntegration }
                        : null;
                    state.Job.CurrentMessage = result.Status switch
                    {
                        AgentRunStatus.Succeeded => "自动开发任务已成功完成。",
                        AgentRunStatus.AwaitingApproval => "隔离验证成功，任务正在等待人工审批。",
                        AgentRunStatus.Cancelled when cancellationAcknowledgement =>
                            result.FailureReason ?? "后台任务已取消。",
                        _ => result.FailureReason ?? $"任务以 {result.Status} 状态结束。"
                    };
                }

                var terminalProgress = new AgentRunProgress
                {
                    RunId = result.RunId,
                    Status = result.Status,
                    EventType = result.Status == AgentRunStatus.AwaitingApproval
                        ? "job.awaiting-approval"
                        : cancellationAcknowledgement
                            ? "job.cancelled"
                            : "job.completed",
                    Message = state.Job.CurrentMessage,
                    FailureCode = state.Job.FailureCode,
                    RetryAfterSeconds = state.Job.RetryAfterSeconds
                };
                if (authoritativeTerminalRun is null)
                    await AppendProgressAsync(state, terminalProgress, CancellationToken.None);
                else
                    await AppendTerminalProgressAsync(
                        state,
                        executionContext!,
                        authoritativeTerminalRun.Status,
                        terminalProgress,
                        CancellationToken.None);
            }
            catch (RunAttemptFinalizationSnapshotPersistenceException)
            {
                throw;
            }
            catch (RunAttemptTerminalSnapshotPersistenceException)
            {
                throw;
            }
            catch (AgentJobLeaseLostException)
            {
                throw;
            }
            catch (DurableCommandApprovalWaitException exception)
            {
                try
                {
                    await SuspendForCommandApprovalAsync(
                        state,
                        executionContext,
                        exception,
                        CancellationToken.None);
                    heartbeatStop.Cancel();
                }
                catch (AgentJobLeaseLostException)
                {
                    throw;
                }
                catch (Exception suspensionFailure)
                {
                    await CompleteFailedJobAsync(
                        state,
                        executionContext,
                        suspensionFailure,
                        RequiresManualRecovery(suspensionFailure),
                        CancellationToken.None);
                }
            }
            catch (OperationCanceledException) when (Volatile.Read(ref state.LeaseLost) == 1)
            {
                throw new AgentJobLeaseLostException(state.Job.JobId, state.Lease?.FencingToken ?? 0);
            }
            catch (OperationCanceledException) when (executionToken.IsCancellationRequested)
            {
                await RequeueInterruptedJobAsync(state);
            }
            catch (OperationCanceledException)
            {
                RunAttemptHandle? cancelledRun = null;
                try
                {
                    if (_usesDurableRunIdentity && executionContext is not null)
                    {
                        await BeginCurrentRunAttemptFinalizationAsync(
                            state,
                            executionContext,
                            RunAttemptStatus.Cancelled,
                            CancellationToken.None);
                        lock (state.SyncRoot)
                        {
                            state.Job.Status = AgentJobStatus.Running;
                            state.Job.RunStatus = AgentRunStatus.Integrating;
                            state.Job.WaitState = null;
                            state.Job.CompletedAt = null;
                            state.Job.FailureReason = null;
                            state.Job.FailureCode = null;
                            state.Job.RetryAfterSeconds = null;
                            state.Job.CurrentMessage =
                                "取消终态已冻结；正在清理隔离工作区并提交 RunAttempt 终态。";
                            state.Job.CancellationRequested = true;
                        }
                        await AppendRunFinalizationProgressAsync(
                            state,
                            executionContext,
                            RunAttemptStatus.Cancelled,
                            new AgentRunProgress
                            {
                                RunId = executionContext.RunId,
                                Status = AgentRunStatus.Integrating,
                                EventType = "job.run-finalization-started",
                                Message = state.Job.CurrentMessage
                            },
                            CancellationToken.None);
                        cancelledRun = await ResumeCurrentRunFinalizationAsync(
                            state,
                            executionContext,
                            RunAttemptStatus.Cancelled,
                            CancellationToken.None);
                        if (cancelledRun is null) return;
                        if (cancelledRun.Status == RunAttemptStatus.ManualRecovery)
                        {
                            await ReconcileTerminalRunAttemptAsync(
                                state,
                                new PreparedRunExecution(
                                    executionContext,
                                    cancelledRun.Status,
                                    cancelledRun.FinalizationTargetStatus),
                                CancellationToken.None);
                            return;
                        }
                    }
                    else
                    {
                        cancelledRun = await TransitionCurrentRunAttemptAsync(
                            state,
                            executionContext,
                            RunAttemptStatus.Cancelled,
                            CancellationToken.None);
                    }
                }
                catch (RunAttemptFinalizationSnapshotPersistenceException)
                {
                    throw;
                }
                catch (AgentJobLeaseLostException)
                {
                    throw;
                }
                catch (Exception transitionFailure) when (RequiresManualRecovery(transitionFailure))
                {
                    await CompleteFailedJobAsync(
                        state,
                        executionContext,
                        transitionFailure,
                        manualRecovery: true,
                        CancellationToken.None);
                    return;
                }

                lock (state.SyncRoot)
                {
                    state.Job.Status = AgentJobStatus.Cancelled;
                    state.Job.RunStatus = AgentRunStatus.Cancelled;
                    state.Job.WaitState = null;
                    state.Job.CompletedAt = DateTimeOffset.UtcNow;
                    state.Job.FailureReason = "后台任务已取消。";
                    state.Job.FailureCode = null;
                    state.Job.RetryAfterSeconds = null;
                    state.Job.CurrentMessage = state.Job.FailureReason;
                    state.Job.CancellationRequested = true;
                }
                var progress = new AgentRunProgress
                {
                    RunId = executionContext?.RunId,
                    Status = AgentRunStatus.Cancelled,
                    EventType = "job.cancelled",
                    Message = "后台任务已取消。"
                };
                if (cancelledRun is null || executionContext is null)
                    await AppendProgressAsync(state, progress, CancellationToken.None);
                else
                    await AppendTerminalProgressAsync(
                        state,
                        executionContext,
                        cancelledRun.Status,
                        progress,
                        CancellationToken.None);
            }
            catch (DeveloperReceiptSigningUnavailableException) when (
                _usesDurableRunIdentity && executionContext is not null)
            {
                await ScheduleDeveloperReceiptSigningRecoveryAsync(
                    state,
                    executionContext,
                    CancellationToken.None);
            }
            catch (ProjectLockLeaseLostException exception) when (
                _canResumeSourceLeaseLoss && executionContext is not null)
            {
                await ScheduleSourceMutationLeaseRecoveryAsync(
                    state,
                    executionContext,
                    exception,
                    CancellationToken.None);
            }
            catch (Exception exception)
            {
                await CompleteFailedJobAsync(
                    state,
                    executionContext,
                    exception,
                    RequiresManualRecovery(exception),
                    CancellationToken.None);
            }
        }
        catch (RunAttemptFinalizationSnapshotPersistenceException exception)
        {
            _logger.LogWarning(
                exception,
                "RunAttempt {RunAttemptId} has frozen target {RunAttemptStatus}, but its intermediate Job snapshot was not persisted; lease expiry/takeover will continue finalization without rerunning the Orchestrator",
                exception.RunAttemptId,
                exception.Status);
        }
        catch (RunAttemptTerminalSnapshotPersistenceException exception)
        {
            _logger.LogWarning(
                exception,
                "RunAttempt {RunAttemptId} is terminal as {RunAttemptStatus}, but the Job snapshot was not persisted; lease expiry/takeover will reconcile without rerunning the Orchestrator",
                exception.RunAttemptId,
                exception.Status);
        }
        catch (AgentJobLeaseLostException exception)
        {
            Interlocked.Exchange(ref state.LeaseLost, 1);
            if (state.Lease is { } revokedLease) state.TryClearLease(revokedLease);
            CancelRevokedLeaseExecution(state);
            AgentDiagnostics.TryRecordLeaseLoss();
            activity?.SetStatus(ActivityStatusCode.Error, "lease_lost");
            _logger.LogWarning(exception,
                "Worker {WorkerId} stopped writing job {JobId} because its durable lease was lost",
                workerName,
                state.Job.JobId);
        }
        finally
        {
            heartbeatStop.Cancel();
            try { await heartbeat; }
            catch (OperationCanceledException) when (heartbeatStop.IsCancellationRequested) { }
            CompleteJobRunAndReleaseAdmission(state, runStarted, activity);
            await state.DisposeLeaseDeadlineAsync();
        }
    }

    private void CompleteJobRunAndReleaseAdmission(
        ManagedJob state,
        long runStarted,
        AgentDiagnostics.DiagnosticActivity? activity)
    {
        var finalStatus = state.Job.Status;
        var elapsedMilliseconds = Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds;

        // Capacity settlement is authoritative and must happen before invoking any
        // observer-facing Activity or Meter callbacks.
        ReleaseAdmissionSlot(state);

        activity?.SetTag("agent.job.status", finalStatus.ToString());
        if (Volatile.Read(ref state.LeaseLost) == 0)
            activity?.SetStatus(finalStatus == AgentJobStatus.Failed ? ActivityStatusCode.Error : ActivityStatusCode.Ok);
        AgentDiagnostics.TryRecordJobRunCompletion(finalStatus, elapsedMilliseconds);
    }

    private static DurableLlmRunBudget CaptureDurableLlmRunBudget(
        ManagedJob state,
        AgentOptions agentOptions,
        RunAttemptLlmBudget? frozenLlmBudget = null)
    {
        var existing = state.DurableLlmRunBudget;
        if (existing is not null)
        {
            if (frozenLlmBudget is not null)
            {
                var authoritative = CreateFrozenDurableLlmRunBudget(frozenLlmBudget);
                if (existing != authoritative)
                {
                    throw new ActionJournalIntegrityException(
                        $"Durable job {state.Job.JobId} returned a frozen LLM budget that differs from the budget already captured by this worker execution.");
                }
            }
            return existing;
        }

        var captured = frozenLlmBudget is null
            ? CreateConfiguredDurableLlmRunBudget(agentOptions)
            : CreateFrozenDurableLlmRunBudget(frozenLlmBudget);
        state.DurableLlmRunBudget = captured;
        var committed = state.DurableLlmRunBudget ?? captured;
        if (committed != captured)
        {
            throw new ActionJournalIntegrityException(
                $"Durable job {state.Job.JobId} attempted to capture conflicting LLM budgets concurrently.");
        }
        return committed;
    }

    private static DurableLlmRunBudget CreateConfiguredDurableLlmRunBudget(AgentOptions agentOptions)
    {
        long maximumDimensionSum;
        try
        {
            maximumDimensionSum = checked(
                agentOptions.MaxInputTokensPerRun + agentOptions.MaxOutputTokensPerRun);
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException(
                "The durable LLM run token ceilings overflow the supported 64-bit accounting range.",
                exception);
        }

        if (agentOptions.MaxLlmCallsPerRun <= 0 ||
            agentOptions.MaxInputTokensPerRun <= 0 ||
            agentOptions.MaxOutputTokensPerRun <= 0 ||
            agentOptions.MaxTotalTokensPerRun <= 0 ||
            agentOptions.MaxTotalTokensPerRun > maximumDimensionSum)
        {
            throw new InvalidOperationException(
                "The durable LLM run dispatch and token ceilings are invalid.");
        }

        return new DurableLlmRunBudget(
            agentOptions.MaxLlmCallsPerRun,
            agentOptions.MaxInputTokensPerRun,
            agentOptions.MaxOutputTokensPerRun,
            agentOptions.MaxTotalTokensPerRun);
    }

    private static DurableLlmRunBudget CreateFrozenDurableLlmRunBudget(RunAttemptLlmBudget frozenLlmBudget)
    {
        long maximumDimensionSum;
        try
        {
            maximumDimensionSum = checked(
                frozenLlmBudget.MaxLlmInputTokens + frozenLlmBudget.MaxLlmOutputTokens);
        }
        catch (OverflowException)
        {
            throw new ActionJournalIntegrityException(
                "The SQL-authoritative durable LLM run token ceilings overflow the supported 64-bit accounting range.");
        }

        if (frozenLlmBudget.MaxLlmDispatches <= 0 ||
            frozenLlmBudget.MaxLlmInputTokens <= 0 ||
            frozenLlmBudget.MaxLlmOutputTokens <= 0 ||
            frozenLlmBudget.MaxLlmTotalTokens <= 0 ||
            frozenLlmBudget.MaxLlmTotalTokens > maximumDimensionSum)
        {
            throw new ActionJournalIntegrityException(
                "The SQL-authoritative durable LLM run dispatch and token ceilings are invalid.");
        }

        return new DurableLlmRunBudget(
            frozenLlmBudget.MaxLlmDispatches,
            frozenLlmBudget.MaxLlmInputTokens,
            frozenLlmBudget.MaxLlmOutputTokens,
            frozenLlmBudget.MaxLlmTotalTokens);
    }

    private async Task<PreparedRunExecution?> PrepareRunExecutionContextAsync(
        ManagedJob state,
        CancellationToken cancellationToken)
    {
        if (!_usesDurableRunIdentity) return null;

        var lease = state.Lease
            ?? throw new AgentJobLeaseLostException(state.Job.JobId, 0);
        var attemptNo = state.Job.Attempt;
        if (attemptNo <= 0)
        {
            throw new ActionJournalIntegrityException(
                $"Durable job snapshot {state.Job.JobId} has invalid Attempt={attemptNo}; execution is blocked until the snapshot is repaired.");
        }
        var runAttemptId = OperationIdentity.CreateRunAttemptId(state.Job.JobId, attemptNo);
        var runId = OperationIdentity.CreateRunId(state.Job.JobId, attemptNo);
        var inputHash = OperationIdentity.ComputeInputHash(new OperationInputEnvelope(
            "agent-run",
            MinimumOrchestratorProtocolVersion,
            state.Job.Request,
            new { CanonicalJsonVersion = CanonicalJsonV1.Version },
            new { DurableRunId = true }));

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var agentOptions = scope.ServiceProvider.GetRequiredService<AgentOptions>();
            var maxRunDurationSeconds = agentOptions.MaxRunDurationSeconds;
            var handle = await _actionJournalRepository!.PrepareRunAttemptAsync(
                new ActionJournalLease(
                    state.Job.JobId,
                    lease.LeaseOwner,
                    lease.FencingToken,
                    WorkerProtocolVersion,
                    OrchestratorProtocolVersion),
                new RunAttemptDefinition(
                    runAttemptId,
                    attemptNo,
                    runId,
                    inputHash,
                    MinimumOrchestratorProtocolVersion,
                    MinimumWorkerProtocolVersion,
                    WriterArtifactSchemaVersion: _writerArtifactIdentity.SchemaVersion,
                    WriterArtifactSha256: _writerArtifactIdentity.Sha256)
                {
                    MaxRunDurationSeconds = maxRunDurationSeconds
                },
                cancellationToken);
            CaptureDurableLlmRunBudget(state, agentOptions, handle.FrozenLlmBudget);
            return new PreparedRunExecution(
                CreateDurableRunExecutionContext(handle, state.Owner),
                handle.Status,
                handle.FinalizationTargetStatus);
        }
        catch (ActionJournalLeaseRejectedException exception)
        {
            var leaseLost = new AgentJobLeaseLostException(state.Job.JobId, lease.FencingToken);
            leaseLost.Data["ActionJournalError"] = exception.Message;
            throw leaseLost;
        }
    }

    private async Task<RunAttemptActionConvergence> ConvergeCurrentRunAttemptActionsAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        if (!_usesDurableRunIdentity)
            return new RunAttemptActionConvergence(0, 0, 0, 0, 0);

        var lease = state.Lease
            ?? throw new AgentJobLeaseLostException(state.Job.JobId, 0);
        try
        {
            return await _actionJournalRepository!.ConvergeRunAttemptActionsAsync(
                new ActionJournalLease(
                    state.Job.JobId,
                    lease.LeaseOwner,
                    lease.FencingToken,
                    WorkerProtocolVersion,
                    OrchestratorProtocolVersion),
                executionContext.RunAttemptId,
                cancellationToken);
        }
        catch (ActionJournalLeaseRejectedException exception)
        {
            var leaseLost = new AgentJobLeaseLostException(state.Job.JobId, lease.FencingToken);
            leaseLost.Data["ActionJournalError"] = exception.Message;
            throw leaseLost;
        }
    }

    private async Task<RunAttemptLlmOperationConvergence> ConvergeCurrentRunAttemptLlmOperationsAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        if (!_usesDurableRunIdentity)
            return new RunAttemptLlmOperationConvergence(0, 0, 0, 0, 0);

        var lease = state.Lease
            ?? throw new AgentJobLeaseLostException(state.Job.JobId, 0);
        try
        {
            return await _llmRunFinalizationStore!.ConvergeRunAttemptLlmOperationsAsync(
                new ActionJournalLease(
                    state.Job.JobId,
                    lease.LeaseOwner,
                    lease.FencingToken,
                    WorkerProtocolVersion,
                    OrchestratorProtocolVersion),
                executionContext.RunAttemptId,
                cancellationToken);
        }
        catch (ActionJournalLeaseRejectedException exception)
        {
            var leaseLost = new AgentJobLeaseLostException(state.Job.JobId, lease.FencingToken);
            leaseLost.Data["LlmFinalizationError"] = exception.Message;
            throw leaseLost;
        }
    }

    private async Task<RunAttemptDeveloperSessionConvergence> ConvergeCurrentRunAttemptDeveloperSessionsAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        if (!_usesDurableRunIdentity)
            return new RunAttemptDeveloperSessionConvergence(0, 0, 0, 0);

        var lease = state.Lease
            ?? throw new AgentJobLeaseLostException(state.Job.JobId, 0);
        try
        {
            return await _developerSessionRunFinalizationStore!.ConvergeRunAttemptDeveloperSessionsAsync(
                new ActionJournalLease(
                    state.Job.JobId,
                    lease.LeaseOwner,
                    lease.FencingToken,
                    WorkerProtocolVersion,
                    OrchestratorProtocolVersion),
                executionContext.RunAttemptId,
                cancellationToken);
        }
        catch (ActionJournalLeaseRejectedException exception)
        {
            var leaseLost = new AgentJobLeaseLostException(state.Job.JobId, lease.FencingToken);
            leaseLost.Data["DeveloperSessionFinalizationError"] = exception.Message;
            throw leaseLost;
        }
    }

    private async Task<RunAttemptHandle?> TransitionCurrentRunAttemptAsync(
        ManagedJob state,
        AgentRunExecutionContext? executionContext,
        RunAttemptStatus targetStatus,
        CancellationToken cancellationToken)
    {
        if (!_usesDurableRunIdentity) return null;
        if (state.Job.Attempt <= 0)
        {
            throw new ActionJournalIntegrityException(
                $"Durable job snapshot {state.Job.JobId} has invalid Attempt={state.Job.Attempt}; no stable RunAttempt can be addressed.");
        }

        var lease = state.Lease
            ?? throw new AgentJobLeaseLostException(state.Job.JobId, 0);
        var runAttemptId = executionContext?.RunAttemptId
            ?? OperationIdentity.CreateRunAttemptId(state.Job.JobId, state.Job.Attempt);
        try
        {
            return await _actionJournalRepository!.TransitionRunAttemptAsync(
                new ActionJournalLease(
                    state.Job.JobId,
                    lease.LeaseOwner,
                    lease.FencingToken,
                    WorkerProtocolVersion,
                    OrchestratorProtocolVersion),
                runAttemptId,
                new RunAttemptTransition(targetStatus),
                cancellationToken);
        }
        catch (ActionJournalLeaseRejectedException exception)
        {
            var leaseLost = new AgentJobLeaseLostException(state.Job.JobId, lease.FencingToken);
            leaseLost.Data["ActionJournalError"] = exception.Message;
            throw leaseLost;
        }
    }

    private async Task<RunAttemptHandle?> TransitionSettledCurrentRunAttemptAsync(
        ManagedJob state,
        RunAttemptStatus targetStatus,
        CancellationToken cancellationToken)
    {
        if (!_usesDurableRunIdentity)
        {
            return await TransitionCurrentRunAttemptAsync(
                state,
                executionContext: null,
                targetStatus,
                cancellationToken);
        }

        var executionContext = ResolveCurrentRunExecutionContext(state, executionContext: null);
        await BeginCurrentRunAttemptFinalizationAsync(
            state,
            executionContext,
            targetStatus,
            cancellationToken);
        try
        {
            return await TransitionCurrentRunAttemptAsync(
                state,
                executionContext,
                targetStatus,
                cancellationToken);
        }
        catch (AgentJobLeaseLostException)
        {
            throw;
        }
        catch (Exception exception) when (!RequiresManualRecovery(exception))
        {
            throw new RunAttemptFinalizationContinuationException(
                executionContext.RunAttemptId,
                targetStatus,
                exception);
        }
    }

    private async Task<RunAttemptHandle?> BeginCurrentRunAttemptFinalizationAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        RunAttemptStatus targetStatus,
        CancellationToken cancellationToken)
    {
        if (!_usesDurableRunIdentity) return null;
        var lease = state.Lease
            ?? throw new AgentJobLeaseLostException(state.Job.JobId, 0);
        try
        {
            return await _actionJournalRepository!.BeginRunAttemptFinalizationAsync(
                new ActionJournalLease(
                    state.Job.JobId,
                    lease.LeaseOwner,
                    lease.FencingToken,
                    WorkerProtocolVersion,
                    OrchestratorProtocolVersion),
                executionContext.RunAttemptId,
                new RunAttemptFinalization(targetStatus),
                cancellationToken);
        }
        catch (ActionJournalLeaseRejectedException exception)
        {
            var leaseLost = new AgentJobLeaseLostException(state.Job.JobId, lease.FencingToken);
            leaseLost.Data["ActionJournalError"] = exception.Message;
            throw leaseLost;
        }
    }

    private async Task<RunAttemptHandle?> ResumeCurrentRunFinalizationAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        RunAttemptStatus targetStatus,
        CancellationToken cancellationToken)
    {
        try
        {
            var actionConvergence = await ConvergeCurrentRunAttemptActionsAsync(
                state,
                executionContext,
                cancellationToken);
            var llmConvergence = await ConvergeCurrentRunAttemptLlmOperationsAsync(
                state,
                executionContext,
                cancellationToken);
            var developerSessionConvergence = await ConvergeCurrentRunAttemptDeveloperSessionsAsync(
                state,
                executionContext,
                cancellationToken);
            var actionRecoveryRequired = actionConvergence.RequiresManualRecovery(targetStatus);
            var llmRecoveryRequired = llmConvergence.RequiresManualRecovery(targetStatus);
            var developerSessionRecoveryRequired =
                developerSessionConvergence.RequiresManualRecovery(targetStatus);
            var childRecoveryRequired =
                actionRecoveryRequired || llmRecoveryRequired || developerSessionRecoveryRequired;
            if (childRecoveryRequired && targetStatus != RunAttemptStatus.ManualRecovery)
            {
                _logger.LogWarning(
                    "Run finalization for job {JobId}, run attempt {RunAttemptId} found unfinished durable children; escalating {TargetStatus} to ManualRecovery " +
                    "(actions: prepared={ActionPrepared}, dispatched={ActionDispatched}, observed={ActionObserved}, existingManual={ActionExistingManual}; " +
                    "llm: prepared={LlmPrepared}, dispatched={LlmDispatched}, rawObserved={LlmRawObserved}, existingManual={LlmExistingManual}; " +
                    "developerSessions: prepared={DeveloperPrepared}, materialized={DeveloperMaterialized}, existingManual={DeveloperExistingManual})",
                    state.Job.JobId,
                    executionContext.RunAttemptId,
                    targetStatus,
                    actionConvergence.PreparedFailedCount,
                    actionConvergence.DispatchedManualRecoveryCount,
                    actionConvergence.ObservedManualRecoveryCount,
                    actionConvergence.ExistingManualRecoveryCount,
                    llmConvergence.PreparedFailedCount,
                    llmConvergence.DispatchedManualRecoveryCount,
                    llmConvergence.RawObservedManualRecoveryCount,
                    llmConvergence.ExistingManualRecoveryCount,
                    developerSessionConvergence.PreparedAbortedCount,
                    developerSessionConvergence.MaterializedManualRecoveryCount,
                    developerSessionConvergence.ExistingManualRecoveryCount);
                await BeginCurrentRunAttemptFinalizationAsync(
                    state,
                    executionContext,
                    RunAttemptStatus.ManualRecovery,
                    cancellationToken);
            }

            var effectiveTarget = childRecoveryRequired
                ? RunAttemptStatus.ManualRecovery
                : targetStatus;
            var convergenceQuarantineReason = (
                actionRecoveryRequired,
                llmRecoveryRequired,
                developerSessionRecoveryRequired) switch
            {
                (true, false, false) => "run-finalization-action-convergence",
                (false, true, false) => "run-finalization-llm-convergence",
                (false, false, true) => "run-finalization-developer-session-convergence",
                (false, false, false) => "run-finalization-manual-recovery",
                _ => "run-finalization-child-convergence"
            };
            var workspaceResult = effectiveTarget == RunAttemptStatus.ManualRecovery
                ? await QuarantineCurrentRunWorkspaceAsync(
                    state,
                    executionContext,
                    convergenceQuarantineReason,
                    cancellationToken)
                : await FinalizeCurrentRunWorkspaceAsync(
                    state,
                    executionContext,
                    cancellationToken);
            if (effectiveTarget == RunAttemptStatus.ManualRecovery)
            {
                return await TransitionCurrentRunAttemptAsync(
                    state,
                    executionContext,
                    RunAttemptStatus.ManualRecovery,
                    cancellationToken);
            }
            if (workspaceResult == WorkspaceRunFinalizationResult.ManualRecovery)
            {
                await BeginCurrentRunAttemptFinalizationAsync(
                    state,
                    executionContext,
                    RunAttemptStatus.ManualRecovery,
                    cancellationToken);
                return await TransitionCurrentRunAttemptAsync(
                    state,
                    executionContext,
                    RunAttemptStatus.ManualRecovery,
                    cancellationToken);
            }

            return await TransitionCurrentRunAttemptAsync(
                state,
                executionContext,
                targetStatus,
                cancellationToken);
        }
        catch (AgentJobLeaseLostException)
        {
            throw;
        }
        catch (WorkspaceCheckpointConcurrencyException exception)
        {
            var leaseLost = new AgentJobLeaseLostException(
                state.Job.JobId,
                state.Lease?.FencingToken ?? 0);
            leaseLost.Data["WorkspaceCheckpointError"] = exception.Message;
            throw leaseLost;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref state.LeaseLost) == 1)
        {
            throw new AgentJobLeaseLostException(
                state.Job.JobId,
                state.Lease?.FencingToken ?? 0);
        }
        catch (Exception exception) when (RequiresManualRecovery(exception))
        {
            var recoveryTarget = targetStatus;
            try
            {
                // Freeze the one-way ManualRecovery escalation before quarantine. If the physical
                // quarantine is interrupted, takeover must retry quarantine rather than accidentally
                // resume the original success/failure target.
                await BeginCurrentRunAttemptFinalizationAsync(
                    state,
                    executionContext,
                    RunAttemptStatus.ManualRecovery,
                    CancellationToken.None);
                recoveryTarget = RunAttemptStatus.ManualRecovery;
                await QuarantineCurrentRunWorkspaceAsync(
                    state,
                    executionContext,
                    "run-finalization-integrity-failure",
                    CancellationToken.None);
                return await TransitionCurrentRunAttemptAsync(
                    state,
                    executionContext,
                    RunAttemptStatus.ManualRecovery,
                    CancellationToken.None);
            }
            catch (AgentJobLeaseLostException)
            {
                throw;
            }
            catch (Exception quarantineFailure)
            {
                await ScheduleRunFinalizationRecoveryAsync(
                    state,
                    executionContext,
                    recoveryTarget,
                    new AggregateException(
                        "Run finalization integrity failure could not be durably quarantined.",
                        exception,
                        quarantineFailure),
                    forceReleaseLease: cancellationToken.IsCancellationRequested);
                return null;
            }
        }
        catch (Exception exception)
        {
            await ScheduleRunFinalizationRecoveryAsync(
                state,
                executionContext,
                targetStatus,
                exception,
                forceReleaseLease: cancellationToken.IsCancellationRequested);
            return null;
        }
    }

    private async Task<WorkspaceRunFinalizationResult> FinalizeCurrentRunWorkspaceAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        var lease = state.Lease
            ?? throw new AgentJobLeaseLostException(state.Job.JobId, 0);
        using var scope = _scopeFactory.CreateScope();
        var workspaces = scope.ServiceProvider.GetRequiredService<IWorkspaceManager>();
        var agentOptions = scope.ServiceProvider.GetRequiredService<AgentOptions>();
        var runBudget = CaptureDurableLlmRunBudget(state, agentOptions);
        return await workspaces.FinalizeRunWorkspaceAsync(
            executionContext,
            new AgentJournalExecutionLease(
                state.Job.JobId,
                executionContext.RunId,
                executionContext.RunAttemptId,
                executionContext.AttemptNo,
                lease.LeaseOwner,
                lease.FencingToken,
                WorkerProtocolVersion,
                OrchestratorProtocolVersion,
                MaxLlmDispatches: runBudget.MaxLlmDispatches,
                MaxLlmInputTokens: runBudget.MaxLlmInputTokens,
                MaxLlmOutputTokens: runBudget.MaxLlmOutputTokens,
                MaxLlmTotalTokens: runBudget.MaxLlmTotalTokens),
            cancellationToken);
    }

    private async Task<WorkspaceRunFinalizationResult> QuarantineCurrentRunWorkspaceAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        string reasonCode,
        CancellationToken cancellationToken)
    {
        var lease = state.Lease
            ?? throw new AgentJobLeaseLostException(state.Job.JobId, 0);
        using var scope = _scopeFactory.CreateScope();
        var workspaces = scope.ServiceProvider.GetRequiredService<IWorkspaceManager>();
        var agentOptions = scope.ServiceProvider.GetRequiredService<AgentOptions>();
        var runBudget = CaptureDurableLlmRunBudget(state, agentOptions);
        return await workspaces.QuarantineRunWorkspaceAsync(
            executionContext,
            new AgentJournalExecutionLease(
                state.Job.JobId,
                executionContext.RunId,
                executionContext.RunAttemptId,
                executionContext.AttemptNo,
                lease.LeaseOwner,
                lease.FencingToken,
                WorkerProtocolVersion,
                OrchestratorProtocolVersion,
                MaxLlmDispatches: runBudget.MaxLlmDispatches,
                MaxLlmInputTokens: runBudget.MaxLlmInputTokens,
                MaxLlmOutputTokens: runBudget.MaxLlmOutputTokens,
                MaxLlmTotalTokens: runBudget.MaxLlmTotalTokens),
            reasonCode,
            cancellationToken);
    }

    private async Task ScheduleRunFinalizationRecoveryAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        RunAttemptStatus targetStatus,
        Exception exception,
        bool forceReleaseLease)
    {
        var message =
            $"RunAttempt 已冻结 {targetStatus} 终态，但工作区 finalization 尚未完成；" +
            "任务保持 Running，并将在新 fencing lease 下继续清理，不会重新执行 Orchestrator。";
        _logger.LogWarning(
            exception,
            "Run finalization for job {JobId}, run attempt {RunAttemptId}, target {TargetStatus} was interrupted; preserving the frozen target for takeover",
            state.Job.JobId,
            executionContext.RunAttemptId,
            targetStatus);
        lock (state.SyncRoot)
        {
            state.Job.Status = AgentJobStatus.Running;
            state.Job.RunStatus = AgentRunStatus.Integrating;
            state.Job.WaitState = null;
            state.Job.CompletedAt = null;
            state.Job.FailureReason = null;
            state.Job.FailureCode = null;
            state.Job.RetryAfterSeconds = null;
            state.Job.CurrentMessage = message;
        }
        AppendProgressInMemory(state, new AgentRunProgress
        {
            RunId = executionContext.RunId,
            Status = AgentRunStatus.Integrating,
            EventType = "job.run-finalization-recovery-scheduled",
            Message = message
        });
        await PersistRunFinalizationSnapshotAsync(
            state,
            executionContext,
            targetStatus,
            CancellationToken.None,
            forceReleaseLease);
        _ = AgentDiagnostics.TryRecordRunFinalizationRecovery(targetStatus.ToString());
    }
    private async Task ReconcileTerminalRunAttemptAsync(
        ManagedJob state,
        PreparedRunExecution preparedRun,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        string message;
        string eventType;
        lock (state.SyncRoot)
        {
            var cancellationAcknowledgement =
                preparedRun.Status == RunAttemptStatus.Cancelled && state.Job.CancellationRequested;
            AgentRunResult? result = null;
            if (!cancellationAcknowledgement)
            {
                result = state.Job.Result ?? new AgentRunResult
                {
                    RunId = preparedRun.ExecutionContext.RunId,
                    ConversationId = state.Job.Request.ConversationId ?? Guid.Empty
                };
                result.RunId = preparedRun.ExecutionContext.RunId;
                result.CompletedAt ??= now;
                state.Job.Result = result;
                state.Job.CompletedAt ??= result.CompletedAt;
            }
            else
            {
                // A takeover that observes an already-terminal cancelled RunAttempt must settle
                // the same cancellation receipt shape as the worker that handled cancellation
                // directly: no result payload and one final job.cancelled event.
                state.Job.Result = null;
                state.Job.CompletedAt ??= now;
            }

            switch (preparedRun.Status)
            {
                case RunAttemptStatus.Succeeded:
                    result!.Status = AgentRunStatus.Succeeded;
                    result.FailureReason = null;
                    result.FailureCode = null;
                    result.RetryAfterSeconds = null;
                    state.Job.Status = AgentJobStatus.Succeeded;
                    state.Job.RunStatus = AgentRunStatus.Succeeded;
                    state.Job.FailureReason = null;
                    state.Job.FailureCode = null;
                    state.Job.RetryAfterSeconds = null;
                    message = "检测到已持久化成功的 RunAttempt；已完成 Job 终态对账，未重新执行 Orchestrator。";
                    eventType = "job.run-attempt-reconciled";
                    break;
                case RunAttemptStatus.Cancelled:
                    state.Job.Status = AgentJobStatus.Cancelled;
                    state.Job.RunStatus = AgentRunStatus.Cancelled;
                    state.Job.FailureCode = null;
                    state.Job.RetryAfterSeconds = null;
                    if (cancellationAcknowledgement)
                    {
                        state.Job.FailureReason ??= "后台任务已取消。";
                        message = "检测到已持久化取消的 RunAttempt；已确认 durable cancellation，未重新执行 Orchestrator。";
                        eventType = "job.cancelled";
                    }
                    else
                    {
                        result!.Status = AgentRunStatus.Cancelled;
                        result.FailureReason ??= "RunAttempt 已持久化为取消状态。";
                        result.FailureCode = null;
                        result.RetryAfterSeconds = null;
                        state.Job.FailureReason = result.FailureReason;
                        message = "检测到已持久化取消的 RunAttempt；已完成 Job 终态对账，未重新执行 Orchestrator。";
                        eventType = "job.run-attempt-reconciled";
                    }
                    break;
                case RunAttemptStatus.Failed:
                    result!.Status = AgentRunStatus.Failed;
                    result.FailureReason ??= "RunAttempt 已持久化为失败状态。";
                    state.Job.Status = AgentJobStatus.Failed;
                    state.Job.RunStatus = AgentRunStatus.Failed;
                    state.Job.FailureReason = result.FailureReason;
                    state.Job.FailureCode = result.FailureCode;
                    state.Job.RetryAfterSeconds = result.RetryAfterSeconds;
                    message = "检测到已持久化失败的 RunAttempt；已完成 Job 终态对账，未重新执行 Orchestrator。";
                    eventType = "job.run-attempt-reconciled";
                    break;
                case RunAttemptStatus.ManualRecovery:
                    result!.Status = AgentRunStatus.Failed;
                    if (string.IsNullOrWhiteSpace(result.FailureReason))
                    {
                        result.FailureReason = "RunAttempt 处于 ManualRecovery，禁止自动重放。";
                    }
                    else if (!result.FailureReason.Contains("ManualRecovery", StringComparison.OrdinalIgnoreCase))
                    {
                        result.FailureReason =
                            "ManualRecovery required; automatic replay is blocked. " + result.FailureReason;
                    }
                    result.FailureCode = null;
                    result.RetryAfterSeconds = null;
                    state.Job.Status = AgentJobStatus.Failed;
                    state.Job.RunStatus = AgentRunStatus.Failed;
                    state.Job.FailureReason = result.FailureReason;
                    state.Job.FailureCode = null;
                    state.Job.RetryAfterSeconds = null;
                    message = "检测到 RunAttempt 处于 ManualRecovery；已停止自动重放并要求人工核对。";
                    eventType = ManualRecoveryEventType;
                    break;
                default:
                    throw new ActionJournalIntegrityException(
                        $"Cannot reconcile non-terminal RunAttempt status {preparedRun.Status}.");
            }

            state.Job.WaitState = null;
            state.Job.CurrentMessage = message;
        }

        await AppendTerminalProgressAsync(
            state,
            preparedRun.ExecutionContext,
            preparedRun.Status,
            new AgentRunProgress
            {
                RunId = preparedRun.ExecutionContext.RunId,
                Status = state.Job.RunStatus,
                EventType = eventType,
                Message = message,
                FailureCode = state.Job.FailureCode,
                RetryAfterSeconds = state.Job.RetryAfterSeconds
            },
            cancellationToken);
        _ = AgentDiagnostics.TryRecordRunAttemptSnapshotReconciliation(preparedRun.Status.ToString());
    }

    private async Task ScheduleDeveloperReceiptSigningRecoveryAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        int recoveryAttempt;
        lock (state.SyncRoot)
        {
            if (state.Job.DeveloperReceiptSigningRecoveryCount < 0)
            {
                throw new ActionJournalIntegrityException(
                    $"Durable job snapshot {state.Job.JobId} has invalid " +
                    $"DeveloperReceiptSigningRecoveryCount={state.Job.DeveloperReceiptSigningRecoveryCount}.");
            }
            recoveryAttempt = checked(state.Job.DeveloperReceiptSigningRecoveryCount + 1);
            state.Job.DeveloperReceiptSigningRecoveryCount = recoveryAttempt;
            state.Job.NextAttemptAt = null;
        }

        _ = AgentDiagnostics.TryRecordDeveloperReceiptSigningRecovery();
        if (recoveryAttempt > _options.DeveloperReceiptSigningRecoveryMaxAttempts)
        {
            var exhausted = new DeveloperReceiptSigningRecoveryExhaustedException(
                recoveryAttempt,
                _options.DeveloperReceiptSigningRecoveryMaxAttempts);
            var exhaustedMessage =
                "Developer receipt 签名能力连续不可用，已超过自动恢复上限 " +
                $"({_options.DeveloperReceiptSigningRecoveryMaxAttempts})；任务已转入 ManualRecovery，禁止继续自动重放。";
            TryLog(() => _logger.LogError(
                "Developer receipt signing recovery exhausted for durable job {JobId}, run attempt {RunAttemptId}, observed failure {RecoveryAttempt}; automatic replay is blocked",
                state.Job.JobId,
                executionContext.RunAttemptId,
                recoveryAttempt));
            _ = AgentDiagnostics.TryRecordDeveloperReceiptSigningRecoveryExhausted();
            lock (state.SyncRoot)
            {
                state.Job.Status = AgentJobStatus.Running;
                state.Job.RunStatus = AgentRunStatus.Planning;
                state.Job.WaitState = null;
                state.Job.CompletedAt = null;
                state.Job.FailureReason = null;
                state.Job.FailureCode = null;
                state.Job.RetryAfterSeconds = null;
                state.Job.CurrentMessage = exhaustedMessage;
            }
            await AppendProgressAsync(state, new AgentRunProgress
            {
                RunId = executionContext.RunId,
                Status = AgentRunStatus.Planning,
                EventType = "job.developer-receipt-signing-recovery-exhausted",
                Message = exhaustedMessage,
                Attempt = recoveryAttempt
            }, cancellationToken);
            await CompleteFailedJobAsync(
                state,
                executionContext,
                exhausted,
                manualRecovery: true,
                cancellationToken);
            return;
        }

        var delay = _developerReceiptSigningRecoveryBackoff.GetDelay(recoveryAttempt);
        var nextAttemptAt = _timeProvider.GetUtcNow() + delay;
        var message =
            "Developer receipt 签名能力暂时不可用；durable RunAttempt 与 Prepared step 已保留。" +
            $"第 {recoveryAttempt}/{_options.DeveloperReceiptSigningRecoveryMaxAttempts} 次自动恢复将在不少于 " +
            $"{Math.Ceiling(delay.TotalSeconds):0} 秒后由持有新 fencing token 的 Worker 继续。";

        TryLog(() => _logger.LogWarning(
            "Developer receipt signing is unavailable for durable job {JobId}, run attempt {RunAttemptId}; scheduling fenced recovery attempt {RecoveryAttempt}/{MaximumAttempts} after {DelayMilliseconds} ms",
            state.Job.JobId,
            executionContext.RunAttemptId,
            recoveryAttempt,
            _options.DeveloperReceiptSigningRecoveryMaxAttempts,
            delay.TotalMilliseconds));
        _ = AgentDiagnostics.TryRecordDeveloperReceiptSigningRecoveryDelay(
            delay.TotalMilliseconds,
            recoveryAttempt);

        lock (state.SyncRoot)
        {
            state.Job.Status = AgentJobStatus.Running;
            state.Job.RunStatus = AgentRunStatus.Planning;
            state.Job.WaitState = null;
            state.Job.CompletedAt = null;
            state.Job.FailureReason = null;
            state.Job.FailureCode = null;
            state.Job.RetryAfterSeconds = null;
            state.Job.NextAttemptAt = nextAttemptAt;
            state.Job.CurrentMessage = message;
        }
        AppendProgressInMemory(state, new AgentRunProgress
        {
            RunId = executionContext.RunId,
            Status = AgentRunStatus.Planning,
            EventType = "job.developer-receipt-signing-recovery-scheduled",
            Message = message,
            Attempt = recoveryAttempt
        });
        await PersistAsync(
            state,
            cancellationToken,
            forceReleaseLease: true);
    }

    private async Task ScheduleSourceMutationLeaseRecoveryAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        ProjectLockLeaseLostException exception,
        CancellationToken cancellationToken)
    {
        int recoveryAttempt;
        lock (state.SyncRoot)
        {
            if (state.Job.SourceLeaseRecoveryCount < 0)
            {
                throw new ActionJournalIntegrityException(
                    $"Durable job snapshot {state.Job.JobId} has invalid SourceLeaseRecoveryCount={state.Job.SourceLeaseRecoveryCount}.");
            }
            recoveryAttempt = checked(state.Job.SourceLeaseRecoveryCount + 1);
            state.Job.SourceLeaseRecoveryCount = recoveryAttempt;
            state.Job.NextAttemptAt = null;
        }

        AgentDiagnostics.SourceMutationLeaseRecoveries.Add(1);
        if (recoveryAttempt > _options.SourceLeaseRecoveryMaxAttempts)
        {
            var exhausted = new SourceLeaseRecoveryExhaustedException(
                state.Job.JobId,
                executionContext.RunAttemptId,
                recoveryAttempt,
                _options.SourceLeaseRecoveryMaxAttempts,
                exception);
            var exhaustedMessage =
                $"源代码变更租约连续丢失，已超过自动恢复上限 " +
                $"({_options.SourceLeaseRecoveryMaxAttempts})；任务已转入 ManualRecovery，禁止继续自动重放。";
            _logger.LogError(
                exhausted,
                "Source mutation lease recovery exhausted for durable job {JobId}, run attempt {RunAttemptId}, observed loss {RecoveryAttempt}; automatic replay is blocked",
                state.Job.JobId,
                executionContext.RunAttemptId,
                recoveryAttempt);
            AgentDiagnostics.SourceMutationLeaseRecoveryExhausted.Add(1);
            lock (state.SyncRoot)
            {
                state.Job.Status = AgentJobStatus.Running;
                state.Job.RunStatus = AgentRunStatus.Integrating;
                state.Job.WaitState = null;
                state.Job.CompletedAt = null;
                state.Job.FailureReason = null;
                state.Job.FailureCode = null;
                state.Job.RetryAfterSeconds = null;
                state.Job.CurrentMessage = exhaustedMessage;
            }
            await AppendProgressAsync(state, new AgentRunProgress
            {
                RunId = executionContext.RunId,
                Status = AgentRunStatus.Integrating,
                EventType = "job.source-lease-recovery-exhausted",
                Message = exhaustedMessage,
                Attempt = recoveryAttempt
            }, cancellationToken);
            await CompleteFailedJobAsync(
                state,
                executionContext,
                exhausted,
                manualRecovery: true,
                cancellationToken);
            return;
        }

        var delay = _sourceLeaseRecoveryBackoff.GetDelay(recoveryAttempt);
        var nextAttemptAt = DateTimeOffset.UtcNow + delay;
        var message =
            $"源代码变更租约已丢失；durable source-integration journal 与当前 RunAttempt 已保留。" +
            $"第 {recoveryAttempt}/{_options.SourceLeaseRecoveryMaxAttempts} 次自动恢复将在不少于 " +
            $"{Math.Ceiling(delay.TotalSeconds):0} 秒后由持有新 fencing token 的 Worker 继续。";
        _logger.LogWarning(
            exception,
            "Source mutation lease was lost for durable job {JobId}, run attempt {RunAttemptId}; scheduling fenced recovery attempt {RecoveryAttempt}/{MaximumAttempts} after {DelayMilliseconds} ms",
            state.Job.JobId,
            executionContext.RunAttemptId,
            recoveryAttempt,
            _options.SourceLeaseRecoveryMaxAttempts,
            delay.TotalMilliseconds);
        AgentDiagnostics.SourceMutationLeaseRecoveryDelayMilliseconds.Record(
            delay.TotalMilliseconds,
            new KeyValuePair<string, object?>("attempt", recoveryAttempt));

        lock (state.SyncRoot)
        {
            state.Job.Status = AgentJobStatus.Running;
            state.Job.RunStatus = AgentRunStatus.Integrating;
            state.Job.WaitState = null;
            state.Job.CompletedAt = null;
            state.Job.FailureReason = null;
            state.Job.FailureCode = null;
            state.Job.RetryAfterSeconds = null;
            state.Job.NextAttemptAt = nextAttemptAt;
            state.Job.CurrentMessage = message;
        }
        AppendProgressInMemory(state, new AgentRunProgress
        {
            RunId = executionContext.RunId,
            Status = AgentRunStatus.Integrating,
            EventType = "job.source-lease-recovery-scheduled",
            Message = message,
            Attempt = recoveryAttempt
        });
        await PersistAsync(
            state,
            cancellationToken,
            forceReleaseLease: true);
    }
    private static void MarkV2ApprovalRecoveryRequired(
        ApprovalCheckpoint? checkpoint,
        DateTimeOffset decidedAt)
    {
        if (checkpoint is not { RetainedBranchContractVersion: 2, Decision: null }) return;

        checkpoint.Decision = "recovery-required";
        checkpoint.DecidedAt = decidedAt;
    }

    private async Task CompleteFailedJobAsync(
        ManagedJob state,
        AgentRunExecutionContext? executionContext,
        Exception exception,
        bool manualRecovery,
        CancellationToken cancellationToken)
    {
        var failure = exception;
        ApprovalCheckpoint? preservedApproval;
        lock (state.SyncRoot)
        {
            preservedApproval = state.Job.Result?.Approval is { } approval
                ? Clone(approval)
                : null;
        }
        var projectedRevisionExhaustion = FindSourceIntegrationRevisionExhaustion(exception);
        var requiresManualRecovery =
            manualRecovery || projectedRevisionExhaustion is not null || state.Job.Attempt <= 0;
        if (requiresManualRecovery)
        {
            MarkV2ApprovalRecoveryRequired(preservedApproval, DateTimeOffset.UtcNow);
        }
        var durableExecutionContext = executionContext;
        RunAttemptHandle? terminalRun = null;
        var projectedOverload = !requiresManualRecovery && projectedRevisionExhaustion is null
            ? exception as AgentPromptMemoryAdmissionRejectedException
            : null;
        if (_usesDurableRunIdentity && state.Job.Attempt > 0)
        {
            durableExecutionContext = ResolveCurrentRunExecutionContext(state, executionContext);
            var targetStatus = requiresManualRecovery
                ? RunAttemptStatus.ManualRecovery
                : RunAttemptStatus.Failed;
            try
            {
                await BeginCurrentRunAttemptFinalizationAsync(
                    state,
                    durableExecutionContext,
                    targetStatus,
                    cancellationToken);
                lock (state.SyncRoot)
                {
                    state.Job.Result = new AgentRunResult
                    {
                        RunId = durableExecutionContext.RunId,
                        ConversationId = state.Job.Request.ConversationId ?? Guid.Empty,
                        Status = AgentRunStatus.Failed,
                        FailureReason = projectedRevisionExhaustion is not null
                            ? SourceIntegrationRevisionExhaustedException.PublicMessage
                            : projectedOverload?.PublicMessage ?? failure.Message,
                        FailureCode = projectedRevisionExhaustion is not null
                            ? SourceIntegrationRevisionExhaustedException.FailureCode
                            : projectedOverload?.FailureCode,
                        RetryAfterSeconds = projectedRevisionExhaustion is not null
                            ? null
                            : projectedOverload?.RetryAfterSeconds,
                        CompletedAt = null,
                        Approval = preservedApproval is null ? null : Clone(preservedApproval)
                    };
                    state.Job.Status = AgentJobStatus.Running;
                    state.Job.RunStatus = AgentRunStatus.Integrating;
                    state.Job.WaitState = null;
                    state.Job.CompletedAt = null;
                    state.Job.FailureReason = null;
                    state.Job.FailureCode = null;
                    state.Job.RetryAfterSeconds = null;
                    state.Job.CurrentMessage =
                        $"RunAttempt 已冻结 {targetStatus} 终态；正在完成受 fencing 保护的工作区 finalization。";
                }
                await AppendRunFinalizationProgressAsync(
                    state,
                    durableExecutionContext,
                    targetStatus,
                    new AgentRunProgress
                    {
                        RunId = durableExecutionContext.RunId,
                        Status = AgentRunStatus.Integrating,
                        EventType = "job.run-finalization-started",
                        Message = state.Job.CurrentMessage
                    },
                    cancellationToken);

                terminalRun = await ResumeCurrentRunFinalizationAsync(
                    state,
                    durableExecutionContext,
                    targetStatus,
                    cancellationToken);
                if (terminalRun is null) return;
                requiresManualRecovery = terminalRun.Status == RunAttemptStatus.ManualRecovery;
            }
            catch (AgentJobLeaseLostException)
            {
                throw;
            }
            catch (Exception finalizationFailure) when (
                targetStatus != RunAttemptStatus.ManualRecovery &&
                RequiresManualRecovery(finalizationFailure))
            {
                failure = new AggregateException(
                    "RunAttempt failure finalization required ManualRecovery.",
                    exception,
                    finalizationFailure);
                requiresManualRecovery = true;
                await BeginCurrentRunAttemptFinalizationAsync(
                    state,
                    durableExecutionContext,
                    RunAttemptStatus.ManualRecovery,
                    cancellationToken);
                terminalRun = await ResumeCurrentRunFinalizationAsync(
                    state,
                    durableExecutionContext,
                    RunAttemptStatus.ManualRecovery,
                    cancellationToken);
                if (terminalRun is null) return;
            }
        }

        if (requiresManualRecovery)
        {
            // Finalization can escalate an initially ordinary failure. Preserve the same
            // fail-closed approval outcome in the terminal job projection without
            // overwriting an already durable approved/rejected decision.
            MarkV2ApprovalRecoveryRequired(preservedApproval, DateTimeOffset.UtcNow);
        }

        // Diagnostic failures must not strand terminal job publication after finalization.
        TryLog(() => _logger.LogError(failure, "Background agent job {JobId} failed", state.Job.JobId));
        var completedAt = DateTimeOffset.UtcNow;
        projectedRevisionExhaustion = FindSourceIntegrationRevisionExhaustion(failure);
        projectedOverload = !requiresManualRecovery && projectedRevisionExhaustion is null
            ? exception as AgentPromptMemoryAdmissionRejectedException
            : null;
        var projectedFailureCode = projectedRevisionExhaustion is not null
            ? SourceIntegrationRevisionExhaustedException.FailureCode
            : projectedOverload?.FailureCode;
        var projectedRetryAfterSeconds = projectedRevisionExhaustion is not null
            ? null
            : projectedOverload?.RetryAfterSeconds;
        var message = projectedRevisionExhaustion is not null
            ? "ManualRecovery required; automatic replay is blocked. " +
              SourceIntegrationRevisionExhaustedException.PublicMessage
            : requiresManualRecovery
                ? "ManualRecovery required; automatic replay is blocked. " + failure.Message
                : projectedOverload?.PublicMessage ?? failure.Message;
        lock (state.SyncRoot)
        {
            var failedResult = new AgentRunResult
            {
                RunId = durableExecutionContext?.RunId ?? Guid.NewGuid(),
                ConversationId = state.Job.Request.ConversationId ?? Guid.Empty,
                Status = AgentRunStatus.Failed,
                FailureReason = message,
                FailureCode = projectedFailureCode,
                RetryAfterSeconds = projectedRetryAfterSeconds,
                CompletedAt = completedAt,
                Approval = preservedApproval is null ? null : Clone(preservedApproval)
            };
            state.Job.Status = AgentJobStatus.Failed;
            state.Job.RunStatus = AgentRunStatus.Failed;
            state.Job.NextAttemptAt = null;
            state.Job.WaitState = null;
            state.Job.CompletedAt = completedAt;
            state.Job.FailureReason = message;
            state.Job.FailureCode = projectedFailureCode;
            state.Job.RetryAfterSeconds = projectedRetryAfterSeconds;
            state.Job.CurrentMessage = message;
            state.Job.Result = failedResult;
        }
        if (projectedOverload is not null)
            _ = AgentDiagnostics.TryRecordRunOverloadProjection("durable", projectedOverload.Failure);
        var progress = new AgentRunProgress
        {
            RunId = durableExecutionContext?.RunId,
            Status = AgentRunStatus.Failed,
            EventType = requiresManualRecovery ? ManualRecoveryEventType : "job.failed",
            Message = message,
            FailureCode = projectedFailureCode,
            RetryAfterSeconds = projectedRetryAfterSeconds
        };
        if (durableExecutionContext is null || terminalRun is null)
            await AppendProgressAsync(state, progress, cancellationToken);
        else
            await AppendTerminalProgressAsync(
                state,
                durableExecutionContext,
                terminalRun.Status,
                progress,
                cancellationToken);
    }

    private static AgentRunExecutionContext CreateDurableRunExecutionContext(
        RunAttemptHandle handle,
        AgentResourceOwner owner)
    {
        if (handle.StartedAt is null ||
            handle.DeadlineAt is null ||
            handle.MaxRunDurationSeconds is null ||
            handle.ServerNow is null)
        {
            throw new ActionJournalIntegrityException(
                $"Durable RunAttempt {handle.RunAttemptId} did not return its SQL-authoritative start, deadline, original duration, and server-time snapshot.");
        }

        var startedAt = handle.StartedAt.Value;
        var deadlineAt = handle.DeadlineAt.Value;
        var serverNow = handle.ServerNow.Value;
        var maxRunDurationSeconds = handle.MaxRunDurationSeconds.Value;
        if (startedAt.Offset != TimeSpan.Zero ||
            deadlineAt.Offset != TimeSpan.Zero ||
            serverNow.Offset != TimeSpan.Zero)
        {
            throw new ActionJournalIntegrityException(
                $"Durable RunAttempt {handle.RunAttemptId} returned a non-UTC SQL deadline snapshot.");
        }
        if (maxRunDurationSeconds is < 1 or > 604_800 ||
            deadlineAt - startedAt != TimeSpan.FromSeconds(maxRunDurationSeconds))
        {
            throw new ActionJournalIntegrityException(
                $"Durable RunAttempt {handle.RunAttemptId} returned an invalid frozen wall-clock budget.");
        }

        var remainingRunDuration = deadlineAt - serverNow;
        if (remainingRunDuration > TimeSpan.FromSeconds(maxRunDurationSeconds))
        {
            throw new ActionJournalIntegrityException(
                $"Durable RunAttempt {handle.RunAttemptId} returned a server-time snapshot before its frozen start time.");
        }

        return new AgentRunExecutionContext(handle.RunId, handle.RunAttemptId, handle.AttemptNo)
        {
            DeadlineAtUtc = deadlineAt,
            RemainingRunDuration = remainingRunDuration,
            MaxRunDurationSeconds = maxRunDurationSeconds,
            DeferWorkspaceCleanupToHost = true,
            Owner = owner
        };
    }

    private static AgentRunExecutionContext ResolveCurrentRunExecutionContext(
        ManagedJob state,
        AgentRunExecutionContext? executionContext)
    {
        if (executionContext is not null) return executionContext;
        if (state.Job.Attempt <= 0)
        {
            throw new ActionJournalIntegrityException(
                $"Durable job snapshot {state.Job.JobId} has invalid Attempt={state.Job.Attempt}; no stable RunAttempt can be addressed.");
        }

        return new AgentRunExecutionContext(
            OperationIdentity.CreateRunId(state.Job.JobId, state.Job.Attempt),
            OperationIdentity.CreateRunAttemptId(state.Job.JobId, state.Job.Attempt),
            state.Job.Attempt)
        {
            DeferWorkspaceCleanupToHost = true,
            Owner = state.Owner
        };
    }

    private static RunAttemptStatus? MapRunAttemptOutcome(AgentRunStatus status) => status switch
    {
        AgentRunStatus.Succeeded => RunAttemptStatus.Succeeded,
        AgentRunStatus.AwaitingApproval => null,
        AgentRunStatus.Cancelled => RunAttemptStatus.Cancelled,
        AgentRunStatus.Failed or AgentRunStatus.TimedOut or AgentRunStatus.MaxIterationsExceeded => RunAttemptStatus.Failed,
        _ => throw new ActionJournalIntegrityException(
            $"Orchestrator returned non-terminal status {status} as its final result.")
    };

    private static bool IsManualRecoveryEvent(string eventType) =>
        string.Equals(eventType, ManualRecoveryEventType, StringComparison.Ordinal) ||
        string.Equals(eventType, ApprovalManualRecoveryEventType, StringComparison.Ordinal);

    private static SourceIntegrationRevisionExhaustedException? FindSourceIntegrationRevisionExhaustion(
        Exception exception)
    {
        var pending = new Stack<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        visited.Add(exception);
        pending.Push(exception);
        while (pending.TryPop(out var current))
        {
            if (current is SourceIntegrationRevisionExhaustedException exhausted)
                return exhausted;

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (visited.Add(inner)) pending.Push(inner);
                }
            }
            else if (current.InnerException is { } inner && visited.Add(inner))
            {
                pending.Push(inner);
            }
        }
        return null;
    }

    private static bool RequiresManualRecovery(Exception exception)
    {
        var pending = new Stack<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        visited.Add(exception);
        pending.Push(exception);
        while (pending.TryPop(out var current))
        {
            // Terminal approval rejection remains a non-recovery leaf, even though it derives
            // from DurableOperationException. It must not suppress an unrelated aggregate cause.
            if (current is DurableCommandApprovalRejectedException) continue;
            if (current is ActionJournalDeterminismException or ActionJournalIntegrityException
                or ActionJournalVersionIncompatibilityException or DurableOperationException
                or SourceIntegrationRevisionExhaustedException
                or RetainedGitReferenceIntegrityException or RetainedGitReferenceStoreUnavailableException
                or CommandProcessOutcomeIndeterminateException or WorkspaceCheckpointException
                or WorkspaceIntegrityException or ActionJournalUnknownDispatchException
                or ActionJournalTransitionException)
                return true;

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    // De-duplicate on admission, before a shared subgraph can fill the worklist.
                    if (visited.Add(inner)) pending.Push(inner);
                }
            }
            else if (current.InnerException is { } inner && visited.Add(inner))
            {
                pending.Push(inner);
            }
        }
        return false;
    }

    private async Task SuspendForCommandApprovalAsync(
        ManagedJob state,
        AgentRunExecutionContext? executionContext,
        DurableCommandApprovalWaitException exception,
        CancellationToken cancellationToken)
    {
        await state.PersistenceLock.WaitAsync(cancellationToken);
        AgentRunJob? previousJob = null;
        List<AgentJobEvent>? previousEvents = null;
        var persisted = false;
        try
        {
            var currentLease = state.Lease
                ?? throw new AgentJobLeaseLostException(state.Job.JobId, 0);
            ValidateCommandApprovalWaitLease(state, executionContext, currentLease, exception);

            lock (state.SyncRoot)
            {
                previousJob = Clone(state.Job);
                previousEvents = state.Events.Select(Clone).ToList();
                state.Job.Status = AgentJobStatus.AwaitingApproval;
                state.Job.RunStatus = AgentRunStatus.AwaitingApproval;
                state.Job.WaitState = new AgentJobWaitState { Kind = AgentJobWaitKind.CommandExecution };
                state.Job.CompletedAt = null;
                state.Job.FailureReason = null;
                state.Job.FailureCode = null;
                state.Job.RetryAfterSeconds = null;
                state.Job.CurrentMessage = "命令执行需要人工审批；任务已安全挂起。";
            }

            AppendProgressInMemory(state, new AgentRunProgress
            {
                RunId = executionContext!.RunId,
                Status = AgentRunStatus.AwaitingApproval,
                EventType = CommandApprovalRequestedEventType,
                Message = "命令执行需要人工审批；任务已安全挂起。"
            });

            var request = AgentCommandApprovalSuspensionFactory.Create(
                exception,
                _commandApprovalDuration,
                state.Job.Request?.SourceIdentity ?? throw new InvalidOperationException(
                    "Durable command approval requires a stable AgentRunRequest.SourceIdentity."));
            var snapshot = CreateSnapshot(state);
            await _store.SuspendForCommandApprovalAsync(
                snapshot,
                exception.Lease,
                request,
                cancellationToken);
            persisted = true;
            state.TryClearLease(currentLease);
        }
        catch
        {
            if (!persisted && previousJob is not null && previousEvents is not null)
            {
                lock (state.SyncRoot)
                {
                    var cancellationRequested = state.Job.CancellationRequested || previousJob.CancellationRequested;
                    RestoreJob(state.Job, previousJob);
                    state.Job.CancellationRequested = cancellationRequested;
                    state.Events.Clear();
                    state.Events.AddRange(previousEvents.Select(Clone));
                }
            }
            throw;
        }
        finally
        {
            state.PersistenceLock.Release();
        }
    }

    private void ValidateCommandApprovalWaitLease(
        ManagedJob state,
        AgentRunExecutionContext? executionContext,
        LeaseState currentLease,
        DurableCommandApprovalWaitException exception)
    {
        var lease = exception.Lease;
        if (!_usesDurableRunIdentity || executionContext is null ||
            Volatile.Read(ref state.LeaseLost) != 0 ||
            lease.JobId != state.Job.JobId ||
            lease.RunId != executionContext.RunId ||
            lease.RunAttemptId != executionContext.RunAttemptId ||
            lease.AttemptNo != executionContext.AttemptNo ||
            lease.AttemptNo != state.Job.Attempt ||
            lease.FencingToken != currentLease.FencingToken ||
            !string.Equals(lease.LeaseOwner, currentLease.LeaseOwner, StringComparison.Ordinal) ||
            !string.Equals(lease.WorkerVersion, WorkerProtocolVersion, StringComparison.Ordinal) ||
            !string.Equals(lease.OrchestratorVersion, OrchestratorProtocolVersion, StringComparison.Ordinal))
        {
            throw new ActionJournalIntegrityException(
                "Command approval wait identity does not match the active fenced Job/RunAttempt lease.");
        }
    }

    private static void RestoreJob(AgentRunJob target, AgentRunJob source)
    {
        target.JobId = source.JobId;
        target.ParentJobId = source.ParentJobId;
        target.Request = source.Request;
        target.Status = source.Status;
        target.RunStatus = source.RunStatus;
        target.WaitState = source.WaitState;
        target.CurrentMessage = source.CurrentMessage;
        target.Result = source.Result;
        target.FailureReason = source.FailureReason;
        target.FailureCode = source.FailureCode;
        target.RetryAfterSeconds = source.RetryAfterSeconds;
        target.CancellationRequested = source.CancellationRequested;
        target.DeveloperReceiptSigningRecoveryCount = source.DeveloperReceiptSigningRecoveryCount;
        target.SourceLeaseRecoveryCount = source.SourceLeaseRecoveryCount;
        target.NextAttemptAt = source.NextAttemptAt;
        target.Attempt = source.Attempt;
        target.LastEventSequence = source.LastEventSequence;
        target.CreatedAt = source.CreatedAt;
        target.StartedAt = source.StartedAt;
        target.CompletedAt = source.CompletedAt;
    }

    private void OnLeaseDeadlineTimer(ManagedJob state, LeaseState lease)
    {
        if (lease.TryExpireDeadlineFromTimer())
        {
            ExpireLeaseOwnership(state, lease);
            // Retire an expired one-shot timer even if the orchestrator never returns,
            // but retain it until both physical renewal and cancellation callbacks settle.
            lease.RequestDispose(force: false);
        }
    }

    private bool EnsureLeaseDeadlineActive(ManagedJob state, LeaseState lease)
    {
        if (lease.EnsureDeadlineActive(out var deadlineExpired))
            return true;
        if (deadlineExpired)
            ExpireLeaseOwnership(state, lease);
        return false;
    }

    private void ExpireLeaseOwnership(ManagedJob state, LeaseState lease)
    {
        if (!state.TryClearLease(lease))
            return;

        Interlocked.Exchange(ref state.LeaseLost, 1);
        lease.BeginCancellationSettlement();
        var revocation = TryCancelExecutionSourceAsync(state.LeaseRevocation);
        var cancellation = TryCancelExecutionSourceAsync(state.Cancellation);
        var settlement = Task.WhenAll(revocation, cancellation);
        _ = settlement.ContinueWith(
            static (task, callbackState) =>
            {
                var notification = (LeaseDeadlineSettlement)callbackState!;
                notification.Lease.CompleteCancellationSettlement();
                if (task.Exception is not null)
                {
                    notification.Manager.QueueLeaseHeartbeatFailure(
                        notification.JobId,
                        task.Exception.Flatten(),
                        LeaseFailureKind.DeadlineCancellation);
                }
            },
            new LeaseDeadlineSettlement(this, state.Job.JobId, lease),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        ThreadPool.UnsafeQueueUserWorkItem(
            static notificationState =>
            {
                var notification = (LeaseDeadlineLossNotification)notificationState!;
                AgentDiagnostics.TryRecordLeaseLoss();
                TryLog(() => notification.Manager._logger.LogWarning(
                    "Durable lease deadline expired for agent job {JobId} at fencing token {FencingToken}; execution was revoked locally",
                    notification.JobId,
                    notification.FencingToken));
            },
            new LeaseDeadlineLossNotification(this, state.Job.JobId, lease.FencingToken),
            preferLocal: false);
    }

    private static Task TryCancelExecutionSourceAsync(CancellationTokenSource source)
    {
        try
        {
            return source.CancelAsync();
        }
        catch (Exception exception)
        {
            return Task.FromException(exception);
        }
    }
    private async Task RunLeaseHeartbeatAsync(
        ManagedJob state,
        CancellationToken cancellationToken,
        bool deferCancellationUntilSourceIntegration = false)
    {
        var lease = state.Lease ?? throw new InvalidOperationException("Durable heartbeat requires a lease.");
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(_leaseHeartbeat, cancellationToken);
            // Reserve lifetime before invoking the store: even synchronous providers can block.
            // This retains resources only; expiry still revokes ownership immediately.
            if (!lease.TryBeginRenewalSettlement())
                return;
            try
            {
                var renewalStarted = _timeProvider.GetTimestamp();
                AgentJobLeaseRenewalStatus renewal;
                Exception? renewalFailure = null;
                AggregateException? cancellationFailure = null;
                try
                {
                    renewal = await _store.RenewLeaseAsync(
                        state.Job.JobId,
                        lease.LeaseOwner,
                        lease.FencingToken,
                        _leaseDuration,
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    renewalFailure = exception;
                    renewal = AgentJobLeaseRenewalStatus.Lost;
                }

                try
                {
                    var currentLease = state.Lease;
                    if (!ReferenceEquals(currentLease, lease))
                        return;

                    if (renewal is AgentJobLeaseRenewalStatus.Renewed or AgentJobLeaseRenewalStatus.CancellationRequested)
                    {
                        if (!lease.TryRenewDeadline(renewalStarted, out var deadlineExpired))
                        {
                            if (deadlineExpired)
                                ExpireLeaseOwnership(state, lease);
                            return;
                        }

                        if (renewal == AgentJobLeaseRenewalStatus.Renewed)
                            continue;

                        lock (state.SyncRoot) state.Job.CancellationRequested = true;
                        cancellationFailure = TryCancelManagedExecution(state);
                        if (deferCancellationUntilSourceIntegration)
                            continue;
                    }
                    else
                    {
                        Interlocked.Exchange(ref state.LeaseLost, 1);
                        state.TryClearLease(lease);
                        cancellationFailure = TryCancelManagedExecution(state, leaseRevoked: true);
                    }
                    return;
                }
                finally
                {
                    // Fencing and cancellation are authoritative. Diagnostic providers must neither
                    // suppress lease loss nor participate in heartbeat/worker settlement.
                    if (renewalFailure is not null)
                        QueueLeaseHeartbeatFailure(state.Job.JobId, renewalFailure);
                    else if (cancellationFailure is not null)
                        QueueLeaseHeartbeatFailure(state.Job.JobId, cancellationFailure, LeaseFailureKind.HeartbeatCancellation);
                }
            }
            finally
            {
                lease.CompleteRenewalSettlement();
            }
        }
    }

    private void CancelRevokedLeaseExecution(ManagedJob state)
    {
        var failure = TryCancelManagedExecution(state, leaseRevoked: true);
        if (failure is not null)
            QueueLeaseHeartbeatFailure(state.Job.JobId, failure, LeaseFailureKind.RevocationCancellation);
    }

    private static AggregateException? TryCancelManagedExecution(ManagedJob state, bool leaseRevoked = false)
    {
        // Source-recovery replay defers user cancellation, never loss of durable ownership.
        // Signal revocation first; a throwing callback on either source cannot veto the other.
        var revocationFailure = leaseRevoked ? TryCancelExecutionSource(state.LeaseRevocation) : null;
        var cancellationFailure = TryCancelExecutionSource(state.Cancellation);
        return revocationFailure is null ? cancellationFailure
            : cancellationFailure is null ? revocationFailure
            : new AggregateException(revocationFailure, cancellationFailure);
    }

    private void SignalUserCancellation(ManagedJob state)
    {
        var failure = TryCancelExecutionSource(state.Cancellation);
        if (failure is not null)
            QueueLeaseHeartbeatFailure(state.Job.JobId, failure, LeaseFailureKind.UserCancellation);
    }

    private static AggregateException? TryCancelExecutionSource(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
            return null;
        }
        catch (AggregateException exception) when (source.IsCancellationRequested)
        {
            // Cancel(false) records cancellation and invokes all callbacks before aggregating
            // their failures. A callback cannot veto that signal or terminate the worker loop.
            // Synchronously blocked callbacks and invalid/disposed source lifetimes are not hidden.
            return exception;
        }
    }

    private enum LeaseFailureKind { Renewal, HeartbeatCancellation, RevocationCancellation, UserCancellation, DeadlineCancellation }

    private void QueueLeaseHeartbeatFailure(
        Guid jobId, Exception exception, LeaseFailureKind kind = LeaseFailureKind.Renewal)
    {
        // Capacity spans every heartbeat and revocation diagnostic on this manager, not each lease.
        if (Interlocked.CompareExchange(ref _leaseHeartbeatDiagnosticActive, 1, 0) != 0) return;
        try
        {
            if (ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                try
                {
                    if (state.Kind == LeaseFailureKind.RevocationCancellation)
                        state.Owner._logger.LogError(
                            state.Exception, "Lease revocation cancellation callbacks failed for agent job {JobId}", state.JobId);
                    else if (state.Kind == LeaseFailureKind.HeartbeatCancellation)
                        state.Owner._logger.LogError(
                            state.Exception, "Lease heartbeat cancellation callbacks failed for agent job {JobId}", state.JobId);
                    else if (state.Kind == LeaseFailureKind.UserCancellation)
                        state.Owner._logger.LogError(
                            state.Exception, "User cancellation callbacks failed for agent job {JobId}", state.JobId);
                    else if (state.Kind == LeaseFailureKind.DeadlineCancellation)
                        state.Owner._logger.LogError(
                            state.Exception, "Lease deadline cancellation callbacks failed for agent job {JobId}", state.JobId);
                    else
                        state.Owner._logger.LogError(
                            state.Exception, "Lease heartbeat failed for agent job {JobId}", state.JobId);
                }
                catch
                {
                    // Best-effort diagnostics: no recursive logging or substituted lease outcome.
                }
                finally
                {
                    // A blocked provider retains the slot until its physical callback returns.
                    Volatile.Write(ref state.Owner._leaseHeartbeatDiagnosticActive, 0);
                }
            }, (Owner: this, JobId: jobId, Exception: exception, Kind: kind), preferLocal: false)) return;
        }
        catch
        {
            // Scheduler rejection drops the diagnostic; never fall back to inline logging.
        }
        Volatile.Write(ref _leaseHeartbeatDiagnosticActive, 0);
    }

    private async Task RequeueInterruptedJobAsync(ManagedJob state)
    {
        lock (state.SyncRoot)
        {
            state.Job.Status = AgentJobStatus.Queued;
            state.Job.RunStatus = AgentRunStatus.Pending;
            state.Job.StartedAt = null;
            state.Job.CompletedAt = null;
            state.Job.Result = null;
            state.Job.WaitState = null;
            state.Job.FailureReason = null;
            state.Job.FailureCode = null;
            state.Job.RetryAfterSeconds = null;
            state.Job.CurrentMessage = "服务正在停止；任务已保存为排队状态，将在下次启动时恢复。";
        }
        await AppendProgressAsync(state, new AgentRunProgress
        {
            Status = AgentRunStatus.Pending,
            EventType = "job.interrupted",
            Message = state.Job.CurrentMessage
        }, CancellationToken.None);
    }

    private async ValueTask AppendRunFinalizationProgressAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        RunAttemptStatus status,
        AgentRunProgress progress,
        CancellationToken cancellationToken)
    {
        AppendProgressInMemory(state, progress);
        await PersistRunFinalizationSnapshotAsync(
            state,
            executionContext,
            status,
            cancellationToken,
            forceReleaseLease: false);
    }

    private async ValueTask PersistRunFinalizationSnapshotAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        RunAttemptStatus status,
        CancellationToken cancellationToken,
        bool forceReleaseLease)
    {
        try
        {
            await PersistAsync(state, cancellationToken, forceReleaseLease);
        }
        catch (AgentJobLeaseLostException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _ = AgentDiagnostics.TryRecordRunAttemptSnapshotPersistenceFailure("finalization", status.ToString());
            _ = AgentDiagnostics.TryRecordRunFinalizationRecovery(status.ToString(), "snapshot_persistence");
            throw new RunAttemptFinalizationSnapshotPersistenceException(
                executionContext.RunAttemptId,
                status,
                exception);
        }
    }

    private async ValueTask PersistTerminalSnapshotAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        RunAttemptStatus status,
        CancellationToken cancellationToken,
        bool forceReleaseLease)
    {
        try
        {
            await PersistAsync(state, cancellationToken, forceReleaseLease);
        }
        catch (AgentJobLeaseLostException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _ = AgentDiagnostics.TryRecordRunAttemptSnapshotPersistenceFailure("terminal", status.ToString());
            throw new RunAttemptTerminalSnapshotPersistenceException(
                executionContext.RunAttemptId,
                status,
                exception);
        }
    }

    private async ValueTask AppendTerminalProgressAsync(
        ManagedJob state,
        AgentRunExecutionContext executionContext,
        RunAttemptStatus status,
        AgentRunProgress progress,
        CancellationToken cancellationToken)
    {
        try
        {
            await AppendProgressAsync(state, progress, cancellationToken);
        }
        catch (AgentJobLeaseLostException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _ = AgentDiagnostics.TryRecordRunAttemptSnapshotPersistenceFailure("terminal", status.ToString());
            throw new RunAttemptTerminalSnapshotPersistenceException(
                executionContext.RunAttemptId,
                status,
                exception);
        }
    }

    private async ValueTask AppendProgressAsync(ManagedJob state, AgentRunProgress progress, CancellationToken cancellationToken)
    {
        AppendProgressInMemory(state, progress);
        await PersistAsync(state, cancellationToken);
    }

    private void AppendProgressInMemory(ManagedJob state, AgentRunProgress progress)
    {
        lock (state.SyncRoot)
        {
            progress.Timestamp = DateTimeOffset.UtcNow;
            var sequence = ++state.Job.LastEventSequence;
            state.Job.RunStatus = progress.Status;
            state.Job.CurrentMessage = progress.Message;
            state.Events.Add(new AgentJobEvent { Sequence = sequence, JobId = state.Job.JobId, Progress = Clone(progress) });
            TrimEvents(state.Events);
        }
    }

    private void TrimEvents(List<AgentJobEvent> events)
    {
        var overflow = events.Count - _options.MaxEventsPerJob;
        if (overflow > 0)
            events.RemoveRange(0, overflow);
    }

    private void ReleaseAdmissionSlot(ManagedJob state)
    {
        if (Interlocked.Exchange(ref state.SlotHeld, 0) == 1)
            _admissionSlots.Release();
    }

    private async Task PersistAsync(
        ManagedJob state,
        CancellationToken cancellationToken,
        bool forceReleaseLease = false)
    {
        await state.PersistenceLock.WaitAsync(cancellationToken);
        try
        {
            var snapshot = CreateSnapshot(state);
            var lease = state.Lease;
            if (lease is null)
            {
                if (state.RequiresFencedPersistence)
                    throw new AgentJobLeaseLostException(snapshot.Job.JobId, 0);
                await _store.SaveAsync(snapshot, cancellationToken);
                EvictDurableTerminalProjection(state, TerminalEvictionPersisted);
                return;
            }

            if (!EnsureLeaseDeadlineActive(state, lease))
                throw new AgentJobLeaseLostException(snapshot.Job.JobId, lease.FencingToken);

            var releaseLease = forceReleaseLease || !IsLeaseExecutionStatus(snapshot.Job.Status);
            var saved = await _store.SaveLeasedAsync(
                snapshot,
                lease.LeaseOwner,
                lease.FencingToken,
                releaseLease,
                cancellationToken);
            if (!saved)
            {
                Interlocked.Exchange(ref state.LeaseLost, 1);
                // A rejected fenced write is definitive: this process no longer owns an
                // authoritative projection. Remove the exact cached instance before clearing its
                // lease so a concurrent authority read cannot select uncommitted local progress.
                EvictDurableProjectionAfterLeaseRejection(state);
                state.TryClearLease(lease);
                CancelRevokedLeaseExecution(state);
                throw new AgentJobLeaseLostException(snapshot.Job.JobId, lease.FencingToken);
            }
            if (releaseLease) state.TryClearLease(lease);
            EvictDurableTerminalProjection(state, TerminalEvictionPersisted);
        }
        finally
        {
            state.PersistenceLock.Release();
        }
    }

    private static bool IsDecisionExecutionStatus(AgentJobStatus status) =>
        status is AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting;

    private static bool IsLeaseExecutionStatus(AgentJobStatus status) =>
        status == AgentJobStatus.Running || IsDecisionExecutionStatus(status);

    private AgentJobSnapshot CreateSnapshot(ManagedJob state)
    {
        lock (state.SyncRoot)
            return new AgentJobSnapshot(Clone(state.Job), state.Events.Select(Clone).ToList())
            {
                Idempotency = state.Idempotency,
                DecisionIdempotency = state.DecisionIdempotency,
                Owner = state.Owner
            };
    }

    private async Task<ManagedJob?> GetStateAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (!_usesDurableLeases)
            return _jobs.TryGetValue(jobId, out var localState) ? localState : null;

        if (_jobs.TryGetValue(jobId, out var activeState) && activeState.Lease is { } activeLease)
        {
            bool locallyTerminal;
            lock (activeState.SyncRoot)
                locallyTerminal = activeState.Job.IsTerminal;
            if (!locallyTerminal)
                return activeState;

            return await LoadAuthoritativeTerminalStateAsync(
                jobId,
                activeState,
                activeLease,
                cancellationToken);
        }

        var snapshot = await _store.LoadJobAsync(jobId, cancellationToken);
        if (snapshot is null) return null;
        TrimEvents(snapshot.Events);
        var refreshed = new ManagedJob(snapshot.Job, snapshot.Events, snapshot.Idempotency, snapshot.Owner, snapshot.DecisionIdempotency);
        var cached = _jobs.AddOrUpdate(
            jobId,
            refreshed,
            (_, current) => SelectFresherState(current, refreshed));
        EvictDurableTerminalProjection(cached, TerminalEvictionStoreRead);
        return cached;
    }

    private async Task<ManagedJob?> LoadAuthoritativeTerminalStateAsync(
        Guid jobId,
        ManagedJob activeState,
        LeaseState activeLease,
        CancellationToken cancellationToken)
    {
        // A terminal in-memory projection is not authoritative until its fenced write commits.
        // Re-read the durable row so API polling cannot observe a loser worker's terminal result
        // during the window between local mutation and a rejected SaveLeasedAsync call.
        var durableSnapshot = await _store.LoadJobAsync(jobId, cancellationToken);
        if (durableSnapshot is null)
            return null;
        TrimEvents(durableSnapshot.Events);
        var durableState = new ManagedJob(
            durableSnapshot.Job,
            durableSnapshot.Events,
            durableSnapshot.Idempotency,
            durableSnapshot.Owner,
            durableSnapshot.DecisionIdempotency);
        if (!durableSnapshot.Job.IsTerminal)
            return durableState;

        bool sameTerminalSnapshot;
        lock (activeState.SyncRoot)
            sameTerminalSnapshot = JobSnapshotsEquivalent(activeState.Job, durableSnapshot.Job);
        if (sameTerminalSnapshot)
        {
            EvictDurableTerminalProjection(activeState, TerminalEvictionAuthorityReconcile);
            return activeState;
        }

        var firstLeaseLoss = Interlocked.Exchange(ref activeState.LeaseLost, 1) == 0;
        activeState.TryClearLease(activeLease);
        CancelRevokedLeaseExecution(activeState);
        _jobs.TryUpdate(jobId, durableState, activeState);
        EvictDurableTerminalProjection(durableState, TerminalEvictionAuthorityReconcile);
        if (firstLeaseLoss)
        {
            AgentDiagnostics.TryRecordLeaseLoss();
            _logger.LogWarning(
                "Durable terminal snapshot superseded an uncommitted local terminal projection for job {JobId}",
                jobId);
        }

        return durableState;
    }

    private async Task<AgentJobSnapshot?> ReloadAfterCancellationConflictAsync(
        Guid jobId,
        AgentResourceOwner expectedOwner,
        CancellationToken cancellationToken)
    {
        var snapshot = await _store.LoadJobAsync(jobId, cancellationToken);
        if (snapshot is null) return null;
        if (snapshot.Owner != expectedOwner)
        {
            throw new InvalidOperationException(
                $"Durable cancellation reconciliation for job {jobId} crossed a resource-owner boundary.");
        }

        TrimEvents(snapshot.Events);
        var refreshed = new ManagedJob(snapshot.Job, snapshot.Events, snapshot.Idempotency, snapshot.Owner, snapshot.DecisionIdempotency);
        ManagedJob cached;
        while (true)
        {
            if (!_jobs.TryGetValue(jobId, out var current))
            {
                if (_jobs.TryAdd(jobId, refreshed))
                {
                    cached = refreshed;
                    break;
                }
                continue;
            }

            var lease = current.Lease;
            if (lease is null)
            {
                var selected = SelectFresherState(current, refreshed);
                if (ReferenceEquals(selected, current))
                {
                    cached = current;
                    break;
                }
                if (_jobs.TryUpdate(jobId, selected, current))
                {
                    cached = selected;
                    break;
                }
                continue;
            }

            bool sameGeneration;
            lock (current.SyncRoot)
            {
                sameGeneration =
                    current.Job.Status == refreshed.Job.Status &&
                    current.Job.LastEventSequence == refreshed.Job.LastEventSequence;
                if (sameGeneration && refreshed.Job.CancellationRequested)
                    current.Job.CancellationRequested = true;
            }

            if (sameGeneration)
            {
                if (refreshed.Job.CancellationRequested)
                    SignalUserCancellation(current);
                cached = current;
                break;
            }

            // The durable read exposed a different generation while this process still believed it
            // owned a lease. Fence and stop that exact lease before publishing the replacement. A
            // CAS loop avoids side effects inside ConcurrentDictionary update factories, which may
            // be invoked more than once under contention.
            var firstLeaseLoss = Interlocked.Exchange(ref current.LeaseLost, 1) == 0;
            current.TryClearLease(lease);
            CancelRevokedLeaseExecution(current);
            if (firstLeaseLoss)
            {
                AgentDiagnostics.TryRecordLeaseLoss();
                _logger.LogWarning(
                    "Cancellation reconciliation superseded a stale local lease for job {JobId} with durable status {JobStatus} and sequence {EventSequence}",
                    jobId,
                    snapshot.Job.Status,
                    snapshot.Job.LastEventSequence);
            }

            if (_jobs.TryUpdate(jobId, refreshed, current))
            {
                cached = refreshed;
                break;
            }
        }

        EvictDurableTerminalProjection(cached, TerminalEvictionCancellationReconcile);
        return snapshot;
    }

    private void EvictDurableProjectionAfterLeaseRejection(ManagedJob state)
    {
        if (!_usesDurableLeases)
            return;

        Guid jobId;
        bool terminal;
        lock (state.SyncRoot)
        {
            jobId = state.Job.JobId;
            terminal = state.Job.IsTerminal;
        }

        // SaveLeasedAsync=false is an authoritative fence rejection, so even a non-terminal
        // projection must not remain eligible for freshness selection. Exact instance removal
        // preserves a concurrently published replacement claim.
        var removed = ((ICollection<KeyValuePair<Guid, ManagedJob>>)_jobs).Remove(
            new KeyValuePair<Guid, ManagedJob>(jobId, state));
        if (removed && terminal)
        {
            AgentDiagnostics.JobCacheTerminalEvictions.Add(
                1,
                new KeyValuePair<string, object?>("reason", TerminalEvictionLeaseRejected));
        }
    }

    private void EvictDurableTerminalProjection(ManagedJob state, string reason)
    {
        if (!_usesDurableLeases || state.Lease is not null)
            return;

        Guid jobId;
        lock (state.SyncRoot)
        {
            if (!state.Job.IsTerminal || state.Lease is not null)
                return;
            jobId = state.Job.JobId;
        }

        // Remove only the exact unleased terminal projection that was inspected. A concurrent
        // claim may already have replaced it with a newer fenced state that must remain cached.
        if (((ICollection<KeyValuePair<Guid, ManagedJob>>)_jobs).Remove(
                new KeyValuePair<Guid, ManagedJob>(jobId, state)))
        {
            AgentDiagnostics.JobCacheTerminalEvictions.Add(
                1,
                new KeyValuePair<string, object?>("reason", reason));
        }
    }

    private static ManagedJob SelectFresherState(ManagedJob current, ManagedJob refreshed)
    {
        if (Volatile.Read(ref current.LeaseLost) != 0) return refreshed;
        if (current.Lease is not null) return current;

        lock (current.SyncRoot)
        {
            if (current.Job.LastEventSequence > refreshed.Job.LastEventSequence)
                return current;
            if (current.Job.LastEventSequence < refreshed.Job.LastEventSequence)
                return refreshed;

            // A store read can race with the final leased write. Never let an older non-terminal
            // snapshot replace a terminal in-memory state when both expose the same event sequence.
            if (current.Job.IsTerminal && !refreshed.Job.IsTerminal)
                return current;
        }

        return refreshed;
    }

    private bool JobSnapshotsEquivalent(AgentRunJob left, AgentRunJob right) =>
        string.Equals(
            JsonSerializer.Serialize(left, _jsonOptions),
            JsonSerializer.Serialize(right, _jsonOptions),
            StringComparison.Ordinal);

    private T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, _jsonOptions), _jsonOptions)!;
    private static AgentJobEvent Clone(AgentJobEvent value) => new()
    {
        Sequence = value.Sequence,
        JobId = value.JobId,
        Progress = Clone(value.Progress)
    };
    private static AgentRunProgress Clone(AgentRunProgress value) => new()
    {
        RunId = value.RunId,
        Status = value.Status,
        EventType = value.EventType,
        Message = value.Message,
        WorkItemId = value.WorkItemId,
        Role = value.Role,
        FailureCode = value.FailureCode,
        RetryAfterSeconds = value.RetryAfterSeconds,
        Attempt = value.Attempt,
        Approved = value.Approved,
        Timestamp = value.Timestamp
    };
    private AgentRunJob Snapshot(ManagedJob state)
    {
        lock (state.SyncRoot) return Clone(state.Job);
    }

    private sealed record DurableLlmRunBudget(
        int MaxLlmDispatches,
        long MaxLlmInputTokens,
        long MaxLlmOutputTokens,
        long MaxLlmTotalTokens);

    private sealed record PreparedRunExecution(
        AgentRunExecutionContext ExecutionContext,
        RunAttemptStatus Status,
        RunAttemptStatus? FinalizationTargetStatus);

    private sealed class JobProgressReporter(AgentJobManager manager, ManagedJob state) : IAgentRunProgressReporter
    {
        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken) =>
            manager.AppendProgressAsync(state, progress, cancellationToken);
    }

    private sealed class ActiveWorkerExecution(AgentJobManager owner, string workerKind) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.EndWorkerExecution(workerKind);
        }
    }

    private sealed class ManagedJob(
        AgentRunJob job,
        List<AgentJobEvent>? events = null,
        AgentJobIdempotency? idempotency = null,
        AgentResourceOwner? owner = null,
        AgentJobDecisionIdempotency? decisionIdempotency = null,
        SemaphoreSlim? decisionLock = null)
    {
        public object SyncRoot { get; } = new();
        public SemaphoreSlim PersistenceLock { get; } = new(1, 1);
        public SemaphoreSlim DecisionLock { get; } = decisionLock ?? new(1, 1);
        public CancellationTokenSource Cancellation { get; } = new();
        // Managed-only signal with the same lifetime as this generation; no timer or early disposal.
        public CancellationTokenSource LeaseRevocation { get; } = new();
        public int SlotHeld;
        public int LocalQueuedCancellationPersistencePending;
        private LeaseState? _lease;
        private LeaseState? _leaseDeadline;
        private DurableLlmRunBudget? _durableLlmRunBudget;
        public int LeaseLost;
        public bool RequiresFencedPersistence;
        public bool FreshDecisionIntent { get; set; }
        public AgentJobIdempotency? Idempotency { get; } = idempotency;
        public AgentJobDecisionIdempotency? DecisionIdempotency { get; } = decisionIdempotency;
        public AgentResourceOwner Owner { get; } = owner ?? AgentResourceOwner.LocalDevelopment;
        public LeaseState? Lease
        {
            get => Volatile.Read(ref _lease);
            set => Volatile.Write(ref _lease, value);
        }
        public bool TryClearLease(LeaseState expected) =>
            ReferenceEquals(Interlocked.CompareExchange(ref _lease, null, expected), expected);
        public LeaseState? LeaseDeadline
        {
            get => Volatile.Read(ref _leaseDeadline);
            set => Volatile.Write(ref _leaseDeadline, value);
        }
        public void DisposeLeaseDeadline(bool force = false) =>
            Volatile.Read(ref _leaseDeadline)?.RequestDispose(force);
        public Task DisposeLeaseDeadlineAsync(bool force = false) =>
            Volatile.Read(ref _leaseDeadline)?.RequestDisposeAsync(force) ?? Task.CompletedTask;
        public DurableLlmRunBudget? DurableLlmRunBudget
        {
            get => Volatile.Read(ref _durableLlmRunBudget);
            set => Interlocked.CompareExchange(ref _durableLlmRunBudget, value, null);
        }
        public AgentRunJob Job { get; } = job;
        public List<AgentJobEvent> Events { get; } = events ?? [];
    }

    private sealed record DecisionFingerprint(
        int SchemaVersion,
        string TenantIdSha256,
        string PrincipalIdSha256,
        Guid JobId,
        string Action,
        string? IntegrationMode);

    private enum ApprovalDecisionKind
    {
        Approve,
        Reject
    }

    private enum ApprovalFailureDisposition
    {
        SafeToRetry,
        RetryRecovery,
        ManualRecovery
    }

    private sealed class DeveloperReceiptSigningRecoveryExhaustedException(
        int observedFailureCount,
        int maximumAttempts) : Exception(
            $"Developer receipt signing recovery observed failure {observedFailureCount} " +
            $"exceeded the automatic recovery limit {maximumAttempts}.");

    private sealed class SourceLeaseRecoveryExhaustedException(
        Guid jobId,
        Guid runAttemptId,
        int observedLossCount,
        int maximumAttempts,
        Exception innerException) : Exception(
            $"Source mutation lease recovery for job {jobId}, run attempt {runAttemptId}, " +
            $"observed loss {observedLossCount} exceeded the automatic recovery limit {maximumAttempts}.",
            innerException);

    private sealed class RunAttemptFinalizationSnapshotPersistenceException(
        Guid runAttemptId,
        RunAttemptStatus status,
        Exception innerException) : Exception(
            $"RunAttempt {runAttemptId} has frozen target {status}, but its intermediate Job snapshot could not be persisted.",
            innerException)
    {
        public Guid RunAttemptId { get; } = runAttemptId;
        public RunAttemptStatus Status { get; } = status;
    }

    private sealed class RunAttemptFinalizationContinuationException(
        Guid runAttemptId,
        RunAttemptStatus status,
        Exception innerException) : Exception(
            $"RunAttempt {runAttemptId} has frozen target {status}, but terminal transition must continue under a takeover lease.",
            innerException)
    {
        public Guid RunAttemptId { get; } = runAttemptId;
        public RunAttemptStatus Status { get; } = status;
    }

    private sealed class RunAttemptTerminalSnapshotPersistenceException(
        Guid runAttemptId,
        RunAttemptStatus status,
        Exception innerException) : Exception(
            $"RunAttempt {runAttemptId} is terminal as {status}, but its Job snapshot could not be persisted.",
            innerException)
    {
        public Guid RunAttemptId { get; } = runAttemptId;
        public RunAttemptStatus Status { get; } = status;
    }

    private sealed record ApprovalGitJournalState(
        ActionJournalLease Lease,
        ApprovalGitPreparedOperation Operation,
        ActionOperationHandle Handle);

    private sealed record ApprovalCandidateEvidence(
        string SourceMessage,
        string TreeSha,
        string AffectedPathsHash);

    private sealed record ApprovalIntegrationEvidence(
        string ParentSha,
        string TreeSha,
        string MessageHash,
        string IdentityHash);

    private sealed class ApprovalDecisionException(
        string message,
        ApprovalFailureDisposition disposition,
        Exception? innerException = null) : Exception(message, innerException)
    {
        public ApprovalFailureDisposition Disposition { get; } = disposition;
    }

    private sealed record SubmissionFingerprint(Guid? ParentJobId, AgentRunRequest Request);
    private sealed record CancellationFingerprint(
        int SchemaVersion,
        Guid JobId,
        string ReasonCode,
        string Actor);

    private sealed record LeaseDeadlineCallbackState(
        AgentJobManager Manager,
        ManagedJob State,
        LeaseState Lease);

    private sealed record LeaseDeadlineSettlement(
        AgentJobManager Manager,
        Guid JobId,
        LeaseState Lease);

    private sealed record LeaseDeadlineLossNotification(
        AgentJobManager Manager,
        Guid JobId,
        long FencingToken);

    private sealed class LeaseState(
        string leaseOwner,
        long fencingToken,
        long deadlineStarted,
        TimeSpan leaseDuration,
        TimeProvider timeProvider)
    {
        private readonly object _syncRoot = new();
        private readonly TimeSpan _leaseDuration = leaseDuration;
        private readonly TimeProvider _timeProvider = timeProvider;
        private long _deadlineStarted = deadlineStarted;
        private ITimer? _timer;
        private bool _expired;
        private bool _disposed;
        private bool _cancellationPending;
        private bool _renewalPending;
        private bool _disposeRequested;
        private readonly TaskCompletionSource _disposeCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string LeaseOwner { get; } = leaseOwner;
        public long FencingToken { get; } = fencingToken;

        public bool StartDeadline(TimerCallback callback, object state)
        {
            lock (_syncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_timer is not null)
                    throw new InvalidOperationException("The durable lease deadline timer is already initialized.");

                var active = TryGetRemainingUnsafe(_deadlineStarted, out var remaining);
                if (!active)
                    _expired = true;
                _timer = _timeProvider.CreateTimer(
                    callback,
                    state,
                    active ? remaining : Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
                return active;
            }
        }

        public bool EnsureDeadlineActive(out bool deadlineExpired)
        {
            lock (_syncRoot)
            {
                if (_disposed || _expired)
                {
                    deadlineExpired = true;
                    return false;
                }

                if (TryGetRemainingUnsafe(_deadlineStarted, out _))
                {
                    deadlineExpired = false;
                    return true;
                }

                _expired = true;
                deadlineExpired = true;
                return false;
            }
        }

        public bool TryRenewDeadline(long renewalStarted, out bool deadlineExpired)
        {
            lock (_syncRoot)
            {
                if (_disposed || _expired ||
                    !TryGetRemainingUnsafe(_deadlineStarted, out _) ||
                    !TryGetRemainingUnsafe(renewalStarted, out var remaining))
                {
                    _expired = true;
                    deadlineExpired = true;
                    return false;
                }

                _deadlineStarted = renewalStarted;
                if (_timer is null || !_timer.Change(remaining, Timeout.InfiniteTimeSpan))
                {
                    _expired = true;
                    deadlineExpired = true;
                    return false;
                }

                deadlineExpired = false;
                return true;
            }
        }

        public bool TryExpireDeadlineFromTimer()
        {
            lock (_syncRoot)
            {
                if (_disposed || _expired)
                    return false;

                if (TryGetRemainingUnsafe(_deadlineStarted, out var remaining))
                {
                    if (_timer is not null && _timer.Change(remaining, Timeout.InfiniteTimeSpan))
                        return false;
                }

                _expired = true;
                return true;
            }
        }

        public bool TryBeginRenewalSettlement()
        {
            lock (_syncRoot)
            {
                if (_disposed || _expired || _disposeRequested)
                    return false;
                _renewalPending = true;
                return true;
            }
        }

        public void CompleteRenewalSettlement()
        {
            ITimer? timer = null;
            var detached = false;
            lock (_syncRoot)
            {
                _renewalPending = false;
                if (_disposeRequested && !_disposed && !_cancellationPending)
                {
                    timer = DetachTimerUnsafe();
                    detached = true;
                }
            }
            if (detached)
                DisposeDetachedTimer(timer);
        }

        public void BeginCancellationSettlement()
        {
            lock (_syncRoot)
            {
                if (!_disposed)
                    _cancellationPending = true;
            }
        }

        public void CompleteCancellationSettlement()
        {
            ITimer? timer = null;
            var detached = false;
            lock (_syncRoot)
            {
                _cancellationPending = false;
                if (_disposeRequested && !_disposed && !_renewalPending)
                {
                    timer = DetachTimerUnsafe();
                    detached = true;
                }
            }
            if (detached)
                DisposeDetachedTimer(timer);
        }

        public void RequestDispose(bool force) => RequestDisposeCore(force);

        public Task RequestDisposeAsync(bool force)
        {
            RequestDisposeCore(force);
            return _disposeCompletion.Task;
        }

        private void RequestDisposeCore(bool force)
        {
            ITimer? timer = null;
            var detached = false;
            lock (_syncRoot)
            {
                if (_disposed)
                    return;

                _disposeRequested = true;
                if (force || (!_cancellationPending && !_renewalPending))
                {
                    timer = DetachTimerUnsafe();
                    detached = true;
                }
            }
            if (detached)
                DisposeDetachedTimer(timer);
        }

        private void DisposeDetachedTimer(ITimer? timer)
        {
            try
            {
                timer?.Dispose();
            }
            finally
            {
                _disposeCompletion.TrySetResult();
            }
        }

        private bool TryGetRemainingUnsafe(long started, out TimeSpan remaining)
        {
            var elapsed = _timeProvider.GetElapsedTime(started);
            if (elapsed < TimeSpan.Zero || elapsed >= _leaseDuration)
            {
                remaining = TimeSpan.Zero;
                return false;
            }

            remaining = _leaseDuration - elapsed;
            return true;
        }

        private ITimer? DetachTimerUnsafe()
        {
            _disposed = true;
            var timer = _timer;
            _timer = null;
            return timer;
        }
    }

    /// <summary>
    /// Process-local FIFO whose entries can be removed when a queued job is cancelled. Admission
    /// capacity remains owned by the manager admission semaphore; this type only retains runnable IDs.
    /// </summary>
    private sealed class LocalJobQueue
    {
        private readonly object _syncRoot = new();
        private readonly LinkedList<Guid> _items = [];
        private readonly Dictionary<Guid, LinkedListNode<Guid>> _index = [];
        private readonly SemaphoreSlim _available = new(0);

        public void Enqueue(Guid jobId)
        {
            lock (_syncRoot)
            {
                if (_index.ContainsKey(jobId))
                    throw new InvalidOperationException($"Local job {jobId} is already queued.");

                var node = _items.AddLast(jobId);
                _index.Add(jobId, node);
                try
                {
                    _available.Release();
                }
                catch
                {
                    _index.Remove(jobId);
                    _items.Remove(node);
                    throw;
                }
            }
        }

        public bool TryRemove(Guid jobId)
        {
            lock (_syncRoot)
            {
                if (!_index.Remove(jobId, out var node)) return false;

                _items.Remove(node);
                // A worker may already own a wake-up token. In that race it will dequeue the next
                // item or observe an empty queue and wait again; otherwise consume one available token.
                _available.Wait(0);
                return true;
            }
        }

        public async ValueTask<Guid> DequeueAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                await _available.WaitAsync(cancellationToken);
                lock (_syncRoot)
                {
                    var node = _items.First;
                    if (node is null) continue;

                    _items.RemoveFirst();
                    _index.Remove(node.Value);
                    return node.Value;
                }
            }
        }
    }

}
