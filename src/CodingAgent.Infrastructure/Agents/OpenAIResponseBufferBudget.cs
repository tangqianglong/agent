using System.Diagnostics;
using CodingAgent.Application.Observability;

namespace CodingAgent.Infrastructure.Agents;

internal enum OpenAIResponseBufferAdmissionFailure
{
    QueueFull,
    CapacityTimeout
}

internal sealed class OpenAIResponseBufferAdmissionRejectedException : HttpRequestException
{
    public OpenAIResponseBufferAdmissionRejectedException(
        OpenAIResponseBufferAdmissionFailure failure,
        long requestedBytes,
        long capacityBytes)
        : base(CreateMessage(failure, requestedBytes, capacityBytes))
    {
        Failure = failure;
        RequestedBytes = requestedBytes;
        CapacityBytes = capacityBytes;
    }

    public OpenAIResponseBufferAdmissionFailure Failure { get; }
    public long RequestedBytes { get; }
    public long CapacityBytes { get; }

    private static string CreateMessage(
        OpenAIResponseBufferAdmissionFailure failure,
        long requestedBytes,
        long capacityBytes) => failure switch
        {
            OpenAIResponseBufferAdmissionFailure.QueueFull =>
                $"OpenAI response buffer admission queue is full while reserving {requestedBytes} bytes " +
                $"from the frozen {capacityBytes} byte process budget after provider response headers.",
            OpenAIResponseBufferAdmissionFailure.CapacityTimeout =>
                $"OpenAI response buffer admission timed out while reserving {requestedBytes} bytes " +
                $"from the frozen {capacityBytes} byte process budget after provider response headers.",
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Unknown response buffer admission failure.")
        };
}

/// <summary>
/// Process-wide weighted FIFO admission for OpenAI-compatible response buffering. Each accepted
/// response reserves its full frozen per-response limit because Content-Length is not trusted. This
/// is deliberately conservative and prevents a provider from bypassing the process budget with a
/// missing or understated length.
/// </summary>
internal sealed class OpenAIResponseBufferBudget
{
    private readonly object _sync = new();
    private readonly long _capacityBytes;
    private readonly int _maximumWaiters;
    private readonly TimeSpan _admissionTimeout;
    private readonly Func<TimeSpan, CancellationTokenSource> _timeoutSourceFactory;
    private readonly LinkedList<Waiter> _waiters = [];
    private long _availableBytes;

    public OpenAIResponseBufferBudget(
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

    internal OpenAIResponseBufferBudget(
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

    public ValueTask<OpenAIResponseBufferLease> AcquireAsync(
        long requestedBytes,
        CancellationToken cancellationToken)
    {
        ValidateReservation(requestedBytes, nameof(requestedBytes));
        cancellationToken.ThrowIfCancellationRequested();

        if (requestedBytes == 0)
            return ValueTask.FromResult(new OpenAIResponseBufferLease(this, 0));

        Waiter? waiter = null;
        OpenAIResponseBufferLease? immediateLease = null;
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
                waiter.TelemetryCounted = OpenAIResponseBufferTelemetry.TryChangeWaiters(1);
            }
        }

        RecordAdmissionWaits(measurements);
        if (immediateLease is not null)
            return ValueTask.FromResult(immediateLease);

        // No waiter means this attempt was rejected under the monitor. A synchronous
        // telemetry observer must not own that monitor or reopen the committed decision.
        if (waiter is null)
        {
            OpenAIResponseBufferTelemetry.RecordAdmissionRejection(
                OpenAIResponseBufferAdmissionFailure.QueueFull);
            throw new OpenAIResponseBufferAdmissionRejectedException(
                OpenAIResponseBufferAdmissionFailure.QueueFull,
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

    private async ValueTask<OpenAIResponseBufferLease> AwaitAdmissionAsync(Waiter waiter)
    {
        try
        {
            var lease = await waiter.Completion.Task.ConfigureAwait(false);
            if (!waiter.CallerCancellationToken.IsCancellationRequested)
                return lease;

            lease.Dispose();
            OpenAIResponseBufferTelemetry.RecordAdmissionCancellation();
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
        if (!TryRemoveWaiter(waiter, OpenAIResponseBufferTelemetry.CancelledOutcome))
            return;

        waiter.Completion.TrySetCanceled(waiter.CallerCancellationToken);
    }

    private void TimeoutWaiter(Waiter waiter)
    {
        if (!TryRemoveWaiter(waiter, OpenAIResponseBufferTelemetry.CapacityTimeoutOutcome))
            return;

        waiter.Completion.TrySetException(
            new OpenAIResponseBufferAdmissionRejectedException(
                OpenAIResponseBufferAdmissionFailure.CapacityTimeout,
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
        if (waiter.TelemetryCounted)
        {
            _ = OpenAIResponseBufferTelemetry.TryChangeWaiters(-1);
            waiter.TelemetryCounted = false;
        }

        (measurements ??= []).Add(new AdmissionWaitMeasurement(waiter.QueuedTimestamp, outcome));
        return true;
    }

    private OpenAIResponseBufferLease? RemoveFailedWaiter(Waiter waiter)
    {
        List<AdmissionWaitMeasurement>? measurements = null;
        OpenAIResponseBufferLease? orphanedLease;
        lock (_sync)
        {
            if (RemoveWaiterLocked(
                    waiter,
                    OpenAIResponseBufferTelemetry.SetupFailureOutcome,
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

    private OpenAIResponseBufferLease GrantLocked(long requestedBytes)
    {
        _availableBytes -= requestedBytes;
        OpenAIResponseBufferTelemetry.ChangeReservedBytes(requestedBytes);
        return new OpenAIResponseBufferLease(this, requestedBytes);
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
                    OpenAIResponseBufferTelemetry.CompletedCleanupOutcome,
                    ref measurements);
                continue;
            }

            // Queue timestamps, not callback scheduling, define admission eligibility.
            // Check before weight-fit so an expired oversized head cannot pin the FIFO.
            if (waiter.CallerCancellationToken.IsCancellationRequested)
            {
                _ = RemoveWaiterLocked(waiter, OpenAIResponseBufferTelemetry.CancelledOutcome, ref measurements);
                waiter.Completion.TrySetCanceled(waiter.CallerCancellationToken);
                continue;
            }

            if (Stopwatch.GetElapsedTime(waiter.QueuedTimestamp) >= _admissionTimeout ||
                waiter.TimeoutSource?.IsCancellationRequested == true)
            {
                _ = RemoveWaiterLocked(waiter, OpenAIResponseBufferTelemetry.CapacityTimeoutOutcome, ref measurements);
                waiter.Completion.TrySetException(
                    new OpenAIResponseBufferAdmissionRejectedException(
                        OpenAIResponseBufferAdmissionFailure.CapacityTimeout,
                        waiter.RequestedBytes,
                        _capacityBytes));
                continue;
            }

            if (waiter.RequestedBytes > _availableBytes)
                return;

            _ = RemoveWaiterLocked(
                waiter,
                OpenAIResponseBufferTelemetry.GrantedOutcome,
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
            OpenAIResponseBufferTelemetry.RecordAdmissionWait(
                measurement.QueuedTimestamp,
                measurement.Outcome);
            // Queue removal owns the terminal metric, whether driven by a callback or
            // dispatch. Synchronous observers must run once and outside the gate lock.
            if (measurement.Outcome == OpenAIResponseBufferTelemetry.CancelledOutcome)
                OpenAIResponseBufferTelemetry.RecordAdmissionCancellation();
            else if (measurement.Outcome == OpenAIResponseBufferTelemetry.CapacityTimeoutOutcome)
                OpenAIResponseBufferTelemetry.RecordAdmissionRejection(
                    OpenAIResponseBufferAdmissionFailure.CapacityTimeout);
        }
    }

    internal void Release(OpenAIResponseBufferLease lease)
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
                OpenAIResponseBufferTelemetry.ChangeReservedBytes(-releasedBytes);
            }

            DispatchLocked(ref measurements);
        }

        RecordAdmissionWaits(measurements);
    }

    private void ValidateReservation(long requestedBytes, string parameterName)
    {
        if (requestedBytes < 0 || requestedBytes > _capacityBytes)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                requestedBytes,
                $"Response buffer reservation must be between 0 and {_capacityBytes} bytes.");
        }
    }

    private sealed class Waiter(long requestedBytes, CancellationToken callerCancellationToken)
    {
        public long RequestedBytes { get; } = requestedBytes;
        public CancellationToken CallerCancellationToken { get; } = callerCancellationToken;
        public TaskCompletionSource<OpenAIResponseBufferLease> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node { get; set; }
        public long QueuedTimestamp { get; set; }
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

    private sealed record WaiterRegistration(OpenAIResponseBufferBudget Budget, Waiter Waiter);
}

internal sealed class OpenAIResponseBufferLease : IDisposable
{
    internal OpenAIResponseBufferLease(OpenAIResponseBufferBudget owner, long reservedBytes)
    {
        Owner = owner;
        ReservedBytes = reservedBytes;
    }

    internal OpenAIResponseBufferBudget Owner { get; }
    internal long ReservedBytes { get; set; }
    internal bool IsDisposed { get; set; }

    public void Dispose() => Owner.Release(this);
}

internal static class OpenAIResponseBufferTelemetry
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

    public static void ChangeReservedBytes(long delta)
    {
        try
        {
            _ = AgentDiagnostics.TryChangeOpenAIResponseBufferBytesReserved(delta);
        }
        catch
        {
            // Telemetry state must never change response admission or release ownership.
        }
    }

    public static bool TryChangeWaiters(long delta)
    {
        try
        {
            return AgentDiagnostics.TryChangeOpenAIResponseBufferWaiters(delta);
        }
        catch
        {
            // Telemetry state must never change response admission or queue ownership.
            return false;
        }
    }

    public static void RecordAdmissionCancellation() => RecordRejection(CancelledReason);

    public static void RecordAdmissionWait(long queuedTimestamp, string outcome)
    {
        try
        {
            AgentDiagnostics.OpenAIResponseBufferAdmissionWait.Record(
                Stopwatch.GetElapsedTime(queuedTimestamp).TotalSeconds,
                new KeyValuePair<string, object?>(OutcomeTagName, outcome));
        }
        catch
        {
            // A hostile in-process telemetry observer must never change admission or queue ownership.
        }
    }

    public static void RecordAdmissionRejection(OpenAIResponseBufferAdmissionFailure failure) =>
        RecordRejection(failure switch
        {
            OpenAIResponseBufferAdmissionFailure.QueueFull => QueueFullReason,
            OpenAIResponseBufferAdmissionFailure.CapacityTimeout => CapacityTimeoutReason,
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Unknown response buffer admission failure.")
        });

    private static void RecordRejection(string reason)
    {
        try
        {
            AgentDiagnostics.OpenAIResponseBufferAdmissionRejections.Add(
                1,
                new KeyValuePair<string, object?>(ReasonTagName, reason));
        }
        catch
        {
            // A hostile in-process telemetry observer must never change admission semantics.
        }
    }
}
