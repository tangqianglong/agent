namespace CodingAgent.Application.Observability;

/// <summary>Primitive-only process totals: recording never initializes a Meter or invokes an observer.</summary>
public static class AgentSelfDiagnosticDispatchDiagnostics
{
    public enum Plane { Metrics, Logs }

    public readonly record struct Snapshot(long Retained, long Active, long Delivered, long Dropped, long Faulted, long RecursiveRejected);

    private sealed class State
    {
        public long Retained;
        public long Active;
        public long Delivered;
        public long Dropped;
        public long Faulted;
        public long RecursiveRejected;
    }

    private static readonly State Metrics = new();
    private static readonly State Logs = new();

    private static State Get(Plane plane) => plane switch
    {
        Plane.Metrics => Metrics,
        Plane.Logs => Logs,
        _ => throw new ArgumentOutOfRangeException(nameof(plane))
    };

    public static Snapshot Read(Plane plane)
    {
        var state = Get(plane);
        return new(Volatile.Read(ref state.Retained), Volatile.Read(ref state.Active),
            Volatile.Read(ref state.Delivered), Volatile.Read(ref state.Dropped),
            Volatile.Read(ref state.Faulted), Volatile.Read(ref state.RecursiveRejected));
    }

    public static void Admit(Plane plane) => Interlocked.Increment(ref Get(plane).Retained);
    public static void Claim(Plane plane) => Interlocked.Increment(ref Get(plane).Active);
    public static void RejectRecursion(Plane plane) => IncrementSaturating(ref Get(plane).RecursiveRejected);
    public static void Drop(Plane plane) => IncrementSaturating(ref Get(plane).Dropped);
    public static void DiscardQueued(Plane plane)
    {
        var state = Get(plane);
        IncrementSaturating(ref state.Dropped);
        Interlocked.Decrement(ref state.Retained);
    }

    public static void Settle(Plane plane, bool faulted)
    {
        var state = Get(plane);
        if (faulted) IncrementSaturating(ref state.Faulted);
        else IncrementSaturating(ref state.Delivered);
        Interlocked.Decrement(ref state.Active);
        Interlocked.Decrement(ref state.Retained);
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
