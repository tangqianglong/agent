using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Application.Observability;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

[Collection(JobEventStreamMetricsCollection.Name)]
public sealed class CommandReconciliationMetricExportTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task UnavailableObservation_SdkPreservesCounterAndHistogramWithoutDuplicateFlush(int observations)
    {
        var exporter = new ReconciliationMetricExporter();
        using var reader = new PeriodicExportingMetricReader(
            exporter, exportIntervalMilliseconds: int.MaxValue, exportTimeoutMilliseconds: 5_000)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
        };
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(AgentDiagnostics.SourceName)
            .AddReader(reader)
            .Build();
        var expectedSum = 0d;
        for (var i = 1; i <= observations; i++)
        {
            var duration = i * 12.5;
            Assert.True(AgentDiagnostics.TryRecordCommandReconciliation("unavailable", duration));
            expectedSum += duration;
            await AwaitPublicationAsync();
            AssertExport(i, expectedSum);
        }
        AssertExport(observations, expectedSum);
        AssertExport(observations, expectedSum);

        void AssertExport(long count, double sum)
        {
            Assert.True(provider.ForceFlush(5_000));
            Assert.Equal(2, exporter.Snapshots.Count);
            var snapshots = new Dictionary<string, ReconciliationExportSnapshot>();
            while (exporter.Snapshots.TryDequeue(out var snapshot))
                Assert.True(snapshots.TryAdd(snapshot.Name, snapshot));
            Assert.Empty(exporter.Snapshots);
            var attempts = snapshots[AgentDiagnostics.CommandReconciliationAttemptMetricName];
            var durations = snapshots[AgentDiagnostics.CommandReconciliationDurationMetricName];
            Assert.Equal(MetricType.LongSum, attempts.Type);
            Assert.Equal(MetricType.Histogram, durations.Type);
            Assert.Equal("{attempt}", attempts.Unit);
            Assert.Equal("ms", durations.Unit);
            foreach (var snapshot in snapshots.Values)
            {
                Assert.Equal(AggregationTemporality.Cumulative, snapshot.Temporality);
                Assert.Equal("CodingAgent", snapshot.MeterName);
                Assert.Equal("1.0.0", snapshot.MeterVersion);
                var point = Assert.Single(snapshot.Points);
                var tag = Assert.Single(point.Tags);
                Assert.Equal("outcome", tag.Key);
                Assert.Equal("unavailable", Assert.IsType<string>(tag.Value));
                Assert.Equal(count, point.Count);
            }
            Assert.Equal(sum, Assert.Single(durations.Points).Sum);
        }
    }

    [Theory]
    [InlineData(AgentDiagnostics.CommandReconciliationAttemptMetricName)]
    [InlineData(AgentDiagnostics.CommandReconciliationDurationMetricName)]
    public async Task PublicationHealth_SdkExportsBoundedPendingAndRejectedDuringBlockedMeasurement(string metricName)
    {
        await AwaitPublicationAsync();
        var exporter = new PublicationHealthExporter();
        using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, 5_000)
        { TemporalityPreference = MetricReaderTemporalityPreference.Cumulative };
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(AgentDiagnostics.SourceName).AddReader(reader).Build();
        var baseline = ReadHealth(provider, exporter, 0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var hostile = new MeterListener();
        hostile.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == metricName)
                listener.EnableMeasurementEvents(instrument);
        };
        void Block() { entered.TrySetResult(); release.Wait(); }
        hostile.SetMeasurementEventCallback<long>((_, _, _, _) => Block());
        hostile.SetMeasurementEventCallback<double>((_, _, _, _) => Block());
        hostile.Start();
        try
        {
            Assert.True(AgentDiagnostics.TryRecordCommandReconciliation("completed", 1));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 63; i++) Assert.True(AgentDiagnostics.TryRecordCommandReconciliation("running", i));
            Assert.False(AgentDiagnostics.TryRecordCommandReconciliation("completed", 1));
            var blocked = ReadHealth(provider, exporter, 64);
            Assert.Equal(baseline["published"], blocked["published"]);
            Assert.Equal(baseline["failure"], blocked["failure"]);
            Assert.Equal(baseline["rejected"] + 1, blocked["rejected"]);
        }
        finally { release.Set(); await AwaitPublicationAsync(); }
        var settled = ReadHealth(provider, exporter, 0);
        Assert.Equal(baseline["published"] + 64, settled["published"]);
        Assert.Equal(baseline["failure"], settled["failure"]);
        Assert.Equal(baseline["rejected"] + 1, settled["rejected"]);
        Assert.Equal(settled.OrderBy(x => x.Key), ReadHealth(provider, exporter, 0).OrderBy(x => x.Key));
    }

    [Theory]
    [InlineData(AgentDiagnostics.CommandReconciliationAttemptMetricName)]
    [InlineData(AgentDiagnostics.CommandReconciliationDurationMetricName)]
    public async Task PublicationHealth_SdkReportsPartialRecorderFailureWithoutRetry(string metricName)
    {
        await AwaitPublicationAsync();
        var exporter = new PublicationHealthExporter();
        using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, 5_000)
        { TemporalityPreference = MetricReaderTemporalityPreference.Cumulative };
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(AgentDiagnostics.SourceName).AddReader(reader).Build();
        var baseline = ReadHealth(provider, exporter, 0);
        var calls = 0;
        using (var hostile = new MeterListener())
        {
            hostile.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == metricName)
                    listener.EnableMeasurementEvents(instrument);
            };
            void Fail() { Interlocked.Increment(ref calls); throw new IOException("hostile reconciliation observer"); }
            hostile.SetMeasurementEventCallback<long>((_, _, _, _) => Fail());
            hostile.SetMeasurementEventCallback<double>((_, _, _, _) => Fail());
            hostile.Start();
            Assert.True(AgentDiagnostics.TryRecordCommandReconciliation("unavailable", 1));
            await AwaitPublicationAsync();
        }
        var failed = ReadHealth(provider, exporter, 0);
        Assert.Equal(1, calls);
        Assert.Equal(baseline["failure"] + 1, failed["failure"]);
        Assert.Equal(baseline["published"], failed["published"]);
        Assert.Equal(baseline["rejected"], failed["rejected"]);
        Assert.True(AgentDiagnostics.TryRecordCommandReconciliation("completed", 2));
        await AwaitPublicationAsync();
        var recovered = ReadHealth(provider, exporter, 0);
        Assert.Equal(failed["published"] + 1, recovered["published"]);
        Assert.Equal(failed["failure"], recovered["failure"]);
        Assert.Equal(failed["rejected"], recovered["rejected"]);
        Assert.Equal(recovered.OrderBy(x => x.Key), ReadHealth(provider, exporter, 0).OrderBy(x => x.Key));
    }

    private static Dictionary<string, long> ReadHealth(MeterProvider provider, PublicationHealthExporter exporter, int pending)
    {
        Assert.True(provider.ForceFlush(5_000));
        Assert.Equal(2, exporter.Snapshots.Count);
        var snapshots = new Dictionary<string, ReconciliationExportSnapshot>();
        while (exporter.Snapshots.TryDequeue(out var snapshot)) Assert.True(snapshots.TryAdd(snapshot.Name, snapshot));
        foreach (var snapshot in snapshots.Values)
        {
            Assert.Equal("CodingAgent", snapshot.MeterName);
            Assert.Equal("1.0.0", snapshot.MeterVersion);
            Assert.Equal("{observation}", snapshot.Unit);
        }
        var counter = snapshots[AgentDiagnostics.CommandReconciliationPublicationMetricName];
        Assert.Equal(MetricType.LongSum, counter.Type);
        Assert.Equal(AggregationTemporality.Cumulative, counter.Temporality);
        var totals = new Dictionary<string, long>();
        foreach (var point in counter.Points)
        {
            var tag = Assert.Single(point.Tags);
            Assert.Equal("outcome", tag.Key);
            Assert.True(totals.TryAdd(Assert.IsType<string>(tag.Value), point.Count));
        }
        Assert.Equal(new[] { "failure", "published", "rejected" }, totals.Keys.Order());
        var gauge = snapshots[AgentDiagnostics.CommandReconciliationPublicationPendingMetricName];
        Assert.Equal(MetricType.LongGauge, gauge.Type);
        var retained = Assert.Single(gauge.Points);
        Assert.Empty(retained.Tags);
        Assert.Equal(pending, retained.Count);
        return totals;
    }

    private sealed class PublicationHealthExporter : BaseExporter<Metric>
    {
        public ConcurrentQueue<ReconciliationExportSnapshot> Snapshots { get; } = new();
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.Name is not (AgentDiagnostics.CommandReconciliationPublicationMetricName or
                    AgentDiagnostics.CommandReconciliationPublicationPendingMetricName)) continue;
                var points = new List<ReconciliationExportPoint>();
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags) tags.Add(tag);
                    points.Add(new ReconciliationExportPoint(
                        metric.MetricType == MetricType.LongGauge ? point.GetGaugeLastValueLong() : point.GetSumLong(), 0, tags.ToArray()));
                }
                Snapshots.Enqueue(new ReconciliationExportSnapshot(
                    metric.MetricType, metric.Temporality, metric.Name, metric.MeterName, metric.MeterVersion, metric.Unit, points));
            }
            return ExportResult.Success;
        }
    }

    private static async Task AwaitPublicationAsync()
    {
        // Reading only metric-name constants does not initialize the static instruments.
        GC.KeepAlive(AgentDiagnostics.Meter);
        var pending = -1;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.CommandReconciliationPublicationPendingMetricName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>((_, value, _, _) => pending = value);
        listener.Start();
        var deadline = Stopwatch.StartNew();
        do
        {
            listener.RecordObservableInstruments();
            if (pending == 0) return;
            await Task.Delay(5);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(0, pending);
    }

    private sealed record ReconciliationExportPoint(long Count, double Sum, KeyValuePair<string, object?>[] Tags);

    private sealed record ReconciliationExportSnapshot(
        MetricType Type,
        AggregationTemporality Temporality,
        string Name,
        string MeterName,
        string? MeterVersion,
        string? Unit,
        List<ReconciliationExportPoint> Points);

    private sealed class ReconciliationMetricExporter : BaseExporter<Metric>
    {
        public ConcurrentQueue<ReconciliationExportSnapshot> Snapshots { get; } = new();

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.Name is not (AgentDiagnostics.CommandReconciliationAttemptMetricName or
                    AgentDiagnostics.CommandReconciliationDurationMetricName))
                    continue;
                var points = new List<ReconciliationExportPoint>();
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags)
                        tags.Add(tag);
                    var histogram = metric.MetricType == MetricType.Histogram;
                    points.Add(new ReconciliationExportPoint(
                        histogram ? point.GetHistogramCount() : point.GetSumLong(),
                        histogram ? point.GetHistogramSum() : 0, tags.ToArray()));
                }
                Snapshots.Enqueue(new ReconciliationExportSnapshot(
                    metric.MetricType, metric.Temporality, metric.Name, metric.MeterName, metric.MeterVersion, metric.Unit, points));
            }
            return ExportResult.Success;
        }
    }
}
