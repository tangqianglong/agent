using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Plane = CodingAgent.Application.Observability.AgentSelfDiagnosticDispatchDiagnostics.Plane;
using System.Diagnostics.Tracing;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using CodingAgent.Application.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class SelfDiagnosticDispatchTests
{
    [Fact]
    public async Task BlockingMetricCannotHoldEventProducer()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Name == AgentDiagnostics.OpenTelemetrySelfDiagnosticEventMetricName)
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            entered.Set();
            release.Wait();
            exited.Set();
        });
        listener.Start();
        using var diagnostics = Create(new CallbackLogger(() => { }));
        var producer = Task.Run(() => Send(diagnostics));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            await producer.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            release.Set();
            await producer.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(exited.Wait(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task BlockingLoggerCannotHoldEventProducer()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        using var diagnostics = Create(new CallbackLogger(() =>
        {
            entered.Set();
            release.Wait();
            exited.Set();
        }));
        var producer = Task.Run(() => Send(diagnostics));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            await producer.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            release.Set();
            await producer.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(exited.Wait(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task BlockingSummaryCannotHoldStop()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        var calls = 0;
        using var diagnostics = Create(new CallbackLogger(() =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                entered.Set();
                release.Wait();
                exited.Set();
            }
        }));
        Send(diagnostics);
        Send(diagnostics);
        var stop = Task.Run(() => diagnostics.StopAsync(CancellationToken.None));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            await stop.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            release.Set();
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(exited.Wait(TimeSpan.FromSeconds(5)));
        }
    }

    [Theory]
    [InlineData(Plane.Metrics)]
    [InlineData(Plane.Logs)]
    public async Task RetainedCapacityIncludesClaimedCallbackAndDisposeDoesNotReleaseIt(Plane plane)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var dispatcher = new SelfDiagnosticDispatcher(plane, _ => { Interlocked.Increment(ref calls); entered.Set(); release.Wait(); });
        var before = AgentSelfDiagnosticDispatchDiagnostics.Read(plane);
        try
        {
            Assert.True(dispatcher.TryWrite(Record()));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var admitted = await Task.WhenAll(Enumerable.Range(0, 2048).Select(_ => Task.Run(() => dispatcher.TryWrite(Record()))));
            Assert.Equal(63, admitted.Count(value => value));
            Assert.Equal(64, dispatcher.Retained);
            Assert.Equal(1, dispatcher.Active);
            Assert.Equal(1985, dispatcher.Dropped);
            Assert.Equal(1, calls);
            dispatcher.Close();
            Assert.Equal(1, dispatcher.Retained);
            Assert.Equal(1, dispatcher.Active);
            Assert.Equal(2048, dispatcher.Dropped);
            Assert.False(dispatcher.Completion.IsCompleted);
            Assert.False(dispatcher.TryWrite(Record()));
            dispatcher.Close();
            Assert.Equal(before.Retained + 1, AgentSelfDiagnosticDispatchDiagnostics.Read(plane).Retained);
        }
        finally { dispatcher.Close(); release.Set(); await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.Equal(1, dispatcher.Delivered);
        Assert.Equal(2049, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Retained + dispatcher.Active + dispatcher.Faulted);
        var after = AgentSelfDiagnosticDispatchDiagnostics.Read(plane);
        Assert.Equal(before.Retained, after.Retained);
        Assert.Equal(before.Active, after.Active);
        Assert.Equal(before.Delivered + 1, after.Delivered);
        Assert.Equal(before.Dropped + 2049, after.Dropped);
    }

    [Fact]
    public async Task FifoExactlyOnceAndThrowingCallbackCannotKillConsumerOrRetry()
    {
        var seen = new ConcurrentQueue<int>();
        var dispatcher = new SelfDiagnosticDispatcher(Plane.Logs, record =>
        {
            seen.Enqueue(record.EventId);
            if (record.EventId == 7) throw new InvalidOperationException("secret failure");
        });
        try
        {
            for (var i = 0; i < 64; i++) Assert.True(dispatcher.TryWrite(Record(i)));
            await Until(() => dispatcher.Retained == 0);
            Assert.Equal(Enumerable.Range(0, 64), seen);
            Assert.Equal(63, dispatcher.Delivered);
            Assert.Equal(1, dispatcher.Faulted);
            Assert.Equal(0, dispatcher.Dropped);
        }
        finally { dispatcher.Close(); await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task CloseRacingProducersMaintainsConservationAndNeverReopens()
    {
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var calls = 0;
            var dispatcher = new SelfDiagnosticDispatcher(Plane.Metrics, _ =>
            {
                if (Interlocked.Increment(ref calls) % 3 == 0) throw new InvalidOperationException();
            });
            try
            {
                var producers = Enumerable.Range(0, 256).Select(_ => Task.Run(() => dispatcher.TryWrite(Record()))).ToArray();
                var close = Task.Run(dispatcher.Close);
                await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(5));
                await close.WaitAsync(TimeSpan.FromSeconds(5));
                await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(256, dispatcher.Delivered + dispatcher.Faulted + dispatcher.Dropped);
                Assert.Equal(calls, dispatcher.Delivered + dispatcher.Faulted);
                Assert.Equal(0, dispatcher.Retained + dispatcher.Active);
                Assert.False(dispatcher.TryWrite(Record()));
            }
            finally { dispatcher.Close(); await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
        }
    }

    [Fact]
    public async Task CloseBeforeFirstWriteCannotLeaveAnIdleConsumerOrAcceptMoreWork()
    {
        var dispatcher = new SelfDiagnosticDispatcher(Plane.Logs, _ => throw new Xunit.Sdk.XunitException("must not run"));
        dispatcher.Close();
        await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(dispatcher.TryWrite(Record()));
        Assert.Equal(1, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Retained + dispatcher.Active + dispatcher.Delivered + dispatcher.Faulted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerNeverCarriesConstructorOrProducerActivityAndAsyncLocal(bool flowAlreadySuppressed)
    {
        var ambient = new AsyncLocal<string?> { Value = "constructor-secret" };
        using var activity = new Activity("request-secret").Start();
        var seen = new ConcurrentQueue<(string?, Activity?, Plane?)>();
        SelfDiagnosticDispatcher dispatcher;
        if (flowAlreadySuppressed)
        {
            using (ExecutionContext.SuppressFlow())
                dispatcher = new SelfDiagnosticDispatcher(Plane.Logs, _ => seen.Enqueue((ambient.Value, Activity.Current, SelfDiagnosticDispatcher.CurrentDelivery)));
        }
        else dispatcher = new SelfDiagnosticDispatcher(Plane.Logs, _ => seen.Enqueue((ambient.Value, Activity.Current, SelfDiagnosticDispatcher.CurrentDelivery)));
        try
        {
            ambient.Value = "producer-secret";
            Assert.True(dispatcher.TryWrite(Record()));
            await Until(() => dispatcher.Retained == 0);
            Assert.Equal((null, null, (Plane?)Plane.Logs), Assert.Single(seen));
            Assert.Equal("producer-secret", ambient.Value);
            Assert.Same(activity, Activity.Current);
            Assert.Null(SelfDiagnosticDispatcher.CurrentDelivery);
        }
        finally { dispatcher.Close(); await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); ambient.Value = null; }
    }

    [Theory]
    [InlineData(Plane.Metrics)]
    [InlineData(Plane.Logs)]
    public async Task RealSdkEventSourceCannotBeHeldByBlockedObserverAndOtherPlaneProgresses(Plane plane)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var metricCalls = 0;
        var logCalls = 0;
        void Observe(Plane observed)
        {
            if (observed == Plane.Metrics) Interlocked.Increment(ref metricCalls);
            else Interlocked.Increment(ref logCalls);
            if (observed == plane) { entered.Set(); release.Wait(); }
        }
        using var listener = Listen(() => Observe(Plane.Metrics));
        var diagnostics = Create(new CallbackLogger(() => Observe(Plane.Logs)));
        var producer = Task.Run(EmitSdkDrop);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            await producer.WaitAsync(TimeSpan.FromSeconds(1));
            await Until(() => metricCalls > 0 && logCalls > 0);
            await diagnostics.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
            diagnostics.Dispose();
            Assert.False(diagnostics.DispatchCompletion.IsCompleted);
            Assert.True(diagnostics.Retained >= 1);
        }
        finally
        {
            diagnostics.Dispose(); release.Set();
            await producer.WaitAsync(TimeSpan.FromSeconds(5));
            await diagnostics.DispatchCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(0, diagnostics.Retained);
    }

    [Theory]
    [InlineData(Plane.Metrics, false)]
    [InlineData(Plane.Logs, false)]
    [InlineData(Plane.Metrics, true)]
    [InlineData(Plane.Logs, true)]
    public async Task RealSdkRecursiveEventsFromObserverAreSuppressedWithoutSilencingOrdinaryProducers(Plane plane, bool asynchronous)
    {
        var calls = 0;
        var descendants = new ConcurrentQueue<Task>();
        void Observe(Plane observed)
        {
            if (observed != plane) return;
            // Safety fuse lets a broken implementation fail an assertion rather than overflow/hang the host.
            if (Interlocked.Increment(ref calls) > 4) return;
            if (asynchronous) descendants.Enqueue(Task.Run(EmitSdkDrop));
            else EmitSdkDrop();
        }
        var before = AgentSelfDiagnosticDispatchDiagnostics.Read(plane).RecursiveRejected;
        using var listener = Listen(() => Observe(Plane.Metrics));
        var diagnostics = Create(new CallbackLogger(() => Observe(Plane.Logs)));
        try
        {
            EmitSdkDrop();
            await Until(() => diagnostics.Retained == 0 && calls > 0);
            await Task.WhenAll(descendants).WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => diagnostics.Retained == 0);
            Assert.Equal(1, calls);
            Assert.Equal(before + 1, AgentSelfDiagnosticDispatchDiagnostics.Read(plane).RecursiveRejected);
            // Different known event bypasses the log rate-limit; ordinary producer is not globally muted.
            diagnostics.ProcessEvent(AgentOpenTelemetrySelfDiagnostics.SdkEventSourceName, 34, EventLevel.Error);
            await Until(() => diagnostics.Retained == 0 && calls == 2);
            await Task.WhenAll(descendants).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(before + 2, AgentSelfDiagnosticDispatchDiagnostics.Read(plane).RecursiveRejected);
        }
        finally { diagnostics.Dispose(); await diagnostics.DispatchCompletion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task StopRemainsListeningToRealProviderDisposalButDisposeClosesPermanently()
    {
        var calls = 0;
        using var listener = Listen(() => Interlocked.Increment(ref calls));
        var diagnostics = Create(new CallbackLogger(() => { }));
        try
        {
            await diagnostics.StopAsync(CancellationToken.None);
            using (var provider = Sdk.CreateTracerProviderBuilder()
                .AddProcessor(new SimpleActivityExportProcessor(new DisposeDiagnosticExporter())).Build()) { }
            await Until(() => diagnostics.Retained == 0 && calls == 1);
            diagnostics.Dispose();
            await diagnostics.DispatchCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            EmitSdkDrop();
            Send(diagnostics);
            await diagnostics.StartAsync(CancellationToken.None);
            Send(diagnostics);
            Assert.Equal(1, calls);
            Assert.Equal(0, diagnostics.Retained);
        }
        finally { diagnostics.Dispose(); await diagnostics.DispatchCompletion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task EventPayloadIsReducedBeforeDispatchAndNeverRetainedOrFormatted()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var samples = new ConcurrentQueue<long>();
        var logs = new ConcurrentQueue<(string Message, Exception? Error)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Name == AgentDiagnostics.OpenTelemetryDroppedItemMetricName) owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => { entered.Set(); release.Wait(); samples.Enqueue(value); });
        listener.Start();
        var logger = new CapturingLogger(logs);
        var diagnostics = Create(logger);
        try
        {
            object?[] payload = [new PoisonPayload(), new InvalidOperationException("credential-secret"), 11L];
            diagnostics.ProcessEvent(AgentOpenTelemetrySelfDiagnostics.SdkEventSourceName, 32, EventLevel.Warning, payload);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            payload[2] = 9999L;
            release.Set();
            await Until(() => diagnostics.Retained == 0);
            Assert.Equal(11, Assert.Single(samples));
            Assert.All(logs, entry => { Assert.DoesNotContain("secret", entry.Message); Assert.Null(entry.Error); });
            Assert.NotEmpty(logs);
            Assert.All(typeof(SelfDiagnosticRecord).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public), field =>
                Assert.Contains(field.FieldType, new[] { typeof(string), typeof(int), typeof(long), typeof(bool) }));
        }
        finally { release.Set(); diagnostics.Dispose(); await diagnostics.DispatchCompletion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task DroppedPayloadAcceptsOnlyPositiveIntegralCountsAndUnknownEventsRemainIgnored()
    {
        var samples = new ConcurrentQueue<long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Name == AgentDiagnostics.OpenTelemetryDroppedItemMetricName) owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => samples.Enqueue(value));
        listener.Start();
        var diagnostics = Create(new CallbackLogger(() => { }));
        try
        {
            object?[] values = [1L, 2, (uint)3, (ulong)4, long.MaxValue, 0, -1L, ulong.MaxValue, "7", 8.0, null];
            foreach (var value in values)
                diagnostics.ProcessEvent(AgentOpenTelemetrySelfDiagnostics.SdkEventSourceName, 32, EventLevel.Warning, ["secret", "secret", value]);
            diagnostics.ProcessEvent(AgentOpenTelemetrySelfDiagnostics.SdkEventSourceName, 32, EventLevel.Warning, []);
            diagnostics.ProcessEvent("untrusted-source", 32, EventLevel.Warning, [null, null, 23]);
            diagnostics.ProcessEvent(AgentOpenTelemetrySelfDiagnostics.SdkEventSourceName, 999, EventLevel.Warning, [null, null, 23]);
            await Until(() => diagnostics.Retained == 0);
            Assert.Equal(new long[] { 1, 2, 3, 4, long.MaxValue }, samples);
        }
        finally { diagnostics.Dispose(); await diagnostics.DispatchCompletion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData(Plane.Metrics)]
    [InlineData(Plane.Logs)]
    public async Task RealObserverFaultIsCountedWithoutExceptionDisclosureOrRetries(Plane plane)
    {
        var calls = 0;
        void Observe(Plane observed)
        {
            if (observed == plane) { Interlocked.Increment(ref calls); throw new InvalidOperationException("credential-secret"); }
        }
        var before = AgentSelfDiagnosticDispatchDiagnostics.Read(plane);
        using var listener = Listen(() => Observe(Plane.Metrics));
        var diagnostics = Create(new CallbackLogger(() => Observe(Plane.Logs)));
        try
        {
            Send(diagnostics);
            await Until(() => diagnostics.Retained == 0);
            diagnostics.ProcessEvent(AgentOpenTelemetrySelfDiagnostics.SdkEventSourceName, 34, EventLevel.Error);
            await Until(() => diagnostics.Retained == 0);
            Assert.Equal(2, calls);
            Assert.Equal(before.Faulted + 2, AgentSelfDiagnosticDispatchDiagnostics.Read(plane).Faulted);
            Assert.Equal(before.Delivered, AgentSelfDiagnosticDispatchDiagnostics.Read(plane).Delivered);
        }
        finally { diagnostics.Dispose(); await diagnostics.DispatchCompletion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData(MetricReaderTemporalityPreference.Cumulative)]
    [InlineData(MetricReaderTemporalityPreference.Delta)]
    public async Task RealSdkExportsFixedPlaneGaugesAndMonotonicLossCounters(MetricReaderTemporalityPreference temporality)
    {
        const string prefix = "coding_agent.opentelemetry.self_diagnostics.dispatch.";
        var exporter = new SnapshotExporter();
        using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, 5000) { TemporalityPreference = temporality };
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(AgentDiagnostics.SourceName)
            .AddView(instrument => instrument.Name.StartsWith(prefix, StringComparison.Ordinal) ? new MetricStreamConfiguration() : MetricStreamConfiguration.Drop)
            .AddReader(reader).Build();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var before = AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Logs);
        var dispatcher = new SelfDiagnosticDispatcher(Plane.Logs, _ => { entered.Set(); release.Wait(); throw new InvalidOperationException(); });
        try
        {
            Flush(); // establish delta baseline
            Assert.True(dispatcher.TryWrite(Record()));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            for (var i = 0; i < 63; i++) Assert.True(dispatcher.TryWrite(Record()));
            Assert.False(dispatcher.TryWrite(Record()));
            AgentSelfDiagnosticDispatchDiagnostics.RejectRecursion(Plane.Logs);
            Flush();
            AssertPoint("retained", before.Retained + 64);
            AssertPoint("active", before.Active + 1);
            AssertPoint("dropped", temporality == MetricReaderTemporalityPreference.Delta ? 1 : before.Dropped + 1);
            AssertPoint("recursive_rejected", temporality == MetricReaderTemporalityPreference.Delta ? 1 : before.RecursiveRejected + 1);
            dispatcher.Close();
            release.Set();
            await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Flush();
            AssertPoint("retained", before.Retained);
            AssertPoint("active", before.Active);
            AssertPoint("dropped", temporality == MetricReaderTemporalityPreference.Delta ? 63 : before.Dropped + 64);
            AssertPoint("faulted", temporality == MetricReaderTemporalityPreference.Delta ? 1 : before.Faulted + 1);
            AssertPoint("delivered", temporality == MetricReaderTemporalityPreference.Delta ? 0 : before.Delivered);
        }
        finally { dispatcher.Close(); release.Set(); await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
        void Flush()
        {
            exporter.Values.Clear();
            Assert.True(provider.ForceFlush(5000));
            Assert.Equal(12, exporter.Values.Count);
            Assert.All(exporter.Values, point =>
            {
                Assert.Equal("{record}", point.Unit);
                var tag = Assert.Single(point.Tags);
                Assert.Equal("plane", tag.Key);
                Assert.Contains(tag.Value, new[] { "metrics", "logs" });
                Assert.Equal(point.Name.EndsWith(".retained", StringComparison.Ordinal) || point.Name.EndsWith(".active", StringComparison.Ordinal) ? MetricType.LongGauge : MetricType.LongSum, point.Type);
            });
        }
        void AssertPoint(string suffix, long expected) => Assert.Equal(expected, Assert.Single(exporter.Values,
            value => value.Name == prefix + suffix && Equals(value.Tags[0].Value, "logs")).Value);
    }

    [Theory]
    [InlineData("_delivered")]
    [InlineData("_dropped")]
    [InlineData("_faulted")]
    public async Task LocalCountersSaturateRatherThanWrap(string fieldName)
    {
        var dispatcher = new SelfDiagnosticDispatcher(Plane.Logs, _ => { if (fieldName == "_faulted") throw new InvalidOperationException(); });
        typeof(SelfDiagnosticDispatcher).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dispatcher, long.MaxValue - 1);
        try
        {
            if (fieldName == "_dropped") dispatcher.Close();
            for (var i = 0; i < 3; i++) { dispatcher.TryWrite(Record()); await Until(() => dispatcher.Retained == 0); }
            Assert.Equal(long.MaxValue, (long)typeof(SelfDiagnosticDispatcher).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dispatcher)!);
        }
        finally { dispatcher.Close(); await dispatcher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData("Delivered")]
    [InlineData("Dropped")]
    [InlineData("Faulted")]
    [InlineData("RecursiveRejected")]
    public void ProcessCountersSaturateRatherThanWrap(string fieldName)
    {
        // Exercise a fresh primitive state, not the shared live process totals.
        var stateType = typeof(AgentSelfDiagnosticDispatchDiagnostics).GetNestedType("State", BindingFlags.NonPublic)!;
        var isolated = Activator.CreateInstance(stateType, nonPublic: true)!;
        var field = stateType.GetField(fieldName)!;
        field.SetValue(isolated, long.MaxValue - 1);
        var increment = typeof(AgentSelfDiagnosticDispatchDiagnostics).GetMethod("IncrementSaturating", BindingFlags.Static | BindingFlags.NonPublic)!;
        object?[] argument = [field.GetValue(isolated)];
        for (var i = 0; i < 3; i++) increment.Invoke(null, argument);
        Assert.Equal(long.MaxValue, argument[0]);
    }

    [Fact]
    public async Task MultipleListenerInstancesHaveIndependentCapacityButProcessAggregatedRetention()
    {
        using var entered = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        var before = AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Logs);
        var dispatchers = Enumerable.Range(0, 2).Select(_ => new SelfDiagnosticDispatcher(Plane.Logs, _ => { entered.Signal(); release.Wait(); })).ToArray();
        try
        {
            foreach (var dispatcher in dispatchers) Assert.True(dispatcher.TryWrite(Record()));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            foreach (var dispatcher in dispatchers)
            {
                for (var i = 0; i < 63; i++) Assert.True(dispatcher.TryWrite(Record()));
                Assert.False(dispatcher.TryWrite(Record()));
                Assert.Equal(64, dispatcher.Retained);
            }
            var during = AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Logs);
            Assert.Equal(before.Retained + 128, during.Retained);
            Assert.Equal(before.Active + 2, during.Active);
            foreach (var dispatcher in dispatchers) dispatcher.Close();
            Assert.Equal(before.Retained + 2, AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Logs).Retained);
        }
        finally
        {
            foreach (var dispatcher in dispatchers) dispatcher.Close();
            release.Set();
            await Task.WhenAll(dispatchers.Select(value => value.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(before.Retained, AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Logs).Retained);
    }

    private static SelfDiagnosticRecord Record(int id = 32) => new("sdk", id, "batch_queue_full_drop", "warning", false, 7);
    private static async Task Until(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }

    private static MeterListener Listen(Action callback)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Name == AgentDiagnostics.OpenTelemetrySelfDiagnosticEventMetricName) owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => callback());
        listener.Start();
        return listener;
    }

    private static void EmitSdkDrop()
    {
        var type = typeof(Sdk).Assembly.GetType("OpenTelemetry.Internal.OpenTelemetrySdkEventSource", throwOnError: true)!;
        var instance = type.GetField("Log", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null);
        type.GetMethod("ExistsDroppedExportProcessorItems", BindingFlags.Public | BindingFlags.Instance)!.Invoke(instance, ["processor-secret", "exporter-secret", 7L]);
    }

    private sealed class DisposeDiagnosticExporter : BaseExporter<Activity>
    {
        public override ExportResult Export(in Batch<Activity> batch) => ExportResult.Success;
        protected override void Dispose(bool disposing) { if (disposing) EmitSdkDrop(); base.Dispose(disposing); }
    }

    private sealed class PoisonPayload
    {
        public override string ToString() => throw new InvalidOperationException("must not format secret payload");
    }

    private sealed class CapturingLogger(ConcurrentQueue<(string, Exception?)> entries) : ILogger<AgentOpenTelemetrySelfDiagnostics>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => entries.Enqueue((formatter(state, exception), exception));
    }

    private sealed record Point(string Name, string? Unit, MetricType Type, long Value, KeyValuePair<string, object?>[] Tags);
    private sealed class SnapshotExporter : BaseExporter<Metric>
    {
        internal List<Point> Values { get; } = [];
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags) tags.Add(tag);
                    Values.Add(new(metric.Name, metric.Unit, metric.MetricType,
                        metric.MetricType == MetricType.LongGauge ? point.GetGaugeLastValueLong() : point.GetSumLong(), tags.ToArray()));
                }
            return ExportResult.Success;
        }
    }

    private static AgentOpenTelemetrySelfDiagnostics Create(ILogger<AgentOpenTelemetrySelfDiagnostics> logger) =>
        new(logger, Options.Create(new AgentObservabilityOptions { SelfDiagnosticsLogIntervalSeconds = 3600 }), TimeProvider.System);

    private static void Send(AgentOpenTelemetrySelfDiagnostics diagnostics) =>
        diagnostics.ProcessEvent(AgentOpenTelemetrySelfDiagnostics.SdkEventSourceName, 32, EventLevel.Warning, ["processor-secret", "exporter-secret", 7L]);

    private sealed class CallbackLogger(Action callback) : ILogger<AgentOpenTelemetrySelfDiagnostics>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => callback();
    }
}
