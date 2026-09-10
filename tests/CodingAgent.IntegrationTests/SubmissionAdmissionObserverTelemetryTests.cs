using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SubmissionAdmissionObserverTelemetryTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);
    private static readonly AsyncLocal<string?> Ambient = new();

    [Theory]
    [InlineData(0, "open")]
    [InlineData(1, "frozen")]
    [InlineData(2, "unavailable")]
    public async Task DecisionCounters_AreExactCumulativeFixedLabelAndSaturatingUnderContention(int index, string outcome)
    {
        using var gate = Gate(index);
        var measurements = new ConcurrentQueue<Sample>();
        using var listener = Listen(gate, measurements);
        await gate.CheckAsync();
        await Task.WhenAll(Enumerable.Range(0, 1000).Select(_ => Task.Run(() => gate.CheckAsync()))).WaitAsync(Limit);
        for (var collection = 0; collection < 2; collection++)
        {
            measurements.Clear();
            listener.RecordObservableInstruments();
            var samples = measurements.Where(s => s.Name == AgentSubmissionAdmissionGate.DecisionMetricName).ToArray();
            Assert.Equal(3, samples.Length);
            Assert.Equal(new[] { "frozen", "open", "unavailable" }, samples.Select(s => s.Label).Order().ToArray());
            Assert.All(samples, s =>
            {
                Assert.Equal("outcome", s.Key);
                Assert.Equal(s.Label == outcome ? 1001 : 0, s.Value);
            });
        }
        var totals = (long[])typeof(AgentSubmissionAdmissionGate)
            .GetField("_decisionTotals", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gate)!;
        Interlocked.Exchange(ref totals[index], long.MaxValue - 7);
        await Task.WhenAll(Enumerable.Range(0, 1000).Select(_ => Task.Run(() => gate.CheckAsync()))).WaitAsync(Limit);
        measurements.Clear();
        listener.RecordObservableInstruments();
        Assert.Equal(long.MaxValue, Assert.Single(measurements, s =>
            s.Name == AgentSubmissionAdmissionGate.DecisionMetricName && s.Label == outcome).Value);
    }

    [Fact]
    public async Task HeldLogger_DoesNotStarveHistogramOrDecisionTotals_AndPressureIsObservable()
    {
        using var hold = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = Gate(2, new BlockingLogger(entered, hold));
        var logs = Dispatcher(gate, "_logDispatcher");
        var histogram = Dispatcher(gate, "_histogramDispatcher");
        var measurements = new ConcurrentQueue<Sample>();
        var delay = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = Listen(gate, measurements, delay);
        try
        {
            Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, (await gate.CheckAsync().WaitAsync(Limit)).Outcome);
            await entered.Task.WaitAsync(Limit);
            Assert.Equal(2000, await delay.Task.WaitAsync(Limit));
            await Until(() => histogram.Retained == 0);
            Assert.True(histogram.TryEnqueue(() => throw new InvalidOperationException("synthetic observer fault")));
            await Until(() => histogram.Faulted == 1 && histogram.Retained == 0);
            var accepted = 0;
            Parallel.For(0, 200, _ => { if (logs.TryEnqueue(() => { })) Interlocked.Increment(ref accepted); });
            Assert.Equal(63, accepted);
            await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => gate.CheckAsync())).WaitAsync(Limit);
            listener.RecordObservableInstruments();
            AssertMetric(measurements, AgentSubmissionAdmissionGate.ObserverRetainedMetricName, "logs", 64);
            AssertMetric(measurements, AgentSubmissionAdmissionGate.ObserverRetainedMetricName, "histogram", 0);
            AssertMetric(measurements, AgentSubmissionAdmissionGate.ObserverDroppedMetricName, "logs", 137);
            AssertMetric(measurements, AgentSubmissionAdmissionGate.ObserverDroppedMetricName, "histogram", 0);
            AssertMetric(measurements, AgentSubmissionAdmissionGate.ObserverFaultedMetricName, "logs", 0);
            AssertMetric(measurements, AgentSubmissionAdmissionGate.ObserverFaultedMetricName, "histogram", 1);
            Assert.Equal(101, Assert.Single(measurements, s =>
                s.Name == AgentSubmissionAdmissionGate.DecisionMetricName && s.Label == "unavailable").Value);
            gate.Dispose();
            Assert.Equal(1, logs.Retained);
            Assert.Equal(200, logs.Dropped);
            Assert.False(logs.Completion.IsCompleted);
        }
        finally
        {
            hold.Set();
            gate.Dispose();
            await Task.WhenAll(logs.Completion, histogram.Completion).WaitAsync(Limit);
        }
    }

    [Theory]
    [InlineData("_logDispatcher", "_histogramDispatcher")]
    [InlineData("_histogramDispatcher", "_logDispatcher")]
    public async Task CrossPlaneAndFlowedRecursiveDispatch_AreRejected(string from, string to)
    {
        using var gate = Gate(0);
        var source = Dispatcher(gate, from);
        var target = Dispatcher(gate, to);
        var result = new TaskCompletionSource<(bool Direct, bool Flowed)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = 0;
        try
        {
            Assert.True(source.TryEnqueue(() =>
            {
                var direct = target.TryEnqueue(() => Interlocked.Increment(ref delivered));
                _ = Task.Run(() => result.TrySetResult((direct, target.TryEnqueue(() => Interlocked.Increment(ref delivered)))));
            }));
            Assert.Equal((false, false), await result.Task.WaitAsync(Limit));
            Assert.Equal(2, target.Dropped);
            Assert.Equal(0, delivered);
            var healthy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(target.TryEnqueue(() => healthy.TrySetResult()));
            await healthy.Task.WaitAsync(Limit);
        }
        finally
        {
            gate.Dispose();
            await Task.WhenAll(source.Completion, target.Completion).WaitAsync(Limit);
        }
    }

    [Theory]
    [InlineData("_logDispatcher", false)]
    [InlineData("_logDispatcher", true)]
    [InlineData("_histogramDispatcher", false)]
    [InlineData("_histogramDispatcher", true)]
    public async Task EveryCallbackHasNeutralContext_EvenAfterObserverPoisonsAmbientState(string field, bool flowAlreadySuppressed)
    {
        Ambient.Value = "creator-request";
        using var activity = new Activity("creator").Start();
        AgentSubmissionAdmissionGate gate;
        if (flowAlreadySuppressed)
        {
            using (ExecutionContext.SuppressFlow()) gate = Gate(0);
        }
        else gate = Gate(0);
        var dispatcher = Dispatcher(gate, field);
        var first = new TaskCompletionSource<(string?, Activity?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<(string?, Activity?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Activity? poisoned = null;
        try
        {
            Assert.True(dispatcher.TryEnqueue(() =>
            {
                first.TrySetResult((Ambient.Value, Activity.Current));
                Ambient.Value = "poisoned-observer";
                poisoned = new Activity("poisoned").Start();
                throw new InvalidOperationException("fault after ambient mutation");
            }));
            Assert.Equal(((string?)null, (Activity?)null), await first.Task.WaitAsync(Limit));
            await Until(() => dispatcher.Faulted == 1 && dispatcher.Retained == 0);
            Assert.True(dispatcher.TryEnqueue(() => second.TrySetResult((Ambient.Value, Activity.Current))));
            Assert.Equal(((string?)null, (Activity?)null), await second.Task.WaitAsync(Limit));
            Assert.Equal("creator-request", Ambient.Value);
            Assert.Same(activity, Activity.Current);
        }
        finally
        {
            gate.Dispose();
            await dispatcher.Completion.WaitAsync(Limit);
            poisoned?.Dispose();
            Ambient.Value = null;
        }
    }

    [Theory]
    [InlineData("_logDispatcher")]
    [InlineData("_histogramDispatcher")]
    public async Task DiagnosticFaultAndDropTotals_Saturate(string field)
    {
        using var gate = Gate(0);
        var dispatcher = Dispatcher(gate, field);
        typeof(SubmissionAdmissionObserverDispatcher).GetField("_faulted", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(dispatcher, long.MaxValue - 1);
        typeof(SubmissionAdmissionObserverDispatcher).GetField("_dropped", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(dispatcher, long.MaxValue - 1);
        try
        {
            for (var i = 0; i < 2; i++)
            {
                Assert.True(dispatcher.TryEnqueue(() => throw new InvalidOperationException("synthetic fault")));
                await Until(() => dispatcher.Retained == 0);
            }
            Assert.Equal(long.MaxValue, dispatcher.Faulted);
            gate.Dispose();
            Assert.False(dispatcher.TryEnqueue(() => { }));
            Assert.False(dispatcher.TryEnqueue(() => { }));
            Assert.Equal(long.MaxValue, dispatcher.Dropped);
        }
        finally
        {
            gate.Dispose();
            await dispatcher.Completion.WaitAsync(Limit);
        }
    }

    private static AgentSubmissionAdmissionGate Gate(int outcome, ILogger<AgentSubmissionAdmissionGate>? logger = null) =>
        new(new Source(outcome), new AgentSubmissionAdmissionOptions
        {
            CacheTtlMilliseconds = 2000, RefreshJitterRatio = 0, RefreshTimeoutSeconds = 5,
            RetryAfterSeconds = 47, MaxFutureClockSkewSeconds = 30
        }, new Clock(), logger ?? NullLogger<AgentSubmissionAdmissionGate>.Instance,
        () => 0, _ => Task.Delay(Timeout.InfiniteTimeSpan));

    private static SubmissionAdmissionObserverDispatcher Dispatcher(AgentSubmissionAdmissionGate gate, string field) =>
        (SubmissionAdmissionObserverDispatcher)typeof(AgentSubmissionAdmissionGate)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gate)!;

    private static MeterListener Listen(AgentSubmissionAdmissionGate gate, ConcurrentQueue<Sample> samples,
        TaskCompletionSource<double>? delay = null)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (!ReferenceEquals(instrument.Meter, gate.TelemetryMeter)) return;
            if (instrument.Name == AgentSubmissionAdmissionGate.DecisionMetricName ||
                instrument.Name == AgentSubmissionAdmissionGate.RefreshAbandonmentMetricName ||
                instrument.Name == AgentSubmissionAdmissionGate.ObserverDroppedMetricName ||
                instrument.Name == AgentSubmissionAdmissionGate.ObserverFaultedMetricName)
                Assert.IsType<ObservableCounter<long>>(instrument);
            if (instrument.Name == AgentSubmissionAdmissionGate.ObserverRetainedMetricName)
                Assert.IsType<ObservableUpDownCounter<long>>(instrument);
            if (instrument.Name == AgentSubmissionAdmissionGate.RefreshDelayMetricName)
                Assert.IsType<Histogram<double>>(instrument);
            current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            if (instrument.Name == AgentSubmissionAdmissionGate.DecisionMetricName ||
                instrument.Name.StartsWith("coding_agent.submission_admission.observers.", StringComparison.Ordinal))
            {
                Assert.Equal(1, tags.Length);
                samples.Enqueue(new Sample(instrument.Name, measurement, tags[0].Key, (string)tags[0].Value!));
            }
            else Assert.Empty(tags.ToArray());
        });
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
        {
            Assert.Equal(AgentSubmissionAdmissionGate.RefreshDelayMetricName, instrument.Name);
            Assert.Empty(tags.ToArray());
            delay?.TrySetResult(measurement);
        });
        listener.Start();
        return listener;
    }

    private static void AssertMetric(IEnumerable<Sample> samples, string name, string plane, long expected)
    {
        var sample = Assert.Single(samples, s => s.Name == name && s.Label == plane);
        Assert.Equal("plane", sample.Key);
        Assert.Equal(expected, sample.Value);
    }

    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < Limit, "Timed out waiting for diagnostic settlement.");
            await Task.Delay(10);
        }
    }

    private sealed record Sample(string Name, long Value, string Key, string Label);
    private sealed class Clock : TimeProvider
    {
        public override long GetTimestamp() => 0;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(20_000);
    }
    private sealed class Source(int outcome) : IAgentSubmissionAdmissionStateSource
    {
        public Task<AgentSubmissionAdmissionState?> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(outcome == 2 ? null : new AgentSubmissionAdmissionState(
                outcome == 0 ? AgentSubmissionAdmissionMode.Open : AgentSubmissionAdmissionMode.Frozen,
                1, new Clock().GetUtcNow()));
    }
    private sealed class BlockingLogger(TaskCompletionSource entered, ManualResetEventSlim hold) : ILogger<AgentSubmissionAdmissionGate>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            entered.TrySetResult();
            hold.Wait();
        }
    }
}
