using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Jobs;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class AgentSubmissionAdmissionGateTests
{
    [Fact]
    public async Task OpenState_AllowsAndCachesWithinTtl()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new MutableSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        using var gate = CreateGate(source, clock);

        Assert.True((await gate.CheckAsync()).CanSubmit);
        source.State = new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Frozen,
            2,
            clock.GetUtcNow().AddSeconds(1));

        Assert.True((await gate.CheckAsync()).CanSubmit);
        Assert.Equal(1, source.ReadCount);
    }

    [Fact]
    public async Task FrozenState_DeniesButIsHealthyAndValidAtStartup()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        using var gate = CreateGate(
            new MutableSource(new AgentSubmissionAdmissionState(
                AgentSubmissionAdmissionMode.Frozen,
                7,
                clock.GetUtcNow())),
            clock);

        var decision = await gate.CheckAsync();
        Assert.False(decision.CanSubmit);
        Assert.Equal(AgentSubmissionAdmissionOutcome.Frozen, decision.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(47), decision.RetryAfter);

        await new AgentSubmissionAdmissionStartupValidator(gate).StartAsync(CancellationToken.None);
        var health = await new AgentSubmissionAdmissionHealthCheck(gate)
            .CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Healthy, health.Status);
        Assert.DoesNotContain("Frozen", health.Description, StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<object?[]> InvalidStates()
    {
        yield return [null];
        yield return [new AgentSubmissionAdmissionState((AgentSubmissionAdmissionMode)99, 1, DateTimeOffset.UnixEpoch)];
        yield return [new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Open, 0, DateTimeOffset.UnixEpoch)];
        yield return [new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Open, -1, DateTimeOffset.UnixEpoch)];
        yield return [new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Open, 1, DateTimeOffset.MinValue)];
        yield return [new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Open, 1, DateTimeOffset.Parse("2026-08-22T00:01:01Z"))];
    }

    [Theory]
    [MemberData(nameof(InvalidStates))]
    public async Task InvalidState_FailsClosed(AgentSubmissionAdmissionState? state)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        using var gate = CreateGate(new MutableSource(state), clock);

        var decision = await gate.CheckAsync();

        Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, decision.Outcome);
        Assert.False(decision.CanSubmit);
    }

    [Fact]
    public async Task ExpiredOpenState_SourceFailureDoesNotUseStaleAllow()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new MutableSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        using var gate = CreateGate(source, clock);
        Assert.True((await gate.CheckAsync()).CanSubmit);

        clock.Advance(TimeSpan.FromSeconds(3));
        source.Error = new InvalidOperationException("operator=ticket-123 workspace=C:\\secret");
        var decision = await gate.CheckAsync();

        Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, decision.Outcome);
        Assert.False(decision.CanSubmit);
    }

    [Fact]
    public async Task ConcurrentRefresh_IsPhysicalSingleFlight()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new BlockingSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        using var gate = CreateGate(source, clock);

        var checks = Enumerable.Range(0, 32).Select(_ => gate.CheckAsync()).ToArray();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, source.ReadCount);
        source.Release.TrySetResult();

        var decisions = await Task.WhenAll(checks);
        Assert.All(decisions, decision => Assert.True(decision.CanSubmit));
        Assert.Equal(1, source.ReadCount);
    }

    [Fact]
    public async Task CancelledLeader_DoesNotCancelSharedPhysicalRefreshAndFollowerReceivesResult()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new BlockingSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        var deadline = new ManualDeadline();
        using var gate = CreateGate(source, clock, deadlineDelay: deadline.WaitAsync);
        using var cancellation = new CancellationTokenSource();

        var leader = gate.CheckAsync(cancellation.Token);
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leader);

        var follower = gate.CheckAsync();
        Assert.Equal(1, source.ReadCount);
        Assert.False(source.RefreshCancellation.IsCancellationRequested);
        source.Release.TrySetResult();

        Assert.True((await follower).CanSubmit);
        Assert.Equal(1, source.ReadCount);
        Assert.Equal(TimeSpan.FromSeconds(5), await deadline.Requested.Task);
    }

    [Fact]
    public async Task SynchronouslyBlockingSource_IsIsolatedAndStillReachesHardDeadline()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new SynchronouslyBlockingSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        var deadline = new ManualDeadline();
        using var gate = CreateGate(source, clock, deadlineDelay: deadline.WaitAsync);

        try
        {
            var check = Task.Run(() => gate.CheckAsync());
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TimeSpan.FromSeconds(5), await deadline.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            deadline.Fire();
            var decision = await check.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, decision.Outcome);
            Assert.True(gate.RefreshInFlight);
            Assert.Equal(1, source.ReadCount);
        }
        finally
        {
            source.Release.Set();
        }

        await WaitUntilAsync(() => !gate.RefreshInFlight);
    }

    [Fact]
    public async Task BlockingCancellationCallback_DoesNotDelayHardDeadlineDecision()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new BlockingCancellationCallbackSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        var deadline = new ManualDeadline();
        using var gate = CreateGate(source, clock, deadlineDelay: deadline.WaitAsync);

        var check = gate.CheckAsync();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        deadline.Fire();

        var decision = await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, decision.Outcome);
        await source.CancellationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(gate.RefreshInFlight);

        source.ReleaseCancellation.Set();
        source.ReleaseRead.TrySetResult();
        await WaitUntilAsync(() => !gate.RefreshInFlight);
    }

    [Fact]
    public async Task CoordinatorFailure_FailsClosedAndRetainsPhysicalSlotUntilSettlement()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new SynchronouslyBlockingSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        using var gate = CreateGate(
            source,
            clock,
            deadlineDelay: _ => throw new InvalidOperationException("simulated deadline failure"));

        try
        {
            var decision = await gate.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, decision.Outcome);
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(gate.RefreshInFlight);

            Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, (await gate.CheckAsync()).Outcome);
            Assert.Equal(1, source.ReadCount);
        }
        finally
        {
            source.Release.Set();
        }

        await WaitUntilAsync(() => !gate.RefreshInFlight);
    }

    [Fact]
    public async Task Dispose_RejectsNewChecksButAllowsOwnedRefreshToSettle()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new BlockingSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        var deadline = new ManualDeadline();
        var gate = CreateGate(source, clock, deadlineDelay: deadline.WaitAsync);

        try
        {
            var inFlight = gate.CheckAsync();
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            gate.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => gate.CheckAsync());
            Assert.False(source.RefreshCancellation.IsCancellationRequested);

            source.Release.TrySetResult();
            Assert.True((await inFlight.WaitAsync(TimeSpan.FromSeconds(5))).CanSubmit);
            await WaitUntilAsync(() => !gate.RefreshInFlight);
        }
        finally
        {
            source.Release.TrySetResult();
            gate.Dispose();
        }
    }

    [Fact]
    public async Task HardDeadline_CancelsCoordinatorTokenAndFailsClosed()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new CancellationAwareSource();
        var deadline = new ManualDeadline();
        using var gate = CreateGate(source, clock, deadlineDelay: deadline.WaitAsync);

        var check = gate.CheckAsync();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(5), await deadline.Requested.Task);
        deadline.Fire();

        var decision = await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, decision.Outcome);
        await source.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !gate.RefreshInFlight);
    }

    [Fact]
    public async Task NonCooperativeTimedOutRefresh_RetainsSlotAndDiscardsLateOpenResult()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var updatedAt = clock.GetUtcNow();
        var source = new NonCooperativeSequenceSource(
            new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Open, 1, updatedAt),
            new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Frozen, 1, updatedAt));
        var firstDeadline = new ManualDeadline();
        var laterDeadline = new ManualDeadline();
        var deadlineCallCount = 0;
        using var gate = CreateGate(
            source,
            clock,
            deadlineDelay: delay => Interlocked.Increment(ref deadlineCallCount) == 1
                ? firstDeadline.WaitAsync(delay)
                : laterDeadline.WaitAsync(delay));

        var first = gate.CheckAsync();
        await source.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        firstDeadline.Fire();
        Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, (await first).Outcome);
        Assert.True(gate.RefreshInFlight);

        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, (await gate.CheckAsync()).Outcome);
        Assert.Equal(1, source.ReadCount);
        Assert.True(gate.RefreshInFlight);

        source.ReleaseFirst.TrySetResult();
        await WaitUntilAsync(() => !gate.RefreshInFlight);

        var refreshed = await gate.CheckAsync();
        Assert.Equal(AgentSubmissionAdmissionOutcome.Frozen, refreshed.Outcome);
        Assert.Equal(2, source.ReadCount);
    }

    [Fact]
    public async Task CacheJitter_ShortensButNeverExtendsConfiguredMaximumTtl()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new MutableSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        var samples = new Queue<double>([1, 0, 0]);
        using var gate = CreateGate(
            source,
            clock,
            options => options.RefreshJitterRatio = 0.2,
            nextRandomDouble: () => samples.Dequeue());

        Assert.True((await gate.CheckAsync()).CanSubmit);
        source.State = new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Frozen,
            2,
            clock.GetUtcNow().AddSeconds(1));

        clock.Advance(TimeSpan.FromSeconds(1.6) - TimeSpan.FromTicks(1));
        Assert.True((await gate.CheckAsync()).CanSubmit);
        Assert.Equal(1, source.ReadCount);

        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(AgentSubmissionAdmissionOutcome.Frozen, (await gate.CheckAsync()).Outcome);
        Assert.Equal(2, source.ReadCount);

        source.State = new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            3,
            clock.GetUtcNow().AddSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(2) - TimeSpan.FromTicks(1));
        Assert.Equal(AgentSubmissionAdmissionOutcome.Frozen, (await gate.CheckAsync()).Outcome);
        Assert.Equal(2, source.ReadCount);

        clock.Advance(TimeSpan.FromTicks(1));
        Assert.True((await gate.CheckAsync()).CanSubmit);
        Assert.Equal(3, source.ReadCount);
    }

    [Fact]
    public async Task RefreshMetrics_ReportEffectiveDelayAndDeadlineAbandonmentWithoutTags()
    {
        var measurements = new ConcurrentQueue<MetricMeasurement>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentSubmissionAdmissionGate.MeterName &&
                instrument.Name is AgentSubmissionAdmissionGate.RefreshDelayMetricName or
                    AgentSubmissionAdmissionGate.RefreshAbandonmentMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new MetricMeasurement(instrument.Name, measurement, tags.Length)));
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new MetricMeasurement(instrument.Name, measurement, tags.Length)));
        listener.Start();

        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new NonCooperativeSequenceSource(
            new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Open, 1, clock.GetUtcNow()),
            new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Frozen, 2, clock.GetUtcNow()));
        var deadline = new ManualDeadline();
        using var gate = CreateGate(
            source,
            clock,
            options => options.RefreshJitterRatio = 0.2,
            nextRandomDouble: () => 1,
            deadlineDelay: deadline.WaitAsync);

        var check = gate.CheckAsync();
        await source.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        deadline.Fire();
        try
        {
            Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, (await check).Outcome);
            // Counters are cumulative/pull; histogram callbacks are asynchronously delivered.
            listener.RecordObservableInstruments();
            await WaitUntilAsync(() => measurements.Any(measurement =>
                measurement.Name == AgentSubmissionAdmissionGate.RefreshDelayMetricName));

            Assert.Contains(measurements, measurement =>
                measurement.Name == AgentSubmissionAdmissionGate.RefreshDelayMetricName &&
                measurement.Value == 1_600 &&
                measurement.TagCount == 0);
            Assert.Contains(measurements, measurement =>
                measurement.Name == AgentSubmissionAdmissionGate.RefreshAbandonmentMetricName &&
                measurement.Value == 1 &&
                measurement.TagCount == 0);
        }
        finally
        {
            source.ReleaseFirst.TrySetResult();
            await WaitUntilAsync(() => !gate.RefreshInFlight);
        }
    }

    [Fact]
    public async Task CurrentStateMetrics_ReportPhysicalRefreshLifecycleWithoutTags()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new NonCooperativeSequenceSource(
            new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Open, 1, clock.GetUtcNow()),
            new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Frozen, 2, clock.GetUtcNow()));
        var deadline = new ManualDeadline();
        using var gate = CreateGate(source, clock, deadlineDelay: deadline.WaitAsync);
        var measurements = new ConcurrentQueue<MetricMeasurement>();
        var instruments = new ConcurrentQueue<Instrument>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, gate.TelemetryMeter) &&
                instrument.Name is AgentSubmissionAdmissionGate.ActiveRefreshMetricName or
                    AgentSubmissionAdmissionGate.AbandonedRetainedRefreshMetricName)
            {
                instruments.Enqueue(instrument);
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new MetricMeasurement(instrument.Name, measurement, tags.Length)));
        listener.Start();

        var check = gate.CheckAsync();
        await source.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var active = ReadCurrentRefreshMetrics(listener, measurements);
        Assert.Equal(1, active[AgentSubmissionAdmissionGate.ActiveRefreshMetricName].Value);
        Assert.Equal(0, active[AgentSubmissionAdmissionGate.AbandonedRetainedRefreshMetricName].Value);

        deadline.Fire();
        Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, (await check).Outcome);

        var retained = ReadCurrentRefreshMetrics(listener, measurements);
        Assert.Equal(1, retained[AgentSubmissionAdmissionGate.ActiveRefreshMetricName].Value);
        Assert.Equal(1, retained[AgentSubmissionAdmissionGate.AbandonedRetainedRefreshMetricName].Value);

        source.ReleaseFirst.TrySetResult();
        await WaitUntilAsync(() => !gate.RefreshInFlight);

        var settled = ReadCurrentRefreshMetrics(listener, measurements);
        Assert.Equal(0, settled[AgentSubmissionAdmissionGate.ActiveRefreshMetricName].Value);
        Assert.Equal(0, settled[AgentSubmissionAdmissionGate.AbandonedRetainedRefreshMetricName].Value);
        Assert.All(instruments, instrument => Assert.IsType<ObservableUpDownCounter<long>>(instrument));
    }

    [Fact]
    public async Task CurrentStateMetricListenerFailure_DoesNotChangePhysicalRefreshStateOrDecision()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new BlockingSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        using var gate = CreateGate(source, clock);
        var measurements = new ConcurrentQueue<MetricMeasurement>();
        using var healthyListener = ListenForCurrentRefreshMetrics(gate.TelemetryMeter, measurements);
        using var throwingListener = new MeterListener();
        throwingListener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, gate.TelemetryMeter) &&
                instrument.Name is AgentSubmissionAdmissionGate.ActiveRefreshMetricName or
                    AgentSubmissionAdmissionGate.AbandonedRetainedRefreshMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        throwingListener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated submission admission observable listener failure"));
        throwingListener.Start();

        var check = gate.CheckAsync();
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            throwingListener.RecordObservableInstruments();
        }
        catch (Exception)
        {
            // A hostile in-process listener can fail its own collection but cannot mutate gate state.
        }

        var active = ReadCurrentRefreshMetrics(healthyListener, measurements);
        Assert.Equal(1, active[AgentSubmissionAdmissionGate.ActiveRefreshMetricName].Value);
        Assert.Equal(0, active[AgentSubmissionAdmissionGate.AbandonedRetainedRefreshMetricName].Value);

        source.Release.TrySetResult();
        Assert.True((await check).CanSubmit);
        await WaitUntilAsync(() => !gate.RefreshInFlight);

        var settled = ReadCurrentRefreshMetrics(healthyListener, measurements);
        Assert.Equal(0, settled[AgentSubmissionAdmissionGate.ActiveRefreshMetricName].Value);
        Assert.Equal(0, settled[AgentSubmissionAdmissionGate.AbandonedRetainedRefreshMetricName].Value);
    }

    [Fact]
    public async Task HostileMetricListener_DoesNotChangeDecisionOrCachePublication()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentSubmissionAdmissionGate.MeterName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated submission admission metric listener failure"));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("simulated submission admission metric listener failure"));
        listener.Start();

        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new MutableSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            1,
            clock.GetUtcNow()));
        using var gate = CreateGate(
            source,
            clock,
            options => options.RefreshJitterRatio = 0.2,
            nextRandomDouble: () => 0.5);

        var first = await gate.CheckAsync();
        var cached = await gate.CheckAsync();

        Assert.True(first.CanSubmit);
        Assert.Equal(first, cached);
        Assert.Equal(1, source.ReadCount);
    }

    [Fact]
    public async Task HostileLogger_DoesNotChangeUnavailableDecisionOrCachePublication()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new MutableSource(null)
        {
            Error = new InvalidOperationException("sensitive source payload")
        };
        using var gate = CreateGate(
            source,
            clock,
            logger: new ThrowingLogger<AgentSubmissionAdmissionGate>());

        var first = await gate.CheckAsync();
        var cached = await gate.CheckAsync();

        Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, first.Outcome);
        Assert.Equal(first, cached);
        Assert.Equal(1, source.ReadCount);
    }

    public static IEnumerable<object[]> RegressedStates()
    {
        var initial = DateTimeOffset.Parse("2026-08-22T00:00:00Z");
        yield return [new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Open, 9, initial)];
        yield return [new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Frozen, 10, initial)];
        yield return [new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Open, 10, initial.AddSeconds(1))];
        yield return [new AgentSubmissionAdmissionState(AgentSubmissionAdmissionMode.Frozen, 11, initial.AddSeconds(-1))];
    }

    [Theory]
    [MemberData(nameof(RegressedStates))]
    public async Task VersionOrTimestampRegression_FailsClosed(AgentSubmissionAdmissionState regressed)
    {
        var initial = DateTimeOffset.Parse("2026-08-22T00:00:00Z");
        var clock = new ManualTimeProvider(initial);
        var source = new MutableSource(new AgentSubmissionAdmissionState(
            AgentSubmissionAdmissionMode.Open,
            10,
            initial));
        using var gate = CreateGate(source, clock);
        Assert.True((await gate.CheckAsync()).CanSubmit);

        clock.Advance(TimeSpan.FromSeconds(3));
        source.State = regressed;
        var decision = await gate.CheckAsync();

        Assert.Equal(AgentSubmissionAdmissionOutcome.Unavailable, decision.Outcome);
    }

    [Fact]
    public async Task UnavailableState_FailsStartupAndReadinessWithoutLeakingSourceDetails()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-08-22T00:00:00Z"));
        var source = new MutableSource(null)
        {
            Error = new InvalidOperationException("operator=alice ticket=SEC-42 workspace=C:\\tenant")
        };
        using var gate = CreateGate(source, clock);
        var startup = new AgentSubmissionAdmissionStartupValidator(gate);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => startup.StartAsync(CancellationToken.None));
        Assert.Equal("Submission admission control is unavailable or invalid.", exception.Message);
        Assert.DoesNotContain("alice", exception.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SEC-42", exception.ToString(), StringComparison.OrdinalIgnoreCase);

        var health = await new AgentSubmissionAdmissionHealthCheck(gate)
            .CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, health.Status);
        Assert.DoesNotContain("alice", health.Description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SEC-42", health.Description, StringComparison.OrdinalIgnoreCase);
    }

    private static AgentSubmissionAdmissionGate CreateGate(
        IAgentSubmissionAdmissionStateSource source,
        TimeProvider clock,
        Action<AgentSubmissionAdmissionOptions>? configure = null,
        Func<double>? nextRandomDouble = null,
        Func<TimeSpan, Task>? deadlineDelay = null,
        ILogger<AgentSubmissionAdmissionGate>? logger = null)
    {
        var options = new AgentSubmissionAdmissionOptions
        {
            CacheTtlMilliseconds = 2_000,
            RefreshJitterRatio = 0,
            QueryTimeoutSeconds = 3,
            RefreshTimeoutSeconds = 5,
            RetryAfterSeconds = 47,
            MaxFutureClockSkewSeconds = 30
        };
        configure?.Invoke(options);
        return new AgentSubmissionAdmissionGate(
            source,
            options,
            clock,
            logger ?? NullLogger<AgentSubmissionAdmissionGate>.Instance,
            nextRandomDouble ?? (() => 0),
            deadlineDelay ?? (delay => Task.Delay(delay)));
    }

    private static MeterListener ListenForCurrentRefreshMetrics(
        Meter meter,
        ConcurrentQueue<MetricMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, meter) &&
                instrument.Name is AgentSubmissionAdmissionGate.ActiveRefreshMetricName or
                    AgentSubmissionAdmissionGate.AbandonedRetainedRefreshMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new MetricMeasurement(instrument.Name, measurement, tags.Length)));
        listener.Start();
        return listener;
    }

    private static IReadOnlyDictionary<string, MetricMeasurement> ReadCurrentRefreshMetrics(
        MeterListener listener,
        ConcurrentQueue<MetricMeasurement> measurements)
    {
        measurements.Clear();
        listener.RecordObservableInstruments();
        var snapshot = measurements.ToArray();
        Assert.Equal(2, snapshot.Length);
        Assert.All(snapshot, measurement => Assert.Equal(0, measurement.TagCount));
        return snapshot.ToDictionary(measurement => measurement.Name, StringComparer.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var timeout = Stopwatch.StartNew();
        while (!predicate())
        {
            if (timeout.Elapsed >= TimeSpan.FromSeconds(5))
                throw new TimeoutException("Condition did not become true within the test deadline.");
            await Task.Yield();
        }
    }

    private sealed class MutableSource(AgentSubmissionAdmissionState? state)
        : IAgentSubmissionAdmissionStateSource
    {
        public AgentSubmissionAdmissionState? State { get; set; } = state;
        public Exception? Error { get; set; }
        public int ReadCount { get; private set; }

        public Task<AgentSubmissionAdmissionState?> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCount++;
            return Error is null
                ? Task.FromResult(State)
                : Task.FromException<AgentSubmissionAdmissionState?>(Error);
        }
    }

    private sealed class BlockingSource(AgentSubmissionAdmissionState state)
        : IAgentSubmissionAdmissionStateSource
    {
        private readonly AgentSubmissionAdmissionState _state = state;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken RefreshCancellation { get; private set; }
        public int ReadCount { get; private set; }

        public async Task<AgentSubmissionAdmissionState?> ReadAsync(CancellationToken cancellationToken = default)
        {
            RefreshCancellation = cancellationToken;
            ReadCount++;
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return _state;
        }
    }

    private sealed class SynchronouslyBlockingSource(AgentSubmissionAdmissionState state)
        : IAgentSubmissionAdmissionStateSource
    {
        private readonly AgentSubmissionAdmissionState _state = state;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(initialState: false);
        public int ReadCount { get; private set; }

        public Task<AgentSubmissionAdmissionState?> ReadAsync(CancellationToken cancellationToken = default)
        {
            ReadCount++;
            Started.TrySetResult();
            Release.Wait();
            return Task.FromResult<AgentSubmissionAdmissionState?>(_state);
        }
    }

    private sealed class BlockingCancellationCallbackSource(AgentSubmissionAdmissionState state)
        : IAgentSubmissionAdmissionStateSource
    {
        private readonly AgentSubmissionAdmissionState _state = state;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim ReleaseCancellation { get; } = new(initialState: false);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AgentSubmissionAdmissionState?> ReadAsync(CancellationToken cancellationToken = default)
        {
            using var registration = cancellationToken.Register(() =>
            {
                CancellationStarted.TrySetResult();
                ReleaseCancellation.Wait();
            });
            Started.TrySetResult();
            await ReleaseRead.Task;
            return _state;
        }
    }

    private sealed class CancellationAwareSource : IAgentSubmissionAdmissionStateSource
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AgentSubmissionAdmissionState?> ReadAsync(CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
            return null;
        }
    }

    private sealed class NonCooperativeSequenceSource(
        AgentSubmissionAdmissionState first,
        AgentSubmissionAdmissionState second) : IAgentSubmissionAdmissionStateSource
    {
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCount { get; private set; }

        public async Task<AgentSubmissionAdmissionState?> ReadAsync(CancellationToken cancellationToken = default)
        {
            var read = ++ReadCount;
            if (read == 1)
            {
                FirstStarted.TrySetResult();
                await ReleaseFirst.Task;
                return first;
            }
            return second;
        }
    }

    private sealed class ManualDeadline
    {
        private readonly TaskCompletionSource _fired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TimeSpan> Requested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitAsync(TimeSpan delay)
        {
            Requested.TrySetResult(delay);
            return _fired.Task;
        }

        public void Fire() => _fired.TrySetResult();
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        private long _timestamp;

        public override DateTimeOffset GetUtcNow() => _utcNow;
        public override long GetTimestamp() => _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan duration)
        {
            _utcNow += duration;
            _timestamp = checked(_timestamp + duration.Ticks);
        }
    }

    private sealed class ThrowingLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("simulated submission admission logger failure");
    }

    private sealed record MetricMeasurement(string Name, double Value, int TagCount);
}
