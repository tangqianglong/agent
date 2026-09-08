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
    {
        if (capacityBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacityBytes));

        if (maxQueuedOperations is < 0 or > AgentConversationOptions.MaximumConfiguredQueuedPayloadOperations)
            throw new ArgumentOutOfRangeException(nameof(maxQueuedOperations));

        _maxQueuedOperations = maxQueuedOperations;
        _capacityBytes = capacityBytes;
        _availableBytes = capacityBytes;
    }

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

        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_waiters.Count == 0 && weightBytes <= _availableBytes)
            {
                _availableBytes -= weightBytes;
                return ValueTask.FromResult<IDisposable>(new Lease(this, weightBytes));
            }

            if (_waiters.Count >= _maxQueuedOperations)
                throw new ConversationPayloadAdmissionRejectedException();

            var waiter = new Waiter(weightBytes, cancellationToken);
            waiter.Node = _waiters.AddLast(waiter);
            waiter.Registration = cancellationToken.UnsafeRegister(
                static state =>
                {
                    var registration = (CancellationRegistration)state!;
                    registration.Gate.Cancel(registration.Waiter);
                },
                new CancellationRegistration(this, waiter));
            return WaitForLeaseAsync(waiter);
        }
    }

    private static async ValueTask<IDisposable> WaitForLeaseAsync(Waiter waiter)
    {
        try
        {
            return await waiter.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            waiter.Registration.Dispose();
        }
    }

    private void Cancel(Waiter waiter)
    {
        lock (_sync)
        {
            if (waiter.Node?.List is null) return;

            _waiters.Remove(waiter.Node);
            waiter.Node = null;
            waiter.Completion.TrySetCanceled(waiter.CancellationToken);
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

    private sealed class Waiter(long weightBytes, CancellationToken cancellationToken)
    {
        public long WeightBytes { get; } = weightBytes;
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

