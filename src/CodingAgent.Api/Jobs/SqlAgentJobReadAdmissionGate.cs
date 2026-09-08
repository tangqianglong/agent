namespace CodingAgent.Api.Jobs;

// Per-store nonblocking admission: no wait queue, timers, registrations or observer callbacks.
// The caller must retain its lease until all provider resources have finished disposal.
internal sealed class SqlAgentJobReadAdmissionGate
{
    internal const string CapacityError = "SQL job payload read capacity is exhausted.";
    private int _active;

    internal SqlAgentJobReadAdmissionGate(int maximumConcurrentReads)
    {
        if (maximumConcurrentReads <= 0 ||
            maximumConcurrentReads > AgentJobOptions.MaximumConfiguredConcurrentSqlPayloadReads)
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrentReads));
        MaximumConcurrentReads = maximumConcurrentReads;
    }

    internal int MaximumConcurrentReads { get; }
    internal int ActiveCount => Volatile.Read(ref _active);

    internal IDisposable Acquire(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var active = Volatile.Read(ref _active);
            if (active >= MaximumConcurrentReads)
                throw new InvalidOperationException(CapacityError);
            if (Interlocked.CompareExchange(ref _active, active + 1, active) != active)
                continue;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new Lease(this);
            }
            catch
            {
                // Includes cancellation and lease-construction failure after reservation.
                Release();
                throw;
            }
        }
    }

    private void Release() => Interlocked.Decrement(ref _active);

    private sealed class Lease(SqlAgentJobReadAdmissionGate owner) : IDisposable
    {
        private SqlAgentJobReadAdmissionGate? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
