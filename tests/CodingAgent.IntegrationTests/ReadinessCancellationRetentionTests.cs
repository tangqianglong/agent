using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

public sealed class ReadinessCancellationRetentionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BlockedCallback_PhysicalSettlementCannotReleaseFlight(
        bool callbackThrows,
        bool physicalThrows)
    {
        using var runner = new CallbackRunner(callbackThrows, physicalThrows);
        var deadline = new ManualDeadline();
        using var coordinator = CreateCoordinator(runner, deadline.WaitAsync);
        var physical = new ConcurrentDictionary<string, long>();
        using var listener = Listen(coordinator, physical);
        try
        {
            var request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            deadline.Fire();
            var failed = await request.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HealthStatus.Unhealthy, failed.Status);
            Assert.Equal("Readiness aggregate exceeded the application deadline.",
                failed.Entries["readiness-coordinator"].Description);
            await runner.CallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            runner.ReleasePhysical.TrySetResult();
            await WaitUntilAsync(() =>
            {
                listener.RecordObservableInstruments();
                return physical.GetValueOrDefault(AgentReadinessCoordinator.ActiveExecutionMetricName, -1) == 0;
            });
            // The physical gauge is zero before the old implementation clears the slot. Allow its
            // finally continuation to run, then exercise real new admissions, not a mock slot flag.
            await Task.Delay(100);
            var reports = await Task.WhenAll(Enumerable.Range(0, 128)
                .Select(_ => coordinator.CheckAsync())).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, runner.ExecutionCount);
            Assert.True(coordinator.ExecutionInFlight);
            Assert.All(reports, report => Assert.Same(failed, report));
            Assert.Equal(0, coordinator.ActiveWaiterCount);
            Assert.False(runner.CallbackExited.Task.IsCompleted);

            runner.ReleaseCallback.Set();
            await runner.CallbackExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
            deadline.Reset();
            Assert.Equal(HealthStatus.Healthy,
                (await coordinator.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5))).Status);
            await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
            Assert.Equal(2, runner.ExecutionCount);
        }
        finally
        {
            runner.ReleasePhysical.TrySetResult();
            runner.ReleaseCallback.Set();
            await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
            if (runner.CallbackStarted.Task.IsCompleted)
                await runner.CallbackExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadlineSourceFault_RetainsCallbackAfterPhysicalSettlement(bool callbackThrows)
    {
        using var runner = new CallbackRunner(callbackThrows);
        var deadline = new ManualDeadline();
        using var coordinator = CreateCoordinator(runner, deadline.WaitAsync);
        var values = new ConcurrentDictionary<string, long>();
        using var listener = Listen(coordinator, values);
        try
        {
            var request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            deadline.Fail();
            var failed = await request.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Readiness aggregate failed closed.", failed.Entries["readiness-coordinator"].Description);
            await runner.CallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            runner.ReleasePhysical.TrySetResult();
            await AwaitMetricsAsync(listener, values, active: 0, retained: 1);
            for (var i = 0; i < 64; i++)
                Assert.Same(failed, await coordinator.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, runner.ExecutionCount);
            Assert.True(coordinator.ExecutionInFlight);
            Assert.Equal(0, coordinator.ActiveWaiterCount);
        }
        finally
        {
            runner.ReleasePhysical.TrySetResult();
            runner.ReleaseCallback.Set();
            await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
        }
        deadline.Reset();
        Assert.Equal(HealthStatus.Healthy, (await coordinator.CheckAsync()).Status);
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
        await AwaitMetricsAsync(listener, values, active: 0, retained: 0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Stopping_RepeatedSignalCannotReplaceFirstPendingCancellationTask(
        bool physicalSettlesFirst,
        bool callbackThrows)
    {
        using var runner = new CallbackRunner(callbackThrows);
        var deadline = new ManualDeadline();
        using var stopping = new CancellationTokenSource();
        using var coordinator = CreateCoordinator(runner, deadline.WaitAsync, stopping.Token);
        var values = new ConcurrentDictionary<string, long>();
        using var listener = Listen(coordinator, values);
        try
        {
            var request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            deadline.Fire();
            Assert.Equal(HealthStatus.Unhealthy, (await request.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            await runner.CallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (physicalSettlesFirst)
            {
                runner.ReleasePhysical.TrySetResult();
                await AwaitMetricsAsync(listener, values, active: 0, retained: 1);
            }
            // The host's own callback must finish even while the runner cancellation callback blocks.
            await stopping.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5));
            runner.ReleasePhysical.TrySetResult();
            await AwaitMetricsAsync(listener, values, active: 0, retained: 1);
            Assert.True(coordinator.ExecutionInFlight);
            for (var i = 0; i < 64; i++)
            {
                var report = await coordinator.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(HealthStatus.Unhealthy, report.Status);
                Assert.Equal(AgentReadinessCoordinator.ApplicationStoppingDescription,
                    report.Entries["readiness-coordinator"].Description);
            }
            Assert.Equal(1, runner.ExecutionCount);
            Assert.Equal(0, coordinator.ActiveWaiterCount);
            Assert.False(runner.CallbackExited.Task.IsCompleted);
        }
        finally
        {
            runner.ReleasePhysical.TrySetResult();
            runner.ReleaseCallback.Set();
            await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
        }
        Assert.Equal(HealthStatus.Unhealthy, (await coordinator.CheckAsync()).Status);
        Assert.Equal(1, runner.ExecutionCount);
        await AwaitMetricsAsync(listener, values, active: 0, retained: 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallbackSettlesFirst_DoesNotReleaseTheStillActivePhysicalExecution(bool callbackThrows)
    {
        using var runner = new CallbackRunner(callbackThrows);
        var deadline = new ManualDeadline();
        using var coordinator = CreateCoordinator(runner, deadline.WaitAsync);
        var values = new ConcurrentDictionary<string, long>();
        using var listener = Listen(coordinator, values);
        try
        {
            var request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            deadline.Fire();
            var failed = await request.WaitAsync(TimeSpan.FromSeconds(5));
            await runner.CallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            runner.ReleaseCallback.Set();
            await runner.CallbackExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await AwaitMetricsAsync(listener, values, active: 1, retained: 0);
            Assert.True(coordinator.ExecutionInFlight);
            Assert.Same(failed, await coordinator.CheckAsync());
            Assert.Equal(1, runner.ExecutionCount);
        }
        finally
        {
            runner.ReleasePhysical.TrySetResult();
            runner.ReleaseCallback.Set();
            await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
        }
        await AwaitMetricsAsync(listener, values, active: 0, retained: 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationOrDisposal_CannotRecycleRetainedCallbacks(bool disposeCoordinator)
    {
        using var runner = new CallbackRunner();
        var deadline = new ManualDeadline();
        using var coordinator = CreateCoordinator(runner, deadline.WaitAsync);
        var values = new ConcurrentDictionary<string, long>();
        using var listener = Listen(coordinator, values);
        try
        {
            var request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            deadline.Fire();
            var failed = await request.WaitAsync(TimeSpan.FromSeconds(5));
            await runner.CallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            runner.ReleasePhysical.TrySetResult();
            await AwaitMetricsAsync(listener, values, active: 0, retained: 1);
            if (disposeCoordinator)
            {
                coordinator.Dispose();
                coordinator.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => coordinator.CheckAsync());
            }
            else
            {
                using var caller = new CancellationTokenSource();
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.CheckAsync(caller.Token));
                Assert.Same(failed, await coordinator.CheckAsync());
            }
            Assert.True(coordinator.ExecutionInFlight);
            Assert.Equal(1, runner.ExecutionCount);
            Assert.Equal(0, coordinator.ActiveWaiterCount);
            Assert.False(runner.CallbackExited.Task.IsCompleted);
        }
        finally
        {
            runner.ReleasePhysical.TrySetResult();
            runner.ReleaseCallback.Set();
            await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
        }
    }

    [Theory]
    [InlineData(MetricReaderTemporalityPreference.Cumulative)]
    [InlineData(MetricReaderTemporalityPreference.Delta)]
    public async Task RetainedCancellationGauge_SdkExportsDuringPhysicalIdleAndReturnsToZero(
        MetricReaderTemporalityPreference temporality)
    {
        using var runner = new CallbackRunner();
        var deadline = new ManualDeadline();
        using var coordinator = CreateCoordinator(runner, deadline.WaitAsync);
        var exporter = new RetentionExporter();
        using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, 5_000)
        { TemporalityPreference = temporality };
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(AgentReadinessCoordinator.MeterName)
            .AddView(instrument => ReferenceEquals(instrument.Meter, coordinator.TelemetryMeter) &&
                instrument.Name == AgentReadinessCoordinator.RetainedCancellationMetricName
                    ? new MetricStreamConfiguration() : MetricStreamConfiguration.Drop)
            .AddReader(reader).Build();
        var values = new ConcurrentDictionary<string, long>();
        using var listener = Listen(coordinator, values);
        try
        {
            Flush(0);
            var request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            deadline.Fire();
            Assert.Equal(HealthStatus.Unhealthy, (await request.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            await runner.CallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Flush(1);
            runner.ReleasePhysical.TrySetResult();
            await AwaitMetricsAsync(listener, values, active: 0, retained: 1);
            Flush(1);
            Flush(1);
            Assert.True(coordinator.ExecutionInFlight);
        }
        finally
        {
            runner.ReleasePhysical.TrySetResult();
            runner.ReleaseCallback.Set();
            await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
        }
        Flush(0);
        deadline.Reset();
        Assert.Equal(HealthStatus.Healthy, (await coordinator.CheckAsync()).Status);
        await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
        Flush(0);

        void Flush(long expected)
        {
            exporter.Values.Clear();
            Assert.True(provider.ForceFlush(5_000));
            Assert.Equal(expected, Assert.Single(exporter.Values));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingBeforePhysicalResult_FastPathJoinsCallbacksBeforeClearingSlot(bool callbackThrows)
    {
        using var runner = new CallbackRunner(callbackThrows);
        var deadline = new ManualDeadline();
        using var stopping = new CancellationTokenSource();
        using var coordinator = CreateCoordinator(runner, deadline.WaitAsync, stopping.Token);
        var values = new ConcurrentDictionary<string, long>();
        using var listener = Listen(coordinator, values);
        try
        {
            var request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await stopping.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var report = await request.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AgentReadinessCoordinator.ApplicationStoppingDescription,
                report.Entries["readiness-coordinator"].Description);
            await runner.CallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            runner.ReleasePhysical.TrySetResult();
            // No deadline was fired: physical completion enters the healthy/degraded fast path,
            // whose release must still join the cancellation operation started by host stopping.
            await AwaitMetricsAsync(listener, values, active: 0, retained: 1);
            await Task.Delay(100);
            Assert.True(coordinator.ExecutionInFlight);
            Assert.True(runner.ObservedToken.WaitHandle.WaitOne(0));
            Assert.Equal(1, runner.ExecutionCount);
            Assert.Equal(HealthStatus.Unhealthy, (await coordinator.CheckAsync()).Status);
        }
        finally
        {
            runner.ReleasePhysical.TrySetResult();
            runner.ReleaseCallback.Set();
            await WaitUntilAsync(() => !coordinator.ExecutionInFlight);
        }
        Assert.Throws<ObjectDisposedException>(() => runner.ObservedToken.WaitHandle);
        await AwaitMetricsAsync(listener, values, active: 0, retained: 0);
    }

    private static Task AwaitMetricsAsync(MeterListener listener,
        ConcurrentDictionary<string, long> values, long active, long retained) => WaitUntilAsync(() =>
    {
        listener.RecordObservableInstruments();
        return values.GetValueOrDefault(AgentReadinessCoordinator.ActiveExecutionMetricName, -1) == active &&
            values.GetValueOrDefault(AgentReadinessCoordinator.RetainedCancellationMetricName, -1) == retained;
    });

    private sealed class RetentionExporter : BaseExporter<Metric>
    {
        public ConcurrentQueue<long> Values { get; } = new();
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                Assert.Equal(AgentReadinessCoordinator.RetainedCancellationMetricName, metric.Name);
                Assert.Equal(AgentReadinessCoordinator.MeterName, metric.MeterName);
                Assert.Equal(AgentReadinessCoordinator.MeterVersion, metric.MeterVersion);
                Assert.Equal(MetricType.LongGauge, metric.MetricType);
                Assert.Equal("{cancellation}", metric.Unit);
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    foreach (var tag in point.Tags)
                        Assert.Fail($"Unexpected retained cancellation tag: {tag.Key}");
                    Values.Enqueue(point.GetGaugeLastValueLong());
                }
            }
            return ExportResult.Success;
        }
    }

    private static AgentReadinessCoordinator CreateCoordinator(
        IAgentReadinessCheckRunner runner,
        Func<TimeSpan, Task> delay,
        CancellationToken stopping = default) => new(
            runner,
            new AgentReadinessOptions
            {
                HardDeadlineSeconds = AgentReadinessOptions.ProductionHardDeadlineSeconds,
                MaximumConcurrentWaiters = AgentReadinessOptions.ProductionMaximumConcurrentWaiters
            },
            TimeProvider.System,
            NullLogger<AgentReadinessCoordinator>.Instance,
            delay,
            stopping);

    private static MeterListener Listen(
        AgentReadinessCoordinator coordinator,
        ConcurrentDictionary<string, long> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, coordinator.TelemetryMeter) &&
                instrument.Name is AgentReadinessCoordinator.ActiveExecutionMetricName or
                    AgentReadinessCoordinator.AbandonedRetainedExecutionMetricName or
                    AgentReadinessCoordinator.RetainedCancellationMetricName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            Assert.Equal(0, tags.Length);
            measurements[instrument.Name] = value;
        });
        listener.Start();
        return listener;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var elapsed = Stopwatch.StartNew();
        while (!predicate())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException("Readiness retention test condition did not settle.");
            await Task.Delay(1);
        }
    }

    private static HealthReport HealthyReport() => new(
        new Dictionary<string, HealthReportEntry>(), HealthStatus.Healthy, TimeSpan.Zero);

    private sealed class CallbackRunner(bool callbackThrows = false, bool physicalThrows = false)
        : IAgentReadinessCheckRunner, IDisposable
    {
        private int _executionCount;
        private CancellationTokenRegistration _registration;
        public int ExecutionCount => Volatile.Read(ref _executionCount);
        public CancellationToken ObservedToken { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CallbackStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CallbackExited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePhysical { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim ReleaseCallback { get; } = new(false);

        public async Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _executionCount) != 1)
                return HealthyReport();
            // Deliberately do not Dispose this registration in the physical runner: registration
            // disposal can itself join the callback, masking the independent callback lifetime.
            ObservedToken = cancellationToken;
            _registration = cancellationToken.Register(() =>
            {
                CallbackStarted.TrySetResult();
                try
                {
                    ReleaseCallback.Wait();
                    if (callbackThrows)
                        throw new InvalidOperationException("tenant=alice callback=secret");
                }
                finally
                {
                    CallbackExited.TrySetResult();
                }
            });
            Started.TrySetResult();
            await ReleasePhysical.Task;
            if (physicalThrows)
                throw new InvalidOperationException("tenant=alice physical=secret");
            return HealthyReport();
        }

        public void Dispose()
        {
            ReleaseCallback.Set();
            _registration.Dispose();
            ReleaseCallback.Dispose();
        }
    }

    private sealed class ManualDeadline
    {
        private TaskCompletionSource _fired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WaitAsync(TimeSpan _) => _fired.Task;
        public void Fire() => _fired.TrySetResult();
        public void Fail() => _fired.TrySetException(new InvalidOperationException("deadline=secret"));
        public void Reset() => _fired = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
