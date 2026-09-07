using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

public sealed class AgentReadinessCoordinatorTests
{
    private static readonly DateTimeOffset TestNow =
        DateTimeOffset.Parse("2026-08-22T00:00:00Z");

    [Fact]
    public async Task ConcurrentCallers_ShareOnePhysicalAggregate()
    {
        var runner = new BlockingRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync);

        var callers = Enumerable.Range(0, 32)
            .Select(_ => coordinator.CheckAsync())
            .ToArray();
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, runner.ExecutionCount);
        runner.Release.TrySetResult(HealthyReport());
        var reports = await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.All(reports, report => Assert.Equal(HealthStatus.Healthy, report.Status));
        Assert.Equal(1, runner.ExecutionCount);
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
    }

    [Fact]
    public async Task WaiterCapacity_RejectsExcessWithoutStartingAnotherPhysicalAggregate()
    {
        var runner = new BlockingRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync, maximumConcurrentWaiters: 2);
        var measurements = new ConcurrentQueue<MetricMeasurement>();
        using var listener = ListenForRejectedWaiters(coordinator.TelemetryMeter, measurements);

        var first = coordinator.CheckAsync();
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = coordinator.CheckAsync();
        await WaitUntilAsync(() => coordinator.ActiveWaiterCount == 2);

        var rejected = await coordinator.CheckAsync().WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(HealthStatus.Unhealthy, rejected.Status);
        var entry = rejected.Entries["readiness-coordinator"];
        Assert.Equal(AgentReadinessCoordinator.WaiterCapacityDescription, entry.Description);
        Assert.Null(entry.Exception);
        Assert.Empty(entry.Data);
        Assert.Equal(1, runner.ExecutionCount);
        Assert.True(coordinator.ExecutionInFlight);
        Assert.Equal(2, coordinator.ActiveWaiterCount);
        await WaitUntilAsync(() => !measurements.IsEmpty);
        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentReadinessCoordinator.RejectedWaiterMetricName &&
            measurement.Value == 1 &&
            measurement.TagCount == 0);

        runner.Release.TrySetResult(HealthyReport());
        var accepted = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(accepted, report => Assert.Equal(HealthStatus.Healthy, report.Status));
        Assert.Equal(0, coordinator.ActiveWaiterCount);
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
    }

    [Fact]
    public async Task CallerCancellation_ReleasesWaiterCapacityWithoutCancellingSharedAggregate()
    {
        var runner = new BlockingRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync, maximumConcurrentWaiters: 1);
        using var callerCancellation = new CancellationTokenSource();

        var cancelled = coordinator.CheckAsync(callerCancellation.Token);
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, coordinator.ActiveWaiterCount);
        var rejected = await coordinator.CheckAsync();
        Assert.Equal(AgentReadinessCoordinator.WaiterCapacityDescription,
            rejected.Entries["readiness-coordinator"].Description);

        callerCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await WaitUntilAsync(() => coordinator.ActiveWaiterCount == 0);

        var replacement = coordinator.CheckAsync();
        await WaitUntilAsync(() => coordinator.ActiveWaiterCount == 1);
        Assert.Equal(1, runner.ExecutionCount);
        Assert.False(runner.ObservedCancellationToken.IsCancellationRequested);

        runner.Release.TrySetResult(HealthyReport());
        Assert.Equal(HealthStatus.Healthy, (await replacement).Status);
        Assert.Equal(0, coordinator.ActiveWaiterCount);
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
    }

    [Fact]
    public async Task ReadyEndpoint_WaiterCapacityReturnsFixedLowSensitivity503()
    {
        var runner = new BlockingRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync, maximumConcurrentWaiters: 1);
        using var factory = CreateFactory(coordinator);
        using var client = factory.CreateClient();

        var retained = coordinator.CheckAsync();
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var response = await client.GetAsync("/health/ready").WaitAsync(TimeSpan.FromSeconds(2));
        var payload = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var document = JsonDocument.Parse(payload);
        var entry = document.RootElement.GetProperty("checks").GetProperty("readiness-coordinator");
        Assert.Equal("Unhealthy", entry.GetProperty("status").GetString());
        Assert.Equal(AgentReadinessCoordinator.WaiterCapacityDescription,
            entry.GetProperty("description").GetString());
        Assert.DoesNotContain("capacity=", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("maximum", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("exception", payload, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, runner.ExecutionCount);

        runner.Release.TrySetResult(HealthyReport());
        Assert.Equal(HealthStatus.Healthy, (await retained).Status);
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
    }

    [Fact]
    public async Task SynchronouslyBlockingRunner_IsolatedAndDeadlineFailsClosed()
    {
        var runner = new SynchronouslyBlockingRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync);

        try
        {
            var pending = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromSeconds(6));

            var stopwatch = Stopwatch.StartNew();
            deadline.Fire();
            var report = await pending.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(HealthStatus.Unhealthy, report.Status);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
            Assert.Equal(
                "Readiness aggregate exceeded the application deadline.",
                report.Entries["readiness-coordinator"].Description);
        }
        finally
        {
            runner.Release.Set();
        }

        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
    }

    [Fact]
    public async Task DeadlineRetainsNonCooperativeExecutionUntilSettlement()
    {
        var runner = new BlockingRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync);
        var measurements = new ConcurrentQueue<MetricMeasurement>();
        using var listener = ListenForCurrentExecutionMetrics(coordinator.TelemetryMeter, measurements);

        var pending = coordinator.CheckAsync();
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        AssertCurrentMetrics(listener, measurements, active: 1, abandonedRetained: 0, activeWaiters: 1);

        clock.Advance(TimeSpan.FromSeconds(6));
        deadline.Fire();
        var report = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.True(coordinator.ExecutionInFlight);
        AssertCurrentMetrics(listener, measurements, active: 1, abandonedRetained: 1);

        var shared = await coordinator.CheckAsync().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(HealthStatus.Unhealthy, shared.Status);
        Assert.Equal(1, runner.ExecutionCount);

        runner.Release.TrySetResult(HealthyReport());
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
        AssertCurrentMetrics(listener, measurements, active: 0, abandonedRetained: 0);
    }

    [Fact]
    public async Task CallerCancellation_CancelsOnlyThatWaiter()
    {
        var runner = new BlockingRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync);

        var owner = coordinator.CheckAsync();
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var callerCancellation = new CancellationTokenSource();
        var cancelledWaiter = coordinator.CheckAsync(callerCancellation.Token);
        callerCancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);
        Assert.False(runner.ObservedCancellationToken.IsCancellationRequested);
        Assert.Equal(1, runner.ExecutionCount);

        runner.Release.TrySetResult(HealthyReport());
        Assert.Equal(HealthStatus.Healthy, (await owner).Status);
    }

    [Fact]
    public async Task ApplicationStoppingBeforeCheck_FailsClosedWithoutPhysicalAggregate()
    {
        var runner = new CountingHealthyRunner();
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        using var coordinator = CreateCoordinator(
            runner,
            new ManualTimeProvider(TestNow),
            _ => Task.Delay(Timeout.InfiniteTimeSpan),
            stopping.Token);

        var report = await coordinator.CheckAsync();
        var entry = report.Entries["readiness-coordinator"];

        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.Equal(AgentReadinessCoordinator.ApplicationStoppingDescription, entry.Description);
        Assert.Null(entry.Exception);
        Assert.Equal(0, runner.ExecutionCount);
        Assert.False(coordinator.ExecutionInFlight);
    }

    [Fact]
    public async Task ApplicationStopping_PublishesFinalUnhealthyAndRetainsPhysicalSlotUntilSettlement()
    {
        var runner = new BlockingRunner();
        var deadline = new ManualDeadline();
        using var stopping = new CancellationTokenSource();
        using var coordinator = CreateCoordinator(
            runner,
            new ManualTimeProvider(TestNow),
            deadline.WaitAsync,
            stopping.Token);

        var pending = coordinator.CheckAsync();
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        stopping.Cancel();
        var stopped = await pending.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(HealthStatus.Unhealthy, stopped.Status);
        Assert.Equal(
            AgentReadinessCoordinator.ApplicationStoppingDescription,
            stopped.Entries["readiness-coordinator"].Description);
        await WaitUntilAsync(() => runner.ObservedCancellationToken.IsCancellationRequested);
        Assert.True(coordinator.ExecutionInFlight);
        Assert.Equal(1, runner.ExecutionCount);

        var shared = await coordinator.CheckAsync().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(HealthStatus.Unhealthy, shared.Status);
        Assert.Equal(
            AgentReadinessCoordinator.ApplicationStoppingDescription,
            shared.Entries["readiness-coordinator"].Description);
        Assert.Equal(1, runner.ExecutionCount);

        runner.Release.TrySetResult(HealthyReport());
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);

        var afterSettlement = await coordinator.CheckAsync();
        Assert.Equal(HealthStatus.Unhealthy, afterSettlement.Status);
        Assert.Equal(
            AgentReadinessCoordinator.ApplicationStoppingDescription,
            afterSettlement.Entries["readiness-coordinator"].Description);
        Assert.Equal(1, runner.ExecutionCount);
    }

    [Fact]
    public async Task ApplicationStopping_DoesNotOverrideCallerCancellation()
    {
        var runner = new CountingHealthyRunner();
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        using var coordinator = CreateCoordinator(
            runner,
            new ManualTimeProvider(TestNow),
            _ => Task.Delay(Timeout.InfiniteTimeSpan),
            stopping.Token);
        using var callerCancellation = new CancellationTokenSource();
        callerCancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.CheckAsync(callerCancellation.Token));
        Assert.Equal(0, runner.ExecutionCount);
    }
    [Fact]
    public async Task LateHealthyReport_IsDiscardedAndNextSettledFlightCanRecover()
    {
        var runner = new SequencedRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync);

        var first = coordinator.CheckAsync();
        await runner.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(6));
        deadline.Fire();

        Assert.Equal(HealthStatus.Unhealthy, (await first).Status);
        runner.ReleaseFirst.TrySetResult(HealthyReport());
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
        deadline.Reset();

        Assert.Equal(HealthStatus.Healthy, (await coordinator.CheckAsync()).Status);
        Assert.Equal(2, runner.ExecutionCount);
    }

    [Fact]
    public async Task RunnerFailure_IsFixedAndFailClosed()
    {
        using var coordinator = CreateCoordinator(
            new ThrowingRunner(new InvalidOperationException("tenant=alice token=secret")),
            new ManualTimeProvider(TestNow),
            _ => Task.Delay(Timeout.InfiniteTimeSpan));

        var report = await coordinator.CheckAsync();
        var entry = report.Entries["readiness-coordinator"];

        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.Equal("Readiness aggregate failed closed.", entry.Description);
        Assert.DoesNotContain("alice", entry.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Null(entry.Exception);
    }

    [Fact]
    public async Task ClockFailure_FailsClosedWithoutStartingPhysicalAggregate()
    {
        var runner = new CountingHealthyRunner();
        using var coordinator = CreateCoordinator(
            runner,
            new ThrowingTimeProvider(),
            _ => Task.Delay(Timeout.InfiniteTimeSpan));

        var report = await coordinator.CheckAsync();

        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.Equal(0, runner.ExecutionCount);
    }

    [Fact]
    public async Task DeadlineSourceFailure_FailsClosed()
    {
        var runner = new BlockingRunner();
        using var coordinator = CreateCoordinator(
            runner,
            new ManualTimeProvider(TestNow),
            _ => throw new InvalidOperationException("simulated deadline source failure"));

        var report = await coordinator.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.Equal(
            "Readiness aggregate failed closed.",
            report.Entries["readiness-coordinator"].Description);

        runner.Release.TrySetResult(HealthyReport());
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
    }

    [Fact]
    public async Task CancellationCallbackFailure_DoesNotBlockDeadlineResult()
    {
        var runner = new ThrowingCancellationCallbackRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync);

        var pending = coordinator.CheckAsync();
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(6));
        deadline.Fire();

        var report = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.Equal(
            "Readiness aggregate exceeded the application deadline.",
            report.Entries["readiness-coordinator"].Description);

        runner.Release.TrySetResult();
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
    }

    [Fact]
    public async Task HostileLoggerAndMeterListener_DoNotChangeHealthyDecision()
    {
        using var coordinator = new AgentReadinessCoordinator(
            new CountingHealthyRunner(),
            ValidOptions(),
            new ManualTimeProvider(TestNow),
            new ThrowingLogger<AgentReadinessCoordinator>(),
            _ => Task.Delay(Timeout.InfiniteTimeSpan));
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, coordinator.TelemetryMeter))
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("hostile long observer"));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("hostile double observer"));
        listener.Start();

        var report = await coordinator.CheckAsync();

        Assert.Equal(HealthStatus.Healthy, report.Status);
    }

    [Fact]
    public async Task ReadyEndpoint_DeadlineReturns503WithFixedRedactedPayload()
    {
        var runner = new BlockingRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync);
        using var factory = CreateFactory(coordinator);
        using var client = factory.CreateClient();

        var pending = client.GetAsync("/health/ready");
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(6));
        deadline.Fire();
        using var response = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        var payload = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(payload);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", document.RootElement.GetProperty("status").GetString());
        var entry = document.RootElement
            .GetProperty("checks")
            .GetProperty("readiness-coordinator");
        Assert.Equal("Unhealthy", entry.GetProperty("status").GetString());
        Assert.Equal(
            "Readiness aggregate exceeded the application deadline.",
            entry.GetProperty("description").GetString());
        Assert.DoesNotContain("exception", payload, StringComparison.OrdinalIgnoreCase);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Contains(
            "no-transform",
            string.Join(",", response.Headers.GetValues("Cache-Control")),
            StringComparison.OrdinalIgnoreCase);

        runner.Release.TrySetResult(HealthyReport());
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
    }

    [Fact]
    public async Task ReadyEndpoint_ApplicationStoppingReturns503WithFixedRedactedPayload()
    {
        var runner = new BlockingRunner();
        var deadline = new ManualDeadline();
        using var stopping = new CancellationTokenSource();
        using var coordinator = CreateCoordinator(
            runner,
            new ManualTimeProvider(TestNow),
            deadline.WaitAsync,
            stopping.Token);
        using var factory = CreateFactory(coordinator);
        using var client = factory.CreateClient();

        var pending = client.GetAsync("/health/ready");
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stopping.Cancel();
        using var response = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        var payload = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(payload);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", document.RootElement.GetProperty("status").GetString());
        var entry = document.RootElement
            .GetProperty("checks")
            .GetProperty("readiness-coordinator");
        Assert.Equal("Unhealthy", entry.GetProperty("status").GetString());
        Assert.Equal(
            AgentReadinessCoordinator.ApplicationStoppingDescription,
            entry.GetProperty("description").GetString());
        Assert.DoesNotContain("exception", payload, StringComparison.OrdinalIgnoreCase);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Contains(
            "no-transform",
            string.Join(",", response.Headers.GetValues("Cache-Control")),
            StringComparison.OrdinalIgnoreCase);
        Assert.True(coordinator.ExecutionInFlight);
        Assert.Equal(1, runner.ExecutionCount);

        runner.Release.TrySetResult(HealthyReport());
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
    }
    [Fact]
    public async Task LiveEndpoint_RemainsHealthyWhileReadinessExecutionIsRetained()
    {
        var runner = new BlockingRunner();
        var deadline = new ManualDeadline();
        var clock = new ManualTimeProvider(TestNow);
        using var coordinator = CreateCoordinator(runner, clock, deadline.WaitAsync);
        using var factory = CreateFactory(coordinator);
        using var client = factory.CreateClient();

        var pending = client.GetAsync("/health/ready");
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(6));
        deadline.Fire();
        using var ready = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.True(coordinator.ExecutionInFlight);
        using var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(1, runner.ExecutionCount);

        runner.Release.TrySetResult(HealthyReport());
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
    }

    [Fact]
    public async Task ReadyEndpoint_DegradedReportReturns503()
    {
        using var coordinator = CreateCoordinator(
            new FixedReportRunner(DegradedReport()),
            new ManualTimeProvider(TestNow),
            _ => Task.Delay(Timeout.InfiniteTimeSpan));
        using var factory = CreateFactory(coordinator);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("5")]
    [InlineData("61")]
    public void HostRejectsOutOfRangeHardDeadline(string configuredValue)
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("AgentReadiness:HardDeadlineSeconds", configuredValue));

        var exception = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains(
            "AgentReadiness:HardDeadlineSeconds must be between 6 and 60",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1025")]
    public void HostRejectsOutOfRangeMaximumConcurrentWaiters(string configuredValue)
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("AgentReadiness:MaximumConcurrentWaiters", configuredValue));

        var exception = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains(
            "AgentReadiness:MaximumConcurrentWaiters must be between 1 and 1024",
            exception.Message,
            StringComparison.Ordinal);
    }

    private static AgentReadinessCoordinator CreateCoordinator(
        IAgentReadinessCheckRunner runner,
        TimeProvider clock,
        Func<TimeSpan, Task> deadlineDelay,
        CancellationToken applicationStopping = default,
        int maximumConcurrentWaiters = AgentReadinessOptions.ProductionMaximumConcurrentWaiters) =>
        new(
            runner,
            ValidOptions(maximumConcurrentWaiters),
            clock,
            NullLogger<AgentReadinessCoordinator>.Instance,
            deadlineDelay,
            applicationStopping);

    private static AgentReadinessOptions ValidOptions(
        int maximumConcurrentWaiters = AgentReadinessOptions.ProductionMaximumConcurrentWaiters) => new()
        {
            HardDeadlineSeconds = AgentReadinessOptions.ProductionHardDeadlineSeconds,
            MaximumConcurrentWaiters = maximumConcurrentWaiters
        };

    private static WebApplicationFactory<Program> CreateFactory(
        AgentReadinessCoordinator coordinator) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<AgentReadinessCoordinator>();
                services.AddSingleton(coordinator);
            }));

    private static HealthReport HealthyReport() => Report(HealthStatus.Healthy);

    private static HealthReport DegradedReport() => Report(HealthStatus.Degraded);

    private static HealthReport Report(HealthStatus status)
    {
        var entries = new Dictionary<string, HealthReportEntry>(StringComparer.Ordinal)
        {
            ["dependency"] = new HealthReportEntry(
                status,
                status == HealthStatus.Healthy ? "Dependency is healthy." : "Dependency is degraded.",
                TimeSpan.FromMilliseconds(10),
                exception: null,
                data: new Dictionary<string, object>(),
                tags: ["ready"])
        };
        return new HealthReport(entries, status, TimeSpan.FromMilliseconds(10));
    }

    private static MeterListener ListenForCurrentExecutionMetrics(
        Meter meter,
        ConcurrentQueue<MetricMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, meter) &&
                instrument.Name is AgentReadinessCoordinator.ActiveExecutionMetricName or
                    AgentReadinessCoordinator.AbandonedRetainedExecutionMetricName or
                    AgentReadinessCoordinator.ActiveWaiterMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new MetricMeasurement(instrument.Name, measurement, tags.Length)));
        listener.Start();
        return listener;
    }

    private static void AssertCurrentMetrics(
        MeterListener listener,
        ConcurrentQueue<MetricMeasurement> measurements,
        long active,
        long abandonedRetained,
        long activeWaiters = 0)
    {
        measurements.Clear();
        listener.RecordObservableInstruments();
        var snapshot = measurements.ToArray();
        Assert.Equal(3, snapshot.Length);
        Assert.All(snapshot, measurement => Assert.Equal(0, measurement.TagCount));
        var byName = snapshot.ToDictionary(measurement => measurement.Name, StringComparer.Ordinal);
        Assert.Equal(active, byName[AgentReadinessCoordinator.ActiveExecutionMetricName].Value);
        Assert.Equal(
            abandonedRetained,
            byName[AgentReadinessCoordinator.AbandonedRetainedExecutionMetricName].Value);
        Assert.Equal(activeWaiters, byName[AgentReadinessCoordinator.ActiveWaiterMetricName].Value);
    }

    private static MeterListener ListenForRejectedWaiters(
        Meter meter,
        ConcurrentQueue<MetricMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, meter) &&
                instrument.Name == AgentReadinessCoordinator.RejectedWaiterMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new MetricMeasurement(instrument.Name, measurement, tags.Length)));
        listener.Start();
        return listener;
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

    private sealed class BlockingRunner : IAgentReadinessCheckRunner
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HealthReport> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ExecutionCount { get; private set; }
        public CancellationToken ObservedCancellationToken { get; private set; }

        public async Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            ExecutionCount++;
            ObservedCancellationToken = cancellationToken;
            Started.TrySetResult();
            return await Release.Task;
        }
    }

    private sealed class SynchronouslyBlockingRunner : IAgentReadinessCheckRunner
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(initialState: false);

        public Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            Release.Wait();
            return Task.FromResult(HealthyReport());
        }
    }

    private sealed class SequencedRunner : IAgentReadinessCheckRunner
    {
        public TaskCompletionSource FirstStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HealthReport> ReleaseFirst { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ExecutionCount { get; private set; }

        public async Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            var current = ++ExecutionCount;
            if (current == 1)
            {
                FirstStarted.TrySetResult();
                return await ReleaseFirst.Task;
            }

            return HealthyReport();
        }
    }

    private sealed class CountingHealthyRunner : IAgentReadinessCheckRunner
    {
        public int ExecutionCount { get; private set; }

        public Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            ExecutionCount++;
            return Task.FromResult(HealthyReport());
        }
    }

    private sealed class FixedReportRunner(HealthReport report) : IAgentReadinessCheckRunner
    {
        public Task<HealthReport> CheckAsync(CancellationToken cancellationToken) =>
            Task.FromResult(report);
    }

    private sealed class ThrowingRunner(Exception exception) : IAgentReadinessCheckRunner
    {
        public Task<HealthReport> CheckAsync(CancellationToken cancellationToken) =>
            Task.FromException<HealthReport>(exception);
    }

    private sealed class ThrowingCancellationCallbackRunner : IAgentReadinessCheckRunner
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() =>
                throw new InvalidOperationException("tenant=alice callback=secret"));
            Started.TrySetResult();
            await Release.Task;
            return HealthyReport();
        }
    }

    private sealed class ManualDeadline
    {
        private TaskCompletionSource _fired =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TimeSpan> Requested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitAsync(TimeSpan delay)
        {
            Requested.TrySetResult(delay);
            return _fired.Task;
        }

        public void Fire() => _fired.TrySetResult();

        public void Reset() =>
            _fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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

    private sealed class ThrowingTimeProvider : TimeProvider
    {
        public override long GetTimestamp() =>
            throw new InvalidOperationException("simulated readiness clock failure");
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
            throw new InvalidOperationException("simulated readiness logger failure");
    }

    private sealed record MetricMeasurement(string Name, long Value, int TagCount);
}

