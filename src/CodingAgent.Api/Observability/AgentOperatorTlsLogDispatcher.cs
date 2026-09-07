using System.Diagnostics.Metrics;

namespace CodingAgent.Api.Observability;

/// <summary>
/// Best-effort operator TLS diagnostics only, never security audit or receipt delivery.
/// One queued/running callback is retained until settlement; excess logs are not queued.
/// </summary>
internal sealed class AgentOperatorTlsLogDispatcher
{
    private const int Retained = 1;
    private const int Closed = 2;
    private readonly Func<Action, bool> _enqueue;
    private int _state;
    private long _dropped;
    private long _faulted;

    public AgentOperatorTlsLogDispatcher() : this(static callback =>
        ThreadPool.UnsafeQueueUserWorkItem(static action => action(), callback, preferLocal: false))
    {
    }

    internal AgentOperatorTlsLogDispatcher(Func<Action, bool> enqueue) => _enqueue = enqueue;

    public long Active => (Volatile.Read(ref _state) & Retained) != 0 ? 1L : 0L;
    public long Dropped => Interlocked.Read(ref _dropped);
    public long Faulted => Interlocked.Read(ref _faulted);

    public void RegisterMetrics(Meter meter)
    {
        meter.CreateObservableGauge(
            AgentOperatorTlsRotationMetrics.LogActiveMetricName,
            () => Active,
            unit: "{log}",
            description: "Operator TLS diagnostic callbacks queued or running; at most one per metrics/provider instance.");
        meter.CreateObservableCounter(
            AgentOperatorTlsRotationMetrics.LogDroppedMetricName,
            () => Dropped,
            unit: "{log}",
            description: "Operator TLS diagnostic logs dropped because dispatch was retained, closed or rejected.");
        meter.CreateObservableCounter(
            AgentOperatorTlsRotationMetrics.LogFaultedMetricName,
            () => Faulted,
            unit: "{log}",
            description: "Operator TLS diagnostic callbacks that threw without affecting TLS decisions.");
    }

    public void TryLog(Action log)
    {
        if (Interlocked.CompareExchange(ref _state, Retained, 0) != 0)
        {
            IncrementSaturating(ref _dropped);
            return;
        }

        try
        {
            // The production scheduler does not flow request ExecutionContext/AsyncLocal scopes.
            // Capacity is acquired before creating or queueing a work item, not after dispatch.
            if (_enqueue(() => Execute(log)))
                return;
        }
        catch
        {
            // Queue rejection is best effort too; no inline fallback and no recursive logging.
        }

        IncrementSaturating(ref _dropped);
        Release();
    }

    public void Close() => Interlocked.Or(ref _state, Closed);

    private void Execute(Action log)
    {
        try
        {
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
            // Only physical callback settlement releases the permit. Close must not reclaim it.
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
