using System.Diagnostics.Metrics;
using System.Reflection;
using CodingAgent.Application.Observability;

namespace CodingAgent.UnitTests;

[Collection(DurableCommandTelemetryCollection.Name)]
public sealed class CommandExternalCleanupMetricTests
{
    private static readonly string[] Outcomes = ["completed", "failure", "timeout"];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Completed")]
    [InlineData("container-123")]
    public void UnknownOutcome_DoesNotCreateOrMutateSeries(string? outcome)
    {
        var before = Snapshot();
        Assert.False(AgentDiagnostics.TryRecordCommandExternalCleanup(outcome!));
        Assert.Equal(before.OrderBy(pair => pair.Key), Snapshot().OrderBy(pair => pair.Key));
    }

    [Fact]
    public void ConcurrentUpdates_AreExactAndRepeatedCollectionIsReadOnly()
    {
        var before = Snapshot();
        Parallel.For(0, 3_000, index =>
            Assert.True(AgentDiagnostics.TryRecordCommandExternalCleanup(Outcomes[index % Outcomes.Length])));
        for (var iteration = 0; iteration < 3; iteration++)
        {
            var after = Snapshot();
            Assert.All(Outcomes, outcome => Assert.Equal(before[outcome] + 1_000, after[outcome]));
        }
    }

    [Fact]
    public void Updates_DoNotExecuteThrowingMeasurementCallbacks()
    {
        var before = Snapshot();
        var calls = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Name == AgentDiagnostics.CommandExternalCleanupAttemptMetricName &&
                instrument.Meter.Name == AgentDiagnostics.SourceName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("hostile collector");
        });
        listener.Start();
        foreach (var outcome in Outcomes) Assert.True(AgentDiagnostics.TryRecordCommandExternalCleanup(outcome));
        Assert.Equal(0, Volatile.Read(ref calls));
        Assert.Throws<AggregateException>(listener.RecordObservableInstruments);
        Assert.True(Volatile.Read(ref calls) > 0);
        var after = Snapshot();
        Assert.All(Outcomes, outcome => Assert.Equal(before[outcome] + 1, after[outcome]));
    }

    [Theory]
    [InlineData("completed", "_commandExternalCleanupCompleted")]
    [InlineData("failure", "_commandExternalCleanupFailed")]
    [InlineData("timeout", "_commandExternalCleanupTimeout")]
    public void Overflow_IsRejectedWithoutResetOrWrapping(string outcome, string fieldName)
    {
        _ = AgentDiagnostics.Meter;
        var field = typeof(AgentDiagnostics).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = Assert.IsType<long>(field.GetValue(null));
        try
        {
            field.SetValue(null, long.MaxValue);
            Assert.False(AgentDiagnostics.TryRecordCommandExternalCleanup(outcome));
            Assert.Equal(long.MaxValue, Snapshot()[outcome]);
            Assert.False(AgentDiagnostics.TryRecordCommandExternalCleanup(outcome));
            Assert.Equal(long.MaxValue, Snapshot()[outcome]);
        }
        finally { field.SetValue(null, original); }
    }

    private static Dictionary<string, long> Snapshot()
    {
        _ = AgentDiagnostics.Meter;
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Name != AgentDiagnostics.CommandExternalCleanupAttemptMetricName ||
                instrument.Meter.Name != AgentDiagnostics.SourceName) return;
            Assert.IsType<ObservableCounter<long>>(instrument);
            Assert.Equal("{attempt}", instrument.Unit);
            current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            Assert.Equal(1, tags.Length);
            Assert.Equal("outcome", tags[0].Key);
            var outcome = Assert.IsType<string>(tags[0].Value);
            Assert.Contains(outcome, Outcomes);
            Assert.True(value >= 0);
            Assert.True(result.TryAdd(outcome, value));
        });
        listener.Start();
        listener.RecordObservableInstruments();
        Assert.Equal(3, result.Count);
        return result;
    }
}
