using System.Diagnostics;
using CodingAgent.Application.Observability;

namespace CodingAgent.Infrastructure.Agents;

internal enum OpenAIRequestBufferAdmissionFailure
{
    QueueFull,
    CapacityTimeout,
    CapacityGrowth
}

internal sealed class OpenAIRequestBufferAdmissionRejectedException : HttpRequestException
{
    public OpenAIRequestBufferAdmissionRejectedException(
        OpenAIRequestBufferAdmissionFailure failure,
        long requestedBytes,
        long capacityBytes)
        : base(CreateMessage(failure, requestedBytes, capacityBytes))
    {
        Failure = failure;
        RequestedBytes = requestedBytes;
        CapacityBytes = capacityBytes;
    }

    public OpenAIRequestBufferAdmissionFailure Failure { get; }
    public long RequestedBytes { get; }
    public long CapacityBytes { get; }

    private static string CreateMessage(
        OpenAIRequestBufferAdmissionFailure failure,
        long requestedBytes,
        long capacityBytes) => failure switch
        {
            OpenAIRequestBufferAdmissionFailure.QueueFull =>
                $"OpenAI request buffer admission queue is full while reserving {requestedBytes} bytes " +
                $"from the frozen {capacityBytes} byte process budget before network dispatch.",
            OpenAIRequestBufferAdmissionFailure.CapacityTimeout =>
                $"OpenAI request buffer admission timed out while reserving {requestedBytes} bytes " +
                $"from the frozen {capacityBytes} byte process budget before network dispatch.",
            OpenAIRequestBufferAdmissionFailure.CapacityGrowth =>
                $"OpenAI request buffer could not reserve {requestedBytes} additional bytes from the frozen " +
                $"{capacityBytes} byte process budget before network dispatch.",
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Unknown request buffer admission failure.")
        };
}

/// <summary>
/// Process-wide weighted FIFO admission for materialized OpenAI-compatible request bodies. Initial
/// reservations may wait for bounded capacity; capacity growth is fail-fast so mutually expanding
/// buffers cannot deadlock while each retains a partial reservation.
/// </summary>
internal sealed class OpenAIRequestBufferBudget
{
    private readonly object _sync = new();
    private readonly long _capacityBytes;
    private readonly int _maximumWaiters;
    private readonly TimeSpan _admissionTimeout;
    private readonly Func<TimeSpan, CancellationTokenSource> _timeoutSourceFactory;
    private readonly LinkedList<Waiter> _waiters = [];
    private long _availableBytes;

    public OpenAIRequestBufferBudget(
        long capacityBytes,
        int maximumWaiters,
        TimeSpan admissionTimeout)
        : this(
            capacityBytes,
            maximumWaiters,
            admissionTimeout,
            static timeout => new CancellationTokenSource(timeout))
    {
    }

    internal OpenAIRequestBufferBudget(
        long capacityBytes,
        int maximumWaiters,
        TimeSpan admissionTimeout,
        Func<TimeSpan, CancellationTokenSource> timeoutSourceFactory)
    {
        if (capacityBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes));
        if (maximumWaiters <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumWaiters));
        if (admissionTimeout <= TimeSpan.Zero || admissionTimeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(admissionTimeout));
        ArgumentNullException.ThrowIfNull(timeoutSourceFactory);

        _capacityBytes = capacityBytes;
        _maximumWaiters = maximumWaiters;
        _admissionTimeout = admissionTimeout;
        _timeoutSourceFactory = timeoutSourceFactory;
        _availableBytes = capacityBytes;
    }

    public long CapacityBytes => _capacityBytes;
    public int MaximumWaiters => _maximumWaiters;
    public TimeSpan AdmissionTimeout => _admissionTimeout;

    internal long ReservedBytes
    {
        get
        {
            lock (_sync)
                return _capacityBytes - _availableBytes;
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

    public ValueTask<OpenAIRequestBufferLease> AcquireAsync(
        long requestedBytes,
        CancellationToken cancellationToken)
    {
        ValidateReservation(requestedBytes, nameof(requestedBytes));
        cancellationToken.ThrowIfCancellationRequested();

        if (requestedBytes == 0)
            return ValueTask.FromResult(new OpenAIRequestBufferLease(this, 0));

        Waiter? waiter = null;
        OpenAIRequestBufferLease? immediateLease = null;
        List<AdmissionWaitMeasurement>? measurements = null;
        lock (_sync)
        {
            // Timer/cancellation callbacks may be delayed. Reclaim terminal heads before
            // evaluating FIFO capacity and the bounded queue for this new arrival.
            DispatchLocked(ref measurements);
            if (_waiters.Count == 0 && requestedBytes <= _availableBytes)
                immediateLease = GrantLocked(requestedBytes);
            else if (_waiters.Count < _maximumWaiters)
            {
                waiter = new Waiter(requestedBytes, cancellationToken);
                waiter.Node = _waiters.AddLast(waiter);
                waiter.QueuedTimestamp = Stopwatch.GetTimestamp();
                waiter.QueuedBytesTelemetryCounted =
                    OpenAIRequestBufferTelemetry.TryChangeQueuedBytes(requestedBytes);
                waiter.TelemetryCounted = OpenAIRequestBufferTelemetry.TryChangeWaiters(1);
            }
        }

        RecordAdmissionWaits(measurements);
        if (immediateLease is not null)
            return ValueTask.FromResult(immediateLease);

        // No waiter means this attempt was rejected under the monitor. A synchronous
        // telemetry observer must not own that monitor or reopen the committed decision.
        if (waiter is null)
        {
            OpenAIRequestBufferTelemetry.RecordAdmissionRejection(
                OpenAIRequestBufferAdmissionFailure.QueueFull);
            throw new OpenAIRequestBufferAdmissionRejectedException(
                OpenAIRequestBufferAdmissionFailure.QueueFull,
                requestedBytes,
                _capacityBytes);
        }

        try
        {
            waiter.TimeoutSource = _timeoutSourceFactory(_admissionTimeout);
            waiter.CallerRegistration = cancellationToken.UnsafeRegister(
                static state =>
                {
                    var registration = (WaiterRegistration)state!;
                    registration.Budget.CancelWaiter(registration.Waiter);
                },
                new WaiterRegistration(this, waiter));
            waiter.TimeoutRegistration = waiter.TimeoutSource.Token.UnsafeRegister(
                static state =>
                {
                    var registration = (WaiterRegistration)state!;
                    registration.Budget.TimeoutWaiter(registration.Waiter);
                },
                new WaiterRegistration(this, waiter));
            return AwaitAdmissionAsync(waiter);
        }
        catch
        {
            // Registration setup can fail after another releaser has already granted this waiter.
            // Reclaim that otherwise-unobservable lease before preserving the setup exception.
            var orphanedLease = RemoveFailedWaiter(waiter);
            try
            {
                waiter.DisposeRegistrations();
            }
            catch
            {
                // Registration cleanup is best effort; the original setup failure remains authoritative.
            }

            orphanedLease?.Dispose();
            throw;
        }
    }

    private async ValueTask<OpenAIRequestBufferLease> AwaitAdmissionAsync(Waiter waiter)
    {
        try
        {
            var lease = await waiter.Completion.Task.ConfigureAwait(false);
            if (!waiter.CallerCancellationToken.IsCancellationRequested)
                return lease;

            lease.Dispose();
            OpenAIRequestBufferTelemetry.RecordAdmissionCancellation();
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
        if (!TryRemoveWaiter(waiter, OpenAIRequestBufferTelemetry.CancelledOutcome))
            return;

        waiter.Completion.TrySetCanceled(waiter.CallerCancellationToken);
    }

    private void TimeoutWaiter(Waiter waiter)
    {
        if (!TryRemoveWaiter(waiter, OpenAIRequestBufferTelemetry.CapacityTimeoutOutcome))
            return;

        waiter.Completion.TrySetException(
            new OpenAIRequestBufferAdmissionRejectedException(
                OpenAIRequestBufferAdmissionFailure.CapacityTimeout,
                waiter.RequestedBytes,
                _capacityBytes));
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
        if (waiter.QueuedBytesTelemetryCounted)
        {
            _ = OpenAIRequestBufferTelemetry.TryChangeQueuedBytes(-waiter.RequestedBytes);
            waiter.QueuedBytesTelemetryCounted = false;
        }

        if (waiter.TelemetryCounted)
        {
            _ = OpenAIRequestBufferTelemetry.TryChangeWaiters(-1);
            waiter.TelemetryCounted = false;
        }

        (measurements ??= []).Add(new AdmissionWaitMeasurement(waiter.QueuedTimestamp, outcome));
        return true;
    }

    private OpenAIRequestBufferLease? RemoveFailedWaiter(Waiter waiter)
    {
        List<AdmissionWaitMeasurement>? measurements = null;
        OpenAIRequestBufferLease? orphanedLease;
        lock (_sync)
        {
            if (RemoveWaiterLocked(
                    waiter,
                    OpenAIRequestBufferTelemetry.SetupFailureOutcome,
                    ref measurements))
            {
                DispatchLocked(ref measurements);
                orphanedLease = null;
            }
            else
            {
                // Granting clears Node and completes the task while holding the same lock, so a successful
                // completion here is exclusively owned by the AcquireAsync setup path that is failing.
                orphanedLease = waiter.Completion.Task.IsCompletedSuccessfully
                    ? waiter.Completion.Task.GetAwaiter().GetResult()
                    : null;
            }
        }

        RecordAdmissionWaits(measurements);
        return orphanedLease;
    }

    private OpenAIRequestBufferLease GrantLocked(long requestedBytes)
    {
        _availableBytes -= requestedBytes;
        OpenAIRequestBufferTelemetry.ChangeReservedBytes(requestedBytes);
        return new OpenAIRequestBufferLease(this, requestedBytes);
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
                    OpenAIRequestBufferTelemetry.CompletedCleanupOutcome,
                    ref measurements);
                continue;
            }

            // Queue timestamps, not callback scheduling, define admission eligibility.
            // Check before weight-fit so an expired oversized head cannot pin the FIFO.
            if (waiter.CallerCancellationToken.IsCancellationRequested)
            {
                _ = RemoveWaiterLocked(waiter, OpenAIRequestBufferTelemetry.CancelledOutcome, ref measurements);
                waiter.Completion.TrySetCanceled(waiter.CallerCancellationToken);
                continue;
            }

            if (Stopwatch.GetElapsedTime(waiter.QueuedTimestamp) >= _admissionTimeout ||
                waiter.TimeoutSource?.IsCancellationRequested == true)
            {
                _ = RemoveWaiterLocked(waiter, OpenAIRequestBufferTelemetry.CapacityTimeoutOutcome, ref measurements);
                waiter.Completion.TrySetException(
                    new OpenAIRequestBufferAdmissionRejectedException(
                        OpenAIRequestBufferAdmissionFailure.CapacityTimeout,
                        waiter.RequestedBytes,
                        _capacityBytes));
                continue;
            }

            if (waiter.RequestedBytes > _availableBytes)
                return;

            _ = RemoveWaiterLocked(
                waiter,
                OpenAIRequestBufferTelemetry.GrantedOutcome,
                ref measurements);
            waiter.Completion.TrySetResult(GrantLocked(waiter.RequestedBytes));
        }
    }

    private static void RecordAdmissionWaits(List<AdmissionWaitMeasurement>? measurements)
    {
        if (measurements is null)
            return;

        foreach (var measurement in measurements)
        {
            OpenAIRequestBufferTelemetry.RecordAdmissionWait(
                measurement.QueuedTimestamp,
                measurement.Outcome);
            // Queue removal owns the terminal metric, whether driven by a callback or
            // dispatch. Synchronous observers must run once and outside the gate lock.
            if (measurement.Outcome == OpenAIRequestBufferTelemetry.CancelledOutcome)
                OpenAIRequestBufferTelemetry.RecordAdmissionCancellation();
            else if (measurement.Outcome == OpenAIRequestBufferTelemetry.CapacityTimeoutOutcome)
                OpenAIRequestBufferTelemetry.RecordAdmissionRejection(
                    OpenAIRequestBufferAdmissionFailure.CapacityTimeout);
        }
    }

    internal bool TryReserveAdditional(OpenAIRequestBufferLease lease, long additionalBytes)
    {
        var reserved = TryReserveAdditionalWithoutNotification(lease, additionalBytes);
        if (!reserved)
            OpenAIRequestBufferTelemetry.RecordAdmissionRejection(OpenAIRequestBufferAdmissionFailure.CapacityGrowth);
        return reserved;
    }

    // A caller with its own mutation monitor must commit rejection before notifying observers.
    internal bool TryReserveAdditionalWithoutNotification(OpenAIRequestBufferLease lease, long additionalBytes)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (additionalBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(additionalBytes));

        lock (_sync)
        {
            EnsureOwnedLeaseLocked(lease);
            if (additionalBytes <= _availableBytes)
            {
                _availableBytes -= additionalBytes;
                lease.ReservedBytes = checked(lease.ReservedBytes + additionalBytes);
                OpenAIRequestBufferTelemetry.ChangeReservedBytes(additionalBytes);
                return true;
            }
        }

        return false;
    }

    internal void ReleaseBytes(OpenAIRequestBufferLease lease, long releasedBytes) =>
        ReleaseBytesWithoutNotification(lease, releasedBytes)?.Invoke();

    // Capacity and FIFO decisions still settle under this budget's monitor. Only synchronous
    // observer notification is deferred so a containing buffer mutation can finish first.
    internal Action? ReleaseBytesWithoutNotification(OpenAIRequestBufferLease lease, long releasedBytes)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (releasedBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(releasedBytes));

        List<AdmissionWaitMeasurement>? measurements = null;
        lock (_sync)
        {
            EnsureOwnedLeaseLocked(lease);
            if (releasedBytes > lease.ReservedBytes)
                throw new InvalidOperationException("Request buffer lease released more bytes than it owns.");

            lease.ReservedBytes -= releasedBytes;
            _availableBytes = checked(_availableBytes + releasedBytes);
            OpenAIRequestBufferTelemetry.ChangeReservedBytes(-releasedBytes);
            DispatchLocked(ref measurements);
        }

        return measurements is null ? null : () => RecordAdmissionWaits(measurements);
    }

    internal void Release(OpenAIRequestBufferLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);

        List<AdmissionWaitMeasurement>? measurements = null;
        lock (_sync)
        {
            if (!ReferenceEquals(lease.Owner, this) || lease.IsDisposed)
                return;

            lease.IsDisposed = true;
            var releasedBytes = lease.ReservedBytes;
            lease.ReservedBytes = 0;
            if (releasedBytes > 0)
            {
                _availableBytes = checked(_availableBytes + releasedBytes);
                OpenAIRequestBufferTelemetry.ChangeReservedBytes(-releasedBytes);
            }

            DispatchLocked(ref measurements);
        }

        RecordAdmissionWaits(measurements);
    }

    private void EnsureOwnedLeaseLocked(OpenAIRequestBufferLease lease)
    {
        if (!ReferenceEquals(lease.Owner, this))
            throw new InvalidOperationException("Request buffer lease belongs to a different process budget.");
        if (lease.IsDisposed)
            throw new ObjectDisposedException(nameof(OpenAIRequestBufferLease));
    }

    private void ValidateReservation(long requestedBytes, string parameterName)
    {
        if (requestedBytes < 0 || requestedBytes > _capacityBytes)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                requestedBytes,
                $"Request buffer reservation must be between 0 and {_capacityBytes} bytes.");
        }
    }

    private sealed class Waiter(long requestedBytes, CancellationToken callerCancellationToken)
    {
        public long RequestedBytes { get; } = requestedBytes;
        public CancellationToken CallerCancellationToken { get; } = callerCancellationToken;
        public TaskCompletionSource<OpenAIRequestBufferLease> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node { get; set; }
        public long QueuedTimestamp { get; set; }
        public bool QueuedBytesTelemetryCounted { get; set; }
        public bool TelemetryCounted { get; set; }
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

    private sealed record WaiterRegistration(OpenAIRequestBufferBudget Budget, Waiter Waiter);
}

internal sealed class OpenAIRequestBufferLease : IDisposable
{
    internal OpenAIRequestBufferLease(OpenAIRequestBufferBudget owner, long reservedBytes)
    {
        Owner = owner;
        ReservedBytes = reservedBytes;
    }

    internal OpenAIRequestBufferBudget Owner { get; }
    internal long ReservedBytes { get; set; }
    internal bool IsDisposed { get; set; }

    public void Dispose() => Owner.Release(this);
}

internal static class OpenAIRequestBufferTelemetry
{
    public const string ReasonTagName = "reason";
    public const string QueueFullReason = "queue-full";
    public const string CapacityTimeoutReason = "capacity-timeout";
    public const string CapacityGrowthReason = "capacity-growth";
    public const string CancelledReason = "cancelled";
    public const string OutcomeTagName = "outcome";
    public const string GrantedOutcome = "granted";
    public const string CancelledOutcome = "cancelled";
    public const string CapacityTimeoutOutcome = "capacity-timeout";
    public const string SetupFailureOutcome = "setup-failure";
    public const string CompletedCleanupOutcome = "completed-cleanup";

    public static void ChangeReservedBytes(long delta)
    {
        try
        {
            _ = AgentDiagnostics.TryChangeOpenAIRequestBufferBytesReserved(delta);
        }
        catch
        {
            // Telemetry state must never change request admission or release ownership.
        }
    }

    public static bool TryChangeQueuedBytes(long delta)
    {
        try
        {
            return AgentDiagnostics.TryChangeOpenAIRequestBufferBytesQueued(delta);
        }
        catch
        {
            // Telemetry state must never change request admission or queue ownership.
            return false;
        }
    }

    public static bool TryChangeWaiters(long delta)
    {
        try
        {
            return AgentDiagnostics.TryChangeOpenAIRequestBufferWaiters(delta);
        }
        catch
        {
            // Telemetry state must never change request admission or queue ownership.
            return false;
        }
    }

    public static void RecordAdmissionCancellation() => RecordRejection(CancelledReason);

    public static void RecordAdmissionWait(long queuedTimestamp, string outcome)
    {
        try
        {
            AgentDiagnostics.OpenAIRequestBufferAdmissionWait.Record(
                Stopwatch.GetElapsedTime(queuedTimestamp).TotalSeconds,
                new KeyValuePair<string, object?>(OutcomeTagName, outcome));
        }
        catch
        {
            // A hostile in-process telemetry observer must never change admission or queue ownership.
        }
    }

    public static void RecordAdmissionRejection(OpenAIRequestBufferAdmissionFailure failure) =>
        RecordRejection(failure switch
        {
            OpenAIRequestBufferAdmissionFailure.QueueFull => QueueFullReason,
            OpenAIRequestBufferAdmissionFailure.CapacityTimeout => CapacityTimeoutReason,
            OpenAIRequestBufferAdmissionFailure.CapacityGrowth => CapacityGrowthReason,
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Unknown request buffer admission failure.")
        });

    private static void RecordRejection(string reason)
    {
        try
        {
            AgentDiagnostics.OpenAIRequestBufferAdmissionRejections.Add(
                1,
                new KeyValuePair<string, object?>(ReasonTagName, reason));
        }
        catch
        {
            // A hostile in-process telemetry observer must never change admission semantics.
        }
    }
}
