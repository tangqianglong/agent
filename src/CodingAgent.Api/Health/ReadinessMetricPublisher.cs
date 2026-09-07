using System.Diagnostics.Metrics;
using System.Threading.Channels;

namespace CodingAgent.Api.Health;

// Best-effort diagnostics, not audit/receipt delivery. Capacity includes the running callback.
// No readiness caller invokes a listener, waits for space, retries, or reclaims a stuck callback.
internal sealed class ReadinessMetricPublisher
{
    internal const int MaximumCapacity = 64;
    internal const string PendingMetricName = "coding_agent.readiness.metrics.pending";
    internal const string ActiveMetricName = "coding_agent.readiness.metrics.active";
    internal const string PublishedMetricName = "coding_agent.readiness.metrics.published";
    internal const string DroppedMetricName = "coding_agent.readiness.metrics.dropped";
    internal const string FaultedMetricName = "coding_agent.readiness.metrics.faulted";
    private readonly Channel<Observation> _channel;
    private readonly Action<Observation> _record;
    private readonly int _capacity;
    private int _pending;
    private int _active;
    private int _closed;
    private long _published;
    private long _dropped;
    private long _faulted;

    internal ReadinessMetricPublisher(Action<Observation> record, int capacity = MaximumCapacity)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (capacity is < 1 or > MaximumCapacity) throw new ArgumentOutOfRangeException(nameof(capacity));
        _record = record;
        _capacity = capacity;
        _channel = Channel.CreateBounded<Observation>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
        // No request identity, AsyncLocal or ExecutionContext is retained by the sole worker.
        if (ExecutionContext.IsFlowSuppressed()) Completion = Task.Run(ConsumeAsync);
        else
        {
            using var suppressed = ExecutionContext.SuppressFlow();
            Completion = Task.Run(ConsumeAsync);
        }
    }

    internal int Pending => Volatile.Read(ref _pending);
    internal int Active => Volatile.Read(ref _active);
    internal long Published => Volatile.Read(ref _published);
    internal long Dropped => Volatile.Read(ref _dropped);
    internal long Faulted => Volatile.Read(ref _faulted);
    internal Task Completion { get; }

    internal void RegisterMetrics(Meter meter)
    {
        meter.CreateObservableGauge(PendingMetricName, () => (long)Pending, unit: "{sample}",
            description: "Readiness metric samples retained including the running callback; at most 64.");
        meter.CreateObservableGauge(ActiveMetricName, () => (long)Active, unit: "{sample}",
            description: "Readiness metric callbacks currently running; at most one per coordinator.");
        meter.CreateObservableCounter(PublishedMetricName, () => Published, unit: "{sample}",
            description: "Readiness metric callbacks completed without throwing; not remote delivery proof.");
        meter.CreateObservableCounter(DroppedMetricName, () => Dropped, unit: "{sample}",
            description: "Readiness metric samples dropped for capacity, closure, invalid input or rejected enqueue.");
        meter.CreateObservableCounter(FaultedMetricName, () => Faulted, unit: "{sample}",
            description: "Readiness metric callbacks that threw; partial listener delivery is never retried.");
    }

    internal void Close()
    {
        Interlocked.Exchange(ref _closed, 1);
        _channel.Writer.TryComplete();
    }

    internal bool TryPublish(Observation observation)
    {
        if (!IsValid(observation) || Volatile.Read(ref _closed) != 0)
        {
            Increment(ref _dropped);
            return false;
        }
        while (true)
        {
            var retained = Volatile.Read(ref _pending);
            if (retained >= _capacity)
            {
                Increment(ref _dropped);
                return false;
            }
            if (Interlocked.CompareExchange(ref _pending, retained + 1, retained) == retained) break;
        }
        var admitted = false;
        try
        {
            admitted = _channel.Writer.TryWrite(observation);
            return admitted;
        }
        catch { return false; }
        finally
        {
            if (!admitted)
            {
                Increment(ref _dropped);
                Interlocked.Decrement(ref _pending);
            }
        }
    }

    private async Task ConsumeAsync()
    {
        await foreach (var observation in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if (Volatile.Read(ref _closed) != 0)
                {
                    Increment(ref _dropped);
                    continue;
                }
                Volatile.Write(ref _active, 1);
                _record(observation);
                Increment(ref _published);
            }
            catch { Increment(ref _faulted); }
            finally
            {
                Volatile.Write(ref _active, 0);
                Interlocked.Decrement(ref _pending);
            }
        }
    }

    private static bool IsValid(Observation value) => value.Kind switch
    {
        Kind.Execution => value.Outcome is "healthy" or "degraded" or "unhealthy" or "deadline" or "failure" && value.Duration == 0,
        Kind.Duration => value.Outcome is null && double.IsFinite(value.Duration) && value.Duration >= 0,
        Kind.RejectedWaiter => value.Outcome is null && value.Duration == 0,
        _ => false
    };

    private static void Increment(ref long total)
    {
        while (true)
        {
            var current = Volatile.Read(ref total);
            if (current == long.MaxValue) return;
            if (Interlocked.CompareExchange(ref total, current + 1, current) == current) return;
        }
    }

    internal enum Kind { Execution, Duration, RejectedWaiter }
    internal readonly record struct Observation(Kind Kind, string? Outcome = null, double Duration = 0);
}
