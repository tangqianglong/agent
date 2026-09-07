using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

public sealed class ReadinessLogIsolationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedLogger_CannotDelayDeadlineOrCoordinationFailure(bool deadlineFaults)
    {
        using var logger = new BlockingLogger();
        var runner = new ControlledRunner();
        var deadline = NewSignal();
        using var coordinator = Create(runner, logger, _ => deadline.Task);
        Task<HealthReport>? request = null;
        try
        {
            request = Task.Run(() => coordinator.CheckAsync());
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (deadlineFaults)
                deadline.TrySetException(new InvalidOperationException("synthetic deadline failure"));
            else
                deadline.TrySetResult();
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var report = await request.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(HealthStatus.Unhealthy, report.Status);
            Assert.Equal(deadlineFaults ? "Readiness aggregate failed closed." :
                "Readiness aggregate exceeded the application deadline.",
                report.Entries["readiness-coordinator"].Description);
            Assert.True(runner.Token.IsCancellationRequested);
            for (var i = 0; i < 64; i++)
                Assert.Same(report, await coordinator.CheckAsync().WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(1, runner.Calls);
            Assert.Equal(0, coordinator.ActiveWaiterCount);
        }
        finally
        {
            logger.Release.Set();
            runner.Finish.TrySetResult(Healthy());
            if (request is not null)
                await request.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !coordinator.ExecutionInFlight);
            await logger.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task BlockedLogger_CannotDelayPhysicalFailureOrHoldFlight()
    {
        using var logger = new BlockingLogger();
        var runner = new ControlledRunner();
        using var coordinator = Create(runner, logger, _ => NewSignal().Task);
        Task<HealthReport>? request = null;
        try
        {
            request = Task.Run(() => coordinator.CheckAsync());
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            runner.Finish.TrySetException(new InvalidOperationException("synthetic runner failure"));
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HealthStatus.Unhealthy,
                (await request.WaitAsync(TimeSpan.FromSeconds(2))).Status);
            await Until(() => !coordinator.ExecutionInFlight);
            Assert.False(logger.Exited.Task.IsCompleted);
        }
        finally
        {
            logger.Release.Set();
            runner.Finish.TrySetResult(Healthy());
            if (request is not null)
                await request.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !coordinator.ExecutionInFlight);
            await logger.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task BlockedLogger_CannotDelayApplicationStoppingOrCancellation()
    {
        using var logger = new BlockingLogger();
        using var stopping = new CancellationTokenSource();
        var runner = new ControlledRunner();
        using var coordinator = Create(runner, logger, _ => NewSignal().Task, stopping.Token);
        Task? stop = null;
        try
        {
            var request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop = stopping.CancelAsync();
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await stop.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(runner.Token.IsCancellationRequested);
            Assert.Equal(AgentReadinessCoordinator.ApplicationStoppingDescription,
                (await request).Entries["readiness-coordinator"].Description);
            for (var i = 0; i < 64; i++)
                Assert.Equal(HealthStatus.Unhealthy, (await coordinator.CheckAsync()).Status);
            Assert.Equal(1, runner.Calls);
        }
        finally
        {
            logger.Release.Set();
            runner.Finish.TrySetResult(Healthy());
            if (stop is not null)
                await stop.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !coordinator.ExecutionInFlight);
            await logger.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Dispatcher_BlockedCallbackRetainsOneSlotUnderConcurrentLoadAndClose()
    {
        var dispatcher = new ReadinessLogDispatcher();
        using var release = new ManualResetEventSlim(false);
        var entered = NewSignal();
        var exited = NewSignal();
        var unexpected = 0;
        dispatcher.TryLog(() =>
        {
            entered.TrySetResult();
            try { release.Wait(); }
            finally { exited.TrySetResult(); }
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Parallel.For(0, 1024, _ => dispatcher.TryLog(() => Interlocked.Increment(ref unexpected)));
            Assert.Equal(1, dispatcher.Active);
            Assert.Equal(1024, dispatcher.Dropped);
            Assert.Equal(0, unexpected);
            dispatcher.Close();
            dispatcher.Close();
            Assert.Equal(1, dispatcher.Active);
            dispatcher.TryLog(() => Interlocked.Increment(ref unexpected));
            Assert.Equal(1025, dispatcher.Dropped);
        }
        finally
        {
            release.Set();
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => dispatcher.Active == 0);
        }
        dispatcher.TryLog(() => Interlocked.Increment(ref unexpected));
        Assert.Equal(1026, dispatcher.Dropped);
        Assert.Equal(0, unexpected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispatcher_EnqueueRejectionOrExceptionReleasesWithoutInlineFallback(bool throws)
    {
        var attempts = 0;
        var calls = 0;
        var dispatcher = new ReadinessLogDispatcher(_ =>
        {
            attempts++;
            if (throws)
                throw new InvalidOperationException("synthetic scheduler rejection");
            return false;
        });
        for (var i = 0; i < 32; i++)
            dispatcher.TryLog(() => calls++);
        Assert.Equal(32, attempts);
        Assert.Equal(32, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Active);
        Assert.Equal(0, dispatcher.Faulted);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Dispatcher_CloseBeforeQueuedCallbackRetainsUntilItActuallySettles()
    {
        Action? queued = null;
        var calls = 0;
        var dispatcher = new ReadinessLogDispatcher(action => { queued = action; return true; });
        dispatcher.TryLog(() => calls++);
        Assert.Equal(1, dispatcher.Active);
        dispatcher.Close();
        Assert.Equal(1, dispatcher.Active);
        Assert.Equal(0, dispatcher.Dropped);
        Assert.NotNull(queued);
        queued();
        Assert.Equal(0, calls);
        Assert.Equal(1, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Active);
        dispatcher.TryLog(() => calls++);
        Assert.Equal(2, dispatcher.Dropped);
    }

    [Fact]
    public void Dispatcher_ReentrantAndThrowingLoggerCannotRequeueOrStrandPermit()
    {
        Action? queued = null;
        var enqueues = 0;
        var unexpected = 0;
        var dispatcher = new ReadinessLogDispatcher(action =>
        { enqueues++; queued = action; return true; });
        dispatcher.TryLog(() =>
        {
            dispatcher.TryLog(() => unexpected++);
            throw new InvalidOperationException("synthetic logger failure");
        });
        queued!();
        Assert.Equal(1, enqueues);
        Assert.Equal(0, unexpected);
        Assert.Equal(1, dispatcher.Dropped);
        Assert.Equal(1, dispatcher.Faulted);
        Assert.Equal(0, dispatcher.Active);
        dispatcher.TryLog(() => unexpected++);
        queued!();
        Assert.Equal(2, enqueues);
        Assert.Equal(1, unexpected);
        Assert.Equal(0, dispatcher.Active);
    }

    [Fact]
    public async Task Dispatcher_DoesNotFlowRequestExecutionContext()
    {
        var ambient = new AsyncLocal<string?> { Value = "request-only-sensitive-scope" };
        var observed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new ReadinessLogDispatcher();
        try
        {
            dispatcher.TryLog(() => observed.TrySetResult(ambient.Value));
            Assert.Null(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await Until(() => dispatcher.Active == 0);
            Assert.Equal("request-only-sensitive-scope", ambient.Value);
        }
        finally { ambient.Value = null; dispatcher.Close(); }
    }

    [Fact]
    public void Dispatcher_ClosedBeforeAdmissionNeverEnqueues()
    {
        var enqueues = 0;
        var dispatcher = new ReadinessLogDispatcher(_ => { enqueues++; return true; });
        dispatcher.Close();
        Parallel.For(0, 128, _ => dispatcher.TryLog(() => Assert.Fail("closed dispatcher ran")));
        Assert.Equal(0, enqueues);
        Assert.Equal(128, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Active);
    }

    [Fact]
    public void Dispatcher_CloseRacingCallbackSettlementCannotReopenAdmission()
    {
        for (var i = 0; i < 128; i++)
        {
            Action? queued = null;
            var enqueues = 0;
            var dispatcher = new ReadinessLogDispatcher(action =>
            { enqueues++; queued = action; return true; });
            dispatcher.TryLog(() => { });
            Parallel.Invoke(dispatcher.Close, queued!);
            dispatcher.TryLog(() => Assert.Fail("closed state was lost"));
            Assert.Equal(1, enqueues);
            Assert.Equal(0, dispatcher.Active);
        }
    }

    [Fact]
    public async Task BlockedCallbackFailureLogger_DoesNotDelayCancellationSourceDisposal()
    {
        using var logger = new BlockingLogger(only: LogLevel.Warning);
        var deadline = NewSignal();
        var runner = new CallbackFaultRunner();
        using var coordinator = Create(runner, logger, _ => deadline.Task);
        try
        {
            var request = coordinator.CheckAsync();
            await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            deadline.TrySetResult();
            Assert.Equal(HealthStatus.Unhealthy, (await request.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            await runner.CallbackFaulted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Let the preceding deadline log finish so the warning can acquire the shared slot.
            await Until(() => ReadLogMetrics(coordinator).GetValueOrDefault(AgentReadinessCoordinator.ActiveLogMetricName) == 0);
            runner.Finish.TrySetResult(Healthy());
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !coordinator.ExecutionInFlight);
            Assert.Throws<ObjectDisposedException>(() => runner.Token.WaitHandle);
            Assert.False(logger.Exited.Task.IsCompleted);
        }
        finally
        {
            logger.Release.Set();
            runner.Finish.TrySetResult(Healthy());
            await Until(() => !coordinator.ExecutionInFlight);
            if (logger.Entered.Task.IsCompleted)
                await logger.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedLogger_RepeatedRealFlightsRemainBoundedAndDisposeDoesNotJoin(bool callerCancels)
    {
        using var logger = new BlockingLogger();
        var runner = new FailingRunner();
        using var coordinator = Create(runner, logger, _ => NewSignal().Task);
        try
        {
            Assert.Equal(HealthStatus.Unhealthy, (await coordinator.CheckAsync()).Status);
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !coordinator.ExecutionInFlight);
            for (var i = 0; i < 128; i++)
            {
                Assert.Equal(HealthStatus.Unhealthy, (await coordinator.CheckAsync()).Status);
                await Until(() => !coordinator.ExecutionInFlight);
            }
            if (callerCancels)
            {
                using var canceled = new CancellationTokenSource();
                canceled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.CheckAsync(canceled.Token));
            }
            Assert.Equal(129, runner.Calls);
            Assert.Equal(1, logger.Calls);
            var metrics = ReadLogMetrics(coordinator);
            Assert.Equal(1, metrics[AgentReadinessCoordinator.ActiveLogMetricName]);
            Assert.Equal(128, metrics[AgentReadinessCoordinator.DroppedLogMetricName]);
            await Task.Run(coordinator.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(logger.Exited.Task.IsCompleted);
        }
        finally
        {
            logger.Release.Set();
            await logger.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(MetricReaderTemporalityPreference.Cumulative)]
    [InlineData(MetricReaderTemporalityPreference.Delta)]
    public async Task LogMetrics_SdkExportsRetainedDropAndFaultWithoutTags(
        MetricReaderTemporalityPreference temporality)
    {
        using var logger = new BlockingLogger(throwOnExit: true);
        var runner = new FailingRunner();
        using var coordinator = Create(runner, logger, _ => NewSignal().Task);
        var exporter = new LogMetricExporter();
        using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, 5_000)
        { TemporalityPreference = temporality };
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(AgentReadinessCoordinator.MeterName)
            .AddView(instrument => ReferenceEquals(instrument.Meter, coordinator.TelemetryMeter) &&
                instrument.Name is AgentReadinessCoordinator.ActiveLogMetricName or
                    AgentReadinessCoordinator.DroppedLogMetricName or AgentReadinessCoordinator.FaultedLogMetricName
                    ? new MetricStreamConfiguration() : MetricStreamConfiguration.Drop)
            .AddReader(reader).Build();
        try
        {
            Flush(0, 0, 0);
            Assert.Equal(HealthStatus.Unhealthy, (await coordinator.CheckAsync()).Status);
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => !coordinator.ExecutionInFlight);
            for (var i = 0; i < 32; i++)
            {
                Assert.Equal(HealthStatus.Unhealthy, (await coordinator.CheckAsync()).Status);
                await Until(() => !coordinator.ExecutionInFlight);
            }
            Flush(1, 32, 0);
            Flush(1, temporality == MetricReaderTemporalityPreference.Delta ? 0 : 32, 0);
        }
        finally
        {
            logger.Release.Set();
            await logger.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => ReadLogMetrics(coordinator)[AgentReadinessCoordinator.ActiveLogMetricName] == 0);
        }
        Flush(0, temporality == MetricReaderTemporalityPreference.Delta ? 0 : 32, 1);
        Flush(0, temporality == MetricReaderTemporalityPreference.Delta ? 0 : 32,
            temporality == MetricReaderTemporalityPreference.Delta ? 0 : 1);

        void Flush(long active, long dropped, long faulted)
        {
            exporter.Values.Clear();
            Assert.True(provider.ForceFlush(5_000));
            var values = exporter.Values.ToDictionary(x => x.Name);
            Assert.Equal(3, values.Count);
            Assert.Equal(active, values[AgentReadinessCoordinator.ActiveLogMetricName].Value);
            Assert.Equal(dropped, values[AgentReadinessCoordinator.DroppedLogMetricName].Value);
            Assert.Equal(faulted, values[AgentReadinessCoordinator.FaultedLogMetricName].Value);
            Assert.All(values.Values, point => { Assert.Equal(0, point.Tags); Assert.Equal("{log}", point.Unit); });
            Assert.Equal(MetricType.LongGauge, values[AgentReadinessCoordinator.ActiveLogMetricName].Type);
            Assert.Equal(MetricType.LongSum, values[AgentReadinessCoordinator.DroppedLogMetricName].Type);
            Assert.Equal(MetricType.LongSum, values[AgentReadinessCoordinator.FaultedLogMetricName].Type);
        }
    }

    private static Dictionary<string, long> ReadLogMetrics(AgentReadinessCoordinator coordinator)
    {
        var values = new Dictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, coordinator.TelemetryMeter) &&
                instrument.Name.StartsWith("coding_agent.readiness.logs.", StringComparison.Ordinal))
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        { Assert.Equal(0, tags.Length); values[instrument.Name] = value; });
        listener.Start();
        listener.RecordObservableInstruments();
        return values;
    }

    private sealed record ExportedLogMetric(string Name, MetricType Type, string? Unit, long Value, int Tags);

    private sealed class LogMetricExporter : BaseExporter<Metric>
    {
        public ConcurrentQueue<ExportedLogMetric> Values { get; } = new();
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = 0;
                    foreach (var _ in point.Tags) tags++;
                    Values.Enqueue(new(metric.Name, metric.MetricType, metric.Unit,
                        metric.MetricType == MetricType.LongGauge ? point.GetGaugeLastValueLong() : point.GetSumLong(), tags));
                }
            return ExportResult.Success;
        }
    }

    private sealed class FailingRunner : IAgentReadinessCheckRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromException<HealthReport>(new InvalidOperationException("synthetic readiness failure"));
        }
    }

    private sealed class CallbackFaultRunner : IAgentReadinessCheckRunner
    {
        public TaskCompletionSource Started { get; } = NewSignal();
        public TaskCompletionSource CallbackFaulted { get; } = NewSignal();
        public TaskCompletionSource<HealthReport> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }
        public Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            _ = cancellationToken.Register(() =>
            {
                CallbackFaulted.TrySetResult();
                throw new InvalidOperationException("synthetic cancellation failure");
            });
            Started.TrySetResult();
            return Finish.Task;
        }
    }

    private static AgentReadinessCoordinator Create(IAgentReadinessCheckRunner runner,
        ILogger<AgentReadinessCoordinator> logger, Func<TimeSpan, Task> delay,
        CancellationToken stopping = default) => new(runner,
            new AgentReadinessOptions { HardDeadlineSeconds = 3, MaximumConcurrentWaiters = 32 },
            TimeProvider.System, logger, delay, stopping);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HealthReport Healthy() => new(new Dictionary<string, HealthReportEntry>(),
        HealthStatus.Healthy, TimeSpan.Zero);

    private static async Task Until(Func<bool> predicate)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException("Readiness log isolation condition did not settle.");
            await Task.Delay(1);
        }
    }

    private sealed class ControlledRunner : IAgentReadinessCheckRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public CancellationToken Token { get; private set; }
        public TaskCompletionSource Started { get; } = NewSignal();
        public TaskCompletionSource<HealthReport> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Token = cancellationToken;
            Started.TrySetResult();
            return Finish.Task;
        }
    }

    private sealed class BlockingLogger(bool throwOnExit = false, LogLevel? only = null) : ILogger<AgentReadinessCoordinator>, IDisposable
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Entered { get; } = NewSignal();
        public TaskCompletionSource Exited { get; } = NewSignal();
        public ManualResetEventSlim Release { get; } = new(false);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (only is not null && level != only)
                return;
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            try
            {
                Release.Wait();
                if (throwOnExit)
                    throw new InvalidOperationException("synthetic readiness logger fault");
            }
            finally { Exited.TrySetResult(); }
        }
        public void Dispose() => Release.Dispose();
    }
}
