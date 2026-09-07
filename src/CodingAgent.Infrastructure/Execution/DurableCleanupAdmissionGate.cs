namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// Bounds post-receipt external cleanup tasks and their retained cancellation owners in this process.
/// No capacity waiters are queued. This gate is independent of process execution admission.
/// </summary>
internal sealed class DurableCleanupAdmissionGate
{
    internal const int MaximumReservations = 64;
    internal static DurableCleanupAdmissionGate Shared { get; } = new(MaximumReservations);
    private readonly SemaphoreSlim _slots;

    internal DurableCleanupAdmissionGate(int capacity)
    {
        if (capacity is < 1 or > MaximumReservations)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _slots = new SemaphoreSlim(capacity, capacity);
    }

    internal int AvailableSlots => _slots.CurrentCount;

    internal Lease? TryAcquire() => _slots.Wait(0) ? new Lease(_slots) : null;

    internal sealed class Lease(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;

        // Move the single release authority; disposing the receipt owner must not release late work.
        internal Lease TransferToSettlement()
        {
            var slots = Interlocked.Exchange(ref _slots, null)
                ?? throw new InvalidOperationException("Cleanup admission ownership is no longer available.");
            return new Lease(slots);
        }

        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}
