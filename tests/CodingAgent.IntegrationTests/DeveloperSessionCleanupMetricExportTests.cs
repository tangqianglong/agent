using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Application.Observability;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

[Collection(JobEventStreamMetricsCollection.Name)]
public sealed class DeveloperSessionCleanupMetricExportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanupCounter_OpenTelemetrySdkExportsTwoTypedCumulativeLongSumSeries(bool quarantine)
    {
        _ = AgentDiagnostics.Meter;
        var metricName = quarantine
            ? AgentDiagnostics.DeveloperSessionCleanupQuarantinedMetricName
            : AgentDiagnostics.DeveloperSessionCleanupAttemptMetricName;
        object[] dimensions = quarantine ? [false, true] : ["deleted", "retry"];
        var expected = new Dictionary<object, long>();
        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == metricName)
                    current.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                Assert.Equal(1, tags.Length);
                Assert.Equal(quarantine ? "renamed" : "outcome", tags[0].Key);
                object dimension = quarantine ? Assert.IsType<bool>(tags[0].Value) : Assert.IsType<string>(tags[0].Value);
                Assert.Contains(dimension, dimensions);
                Assert.True(expected.TryAdd(dimension, value));
            });
            listener.Start();
            listener.RecordObservableInstruments();
            Assert.Equal(2, expected.Count);
        }
        var exporter = new CleanupMetricExporter(metricName);
        using var reader = new PeriodicExportingMetricReader(
            exporter, exportIntervalMilliseconds: int.MaxValue, exportTimeoutMilliseconds: 5_000)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
        };
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(AgentDiagnostics.Meter.Name)
            .AddReader(reader)
            .Build();

        void AssertExportedTotals()
        {
            Assert.True(provider.ForceFlush(5_000));
            Assert.True(exporter.Snapshots.TryDequeue(out var snapshot));
            Assert.Empty(exporter.Snapshots);
            Assert.Equal(MetricType.LongSum, snapshot.Type);
            Assert.Equal(AggregationTemporality.Cumulative, snapshot.Temporality);
            Assert.Equal(metricName, snapshot.Name);
            Assert.Equal("CodingAgent", snapshot.MeterName);
            Assert.Equal("1.0.0", snapshot.MeterVersion);
            Assert.Equal(quarantine ? "{custody}" : "{attempt}", snapshot.Unit);
            Assert.Equal(2, snapshot.Points.Count);
            var seen = new HashSet<object>();
            foreach (var point in snapshot.Points)
            {
                var tag = Assert.Single(point.Tags);
                Assert.Equal(quarantine ? "renamed" : "outcome", tag.Key);
                object dimension = quarantine ? Assert.IsType<bool>(tag.Value) : Assert.IsType<string>(tag.Value);
                Assert.Contains(dimension, dimensions);
                Assert.True(seen.Add(dimension));
                Assert.Equal(expected[dimension], point.Value);
            }
        }

        AssertExportedTotals();
        for (var index = 0; index < 2; index++)
        {
            Assert.True(quarantine
                ? AgentDiagnostics.TryRecordDeveloperSessionCleanupQuarantined(index == 1)
                : AgentDiagnostics.TryRecordDeveloperSessionCleanupAttempt(index == 1 ? "retry" : "deleted"));
            expected[dimensions[index]]++;
            AssertExportedTotals();
        }
        AssertExportedTotals();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReaperCounter_OpenTelemetrySdkExportsAllFiniteCumulativeLongSumSeries(bool integrity)
    {
        _ = AgentDiagnostics.Meter;
        var metricName = integrity
            ? AgentDiagnostics.DeveloperSessionCleanupCustodyIntegrityMetricName
            : AgentDiagnostics.DeveloperSessionCleanupReaperMetricName;
        string[] dimensions = integrity
            ? ["legacy-read", "checksum-invalid", "unsupported-schema"]
            :
            [
                "claim-lost",
                "deleted",
                "exhausted",
                "retry",
                "invalid",
                "invalid-quarantine",
                "quarantine-disappeared",
                "reconciled",
                "quarantine-reconcile-failed",
                "stale-recovery-metadata-failed",
                "stale-prepared-delete-failed",
                "stale-claim-race",
                "stale-claim-transition-failed",
                "claim-race",
                "claim-move-failed",
                "settlement-conflict",
                "settlement-prepare-failed",
                "settlement-publish-failed",
                "settlement-destination-read-failed",
                "settlement-move-failed",
                "settlement-timestamp-refresh-failed",
                "settlement-claim-lost",
                "pending-record-read-race",
                "pending-record-read-failed",
                "stale-claim-read-race",
                "stale-claim-read-failed",
                "stale-destination-read-race",
                "stale-destination-read-failed",
                "pending-scan-enumeration-failed",
                "administrative-scan-enumeration-failed",
                "administrative-scan-cursor-read-failed",
                "administrative-scan-cursor-write-failed",
                "scan-cursor-read-failed",
                "scan-cursor-write-failed",
                "corrupt-move-failed",
                "corrupt",
                "corrupt-claim",
                "reaper-lease-unavailable",
                "sweep-error"
            ];
        var expected = new Dictionary<object, long>();
        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == metricName)
                    current.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                Assert.Equal(1, tags.Length);
                Assert.Equal("outcome", tags[0].Key);
                object dimension = Assert.IsType<string>(tags[0].Value);
                Assert.Contains(dimension, dimensions);
                Assert.True(expected.TryAdd(dimension, value));
            });
            listener.Start();
            listener.RecordObservableInstruments();
            Assert.Equal(dimensions.Length, expected.Count);
        }
        var exporter = new CleanupMetricExporter(metricName);
        using var reader = new PeriodicExportingMetricReader(
            exporter, exportIntervalMilliseconds: int.MaxValue, exportTimeoutMilliseconds: 5_000)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
        };
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(AgentDiagnostics.Meter.Name)
            .AddReader(reader)
            .Build();

        void AssertExportedTotals()
        {
            Assert.True(provider.ForceFlush(5_000));
            Assert.True(exporter.Snapshots.TryDequeue(out var snapshot));
            Assert.Empty(exporter.Snapshots);
            Assert.Equal(MetricType.LongSum, snapshot.Type);
            Assert.Equal(AggregationTemporality.Cumulative, snapshot.Temporality);
            Assert.Equal(metricName, snapshot.Name);
            Assert.Equal("CodingAgent", snapshot.MeterName);
            Assert.Equal("1.0.0", snapshot.MeterVersion);
            Assert.Equal(integrity ? "{record}" : "{outcome}", snapshot.Unit);
            Assert.Equal(dimensions.Length, snapshot.Points.Count);
            var seen = new HashSet<object>();
            foreach (var point in snapshot.Points)
            {
                var tag = Assert.Single(point.Tags);
                Assert.Equal("outcome", tag.Key);
                object dimension = Assert.IsType<string>(tag.Value);
                Assert.Contains(dimension, dimensions);
                Assert.True(seen.Add(dimension));
                Assert.Equal(expected[dimension], point.Value);
            }
        }

        AssertExportedTotals();
        for (var index = 0; index < dimensions.Length; index++)
        {
            Assert.True(integrity
                ? AgentDiagnostics.TryRecordDeveloperSessionCleanupCustodyIntegrity(dimensions[index])
                : AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome(dimensions[index]));
            expected[dimensions[index]]++;
            AssertExportedTotals();
        }
        AssertExportedTotals();
    }

    private sealed record CleanupExportPoint(long Value, KeyValuePair<string, object?>[] Tags);

    private sealed record CleanupExportSnapshot(
        MetricType Type,
        AggregationTemporality Temporality,
        string Name,
        string MeterName,
        string? MeterVersion,
        string? Unit,
        List<CleanupExportPoint> Points);

    private sealed class CleanupMetricExporter(string metricName) : BaseExporter<Metric>
    {
        public ConcurrentQueue<CleanupExportSnapshot> Snapshots { get; } = new();

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.Name != metricName)
                    continue;
                var points = new List<CleanupExportPoint>();
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags)
                        tags.Add(tag);
                    points.Add(new CleanupExportPoint(point.GetSumLong(), tags.ToArray()));
                }
                Snapshots.Enqueue(new CleanupExportSnapshot(
                    metric.MetricType, metric.Temporality, metric.Name, metric.MeterName, metric.MeterVersion, metric.Unit, points));
            }
            return ExportResult.Success;
        }
    }
}
