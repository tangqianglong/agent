using System.Threading.Channels;

namespace CodingAgent.Application.Observability;

// One consumer and at most 64 retained samples, INCLUDING the callback currently publishing.
// The execution path never waits for capacity or invokes the measurement delegate.
internal sealed class CommandReconciliationMetricPublisher
{
    internal const int MaximumCapacity = 64;
    private readonly Channel<Observation> channel;
    private readonly Func<string, double, bool> record;
    private readonly int capacity;
    private int pending;
    private long published;
    private long failed;
    private long rejected;

    internal CommandReconciliationMetricPublisher(Func<string, double, bool> record, int capacity = MaximumCapacity)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (capacity is < 1 or > MaximumCapacity) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.record = record;
        this.capacity = capacity;
        channel = Channel.CreateBounded<Observation>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
        // Do not carry caller AsyncLocal identity, lease or request context into the process-lifetime worker.
        if (ExecutionContext.IsFlowSuppressed()) Completion = Task.Run(ConsumeAsync);
        else
        {
            using var suppressed = ExecutionContext.SuppressFlow();
            Completion = Task.Run(ConsumeAsync);
        }
    }

    internal int Pending => Volatile.Read(ref pending);
    internal long Published => Volatile.Read(ref published);
    internal long Failed => Volatile.Read(ref failed);
    internal long Rejected => Volatile.Read(ref rejected);
    internal Task Completion { get; }
    internal void Complete() => channel.Writer.TryComplete();

    internal bool TryPublish(string outcome, double durationMilliseconds)
    {
        if (outcome is not ("completed" or "running" or "not_found" or "unsupported" or
            "identity_conflict" or "unavailable" or "invalid") ||
            !double.IsFinite(durationMilliseconds) || durationMilliseconds < 0)
            return false;
        while (true)
        {
            var retained = Volatile.Read(ref pending);
            if (retained >= capacity)
            {
                Increment(ref rejected);
                return false;
            }
            if (Interlocked.CompareExchange(ref pending, retained + 1, retained) == retained) break;
        }
        var admitted = false;
        try
        {
            admitted = channel.Writer.TryWrite(new Observation(outcome, durationMilliseconds));
            return admitted;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (!admitted)
            {
                Increment(ref rejected);
                Interlocked.Decrement(ref pending);
            }
        }
    }

    private async Task ConsumeAsync()
    {
        await foreach (var observation in channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var success = false;
            try { success = record(observation.Outcome, observation.DurationMilliseconds); }
            catch { /* A hostile observer cannot terminate the sole publication consumer. */ }
            finally
            {
                if (success) Increment(ref published);
                else Increment(ref failed);
                Interlocked.Decrement(ref pending);
            }
        }
    }

    // Cumulative process-lifetime health totals saturate instead of wrapping or becoming negative.
    private static void Increment(ref long total)
    {
        while (true)
        {
            var current = Volatile.Read(ref total);
            if (current == long.MaxValue) return;
            if (Interlocked.CompareExchange(ref total, current + 1, current) == current) return;
        }
    }

    private readonly record struct Observation(string Outcome, double DurationMilliseconds);
}
