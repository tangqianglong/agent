using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Security.Authentication;
using CodingAgent.Api.Observability;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

[Collection(OperatorTlsRotationCollection.Name)]
public sealed class OperatorTlsLogIsolationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedLoggerCannotDelayRealTlsRetirementRecoveryAndDispose(bool expire)
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: clock.GetUtcNow());
        var options = pki.CreateOptions(18080, 18443);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var logger = new BlockingLogger();
        using var provider = new AgentOperatorTlsMaterialProvider(options, clock, metrics, logger);
        provider.InitializeRequired();
        var connection = new RecordingConnection();
        using var lease = provider.AcquireRequiredMaterial(connection);
        var original = lease.Material;
        pki.PublishMalformedPrivateKey();
        var firstReload = Task.Run(provider.Reload);
        Task? recovery = null;
        try
        {
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The regression: the old synchronous logger owns the reload lock until released.
            Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood,
                await firstReload.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.False(logger.Exited.Task.IsCompleted);
            recovery = Task.Run(() =>
            {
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
                provider.Dispose();
                Assert.Equal(AgentOperatorTlsMaterialFailureReason.Disposed, provider.GetStatus().FailureReason);
            });
            await recovery.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(logger.Exited.Task.IsCompleted);
        }
        finally
        {
            logger.Release.Set();
            await firstReload.WaitAsync(TimeSpan.FromSeconds(10));
            if (recovery is not null) await recovery.WaitAsync(TimeSpan.FromSeconds(10));
            await logger.Exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void QueuedAndRunningShareOnePermitUntilPhysicalSettlement()
    {
        var queue = new Queue<Action>();
        var dispatcher = new AgentOperatorTlsLogDispatcher(action => { queue.Enqueue(action); return true; });
        Assert.Equal(0, dispatcher.Active);
        Assert.Empty(queue);
        var delivered = 0;
        dispatcher.TryLog(() =>
        {
            Assert.Equal(1, dispatcher.Active);
            dispatcher.TryLog(() => delivered += 100);
            delivered++;
        });
        dispatcher.TryLog(() => delivered += 100);
        Assert.Single(queue);
        Assert.Equal(1, dispatcher.Active);
        queue.Dequeue()();
        Assert.Equal(1, delivered);
        Assert.Equal(2, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Active);
        dispatcher.TryLog(() => delivered++);
        queue.Dequeue()();
        Assert.Equal(2, delivered);
    }

    [Fact]
    public async Task ConcurrentProducersCannotGrowTheQueue()
    {
        var queue = new ConcurrentQueue<Action>();
        var dispatcher = new AgentOperatorTlsLogDispatcher(action => { queue.Enqueue(action); return true; });
        var calls = 0;
        await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
            dispatcher.TryLog(() => Interlocked.Increment(ref calls))))).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(queue);
        Assert.Equal(63, dispatcher.Dropped);
        Assert.Equal(1, dispatcher.Active);
        Assert.True(queue.TryDequeue(out var callback));
        callback();
        Assert.Equal(1, calls);
        Assert.Equal(0, dispatcher.Active);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueueRejectionNeverFallsBackInlineAndReleasesCapacity(bool throws)
    {
        var attempts = 0;
        var calls = 0;
        var dispatcher = new AgentOperatorTlsLogDispatcher(_ =>
        {
            attempts++;
            if (throws) throw new InvalidOperationException("rejected");
            return false;
        });
        dispatcher.TryLog(() => calls++);
        dispatcher.TryLog(() => calls++);
        Assert.Equal(2, attempts);
        Assert.Equal(0, calls);
        Assert.Equal(2, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Faulted);
        Assert.Equal(0, dispatcher.Active);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CallbackFaultIsContainedAndLaterDeliveryRecovers(bool cancellation)
    {
        var queue = new Queue<Action>();
        var dispatcher = new AgentOperatorTlsLogDispatcher(action => { queue.Enqueue(action); return true; });
        dispatcher.TryLog(() => throw (cancellation ? new OperationCanceledException() : new InvalidOperationException()));
        queue.Dequeue()();
        Assert.Equal(1, dispatcher.Faulted);
        Assert.Equal(0, dispatcher.Active);
        Assert.Equal(0, dispatcher.Dropped);
        var recovered = false;
        dispatcher.TryLog(() => recovered = true);
        queue.Dequeue()();
        Assert.True(recovered);
    }

    [Fact]
    public void CloseDoesNotReclaimQueuedPermitAndQueuedDeliveryIsSuppressed()
    {
        var queue = new Queue<Action>();
        var dispatcher = new AgentOperatorTlsLogDispatcher(action => { queue.Enqueue(action); return true; });
        var calls = 0;
        dispatcher.TryLog(() => calls++);
        dispatcher.Close();
        dispatcher.Close();
        Assert.Equal(1, dispatcher.Active);
        dispatcher.TryLog(() => calls++);
        Assert.Single(queue);
        queue.Dequeue()();
        Assert.Equal(0, calls);
        Assert.Equal(2, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Active);
        dispatcher.TryLog(() => calls++);
        Assert.Empty(queue);
        Assert.Equal(3, dispatcher.Dropped);
    }

    [Fact]
    public async Task CloseReturnsWhileRunningCallbackStillOwnsItsPermit()
    {
        var dispatcher = new AgentOperatorTlsLogDispatcher();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.TryLog(() => { entered.TrySetResult(); release.Wait(); exited.TrySetResult(); });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(dispatcher.Close).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(1, dispatcher.Active);
            dispatcher.TryLog(() => throw new Exception("must not be queued"));
            Assert.Equal(1, dispatcher.Dropped);
            Assert.False(exited.Task.IsCompleted);
        }
        finally { release.Set(); await exited.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        await WaitUntilAsync(() => dispatcher.Active == 0);
        Assert.Equal(0, dispatcher.Faulted);
    }

    [Fact]
    public async Task ProductionSchedulerDoesNotFlowCallerExecutionContext()
    {
        var context = new AsyncLocal<string?> { Value = "request-sensitive-scope" };
        var dispatcher = new AgentOperatorTlsLogDispatcher();
        var observed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            dispatcher.TryLog(() => observed.TrySetResult(context.Value));
            Assert.Null(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("request-sensitive-scope", context.Value);
            await WaitUntilAsync(() => dispatcher.Active == 0);
        }
        finally { context.Value = null; dispatcher.Close(); }
    }

    [Fact]
    public void LostAndFaultedCountersSaturateWithoutWrapping()
    {
        var queue = new Queue<Action>();
        var dispatcher = new AgentOperatorTlsLogDispatcher(action => { queue.Enqueue(action); return true; });
        foreach (var field in new[] { "_dropped", "_faulted" })
            typeof(AgentOperatorTlsLogDispatcher).GetField(field,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(dispatcher, long.MaxValue - 1);
        for (var i = 0; i < 2; i++)
        {
            dispatcher.TryLog(() => throw new InvalidOperationException());
            dispatcher.TryLog(() => { });
            queue.Dequeue()();
        }
        Assert.Equal(long.MaxValue, dispatcher.Dropped);
        Assert.Equal(long.MaxValue, dispatcher.Faulted);
        Assert.Equal(0, dispatcher.Active);
    }

    [Fact]
    public void ObservableBackpressureDoesNotInvokeCollectorsDuringDispatchOrClose()
    {
        var queue = new Queue<Action>();
        var dispatcher = new AgentOperatorTlsLogDispatcher(action => { queue.Enqueue(action); return true; });
        using var metrics = new AgentOperatorTlsRotationMetrics(dispatcher);
        using var listener = new MeterListener();
        var values = new Dictionary<string, long>();
        var calls = 0;
        var throws = true;
        listener.InstrumentPublished = (instrument, target) =>
        {
            if (instrument.Meter.Name == AgentOperatorTlsRotationMetrics.MeterName && instrument.Name.StartsWith("coding_agent.operator_tls.log.", StringComparison.Ordinal))
                target.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            calls++;
            Assert.Empty(tags.ToArray());
            Assert.Equal("{log}", instrument.Unit);
            values[instrument.Name] = value;
            if (throws) throw new InvalidOperationException("collector");
        });
        listener.Start();
        metrics.TryLog(() => throw new InvalidOperationException("logger"));
        metrics.TryLog(() => { });
        queue.Dequeue()();
        metrics.CloseLogs();
        Assert.Equal(0, calls);
        Assert.Throws<AggregateException>(listener.RecordObservableInstruments);
        throws = false;
        listener.RecordObservableInstruments();
        Assert.Equal(3, values.Count);
        Assert.Equal(0, values[AgentOperatorTlsRotationMetrics.LogActiveMetricName]);
        Assert.Equal(1, values[AgentOperatorTlsRotationMetrics.LogDroppedMetricName]);
        Assert.Equal(1, values[AgentOperatorTlsRotationMetrics.LogFaultedMetricName]);
    }

    [Fact]
    public void DeferredRotationLogRetainsOriginalGenerationInsteadOfLatestState()
    {
        var queue = new Queue<Action>();
        var dispatcher = new AgentOperatorTlsLogDispatcher(action => { queue.Enqueue(action); return true; });
        using var metrics = new AgentOperatorTlsRotationMetrics(dispatcher);
        var logger = new CapturingLogger();
        using var pki = TemporaryOperatorPkiMaterial.Create();
        using var provider = new AgentOperatorTlsMaterialProvider(pki.CreateOptions(18080, 18443), TimeProvider.System, metrics, logger);
        provider.InitializeRequired();
        using var second = TemporaryOperatorPkiMaterial.Create();
        pki.PublishFrom(second);
        Assert.Equal(AgentOperatorTlsReloadOutcome.Rotated, provider.Reload());
        using var third = TemporaryOperatorPkiMaterial.Create();
        pki.PublishFrom(third);
        Assert.Equal(AgentOperatorTlsReloadOutcome.Rotated, provider.Reload());
        Assert.Equal(3, provider.GetStatus().MaterialGeneration);
        Assert.Single(queue);
        Assert.Equal(1, dispatcher.Dropped);
        queue.Dequeue()();
        Assert.Equal("Activated operator TLS material generation 2 and retired superseded connections.", Assert.Single(logger.Messages));
    }

    [Fact]
    public async Task RealReloadServiceAndStopHostContinueWhileLoggerIsBlocked()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: clock.GetUtcNow());
        var options = pki.CreateOptions(18080, 18443);
        options.ReloadIntervalSeconds = 1;
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var logger = new BlockingLogger();
        using var provider = new AgentOperatorTlsMaterialProvider(options, clock, metrics, logger);
        provider.InitializeRequired();
        pki.PublishMalformedPrivateKey();
        using var host = new HostBuilder().ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddSingleton(options);
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton(provider);
                services.AddHostedService<AgentOperatorTlsMaterialReloadService>();
            }).Build();
        Assert.Equal(BackgroundServiceExceptionBehavior.StopHost,
            host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<HostOptions>>().Value.BackgroundServiceExceptionBehavior);
        await host.StartAsync();
        try
        {
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromSeconds(options.MaximumStaleDurationSeconds + 1));
            await WaitUntilAsync(() => provider.GetStatus().ConsecutiveReloadFailures >= 3);
            Assert.False(provider.GetStatus().AcceptingNewConnections);
            Assert.True(metrics.DiagnosticLogs.Dropped >= 2);
            Assert.Equal(1, metrics.DiagnosticLogs.Active);
            Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(logger.Exited.Task.IsCompleted);
        }
        finally
        {
            logger.Release.Set();
            await logger.Exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => metrics.DiagnosticLogs.Active == 0);
        }
    }

    [Fact]
    public void ProviderDisposeSuppressesQueuedRotationLogWithoutReclaimingPermit()
    {
        var queue = new Queue<Action>();
        var dispatcher = new AgentOperatorTlsLogDispatcher(action => { queue.Enqueue(action); return true; });
        using var metrics = new AgentOperatorTlsRotationMetrics(dispatcher);
        var logger = new CapturingLogger();
        using var pki = TemporaryOperatorPkiMaterial.Create();
        using var provider = new AgentOperatorTlsMaterialProvider(pki.CreateOptions(18080, 18443), TimeProvider.System, metrics, logger);
        provider.InitializeRequired();
        using var replacement = TemporaryOperatorPkiMaterial.Create();
        pki.PublishFrom(replacement);
        Assert.Equal(AgentOperatorTlsReloadOutcome.Rotated, provider.Reload());
        provider.Dispose();
        Assert.Equal(1, dispatcher.Active);
        queue.Dequeue()();
        Assert.Empty(logger.Messages);
        Assert.Equal(1, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Active);
        Assert.Equal(AgentOperatorTlsMaterialFailureReason.Disposed, provider.GetStatus().FailureReason);
    }

    [Fact]
    public void MetricsDisposeSuppressesQueuedLogAndNeverReopensDispatch()
    {
        var queue = new Queue<Action>();
        var dispatcher = new AgentOperatorTlsLogDispatcher(action => { queue.Enqueue(action); return true; });
        var metrics = new AgentOperatorTlsRotationMetrics(dispatcher);
        var calls = 0;
        metrics.TryLog(() => calls++);
        metrics.Dispose();
        metrics.Dispose();
        Assert.Equal(1, dispatcher.Active);
        queue.Dequeue()();
        metrics.TryLog(() => calls++);
        Assert.Empty(queue);
        Assert.Equal(0, calls);
        Assert.Equal(2, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Active);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private sealed class CapturingLogger : ILogger<AgentOperatorTlsMaterialProvider>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private sealed class BlockingLogger : ILogger<AgentOperatorTlsMaterialProvider>, IDisposable
    {
        public ManualResetEventSlim Release { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entered.TrySetResult();
            try { Release.Wait(); }
            finally { Exited.TrySetResult(); }
        }
        public void Dispose() => Release.Dispose();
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
}
