using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Observability;
using CodingAgent.Application.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class TelemetryLifecycleTests
{
    [Theory]
    [InlineData(999, 60, "ShutdownFlushTimeoutMilliseconds must be between 1000 and 300000")]
    [InlineData(300_001, 60, "ShutdownFlushTimeoutMilliseconds must be between 1000 and 300000")]
    [InlineData(65_000, 0, "SelfDiagnosticsLogIntervalSeconds must be between 1 and 3600")]
    [InlineData(65_000, 3_601, "SelfDiagnosticsLogIntervalSeconds must be between 1 and 3600")]
    public void InvalidTelemetryLifecycleSetting_IsRejected(
        int shutdownFlushTimeoutMilliseconds,
        int selfDiagnosticsLogIntervalSeconds,
        string expectedFailure)
    {
        var validator = new AgentObservabilityOptionsValidator(isProduction: false);
        var configured = new AgentObservabilityOptions
        {
            ShutdownFlushTimeoutMilliseconds = shutdownFlushTimeoutMilliseconds,
            SelfDiagnosticsLogIntervalSeconds = selfDiagnosticsLogIntervalSeconds
        };

        var result = validator.Validate(Options.DefaultName, configured);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures!, failure =>
            failure.Contains(expectedFailure, StringComparison.Ordinal));
    }

    [Fact]
    public void ProductionTelemetryShutdownBudget_ReservesTwoSignalExportsAndSafetyMargin()
    {
        var validator = new AgentObservabilityOptionsValidator(isProduction: true);
        var configured = new AgentObservabilityOptions
        {
            Enabled = true,
            RequireExporterInProduction = false,
            RequireMutualTlsInProduction = false,
            ShutdownFlushTimeoutMilliseconds = 64_999,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "https://collector.example.test:4317",
                ExportTimeoutMilliseconds = 30_000
            }
        };

        var rejected = validator.Validate(Options.DefaultName, configured);
        configured.ShutdownFlushTimeoutMilliseconds = 65_000;
        var accepted = validator.Validate(Options.DefaultName, configured);

        Assert.False(rejected.Succeeded);
        Assert.Contains(rejected.Failures!, failure =>
            failure.Contains("two sequential OTLP signal export timeouts", StringComparison.Ordinal));
        Assert.True(accepted.Succeeded);
    }

    [Fact]
    public async Task ShutdownService_ShutsDownTracesThenMetricsWithinOneSharedDeadline()
    {
        var timeProvider = new ManualTimeProvider();
        var flusher = new RecordingTelemetryFlusher
        {
            TraceAction = timeoutMilliseconds =>
            {
                Assert.Equal(1_000, timeoutMilliseconds);
                timeProvider.AdvanceMilliseconds(400);
                return true;
            },
            MetricAction = timeoutMilliseconds =>
            {
                Assert.InRange(timeoutMilliseconds, 599, 600);
                return true;
            }
        };
        var service = CreateShutdownService(flusher, timeProvider, timeoutMilliseconds: 1_000);

        await service.StopAsync(CancellationToken.None);

        Assert.Equal(["traces", "metrics"], flusher.Calls);
    }

    [Fact]
    public async Task ShutdownService_IsolatesFalseExceptionCancellationAndDeadlineFailures()
    {
        const string secret = "https://collector.example.test/?credential=shutdown-secret";
        var logger = new CapturingLogger<AgentTelemetryShutdownService>();
        var timeProvider = new ManualTimeProvider();
        var flusher = new RecordingTelemetryFlusher
        {
            TraceAction = _ => throw new InvalidOperationException(secret),
            MetricAction = _ => false
        };
        var service = CreateShutdownService(flusher, timeProvider, 1_000, logger);

        await service.StopAsync(CancellationToken.None);
        await service.DiagnosticCompletion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["traces", "metrics"], flusher.Calls);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("failed", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("did not complete", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains(secret, StringComparison.Ordinal));
        Assert.All(logger.Entries, entry => Assert.Null(entry.Exception));

        var deadlineFlusher = new RecordingTelemetryFlusher
        {
            TraceAction = _ =>
            {
                timeProvider.AdvanceMilliseconds(1_001);
                return true;
            }
        };
        var deadlineService = CreateShutdownService(deadlineFlusher, timeProvider, 1_000, logger);
        await deadlineService.StopAsync(CancellationToken.None);
        await deadlineService.DiagnosticCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["traces"], deadlineFlusher.Calls);
        Assert.Contains(logger.Entries, entry =>
            entry.Message.Contains("exhausted its shared deadline", StringComparison.Ordinal));

        var canceledFlusher = new RecordingTelemetryFlusher();
        var canceledService = CreateShutdownService(canceledFlusher, timeProvider, 1_000, logger);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await canceledService.StopAsync(cancellation.Token);
        await canceledService.DiagnosticCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(canceledFlusher.Calls);
    }

    [Fact]
    public void HostedServiceOrder_StopsBusinessBeforeProviderShutdownAndKeepsDiagnosticsAliveDuringDisposal()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();
        var flusher = factory.Services.GetRequiredService<IAgentTelemetryProviderShutdown>();
        Assert.True(flusher.ShutdownTraces(1_000));
        Assert.True(flusher.ShutdownMetrics(1_000));
        var hostedServices = factory.Services.GetServices<IHostedService>().ToArray();

        var selfDiagnosticsIndex = Array.FindIndex(hostedServices, service =>
            service is AgentSelfDiagnosticsStartupService);
        var sdkIndex = Array.FindIndex(hostedServices, service =>
            service.GetType().Name.Contains("TelemetryHostedService", StringComparison.Ordinal));
        var shutdownIndex = Array.FindIndex(hostedServices, service =>
            service is AgentTelemetryShutdownService);
        var jobManagerIndex = Array.FindIndex(hostedServices, service => service is AgentJobManager);
        var registrationOrder = string.Join(
            Environment.NewLine,
            hostedServices.Select((service, index) => $"{index}: {service.GetType().FullName}"));

        Assert.Equal(0, sdkIndex);
        Assert.True(selfDiagnosticsIndex > sdkIndex, registrationOrder);
        Assert.True(shutdownIndex > selfDiagnosticsIndex, registrationOrder);
        Assert.True(jobManagerIndex > shutdownIndex, registrationOrder);
    }

    [Fact]
    public void PipelineHeartbeat_IsAConstantLowCardinalityObservableGauge()
    {
        Instrument? published = null;
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.OpenTelemetryPipelineHeartbeatMetricName)
            {
                published = instrument;
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, value, tags.ToArray())));
        listener.Start();

        listener.RecordObservableInstruments();

        var instrument = Assert.IsType<ObservableGauge<long>>(published);
        Assert.Equal("1.0.0", instrument.Meter.Version);
        Assert.Equal("{heartbeat}", instrument.Unit);
        var measurement = Assert.Single(
            measurements,
            current => current.Name == AgentDiagnostics.OpenTelemetryPipelineHeartbeatMetricName);
        Assert.Equal(1, measurement.Value);
        Assert.Empty(measurement.Tags);
    }

    [Fact]
    public void SelfDiagnostics_RateLimitsLogsWithoutPayloadAndRecordsBoundedMetrics()
    {
        const string secretPayload = "Authorization=Bearer self-diagnostic-secret";
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is
                    AgentDiagnostics.OpenTelemetrySelfDiagnosticEventMetricName or
                    AgentDiagnostics.OpenTelemetryDroppedItemMetricName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, measurement, tags.ToArray())));
        meterListener.Start();

        var logger = new CapturingLogger<AgentOpenTelemetrySelfDiagnostics>();
        var timeProvider = new ManualTimeProvider();
        using var diagnostics = new AgentOpenTelemetrySelfDiagnostics(
            logger,
            Options.Create(new AgentObservabilityOptions
            {
                SelfDiagnosticsLogIntervalSeconds = 60
            }),
            timeProvider);
        object?[] exporterPayload = ["https://collector.example.test", secretPayload, secretPayload];

        diagnostics.ProcessEvent(
            AgentOpenTelemetrySelfDiagnostics.OtlpExporterEventSourceName,
            eventId: 17,
            EventLevel.Error,
            exporterPayload);
        diagnostics.ProcessEvent(
            AgentOpenTelemetrySelfDiagnostics.OtlpExporterEventSourceName,
            eventId: 17,
            EventLevel.Error,
            exporterPayload);

        Assert.True(SpinWait.SpinUntil(() => diagnostics.Retained == 0, TimeSpan.FromSeconds(5)));
        Assert.Single(logger.Entries);
        timeProvider.AdvanceMilliseconds(60_000);
        diagnostics.ProcessEvent(
            AgentOpenTelemetrySelfDiagnostics.OtlpExporterEventSourceName,
            eventId: 17,
            EventLevel.Error,
            exporterPayload);
        diagnostics.ProcessEvent(
            AgentOpenTelemetrySelfDiagnostics.SdkEventSourceName,
            eventId: 32,
            EventLevel.Warning,
            ["BatchActivityExportProcessor", "OtlpTraceExporter", 7L]);

        Assert.True(SpinWait.SpinUntil(() => diagnostics.Retained == 0, TimeSpan.FromSeconds(5)));
        Assert.Equal(3, logger.Entries.Count);
        var rateLimitedEntry = logger.Entries.Single(entry =>
            Equals(entry.Properties.GetValueOrDefault("EventId"), 17) &&
            Equals(entry.Properties.GetValueOrDefault("SuppressedCount"), 1L));
        Assert.Equal(2L, rateLimitedEntry.Properties.GetValueOrDefault("OccurrenceCount"));
        Assert.All(logger.Entries, entry =>
        {
            Assert.DoesNotContain(secretPayload, entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(secretPayload, string.Join('|', entry.Properties.Values), StringComparison.Ordinal);
            Assert.Null(entry.Exception);
        });

        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentDiagnostics.OpenTelemetrySelfDiagnosticEventMetricName &&
            measurement.Value == 1 &&
            measurement.HasTag("source", "otlp_exporter") &&
            measurement.HasTag("event_id", 17) &&
            measurement.HasTag("kind", "http_failure") &&
            measurement.HasTag("severity", "error"));
        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentDiagnostics.OpenTelemetryDroppedItemMetricName &&
            measurement.Value == 7 &&
            measurement.HasTag("source", "sdk") &&
            measurement.HasTag("event_id", 32) &&
            measurement.HasTag("kind", "batch_queue_full_drop") &&
            measurement.HasTag("severity", "warning"));
    }

    [Fact]
    public void BatchQueueOverflow_EmitsRecognizedSdkDropDiagnostic()
    {
        var logger = new CapturingLogger<AgentOpenTelemetrySelfDiagnostics>();
        using var diagnostics = new AgentOpenTelemetrySelfDiagnostics(
            logger,
            Options.Create(new AgentObservabilityOptions()),
            TimeProvider.System);
        using var source = new ActivitySource("CodingAgent.Tests.TelemetryQueueOverflow");
        var exporter = new BlockingActivityExporter();
        var provider = Sdk.CreateTracerProviderBuilder()
            .AddSource(source.Name)
            .SetSampler(new AlwaysOnSampler())
            .AddProcessor(new BatchActivityExportProcessor(
                exporter,
                maxQueueSize: 2,
                scheduledDelayMilliseconds: 100,
                exporterTimeoutMilliseconds: 5_000,
                maxExportBatchSize: 1))
            .Build();

        try
        {
            using (source.StartActivity("first"))
            {
            }
            Assert.True(exporter.ExportStarted.Wait(TimeSpan.FromSeconds(5)));

            for (var index = 0; index < 100; index++)
            {
                using var activity = source.StartActivity("overflow");
            }
        }
        finally
        {
            exporter.ReleaseExport.Set();
            provider.Dispose();
        }

        Assert.True(
            SpinWait.SpinUntil(
                () => logger.Entries.Any(entry =>
                    Equals(entry.Properties.GetValueOrDefault("EventId"), 32) &&
                    Equals(entry.Properties.GetValueOrDefault("Kind"), "batch_queue_full_drop")),
                TimeSpan.FromSeconds(5)),
            "OpenTelemetry SDK queue overflow did not produce the bounded drop diagnostic.");
    }

    private static AgentTelemetryShutdownService CreateShutdownService(
        IAgentTelemetryProviderShutdown flusher,
        TimeProvider timeProvider,
        int timeoutMilliseconds,
        CapturingLogger<AgentTelemetryShutdownService>? logger = null) =>
        new(
            flusher,
            Options.Create(new AgentObservabilityOptions
            {
                ShutdownFlushTimeoutMilliseconds = timeoutMilliseconds
            }),
            timeProvider,
            logger ?? new CapturingLogger<AgentTelemetryShutdownService>());

    private sealed class RecordingTelemetryFlusher : IAgentTelemetryProviderShutdown
    {
        public List<string> Calls { get; } = [];

        public Func<int, bool> TraceAction { get; init; } = _ => true;

        public Func<int, bool> MetricAction { get; init; } = _ => true;

        public bool ShutdownTraces(int timeoutMilliseconds)
        {
            Calls.Add("traces");
            return TraceAction(timeoutMilliseconds);
        }

        public bool ShutdownMetrics(int timeoutMilliseconds)
        {
            Calls.Add("metrics");
            return MetricAction(timeoutMilliseconds);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => 1_000;

        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        public void AdvanceMilliseconds(long milliseconds) =>
            Interlocked.Add(ref _timestamp, milliseconds);
    }

    private sealed class BlockingActivityExporter : BaseExporter<Activity>
    {
        public ManualResetEventSlim ExportStarted { get; } = new(initialState: false);

        public ManualResetEventSlim ReleaseExport { get; } = new(initialState: false);

        public override ExportResult Export(in Batch<Activity> batch)
        {
            ExportStarted.Set();
            return ReleaseExport.Wait(TimeSpan.FromSeconds(5))
                ? ExportResult.Success
                : ExportResult.Failure;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ReleaseExport.Set();
                ExportStarted.Dispose();
                ReleaseExport.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<CapturedLogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values
                    .Where(pair => !string.Equals(pair.Key, "{OriginalFormat}", StringComparison.Ordinal))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                : new Dictionary<string, object?>(StringComparer.Ordinal);
            Entries.Enqueue(new CapturedLogEntry(
                logLevel,
                formatter(state, exception),
                exception,
                properties));
        }
    }

    private sealed record CapturedLogEntry(
        LogLevel Level,
        string Message,
        Exception? Exception,
        IReadOnlyDictionary<string, object?> Properties);

    private sealed record CapturedMeasurement(
        string Name,
        long Value,
        KeyValuePair<string, object?>[] Tags)
    {
        public bool HasTag(string key, object value) =>
            Tags.Any(tag => string.Equals(tag.Key, key, StringComparison.Ordinal) && Equals(tag.Value, value));
    }
}
