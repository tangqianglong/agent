using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class TelemetryShutdownIsolationTests
{
    [Theory]
    [InlineData("false")]
    [InlineData("exception")]
    [InlineData("canceled")]
    public async Task BlockingDiagnosticCannotHoldStopOrRemainingSignal(string scenario)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        var logger = new CallbackLogger(() =>
        {
            entered.Set();
            try
            {
                release.Wait();
            }
            finally
            {
                exited.Set();
            }
        }, blockOnlyFirst: true);
        var flusher = new RecordingFlusher
        {
            TraceAction = _ => scenario == "exception"
                ? throw new InvalidOperationException("credential=must-not-escape")
                : false
        };
        var service = CreateService(flusher, logger);
        using var canceled = new CancellationTokenSource();
        if (scenario == "canceled")
        {
            canceled.Cancel();
        }

        var stop = Task.Run(() => service.StopAsync(canceled.Token));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            await stop.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(exited.IsSet);
            if (scenario == "canceled")
            {
                Assert.Empty(flusher.Calls);
            }
            else
            {
                Assert.Equal(["traces", "metrics"], flusher.Calls);
            }
        }
        finally
        {
            release.Set();
            await stop.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(exited.Wait(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task SuccessfulStopIsSingleFlightAndCreatesNoDiagnosticWork()
    {
        var flusher = new RecordingFlusher();
        var logger = new CallbackLogger(() => throw new InvalidOperationException("must not log success"));
        var service = CreateService(flusher, logger);
        await service.StartAsync(CancellationToken.None);
        var first = service.StopAsync(CancellationToken.None);
        await first;
        await service.StartAsync(CancellationToken.None);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        for (var index = 0; index < 128; index++)
        {
            Assert.Same(first, service.StopAsync(canceled.Token));
        }

        await service.DiagnosticCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["traces", "metrics"], flusher.Calls);
        Assert.Empty(logger.Entries);
        Assert.Equal(0, service.RetainedDiagnosticCount);
        Assert.Equal(0, service.ActiveDiagnosticCount);
        Assert.Equal(0, service.FaultedDiagnosticCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedDiagnosticRetainsTwoRecordsAndNeverCreatesAnotherConsumer(bool throwAfterRelease)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var active = 0;
        var maximumActive = 0;
        var logger = new CallbackLogger(() =>
        {
            var current = Interlocked.Increment(ref active);
            maximumActive = Math.Max(maximumActive, current);
            entered.Set();
            try
            {
                release.Wait();
                if (throwAfterRelease)
                {
                    throw new InvalidOperationException("logger-secret");
                }
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        });
        var flusher = new RecordingFlusher { TraceAction = _ => false, MetricAction = _ => false };
        var service = CreateService(flusher, logger);
        var stop = service.StopAsync(CancellationToken.None);
        try
        {
            await stop.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(2, service.RetainedDiagnosticCount);
            Assert.Equal(1, service.ActiveDiagnosticCount);
            Assert.False(service.DiagnosticCompletion.IsCompleted);
            await Task.WhenAll(Enumerable.Range(0, 128).Select(_ => Task.Run(async () =>
            {
                Assert.Same(stop, service.StopAsync(CancellationToken.None));
                await service.StopAsync(new CancellationToken(true));
            })));
            Assert.Equal(2, service.RetainedDiagnosticCount);
            Assert.Equal(1, service.ActiveDiagnosticCount);
            Assert.False(service.DiagnosticCompletion.IsCompleted);
            Assert.Equal(["traces", "metrics"], flusher.Calls);
        }
        finally
        {
            release.Set();
            await stop.WaitAsync(TimeSpan.FromSeconds(10));
            await service.DiagnosticCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(1, maximumActive);
        Assert.Equal(0, service.ActiveDiagnosticCount);
        Assert.Equal(0, service.RetainedDiagnosticCount);
        Assert.Equal(throwAfterRelease ? 2 : 0, service.FaultedDiagnosticCount);
        Assert.Equal(throwAfterRelease ? 0 : 2, logger.Entries.Count);
    }

    [Theory]
    [InlineData("traces", false)]
    [InlineData("traces", true)]
    [InlineData("metrics", false)]
    [InlineData("metrics", true)]
    public async Task UnfinishedProviderIsNotDetachedOrRedispatched(string blockedSignal, bool cancelOwner)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var clock = new ManualClock();
        bool Block(int timeout)
        {
            Assert.Equal(1_000, timeout);
            entered.Set();
            release.Wait();
            return true;
        }

        var flusher = new RecordingFlusher
        {
            TraceAction = blockedSignal == "traces" ? Block : _ => true,
            MetricAction = blockedSignal == "metrics" ? Block : _ => true
        };
        var logger = new CallbackLogger(() => { });
        var service = CreateService(flusher, logger, clock);
        var owner = Task.Run(() => service.StopAsync(cancellation.Token));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            if (cancelOwner)
            {
                cancellation.Cancel();
            }
            else
            {
                clock.Advance(2_000);
            }

            // A repeated caller cannot claim the unfinished provider is physically complete.
            var repeated = service.StopAsync(new CancellationToken(true));
            Assert.False(owner.IsCompleted);
            Assert.False(repeated.IsCompleted);
            for (var index = 0; index < 128; index++)
            {
                Assert.Same(repeated, service.StopAsync(CancellationToken.None));
            }

            Assert.Equal(blockedSignal == "traces" ? 1 : 2, flusher.Calls.Count);
        }
        finally
        {
            release.Set();
            await owner.WaitAsync(TimeSpan.FromSeconds(10));
            await service.DiagnosticCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(blockedSignal == "traces" ? ["traces"] : ["traces", "metrics"], flusher.Calls);
        Assert.Equal(blockedSignal == "traces" ? 1 : 0, logger.Entries.Count);
        if (blockedSignal == "traces")
        {
            Assert.Contains(cancelOwner ? "host deadline was canceled" : "exhausted its shared deadline",
                Assert.Single(logger.Entries).Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosticWorkerDoesNotFlowRequestContext(bool alreadySuppressed)
    {
        var ambient = new AsyncLocal<string?> { Value = "request-secret" };
        using var activity = new Activity("shutdown-request").Start();
        string? observedAmbient = "unset";
        Activity? observedActivity = activity;
        var logger = new CallbackLogger(() =>
        {
            observedAmbient = ambient.Value;
            observedActivity = Activity.Current;
        });
        var flusher = new RecordingFlusher
        {
            TraceAction = _ =>
            {
                Assert.Equal("request-secret", ambient.Value);
                Assert.Same(activity, Activity.Current);
                return false;
            }
        };
        var service = CreateService(flusher, logger);
        Task stop;
        if (alreadySuppressed)
        {
            using (ExecutionContext.SuppressFlow())
            {
                stop = service.StopAsync(CancellationToken.None);
                Assert.True(ExecutionContext.IsFlowSuppressed());
            }
        }
        else
        {
            stop = service.StopAsync(CancellationToken.None);
        }

        await stop;
        await service.DiagnosticCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(observedAmbient);
        Assert.Null(observedActivity);
        Assert.Equal("request-secret", ambient.Value);
        Assert.Same(activity, Activity.Current);
        Assert.False(ExecutionContext.IsFlowSuppressed());
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("request-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReentrantLoggerJoinsSameStopWithoutRetryOrDeadlock()
    {
        AgentTelemetryShutdownService? service = null;
        var logger = new CallbackLogger(() => service!.StopAsync(CancellationToken.None).GetAwaiter().GetResult());
        var flusher = new RecordingFlusher { TraceAction = _ => false, MetricAction = _ => false };
        service = CreateService(flusher, logger);
        await service.StopAsync(CancellationToken.None);
        await service.DiagnosticCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["traces", "metrics"], flusher.Calls);
        Assert.Equal(2, logger.Entries.Count);
        Assert.Equal(0, service.FaultedDiagnosticCount);
    }

    [Fact]
    public async Task ExporterExceptionsRemainRedactedAndLoggerFailureDoesNotRetry()
    {
        const string secret = "https://collector.example/?credential=secret";
        var flusher = new RecordingFlusher
        {
            TraceAction = _ => throw new InvalidOperationException(secret),
            MetricAction = _ => false
        };
        var logger = new CallbackLogger(() => { });
        var service = CreateService(flusher, logger);
        await service.StopAsync(CancellationToken.None);
        await service.DiagnosticCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains("failed without exposing exporter payload", logger.Entries.First().Message, StringComparison.Ordinal);
        Assert.Contains("did not complete successfully", logger.Entries.Last().Message, StringComparison.Ordinal);
        Assert.All(logger.Entries, entry =>
        {
            Assert.Null(entry.Exception);
            Assert.DoesNotContain(secret, entry.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task RealSdkAndHostStillShutDownMetricsWhileFailureLoggerIsBlocked()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var meter = new Meter("CodingAgent.Tests.ShutdownIsolation");
        var counter = meter.CreateCounter<long>("shutdown-isolation-count");
        var processor = new FailingShutdownProcessor();
        var exporter = new CountingMetricExporter();
        var logger = new CallbackLogger(() =>
        {
            entered.Set();
            release.Wait();
        });
        using var host = new HostBuilder().ConfigureServices((_, services) =>
        {
            services.AddSingleton<TracerProvider>(_ => Sdk.CreateTracerProviderBuilder().AddProcessor(processor).Build());
            services.AddSingleton<MeterProvider>(_ => Sdk.CreateMeterProviderBuilder().AddMeter(meter.Name)
                .AddReader(new BaseExportingMetricReader(exporter)).Build());
            services.AddSingleton<IAgentTelemetryProviderShutdown, AgentTelemetryProviderShutdown>();
            services.AddSingleton<IOptions<AgentObservabilityOptions>>(
                Options.Create(new AgentObservabilityOptions { ShutdownFlushTimeoutMilliseconds = 1_000 }));
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<ILogger<AgentTelemetryShutdownService>>(logger);
            services.AddSingleton<AgentTelemetryShutdownService>();
            services.AddHostedService(provider => provider.GetRequiredService<AgentTelemetryShutdownService>());
        }).Build();
        await host.StartAsync();
        counter.Add(7);
        var service = host.Services.GetRequiredService<AgentTelemetryShutdownService>();
        var stop = Task.Run(() => host.StopAsync());
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            await stop.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, processor.ShutdownCalls);
            Assert.True(exporter.Exports > 0);
            Assert.Equal(0, processor.Disposals);
            Assert.False(service.DiagnosticCompletion.IsCompleted);
        }
        finally
        {
            release.Set();
            await stop.WaitAsync(TimeSpan.FromSeconds(10));
            await service.DiagnosticCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        host.Dispose();
        Assert.Equal(1, processor.Disposals);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _now;

        public override long TimestampFrequency => 1_000;

        public override long GetTimestamp() => Volatile.Read(ref _now);

        public void Advance(long milliseconds) => Interlocked.Add(ref _now, milliseconds);
    }

    private sealed class FailingShutdownProcessor : BaseProcessor<Activity>
    {
        public int ShutdownCalls;
        public int Disposals;

        protected override bool OnShutdown(int timeoutMilliseconds)
        {
            Interlocked.Increment(ref ShutdownCalls);
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Increment(ref Disposals);
            }

            base.Dispose(disposing);
        }
    }

    private sealed class CountingMetricExporter : BaseExporter<Metric>
    {
        public int Exports;

        public override ExportResult Export(in Batch<Metric> batch)
        {
            Interlocked.Increment(ref Exports);
            return ExportResult.Success;
        }
    }

    private static AgentTelemetryShutdownService CreateService(
        IAgentTelemetryProviderShutdown flusher,
        ILogger<AgentTelemetryShutdownService> logger,
        TimeProvider? timeProvider = null) => new(
            flusher,
            Options.Create(new AgentObservabilityOptions { ShutdownFlushTimeoutMilliseconds = 1_000 }),
            timeProvider ?? TimeProvider.System,
            logger);

    private sealed class RecordingFlusher : IAgentTelemetryProviderShutdown
    {
        public ConcurrentQueue<string> Calls { get; } = new();

        public Func<int, bool> TraceAction { get; init; } = _ => true;

        public Func<int, bool> MetricAction { get; init; } = _ => true;

        public bool ShutdownTraces(int timeoutMilliseconds)
        {
            Calls.Enqueue("traces");
            return TraceAction(timeoutMilliseconds);
        }

        public bool ShutdownMetrics(int timeoutMilliseconds)
        {
            Calls.Enqueue("metrics");
            return MetricAction(timeoutMilliseconds);
        }
    }

    private sealed class CallbackLogger(Action callback, bool blockOnlyFirst = false)
        : ILogger<AgentTelemetryShutdownService>
    {
        private int _calls;

        public ConcurrentQueue<(string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var call = Interlocked.Increment(ref _calls);
            if (!blockOnlyFirst || call == 1)
            {
                callback();
            }

            Entries.Enqueue((formatter(state, exception), exception));
        }
    }
}
