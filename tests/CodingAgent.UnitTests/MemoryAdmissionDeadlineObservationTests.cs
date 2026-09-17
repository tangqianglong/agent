using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class MemoryAdmissionDeadlineObservationTests
{
    private static readonly TimeSpan Expiration = TimeSpan.FromMilliseconds(60);
    public static IEnumerable<object[]> Gates() => new[] { "prompt", "request", "response" }.Select(kind => new object[] { kind });
    public static IEnumerable<object[]> HealthyCases() => Gates().SelectMany(args =>
        new[] { "grant", "cancel", "timeout-signal", "queue-full" }.Select(mode => new object[] { args[0], mode }));
    public static IEnumerable<object[]> ExpiryCases() => Gates().SelectMany(args =>
        new[] { false, true }.Select(hostile => new object[] { args[0], hostile }));

    [Theory]
    [MemberData(nameof(HealthyCases))]
    public async Task HealthyBeforeDeadlinePreservesAdmissionContracts(string kind, string mode)
    {
        await using var gate = new Gate(kind, TimeSpan.FromSeconds(30), 1);
        using var probe = new Probe(kind);
        using var caller = new CancellationTokenSource();
        var holder = await gate.Acquire(10);
        var pending = gate.Acquire(7, caller.Token);
        Assert.Equal(1, gate.Waiters);
        Assert.False(pending.IsCompleted);
        switch (mode)
        {
            case "cancel":
                caller.Cancel();
                var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(await Observe(pending));
                Assert.Equal(caller.Token, cancelled.CancellationToken);
                Assert.Equal(new[] { "cancelled" }, probe.Waits.ToArray());
                break;
            case "timeout-signal":
                gate.Timeouts.Single().Cancel();
                AssertFailure(kind, await Observe(pending), "CapacityTimeout");
                Assert.Equal(new[] { "capacity-timeout" }, probe.Waits.ToArray());
                break;
            default:
                if (mode == "queue-full") AssertFailure(kind, await Observe(gate.Acquire(1)), "QueueFull");
                holder.Dispose();
                using (await pending.WaitAsync(TimeSpan.FromSeconds(5))) Assert.Equal(7, gate.Reserved);
                Assert.Equal(new[] { "granted" }, probe.Waits.ToArray());
                break;
        }
        holder.Dispose();
        AssertIdle(gate);
        Assert.Equal(mode == "grant" ? 0 : 1, probe.Rejections.Count);
        using (await gate.Acquire(10)) Assert.Equal(10, gate.Reserved);
        AssertIdle(gate);
    }

    [Theory]
    [MemberData(nameof(ExpiryCases))]
    public async Task ExpiredWaiterCannotConsumeReleasedCapacity(string kind, bool throwingObserver)
    {
        await using var gate = new Gate(kind, Expiration);
        using var probe = new Probe(kind, throwingObserver);
        var holder = await gate.Acquire(10);
        var pending = gate.Acquire(7);
        await ElapseDeadline();
        Assert.False(pending.IsCompleted); // Timer callback is deliberately withheld.
        Assert.All(gate.Timeouts, timer => Assert.False(timer.IsCancellationRequested));
        holder.Dispose();
        AssertFailure(kind, await Observe(pending), "CapacityTimeout");
        AssertIdle(gate);
        Assert.Equal(new[] { "capacity-timeout" }, probe.Waits.ToArray());
        Assert.Equal(new[] { "capacity-timeout" }, probe.Rejections.ToArray());
        using (await gate.Acquire(10)) Assert.Equal(10, gate.Reserved);
        AssertIdle(gate);
    }

    [Theory]
    [MemberData(nameof(Gates))]
    public async Task NewArrivalReclaimsExpiredHeadBeforeQueueFullRejection(string kind)
    {
        await using var gate = new Gate(kind, Expiration, 1);
        using var probe = new Probe(kind);
        var holder = await gate.Acquire(8);
        var expired = gate.Acquire(7); // Too heavy even after expiry; check deadline before weight.
        await ElapseDeadline();
        using (await gate.Acquire(2).WaitAsync(TimeSpan.FromSeconds(5)))
        {
            AssertFailure(kind, await Observe(expired), "CapacityTimeout");
            Assert.Equal(10, gate.Reserved);
            Assert.Equal(0, gate.Waiters);
        }
        holder.Dispose();
        AssertIdle(gate);
        Assert.Equal(new[] { "capacity-timeout" }, probe.Waits.ToArray());
        Assert.Equal(new[] { "capacity-timeout" }, probe.Rejections.ToArray());
    }

    [Theory]
    [MemberData(nameof(Gates))]
    public async Task PartialReleaseRetiresExpiredHeadEvenWhenItStillCannotFit(string kind)
    {
        await using var gate = new Gate(kind, Expiration);
        using var probe = new Probe(kind);
        var first = await gate.Acquire(6);
        var second = await gate.Acquire(2);
        var expired = gate.Acquire(7);
        await ElapseDeadline();
        second.Dispose();
        Assert.Equal(0, gate.Waiters);
        AssertFailure(kind, await Observe(expired), "CapacityTimeout");
        Assert.Equal(6, gate.Reserved);
        using (await gate.Acquire(4)) Assert.Equal(10, gate.Reserved);
        first.Dispose();
        AssertIdle(gate);
        Assert.Equal(new[] { "capacity-timeout" }, probe.Rejections.ToArray());
    }

    [Theory]
    [MemberData(nameof(Gates))]
    public async Task CancellationDispatchRetiresOtherExpiredWaiter(string kind)
    {
        await using var gate = new Gate(kind, Expiration);
        using var probe = new Probe(kind);
        using var caller = new CancellationTokenSource();
        var holder = await gate.Acquire(8);
        var expired = gate.Acquire(7);
        var cancelled = gate.Acquire(1, caller.Token);
        await ElapseDeadline();
        caller.Cancel();
        Assert.Equal(0, gate.Waiters);
        AssertFailure(kind, await Observe(expired), "CapacityTimeout");
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(await Observe(cancelled)).CancellationToken);
        holder.Dispose();
        AssertIdle(gate);
        Assert.Equal(new[] { "cancelled", "capacity-timeout" }, probe.Waits.ToArray());
        Assert.Equal(new[] { "cancelled", "capacity-timeout" }, probe.Rejections.ToArray());
    }

    [Theory]
    [MemberData(nameof(Gates))]
    public async Task QueueDeadlineStartsBeforeTimeoutSourceSetupReturns(string kind)
    {
        using var entered = new ManualResetEventSlim();
        using var allow = new ManualResetEventSlim();
        await using var gate = new Gate(kind, Expiration, factory: () =>
        {
            entered.Set();
            if (!allow.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test setup barrier not released.");
            return new CancellationTokenSource();
        });
        using var probe = new Probe(kind);
        var holder = await gate.Acquire(10);
        var pending = Task.Run(() => gate.Acquire(7));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            await ElapseDeadline();
            holder.Dispose();
            Assert.Equal(0, gate.Waiters);
            allow.Set();
            AssertFailure(kind, await Observe(pending), "CapacityTimeout");
            AssertIdle(gate);
            Assert.Equal(new[] { "capacity-timeout" }, probe.Rejections.ToArray());
        }
        finally
        {
            allow.Set();
            _ = await Observe(pending);
        }
    }

    [Theory]
    [MemberData(nameof(Gates))]
    public async Task DelayedCallerCancellationCallbackCannotPublishGrantedOutcome(string kind)
    {
        await using var gate = new Gate(kind, TimeSpan.FromSeconds(30));
        using var probe = new Probe(kind);
        using var caller = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var allow = new ManualResetEventSlim();
        var holder = await gate.Acquire(10);
        var pending = gate.Acquire(7, caller.Token);
        // Registered last, this callback runs before the gate callback and withholds it.
        using var blocker = caller.Token.UnsafeRegister(_ =>
        {
            entered.Set();
            if (!allow.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test cancellation barrier not released.");
        }, null);
        var cancellation = Task.Run(() => caller.Cancel());
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(caller.IsCancellationRequested);
            holder.Dispose();
            Assert.Equal(new[] { "cancelled" }, probe.Waits.ToArray());
            Assert.Equal(new[] { "cancelled" }, probe.Rejections.ToArray());
            AssertIdle(gate);
            allow.Set();
            await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(await Observe(pending)).CancellationToken);
        }
        finally
        {
            allow.Set();
            await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await Observe(pending);
        }
    }

    private static async Task ElapseDeadline()
    {
        // Started after Acquire returned: this lower bound is later than the queue timestamp.
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < Expiration + TimeSpan.FromMilliseconds(20))
            await Task.Delay(10);
    }

    private static async Task<Exception?> Observe(Task<IDisposable> task)
    {
        try { using var lease = await task.WaitAsync(TimeSpan.FromSeconds(5)); return null; }
        catch (Exception exception) { return exception; }
    }

    private static void AssertFailure(string kind, Exception? exception, string failure)
    {
        var actual = kind switch
        {
            "prompt" => Assert.IsType<AgentPromptMemoryAdmissionRejectedException>(exception).Failure.ToString(),
            "request" => Assert.IsType<OpenAIRequestBufferAdmissionRejectedException>(exception).Failure.ToString(),
            _ => Assert.IsType<OpenAIResponseBufferAdmissionRejectedException>(exception).Failure.ToString()
        };
        Assert.Equal(failure, actual);
    }

    private static void AssertIdle(Gate gate)
    {
        Assert.Equal(0, gate.Reserved);
        Assert.Equal(0, gate.Waiters);
        if (gate.Queued is { } queued) Assert.Equal(0, queued);
    }

    private sealed class Gate : IAsyncDisposable
    {
        private readonly Func<int, CancellationToken, Task<IDisposable>> _acquire;
        private readonly Func<long> _reserved;
        private readonly Func<int> _waiters;
        private readonly Func<long>? _queued;
        private readonly ConcurrentQueue<Task<IDisposable>> _tasks = new();
        private readonly CancellationTokenSource _lifetime = new();
        public ConcurrentQueue<CancellationTokenSource> Timeouts { get; } = new();
        public long Reserved => _reserved();
        public int Waiters => _waiters();
        public long? Queued => _queued?.Invoke();

        public Gate(string kind, TimeSpan timeout, int maximumWaiters = 8, Func<CancellationTokenSource>? factory = null)
        {
            CancellationTokenSource CreateTimeout(TimeSpan ignored)
            {
                var source = factory?.Invoke() ?? new CancellationTokenSource();
                Timeouts.Enqueue(source);
                return source;
            }
            switch (kind)
            {
                case "prompt":
                    var prompt = new AgentPromptMemoryGate(10, maximumWaiters, timeout, CreateTimeout);
                    _acquire = (weight, token) => prompt.AcquireAsync(weight, token).AsTask();
                    _reserved = () => prompt.ReservedCharacters;
                    _waiters = () => prompt.WaitingCount;
                    _queued = () => prompt.QueuedCharacters;
                    break;
                case "request":
                    var request = new OpenAIRequestBufferBudget(10, maximumWaiters, timeout, CreateTimeout);
                    _acquire = (weight, token) => Widen(request.AcquireAsync(weight, token).AsTask());
                    _reserved = () => request.ReservedBytes;
                    _waiters = () => request.WaitingCount;
                    break;
                default:
                    var response = new OpenAIResponseBufferBudget(10, maximumWaiters, timeout, CreateTimeout);
                    _acquire = (weight, token) => Widen(response.AcquireAsync(weight, token).AsTask());
                    _reserved = () => response.ReservedBytes;
                    _waiters = () => response.WaitingCount;
                    break;
            }
        }

        public Task<IDisposable> Acquire(int weight, CancellationToken token = default)
        {
            Task<IDisposable> task;
            try { task = _acquire(weight, token.CanBeCanceled ? token : _lifetime.Token); }
            catch (Exception exception) { task = Task.FromException<IDisposable>(exception); }
            _tasks.Enqueue(task);
            return task;
        }

        private static async Task<IDisposable> Widen<T>(Task<T> task) where T : IDisposable => await task;
        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            foreach (var source in Timeouts)
            {
                try { source.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            foreach (var task in _tasks) _ = await Observe(task); // Settle fixtures, never production assertions.
            foreach (var source in Timeouts) source.Dispose();
            _lifetime.Dispose();
        }
    }

    private sealed class Probe : IDisposable
    {
        private readonly MeterListener _listener = new();
        public ConcurrentQueue<string> Waits { get; } = new();
        public ConcurrentQueue<string> Rejections { get; } = new();
        public Probe(string kind, bool throwing = false)
        {
            var names = kind switch
            {
                "prompt" => (AgentDiagnostics.PromptMemoryAdmissionWaitMetricName, AgentDiagnostics.PromptMemoryAdmissionRejectionMetricName),
                "request" => (AgentDiagnostics.OpenAIRequestBufferAdmissionWaitMetricName, AgentDiagnostics.OpenAIRequestBufferAdmissionRejectionMetricName),
                _ => (AgentDiagnostics.OpenAIResponseBufferAdmissionWaitMetricName, AgentDiagnostics.OpenAIResponseBufferAdmissionRejectionMetricName)
            };
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && (instrument.Name == names.Item1 || instrument.Name == names.Item2))
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            {
                Waits.Enqueue(Tag(tags, "outcome"));
                if (throwing) throw new IOException("Hostile test observer.");
            });
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                Rejections.Enqueue(Tag(tags, "reason"));
                if (throwing) throw new IOException("Hostile test observer.");
            });
            _listener.Start();
        }
        private static string Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
        {
            foreach (var tag in tags) if (tag.Key == name) return tag.Value?.ToString() ?? "<null>";
            return "<missing>";
        }
        public void Dispose() => _listener.Dispose();
    }
}
