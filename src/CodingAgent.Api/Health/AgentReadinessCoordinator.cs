using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

internal interface IAgentReadinessCheckRunner
{
    Task<HealthReport> CheckAsync(CancellationToken cancellationToken);
}

internal sealed class AgentReadinessHealthCheckRunner(HealthCheckService healthCheckService)
    : IAgentReadinessCheckRunner
{
    public Task<HealthReport> CheckAsync(CancellationToken cancellationToken) =>
        healthCheckService.CheckHealthAsync(
            registration => registration.Tags.Contains("ready"),
            cancellationToken);
}

internal sealed class AgentReadinessCoordinator : IDisposable
{
    public const string MeterName = "CodingAgent.Api.Readiness";
    public const string MeterVersion = "1.0.0";
    public const string ExecutionMetricName = "coding_agent.readiness.executions";
    public const string DurationMetricName = "coding_agent.readiness.duration";
    public const string ActiveExecutionMetricName = "coding_agent.readiness.executions.active";
    public const string AbandonedRetainedExecutionMetricName =
        "coding_agent.readiness.executions.abandoned_retained";
    public const string ActiveWaiterMetricName = "coding_agent.readiness.waiters.active";
    public const string RejectedWaiterMetricName = "coding_agent.readiness.waiters.rejected";

    public const string RetainedCancellationMetricName = "coding_agent.readiness.cancellation.retained";

    public const string ActiveLogMetricName = "coding_agent.readiness.logs.active";
    public const string DroppedLogMetricName = "coding_agent.readiness.logs.dropped";
    public const string FaultedLogMetricName = "coding_agent.readiness.logs.faulted";

    private const string CoordinatorEntryName = "readiness-coordinator";
    private const string DeadlineDescription =
        "Readiness aggregate exceeded the application deadline.";
    private const string FailureDescription = "Readiness aggregate failed closed.";
    internal const string ApplicationStoppingDescription =
        "Application is stopping and readiness admission is closed.";
    internal const string WaiterCapacityDescription =
        "Readiness request capacity is exhausted.";

    private readonly object _flightSync = new();
    private readonly ReadinessLogDispatcher _logDispatcher = new();
    private readonly IAgentReadinessCheckRunner _runner;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AgentReadinessCoordinator> _logger;
    private readonly TimeSpan _hardDeadline;
    private readonly Func<TimeSpan, ReadinessDeadline> _deadlineFactory;
    private readonly Meter _meter;
    private readonly ReadinessMetricPublisher _metricPublisher;
    private readonly Counter<long> _executions;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _rejectedWaiters;
    private readonly CancellationTokenRegistration _applicationStoppingRegistration;
    private readonly int _maximumConcurrentWaiters;
    private ReadinessFlight? _flight;
    private long _activeExecutions;
    private long _abandonedRetainedExecutions;
    private int _activeWaiters;
    private int _applicationStopping;
    private int _disposed;

    public AgentReadinessCoordinator(
        IAgentReadinessCheckRunner runner,
        AgentReadinessOptions options,
        TimeProvider timeProvider,
        ILogger<AgentReadinessCoordinator> logger,
        IHostApplicationLifetime applicationLifetime)
        : this(
            runner,
            options,
            timeProvider,
            logger,
            delay => ReadinessDeadline.Start(delay, timeProvider),
            applicationLifetime?.ApplicationStopping
                ?? throw new ArgumentNullException(nameof(applicationLifetime)))
    {
    }

    internal AgentReadinessCoordinator(
        IAgentReadinessCheckRunner runner,
        AgentReadinessOptions options,
        TimeProvider timeProvider,
        ILogger<AgentReadinessCoordinator> logger,
        Func<TimeSpan, Task> deadlineDelay,
        CancellationToken applicationStopping = default)
        : this(runner, options, timeProvider, logger, AdaptDeadline(deadlineDelay), applicationStopping)
    {
    }

    private static Func<TimeSpan, ReadinessDeadline> AdaptDeadline(Func<TimeSpan, Task> deadlineDelay)
    {
        ArgumentNullException.ThrowIfNull(deadlineDelay);
        return delay => new ReadinessDeadline(deadlineDelay(delay));
    }

    private AgentReadinessCoordinator(
        IAgentReadinessCheckRunner runner,
        AgentReadinessOptions options,
        TimeProvider timeProvider,
        ILogger<AgentReadinessCoordinator> logger,
        Func<TimeSpan, ReadinessDeadline> deadlineFactory,
        CancellationToken applicationStopping)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(deadlineFactory);

        _runner = runner;
        _timeProvider = timeProvider;
        _logger = logger;
        _hardDeadline = TimeSpan.FromSeconds(options.HardDeadlineSeconds);
        _maximumConcurrentWaiters = options.MaximumConcurrentWaiters;
        if (_maximumConcurrentWaiters is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(options), "MaximumConcurrentWaiters must be between 1 and 1024.");
        _deadlineFactory = deadlineFactory;

        _meter = new Meter(MeterName, MeterVersion);
        try
        {
            _executions = _meter.CreateCounter<long>(
                ExecutionMetricName,
                unit: "{execution}",
                description: "Physical readiness aggregate executions by low-cardinality outcome.");
            _duration = _meter.CreateHistogram<double>(
                DurationMetricName,
                unit: "ms",
                description: "Readiness coordinator execution duration through result publication.");
            _rejectedWaiters = _meter.CreateCounter<long>(
                RejectedWaiterMetricName,
                unit: "{request}",
                description: "Readiness requests rejected before waiting because per-process waiter capacity was exhausted.");
            _meter.CreateObservableUpDownCounter(
                ActiveExecutionMetricName,
                ObserveActiveExecutions,
                unit: "{execution}",
                description: "Physical readiness aggregates currently retaining the per-process slot.");
            _meter.CreateObservableUpDownCounter(
                AbandonedRetainedExecutionMetricName,
                ObserveAbandonedRetainedExecutions,
                unit: "{execution}",
                description: "Deadline-abandoned readiness aggregates retaining the slot before settlement.");
            _meter.CreateObservableGauge(
                RetainedCancellationMetricName,
                ObserveRetainedCancellation,
                unit: "{cancellation}",
                description: "Readiness cancellation operations with callbacks not yet settled; at most one per coordinator.");
            _logDispatcher.RegisterMetrics(_meter);
            _metricPublisher = new ReadinessMetricPublisher(RecordMetric);
            _metricPublisher.RegisterMetrics(_meter);
            _meter.CreateObservableUpDownCounter(
                ActiveWaiterMetricName,
                ObserveActiveWaiters,
                unit: "{request}",
                description: "Readiness callers currently admitted to wait for the shared aggregate.");
        }
        catch
        {
            _metricPublisher?.Close();
            _meter.Dispose();
            throw;
        }

        try
        {
            _applicationStoppingRegistration = applicationStopping.Register(
                static state => ((AgentReadinessCoordinator)state!).OnApplicationStopping(),
                this);
        }
        catch
        {
            _metricPublisher?.Close();
            _meter.Dispose();
            throw;
        }
    }

    internal Meter TelemetryMeter => _meter;

    internal int ActiveWaiterCount => Volatile.Read(ref _activeWaiters);

    internal bool ExecutionInFlight
    {
        get
        {
            lock (_flightSync)
                return _flight is not null;
        }
    }

    public async Task<HealthReport> CheckAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _applicationStopping) != 0)
            return CreateApplicationStoppingReport();
        if (!TryAdmitWaiter())
        {
            if (Volatile.Read(ref _applicationStopping) != 0)
                return CreateApplicationStoppingReport();

            TryRecordRejectedWaiter();
            return CreateSyntheticReport(WaiterCapacityDescription, TimeSpan.Zero);
        }

        try
        {
            var flight = GetOrStartFlight(out var deadlineCleanupPending);
            if (flight is null)
                return CreateApplicationStoppingReport();
            if (deadlineCleanupPending)
                return Volatile.Read(ref _applicationStopping) != 0
                    ? CreateApplicationStoppingReport()
                    : CreateSyntheticReport(FailureDescription, TimeSpan.Zero);

            var report = await flight.Report.Task.WaitAsync(cancellationToken);
            return Volatile.Read(ref _applicationStopping) != 0
                ? CreateApplicationStoppingReport()
                : report;
        }
        finally
        {
            Interlocked.Decrement(ref _activeWaiters);
        }
    }

    private bool TryAdmitWaiter()
    {
        while (true)
        {
            var observed = Volatile.Read(ref _activeWaiters);
            if (observed >= _maximumConcurrentWaiters)
                return false;
            if (Interlocked.CompareExchange(ref _activeWaiters, observed + 1, observed) == observed)
                return true;
        }
    }

    private ReadinessFlight? GetOrStartFlight(out bool deadlineCleanupPending)
    {
        deadlineCleanupPending = false;
        lock (_flightSync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_applicationStopping != 0)
                return null;
            if (_flight is not null)
            {
                deadlineCleanupPending = _flight.ClosedForNewWaiters;
                return _flight;
            }

            var flight = new ReadinessFlight(new ReadinessCancellationController(_logger, _logDispatcher));
            _flight = flight;
            _ = RunFlightAsync(flight);
            return flight;
        }
    }

    private async Task RunFlightAsync(ReadinessFlight flight)
    {
        Task<PhysicalReadinessResult>? physicalExecution = null;
        var physicalExecutionStarted = false;
        var cancellation = flight.Cancellation;
        try
        {
            if (Volatile.Read(ref _applicationStopping) != 0)
            {
                CompleteFlight(
                    flight,
                    CreateApplicationStoppingReport(),
                    "unhealthy",
                    TimeSpan.Zero);
                return;
            }

            var startedAtTimestamp = _timeProvider.GetTimestamp();
            MarkPhysicalExecutionStarted();
            physicalExecutionStarted = true;

            // A health check can block before returning its Task. Keep that synchronous segment off
            // the request path so the coordinator can establish and enforce its own hard deadline.
            physicalExecution = Task.Run(
                () => ExecutePhysicalReadinessAsync(cancellation.Token),
                CancellationToken.None);
            flight.Deadline = _deadlineFactory(_hardDeadline);
            var deadline = flight.Deadline.Completion;
            var completed = await Task.WhenAny(physicalExecution, deadline);

            if (ReferenceEquals(completed, deadline))
            {
                if (deadline.IsFaulted)
                    await deadline;
                if (deadline.IsCanceled)
                    throw new InvalidOperationException("The readiness deadline source was cancelled.");
            }
            else
            {
                ObserveFutureFault(deadline);
            }

            if (physicalExecution.IsCompleted)
            {
                var physicalResult = await physicalExecution;
                if (CompletedBeforeDeadline(startedAtTimestamp, physicalResult.CompletedAtTimestamp))
                {
                    var duration = GetElapsedOrZero(startedAtTimestamp, physicalResult.CompletedAtTimestamp);
                    MarkPhysicalExecutionSettled();
                    physicalExecutionStarted = false;
                    await CompleteSettledFlightAsync(
                        flight,
                        Decide(physicalResult, duration),
                        duration);
                    return;
                }
            }

            cancellation.Signal();
            MarkPhysicalExecutionAbandonedRetained(physicalExecution);
            TryLog(() => _logger.LogError(
                "Readiness aggregate exceeded the application hard deadline; readiness is fail closed while the physical aggregate remains retained until settlement."));
            CompleteFlight(
                flight,
                CreateSyntheticReport(DeadlineDescription, _hardDeadline),
                "deadline",
                _hardDeadline);
        }
        catch (Exception exception)
        {
            cancellation.Signal();
            MarkPhysicalExecutionAbandonedRetained(physicalExecution);
            TryLog(() => _logger.LogError(
                "Readiness coordination failed with {ExceptionType}; readiness is fail closed.",
                exception.GetType().FullName));
            CompleteFlight(
                flight,
                CreateSyntheticReport(FailureDescription, TimeSpan.Zero),
                "failure",
                TimeSpan.Zero);
        }
        finally
        {
            // Start disposal off the response path, including providers that block synchronously
            // before returning their ValueTask. The same operation is joined once, never retried.
            var deadlineRelease = flight.Deadline?.ReleaseAsync() ?? Task.CompletedTask;
            ObserveFutureFault(deadlineRelease);
            if (physicalExecution is not null)
                await ObservePhysicalExecutionSettlementAsync(physicalExecution);
            if (physicalExecutionStarted)
                MarkPhysicalExecutionSettled();

            try
            {
                await cancellation.ReleaseAfterExecutionSettlementAsync();
            }
            catch (Exception exception)
            {
                TryLog(() => _logger.LogCritical(
                    "Readiness cancellation resources could not be released because {ExceptionType} was thrown.",
                    exception.GetType().FullName));
            }

            try
            {
                await deadlineRelease.ConfigureAwait(false);
                ClearFlight(flight);
            }
            catch (Exception exception)
            {
                // A failed dispose cannot prove ownership was released. Keep the bounded slot
                // fail closed until restart rather than retrying disposal or allocating timers.
                TryLog(() => _logger.LogCritical(
                    "Readiness deadline resources could not be released because {ExceptionType} was thrown; admission remains closed.",
                    exception.GetType().FullName));
            }
        }
    }

    private async Task<PhysicalReadinessResult> ExecutePhysicalReadinessAsync(
        CancellationToken cancellationToken)
    {
        HealthReport? report = null;
        Exception? runnerException = null;
        try
        {
            report = await _runner.CheckAsync(cancellationToken);
            if (report is null)
                runnerException = new InvalidOperationException("The readiness runner returned no report.");
        }
        catch (Exception exception)
        {
            runnerException = exception;
        }

        try
        {
            return new PhysicalReadinessResult(
                report,
                runnerException,
                _timeProvider.GetTimestamp());
        }
        catch (Exception timestampException)
        {
            return new PhysicalReadinessResult(
                null,
                runnerException ?? timestampException,
                null);
        }
    }

    private static async Task ObservePhysicalExecutionSettlementAsync(
        Task<PhysicalReadinessResult> physicalExecution)
    {
        try
        {
            await physicalExecution;
        }
        catch
        {
            // The published result is already fail closed; settlement only owns slot cleanup.
        }
    }

    private static void ObserveFutureFault(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private (HealthReport Report, string Outcome) Decide(
        PhysicalReadinessResult result,
        TimeSpan duration)
    {
        if (result.Exception is not null || result.Report is null)
        {
            if (result.Exception is not null)
            {
                TryLog(() => _logger.LogError(
                    "Physical readiness aggregate failed with {ExceptionType}; readiness is fail closed.",
                    result.Exception.GetType().FullName));
            }

            return (CreateSyntheticReport(FailureDescription, duration), "failure");
        }

        return (result.Report, result.Report.Status switch
        {
            HealthStatus.Healthy => "healthy",
            HealthStatus.Degraded => "degraded",
            _ => "unhealthy"
        });
    }

    private bool CompletedBeforeDeadline(long startedAtTimestamp, long? completedAtTimestamp)
    {
        if (completedAtTimestamp is null)
            return false;

        var elapsed = _timeProvider.GetElapsedTime(startedAtTimestamp, completedAtTimestamp.Value);
        return elapsed >= TimeSpan.Zero && elapsed < _hardDeadline;
    }

    private TimeSpan GetElapsedOrZero(long startedAtTimestamp, long? completedAtTimestamp)
    {
        if (completedAtTimestamp is null)
            return TimeSpan.Zero;

        try
        {
            var elapsed = _timeProvider.GetElapsedTime(startedAtTimestamp, completedAtTimestamp.Value);
            return elapsed >= TimeSpan.Zero ? elapsed : TimeSpan.Zero;
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }

    // Preserve the coordinator's fixed public reasons without trusting arbitrary check descriptions.
    // Exact name/status/exception/message matching is a finite disclosure allowlist, not provenance.
    internal static string? GetPublicFailureDescription(string name, HealthReportEntry entry)
    {
        if (!string.Equals(name, CoordinatorEntryName, StringComparison.Ordinal)
            || entry.Status != HealthStatus.Unhealthy || entry.Exception is not null)
            return null;

        return entry.Description switch
        {
            DeadlineDescription => DeadlineDescription,
            FailureDescription => FailureDescription,
            ApplicationStoppingDescription => ApplicationStoppingDescription,
            WaiterCapacityDescription => WaiterCapacityDescription,
            _ => null
        };
    }

    private static HealthReport CreateApplicationStoppingReport() =>
        CreateSyntheticReport(ApplicationStoppingDescription, TimeSpan.Zero);

    private static HealthReport CreateSyntheticReport(string description, TimeSpan duration)
    {
        var entries = new Dictionary<string, HealthReportEntry>(StringComparer.Ordinal)
        {
            [CoordinatorEntryName] = new HealthReportEntry(
                HealthStatus.Unhealthy,
                description,
                duration,
                exception: null,
                data: new Dictionary<string, object>(),
                tags: ["ready"])
        };
        return new HealthReport(entries, HealthStatus.Unhealthy, duration);
    }

    private async Task CompleteSettledFlightAsync(
        ReadinessFlight flight,
        (HealthReport Report, string Outcome) result,
        TimeSpan duration)
    {
        // Close signalling and join any first cancellation operation before the fast path clears
        // the slot too. ApplicationStopping may have signalled while the physical result settled.
        await flight.Cancellation.ReleaseAfterExecutionSettlementAsync();
        var deadlineRelease = flight.Deadline?.ReleaseAsync() ?? Task.CompletedTask;
        lock (_flightSync)
        {
            // Already-admitted callers may receive this fresh result without waiting for an
            // untrusted timer's disposal. Later callers must not reuse it as cached Healthy.
            flight.ClosedForNewWaiters = true;
            if (deadlineRelease.IsCompletedSuccessfully)
                ClearFlight(flight);
            CompleteFlight(flight, result.Report, result.Outcome, duration);
        }
        await deadlineRelease.ConfigureAwait(false);
        ClearFlight(flight);
    }

    private void CompleteFlight(
        ReadinessFlight flight,
        HealthReport report,
        string outcome,
        TimeSpan duration)
    {
        bool completed;
        lock (_flightSync)
        {
            if (_applicationStopping != 0)
            {
                report = CreateApplicationStoppingReport();
                outcome = "unhealthy";
                duration = TimeSpan.Zero;
            }

            completed = flight.Report.TrySetResult(report);
        }

        if (!completed)
            return;

        TryRecordExecution(outcome);
        TryRecordDuration(duration);
    }

    private void OnApplicationStopping()
    {
        ReadinessFlight? flight;
        lock (_flightSync)
        {
            if (_disposed != 0 || _applicationStopping != 0)
                return;

            Volatile.Write(ref _applicationStopping, 1);
            flight = _flight;
        }

        if (flight is not null)
        {
            CompleteFlight(
                flight,
                CreateApplicationStoppingReport(),
                "unhealthy",
                TimeSpan.Zero);
            flight.Cancellation.Signal();
        }

        TryLog(() => _logger.LogInformation(
            "ApplicationStopping was observed; readiness admission is permanently closed and any in-flight aggregate was cancelled."));
    }

    private void ClearFlight(ReadinessFlight flight)
    {
        lock (_flightSync)
        {
            if (ReferenceEquals(_flight, flight))
                _flight = null;
        }
    }

    private void TryRecordExecution(string outcome) =>
        _metricPublisher.TryPublish(new(ReadinessMetricPublisher.Kind.Execution, outcome));

    private void TryRecordDuration(TimeSpan duration) =>
        _metricPublisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration, Duration: Math.Max(0, duration.TotalMilliseconds)));

    private void RecordMetric(ReadinessMetricPublisher.Observation observation)
    {
        switch (observation.Kind)
        {
            case ReadinessMetricPublisher.Kind.Execution:
                _executions.Add(1, new KeyValuePair<string, object?>("outcome", observation.Outcome));
                break;
            case ReadinessMetricPublisher.Kind.Duration:
                _duration.Record(observation.Duration);
                break;
            case ReadinessMetricPublisher.Kind.RejectedWaiter:
                _rejectedWaiters.Add(1);
                break;
            default:
                throw new InvalidOperationException("Unreviewed readiness metric kind.");
        }
    }

    private Measurement<long> ObserveActiveExecutions() =>
        new(Volatile.Read(ref _activeExecutions));

    private Measurement<long> ObserveAbandonedRetainedExecutions() =>
        new(Volatile.Read(ref _abandonedRetainedExecutions));

    private Measurement<long> ObserveRetainedCancellation() =>
        new(Volatile.Read(ref _flight)?.Cancellation.IsPending == true ? 1L : 0L);

    private Measurement<long> ObserveActiveWaiters() =>
        new(Volatile.Read(ref _activeWaiters));

    private void TryRecordRejectedWaiter() =>
        _metricPublisher.TryPublish(new(ReadinessMetricPublisher.Kind.RejectedWaiter));

    private void MarkPhysicalExecutionStarted()
    {
        Volatile.Write(ref _abandonedRetainedExecutions, 0);
        Volatile.Write(ref _activeExecutions, 1);
    }

    private void MarkPhysicalExecutionAbandonedRetained(
        Task<PhysicalReadinessResult>? physicalExecution)
    {
        if (physicalExecution is not null && !physicalExecution.IsCompleted)
            Volatile.Write(ref _abandonedRetainedExecutions, 1);
    }

    private void MarkPhysicalExecutionSettled()
    {
        Volatile.Write(ref _abandonedRetainedExecutions, 0);
        Volatile.Write(ref _activeExecutions, 0);
    }

    private void TryLog(Action log) => _logDispatcher.TryLog(log);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _metricPublisher.Close();
        _logDispatcher.Close();
        _applicationStoppingRegistration.Dispose();
        _meter.Dispose();
    }

    private sealed record PhysicalReadinessResult(
        HealthReport? Report,
        Exception? Exception,
        long? CompletedAtTimestamp);

    private sealed class ReadinessFlight(ReadinessCancellationController cancellation)
    {
        public ReadinessCancellationController Cancellation { get; } = cancellation;
        public ReadinessDeadline? Deadline { get; set; }
        // Accessed only under _flightSync; distinct from the report for admitted waiters.
        public bool ClosedForNewWaiters { get; set; }
        public TaskCompletionSource<HealthReport> Report { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ReadinessDeadline
    {
        private readonly object _sync = new();
        private readonly ITimer? _timer;
        private Task? _release;

        public ReadinessDeadline(Task completion, ITimer? timer = null)
        {
            Completion = completion
                ?? throw new InvalidOperationException("The readiness deadline source returned no task.");
            _timer = timer;
        }

        public Task Completion { get; }

        public static ReadinessDeadline Start(TimeSpan delay, TimeProvider timeProvider)
        {
            // Match Task.Delay's timer boundary: do not capture request AsyncLocals in a
            // scheduled timer. Restore only suppression owned here, never the caller's.
            if (ExecutionContext.IsFlowSuppressed())
                return CreateTimer(delay, timeProvider);
            using (ExecutionContext.SuppressFlow())
                return CreateTimer(delay, timeProvider);
        }

        private static ReadinessDeadline CreateTimer(TimeSpan delay, TimeProvider timeProvider)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timer = timeProvider.CreateTimer(
                static state => ((TaskCompletionSource)state!).TrySetResult(),
                completion, delay, Timeout.InfiniteTimeSpan);
            return new ReadinessDeadline(completion.Task, timer);
        }

        public Task ReleaseAsync()
        {
            lock (_sync)
            {
                return _release ??= _timer is null
                    ? Task.CompletedTask // The legacy manual-task seam owns no timer.
                    : Task.Run(async () => await _timer.DisposeAsync().ConfigureAwait(false));
            }
        }
    }

    private sealed class ReadinessCancellationController
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _source = new();
        private readonly CancellationToken _token;
        private readonly ILogger<AgentReadinessCoordinator> _logger;
        private Task? _cancellationTask;
        private bool _released;

        private readonly ReadinessLogDispatcher _logDispatcher;

        private void TryLog(Action log) => _logDispatcher.TryLog(log);

        public ReadinessCancellationController(
            ILogger<AgentReadinessCoordinator> logger,
            ReadinessLogDispatcher logDispatcher)
        {
            _logger = logger;
            _logDispatcher = logDispatcher;
            _token = _source.Token;
        }

        public CancellationToken Token => _token;

        public bool IsPending => Volatile.Read(ref _cancellationTask) is { IsCompleted: false };

        public void Signal()
        {
            Task cancellationTask;
            lock (_sync)
            {
                if (_released || _cancellationTask is not null)
                    return;

                try
                {
                    cancellationTask = _source.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception exception)
                {
                    TryLog(() => _logger.LogWarning(
                        "Readiness aggregate cancellation could not be signalled because {ExceptionType} was thrown.",
                        exception.GetType().FullName));
                    return;
                }

                _cancellationTask = cancellationTask;
            }

            // Preserve the first CancelAsync task: repeated CancelAsync calls may return a
            // completed task even while callbacks from the original cancellation still run.
            ObserveFutureFault(cancellationTask);
        }

        public async Task ReleaseAfterExecutionSettlementAsync()
        {
            Task? cancellationTask;
            lock (_sync)
            {
                if (_released)
                    return;

                // Linearize against Signal before taking ownership of source disposal.
                _released = true;
                cancellationTask = _cancellationTask;
            }

            try
            {
                if (cancellationTask is not null)
                    await cancellationTask.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // A callback failure is observed, not retried, and cannot replace the published
                // fail-closed report or skip disposal once the cancellation operation settles.
                TryLog(() => _logger.LogWarning(
                    "Readiness cancellation callback failed with {ExceptionType}.",
                    exception.GetBaseException().GetType().FullName));
            }
            finally
            {
                _source.Dispose();
            }
        }
    }
}
