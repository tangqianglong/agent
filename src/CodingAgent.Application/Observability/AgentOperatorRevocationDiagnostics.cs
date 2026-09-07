namespace CodingAgent.Application.Observability;

/// <summary>
/// Fixed process-lifetime lookup accounting. Recording never initializes AgentDiagnostics,
/// constructs instruments, invokes listeners/loggers, or schedules work. Not an authority.
/// </summary>
public static class AgentOperatorRevocationDiagnostics
{
    public enum Phase { Queue, Query }
    public enum Outcome { Succeeded, Deadline, CallerCanceled, Unavailable }

    private static readonly long[] Completed = new long[8];
    private static long _queued;
    private static long _querying;

    public static void BeginQueue() => Interlocked.Increment(ref _queued);

    public static void EnterQuery()
    {
        Interlocked.Decrement(ref _queued);
        Interlocked.Increment(ref _querying);
    }

    // Exactly once per admitted lookup, after actual query/resource cleanup has settled.
    // Transitions and collection across fields are deliberately not an atomic snapshot.
    public static void Settle(Phase phase, Outcome outcome)
    {
        var index = Index(phase, outcome);
        if (phase == Phase.Queue) Interlocked.Decrement(ref _queued);
        else Interlocked.Decrement(ref _querying);
        IncrementSaturating(ref Completed[index]);
    }

    public static long ReadInFlight(Phase phase) => phase switch
    {
        Phase.Queue => Volatile.Read(ref _queued),
        Phase.Query => Volatile.Read(ref _querying),
        _ => throw new ArgumentOutOfRangeException(nameof(phase))
    };

    public static long ReadCompleted(Phase phase, Outcome outcome) => Volatile.Read(ref Completed[Index(phase, outcome)]);

    private static int Index(Phase phase, Outcome outcome)
    {
        if ((uint)phase > 1) throw new ArgumentOutOfRangeException(nameof(phase));
        if ((uint)outcome > 3) throw new ArgumentOutOfRangeException(nameof(outcome));
        return (int)phase * 4 + (int)outcome;
    }

    private static void IncrementSaturating(ref long value)
    {
        while (true)
        {
            var observed = Volatile.Read(ref value);
            if (observed == long.MaxValue || Interlocked.CompareExchange(ref value, observed + 1, observed) == observed) return;
        }
    }
}
