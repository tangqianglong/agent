using System.Diagnostics.Metrics;
using System.Reflection;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Connections;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class ListenerAdmissionTelemetryIsolationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void AdmissionNeverCallsMeasurementObservers(int planeValue, bool saturated)
    {
        using var admission = new AgentListenerConnectionAdmission();
        var plane = (AgentListenerPlane)planeValue;
        AgentListenerConnectionAdmission.Lease? held = null;
        if (saturated) Assert.True(admission.TryAcquire(plane, 1, out held));
        using (held)
        using (var collector = new Collector(admission))
        {
            var callbacks = 0;
            collector.Callback = (_, _) => callbacks++;
            var accepted = admission.TryAcquire(plane, 1, out var lease);
            using (lease)
            {
                Assert.Equal(!saturated, accepted);
                output.WriteLine($"ADMISSION plane={plane}; saturated={saturated}; inlineCallbacks={callbacks}");
                Assert.Equal(0, callbacks);
            }
        }
        Assert.Equal(0, admission.GetActive(plane));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(-1)]
    [InlineData(3)]
    public void SecurityRejectionNeverCallsMeasurementObservers(int reason)
    {
        using var admission = new AgentListenerConnectionAdmission();
        using var collector = new Collector(admission);
        var callbacks = 0;
        collector.Callback = (_, _) => callbacks++;
        admission.RecordOperatorSecurityRejection((AgentOperatorListenerRejectionReason)reason);
        output.WriteLine($"SECURITY reason={reason}; inlineCallbacks={callbacks}");
        Assert.Equal(0, callbacks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FixedCountersAreCumulativeAndVisibleToLateSubscribers(bool subscribeLate)
    {
        using var admission = new AgentListenerConnectionAdmission();
        Collector? collector = subscribeLate ? null : new Collector(admission);
        try
        {
            foreach (var plane in Enum.GetValues<AgentListenerPlane>())
            {
                Assert.True(admission.TryAcquire(plane, 1, out var first));
                using (first)
                {
                    Assert.False(admission.TryAcquire(plane, 1, out _));
                    Assert.False(admission.TryAcquire(plane, 1, out _));
                }
                Assert.True(admission.TryAcquire(plane, 1, out var second));
                second!.Dispose();
            }
            for (var i = 0; i < 3; i++)
                admission.RecordOperatorSecurityRejection(AgentOperatorListenerRejectionReason.ServerName);
            admission.RecordOperatorSecurityRejection(AgentOperatorListenerRejectionReason.ClientCertificate);
            collector ??= new Collector(admission);
            for (var observation = 0; observation < 2; observation++)
            {
                collector.Collect();
                Assert.Equal(9, collector.Measurements.Count);
                foreach (var plane in new[] { "public", "management", "operator" })
                {
                    Assert.Equal(2, collector.Admission(plane, "accepted"));
                    Assert.Equal(2, collector.Admission(plane, "rejected"));
                }
                Assert.Equal(2, collector.Rejection("connection_limit"));
                Assert.Equal(3, collector.Rejection("server_name"));
                Assert.Equal(1, collector.Rejection("client_certificate"));
            }
        }
        finally { collector?.Dispose(); }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void InvalidRejectionReasonsNeverCreateDimensions(int reason)
    {
        using var admission = new AgentListenerConnectionAdmission();
        using var collector = new Collector(admission);
        admission.RecordOperatorSecurityRejection((AgentOperatorListenerRejectionReason)reason);
        collector.Collect();
        Assert.Equal(9, collector.Measurements.Count);
        Assert.All(collector.Measurements, item => Assert.Equal(0, item.Value));
        Assert.All(collector.Measurements, item =>
            Assert.DoesNotContain(reason.ToString(System.Globalization.CultureInfo.InvariantCulture), item.Tags.Values));
    }

    [Fact]
    public async Task ConcurrentAccountingKeepsExactIndependentPlaneAndReasonTotals()
    {
        using var admission = new AgentListenerConnectionAdmission();
        await Task.WhenAll(Enumerable.Range(0, 12).Select(writer => Task.Run(() =>
        {
            var plane = (AgentListenerPlane)(writer % 3);
            for (var n = 0; n < 500; n++)
            {
                Assert.True(admission.TryAcquire(plane, 64, out var lease));
                lease!.Dispose();
                admission.RecordOperatorSecurityRejection((AgentOperatorListenerRejectionReason)(writer % 3));
            }
        }))).WaitAsync(TimeSpan.FromSeconds(10));
        using var collector = new Collector(admission);
        collector.Collect();
        foreach (var plane in new[] { "public", "management", "operator" })
        {
            Assert.Equal(2000, collector.Admission(plane, "accepted"));
            Assert.Equal(0, collector.Admission(plane, "rejected"));
        }
        foreach (var reason in new[] { "connection_limit", "server_name", "client_certificate" })
            Assert.Equal(2000, collector.Rejection(reason));
        foreach (var plane in Enum.GetValues<AgentListenerPlane>()) Assert.Equal(0, admission.GetActive(plane));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThrowingCollectorDoesNotConsumeCounts(bool security)
    {
        using var admission = new AgentListenerConnectionAdmission();
        using var collector = new Collector(admission);
        Assert.True(admission.TryAcquire(AgentListenerPlane.Public, 1, out var lease));
        lease!.Dispose();
        admission.RecordOperatorSecurityRejection(AgentOperatorListenerRejectionReason.ServerName);
        var metric = security ? AgentListenerConnectionAdmission.OperatorSecurityRejectionMetricName
            : AgentListenerConnectionAdmission.AdmissionMetricName;
        collector.Callback = (instrument, _) =>
        {
            if (instrument.Name == metric) throw new InvalidOperationException("collector-canary");
        };
        Assert.Throws<AggregateException>(collector.Collect);
        admission.RecordOperatorSecurityRejection(AgentOperatorListenerRejectionReason.ServerName);
        collector.Callback = null;
        collector.Collect();
        Assert.Equal(1, collector.Admission("public", "accepted"));
        Assert.Equal(2, collector.Rejection("server_name"));
        collector.Collect();
        Assert.Equal(2, collector.Rejection("server_name"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task BlockedCollectorCannotOwnConnectionMiddleware(int planeValue, bool saturated)
    {
        using var admission = new AgentListenerConnectionAdmission();
        var plane = (AgentListenerPlane)planeValue;
        Assert.True(admission.TryAcquire(plane, 1, out var seed));
        if (!saturated) seed!.Dispose();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var collector = new Collector(admission);
        collector.Callback = (_, value) =>
        {
            if (value == 0) return;
            entered.TrySetResult();
            release.Wait();
        };
        var downstream = 0;
        var connection = new RecordingConnection();
        var middleware = new AgentListenerConnectionLimitMiddleware(_ =>
        {
            Interlocked.Increment(ref downstream);
            return Task.CompletedTask;
        }, admission, plane, 1);
        var collection = Task.Run(collector.Collect);
        var operation = Task.Run(() => middleware.OnConnectionAsync(connection));
        var completedWithoutRelease = false;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            completedWithoutRelease = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(3))) == operation;
            output.WriteLine($"BLOCKED plane={plane}; saturated={saturated}; completedWithoutCollectorRelease={completedWithoutRelease}; downstream={Volatile.Read(ref downstream)}; disposed={connection.Disposals}");
            Assert.False(release.IsSet);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(operation, collection).WaitAsync(TimeSpan.FromSeconds(5));
            seed!.Dispose();
        }
        Assert.Equal(saturated ? 0 : 1, downstream);
        Assert.Equal(saturated ? 1 : 0, connection.Disposals);
        Assert.Equal(0, admission.GetActive(plane));
        Assert.True(completedWithoutRelease, "Connection middleware must settle independently of the blocked measurement observer.");
    }

    [Theory]
    [InlineData("_admissionCounts", 0)]
    [InlineData("_admissionCounts", 5)]
    [InlineData("_securityRejections", 0)]
    [InlineData("_securityRejections", 2)]
    public void CumulativeTotalsSaturateWithoutWrappingOrCorruptingNeighbors(string field, int index)
    {
        using var admission = new AgentListenerConnectionAdmission();
        var counts = Assert.IsType<long[]>(typeof(AgentListenerConnectionAdmission)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(admission));
        Interlocked.Exchange(ref counts[index], long.MaxValue - 1);
        for (var repetition = 0; repetition < 2; repetition++)
        {
            if (field == "_securityRejections")
                admission.RecordOperatorSecurityRejection((AgentOperatorListenerRejectionReason)index);
            else if (index == 0)
            {
                Assert.True(admission.TryAcquire(AgentListenerPlane.Public, 1, out var lease));
                lease!.Dispose();
            }
            else
            {
                Assert.True(admission.TryAcquire(AgentListenerPlane.Operator, 1, out var lease));
                using (lease) Assert.False(admission.TryAcquire(AgentListenerPlane.Operator, 1, out _));
            }
        }
        Assert.Equal(long.MaxValue, Interlocked.Read(ref counts[index]));
        Assert.All(counts.Where((_, position) => position != index), value => Assert.InRange(value, 0, 2));
        using var collector = new Collector(admission);
        collector.Collect();
        Assert.Contains(collector.Measurements, item => item.Value == long.MaxValue);
        Assert.All(collector.Measurements, item => Assert.True(item.Value >= 0));
    }

    [Fact]
    public void MetricIdentityUnitsVersionAndFixedTagSetsArePreserved()
    {
        using var admission = new AgentListenerConnectionAdmission();
        using var collector = new Collector(admission);
        Assert.Equal("1.0.0", admission.TelemetryMeter.Version);
        Assert.Equal(AgentListenerConnectionAdmission.MeterName, admission.TelemetryMeter.Name);
        Assert.Equal(2, collector.Instruments.Count);
        Assert.All(collector.Instruments, instrument =>
        {
            Assert.IsType<ObservableCounter<long>>(instrument);
            Assert.Equal("{connection}", instrument.Unit);
        });
        collector.Collect();
        Assert.Equal(9, collector.Measurements.Count);
        Assert.All(collector.Measurements, item => Assert.Equal(
            item.Name == AgentListenerConnectionAdmission.AdmissionMetricName
                ? new[] { "outcome", "plane" } : new[] { "reason" }, item.Tags.Keys.Order().ToArray()));
    }

    [Fact]
    public void MeterDisposalDoesNotInvalidateOutstandingLeaseRelease()
    {
        var admission = new AgentListenerConnectionAdmission();
        using var collector = new Collector(admission);
        Assert.True(admission.TryAcquire(AgentListenerPlane.Management, 1, out var lease));
        admission.Dispose();
        admission.Dispose();
        lease!.Dispose();
        lease.Dispose();
        admission.RecordOperatorSecurityRejection(AgentOperatorListenerRejectionReason.ServerName);
        collector.Collect();
        Assert.Empty(collector.Measurements);
        Assert.Equal(0, admission.GetActive(AgentListenerPlane.Management));
    }

    private sealed class RecordingConnection : DefaultConnectionContext
    {
        private int _disposals;
        internal int Disposals => Volatile.Read(ref _disposals);
        public override ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            return ValueTask.CompletedTask;
        }
    }

    private sealed record Sample(string Name, long Value, Dictionary<string, string> Tags);

    private sealed class Collector : IDisposable
    {
        private readonly MeterListener _listener;
        internal List<Sample> Measurements { get; } = [];
        internal List<Instrument> Instruments { get; } = [];
        internal Action<Instrument, long>? Callback { get; set; }
        internal Collector(AgentListenerConnectionAdmission admission)
        {
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, target) =>
                {
                    if (!ReferenceEquals(instrument.Meter, admission.TelemetryMeter) ||
                        instrument.Name is not (AgentListenerConnectionAdmission.AdmissionMetricName or
                            AgentListenerConnectionAdmission.OperatorSecurityRejectionMetricName)) return;
                    Instruments.Add(instrument);
                    target.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                Callback?.Invoke(instrument, value);
                Measurements.Add(new Sample(instrument.Name, value,
                    tags.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value!.ToString()!, StringComparer.Ordinal)));
            });
            _listener.Start();
        }
        internal void Collect()
        {
            Measurements.Clear();
            _listener.RecordObservableInstruments();
        }
        internal long Admission(string plane, string outcome) => Assert.Single(Measurements,
            item => item.Name == AgentListenerConnectionAdmission.AdmissionMetricName &&
                item.Tags.GetValueOrDefault("plane") == plane && item.Tags.GetValueOrDefault("outcome") == outcome).Value;
        internal long Rejection(string reason) => Assert.Single(Measurements,
            item => item.Name == AgentListenerConnectionAdmission.OperatorSecurityRejectionMetricName &&
                item.Tags.GetValueOrDefault("reason") == reason).Value;
        public void Dispose() => _listener.Dispose();
    }
}
