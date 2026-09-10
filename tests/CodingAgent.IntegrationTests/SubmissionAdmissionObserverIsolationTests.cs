using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SubmissionAdmissionObserverIsolationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);
    private static readonly AsyncLocal<string?> Ambient = new();

    [Theory]
    [InlineData(AgentSubmissionAdmissionGate.DecisionMetricName)]
    [InlineData(AgentSubmissionAdmissionGate.RefreshDelayMetricName)]
    [InlineData(AgentSubmissionAdmissionGate.RefreshAbandonmentMetricName)]
    public async Task HeldMeasurementObserver_CannotHoldDecisionsOrPhysicalRefreshCustody(string metric)
    {
        var abandoned = metric == AgentSubmissionAdmissionGate.RefreshAbandonmentMetricName;
        var clock = new Clock();
        var source = new Source(clock, abandoned ? "timeout" : "open");
        var deadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = Gate(source, clock, deadline: deadline.Task);
        using var hold = new Hold();
        using var listener = new MeterListener();
        Instrument? selected = null;
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, gate.TelemetryMeter) && instrument.Name == metric)
            {
                selected = instrument;
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => hold.Block());
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => hold.Block());
        listener.Start();
        Assert.NotNull(selected);
        var first = Task.Run(() => gate.CheckAsync());
        Task collection = Task.CompletedTask;
        Task<AgentSubmissionAdmissionDecision>? cached = null;
        Task<AgentSubmissionAdmissionDecision>? expired = null;
        var firstCompleted = false;
        var cachedCompleted = false;
        var expiredCompleted = !abandoned;
        var readsWhileHeld = 0;
        try
        {
            await source.Started.Task.WaitAsync(Limit);
            if (abandoned) deadline.TrySetResult();
            // The same frozen test supports the original push counter and pull-counter repair.
            if (selected.IsObservable)
            {
                await first.WaitAsync(Limit);
                collection = Task.Run(listener.RecordObservableInstruments);
            }
            await hold.Entered.Task.WaitAsync(Limit);
            cached = Task.Run(() => gate.CheckAsync());
            firstCompleted = await CompletesBeforeRelease(first);
            cachedCompleted = await CompletesBeforeRelease(cached);
            if (abandoned)
            {
                clock.Advance(TimeSpan.FromSeconds(3));
                expired = Task.Run(() => gate.CheckAsync());
                expiredCompleted = await CompletesBeforeRelease(expired);
            }
            readsWhileHeld = source.ReadCount;
        }
        finally
        {
            hold.Release.Set();
            source.Release.TrySetResult();
            await first.WaitAsync(Limit);
            if (cached is not null) await cached.WaitAsync(Limit);
            if (expired is not null) await expired.WaitAsync(Limit);
            await collection.WaitAsync(Limit);
            await Until(() => !gate.RefreshInFlight);
        }
        Assert.True(firstCompleted && cachedCompleted && expiredCompleted,
            $"First={firstCompleted}; cached={cachedCompleted}; expired={expiredCompleted} completed before observer release.");
        Assert.Equal(1, readsWhileHeld);
        Assert.Equal(abandoned ? AgentSubmissionAdmissionOutcome.Unavailable : AgentSubmissionAdmissionOutcome.Open,
            (await first).Outcome);
        Assert.Equal(await first, await cached!);
        if (expired is not null) Assert.Equal(await first, await expired);
        Assert.Equal(TimeSpan.FromSeconds(47), (await first).RetryAfter);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("fault")]
    [InlineData("timeout")]
    [InlineData("cancel-fault")]
    [InlineData("jitter-fault")]
    public async Task HeldLogger_CannotHoldDeadlineCachePublicationOrDecision(string kind)
    {
        var clock = new Clock();
        var source = new Source(clock, kind);
        var deadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hold = new Hold();
        var logger = new HeldLogger(hold);
        using var gate = Gate(source, clock, logger, deadline.Task,
            kind == "jitter-fault" ? () => throw new InvalidOperationException("sensitive-jitter-payload") : null);
        var first = Task.Run(() => gate.CheckAsync());
        Task<AgentSubmissionAdmissionDecision>? cached = null;
        var firstCompleted = false;
        var cachedCompleted = false;
        var readsWhileHeld = 0;
        try
        {
            await source.Started.Task.WaitAsync(Limit);
            if (kind is "timeout" or "cancel-fault") deadline.TrySetResult();
            await hold.Entered.Task.WaitAsync(Limit);
            cached = Task.Run(() => gate.CheckAsync());
            firstCompleted = await CompletesBeforeRelease(first);
            cachedCompleted = await CompletesBeforeRelease(cached);
            readsWhileHeld = source.ReadCount;
        }
        finally
        {
            hold.Release.Set();
            source.Release.TrySetResult();
            await first.WaitAsync(Limit);
            if (cached is not null) await cached.WaitAsync(Limit);
            await Until(() => !gate.RefreshInFlight);
        }
        Assert.True(firstCompleted && cachedCompleted,
            $"First={firstCompleted}; cached={cachedCompleted} completed before logger release.");
        Assert.Equal(1, readsWhileHeld);
        Assert.Equal(kind == "jitter-fault" ? AgentSubmissionAdmissionOutcome.Open : AgentSubmissionAdmissionOutcome.Unavailable,
            (await first).Outcome);
        Assert.Equal(await first, await cached!);
        Assert.All(logger.Messages, message => Assert.DoesNotContain("sensitive-", message));
    }

    [Theory]
    [InlineData("_logDispatcher")]
    [InlineData("_histogramDispatcher")]
    public async Task BoundedDispatcher_IncludesActiveCallbackAndDropsQueuedWorkOnClose(string field)
    {
        var clock = new Clock();
        using var gate = Gate(new Source(clock, "open"), clock);
        var dispatcher = Dispatcher(gate, field);
        using var hold = new Hold();
        var delivered = 0;
        Assert.True(Enqueue(dispatcher, () => { Interlocked.Increment(ref delivered); hold.Block(); }));
        try
        {
            await hold.Entered.Task.WaitAsync(Limit);
            var accepted = 0;
            Parallel.For(0, 200, _ =>
            {
                if (Enqueue(dispatcher, () => Interlocked.Increment(ref delivered)))
                    Interlocked.Increment(ref accepted);
            });
            Assert.Equal(63, accepted);
            Assert.Equal(64, Count(dispatcher, "Retained"));
            Assert.Equal(137, Count(dispatcher, "Dropped"));
            gate.Dispose();
            Assert.Equal(1, Count(dispatcher, "Retained"));
            Assert.Equal(200, Count(dispatcher, "Dropped"));
            Assert.False(Enqueue(dispatcher, () => Interlocked.Increment(ref delivered)));
            Assert.Equal(201, Count(dispatcher, "Dropped"));
            Assert.False(Completion(dispatcher).IsCompleted);
        }
        finally
        {
            hold.Release.Set();
            gate.Dispose();
            await Completion(dispatcher).WaitAsync(Limit);
        }
        Assert.Equal(1, delivered);
        Assert.Equal(0, Count(dispatcher, "Retained"));
        Assert.Equal(0, Count(dispatcher, "Faulted"));
    }

    [Theory]
    [InlineData("_logDispatcher")]
    [InlineData("_histogramDispatcher")]
    public async Task Dispatcher_DoesNotFlowContextRecurseOrLoseCapacityAfterFault(string field)
    {
        Ambient.Value = "sensitive-request-context";
        using var activity = new Activity("request").Start();
        var clock = new Clock();
        using var gate = Gate(new Source(clock, "open"), clock);
        var dispatcher = Dispatcher(gate, field);
        string? observedAmbient = "unset";
        Activity? observedActivity = activity;
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(Enqueue(dispatcher, () =>
            {
                observedAmbient = Ambient.Value;
                observedActivity = Activity.Current;
                observed.TrySetResult();
                throw new InvalidOperationException("diagnostic callback failure");
            }));
            await observed.Task.WaitAsync(Limit);
            await Until(() => Count(dispatcher, "Faulted") == 1 && Count(dispatcher, "Retained") == 0);
            Assert.Null(observedAmbient);
            Assert.Null(observedActivity);
            var nestedAccepted = true;
            var recursiveDelivered = false;
            var recursive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(Enqueue(dispatcher, () =>
            {
                nestedAccepted = Enqueue(dispatcher, () => recursiveDelivered = true);
                recursive.TrySetResult();
            }));
            await recursive.Task.WaitAsync(Limit);
            await Until(() => Count(dispatcher, "Retained") == 0);
            Assert.False(nestedAccepted);
            Assert.False(recursiveDelivered);
            Assert.Equal(1, Count(dispatcher, "Dropped"));
            var healthy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(Enqueue(dispatcher, () => healthy.TrySetResult()));
            await healthy.Task.WaitAsync(Limit);
        }
        finally
        {
            Ambient.Value = null;
            gate.Dispose();
            await Completion(dispatcher).WaitAsync(Limit);
        }
    }

    [Theory]
    [InlineData(0, "open")]
    [InlineData(1, "frozen")]
    [InlineData(2, "invalid")]
    public async Task CumulativeDecisionStorage_SaturatesInsteadOfWrapping(int index, string kind)
    {
        var clock = new Clock();
        using var gate = Gate(new Source(clock, kind), clock);
        var field = typeof(AgentSubmissionAdmissionGate).GetField("_decisionTotals", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var totals = Assert.IsType<long[]>(field.GetValue(gate));
        Assert.Equal(3, totals.Length);
        totals[index] = long.MaxValue - 1;
        await gate.CheckAsync();
        await gate.CheckAsync();
        Assert.Equal(long.MaxValue, totals[index]);
        Assert.All(totals.Where((_, i) => i != index), value => Assert.Equal(0, value));
    }

    [Fact]
    public void CumulativeAbandonmentStorage_SaturatesInsteadOfWrapping()
    {
        var clock = new Clock();
        using var gate = Gate(new Source(clock, "open"), clock);
        var field = typeof(AgentSubmissionAdmissionGate).GetField("_refreshAbandonmentTotal", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(gate, long.MaxValue - 1);
        var record = typeof(AgentSubmissionAdmissionGate).GetMethod("TryRecordRefreshAbandonment", BindingFlags.Instance | BindingFlags.NonPublic)!;
        record.Invoke(gate, null);
        record.Invoke(gate, null);
        Assert.Equal(long.MaxValue, Assert.IsType<long>(field.GetValue(gate)));
    }

    [Theory]
    [InlineData("open", AgentSubmissionAdmissionOutcome.Open)]
    [InlineData("frozen", AgentSubmissionAdmissionOutcome.Frozen)]
    [InlineData("invalid", AgentSubmissionAdmissionOutcome.Unavailable)]
    public async Task HealthyDecisions_RemainCachedAndRefreshAfterMonotonicExpiry(string kind, AgentSubmissionAdmissionOutcome expected)
    {
        var clock = new Clock();
        var source = new Source(clock, kind);
        using var gate = Gate(source, clock);
        var first = await gate.CheckAsync();
        Assert.Equal(expected, first.Outcome);
        Assert.Equal(first, await gate.CheckAsync());
        Assert.Equal(1, source.ReadCount);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(first, await gate.CheckAsync());
        Assert.Equal(2, source.ReadCount);
    }

    private static AgentSubmissionAdmissionGate Gate(Source source, Clock clock,
        ILogger<AgentSubmissionAdmissionGate>? logger = null, Task? deadline = null, Func<double>? jitter = null) =>
        new(source, new AgentSubmissionAdmissionOptions
        {
            CacheTtlMilliseconds = 2000, RefreshJitterRatio = jitter is null ? 0 : 0.2,
            QueryTimeoutSeconds = 3, RefreshTimeoutSeconds = 5, RetryAfterSeconds = 47,
            MaxFutureClockSkewSeconds = 30
        }, clock, logger ?? NullLogger<AgentSubmissionAdmissionGate>.Instance,
        jitter ?? (() => 0), _ => deadline ?? Task.Delay(Timeout.InfiniteTimeSpan));

    private static async Task<bool> CompletesBeforeRelease(Task task) =>
        ReferenceEquals(task, await Task.WhenAny(task, Task.Delay(TimeSpan.FromMilliseconds(400))));

    private static async Task Until(Func<bool> condition)
    {
        var stop = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stop.Elapsed < Limit, "Timed out waiting for physical settlement.");
            await Task.Delay(10);
        }
    }

    // These reflection checks express new bounded-dispatch/storage contracts without preventing
    // compilation against the original gate. Missing storage is not a separate production defect.
    private static object Dispatcher(AgentSubmissionAdmissionGate gate, string name)
    {
        var field = typeof(AgentSubmissionAdmissionGate).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<object>(field.GetValue(gate));
    }
    private static bool Enqueue(object dispatcher, Action action) =>
        Assert.IsType<bool>(dispatcher.GetType().GetMethod("TryEnqueue", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dispatcher, [action]));
    private static long Count(object dispatcher, string name) => Convert.ToInt64(
        dispatcher.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dispatcher));
    private static Task Completion(object dispatcher) => Assert.IsAssignableFrom<Task>(
        dispatcher.GetType().GetProperty("Completion", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dispatcher));

    private sealed class Hold : IDisposable
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new();
        internal void Block() { Entered.TrySetResult(); Release.Wait(); }
        public void Dispose() => Release.Dispose();
    }

    private sealed class HeldLogger(Hold hold) : ILogger<AgentSubmissionAdmissionGate>
    {
        internal ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Enqueue(formatter(state, exception));
            hold.Block();
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long _timestamp;
        private readonly DateTimeOffset _origin = new(2026, 9, 10, 0, 0, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public override DateTimeOffset GetUtcNow() => _origin + TimeSpan.FromTicks(GetTimestamp());
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);
    }

    private sealed class Source(Clock clock, string kind) : IAgentSubmissionAdmissionStateSource
    {
        private readonly DateTimeOffset _updatedAt = clock.GetUtcNow();
        private int _reads;
        internal int ReadCount => Volatile.Read(ref _reads);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AgentSubmissionAdmissionState?> ReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            using var registration = kind == "cancel-fault" ? cancellationToken.Register(
                () => throw new InvalidOperationException("sensitive-cancellation-payload")) : default;
            Started.TrySetResult();
            if (kind is "timeout" or "cancel-fault") await Release.Task;
            if (kind == "fault") throw new InvalidOperationException("sensitive-provider-payload");
            if (kind == "invalid") return null;
            return new AgentSubmissionAdmissionState(kind == "frozen" ? AgentSubmissionAdmissionMode.Frozen : AgentSubmissionAdmissionMode.Open,
                1, _updatedAt);
        }
    }
}
