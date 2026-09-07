using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace CodingAgent.IntegrationTests;

// Actual SDK batch/periodic workers, not a fake provider returning a canned bool.
// Synthetic exporter callbacks deliberately separate dequeue, completion and result.
[Collection(ProcessTelemetryCollection.Name)]
public sealed class TelemetryProviderShutdownTests
{
    [Theory]
    [InlineData(ExportResult.Success)]
    [InlineData(ExportResult.Failure)]
    public async Task HostStopWaitsForDequeuedTraceExportBeforeFinalMetricShutdown(ExportResult outcome)
    {
        using var fixture = new Providers(blockTraces: true, traceOutcome: outcome, batchSize: 1);
        var observed = new ObservedShutdown(new AgentTelemetryProviderShutdown(fixture.Traces, fixture.Metrics));
        using var host = new HostBuilder().ConfigureServices((_, services) =>
        {
            services.AddSingleton(fixture.Traces);
            services.AddSingleton(fixture.Metrics);
            services.AddSingleton<IAgentTelemetryProviderShutdown>(observed);
            services.AddSingleton<IOptions<AgentObservabilityOptions>>(
                Options.Create(new AgentObservabilityOptions { ShutdownFlushTimeoutMilliseconds = 5_000 }));
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<ILogger<AgentTelemetryShutdownService>>(
                NullLogger<AgentTelemetryShutdownService>.Instance);
            services.AddSingleton<AgentTelemetryShutdownService>();
            services.AddHostedService(provider => provider.GetRequiredService<AgentTelemetryShutdownService>());
        }).Build();
        await host.StartAsync();
        fixture.AddSpans(1);
        fixture.Counter.Add(7);
        await fixture.TraceExporter.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var service = host.Services.GetRequiredService<AgentTelemetryShutdownService>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = Task.Run(async () => { started.SetResult(); await host.StopAsync(); });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await observed.TraceCalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotSame(stop, await Task.WhenAny(stop, Task.Delay(150)));
            Assert.Equal(0, fixture.TraceExporter.Completed);
            Assert.Equal(0, fixture.MetricExporter.Exports);
            Assert.Equal(0, fixture.TraceExporter.ShutdownCalls);
            Assert.False(service.StopAsync(CancellationToken.None).IsCompleted);
        }
        finally
        {
            fixture.TraceExporter.Release.Set();
            await stop.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(1, fixture.TraceExporter.Completed);
        Assert.Equal(1, fixture.TraceExporter.ShutdownCalls);
        Assert.Equal(1, fixture.MetricExporter.ShutdownCalls);
        Assert.Contains(7L, fixture.MetricExporter.Sums);
        Assert.Equal(["trace-export", "trace-shutdown", "metric-export", "metric-shutdown"], fixture.Order.ToArray());
        int exports = fixture.MetricExporter.Exports;
        await service.StopAsync(CancellationToken.None);
        Assert.Equal(exports, fixture.MetricExporter.Exports);
        Assert.Equal(1, fixture.TraceExporter.ShutdownCalls);
        Assert.Equal(1, fixture.MetricExporter.ShutdownCalls);
        Assert.Equal(0, fixture.TraceExporter.Disposals);
        Assert.Equal(0, fixture.MetricExporter.Disposals);
        // Shutdown success denotes worker/callback termination, not successful delivery:
        // the failure variant follows the same ownership and final collection contract.
        Assert.Equal(outcome, fixture.TraceExporter.LastResult);
        fixture.Dispose();
        Assert.Equal(1, fixture.TraceExporter.Disposals);
        Assert.Equal(1, fixture.MetricExporter.Disposals);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    public async Task TraceShutdownReportsTimeoutInsteadOfEmptyQueueSuccess(int timeout)
    {
        using var fixture = new Providers(blockTraces: true, batchSize: 1);
        fixture.AddSpans(1);
        await fixture.TraceExporter.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var providers = new AgentTelemetryProviderShutdown(fixture.Traces, fixture.Metrics);
        try
        {
            var watch = Stopwatch.StartNew();
            bool stopped = providers.ShutdownTraces(timeout);
            Assert.False(stopped);
            Assert.InRange(watch.ElapsedMilliseconds, timeout - 25L, timeout + 2_000L);
            Assert.Equal(0, fixture.TraceExporter.Completed);
        }
        finally
        {
            fixture.TraceExporter.Release.Set();
            await fixture.TraceExporter.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(ExportResult.Success)]
    [InlineData(ExportResult.Failure)]
    public async Task MetricShutdownIsTerminalRatherThanAnExtraFlush(ExportResult outcome)
    {
        const int intervalMilliseconds = 100;
        using var fixture = new Providers(metricOutcome: outcome, metricIntervalMilliseconds: intervalMilliseconds);
        fixture.Counter.Add(11);
        // Prove the actual periodic worker was live before testing its terminal state.
        await fixture.MetricExporter.Exported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        int periodicExports = fixture.MetricExporter.Exports;
        Assert.True(periodicExports >= 1);
        var providers = new AgentTelemetryProviderShutdown(fixture.Traces, fixture.Metrics);
        var service = CreateService(providers);
        await service.StopAsync(CancellationToken.None);
        Assert.Equal(1, fixture.TraceExporter.ShutdownCalls);
        Assert.Equal(1, fixture.MetricExporter.ShutdownCalls);
        int finalExports = fixture.MetricExporter.Exports;
        Assert.True(finalExports > periodicExports); // includes the final shutdown collection
        Assert.Contains(11L, fixture.MetricExporter.Sums);
        // Shutdown terminates periodic collection. It does NOT revoke the SDK's public
        // ForceFlush API: callers must not explicitly collect after terminal shutdown.
        fixture.Counter.Add(19);
        await Task.Delay(intervalMilliseconds * 4);
        Assert.Equal(finalExports, fixture.MetricExporter.Exports);
        await service.StopAsync(CancellationToken.None);
        Assert.Equal(finalExports, fixture.MetricExporter.Exports);
        fixture.Dispose();
        Assert.Equal(finalExports, fixture.MetricExporter.Exports);
        Assert.Equal(1, fixture.MetricExporter.ShutdownCalls);
        Assert.Equal(outcome, fixture.MetricExporter.LastResult);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(16)]
    [InlineData(32)]
    public async Task ShutdownDrainsAllAdmittedSpansIncludingPartialFinalBatch(int count)
    {
        using var fixture = new Providers(batchSize: 8);
        fixture.AddSpans(count);
        fixture.Counter.Add(count);
        var service = CreateService(new AgentTelemetryProviderShutdown(fixture.Traces, fixture.Metrics));
        await service.StopAsync(CancellationToken.None);
        Assert.Equal(count, fixture.TraceExporter.SpanCount);
        Assert.Equal(1, fixture.TraceExporter.ShutdownCalls);
        Assert.Equal(1, fixture.MetricExporter.ShutdownCalls);
        Assert.Contains((long)count, fixture.MetricExporter.Sums);
        int exports = fixture.TraceExporter.Completed;
        await service.StopAsync(CancellationToken.None);
        fixture.Dispose();
        Assert.Equal(exports, fixture.TraceExporter.Completed);
        Assert.Equal(1, fixture.TraceExporter.Disposals);
        Assert.Equal(1, fixture.MetricExporter.Disposals);
    }

    private static AgentTelemetryShutdownService CreateService(IAgentTelemetryProviderShutdown providers) => new(
        providers, Options.Create(new AgentObservabilityOptions { ShutdownFlushTimeoutMilliseconds = 5_000 }),
        TimeProvider.System, NullLogger<AgentTelemetryShutdownService>.Instance);

    private sealed class ObservedShutdown(IAgentTelemetryProviderShutdown inner) : IAgentTelemetryProviderShutdown
    {
        internal readonly TaskCompletionSource TraceCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ShutdownTraces(int timeoutMilliseconds)
        { TraceCalled.TrySetResult(); return inner.ShutdownTraces(timeoutMilliseconds); }
        public bool ShutdownMetrics(int timeoutMilliseconds) => inner.ShutdownMetrics(timeoutMilliseconds);
    }

    private sealed class Providers : IDisposable
    {
        private int _disposed;
        internal readonly ConcurrentQueue<string> Order = new();
        internal readonly TraceExporter TraceExporter;
        internal readonly MetricExporter MetricExporter;
        internal readonly TracerProvider Traces;
        internal readonly MeterProvider Metrics;
        internal readonly ActivitySource Source;
        internal readonly Meter Meter;
        internal readonly Counter<long> Counter;

        internal Providers(bool blockTraces = false, ExportResult traceOutcome = ExportResult.Success,
            ExportResult metricOutcome = ExportResult.Success, int batchSize = 8,
            int metricIntervalMilliseconds = 300_000)
        {
            string name = "CodingAgent.Tests.ProviderShutdown." + Guid.NewGuid().ToString("N");
            TraceExporter = new TraceExporter(Order, blockTraces, traceOutcome);
            MetricExporter = new MetricExporter(Order, metricOutcome);
            Traces = Sdk.CreateTracerProviderBuilder().AddSource(name)
                .AddProcessor(new BatchActivityExportProcessor(TraceExporter,
                    maxQueueSize: 64, scheduledDelayMilliseconds: 300_000,
                    exporterTimeoutMilliseconds: 5_000, maxExportBatchSize: batchSize)).Build();
            Metrics = Sdk.CreateMeterProviderBuilder().AddMeter(name)
                .AddReader(new PeriodicExportingMetricReader(MetricExporter, metricIntervalMilliseconds, 5_000)).Build();
            Source = new ActivitySource(name); Meter = new Meter(name);
            Counter = Meter.CreateCounter<long>("shutdown-final-total");
        }

        internal void AddSpans(int count)
        {
            for (int i = 0; i < count; i++)
            {
                using var activity = Source.StartActivity("synthetic-shutdown-span");
                Assert.NotNull(activity);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            TraceExporter.Release.Set();
            Traces.Dispose(); Metrics.Dispose(); Source.Dispose(); Meter.Dispose();
            TraceExporter.Release.Dispose();
        }
    }

    private sealed class TraceExporter(ConcurrentQueue<string> order, bool block, ExportResult outcome) : BaseExporter<Activity>
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new(!block);
        internal int Completed, SpanCount, ShutdownCalls, Disposals;
        internal ExportResult LastResult;

        public override ExportResult Export(in Batch<Activity> batch)
        {
            // Consume the actual SDK circular-buffer batch BEFORE announcing entry.
            foreach (var _ in batch) Interlocked.Increment(ref SpanCount);
            Entered.TrySetResult();
            try
            {
                if (!Release.Wait(TimeSpan.FromSeconds(10))) return ExportResult.Failure;
                order.Enqueue("trace-export"); LastResult = outcome;
                Interlocked.Increment(ref Completed); return outcome;
            }
            finally { Finished.TrySetResult(); }
        }
        protected override bool OnShutdown(int timeoutMilliseconds)
        { Interlocked.Increment(ref ShutdownCalls); order.Enqueue("trace-shutdown"); return true; }
        protected override void Dispose(bool disposing)
        { if (disposing) Interlocked.Increment(ref Disposals); base.Dispose(disposing); }
    }

    private sealed class MetricExporter(ConcurrentQueue<string> order, ExportResult outcome) : BaseExporter<Metric>
    {
        internal readonly TaskCompletionSource Exported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<long> Sums = new();
        internal int Exports, ShutdownCalls, Disposals;
        internal ExportResult LastResult;
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
                foreach (ref readonly var point in metric.GetMetricPoints()) Sums.Enqueue(point.GetSumLong());
            order.Enqueue("metric-export"); LastResult = outcome;
            Interlocked.Increment(ref Exports); Exported.TrySetResult(); return outcome;
        }
        protected override bool OnShutdown(int timeoutMilliseconds)
        { Interlocked.Increment(ref ShutdownCalls); order.Enqueue("metric-shutdown"); return true; }
        protected override void Dispose(bool disposing)
        { if (disposing) Interlocked.Increment(ref Disposals); base.Dispose(disposing); }
    }
}
