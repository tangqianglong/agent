using CodingAgent.Api.Configuration;

namespace CodingAgent.Api.Conversations;

public sealed class ConversationPayloadAdmissionGate
{
    private readonly object _sync = new();
    private readonly long _capacityBytes;
    private readonly int _maxQueuedOperations;
    private readonly LinkedList<Waiter> _waiters = [];
    private long _availableBytes;

    public ConversationPayloadAdmissionGate(long capacityBytes)
        : this(capacityBytes, AgentConversationOptions.DefaultMaxQueuedPayloadOperations)
    {
    }

    public ConversationPayloadAdmissionGate(long capacityBytes, int maxQueuedOperations)
        : this(capacityBytes, maxQueuedOperations,
            AgentConversationOptions.DefaultMaxPayloadQueueWaitMilliseconds, TimeProvider.System)
    {
    }

    public ConversationPayloadAdmissionGate(long capacityBytes, int maxQueuedOperations,
        int maxQueueWaitMilliseconds, TimeProvider timeProvider)
    {
        if (capacityBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes));

        if (maxQueuedOperations is < 0 or > AgentConversationOptions.MaximumConfiguredQueuedPayloadOperations)
            throw new ArgumentOutOfRangeException(nameof(maxQueuedOperations));

        if (maxQueueWaitMilliseconds is < 1 or > AgentConversationOptions.MaximumConfiguredPayloadQueueWaitMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(maxQueueWaitMilliseconds));
        ArgumentNullException.ThrowIfNull(timeProvider);
        MaxQueueWaitMilliseconds = maxQueueWaitMilliseconds;
        QueueTimeProvider = timeProvider;
        _maxQueuedOperations = maxQueuedOperations;
        _capacityBytes = capacityBytes;
        _availableBytes = capacityBytes;
    }

    internal int MaxQueueWaitMilliseconds { get; }
    internal TimeProvider QueueTimeProvider { get; }
    internal long CapacityBytes => _capacityBytes;
    internal int MaxQueuedOperations => _maxQueuedOperations;
    internal int QueuedOperations
    {
        get { lock (_sync) return _waiters.Count; }
    }

    public ValueTask<IDisposable> AcquireAsync(
        long weightBytes,
        CancellationToken cancellationToken)
    {
        if (weightBytes <= 0 || weightBytes > _capacityBytes)
            throw new ArgumentOutOfRangeException(
                nameof(weightBytes),
                weightBytes,
                $"Conversation payload reservation must be between 1 and {_capacityBytes} bytes.");
        cancellationToken.ThrowIfCancellationRequested();

        Waiter waiter;
        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A delayed timer must not retain an expired slot or grant expired work.
            DispatchLocked();
            if (_waiters.Count == 0 && weightBytes <= _availableBytes)
            {
                _availableBytes -= weightBytes;
                return ValueTask.FromResult<IDisposable>(new Lease(this, weightBytes));
            }

            if (_waiters.Count >= _maxQueuedOperations)
                throw new ConversationPayloadAdmissionRejectedException();

            waiter = new Waiter(weightBytes, cancellationToken, QueueTimeProvider.GetTimestamp());
            waiter.Node = _waiters.AddLast(waiter);
            try
            {
                waiter.Registration = cancellationToken.UnsafeRegister(
                    static state =>
                    {
                        var registration = (CancellationRegistration)state!;
                        registration.Gate.Cancel(registration.Waiter);
                    },
                    new CancellationRegistration(this, waiter));
                // Registration can cancel synchronously. Only admitted, still-waiting work owns a timer.
                if (waiter.Node?.List is not null)
                {
                    waiter.Timer = CreateQueueTimerWithoutContext(waiter);
                    ArmTimerLocked(waiter, RemainingQueueWait(waiter));
                }
            }
            catch (Exception error)
            {
                // Complete through the same waiting task: cleanup (including registration
                // disposal, which can block on a callback) must happen OUTSIDE this lock.
                FailLocked(waiter, error);
                DispatchLocked();
            }
        }
        return WaitForLeaseAsync(waiter);
    }

    private ITimer CreateQueueTimerWithoutContext(Waiter waiter)
    {
        // Queue timers belong to the gate, not the request's ambient identity or tracing.
        // Suppress only synchronous scheduling and restore only suppression owned here.
        if (ExecutionContext.IsFlowSuppressed())
            return CreateQueueTimer(waiter);
        using (ExecutionContext.SuppressFlow())
            return CreateQueueTimer(waiter);
    }

    private ITimer CreateQueueTimer(Waiter waiter) =>
        QueueTimeProvider.CreateTimer(
            static state =>
            {
                var registration = (CancellationRegistration)state!;
                registration.Gate.CheckDeadline(registration.Waiter);
            },
            new CancellationRegistration(this, waiter),
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private static async ValueTask<IDisposable> WaitForLeaseAsync(Waiter waiter)
    {
        try
        {
            return await waiter.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            try { waiter.Timer?.Dispose(); }
            catch (Exception)
            {
                // A provider cleanup error cannot hide a granted lease and leak its bytes,
                // or replace the primary cancellation/expiration/initialization failure.
            }
            finally { waiter.Registration.Dispose(); }
        }
    }

    private TimeSpan RemainingQueueWait(Waiter waiter) =>
        TimeSpan.FromMilliseconds(MaxQueueWaitMilliseconds) - QueueTimeProvider.GetElapsedTime(waiter.EnqueuedTimestamp);

    private static bool QueueWaitExpired(TimeSpan remaining) => remaining <= TimeSpan.Zero;

    private static void ArmTimerLocked(Waiter waiter, TimeSpan remaining)
    {
        // Round upward: an early callback must re-arm rather than lose the deadline.
        var due = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(remaining.TotalMilliseconds)));
        if (!waiter.Timer!.Change(due, Timeout.InfiniteTimeSpan))
            throw new InvalidOperationException("The conversation admission timer could not be armed.");
    }

    private void CheckDeadline(Waiter waiter)
    {
        lock (_sync)
        {
            // A stale callback must never revoke a granted lease or touch its byte ownership.
            if (waiter.Node?.List is null) return;
            try
            {
                if (waiter.CancellationToken.IsCancellationRequested)
                {
                    CancelLocked(waiter);
                }
                else
                {
                    var remaining = RemainingQueueWait(waiter);
                    if (QueueWaitExpired(remaining))
                        FailLocked(waiter, new ConversationPayloadAdmissionTimeoutException());
                    else
                        ArmTimerLocked(waiter, remaining);
                }
            }
            catch (Exception error)
            {
                // In particular, a failed re-arm must fault the waiter, not escape a
                // ThreadPool callback or be misclassified as a queue deadline.
                FailLocked(waiter, error);
            }
            DispatchLocked();
        }
    }

    private void FailLocked(Waiter waiter, Exception error)
    {
        if (waiter.Node?.List is null) return;
        _waiters.Remove(waiter.Node);
        waiter.Node = null;
        waiter.Completion.TrySetException(error);
    }

    private void CancelLocked(Waiter waiter)
    {
        _waiters.Remove(waiter.Node!);
        waiter.Node = null;
        waiter.Completion.TrySetCanceled(waiter.CancellationToken);
    }

    private void Cancel(Waiter waiter)
    {
        lock (_sync)
        {
            if (waiter.Node?.List is null) return;

            CancelLocked(waiter);
            DispatchLocked();
        }
    }

    private void Release(long weightBytes)
    {
        lock (_sync)
        {
            _availableBytes = checked(_availableBytes + weightBytes);
            if (_availableBytes > _capacityBytes)
                throw new InvalidOperationException(
                    "Conversation payload admission lease was released more than once.");
            DispatchLocked();
        }
    }

    private void DispatchLocked()
    {
        while (_waiters.First is { } node)
        {
            var waiter = node.Value;
            if (waiter.Completion.Task.IsCompleted)
            {
                _waiters.RemoveFirst();
                waiter.Node = null;
                continue;
            }

            // Cancellation registration/timer callbacks can be delayed behind this lock.
            if (waiter.CancellationToken.IsCancellationRequested)
            {
                CancelLocked(waiter);
                continue;
            }
            try
            {
                if (QueueWaitExpired(RemainingQueueWait(waiter)))
                {
                    FailLocked(waiter, new ConversationPayloadAdmissionTimeoutException());
                    continue;
                }
            }
            catch (Exception error)
            {
                FailLocked(waiter, error);
                continue;
            }

            // Strict FIFO intentionally prevents small reservations from starving larger reads.
            if (waiter.WeightBytes > _availableBytes) return;

            _waiters.RemoveFirst();
            waiter.Node = null;
            _availableBytes -= waiter.WeightBytes;
            waiter.Completion.TrySetResult(new Lease(this, waiter.WeightBytes));
        }
    }

    private sealed class Lease(ConversationPayloadAdmissionGate owner, long weightBytes) : IDisposable
    {
        private ConversationPayloadAdmissionGate? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(weightBytes);
    }

    private sealed class Waiter(long weightBytes, CancellationToken cancellationToken, long enqueuedTimestamp)
    {
        public long WeightBytes { get; } = weightBytes;
        public long EnqueuedTimestamp { get; } = enqueuedTimestamp;
        public ITimer? Timer { get; set; }
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public TaskCompletionSource<IDisposable> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node { get; set; }
        public CancellationTokenRegistration Registration { get; set; }
    }

    private sealed record CancellationRegistration(
        ConversationPayloadAdmissionGate Gate,
        Waiter Waiter);
}

