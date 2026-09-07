using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Observability;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerDeadlockRetryPolicyTests
{
    [Fact]
    public void SharedPolicy_UsesFourTotalAttempts()
    {
        Assert.Equal(4, SqlServerDeadlockRetryPolicy.Shared.MaximumAttempts);
    }
    [Fact]
    public void SourceIntegrationComponent_UsesStableLowCardinalityName()
    {
        var method = typeof(SqlServerDeadlockRetryPolicy).GetMethod(
            "GetComponentName",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);

        var name = Assert.IsType<string>(method.Invoke(
            null,
            [SqlServerDeadlockRetryComponent.SourceIntegrationJournal]));
        Assert.Equal("source-integration-journal", name);
    }

    [Fact]
    public void EveryComponent_UsesUniqueStableLowCardinalityName()
    {
        var expected = new Dictionary<SqlServerDeadlockRetryComponent, string>
        {
            [SqlServerDeadlockRetryComponent.ActionJournal] = "action-journal",
            [SqlServerDeadlockRetryComponent.CommandOperationStore] = "command-operation-store",
            [SqlServerDeadlockRetryComponent.CommandApprovalResolver] = "command-approval-resolver",
            [SqlServerDeadlockRetryComponent.LlmOperationStore] = "llm-operation-store",
            [SqlServerDeadlockRetryComponent.WorkspaceCheckpointStore] = "workspace-checkpoint-store",
            [SqlServerDeadlockRetryComponent.DeveloperSessionCheckpointStore] = "developer-session-checkpoint-store",
            [SqlServerDeadlockRetryComponent.DeveloperSessionStepStore] = "developer-session-step-store",
            [SqlServerDeadlockRetryComponent.AgentJobStore] = "agent-job-store",
            [SqlServerDeadlockRetryComponent.ConversationMemory] = "conversation-memory",
            [SqlServerDeadlockRetryComponent.SourceIntegrationJournal] = "source-integration-journal",
            [SqlServerDeadlockRetryComponent.CommandApprovalExpiryReaper] = "command-approval-expiry-reaper",
            [SqlServerDeadlockRetryComponent.CommitRetentionReaper] = "commit-retention-reaper"
        };
        var actual = Enum.GetValues<SqlServerDeadlockRetryComponent>()
            .ToDictionary(component => component, GetComponentName);

        Assert.Equal(expected, actual);
        Assert.Equal(actual.Count, actual.Values.Distinct(StringComparer.Ordinal).Count());
        Assert.All(
            actual.Values,
            name => Assert.Matches("^[a-z]+(?:-[a-z]+)*$", name));
    }

    [Theory]
    [InlineData(1205, true)]
    [InlineData(2601, false)]
    [InlineData(2627, false)]
    [InlineData(-2, false)]
    public void IsDeadlockNumber_RetriesOnlySqlServerDeadlockVictims(int errorNumber, bool expected)
    {
        Assert.Equal(expected, SqlServerDeadlockRetryPolicy.IsDeadlockNumber(errorNumber));
    }

    [Fact]
    public async Task ExecuteAsync_UsesFourTotalAttemptsAndExponentialBoundedJitter()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var policy = CreatePolicy(
            maximumAttempts: 4,
            initialDelay: TimeSpan.FromMilliseconds(100),
            maximumDelay: TimeSpan.FromMilliseconds(250),
            maximumJitter: TimeSpan.FromMilliseconds(100),
            jitterFactory: maximum => maximum,
            delayAsync: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        var result = await policy.ExecuteAsync(
            SqlServerDeadlockRetryComponent.ActionJournal,
            _ =>
            {
                attempts++;
                if (attempts < 4) throw new SimulatedDeadlockException();
                return Task.FromResult("completed");
            });

        Assert.Equal("completed", result);
        Assert.Equal(4, attempts);
        Assert.Equal(
            [
                TimeSpan.FromMilliseconds(200),
                TimeSpan.FromMilliseconds(250),
                TimeSpan.FromMilliseconds(250)
            ],
            delays);
    }

    [Fact]
    public async Task ExecuteAsync_StopsAtConfiguredAttemptBoundaryAndPreservesDeadlockException()
    {
        var attempts = 0;
        var delays = 0;
        var expected = new SimulatedDeadlockException();
        var policy = CreatePolicy(
            maximumAttempts: 4,
            delayAsync: (_, _) =>
            {
                delays++;
                return Task.CompletedTask;
            });

        var actual = await Assert.ThrowsAsync<SimulatedDeadlockException>(
            () => policy.ExecuteAsync<int>(
                SqlServerDeadlockRetryComponent.ActionJournal,
                _ =>
                {
                    attempts++;
                    throw expected;
                }));

        Assert.Same(expected, actual);
        Assert.Equal(4, attempts);
        Assert.Equal(3, delays);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotRetryNonDeadlockAndPreservesException()
    {
        var attempts = 0;
        var delays = 0;
        var expected = new InvalidOperationException("unique-key-or-other-sql-failure");
        var policy = CreatePolicy(
            delayAsync: (_, _) =>
            {
                delays++;
                return Task.CompletedTask;
            });

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => policy.ExecuteAsync<int>(
                SqlServerDeadlockRetryComponent.ActionJournal,
                _ =>
                {
                    attempts++;
                    throw expected;
                }));

        Assert.Same(expected, actual);
        Assert.Equal(1, attempts);
        Assert.Equal(0, delays);
    }

    [Fact]
    public async Task ExecuteAsync_CancellationInterruptsDelayAndPreventsNextAttempt()
    {
        var attempts = 0;
        var delayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var policy = CreatePolicy(
            delayAsync: async (_, cancellationToken) =>
            {
                delayStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            });

        var execution = policy.ExecuteAsync<int>(
            SqlServerDeadlockRetryComponent.ActionJournal,
            _ =>
            {
                attempts++;
                throw new SimulatedDeadlockException();
            },
            cancellation.Token);

        await delayStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task ExecuteAsync_RecordsPayloadFreeRetryMetric()
    {
        const string componentName = "action-journal";
        const SqlServerDeadlockRetryComponent component = SqlServerDeadlockRetryComponent.ActionJournal;
        var measurements = new ConcurrentQueue<(long Value, IReadOnlyDictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == "coding_agent.sql.deadlock.retries")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            var copiedTags = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags) copiedTags[tag.Key] = tag.Value;
            if (copiedTags.TryGetValue("component", out var value) &&
                string.Equals(value as string, componentName, StringComparison.Ordinal))
            {
                measurements.Enqueue((measurement, copiedTags));
            }
        });
        listener.Start();

        var attempts = 0;
        var policy = CreatePolicy(delayAsync: (_, _) => Task.CompletedTask);
        await policy.ExecuteAsync(
            component,
            _ =>
            {
                attempts++;
                if (attempts == 1) throw new SimulatedDeadlockException();
                return Task.CompletedTask;
            });
        listener.RecordObservableInstruments();

        var measurement = Assert.Single(measurements);
        Assert.Equal(1, measurement.Value);
        Assert.Equal(2, measurement.Tags.Count);
        Assert.Equal(componentName, measurement.Tags["component"]);
        Assert.Equal(2, measurement.Tags["attempt"]);
    }

    [Theory]
    [InlineData(AgentDiagnostics.SqlDeadlockRetryMetricName)]
    [InlineData(AgentDiagnostics.SqlDeadlockRetryDelayMetricName)]
    public async Task ExecuteAsync_HostileRetryMetricObserverCannotInterruptRetry(string metricName)
    {
        using var listener = CreateThrowingListener(metricName);
        var attempts = 0;
        var policy = CreatePolicy(delayAsync: (_, _) => Task.CompletedTask);

        var result = await policy.ExecuteAsync(
            SqlServerDeadlockRetryComponent.CommitRetentionReaper,
            _ =>
            {
                attempts++;
                if (attempts == 1) throw new SimulatedDeadlockException();
                return Task.FromResult("completed");
            });

        Assert.Equal("completed", result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ExecuteAsync_HostileExhaustionMetricObserverCannotReplaceTerminalDeadlock()
    {
        using var listener = CreateThrowingListener(AgentDiagnostics.SqlDeadlockExhaustionMetricName);
        var expected = new SimulatedDeadlockException();
        var attempts = 0;
        var policy = CreatePolicy(
            maximumAttempts: 2,
            delayAsync: (_, _) => Task.CompletedTask);

        var actual = await Assert.ThrowsAsync<SimulatedDeadlockException>(
            () => policy.ExecuteAsync<int>(
                SqlServerDeadlockRetryComponent.CommitRetentionReaper,
                _ =>
                {
                    attempts++;
                    throw expected;
                }));

        Assert.Same(expected, actual);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ExecuteAsync_RecordsBoundedPayloadFreeRetryDelayAndExhaustionMetrics()
    {
        const string componentName = "commit-retention-reaper";
        var counters = new ConcurrentQueue<(string Name, long Value, IReadOnlyDictionary<string, object?> Tags)>();
        var histograms = new ConcurrentQueue<(string Name, double Value, IReadOnlyDictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is AgentDiagnostics.SqlDeadlockRetryMetricName or
                    AgentDiagnostics.SqlDeadlockRetryDelayMetricName or
                    AgentDiagnostics.SqlDeadlockExhaustionMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            counters.Enqueue((instrument.Name, measurement, CopyTags(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            histograms.Enqueue((instrument.Name, measurement, CopyTags(tags))));
        listener.Start();

        var attempts = 0;
        var expected = new SimulatedDeadlockException();
        var policy = CreatePolicy(
            maximumAttempts: 2,
            initialDelay: TimeSpan.FromMilliseconds(25),
            maximumDelay: TimeSpan.FromMilliseconds(25),
            delayAsync: (_, _) => Task.CompletedTask);

        var actual = await Assert.ThrowsAsync<SimulatedDeadlockException>(
            () => policy.ExecuteAsync<int>(
                SqlServerDeadlockRetryComponent.CommitRetentionReaper,
                _ =>
                {
                    attempts++;
                    throw expected;
                }));

        Assert.Same(expected, actual);
        var retry = Assert.Single(counters, item => item.Name == AgentDiagnostics.SqlDeadlockRetryMetricName);
        var exhaustion = Assert.Single(counters, item => item.Name == AgentDiagnostics.SqlDeadlockExhaustionMetricName);
        var delay = Assert.Single(histograms, item => item.Name == AgentDiagnostics.SqlDeadlockRetryDelayMetricName);
        Assert.Equal(1, retry.Value);
        Assert.Equal(1, exhaustion.Value);
        Assert.Equal(25, delay.Value);
        AssertMetricTags(retry.Tags, componentName, 2);
        AssertMetricTags(delay.Tags, componentName, 2);
        AssertMetricTags(exhaustion.Tags, componentName, 2);
    }

    [Theory]
    [InlineData(null, 2, 1, false)]
    [InlineData("unknown", 2, 1, false)]
    [InlineData("action-journal", 1, 1, false)]
    [InlineData("action-journal", 11, 1, false)]
    [InlineData("action-journal", 2, -1, false)]
    [InlineData("action-journal", 2, 0, true)]
    public void TryRecordSqlDeadlockRetry_RejectsUnboundedDimensions(
        string? component,
        int attempt,
        int delayMilliseconds,
        bool expected)
    {
        Assert.Equal(
            expected,
            AgentDiagnostics.TryRecordSqlDeadlockRetry(
                component!,
                attempt,
                TimeSpan.FromMilliseconds(delayMilliseconds)));
    }

    [Theory]
    [InlineData(null, 1, false)]
    [InlineData("unknown", 1, false)]
    [InlineData("action-journal", 0, false)]
    [InlineData("action-journal", 11, false)]
    [InlineData("action-journal", 1, true)]
    [InlineData("commit-retention-reaper", 10, true)]
    public void TryRecordSqlDeadlockExhaustion_RejectsUnboundedDimensions(
        string? component,
        int attempt,
        bool expected)
    {
        Assert.Equal(
            expected,
            AgentDiagnostics.TryRecordSqlDeadlockExhaustion(component!, attempt));
    }

    private static string GetComponentName(SqlServerDeadlockRetryComponent component)
    {
        var method = typeof(SqlServerDeadlockRetryPolicy).GetMethod(
            "GetComponentName",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<string>(method.Invoke(null, [component]));
    }

    private static MeterListener CreateThrowingListener(string metricName)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == metricName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("hostile-metric-listener"));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("hostile-metric-listener"));
        listener.Start();
        return listener;
    }

    private static IReadOnlyDictionary<string, object?> CopyTags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copiedTags = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var tag in tags) copiedTags[tag.Key] = tag.Value;
        return copiedTags;
    }

    private static void AssertMetricTags(
        IReadOnlyDictionary<string, object?> tags,
        string component,
        int attempt)
    {
        Assert.Equal(2, tags.Count);
        Assert.Equal(component, tags["component"]);
        Assert.Equal(attempt, tags["attempt"]);
    }

    private static SqlServerDeadlockRetryPolicy CreatePolicy(
        int maximumAttempts = 4,
        TimeSpan? initialDelay = null,
        TimeSpan? maximumDelay = null,
        TimeSpan? maximumJitter = null,
        Func<TimeSpan, TimeSpan>? jitterFactory = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null) =>
        new(
            maximumAttempts,
            initialDelay ?? TimeSpan.FromMilliseconds(10),
            maximumDelay ?? TimeSpan.FromMilliseconds(100),
            maximumJitter ?? TimeSpan.Zero,
            jitterFactory ?? (_ => TimeSpan.Zero),
            delayAsync ?? Task.Delay,
            exception => exception is SimulatedDeadlockException);

    private sealed class SimulatedDeadlockException : Exception;
}


