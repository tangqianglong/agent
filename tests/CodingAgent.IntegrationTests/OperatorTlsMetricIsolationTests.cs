using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Authentication;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using CodingAgent.Api.Observability;

namespace CodingAgent.IntegrationTests;

[Collection(OperatorTlsRotationCollection.Name)]
public sealed class OperatorTlsMetricIsolationTests
{
    [Fact]
    public void RecordReloadNeverCallsMeasurementListeners()
    {
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, target) =>
        {
            if (ReferenceEquals(instrument.Meter, GetMeter(metrics)) &&
                instrument.Name == AgentOperatorTlsRotationMetrics.ReloadMetricName)
                target.EnableMeasurementEvents(instrument);
        };
        var calls = 0;
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => Interlocked.Increment(ref calls));
        listener.Start();
        metrics.RecordReload("initialized");
        Assert.Equal(0, Volatile.Read(ref calls));
        listener.RecordObservableInstruments();
        Assert.True(Volatile.Read(ref calls) > 0);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("initialized")]
    [InlineData("rotated")]
    [InlineData("unchanged")]
    [InlineData("retained_last_known_good")]
    [InlineData("failed_closed")]
    public void FixedOutcomeObservationsAreCumulativeAndDoNotReset(string outcome)
    {
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var collector = new Collector(metrics);
        metrics.RecordReload(outcome);
        metrics.RecordReload(outcome);
        Assert.Empty(collector.Values);
        collector.Collect();
        Assert.Equal(2, collector.Values[outcome]);
        Assert.Equal(6, collector.Values.Count);
        Assert.Equal(2, collector.Values.Values.Sum());
        collector.Collect();
        Assert.Equal(2, collector.Values[outcome]);
        metrics.RecordReload(outcome);
        collector.Collect();
        Assert.Equal(3, collector.Values[outcome]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("INITIALIZED")]
    [InlineData("credential-canary-never-a-label")]
    public void InvalidOutcomesNeverCreateSeries(string? outcome)
    {
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var collector = new Collector(metrics);
        metrics.RecordReload(outcome!);
        collector.Collect();
        Assert.Equal(6, collector.Values.Count);
        Assert.All(collector.Values.Values, value => Assert.Equal(0, value));
        Assert.DoesNotContain("credential-canary-never-a-label", collector.Values.Keys);
    }

    [Fact]
    public async Task ConcurrentAccountingRetainsExactPerOutcomeTotals()
    {
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var collector = new Collector(metrics);
        var outcomes = new[] { "disabled", "initialized", "rotated", "unchanged", "retained_last_known_good", "failed_closed" };
        var writers = Enumerable.Range(0, 12).Select(index => Task.Run(() =>
        {
            for (var i = 0; i < 2000; i++) metrics.RecordReload(outcomes[index % outcomes.Length]);
        })).ToArray();
        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(10));
        collector.Collect();
        Assert.All(collector.Values.Values, value => Assert.Equal(4000, value));
        Assert.Equal(24000, collector.Values.Values.Sum());
    }

    [Fact]
    public void SaturationNeverWrapsOrCorruptsOtherOutcomes()
    {
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var collector = new Collector(metrics);
        var counters = (long[])typeof(AgentOperatorTlsRotationMetrics).GetField("_reloads",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(metrics)!;
        Interlocked.Exchange(ref counters[1], long.MaxValue - 1);
        metrics.RecordReload("initialized");
        metrics.RecordReload("initialized");
        metrics.RecordReload("rotated");
        collector.Collect();
        Assert.Equal(long.MaxValue, collector.Values["initialized"]);
        Assert.Equal(1, collector.Values["rotated"]);
        Assert.Equal(0, collector.Values["failed_closed"]);
    }

    [Fact]
    public void ThrowingCollectorDoesNotLoseCountsAndLaterCollectionRecovers()
    {
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var collector = new Collector(metrics);
        collector.Callback = _ => throw new InvalidOperationException("collector-failure");
        metrics.RecordReload("initialized");
        Assert.Throws<AggregateException>(collector.Collect);
        metrics.RecordReload("failed_closed");
        metrics.RecordReload("failed_closed");
        collector.Callback = null;
        collector.Collect();
        Assert.Equal(1, collector.Values["initialized"]);
        Assert.Equal(2, collector.Values["failed_closed"]);
        collector.Collect();
        Assert.Equal(2, collector.Values["failed_closed"]);
    }

    [Fact]
    public void DisposalStopsObservationsWithoutInvokingListenersOnRecord()
    {
        var metrics = new AgentOperatorTlsRotationMetrics();
        using var collector = new Collector(metrics);
        metrics.RecordReload("initialized");
        metrics.Dispose();
        metrics.Dispose();
        metrics.RecordReload("failed_closed");
        collector.Collect();
        Assert.Empty(collector.Values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedCollectorCannotDelayRealTlsRetirementAndRecovery(bool expire)
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: clock.GetUtcNow());
        var options = pki.CreateOptions(18080, 18443);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = new AgentOperatorTlsMaterialProvider(options, clock, metrics,
            NullLogger<AgentOperatorTlsMaterialProvider>.Instance);
        provider.InitializeRequired();
        var connection = new RecordingConnection();
        using var lease = provider.AcquireRequiredMaterial(connection);
        var original = lease.Material;
        using var collector = new Collector(metrics);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        collector.Callback = value =>
        {
            if (value == 0) return;
            entered.TrySetResult();
            release.Wait();
        };
        var collection = Task.Run(collector.Collect);
        Task? reloads = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(collection.IsCompleted);
            reloads = Task.Run(() =>
            {
                pki.PublishMalformedPrivateKey();
                Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, provider.Reload());
                if (expire) clock.SetUtcNow(provider.GetStatus().EarliestNotAfterUtc!.Value.AddSeconds(1));
                else clock.Advance(TimeSpan.FromSeconds(options.MaximumStaleDurationSeconds + 1));
                Assert.Equal(AgentOperatorTlsReloadOutcome.FailedClosed, provider.Reload());
                Assert.True(connection.Aborted);
                Assert.False(original.IsDisposed);
                Assert.False(provider.GetStatus().AcceptingNewConnections);
                Assert.Equal(expire ? AgentOperatorTlsMaterialFailureReason.Expired : AgentOperatorTlsMaterialFailureReason.Stale,
                    provider.GetStatus().FailureReason);
                Assert.Throws<AuthenticationException>(() => provider.AcquireRequiredMaterial(new RecordingConnection()));
                lease.Dispose();
                Assert.True(original.IsDisposed);
                using var replacement = TemporaryOperatorPkiMaterial.Create(referenceNow: clock.GetUtcNow());
                pki.PublishFrom(replacement);
                Assert.Equal(AgentOperatorTlsReloadOutcome.Initialized, provider.Reload());
                Assert.True(provider.GetStatus().AcceptingNewConnections);
                Assert.Equal(2, provider.GetStatus().MaterialGeneration);
                Assert.Equal(0, provider.GetStatus().ActiveMaterialLeases);
            });
            await reloads.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(collection.IsCompleted);
        }
        finally
        {
            release.Set();
            await collection.WaitAsync(TimeSpan.FromSeconds(10));
            if (reloads is not null) await reloads.WaitAsync(TimeSpan.FromSeconds(10));
        }
        collector.Callback = null;
        collector.Collect();
        Assert.Equal(2, collector.Values["initialized"]);
        Assert.Equal(1, collector.Values["retained_last_known_good"]);
        Assert.Equal(1, collector.Values["failed_closed"]);
    }

    [Fact]
    public void RealSdkExportsMonotonicCumulativeSumsWithoutDoubleCountingFlushes()
    {
        using var metrics = new AgentOperatorTlsRotationMetrics();
        var exporter = new ReloadExporter();
        using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, 5000)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
        };
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(AgentOperatorTlsRotationMetrics.MeterName)
            .AddReader(reader).Build();
        metrics.RecordReload("initialized");
        AssertSnapshot(1, 0);
        AssertSnapshot(1, 0);
        metrics.RecordReload("failed_closed");
        AssertSnapshot(1, 1);
        AssertSnapshot(1, 1);

        void AssertSnapshot(long initialized, long failedClosed)
        {
            Assert.True(provider.ForceFlush(5000));
            Assert.True(exporter.Snapshots.TryDequeue(out var values));
            Assert.Equal(6, values!.Count);
            Assert.Equal(initialized, values["initialized"]);
            Assert.Equal(failedClosed, values["failed_closed"]);
            Assert.Equal(initialized + failedClosed, values.Values.Sum());
            Assert.Empty(exporter.Snapshots);
        }
    }

    private sealed class ReloadExporter : BaseExporter<Metric>
    {
        public ConcurrentQueue<Dictionary<string, long>> Snapshots { get; } = new();
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.Name != AgentOperatorTlsRotationMetrics.ReloadMetricName) continue;
                Assert.Equal(AgentOperatorTlsRotationMetrics.MeterName, metric.MeterName);
                Assert.Equal("1.0.0", metric.MeterVersion);
                Assert.Equal("{reload}", metric.Unit);
                Assert.Equal(MetricType.LongSum, metric.MetricType);
                Assert.Equal(AggregationTemporality.Cumulative, metric.Temporality);
                var values = new Dictionary<string, long>();
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags) tags.Add(tag);
                    var tagValue = Assert.Single(tags);
                    Assert.Equal("outcome", tagValue.Key);
                    Assert.True(values.TryAdd(Assert.IsType<string>(tagValue.Value), point.GetSumLong()));
                }
                Snapshots.Enqueue(values);
            }
            return ExportResult.Success;
        }
    }

    private sealed class Collector : IDisposable
    {
        private readonly MeterListener _listener = new();
        public Dictionary<string, long> Values { get; } = new();
        public Action<long>? Callback { get; set; }
        public Collector(AgentOperatorTlsRotationMetrics metrics)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, GetMeter(metrics)) && instrument.Name == AgentOperatorTlsRotationMetrics.ReloadMetricName)
                {
                    Assert.IsType<ObservableCounter<long>>(instrument);
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var tag = Assert.Single(tags.ToArray());
                Assert.Equal("outcome", tag.Key);
                Values[Assert.IsType<string>(tag.Value)] = value;
                Callback?.Invoke(value);
            });
            _listener.Start();
        }
        public void Collect() => _listener.RecordObservableInstruments();
        public void Dispose() => _listener.Dispose();
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private long _ticks = now.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
        public void SetUtcNow(DateTimeOffset now) => Interlocked.Exchange(ref _ticks, now.UtcTicks);
    }

    private sealed class RecordingConnection : DefaultConnectionContext
    {
        private int _aborted;
        public bool Aborted => Volatile.Read(ref _aborted) != 0;
        public override void Abort(ConnectionAbortedException reason)
        {
            Interlocked.Exchange(ref _aborted, 1);
            base.Abort(reason);
        }
    }

    private static Meter GetMeter(AgentOperatorTlsRotationMetrics metrics) =>
        (Meter)typeof(AgentOperatorTlsRotationMetrics).GetField("_meter",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(metrics)!;
}
