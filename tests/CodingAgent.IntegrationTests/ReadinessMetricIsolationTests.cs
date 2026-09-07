using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class ReadinessMetricIsolationTests
{
    [Fact]
    public async Task BlockedRejectionListener_CannotDelayFailClosedResponse()
    {
        var runner = new ControlledRunner();
        var deadline = Signal();
        using var coordinator = Create(runner, _ => deadline.Task);
        using var observer = new BlockingObserver(coordinator.TelemetryMeter,
            AgentReadinessCoordinator.RejectedWaiterMetricName);
        Task<HealthReport>? first = null;
        Task<HealthReport>? rejected = null;
        try
        {
            first = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            rejected = Task.Run(() => coordinator.CheckAsync());
            await observer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var report = await rejected.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HealthStatus.Unhealthy, report.Status);
            Assert.Equal(AgentReadinessCoordinator.WaiterCapacityDescription,
                report.Entries["readiness-coordinator"].Description);
            Assert.Equal(1, coordinator.ActiveWaiterCount);
            Assert.Equal(1, runner.Calls);
        }
        finally
        {
            observer.Release.Set();
            runner.Finish.TrySetResult(Healthy());
            if (rejected is not null) await rejected.WaitAsync(TimeSpan.FromSeconds(10));
            if (first is not null) await first.WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => !coordinator.ExecutionInFlight);
        }
    }

    [Theory]
    [InlineData(AgentReadinessCoordinator.ExecutionMetricName)]
    [InlineData(AgentReadinessCoordinator.DurationMetricName)]
    public async Task BlockedCompletionListener_CannotRetainSettledPhysicalOrCancellation(string metric)
    {
        var runner = new ControlledRunner();
        var deadline = Signal();
        using var coordinator = Create(runner, _ => deadline.Task);
        using var observer = new BlockingObserver(coordinator.TelemetryMeter, metric);
        Task<HealthReport>? request = null;
        try
        {
            request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            deadline.TrySetResult();
            Assert.Equal(HealthStatus.Unhealthy, (await request.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            await observer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await runner.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            runner.Finish.TrySetResult(Healthy());
            await Until(() => !coordinator.ExecutionInFlight);
            Assert.Throws<ObjectDisposedException>(() => runner.Token.WaitHandle);
            Assert.False(observer.Release.IsSet);
        }
        finally
        {
            observer.Release.Set();
            runner.Finish.TrySetResult(Healthy());
            if (request is not null) await request.WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => !coordinator.ExecutionInFlight);
        }
    }

    [Theory]
    [InlineData(AgentReadinessCoordinator.ExecutionMetricName)]
    [InlineData(AgentReadinessCoordinator.DurationMetricName)]
    public async Task BlockedStoppingListener_CannotDelayHostStopOrCancellation(string metric)
    {
        var runner = new ControlledRunner();
        using var stopping = new CancellationTokenSource();
        using var coordinator = Create(runner, _ => Signal().Task, stopping.Token);
        using var observer = new BlockingObserver(coordinator.TelemetryMeter, metric);
        Task<HealthReport>? request = null;
        Task? stop = null;
        try
        {
            request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop = Task.Run(stopping.Cancel);
            await observer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            await runner.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HealthStatus.Unhealthy, (await request.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            var again = await coordinator.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AgentReadinessCoordinator.ApplicationStoppingDescription,
                again.Entries["readiness-coordinator"].Description);
            Assert.Equal(1, runner.Calls);
        }
        finally
        {
            observer.Release.Set();
            runner.Finish.TrySetResult(Healthy());
            if (stop is not null) await stop.WaitAsync(TimeSpan.FromSeconds(10));
            if (request is not null) await request.WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => !coordinator.ExecutionInFlight);
        }
    }


    [Fact]
    public async Task CapacityIncludesBlockedCallback_ConcurrentFloodAndCloseConserveSamples()
    {
        using var release = new ManualResetEventSlim();
        var entered = Signal();
        var calls = 0;
        var publisher = new ReadinessMetricPublisher(_ => { Interlocked.Increment(ref calls); entered.TrySetResult(); release.Wait(); });
        try
        {
            Assert.True(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var results = await Task.WhenAll(Enumerable.Range(0, 2048).Select(_ => Task.Run(() =>
                publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration))))).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(63, results.Count(x => x));
            Assert.Equal(64, publisher.Pending);
            Assert.Equal(1, publisher.Active);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal(1985, publisher.Dropped);
            publisher.Close();
            Assert.False(publisher.Completion.IsCompleted);
            Assert.Equal(64, publisher.Pending);
            Assert.Equal(1, publisher.Active);
            Assert.False(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration)));
        }
        finally { publisher.Close(); release.Set(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(10)); }
        Assert.Equal(1, calls);
        Assert.Equal(1, publisher.Published);
        Assert.Equal(2049, publisher.Dropped);
        Assert.Equal(0, publisher.Faulted);
        Assert.Equal(0, publisher.Pending);
        Assert.Equal(0, publisher.Active);
    }

    [Fact]
    public async Task NormalPublication_IsFifoAndExactlyOnce()
    {
        var seen = new ConcurrentQueue<double>();
        var publisher = new ReadinessMetricPublisher(value => seen.Enqueue(value.Duration));
        try
        {
            for (var i = 0; i < 64; i++) Assert.True(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration, Duration: i)));
            await Until(() => publisher.Pending == 0);
            Assert.Equal(Enumerable.Range(0, 64).Select(i => (double)i), seen);
            Assert.Equal(64, publisher.Published);
            Assert.Equal(0, publisher.Faulted + publisher.Dropped);
        }
        finally { publisher.Close(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task ThrowingCallback_IsNotRetried_AndDoesNotKillConsumer()
    {
        var seen = new ConcurrentQueue<double>();
        var publisher = new ReadinessMetricPublisher(value => { seen.Enqueue(value.Duration); if (value.Duration == 1) throw new InvalidOperationException("listener fault"); });
        try
        {
            Assert.True(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration, Duration: 1)));
            Assert.True(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration, Duration: 2)));
            await Until(() => publisher.Pending == 0);
            Assert.Equal(new double[] { 1, 2 }, seen);
            Assert.Equal(1, publisher.Published);
            Assert.Equal(1, publisher.Faulted);
            Assert.Equal(0, publisher.Dropped);
        }
        finally { publisher.Close(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task ReentrantCallback_CannotExceedCapacityOrCreateAnotherWorker()
    {
        var nested = new ConcurrentQueue<bool>();
        ReadinessMetricPublisher? publisher = null;
        publisher = new ReadinessMetricPublisher(_ => nested.Enqueue(publisher!.TryPublish(new(ReadinessMetricPublisher.Kind.Duration))), 1);
        try
        {
            Assert.True(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration)));
            await Until(() => publisher.Pending == 0);
            Assert.Equal(new[] { false }, nested);
            Assert.Equal(1, publisher.Published);
            Assert.Equal(1, publisher.Dropped);
        }
        finally { publisher.Close(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerDoesNotCaptureConstructorOrProducerExecutionContext(bool alreadySuppressed)
    {
        var ambient = new AsyncLocal<string?>();
        var seen = new ConcurrentQueue<string?>();
        ambient.Value = "constructor-secret";
        ReadinessMetricPublisher publisher;
        if (alreadySuppressed)
        {
            using var suppressed = ExecutionContext.SuppressFlow();
            publisher = new ReadinessMetricPublisher(_ => seen.Enqueue(ambient.Value));
        }
        else publisher = new ReadinessMetricPublisher(_ => seen.Enqueue(ambient.Value));
        try
        {
            ambient.Value = "producer-secret";
            Assert.True(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration)));
            await Until(() => publisher.Pending == 0);
            Assert.Null(Assert.Single(seen));
            Assert.Equal("producer-secret", ambient.Value);
            Assert.False(ExecutionContext.IsFlowSuppressed());
        }
        finally { ambient.Value = null; publisher.Close(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task CloseRacingProducers_PreservesAccountingAndCannotReopen()
    {
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var calls = 0;
            var publisher = new ReadinessMetricPublisher(_ => { if (Interlocked.Increment(ref calls) % 3 == 0) throw new InvalidOperationException(); });
            try
            {
                var tasks = Enumerable.Range(0, 256).Select(_ => Task.Run(() => publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration)))).ToList();
                var close = Task.Run(publisher.Close);
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
                await close.WaitAsync(TimeSpan.FromSeconds(5));
                await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(256, publisher.Published + publisher.Faulted + publisher.Dropped);
                Assert.Equal(calls, publisher.Published + publisher.Faulted);
                Assert.Equal(0, publisher.Pending);
                Assert.Equal(0, publisher.Active);
                Assert.False(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration)));
                Assert.Equal(257, publisher.Published + publisher.Faulted + publisher.Dropped);
            }
            finally { publisher.Close(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
        }
    }

    [Fact]
    public async Task ClosedBeforeAdmission_RejectsWithoutInvokingCallback()
    {
        var calls = 0;
        var publisher = new ReadinessMetricPublisher(_ => Interlocked.Increment(ref calls));
        publisher.Close();
        Assert.False(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration)));
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, calls);
        Assert.Equal(1, publisher.Dropped);
        Assert.Equal(0, publisher.Pending);
    }

    [Theory]
    [InlineData(-1, null, 0)]
    [InlineData(0, "tenant-secret", 0)]
    [InlineData(0, null, 0)]
    [InlineData(0, "healthy", 1)]
    [InlineData(1, "healthy", 0)]
    [InlineData(1, null, double.NaN)]
    [InlineData(1, null, double.PositiveInfinity)]
    [InlineData(1, null, double.NegativeInfinity)]
    [InlineData(1, null, -1)]
    [InlineData(2, "secret", 0)]
    [InlineData(2, null, 1)]
    public async Task InvalidPayload_IsDroppedWithoutRetainingOrPublishing(int kind, string? outcome, double duration)
    {
        var calls = 0;
        var publisher = new ReadinessMetricPublisher(_ => Interlocked.Increment(ref calls));
        try
        {
            Assert.False(publisher.TryPublish(new((ReadinessMetricPublisher.Kind)kind, outcome, duration)));
            Assert.Equal(1, publisher.Dropped);
            Assert.Equal(0, publisher.Pending);
            Assert.Equal(0, calls);
        }
        finally { publisher.Close(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData("_published")]
    [InlineData("_dropped")]
    [InlineData("_faulted")]
    public async Task AccountingSaturatesWithoutWrappingNegative(string field)
    {
        var publisher = new ReadinessMetricPublisher(_ => { if (field == "_faulted") throw new InvalidOperationException(); });
        var counter = typeof(ReadinessMetricPublisher).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!;
        counter.SetValue(publisher, long.MaxValue - 1);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var admitted = publisher.TryPublish(new(field == "_dropped" ? (ReadinessMetricPublisher.Kind)(-1) : ReadinessMetricPublisher.Kind.Duration));
                Assert.Equal(field != "_dropped", admitted);
                await Until(() => publisher.Pending == 0);
            }
            Assert.Equal(long.MaxValue, (long)counter.GetValue(publisher)!);
        }
        finally { publisher.Close(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public void InvalidCapacity_IsRejected(int capacity) => Assert.Throws<ArgumentOutOfRangeException>(() => new ReadinessMetricPublisher(_ => { }, capacity));

    [Fact]
    public async Task RealCoordinator_RejectionFloodKeepsOneFlightAndBoundedDiagnostics()
    {
        var runner = new ControlledRunner();
        using var coordinator = Create(runner, _ => Signal().Task);
        var publisher = Publisher(coordinator);
        using var observer = new BlockingObserver(coordinator.TelemetryMeter, AgentReadinessCoordinator.RejectedWaiterMetricName);
        var first = coordinator.CheckAsync();
        try
        {
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HealthStatus.Unhealthy, (await coordinator.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5))).Status);
            await observer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var reports = await Task.WhenAll(Enumerable.Range(0, 512).Select(_ => Task.Run(() => coordinator.CheckAsync()))).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(reports, report =>
            {
                Assert.Equal(HealthStatus.Unhealthy, report.Status);
                Assert.Equal(AgentReadinessCoordinator.WaiterCapacityDescription, report.Entries["readiness-coordinator"].Description);
            });
            Assert.Equal(1, runner.Calls);
            Assert.Equal(1, coordinator.ActiveWaiterCount);
            Assert.Equal(64, publisher.Pending);
            Assert.Equal(1, publisher.Active);
            Assert.Equal(449, publisher.Dropped);
            await Task.Run(coordinator.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(observer.Release.IsSet);
            Assert.False(publisher.Completion.IsCompleted);
            Assert.Equal(64, publisher.Pending);
        }
        finally
        {
            coordinator.Dispose(); observer.Release.Set(); runner.Finish.TrySetResult(Healthy());
            await first.WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => !coordinator.ExecutionInFlight);
            await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(0, publisher.Pending);
        Assert.Equal(0, publisher.Active);
    }

    [Theory]
    [InlineData(MetricReaderTemporalityPreference.Cumulative)]
    [InlineData(MetricReaderTemporalityPreference.Delta)]
    public async Task HealthMetrics_SdkReadsBlockedDropAndFaultWithoutInvokingListener(MetricReaderTemporalityPreference temporality)
    {
        using var release = new ManualResetEventSlim();
        var entered = Signal();
        using var meter = new Meter("readiness-isolation-sdk-" + Guid.NewGuid());
        var publisher = new ReadinessMetricPublisher(_ => { entered.TrySetResult(); release.Wait(); throw new InvalidOperationException(); }, 1);
        publisher.RegisterMetrics(meter);
        var exporter = new SnapshotExporter();
        using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, 5000) { TemporalityPreference = temporality };
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(meter.Name)
            .AddView(i => ReferenceEquals(i.Meter, meter) ? new MetricStreamConfiguration() : MetricStreamConfiguration.Drop).AddReader(reader).Build();
        try
        {
            Flush(0, 0, 0, 0);
            Assert.True(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(publisher.TryPublish(new(ReadinessMetricPublisher.Kind.Duration)));
            Flush(1, 1, 1, 0);
            Flush(1, 1, temporality == MetricReaderTemporalityPreference.Delta ? 0 : 1, 0);
            release.Set();
            await Until(() => publisher.Pending == 0);
            Flush(0, 0, temporality == MetricReaderTemporalityPreference.Delta ? 0 : 1, 1);
            Flush(0, 0, temporality == MetricReaderTemporalityPreference.Delta ? 0 : 1, temporality == MetricReaderTemporalityPreference.Delta ? 0 : 1);
        }
        finally { publisher.Close(); release.Set(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
        void Flush(long pending, long active, long dropped, long faulted)
        {
            exporter.Values.Clear(); Assert.True(provider.ForceFlush(5000));
            var points = exporter.Values.ToDictionary(x => x.Name);
            Assert.Equal(5, points.Count);
            Assert.Equal(pending, points[ReadinessMetricPublisher.PendingMetricName].Value);
            Assert.Equal(active, points[ReadinessMetricPublisher.ActiveMetricName].Value);
            Assert.Equal(0, points[ReadinessMetricPublisher.PublishedMetricName].Value);
            Assert.Equal(dropped, points[ReadinessMetricPublisher.DroppedMetricName].Value);
            Assert.Equal(faulted, points[ReadinessMetricPublisher.FaultedMetricName].Value);
            Assert.All(points.Values, point =>
            {
                Assert.Empty(point.Tags); Assert.Equal("{sample}", point.Unit);
                Assert.Equal(point.Name is ReadinessMetricPublisher.PendingMetricName or ReadinessMetricPublisher.ActiveMetricName ? MetricType.LongGauge : MetricType.LongSum, point.Type);
            });
        }
    }

    [Theory]
    [InlineData(MetricReaderTemporalityPreference.Cumulative)]
    [InlineData(MetricReaderTemporalityPreference.Delta)]
    public async Task OriginalMetrics_SdkRetainsCounterHistogramUnitsAndOutcome(MetricReaderTemporalityPreference temporality)
    {
        var runner = new ControlledRunner();
        using var coordinator = Create(runner, _ => Signal().Task);
        var publisher = Publisher(coordinator);
        var exporter = new SnapshotExporter();
        using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, 5000) { TemporalityPreference = temporality };
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(AgentReadinessCoordinator.MeterName)
            .AddView(i => ReferenceEquals(i.Meter, coordinator.TelemetryMeter) && i.Name is AgentReadinessCoordinator.ExecutionMetricName or AgentReadinessCoordinator.DurationMetricName or AgentReadinessCoordinator.RejectedWaiterMetricName or ReadinessMetricPublisher.PublishedMetricName
                ? new MetricStreamConfiguration() : MetricStreamConfiguration.Drop).AddReader(reader).Build();
        var first = coordinator.CheckAsync();
        try
        {
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HealthStatus.Unhealthy, (await coordinator.CheckAsync()).Status);
            runner.Finish.TrySetResult(Healthy());
            Assert.Equal(HealthStatus.Healthy, (await first.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            await Until(() => !coordinator.ExecutionInFlight && publisher.Pending == 0 && publisher.Published == 3);
            exporter.Values.Clear(); Assert.True(provider.ForceFlush(5000));
            var points = exporter.Values.ToDictionary(x => x.Name);
            Assert.Equal(4, points.Count);
            var execution = points[AgentReadinessCoordinator.ExecutionMetricName];
            Assert.Equal(MetricType.LongSum, execution.Type); Assert.Equal("{execution}", execution.Unit); Assert.Equal(1, execution.Value);
            var tag = Assert.Single(execution.Tags); Assert.Equal("outcome", tag.Key); Assert.Equal("healthy", tag.Value);
            var duration = points[AgentReadinessCoordinator.DurationMetricName];
            Assert.Equal(MetricType.Histogram, duration.Type); Assert.Equal("ms", duration.Unit); Assert.Empty(duration.Tags); Assert.Equal(1, duration.Value);
            Assert.True(double.IsFinite(duration.Sum)); Assert.True(duration.Sum >= 0);
            var rejection = points[AgentReadinessCoordinator.RejectedWaiterMetricName];
            Assert.Equal(MetricType.LongSum, rejection.Type); Assert.Equal("{request}", rejection.Unit); Assert.Empty(rejection.Tags); Assert.Equal(1, rejection.Value);
            Assert.Equal(3, points[ReadinessMetricPublisher.PublishedMetricName].Value);
            exporter.Values.Clear(); Assert.True(provider.ForceFlush(5000));
            points = exporter.Values.ToDictionary(x => x.Name);
            var multiplier = temporality == MetricReaderTemporalityPreference.Delta ? 0 : 1;
            Assert.Equal(3 * multiplier, points[ReadinessMetricPublisher.PublishedMetricName].Value);
            foreach (var name in new[] { AgentReadinessCoordinator.ExecutionMetricName, AgentReadinessCoordinator.DurationMetricName, AgentReadinessCoordinator.RejectedWaiterMetricName })
                Assert.Equal(multiplier, points.TryGetValue(name, out var value) ? value.Value : 0);
        }
        finally { runner.Finish.TrySetResult(Healthy()); await first.WaitAsync(TimeSpan.FromSeconds(10)); coordinator.Dispose(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    private static ReadinessMetricPublisher Publisher(AgentReadinessCoordinator coordinator) =>
        (ReadinessMetricPublisher)typeof(AgentReadinessCoordinator).GetField("_metricPublisher", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(coordinator)!;
    private sealed record ExportedPoint(string Name, MetricType Type, string? Unit, long Value, double Sum, KeyValuePair<string, object?>[] Tags);
    private sealed class SnapshotExporter : BaseExporter<Metric>
    {
        public ConcurrentQueue<ExportedPoint> Values { get; } = new();
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags) tags.Add(tag);
                    var value = metric.MetricType == MetricType.LongGauge ? point.GetGaugeLastValueLong() : metric.MetricType == MetricType.Histogram ? point.GetHistogramCount() : point.GetSumLong();
                    Values.Enqueue(new(metric.Name, metric.MetricType, metric.Unit, value, metric.MetricType == MetricType.Histogram ? point.GetHistogramSum() : 0, tags.ToArray()));
                }
            return ExportResult.Success;
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static HealthReport Healthy() => new(new Dictionary<string, HealthReportEntry>(), HealthStatus.Healthy, TimeSpan.Zero);
    private static AgentReadinessCoordinator Create(IAgentReadinessCheckRunner runner,
        Func<TimeSpan, Task> delay, CancellationToken stopping = default) => new(runner,
        new AgentReadinessOptions { HardDeadlineSeconds = AgentReadinessOptions.ProductionHardDeadlineSeconds, MaximumConcurrentWaiters = 1 },
        TimeProvider.System, NullLogger<AgentReadinessCoordinator>.Instance, delay, stopping);
    private static async Task Until(Func<bool> predicate)
    {
        var clock = Stopwatch.StartNew();
        while (!predicate())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Readiness metric isolation boundary did not settle.");
            await Task.Delay(1);
        }
    }

    private sealed class ControlledRunner : IAgentReadinessCheckRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Started { get; } = Signal();
        public TaskCompletionSource Cancelled { get; } = Signal();
        public TaskCompletionSource<HealthReport> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }
        public Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Token = cancellationToken;
            cancellationToken.Register(() => Cancelled.TrySetResult());
            Started.TrySetResult();
            return Finish.Task;
        }
    }

    private sealed class BlockingObserver : IDisposable
    {
        private readonly MeterListener _listener = new();
        public ManualResetEventSlim Release { get; } = new();
        public TaskCompletionSource Entered { get; } = Signal();
        public BlockingObserver(Meter meter, string name)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, meter) && instrument.Name == name)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, _, _, _) => Block());
            _listener.SetMeasurementEventCallback<double>((_, _, _, _) => Block());
            _listener.Start();
        }
        private void Block() { Entered.TrySetResult(); Release.Wait(); }
        public void Dispose() { Release.Set(); _listener.Dispose(); }
    }
}
