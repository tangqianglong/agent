using System.Diagnostics.Metrics;

namespace CodingAgent.Api.Health;

/// <summary>
/// Best-effort readiness diagnostics only, never security audit or receipt delivery.
/// One queued/running callback is retained until settlement; excess logs are not queued.
/// </summary>
internal sealed class ReadinessLogDispatcher
{
    private const int Retained = 1;
    private const int Closed = 2;
    private readonly Func<Action, bool> _enqueue;
    private int _state;
    private long _dropped;
    private long _faulted;

    public ReadinessLogDispatcher() : this(static callback =>
        ThreadPool.UnsafeQueueUserWorkItem(static action => action(), callback, preferLocal: false))
    {
    }

    internal ReadinessLogDispatcher(Func<Action, bool> enqueue) => _enqueue = enqueue;

    public long Active => (Volatile.Read(ref _state) & Retained) != 0 ? 1L : 0L;
    public long Dropped => Interlocked.Read(ref _dropped);
    public long Faulted => Interlocked.Read(ref _faulted);

    public void RegisterMetrics(Meter meter)
    {
        meter.CreateObservableGauge(
            AgentReadinessCoordinator.ActiveLogMetricName,
            () => Active,
            unit: "{log}",
            description: "Readiness diagnostic callbacks queued or running; at most one per coordinator.");
        meter.CreateObservableCounter(
            AgentReadinessCoordinator.DroppedLogMetricName,
            () => Dropped,
            unit: "{log}",
            description: "Readiness diagnostic logs dropped because dispatch was retained, closed or rejected.");
        meter.CreateObservableCounter(
            AgentReadinessCoordinator.FaultedLogMetricName,
            () => Faulted,
            unit: "{log}",
            description: "Readiness diagnostic callbacks that threw without affecting health decisions.");
    }

    public void TryLog(Action log)
    {
        if (Interlocked.CompareExchange(ref _state, Retained, 0) != 0)
        {
            Interlocked.Increment(ref _dropped);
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

        Interlocked.Increment(ref _dropped);
        Release();
    }

    public void Close() => Interlocked.Or(ref _state, Closed);

    private void Execute(Action log)
    {
        try
        {
            if ((Volatile.Read(ref _state) & Closed) != 0)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }

            log();
        }
        catch
        {
            Interlocked.Increment(ref _faulted);
        }
        finally
        {
            // Only physical callback settlement releases the permit. Close must not reclaim it.
            Release();
        }
    }

    private void Release() => Interlocked.And(ref _state, ~Retained);
}
