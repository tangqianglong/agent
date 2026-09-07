using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Application.Observability;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

[Collection(JobEventStreamMetricsCollection.Name)]
public sealed class CommandExternalCleanupMetricExportTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ObservableCounter_SdkExportsThreeCumulativeSeriesWithoutResetAcrossReaders(int readers)
    {
        _ = AgentDiagnostics.Meter;
        string[] outcomes = ["completed", "failure", "timeout"];
        const string metricName = AgentDiagnostics.CommandExternalCleanupAttemptMetricName;
        var expected = new Dictionary<string, long>();
        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Name == metricName && instrument.Meter.Name == AgentDiagnostics.SourceName)
                    current.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                Assert.Equal(1, tags.Length);
                Assert.Equal("outcome", tags[0].Key);
                var outcome = Assert.IsType<string>(tags[0].Value);
                Assert.Contains(outcome, outcomes);
                Assert.True(expected.TryAdd(outcome, value));
            });
            listener.Start();
            listener.RecordObservableInstruments();
            Assert.Equal(3, expected.Count);
        }
        for (var generation = 0; generation < readers; generation++)
        {
            var exporter = new CleanupMetricExporter(metricName);
            using var reader = new PeriodicExportingMetricReader(
                exporter, exportIntervalMilliseconds: int.MaxValue, exportTimeoutMilliseconds: 5_000)
            {
                TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
            };
            using var provider = Sdk.CreateMeterProviderBuilder()
                .AddMeter(AgentDiagnostics.SourceName)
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
                Assert.Equal("{attempt}", snapshot.Unit);
                Assert.Equal(3, snapshot.Points.Count);
                var seen = new HashSet<string>();
                foreach (var point in snapshot.Points)
                {
                    var tag = Assert.Single(point.Tags);
                    Assert.Equal("outcome", tag.Key);
                    var outcome = Assert.IsType<string>(tag.Value);
                    Assert.Contains(outcome, outcomes);
                    Assert.True(seen.Add(outcome));
                    Assert.Equal(expected[outcome], point.Value);
                }
            }

            AssertExportedTotals();
            foreach (var outcome in outcomes)
            {
                Assert.True(AgentDiagnostics.TryRecordCommandExternalCleanup(outcome));
                expected[outcome]++;
                AssertExportedTotals();
            }
            AssertExportedTotals();
        }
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
