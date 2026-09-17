using System.Diagnostics;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;

namespace CodingAgent.Infrastructure.Agents;

public interface IAgentPromptMemoryGate
{
    ValueTask<IDisposable> AcquireAsync(int maximumPromptCharacters, CancellationToken cancellationToken);
}

/// <summary>
/// Process-wide weighted FIFO admission for prompt materialization. The queue and wait duration are
/// bounded so callers cannot retain an unbounded number of tasks, cancellation registrations, or
/// prompt-building state while all character reservations are in use.
/// </summary>
public sealed class AgentPromptMemoryGate : IAgentPromptMemoryGate
{
    private readonly object _sync = new();
    private readonly long _capacityCharacters;
    private readonly int _maximumWaiters;
    private readonly TimeSpan _admissionTimeout;
    private readonly Func<TimeSpan, CancellationTokenSource> _timeoutSourceFactory;
    private readonly LinkedList<Waiter> _waiters = [];
    private long _availableCharacters;

    public AgentPromptMemoryGate(long capacityCharacters)
        : this(
            capacityCharacters,
            AgentOptions.MaximumPromptMemoryWaiters,
            TimeSpan.FromSeconds(AgentOptions.PromptMemoryAdmissionTimeoutSeconds))
    {
    }

    public AgentPromptMemoryGate(
        long capacityCharacters,
        int maximumWaiters,
        TimeSpan admissionTimeout)
        : this(
            capacityCharacters,
            maximumWaiters,
            admissionTimeout,
            static timeout => new CancellationTokenSource(timeout))
    {
    }

    internal AgentPromptMemoryGate(
        long capacityCharacters,
        int maximumWaiters,
        TimeSpan admissionTimeout,
        Func<TimeSpan, CancellationTokenSource> timeoutSourceFactory)
    {
        if (capacityCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacityCharacters));
        if (maximumWaiters <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumWaiters));
        if (admissionTimeout <= TimeSpan.Zero || admissionTimeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(admissionTimeout));
        ArgumentNullException.ThrowIfNull(timeoutSourceFactory);

        _capacityCharacters = capacityCharacters;
        _maximumWaiters = maximumWaiters;
        _admissionTimeout = admissionTimeout;
        _timeoutSourceFactory = timeoutSourceFactory;
        _availableCharacters = capacityCharacters;
    }

    public long CapacityCharacters => _capacityCharacters;
    public int MaximumWaiters => _maximumWaiters;
    public TimeSpan AdmissionTimeout => _admissionTimeout;

    internal long ReservedCharacters
    {
        get
        {
            lock (_sync)
                return _capacityCharacters - _availableCharacters;
        }
    }

    internal long QueuedCharacters
    {
        get
        {
            lock (_sync)
                return _waiters.Sum(static waiter => waiter.Weight);
        }
    }

    internal int WaitingCount
    {
        get
        {
            lock (_sync)
                return _waiters.Count;
        }
    }

    public ValueTask<IDisposable> AcquireAsync(
        int maximumPromptCharacters,
        CancellationToken cancellationToken)
    {
        var weight = Math.Max(1L, maximumPromptCharacters);
        if (weight > _capacityCharacters)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumPromptCharacters),
                maximumPromptCharacters,
                $"Prompt reservation must not exceed the process capacity {_capacityCharacters} characters.");
        }
        cancellationToken.ThrowIfCancellationRequested();

        Waiter? waiter = null;
        IDisposable? immediateLease = null;
        List<AdmissionWaitMeasurement>? measurements = null;
        AgentPromptMemoryAdmissionRejectedException? rejection = null;
        lock (_sync)
        {
            // Timer/cancellation callbacks may be delayed. Reclaim terminal heads before
            // evaluating FIFO capacity and the bounded queue for this new arrival.
            DispatchLocked(ref measurements);
            if (_waiters.Count == 0 && weight <= _availableCharacters)
                immediateLease = GrantLocked(weight);
            else if (_waiters.Count >= _maximumWaiters)
            {
                rejection = new AgentPromptMemoryAdmissionRejectedException(
                    AgentPromptMemoryAdmissionFailure.QueueFull,
                    weight,
                    _capacityCharacters,
                    _admissionTimeout);
            }
            else
            {
                waiter = new Waiter(weight, cancellationToken);
                waiter.Node = _waiters.AddLast(waiter);
                waiter.QueuedTimestamp = Stopwatch.GetTimestamp();
                waiter.QueuedCharactersTelemetryCounted =
                    AgentPromptMemoryTelemetry.TryChangeQueuedCharacters(weight);
                waiter.WaiterTelemetryCounted = AgentPromptMemoryTelemetry.TryChangeWaiters(1);
            }
        }

        RecordAdmissionWaits(measurements);
        if (immediateLease is not null)
            return ValueTask.FromResult(immediateLease);

        if (rejection is not null)
        {
            // Counter callbacks are user code under MeterListener. Never invoke them while the
            // admission lock is held, even though exceptions are contained by telemetry helpers.
            AgentPromptMemoryTelemetry.RecordAdmissionRejection(
                AgentPromptMemoryAdmissionFailure.QueueFull);
            throw rejection;
        }

        var queuedWaiter = waiter!;
        try
        {
            queuedWaiter.TimeoutSource = _timeoutSourceFactory(_admissionTimeout);
            queuedWaiter.CallerRegistration = cancellationToken.UnsafeRegister(
                static state =>
                {
                    var registration = (WaiterRegistration)state!;
                    registration.Gate.CancelWaiter(registration.Waiter);
                },
                new WaiterRegistration(this, queuedWaiter));
            queuedWaiter.TimeoutRegistration = queuedWaiter.TimeoutSource.Token.UnsafeRegister(
                static state =>
                {
                    var registration = (WaiterRegistration)state!;
                    registration.Gate.TimeoutWaiter(registration.Waiter);
                },
                new WaiterRegistration(this, queuedWaiter));
            return WaitForLeaseAsync(queuedWaiter);
        }
        catch
        {
            var orphanedLease = RemoveFailedWaiter(queuedWaiter);
            try
            {
                queuedWaiter.DisposeRegistrations();
            }
            catch
            {
                // Registration cleanup is best effort; the setup failure remains authoritative.
            }

            orphanedLease?.Dispose();
            throw;
        }
    }

    private async ValueTask<IDisposable> WaitForLeaseAsync(Waiter waiter)
    {
        try
        {
            var lease = await waiter.Completion.Task.ConfigureAwait(false);
            if (!waiter.CallerCancellationToken.IsCancellationRequested)
                return lease;

            lease.Dispose();
            AgentPromptMemoryTelemetry.RecordAdmissionCancellation();
            waiter.CallerCancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Unreachable cancellation state.");
        }
        finally
        {
            waiter.DisposeRegistrations();
        }
    }

    private void CancelWaiter(Waiter waiter)
    {
        if (!TryRemoveWaiter(waiter, AgentPromptMemoryTelemetry.CancelledOutcome))
            return;

        waiter.Completion.TrySetCanceled(waiter.CallerCancellationToken);
    }

    private void TimeoutWaiter(Waiter waiter)
    {
        if (!TryRemoveWaiter(waiter, AgentPromptMemoryTelemetry.CapacityTimeoutOutcome))
            return;

        waiter.Completion.TrySetException(
            new AgentPromptMemoryAdmissionRejectedException(
                AgentPromptMemoryAdmissionFailure.CapacityTimeout,
                waiter.Weight,
                _capacityCharacters,
                _admissionTimeout));
    }

    private bool TryRemoveWaiter(Waiter waiter, string outcome)
    {
        List<AdmissionWaitMeasurement>? measurements = null;
        bool removed;
        lock (_sync)
        {
            removed = RemoveWaiterLocked(waiter, outcome, ref measurements);
            if (removed)
                DispatchLocked(ref measurements);
        }

        RecordAdmissionWaits(measurements);
        return removed;
    }

    private bool RemoveWaiterLocked(
        Waiter waiter,
        string outcome,
        ref List<AdmissionWaitMeasurement>? measurements)
    {
        if (waiter.Node?.List is null)
            return false;

        _waiters.Remove(waiter.Node);
        waiter.Node = null;
        if (waiter.QueuedCharactersTelemetryCounted)
        {
            _ = AgentPromptMemoryTelemetry.TryChangeQueuedCharacters(-waiter.Weight);
            waiter.QueuedCharactersTelemetryCounted = false;
        }

        if (waiter.WaiterTelemetryCounted)
        {
            _ = AgentPromptMemoryTelemetry.TryChangeWaiters(-1);
            waiter.WaiterTelemetryCounted = false;
        }

        (measurements ??= []).Add(new AdmissionWaitMeasurement(waiter.QueuedTimestamp, outcome));
        return true;
    }

    private IDisposable? RemoveFailedWaiter(Waiter waiter)
    {
        List<AdmissionWaitMeasurement>? measurements = null;
        IDisposable? orphanedLease;
        lock (_sync)
        {
            if (RemoveWaiterLocked(
                    waiter,
                    AgentPromptMemoryTelemetry.SetupFailureOutcome,
                    ref measurements))
            {
                DispatchLocked(ref measurements);
                orphanedLease = null;
            }
            else
            {
                orphanedLease = waiter.Completion.Task.IsCompletedSuccessfully
                    ? waiter.Completion.Task.GetAwaiter().GetResult()
                    : null;
            }
        }

        RecordAdmissionWaits(measurements);
        return orphanedLease;
    }

    private Lease GrantLocked(long weight)
    {
        _availableCharacters -= weight;
        AgentPromptMemoryTelemetry.ChangeReservedCharacters(weight);
        return new Lease(this, weight);
    }

    private void Release(long weight)
    {
        List<AdmissionWaitMeasurement>? measurements = null;
        lock (_sync)
        {
            _availableCharacters = checked(_availableCharacters + weight);
            if (_availableCharacters > _capacityCharacters)
                throw new InvalidOperationException("Prompt memory gate was released more than once.");
            AgentPromptMemoryTelemetry.ChangeReservedCharacters(-weight);
            DispatchLocked(ref measurements);
        }

        RecordAdmissionWaits(measurements);
    }

    private void DispatchLocked(ref List<AdmissionWaitMeasurement>? measurements)
    {
        while (_waiters.First is { } node)
        {
            var waiter = node.Value;
            if (waiter.Completion.Task.IsCompleted)
            {
                _ = RemoveWaiterLocked(
                    waiter,
                    AgentPromptMemoryTelemetry.CompletedCleanupOutcome,
                    ref measurements);
                continue;
            }
            // Queue timestamps, not callback scheduling, define admission eligibility.
            // Check before weight-fit so an expired oversized head cannot pin the FIFO.
            if (waiter.CallerCancellationToken.IsCancellationRequested)
            {
                _ = RemoveWaiterLocked(waiter, AgentPromptMemoryTelemetry.CancelledOutcome, ref measurements);
                waiter.Completion.TrySetCanceled(waiter.CallerCancellationToken);
                continue;
            }

            if (Stopwatch.GetElapsedTime(waiter.QueuedTimestamp) >= _admissionTimeout ||
                waiter.TimeoutSource?.IsCancellationRequested == true)
            {
                _ = RemoveWaiterLocked(waiter, AgentPromptMemoryTelemetry.CapacityTimeoutOutcome, ref measurements);
                waiter.Completion.TrySetException(
                    new AgentPromptMemoryAdmissionRejectedException(
                        AgentPromptMemoryAdmissionFailure.CapacityTimeout,
                        waiter.Weight,
                        _capacityCharacters,
                        _admissionTimeout));
                continue;
            }

            if (waiter.Weight > _availableCharacters)
                return;

            _ = RemoveWaiterLocked(
                waiter,
                AgentPromptMemoryTelemetry.GrantedOutcome,
                ref measurements);
            waiter.Completion.TrySetResult(GrantLocked(waiter.Weight));
        }
    }

    private static void RecordAdmissionWaits(List<AdmissionWaitMeasurement>? measurements)
    {
        if (measurements is null)
            return;

        foreach (var measurement in measurements)
        {
            AgentPromptMemoryTelemetry.RecordAdmissionWait(
                measurement.QueuedTimestamp,
                measurement.Outcome);
            // Queue removal owns the terminal metric, whether driven by a callback or
            // dispatch. Synchronous observers must run once and outside the gate lock.
            if (measurement.Outcome == AgentPromptMemoryTelemetry.CancelledOutcome)
                AgentPromptMemoryTelemetry.RecordAdmissionCancellation();
            else if (measurement.Outcome == AgentPromptMemoryTelemetry.CapacityTimeoutOutcome)
                AgentPromptMemoryTelemetry.RecordAdmissionRejection(
                    AgentPromptMemoryAdmissionFailure.CapacityTimeout);
        }
    }

    private sealed class Lease(AgentPromptMemoryGate owner, long weight) : IDisposable
    {
        private AgentPromptMemoryGate? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(weight);
    }

    private sealed class Waiter(long weight, CancellationToken callerCancellationToken)
    {
        public long Weight { get; } = weight;
        public CancellationToken CallerCancellationToken { get; } = callerCancellationToken;
        public TaskCompletionSource<IDisposable> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node { get; set; }
        public long QueuedTimestamp { get; set; }
        public bool QueuedCharactersTelemetryCounted { get; set; }
        public bool WaiterTelemetryCounted { get; set; }
        public CancellationTokenSource? TimeoutSource { get; set; }
        public CancellationTokenRegistration CallerRegistration { get; set; }
        public CancellationTokenRegistration TimeoutRegistration { get; set; }

        public void DisposeRegistrations()
        {
            CallerRegistration.Dispose();
            TimeoutRegistration.Dispose();
            TimeoutSource?.Dispose();
        }
    }

    private readonly record struct AdmissionWaitMeasurement(long QueuedTimestamp, string Outcome);

    private sealed record WaiterRegistration(AgentPromptMemoryGate Gate, Waiter Waiter);
}

internal static class AgentPromptMemoryTelemetry
{
    public const string ReasonTagName = "reason";
    public const string QueueFullReason = "queue-full";
    public const string CapacityTimeoutReason = "capacity-timeout";
    public const string CancelledReason = "cancelled";
    public const string OutcomeTagName = "outcome";
    public const string GrantedOutcome = "granted";
    public const string CancelledOutcome = "cancelled";
    public const string CapacityTimeoutOutcome = "capacity-timeout";
    public const string SetupFailureOutcome = "setup-failure";
    public const string CompletedCleanupOutcome = "completed-cleanup";

    public static void ChangeReservedCharacters(long delta)
    {
        try
        {
            _ = AgentDiagnostics.TryChangePromptMemoryCharactersReserved(delta);
        }
        catch
        {
            // Telemetry state must never change prompt admission or release ownership.
        }
    }

    public static bool TryChangeQueuedCharacters(long delta)
    {
        try
        {
            return AgentDiagnostics.TryChangePromptMemoryCharactersQueued(delta);
        }
        catch
        {
            // Telemetry state must never change prompt admission or queue ownership.
            return false;
        }
    }

    public static bool TryChangeWaiters(long delta)
    {
        try
        {
            return AgentDiagnostics.TryChangePromptMemoryWaiters(delta);
        }
        catch
        {
            // Telemetry state must never change prompt admission or queue ownership.
            return false;
        }
    }

    public static void RecordAdmissionCancellation() => RecordRejection(CancelledReason);

    public static void RecordAdmissionWait(long queuedTimestamp, string outcome)
    {
        try
        {
            AgentDiagnostics.PromptMemoryAdmissionWait.Record(
                Stopwatch.GetElapsedTime(queuedTimestamp).TotalSeconds,
                new KeyValuePair<string, object?>(OutcomeTagName, outcome));
        }
        catch
        {
            // A hostile in-process telemetry observer must never change admission or queue ownership.
        }
    }

    public static void RecordAdmissionRejection(AgentPromptMemoryAdmissionFailure failure) =>
        RecordRejection(failure switch
        {
            AgentPromptMemoryAdmissionFailure.QueueFull => QueueFullReason,
            AgentPromptMemoryAdmissionFailure.CapacityTimeout => CapacityTimeoutReason,
            _ => throw new ArgumentOutOfRangeException(
                nameof(failure),
                failure,
                "Unknown prompt memory admission failure.")
        });

    private static void RecordRejection(string reason)
    {
        try
        {
            AgentDiagnostics.PromptMemoryAdmissionRejections.Add(
                1,
                new KeyValuePair<string, object?>(ReasonTagName, reason));
        }
        catch
        {
            // A hostile in-process telemetry observer must never change admission semantics.
        }
    }
}

internal sealed class NoopAgentPromptMemoryGate : IAgentPromptMemoryGate
{
    public static NoopAgentPromptMemoryGate Instance { get; } = new();

    public ValueTask<IDisposable> AcquireAsync(
        int maximumPromptCharacters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IDisposable>(NoopLease.Instance);
    }

    private sealed class NoopLease : IDisposable
    {
        public static NoopLease Instance { get; } = new();
        public void Dispose() { }
    }
}

