namespace CodingAgent.Api.Jobs;

/// <summary>
/// Best-effort cleanup sweep diagnostics, not durable audit delivery. At most one queued/running
/// log is retained per reaper; a non-cooperative provider can retain that slot until it settles.
/// Shutdown closes admission without waiting for, killing or reclaiming the physical callback.
/// </summary>
internal sealed class DeveloperSessionCleanupLogDispatcher
{
    private const int Retained = 1;
    private const int Closed = 2;
    private readonly Func<Action, bool> _enqueue;
    private int _state;
    private long _dropped;
    private long _faulted;

    public DeveloperSessionCleanupLogDispatcher() : this(static callback =>
        ThreadPool.UnsafeQueueUserWorkItem(static action => action(), callback, preferLocal: false))
    {
    }

    internal DeveloperSessionCleanupLogDispatcher(Func<Action, bool> enqueue)
        => _enqueue = enqueue ?? throw new ArgumentNullException(nameof(enqueue));

    // In-process diagnostic state only; do not invoke a logger or metric listener on admission.
    public long Active => (Volatile.Read(ref _state) & Retained) != 0 ? 1L : 0L;
    public long Dropped => Interlocked.Read(ref _dropped);
    public long Faulted => Interlocked.Read(ref _faulted);

    public void TryLog(Action log)
    {
        if (Interlocked.CompareExchange(ref _state, Retained, 0) != 0)
        {
            IncrementSaturating(ref _dropped);
            return;
        }

        try
        {
            // Acquire capacity before queueing. Unsafe dispatch does not flow cleanup scopes,
            // Activity or other ambient ExecutionContext into a potentially retained provider.
            if (_enqueue(() => Execute(log))) return;
        }
        catch
        {
            // Scheduler failure must not cause inline fallback or recursive error logging.
        }

        IncrementSaturating(ref _dropped);
        Release();
    }

    public void Close() => Interlocked.Or(ref _state, Closed);

    private void Execute(Action log)
    {
        try
        {
            // This check claims delivery. Close racing an already claimed callback cannot revoke
            // synchronous provider code; queued work observed after Close is discarded instead.
            if ((Volatile.Read(ref _state) & Closed) != 0)
            {
                IncrementSaturating(ref _dropped);
                return;
            }
            log();
        }
        catch
        {
            IncrementSaturating(ref _faulted);
        }
        finally
        {
            // Only physical settlement releases capacity, including after Close.
            Release();
        }
    }

    private static void IncrementSaturating(ref long counter)
    {
        var observed = Interlocked.Read(ref counter);
        while (observed < long.MaxValue)
        {
            var previous = Interlocked.CompareExchange(ref counter, observed + 1, observed);
            if (previous == observed) return;
            observed = previous;
        }
    }

    private void Release() => Interlocked.And(ref _state, ~Retained);
}
