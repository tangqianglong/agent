using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;

namespace CodingAgent.Api.Jobs;

public sealed record AgentSubmissionAdmissionState(
    AgentSubmissionAdmissionMode Mode,
    long Version,
    DateTimeOffset UpdatedAt);

public interface IAgentSubmissionAdmissionStateSource
{
    Task<AgentSubmissionAdmissionState?> ReadAsync(CancellationToken cancellationToken = default);
}

public enum AgentSubmissionAdmissionOutcome
{
    Open,
    Frozen,
    Unavailable
}

public sealed record AgentSubmissionAdmissionDecision(
    AgentSubmissionAdmissionOutcome Outcome,
    TimeSpan RetryAfter)
{
    public bool CanSubmit => Outcome == AgentSubmissionAdmissionOutcome.Open;
}

public interface IAgentSubmissionAdmissionGate
{
    TimeSpan RetryAfter { get; }

    Task<AgentSubmissionAdmissionDecision> CheckAsync(CancellationToken cancellationToken = default);
}

public sealed class AgentJobSubmissionUnavailableException(TimeSpan retryAfter)
    : InvalidOperationException("New agent submissions are temporarily unavailable.")
{
    public TimeSpan RetryAfter { get; } = retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.FromSeconds(30);
}

public static class AgentSubmissionAdmissionGateExtensions
{
    public static async Task EnsureCanSubmitAsync(
        this IAgentSubmissionAdmissionGate gate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gate);
        var decision = await gate.CheckAsync(cancellationToken);
        if (!decision.CanSubmit)
            throw new AgentJobSubmissionUnavailableException(decision.RetryAfter);
    }
}

public sealed class AgentSubmissionAdmissionGate : IAgentSubmissionAdmissionGate, IDisposable
{
    public const string MeterName = "CodingAgent.SubmissionAdmission";
    public const string DecisionMetricName = "coding_agent.submission_admission.decisions";
    public const string RefreshDelayMetricName = "coding_agent.submission_admission.refresh_delay";
    public const string RefreshAbandonmentMetricName = "coding_agent.submission_admission.refresh_abandonments";
    public const string ActiveRefreshMetricName = "coding_agent.submission_admission.refreshes.active";
    public const string AbandonedRetainedRefreshMetricName =
        "coding_agent.submission_admission.refreshes.abandoned_retained";

    public const string ObserverRetainedMetricName = "coding_agent.submission_admission.observers.retained";
    public const string ObserverDroppedMetricName = "coding_agent.submission_admission.observers.dropped";
    public const string ObserverFaultedMetricName = "coding_agent.submission_admission.observers.faulted";

    private const string MeterVersion = "1.0.0";

    private readonly IAgentSubmissionAdmissionStateSource _source;
    private readonly Meter _meter;
    private readonly Histogram<double> _refreshDelay;
    private readonly long[] _decisionTotals = new long[3];
    private long _refreshAbandonmentTotal;
    private readonly SubmissionAdmissionObserverDispatcher _logDispatcher;
    private readonly SubmissionAdmissionObserverDispatcher _histogramDispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AgentSubmissionAdmissionGate> _logger;
    private readonly object _refreshSync = new();
    private readonly TimeSpan _cacheTtl;
    private readonly TimeSpan _refreshTimeout;
    private readonly TimeSpan _maxFutureClockSkew;
    private readonly AgentSubmissionAdmissionCacheDelay _cacheDelay;
    private readonly Func<TimeSpan, Task> _deadlineDelay;
    private CacheEntry? _cache;
    private RefreshFlight? _refreshFlight;
    private AgentSubmissionAdmissionState? _lastAcceptedState;
    private long _activeRefreshes;
    private long _abandonedRetainedRefreshes;
    private int _disposed;

    public AgentSubmissionAdmissionGate(
        IAgentSubmissionAdmissionStateSource source,
        AgentSubmissionAdmissionOptions options,
        TimeProvider timeProvider,
        ILogger<AgentSubmissionAdmissionGate> logger)
        : this(
            source,
            options,
            timeProvider,
            logger,
            Random.Shared.NextDouble,
            delay => Task.Delay(delay, timeProvider, CancellationToken.None))
    {
    }

    internal AgentSubmissionAdmissionGate(
        IAgentSubmissionAdmissionStateSource source,
        AgentSubmissionAdmissionOptions options,
        TimeProvider timeProvider,
        ILogger<AgentSubmissionAdmissionGate> logger,
        Func<double> nextRandomDouble,
        Func<TimeSpan, Task> deadlineDelay)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(nextRandomDouble);
        ArgumentNullException.ThrowIfNull(deadlineDelay);

        _source = source;
        _timeProvider = timeProvider;
        _logger = logger;
        _cacheTtl = TimeSpan.FromMilliseconds(options.CacheTtlMilliseconds);
        _refreshTimeout = TimeSpan.FromSeconds(options.RefreshTimeoutSeconds);
        _maxFutureClockSkew = TimeSpan.FromSeconds(options.MaxFutureClockSkewSeconds);
        _cacheDelay = new AgentSubmissionAdmissionCacheDelay(
            options.RefreshJitterRatio,
            nextRandomDouble);
        _deadlineDelay = deadlineDelay;
        RetryAfter = TimeSpan.FromSeconds(options.RetryAfterSeconds);

        _logDispatcher = new SubmissionAdmissionObserverDispatcher();
        try
        {
            _histogramDispatcher = new SubmissionAdmissionObserverDispatcher();
            _meter = new Meter(MeterName, MeterVersion);
            _meter.CreateObservableCounter(
                DecisionMetricName,
                ObserveDecisions,
                unit: "{decision}",
                description: "Submission admission decisions by low-cardinality outcome.");
            _refreshDelay = _meter.CreateHistogram<double>(
                RefreshDelayMetricName,
                unit: "ms",
                description: "Effective shortening-only submission admission cache lifetime.");
            _meter.CreateObservableCounter(
                RefreshAbandonmentMetricName,
                () => Volatile.Read(ref _refreshAbandonmentTotal),
                unit: "{refresh}",
                description: "Physical submission admission refreshes that exceeded the coordinator hard deadline.");
            _meter.CreateObservableUpDownCounter(
                ActiveRefreshMetricName,
                ObserveActiveRefreshes,
                unit: "{refresh}",
                description: "Physical submission admission refreshes currently retaining the per-process slot.");
            _meter.CreateObservableUpDownCounter(
                AbandonedRetainedRefreshMetricName,
                ObserveAbandonedRetainedRefreshes,
                unit: "{refresh}",
                description: "Abandoned physical refreshes still retaining the per-process slot before settlement.");
            _meter.CreateObservableUpDownCounter(
                ObserverRetainedMetricName,
                () => ObserveDispatchers(_logDispatcher.Retained, _histogramDispatcher.Retained),
                unit: "{callback}",
                description: "Queued and physically active diagnostic callbacks, bounded to 64 per plane.");
            _meter.CreateObservableCounter(
                ObserverDroppedMetricName,
                () => ObserveDispatchers(_logDispatcher.Dropped, _histogramDispatcher.Dropped),
                unit: "{callback}",
                description: "Diagnostic callbacks discarded due to capacity, recursion, or closing.");
            _meter.CreateObservableCounter(
                ObserverFaultedMetricName,
                () => ObserveDispatchers(_logDispatcher.Faulted, _histogramDispatcher.Faulted),
                unit: "{callback}",
                description: "Diagnostic callbacks that threw during delivery, without retry.");
        }
        catch
        {
            _logDispatcher.Close();
            _histogramDispatcher?.Close();
            _meter?.Dispose();
            throw;
        }
    }

    public TimeSpan RetryAfter { get; }

    internal Meter TelemetryMeter => _meter;

    internal bool RefreshInFlight
    {
        get
        {
            lock (_refreshSync)
                return _refreshFlight is not null;
        }
    }

    public async Task<AgentSubmissionAdmissionDecision> CheckAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var cached = Volatile.Read(ref _cache);
        if (cached is not null && IsFresh(cached))
            return TryRecordDecision(cached.Decision);

        var flight = GetOrStartRefresh();
        var decision = await flight.Decision.Task.WaitAsync(cancellationToken);
        return TryRecordDecision(decision);
    }

    private RefreshFlight GetOrStartRefresh()
    {
        lock (_refreshSync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var cached = Volatile.Read(ref _cache);
            if (cached is not null && IsFresh(cached))
                return RefreshFlight.Completed(cached.Decision);

            if (_refreshFlight is not null)
                return _refreshFlight;

            var flight = new RefreshFlight();
            _refreshFlight = flight;
            _ = RunRefreshFlightAsync(flight);
            return flight;
        }
    }

    private async Task RunRefreshFlightAsync(RefreshFlight flight)
    {
        Task<PhysicalRefreshResult>? physicalRefresh = null;
        var physicalRefreshStarted = false;
        var refreshCancellation = new RefreshCancellationController(_logger, TryLog);
        try
        {
            var startedAtTimestamp = _timeProvider.GetTimestamp();
            // A source can block before returning its Task. Isolate that synchronous portion so the
            // coordinator can still establish and enforce its own hard deadline.
            MarkPhysicalRefreshStarted();
            physicalRefreshStarted = true;
            physicalRefresh = Task.Run(
                () => ReadPhysicalStateAsync(refreshCancellation.Token),
                CancellationToken.None);
            var deadline = _deadlineDelay(_refreshTimeout)
                ?? throw new InvalidOperationException("The submission admission deadline source returned no task.");
            var completed = await Task.WhenAny(physicalRefresh, deadline);
            if (ReferenceEquals(completed, deadline) && deadline.IsFaulted)
                _ = deadline.Exception;

            if (physicalRefresh.IsCompleted)
            {
                var physicalResult = await physicalRefresh;
                if (CompletedBeforeDeadline(startedAtTimestamp, physicalResult.CompletedAtTimestamp))
                {
                    MarkPhysicalRefreshSettled();
                    physicalRefreshStarted = false;
                    CompleteSettledFlight(flight, Decide(physicalResult));
                    return;
                }
            }

            refreshCancellation.Signal();
            MarkPhysicalRefreshAbandonedRetained(physicalRefresh);
            TryLog(() => _logger.LogError(
                "Submission admission state refresh exceeded the coordinator hard deadline; new submissions are denied."));
            TryRecordRefreshAbandonment();
            CompleteFlight(flight, Denied(AgentSubmissionAdmissionOutcome.Unavailable));
        }
        catch (Exception exception)
        {
            refreshCancellation.Signal();
            MarkPhysicalRefreshAbandonedRetained(physicalRefresh);
            var exceptionType = exception.GetType().FullName;
            TryLog(() => _logger.LogError(
                "Submission admission refresh coordination failed with {ExceptionType}; new submissions are denied.",
                exceptionType));
            CompleteFlight(flight, Denied(AgentSubmissionAdmissionOutcome.Unavailable));
        }
        finally
        {
            if (physicalRefresh is not null)
                await ObservePhysicalRefreshSettlementAsync(physicalRefresh);
            if (physicalRefreshStarted)
                MarkPhysicalRefreshSettled();

            try
            {
                refreshCancellation.ReleaseAfterRefreshSettlement();
            }
            catch (Exception exception)
            {
                var exceptionType = exception.GetType().FullName;
                TryLog(() => _logger.LogCritical(
                    "Submission admission refresh cancellation resources could not be released because {ExceptionType} was thrown.",
                    exceptionType));
            }

            ClearRefreshFlight(flight);
        }
    }

    private async Task<PhysicalRefreshResult> ReadPhysicalStateAsync(CancellationToken cancellationToken)
    {
        AgentSubmissionAdmissionState? state = null;
        Exception? sourceException = null;
        try
        {
            state = await _source.ReadAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            sourceException = exception;
        }

        try
        {
            return new PhysicalRefreshResult(state, sourceException, _timeProvider.GetTimestamp());
        }
        catch (Exception timestampException)
        {
            return new PhysicalRefreshResult(null, sourceException ?? timestampException, null);
        }
    }

    private static async Task ObservePhysicalRefreshSettlementAsync(Task<PhysicalRefreshResult> physicalRefresh)
    {
        try
        {
            await physicalRefresh;
        }
        catch
        {
            // The coordinator decision is already fail closed; settlement only owns slot cleanup.
        }
    }

    private void CompleteSettledFlight(
        RefreshFlight flight,
        AgentSubmissionAdmissionDecision decision)
    {
        TryPublish(decision);
        // Once the physical read has settled, publish the cache and release the slot before waking
        // waiters. A waiter may advance a test clock or immediately observe an expired cache.
        ClearRefreshFlight(flight);
        flight.Decision.TrySetResult(decision);
    }

    private void CompleteFlight(
        RefreshFlight flight,
        AgentSubmissionAdmissionDecision decision)
    {
        TryPublish(decision);
        flight.Decision.TrySetResult(decision);
    }

    private AgentSubmissionAdmissionDecision Decide(PhysicalRefreshResult result)
    {
        if (result.Exception is not null)
        {
            var exceptionType = result.Exception.GetType().FullName;
            TryLog(() => _logger.LogError(
                "Submission admission state refresh failed with {ExceptionType}; new submissions are denied.",
                exceptionType));
            return Denied(AgentSubmissionAdmissionOutcome.Unavailable);
        }

        if (!TryValidateAndAccept(result.State, out var accepted))
        {
            TryLog(() => _logger.LogError(
                "Submission admission state is invalid or regressed; new submissions are denied."));
            return Denied(AgentSubmissionAdmissionOutcome.Unavailable);
        }

        return accepted.Mode == AgentSubmissionAdmissionMode.Open
            ? new AgentSubmissionAdmissionDecision(AgentSubmissionAdmissionOutcome.Open, RetryAfter)
            : Denied(AgentSubmissionAdmissionOutcome.Frozen);
    }

    private bool TryValidateAndAccept(
        AgentSubmissionAdmissionState? candidate,
        out AgentSubmissionAdmissionState accepted)
    {
        accepted = null!;
        if (candidate is null ||
            !Enum.IsDefined(candidate.Mode) ||
            candidate.Version <= 0 ||
            candidate.UpdatedAt < DateTimeOffset.UnixEpoch ||
            candidate.UpdatedAt > _timeProvider.GetUtcNow() + _maxFutureClockSkew)
        {
            return false;
        }

        var previous = _lastAcceptedState;
        if (previous is not null)
        {
            if (candidate.Version < previous.Version)
                return false;
            if (candidate.Version == previous.Version &&
                (candidate.Mode != previous.Mode || candidate.UpdatedAt != previous.UpdatedAt))
            {
                return false;
            }
            if (candidate.Version > previous.Version && candidate.UpdatedAt < previous.UpdatedAt)
                return false;
        }

        _lastAcceptedState = candidate;
        accepted = candidate;
        return true;
    }

    private bool CompletedBeforeDeadline(long startedAtTimestamp, long? completedAtTimestamp)
    {
        if (completedAtTimestamp is null)
            return false;

        var elapsed = _timeProvider.GetElapsedTime(startedAtTimestamp, completedAtTimestamp.Value);
        return elapsed >= TimeSpan.Zero && elapsed < _refreshTimeout;
    }

    private void TryPublish(AgentSubmissionAdmissionDecision decision)
    {
        try
        {
            Publish(decision);
        }
        catch (Exception exception)
        {
            var exceptionType = exception.GetType().FullName;
            TryLog(() => _logger.LogError(
                "Submission admission cache publication failed with {ExceptionType}; the current decision remains authoritative.",
                exceptionType));
        }
    }

    private void Publish(AgentSubmissionAdmissionDecision decision)
    {
        TimeSpan refreshAfter;
        try
        {
            refreshAfter = _cacheDelay.Apply(_cacheTtl);
        }
        catch (Exception exception)
        {
            refreshAfter = _cacheTtl;
            var exceptionType = exception.GetType().FullName;
            TryLog(() => _logger.LogWarning(
                "Submission admission cache jitter failed with {ExceptionType}; using the configured maximum lifetime.",
                exceptionType));
        }

        Volatile.Write(
            ref _cache,
            new CacheEntry(decision, _timeProvider.GetTimestamp(), refreshAfter));
        TryRecordRefreshDelay(refreshAfter);
    }

    private bool IsFresh(CacheEntry cached)
    {
        var elapsed = _timeProvider.GetElapsedTime(
            cached.CachedAtTimestamp,
            _timeProvider.GetTimestamp());
        return elapsed >= TimeSpan.Zero && elapsed < cached.RefreshAfter;
    }

    private void ClearRefreshFlight(RefreshFlight flight)
    {
        lock (_refreshSync)
        {
            if (ReferenceEquals(_refreshFlight, flight))
                _refreshFlight = null;
        }
    }

    private AgentSubmissionAdmissionDecision Denied(AgentSubmissionAdmissionOutcome outcome) =>
        new(outcome, RetryAfter);

    private AgentSubmissionAdmissionDecision TryRecordDecision(
        AgentSubmissionAdmissionDecision decision)
    {
        var index = decision.Outcome switch
        {
            AgentSubmissionAdmissionOutcome.Open => 0,
            AgentSubmissionAdmissionOutcome.Frozen => 1,
            _ => 2
        };
        IncrementSaturating(ref _decisionTotals[index]);
        return decision;
    }

    private IEnumerable<Measurement<long>> ObserveDecisions()
    {
        yield return new(Volatile.Read(ref _decisionTotals[0]), new KeyValuePair<string, object?>("outcome", "open"));
        yield return new(Volatile.Read(ref _decisionTotals[1]), new KeyValuePair<string, object?>("outcome", "frozen"));
        yield return new(Volatile.Read(ref _decisionTotals[2]), new KeyValuePair<string, object?>("outcome", "unavailable"));
    }

    private static IEnumerable<Measurement<long>> ObserveDispatchers(long logs, long histogram)
    {
        yield return new(logs, new KeyValuePair<string, object?>("plane", "logs"));
        yield return new(histogram, new KeyValuePair<string, object?>("plane", "histogram"));
    }

    private static void IncrementSaturating(ref long total)
    {
        var current = Volatile.Read(ref total);
        while (current != long.MaxValue)
        {
            var observed = Interlocked.CompareExchange(ref total, current + 1, current);
            if (observed == current) return;
            current = observed;
        }
    }

    private void TryRecordRefreshDelay(TimeSpan refreshAfter)
    {
        // A histogram keeps distribution semantics, but delivery is bounded and best effort.
        // No listener runs on the cache-publication/deadline/request path.
        if (_refreshDelay.Enabled)
        {
            var milliseconds = refreshAfter.TotalMilliseconds;
            _histogramDispatcher.TryEnqueue(() => _refreshDelay.Record(milliseconds));
        }
    }

    private void TryRecordRefreshAbandonment() => IncrementSaturating(ref _refreshAbandonmentTotal);

    private Measurement<long> ObserveActiveRefreshes() =>
        new(Volatile.Read(ref _activeRefreshes));

    private Measurement<long> ObserveAbandonedRetainedRefreshes() =>
        new(Volatile.Read(ref _abandonedRetainedRefreshes));

    private void MarkPhysicalRefreshStarted()
    {
        Volatile.Write(ref _abandonedRetainedRefreshes, 0);
        Volatile.Write(ref _activeRefreshes, 1);
    }

    private void MarkPhysicalRefreshAbandonedRetained(Task<PhysicalRefreshResult>? physicalRefresh)
    {
        if (physicalRefresh is not null && !physicalRefresh.IsCompleted)
            Volatile.Write(ref _abandonedRetainedRefreshes, 1);
    }

    private void MarkPhysicalRefreshSettled()
    {
        Volatile.Write(ref _abandonedRetainedRefreshes, 0);
        Volatile.Write(ref _activeRefreshes, 0);
    }

    private void TryLog(Action log) => _logDispatcher.TryEnqueue(log);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Never wait for in-process observers; claimed callbacks retain custody until settlement.
        _logDispatcher.Close();
        _histogramDispatcher.Close();
        _meter.Dispose();
    }

    private sealed record CacheEntry(
        AgentSubmissionAdmissionDecision Decision,
        long CachedAtTimestamp,
        TimeSpan RefreshAfter);

    private sealed record PhysicalRefreshResult(
        AgentSubmissionAdmissionState? State,
        Exception? Exception,
        long? CompletedAtTimestamp);

    private sealed class RefreshCancellationController
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _source = new();
        private readonly CancellationToken _token;
        private readonly ILogger<AgentSubmissionAdmissionGate> _logger;
        private readonly Action<Action> _tryLog;
        private Task? _cancellationTask;
        private bool _released;

        public RefreshCancellationController(ILogger<AgentSubmissionAdmissionGate> logger, Action<Action> tryLog)
        {
            _logger = logger;
            _tryLog = tryLog;
            _token = _source.Token;
        }

        public CancellationToken Token => _token;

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
                    var exceptionType = exception.GetType().FullName;
                    var logger = _logger;
                    _tryLog(() => logger.LogWarning(
                        "Submission admission refresh cancellation could not be signalled because {ExceptionType} was thrown.",
                        exceptionType));
                    return;
                }

                _cancellationTask = cancellationTask;
            }

            _ = cancellationTask.ContinueWith(
                static (completed, state) =>
                {
                    if (completed.Exception is { } exception)
                    {
                        var controller = (RefreshCancellationController)state!;
                        var logger = controller._logger;
                        var exceptionType = exception.GetBaseException().GetType().FullName;
                        controller._tryLog(() => logger.LogWarning(
                            "Submission admission refresh cancellation callback failed with {ExceptionType}.",
                            exceptionType));
                    }
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public void ReleaseAfterRefreshSettlement()
        {
            Task? cancellationTask;
            lock (_sync)
            {
                if (_released)
                    return;

                _released = true;
                cancellationTask = _cancellationTask;
            }

            if (cancellationTask is null || cancellationTask.IsCompleted)
            {
                _source.Dispose();
                return;
            }

            _ = cancellationTask.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                _source,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private sealed class RefreshFlight
    {
        public TaskCompletionSource<AgentSubmissionAdmissionDecision> Decision { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static RefreshFlight Completed(AgentSubmissionAdmissionDecision decision)
        {
            var flight = new RefreshFlight();
            flight.Decision.SetResult(decision);
            return flight;
        }
    }
}
