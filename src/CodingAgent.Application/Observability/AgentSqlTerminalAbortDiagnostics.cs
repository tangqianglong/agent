namespace CodingAgent.Application.Observability;

/// <summary>
/// Primitive-only terminal SQL abort accounting. Recording never initializes a Meter or calls an observer.
/// Completed means both provider calls returned, not that SQL Server confirmed session or lock release.
/// </summary>
public static class AgentSqlTerminalAbortDiagnostics
{
    public readonly record struct Snapshot(long Pending, long Completed, long Failed);

    private static long _pending;
    private static long _completed;
    private static long _failed;

    // Individually atomic process totals, not a transactionally consistent cross-instrument snapshot.
    public static Snapshot Read() => new(
        Volatile.Read(ref _pending), Volatile.Read(ref _completed), Volatile.Read(ref _failed));

    public static void Begin() => Interlocked.Increment(ref _pending);

    public static void Settle(bool failed)
    {
        if (failed) IncrementSaturating(ref _failed);
        else IncrementSaturating(ref _completed);
        Interlocked.Decrement(ref _pending);
    }

    private static void IncrementSaturating(ref long value)
    {
        while (true)
        {
            var observed = Volatile.Read(ref value);
            if (observed == long.MaxValue ||
                Interlocked.CompareExchange(ref value, observed + 1, observed) == observed)
                return;
        }
    }
}
