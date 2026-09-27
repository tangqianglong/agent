using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Observability;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class ObservabilityTests
{
    private const string ProcessInstanceToken = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task DevelopmentWithoutCollector_StartsAndExportsCustomProcessMetrics()
    {
        var exporter = new CapturingMetricExporter();
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddOpenTelemetry().WithMetrics(metrics =>
                    metrics.AddReader(new PeriodicExportingMetricReader(
                        exporter,
                        exportIntervalMilliseconds: 300_000,
                        exportTimeoutMilliseconds: 5_000)));
            });
        });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/ready", CancellationToken.None);
        var meterProvider = factory.Services.GetRequiredService<MeterProvider>();
        var processMetrics = factory.Services.GetRequiredService<AgentProcessMetrics>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(processMetrics);
        Assert.True(AgentDiagnostics.ActivitySource.HasListeners());
        Assert.True(AgentDiagnostics.TryRecordJobCreated("local"));
        Assert.True(AgentDiagnostics.TryRecordHttpRequestBodyRejection("declared-too-large"));
        Assert.True(meterProvider.ForceFlush(timeoutMilliseconds: 5_000));
        // Readiness metric publication is intentionally detached from the response critical path.
        using var readinessExportDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!exporter.MetricNames.Contains(AgentReadinessCoordinator.ExecutionMetricName) ||
            !exporter.MetricNames.Contains(AgentReadinessCoordinator.DurationMetricName))
        {
            await Task.Delay(10, readinessExportDeadline.Token);
            Assert.True(meterProvider.ForceFlush(timeoutMilliseconds: 5_000));
        }
        Assert.Contains(AgentProcessMetrics.WorkingSetMetricName, exporter.MetricNames);
        Assert.Contains(AgentProcessMetrics.CpuTimeMetricName, exporter.MetricNames);
        Assert.Contains(AgentProcessMetrics.ThreadCountMetricName, exporter.MetricNames);
        Assert.Contains(AgentReadinessCoordinator.ExecutionMetricName, exporter.MetricNames);
        Assert.Contains(AgentReadinessCoordinator.DurationMetricName, exporter.MetricNames);
        Assert.Contains(AgentReadinessCoordinator.ActiveExecutionMetricName, exporter.MetricNames);
        Assert.Contains(
            AgentReadinessCoordinator.AbandonedRetainedExecutionMetricName,
            exporter.MetricNames);
        Assert.Contains(
            AgentDiagnostics.OpenAIRequestBufferBytesQueuedMetricName,
            exporter.MetricNames);
        Assert.Contains(
            AgentDiagnostics.HttpCorrelationIdResolutionMetricName,
            exporter.MetricNames);
        Assert.Contains(
            AgentDiagnostics.HttpRequestBodyRejectionMetricName,
            exporter.MetricNames);

        if (OperatingSystem.IsWindows())
            Assert.Contains(AgentProcessMetrics.HandleCountMetricName, exporter.MetricNames);
        else
            Assert.DoesNotContain(AgentProcessMetrics.HandleCountMetricName, exporter.MetricNames);
    }

    [Fact]
    public void AdmissionWaitHistogramAdvice_IsAppliedByConfiguredSdk()
    {
        var exporter = new CapturingHistogramExporter();
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddOpenTelemetry().WithMetrics(metrics =>
                    metrics.AddReader(new PeriodicExportingMetricReader(
                        exporter,
                        exportIntervalMilliseconds: 300_000,
                        exportTimeoutMilliseconds: 5_000)));
            });
        });
        using var client = factory.CreateClient();

        AgentDiagnostics.OpenAIRequestBufferAdmissionWait.Record(
            0.25,
            new KeyValuePair<string, object?>("outcome", "granted"));
        AgentDiagnostics.OpenAIResponseBufferAdmissionWait.Record(
            5,
            new KeyValuePair<string, object?>("outcome", "capacity-timeout"));

        var meterProvider = factory.Services.GetRequiredService<MeterProvider>();
        Assert.True(meterProvider.ForceFlush(timeoutMilliseconds: 5_000));

        double[] expectedBoundaries =
            [0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10];
        Assert.Equal(
            expectedBoundaries,
            exporter.GetFiniteBoundaries(AgentDiagnostics.OpenAIRequestBufferAdmissionWaitMetricName));
        Assert.Equal(
            expectedBoundaries,
            exporter.GetFiniteBoundaries(AgentDiagnostics.OpenAIResponseBufferAdmissionWaitMetricName));
    }

    [Fact]
    public void WorkspaceMaterializationHistogramAdvice_IsAppliedByConfiguredSdk()
    {
        var exporter = new CapturingHistogramExporter();
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddOpenTelemetry().WithMetrics(metrics =>
                    metrics.AddReader(new PeriodicExportingMetricReader(
                        exporter,
                        exportIntervalMilliseconds: 300_000,
                        exportTimeoutMilliseconds: 5_000)));
            });
        });
        using var client = factory.CreateClient();

        Assert.True(AgentDiagnostics.TryRecordRestrictedWorkspaceMaterialization(
            "durable",
            "completed",
            "none",
            durationSeconds: 30,
            entriesObserved: 100_000,
            filesObserved: 50_000,
            bytesCompleted: 512_000_000));

        var meterProvider = factory.Services.GetRequiredService<MeterProvider>();
        Assert.True(meterProvider.ForceFlush(timeoutMilliseconds: 5_000));

        Assert.Equal(
            new double[] { 0, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 900 },
            exporter.GetFiniteBoundaries(
                AgentDiagnostics.RestrictedWorkspaceMaterializationDurationMetricName));
        Assert.Equal(
            new double[] { 0, 1, 10, 100, 1_000, 10_000, 50_000, 100_000, 250_000 },
            exporter.GetFiniteBoundaries(
                AgentDiagnostics.RestrictedWorkspaceMaterializationEntriesMetricName));
        Assert.Equal(
            new double[] { 0, 1, 10, 100, 1_000, 10_000, 50_000, 100_000 },
            exporter.GetFiniteBoundaries(
                AgentDiagnostics.RestrictedWorkspaceMaterializationFilesMetricName));
        Assert.Equal(
            new double[] { 0, 4_096, 65_536, 1_048_576, 16_777_216, 67_108_864, 268_435_456, 512_000_000, 1_000_000_000, 5_000_000_000 },
            exporter.GetFiniteBoundaries(
                AgentDiagnostics.RestrictedWorkspaceMaterializationBytesMetricName));
    }

    [Fact]
    public void RunFinalizationMetrics_AreObservableWithStableLowCardinalityTags()
    {
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is
                    AgentDiagnostics.RunFinalizationRecoveryMetricName or
                    AgentDiagnostics.RunAttemptSnapshotReconciliationMetricName or
                    AgentDiagnostics.RunAttemptSnapshotPersistenceFailureMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, measurement, tags.ToArray())));
        listener.Start();

        Assert.True(AgentDiagnostics.TryRecordRunFinalizationRecovery(
            "Succeeded",
            "snapshot_persistence"));
        Assert.True(AgentDiagnostics.TryRecordRunAttemptSnapshotReconciliation("Succeeded"));
        Assert.True(AgentDiagnostics.TryRecordRunAttemptSnapshotPersistenceFailure(
            "finalization",
            "Succeeded"));
        Assert.True(AgentDiagnostics.TryRecordRunAttemptSnapshotPersistenceFailure(
            "terminal",
            "Succeeded"));

        Assert.Contains(measurements, measurement =>
            measurement.Name == "coding_agent.run_finalization.recoveries" &&
            measurement.Value == 1 &&
            measurement.HasTag("target_status", "Succeeded") &&
            measurement.HasTag("reason", "snapshot_persistence"));
        Assert.Contains(measurements, measurement =>
            measurement.Name == "coding_agent.run_attempt.snapshot_reconciliations" &&
            measurement.Value == 1 &&
            measurement.HasTag("status", "Succeeded"));
        Assert.Contains(measurements, measurement =>
            measurement.Name == "coding_agent.run_attempt.snapshot_persistence_failures" &&
            measurement.Value == 1 &&
            measurement.HasTag("stage", "finalization") &&
            measurement.HasTag("status", "Succeeded"));
        Assert.Contains(measurements, measurement =>
            measurement.Name == "coding_agent.run_attempt.snapshot_persistence_failures" &&
            measurement.Value == 1 &&
            measurement.HasTag("stage", "terminal") &&
            measurement.HasTag("status", "Succeeded"));
    }

    [Fact]
    public void RunRecoveryMetrics_RejectUnknownPersistenceStage()
    {
        Assert.False(AgentDiagnostics.TryRecordRunAttemptSnapshotPersistenceFailure(
            "unknown",
            "Succeeded"));
    }

    [Theory]
    [InlineData("Running")]
    [InlineData("Preparing")]
    [InlineData("succeeded")]
    [InlineData("")]
    public void RunRecoveryMetrics_RejectNonTerminalOrNonCanonicalStatus(string status)
    {
        Assert.False(AgentDiagnostics.TryRecordRunAttemptSnapshotPersistenceFailure("terminal", status));
        Assert.False(AgentDiagnostics.TryRecordRunAttemptSnapshotReconciliation(status));
        Assert.False(AgentDiagnostics.TryRecordRunFinalizationRecovery(status));
    }

    [Fact]
    public void RunRecoveryMetrics_RejectUnknownRecoveryReason()
    {
        Assert.False(AgentDiagnostics.TryRecordRunFinalizationRecovery(
            "Succeeded",
            "dynamic-reason"));
    }

    [Fact]
    public void DurableTokenBudgetMetrics_AreObservableWithOnlyDocumentedLowCardinalityTags()
    {
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        var metricNames = new HashSet<string>(StringComparer.Ordinal)
        {
            AgentDiagnostics.LlmTokensSettledMetricName,
            AgentDiagnostics.LlmTokenBudgetExhaustionMetricName,
            AgentDiagnostics.LlmTokenUsageMissingMetricName,
            AgentDiagnostics.LlmTokenUsageInvalidMetricName,
            AgentDiagnostics.LlmTokenSettlementConflictMetricName,
            AgentDiagnostics.LlmTokenSettlementErrorMetricName
        };
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && metricNames.Contains(instrument.Name))
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, measurement, tags.ToArray())));
        listener.Start();

        foreach (var tokenType in new[] { "input", "output", "total" })
        {
            Assert.True(AgentDiagnostics.TryRecordLlmTokensSettled(
                tokenType,
                tokenType == "total" ? 18 : tokenType == "input" ? 11 : 7));
        }
        foreach (var budgetType in new[] { "input", "output", "total" })
            Assert.True(AgentDiagnostics.TryRecordLlmTokenBudgetExhaustion(budgetType));
        Assert.True(AgentDiagnostics.TryRecordLlmTokenUsageMissing());
        Assert.True(AgentDiagnostics.TryRecordLlmTokenUsageInvalid());
        Assert.True(AgentDiagnostics.TryRecordLlmTokenSettlementConflict());
        Assert.True(AgentDiagnostics.TryRecordLlmTokenSettlementError());

        Assert.False(AgentDiagnostics.TryRecordLlmTokensSettled("model", 1));
        Assert.False(AgentDiagnostics.TryRecordLlmTokensSettled("input", 0));
        Assert.False(AgentDiagnostics.TryRecordLlmTokenBudgetExhaustion("operation.id"));
        Assert.Equal(10, measurements.Count);
        Assert.All(metricNames, metricName =>
            Assert.Contains(measurements, measurement => measurement.Name == metricName));
        Assert.All(new[] { "input", "output", "total" }, tokenType =>
            Assert.Contains(measurements, measurement =>
                measurement.Name == AgentDiagnostics.LlmTokensSettledMetricName &&
                measurement.HasTag("token.type", tokenType)));
        Assert.All(new[] { "input", "output", "total" }, budgetType =>
            Assert.Contains(measurements, measurement =>
                measurement.Name == AgentDiagnostics.LlmTokenBudgetExhaustionMetricName &&
                measurement.HasTag("budget.type", budgetType)));

        string[] forbiddenTags =
        [
            "job.id", "run.id", "run_attempt.id", "operation.id", "dispatch.id",
            "model", "endpoint", "prompt", "response"
        ];
        Assert.All(measurements, measurement =>
        {
            var allowedTag = measurement.Name switch
            {
                AgentDiagnostics.LlmTokensSettledMetricName => "token.type",
                AgentDiagnostics.LlmTokenBudgetExhaustionMetricName => "budget.type",
                _ => null
            };
            Assert.All(measurement.Tags, tag => Assert.Equal(allowedTag, tag.Key));
            Assert.DoesNotContain(measurement.Tags, tag => forbiddenTags.Contains(tag.Key, StringComparer.Ordinal));
        });
    }
    [Fact]
    public void ReaperOutcomeMetrics_AreFailureIsolatedAndBounded()
    {
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        var metricNames = new HashSet<string>(StringComparer.Ordinal)
        {
            AgentDiagnostics.CommandApprovalExpiryReaperMetricName,
            AgentDiagnostics.CommitRetentionReaperMetricName
        };
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && metricNames.Contains(instrument.Name))
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, measurement, tags.ToArray())));
        listener.Start();

        Assert.True(AgentDiagnostics.TryRecordCommandApprovalExpiryReaperOutcome("expired-requeued"));
        Assert.True(AgentDiagnostics.TryRecordCommandApprovalExpiryReaperOutcome("conflict", 51222));
        Assert.True(AgentDiagnostics.TryRecordCommandApprovalExpiryReaperOutcome("integrity-error", 51225));
        Assert.True(AgentDiagnostics.TryRecordCommitRetentionReaperOutcome("deleted"));
        Assert.True(AgentDiagnostics.TryRecordCommitRetentionReaperOutcome("manual-recovery"));

        Assert.False(AgentDiagnostics.TryRecordCommandApprovalExpiryReaperOutcome("tenant-controlled"));
        Assert.False(AgentDiagnostics.TryRecordCommandApprovalExpiryReaperOutcome("conflict"));
        Assert.False(AgentDiagnostics.TryRecordCommandApprovalExpiryReaperOutcome("conflict", 1205));
        Assert.False(AgentDiagnostics.TryRecordCommandApprovalExpiryReaperOutcome("expired-requeued", 51222));
        Assert.False(AgentDiagnostics.TryRecordCommitRetentionReaperOutcome("retention-id"));

        Assert.Equal(5, measurements.Count);
        Assert.All(measurements, measurement =>
        {
            Assert.Equal(1, measurement.Value);
            Assert.Contains(measurement.Tags, tag => tag.Key == "outcome");
            Assert.DoesNotContain(measurement.Tags, tag => tag.Key is not ("outcome" or "sql.error_number"));
        });
        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentDiagnostics.CommandApprovalExpiryReaperMetricName &&
            measurement.HasTag("outcome", "conflict") &&
            measurement.HasTag("sql.error_number", 51222));
        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentDiagnostics.CommitRetentionReaperMetricName &&
            measurement.HasTag("outcome", "manual-recovery") &&
            measurement.Tags.Length == 1);

        using var hostileListener = new MeterListener();
        hostileListener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && metricNames.Contains(instrument.Name))
                meterListener.EnableMeasurementEvents(instrument);
        };
        hostileListener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated hostile reaper metric listener"));
        hostileListener.Start();

        Assert.False(AgentDiagnostics.TryRecordCommandApprovalExpiryReaperOutcome("idempotent-replay"));
        Assert.False(AgentDiagnostics.TryRecordCommitRetentionReaperOutcome("already-missing"));
    }

    [Fact]
    public async Task UnreachableCollector_DoesNotBlockReadiness()
    {
        var settings = new Dictionary<string, string?>
        {
            ["OpenTelemetry:Enabled"] = "true",
            ["OpenTelemetry:Otlp:Enabled"] = "true",
            ["OpenTelemetry:Otlp:Endpoint"] = "http://127.0.0.1:1",
            ["OpenTelemetry:Otlp:AllowInsecureEndpoint"] = "true",
            ["OpenTelemetry:Otlp:Protocol"] = "HttpProtobuf",
            ["OpenTelemetry:Otlp:ExportTimeoutMilliseconds"] = "100",
            ["OpenTelemetry:Otlp:MetricExportIntervalMilliseconds"] = "1000",
            ["OpenTelemetry:Otlp:BatchScheduledDelayMilliseconds"] = "100"
        };
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(settings));
        });
        using var client = factory.CreateClient();

        var options = factory.Services
            .GetRequiredService<IOptions<AgentObservabilityOptions>>()
            .Value;
        Assert.True(options.Otlp.Enabled);
        Assert.Equal("http://127.0.0.1:1", options.Otlp.Endpoint);

        var beforeFailure = await client.GetAsync("/health/ready", CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, beforeFailure.StatusCode);

        Assert.True(AgentDiagnostics.TryRecordJobCreated("local"));
        // Readiness during a failed export is not host shutdown. The terminal shutdown
        // adapter deliberately does not expose an on-demand flush or delivery result.
        var metrics = factory.Services.GetRequiredService<MeterProvider>();
        Assert.False(metrics.ForceFlush(2_000));

        var afterFailure = await client.GetAsync("/health/ready", CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, afterFailure.StatusCode);
    }

    [Theory]
    [InlineData("Cumulative", MetricReaderTemporalityPreference.Cumulative)]
    [InlineData("delta", MetricReaderTemporalityPreference.Delta)]
    [InlineData("LOWMEMORY", MetricReaderTemporalityPreference.LowMemory)]
    public void MetricTemporalityPreference_MapsToSdkReader(
        string configuredPreference,
        MetricReaderTemporalityPreference expectedPreference)
    {
        var readerOptions = new MetricReaderOptions();
        var configured = new AgentOtlpExporterOptions
        {
            MetricTemporalityPreference = configuredPreference,
            MetricExportIntervalMilliseconds = 12_345,
            ExportTimeoutMilliseconds = 6_789
        };

        AgentObservabilityServiceCollectionExtensions.ConfigureMetricReader(readerOptions, configured);

        Assert.Equal(expectedPreference, readerOptions.TemporalityPreference);
        Assert.Equal(
            configured.MetricExportIntervalMilliseconds,
            readerOptions.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds);
        Assert.Equal(
            configured.ExportTimeoutMilliseconds,
            readerOptions.PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds);
    }

    [Theory]
    [InlineData("None", OtlpExportCompression.None)]
    [InlineData("gzip", OtlpExportCompression.GZip)]
    public void OtlpCompression_MapsToSdkExporter(
        string configuredCompression,
        OtlpExportCompression expectedCompression)
    {
        var exporterOptions = new OtlpExporterOptions();
        var configured = new AgentOtlpExporterOptions
        {
            Enabled = true,
            Endpoint = "https://collector:4317",
            Compression = configuredCompression
        };

        AgentObservabilityServiceCollectionExtensions.ConfigureExporter(
            exporterOptions,
            configured,
            "traces");

        Assert.Equal(expectedCompression, exporterOptions.Compression);
    }

    [Fact]
    public void OtlpHeaders_MapToOfficialSdkParserWithoutSemanticDrift()
    {
        const string configuredHeaders = "Authorization=Bearer%20production-token,X-Tenant=tenant-a";
        var exporterOptions = new OtlpExporterOptions();
        var configured = new AgentOtlpExporterOptions
        {
            Enabled = true,
            Endpoint = "https://collector:4317",
            Headers = configuredHeaders
        };

        var validation = new AgentObservabilityOptionsValidator(isProduction: false).Validate(
            Options.DefaultName,
            new AgentObservabilityOptions
            {
                Enabled = true,
                Otlp = configured
            });
        AgentObservabilityServiceCollectionExtensions.ConfigureExporter(
            exporterOptions,
            configured,
            "traces");

        Assert.True(validation.Succeeded);
        Assert.Equal(configuredHeaders, exporterOptions.Headers);

        var extensionsType = typeof(OtlpExporterOptions).Assembly.GetType(
            "OpenTelemetry.Exporter.OtlpExporterOptionsExtensions",
            throwOnError: true)!;
        var getHeaders = extensionsType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == "GetHeaders" && method.IsGenericMethodDefinition)
            .MakeGenericMethod(typeof(Dictionary<string, string>));
        var addHeader = new Action<Dictionary<string, string>, string, string>(
            (headers, name, value) => headers.Add(name, value));
        var parsed = Assert.IsType<Dictionary<string, string>>(
            getHeaders.Invoke(null, new object?[] { exporterOptions, addHeader }));

        Assert.Equal("Bearer production-token", parsed["Authorization"]);
        Assert.Equal("tenant-a", parsed["X-Tenant"]);
    }

    [Fact]
    public async Task OtlpHttpProtobufTraceAndMetricHeaders_AreSentOnRealLoopbackWire()
    {
        const string credential = "Bearer wire-http-secret";
        await using var collector = await OtlpLoopbackCollector.StartAsync(OtlpLoopbackTransport.HttpProtobuf);
        using var services = CreateOtlpWireServiceProvider(
            collector.Endpoint,
            protocol: "HttpProtobuf",
            encodedHeaders: "Authorization=Bearer%20wire-http-secret,X-Tenant=tenant-http");
        var configured = services.GetRequiredService<IOptions<AgentObservabilityOptions>>().Value;
        var tracerProvider = services.GetRequiredService<TracerProvider>();
        var meterProvider = services.GetRequiredService<MeterProvider>();

        Assert.True(configured.Otlp.Enabled);
        Assert.Equal(collector.Endpoint, new Uri(configured.Otlp.Endpoint));
        using (var activity = AgentDiagnostics.ActivitySource.StartActivity("otlp-http-protobuf-wire-test"))
        {
            Assert.NotNull(activity);
            Assert.True(activity.Recorded);
            activity.SetTag("test.transport", "http-protobuf");
        }

        Assert.True(tracerProvider.ForceFlush(timeoutMilliseconds: 5_000));

        var request = await collector.WaitForRequestAsync("/v1/traces", TimeSpan.FromSeconds(10));

        Assert.Equal(HttpMethods.Post, request.Method);
        Assert.Equal("HTTP/1.1", request.Protocol);
        Assert.Equal("application/x-protobuf", request.ContentType);
        Assert.Equal(credential, request.GetRequiredHeader("Authorization"));
        Assert.Equal("tenant-http", request.GetRequiredHeader("X-Tenant"));
        Assert.NotEmpty(request.Body);
        Assert.DoesNotContain("wire-http-secret", Encoding.UTF8.GetString(request.Body), StringComparison.Ordinal);

        Assert.True(AgentDiagnostics.TryRecordJobCreated("local"));
        Assert.True(meterProvider.ForceFlush(timeoutMilliseconds: 5_000));

        var metricRequest = await collector.WaitForRequestAsync("/v1/metrics", TimeSpan.FromSeconds(10));

        Assert.Equal(HttpMethods.Post, metricRequest.Method);
        Assert.Equal("HTTP/1.1", metricRequest.Protocol);
        Assert.Equal("application/x-protobuf", metricRequest.ContentType);
        Assert.Equal(credential, metricRequest.GetRequiredHeader("Authorization"));
        Assert.Equal("tenant-http", metricRequest.GetRequiredHeader("X-Tenant"));
        Assert.NotEmpty(metricRequest.Body);
        Assert.DoesNotContain(
            "wire-http-secret",
            Encoding.UTF8.GetString(metricRequest.Body),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtlpGrpcTraceAndMetricHeaders_AreSentOnRealHttp2LoopbackWire()
    {
        const string credential = "Bearer wire-grpc-secret";
        await using var collector = await OtlpLoopbackCollector.StartAsync(OtlpLoopbackTransport.Grpc);
        using var services = CreateOtlpWireServiceProvider(
            collector.Endpoint,
            protocol: "Grpc",
            encodedHeaders: "Authorization=Bearer%20wire-grpc-secret,X-Tenant=tenant-grpc");
        var configured = services.GetRequiredService<IOptions<AgentObservabilityOptions>>().Value;
        var tracerProvider = services.GetRequiredService<TracerProvider>();
        var meterProvider = services.GetRequiredService<MeterProvider>();

        Assert.True(configured.Otlp.Enabled);
        Assert.Equal(collector.Endpoint, new Uri(configured.Otlp.Endpoint));
        using (var activity = AgentDiagnostics.ActivitySource.StartActivity("otlp-grpc-wire-test"))
        {
            Assert.NotNull(activity);
            Assert.True(activity.Recorded);
            activity.SetTag("test.transport", "grpc");
        }

        Assert.True(tracerProvider.ForceFlush(timeoutMilliseconds: 5_000));

        var request = await collector.WaitForRequestAsync(
            "/opentelemetry.proto.collector.trace.v1.TraceService/Export",
            TimeSpan.FromSeconds(10));

        Assert.Equal(HttpMethods.Post, request.Method);
        Assert.Equal("HTTP/2", request.Protocol);
        Assert.Equal("application/grpc", request.ContentType);
        Assert.Equal(credential, request.GetRequiredHeader("Authorization"));
        Assert.Equal("tenant-grpc", request.GetRequiredHeader("X-Tenant"));
        Assert.True(request.Body.Length > 5, "A gRPC frame header and protobuf payload were expected.");
        Assert.Equal(0, request.Body[0]);
        Assert.Equal(
            request.Body.Length - 5,
            checked((int)BinaryPrimitives.ReadUInt32BigEndian(request.Body.AsSpan(1, 4))));
        Assert.DoesNotContain("wire-grpc-secret", Encoding.UTF8.GetString(request.Body), StringComparison.Ordinal);

        Assert.True(AgentDiagnostics.TryRecordJobCreated("durable"));
        Assert.True(meterProvider.ForceFlush(timeoutMilliseconds: 5_000));

        var metricRequest = await collector.WaitForRequestAsync(
            "/opentelemetry.proto.collector.metrics.v1.MetricsService/Export",
            TimeSpan.FromSeconds(10));

        Assert.Equal(HttpMethods.Post, metricRequest.Method);
        Assert.Equal("HTTP/2", metricRequest.Protocol);
        Assert.Equal("application/grpc", metricRequest.ContentType);
        Assert.Equal(credential, metricRequest.GetRequiredHeader("Authorization"));
        Assert.Equal("tenant-grpc", metricRequest.GetRequiredHeader("X-Tenant"));
        Assert.True(metricRequest.Body.Length > 5, "A gRPC frame header and protobuf payload were expected.");
        Assert.Equal(0, metricRequest.Body[0]);
        Assert.Equal(
            metricRequest.Body.Length - 5,
            checked((int)BinaryPrimitives.ReadUInt32BigEndian(metricRequest.Body.AsSpan(1, 4))));
        Assert.DoesNotContain(
            "wire-grpc-secret",
            Encoding.UTF8.GetString(metricRequest.Body),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtlpHttpProtobufGzipTraceAndMetricPayloads_AreCompressedOnRealLoopbackWire()
    {
        const string credentialValue = "wire-http-gzip-secret";
        await using var collector = await OtlpLoopbackCollector.StartAsync(OtlpLoopbackTransport.HttpProtobuf);
        using var services = CreateOtlpWireServiceProvider(
            collector.Endpoint,
            protocol: "HttpProtobuf",
            encodedHeaders: "Authorization=Bearer%20wire-http-gzip-secret,X-Tenant=tenant-http-gzip",
            compression: "Gzip");
        var tracerProvider = services.GetRequiredService<TracerProvider>();
        var meterProvider = services.GetRequiredService<MeterProvider>();

        using (var activity = AgentDiagnostics.ActivitySource.StartActivity("otlp-http-protobuf-gzip-wire-test"))
        {
            Assert.NotNull(activity);
            Assert.True(activity.Recorded);
            activity.SetTag("test.transport", "http-protobuf-gzip");
        }

        Assert.True(tracerProvider.ForceFlush(timeoutMilliseconds: 5_000));
        var traceRequest = await collector.WaitForRequestAsync("/v1/traces", TimeSpan.FromSeconds(10));
        AssertHttpProtobufGzipRequest(traceRequest, credentialValue, "tenant-http-gzip");

        Assert.True(AgentDiagnostics.TryRecordJobCreated("local"));
        Assert.True(meterProvider.ForceFlush(timeoutMilliseconds: 5_000));
        var metricRequest = await collector.WaitForRequestAsync("/v1/metrics", TimeSpan.FromSeconds(10));
        AssertHttpProtobufGzipRequest(metricRequest, credentialValue, "tenant-http-gzip");
    }

    [Fact]
    public async Task OtlpGrpcGzipTraceAndMetricFrames_AreCompressedOnRealHttp2LoopbackWire()
    {
        const string credentialValue = "wire-grpc-gzip-secret";
        await using var collector = await OtlpLoopbackCollector.StartAsync(OtlpLoopbackTransport.Grpc);
        using var services = CreateOtlpWireServiceProvider(
            collector.Endpoint,
            protocol: "Grpc",
            encodedHeaders: "Authorization=Bearer%20wire-grpc-gzip-secret,X-Tenant=tenant-grpc-gzip",
            compression: "Gzip");
        var tracerProvider = services.GetRequiredService<TracerProvider>();
        var meterProvider = services.GetRequiredService<MeterProvider>();

        using (var activity = AgentDiagnostics.ActivitySource.StartActivity("otlp-grpc-gzip-wire-test"))
        {
            Assert.NotNull(activity);
            Assert.True(activity.Recorded);
            activity.SetTag("test.transport", "grpc-gzip");
        }

        Assert.True(tracerProvider.ForceFlush(timeoutMilliseconds: 5_000));
        var traceRequest = await collector.WaitForRequestAsync(
            "/opentelemetry.proto.collector.trace.v1.TraceService/Export",
            TimeSpan.FromSeconds(10));
        AssertGrpcGzipRequest(traceRequest, credentialValue, "tenant-grpc-gzip");

        Assert.True(AgentDiagnostics.TryRecordJobCreated("durable"));
        Assert.True(meterProvider.ForceFlush(timeoutMilliseconds: 5_000));
        var metricRequest = await collector.WaitForRequestAsync(
            "/opentelemetry.proto.collector.metrics.v1.MetricsService/Export",
            TimeSpan.FromSeconds(10));
        AssertGrpcGzipRequest(metricRequest, credentialValue, "tenant-grpc-gzip");
    }

    [Fact]
    public async Task OtlpGrpcUnauthorizedDiagnostics_DoNotExposeConfiguredHeaderValue()
    {
        const string credential = "Bearer wire-diagnostic-secret";
        using var diagnostics = new CapturingOtlpExporterEventListener();
        await using var collector = await OtlpLoopbackCollector.StartAsync(
            OtlpLoopbackTransport.Grpc,
            OtlpLoopbackResponse.Unauthorized);
        using var services = CreateOtlpWireServiceProvider(
            collector.Endpoint,
            protocol: "Grpc",
            encodedHeaders: "Authorization=Bearer%20wire-diagnostic-secret,X-Tenant=tenant-diagnostic");
        var tracerProvider = services.GetRequiredService<TracerProvider>();

        using (var activity = AgentDiagnostics.ActivitySource.StartActivity("otlp-grpc-unauthorized-wire-test"))
        {
            Assert.NotNull(activity);
            Assert.True(activity.Recorded);
        }

        _ = tracerProvider.ForceFlush(timeoutMilliseconds: 5_000);

        var request = await collector.WaitForRequestAsync(
            "/opentelemetry.proto.collector.trace.v1.TraceService/Export",
            TimeSpan.FromSeconds(10));

        Assert.Equal(credential, request.GetRequiredHeader("Authorization"));
        Assert.True(
            SpinWait.SpinUntil(
                () => diagnostics.Events.Any(item => item.EventId == 23 && item.Level == EventLevel.Error),
                TimeSpan.FromSeconds(5)),
            "The exporter did not emit its export-failure diagnostic for the unauthenticated gRPC response.");
        Assert.DoesNotContain(
            diagnostics.Events,
            item => item.Payload.Contains("wire-diagnostic-secret", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Authorization=secret%0d%0aInjected=x")]
    [InlineData("Authorization=secret%00Injected")]
    [InlineData("Authorization=secret%2CX-Injected=value")]
    [InlineData("Authorization=secret%3DX-Injected=value")]
    [InlineData("X-One=1,,X-Two=2")]
    [InlineData("X-Tenant=one,x-tenant=two")]
    [InlineData("Host=collector.attacker.invalid")]
    [InlineData("content-type=text/plain")]
    [InlineData("grpc-timeout=1S")]
    [InlineData("traceparent=00-0123456789abcdef0123456789abcdef-0123456789abcdef-01")]
    public void OtlpHeaders_RejectDecodedInjectionDuplicateAndReservedSemantics(string headers)
    {
        var options = new AgentObservabilityOptions
        {
            Enabled = true,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "https://collector:4317",
                Headers = headers
            }
        };

        var result = new AgentObservabilityOptionsValidator(isProduction: false)
            .Validate(Options.DefaultName, options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Failures!, failure =>
            failure.Contains("OpenTelemetry:Otlp:Headers", StringComparison.Ordinal));
        Assert.DoesNotContain(headers, string.Join(' ', result.Failures!), StringComparison.Ordinal);
    }

    [Fact]
    public void OtlpHeaders_EnforceCollectionNameAndValueLimits()
    {
        static ValidateOptionsResult Validate(string headers) =>
            new AgentObservabilityOptionsValidator(isProduction: false).Validate(
                Options.DefaultName,
                new AgentObservabilityOptions
                {
                    Enabled = true,
                    Otlp = new AgentOtlpExporterOptions
                    {
                        Enabled = true,
                        Endpoint = "https://collector:4317",
                        Headers = headers
                    }
                });

        var tooManyHeaders = string.Join(
            ',',
            Enumerable.Range(0, AgentOtlpHeaders.MaximumHeaderCount + 1)
                .Select(index => $"X-{index}=value"));
        var tooLongName = new string('A', AgentOtlpHeaders.MaximumHeaderNameLength + 1) + "=value";
        var tooLongValue = "X-Value=" + new string('v', AgentOtlpHeaders.MaximumHeaderValueLength + 1);

        Assert.True(Validate("Authorization=Bearer%20token,X-Empty=").Succeeded);
        foreach (var result in new[]
                 {
                     Validate(tooManyHeaders),
                     Validate(tooLongName),
                     Validate(tooLongValue)
                 })
        {
            Assert.False(result.Succeeded);
            Assert.Contains(result.Failures!, failure =>
                failure.Contains("OpenTelemetry:Otlp:Headers", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void OtlpCompression_IsValidatedAndEnvironmentMustAgree()
    {
        static AgentObservabilityOptions Create(string compression, bool enabled = true) => new()
        {
            Enabled = true,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = enabled,
                Endpoint = enabled ? "https://collector:4317" : string.Empty,
                Compression = compression
            }
        };

        var validator = new AgentObservabilityOptionsValidator(isProduction: false);
        Assert.True(validator.Validate(Options.DefaultName, Create("None")).Succeeded);
        Assert.True(validator.Validate(Options.DefaultName, Create("Gzip")).Succeeded);

        const string unsupportedValue = "private-brotli-value";
        var unsupported = validator.Validate(Options.DefaultName, Create(unsupportedValue));
        Assert.False(unsupported.Succeeded);
        Assert.Contains(unsupported.Failures!, message =>
            message.Contains("Compression must be None or Gzip", StringComparison.Ordinal));
        Assert.DoesNotContain(unsupportedValue, string.Join(' ', unsupported.Failures!));

        var staleDisabledCompression = validator.Validate(
            Options.DefaultName,
            Create("Gzip", enabled: false));
        Assert.False(staleDisabledCompression.Succeeded);
        Assert.Contains(staleDisabledCompression.Failures!, message =>
            message.Contains("non-default Compression", StringComparison.Ordinal));

        var matchingEnvironment = new AgentObservabilityOptionsValidator(
            isProduction: false,
            compressionEnvironmentPreference: "gzip");
        Assert.True(matchingEnvironment.Validate(Options.DefaultName, Create("Gzip")).Succeeded);

        foreach (var environmentValue in new[] { "none", unsupportedValue })
        {
            var result = new AgentObservabilityOptionsValidator(
                isProduction: false,
                compressionEnvironmentPreference: environmentValue)
                .Validate(Options.DefaultName, Create("Gzip"));

            Assert.False(result.Succeeded);
            Assert.Contains(result.Failures!, message =>
                message.Contains(AgentOtlpCompression.EnvironmentVariableName, StringComparison.Ordinal));
            Assert.DoesNotContain(environmentValue, string.Join(' ', result.Failures!));
        }
    }

    [Fact]
    public void OtlpCertificateEnvironmentVariable_FailsConfiguredValidationWithoutEchoingPath()
    {
        const string privateKeyPath = "/private/tenant-a/collector-client.key";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Endpoint"] = "https://collector:4317",
                ["OTEL_EXPORTER_OTLP_CLIENT_KEY"] = privateKeyPath
            })
            .Build();
        var services = new ServiceCollection();
        services.AddAgentObservability(configuration, new TestHostEnvironment("Testing"));
        using var provider = services.BuildServiceProvider();
        var validator = Assert.Single(
            provider.GetServices<IValidateOptions<AgentObservabilityOptions>>()
                .OfType<AgentObservabilityOptionsValidator>());
        var configured = configuration
            .GetSection(AgentObservabilityOptions.SectionName)
            .Get<AgentObservabilityOptions>()!;

        var result = validator.Validate(Options.DefaultName, configured);
        var message = string.Join(' ', result.Failures!);

        Assert.False(result.Succeeded);
        Assert.Contains("OTEL_EXPORTER_OTLP_CLIENT_KEY", message, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKeyPath, message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("OTEL_RESOURCE_ATTRIBUTES", "tenant.secret=production-canary")]
    [InlineData("OTEL_SERVICE_NAME", "private-tenant-service")]
    [InlineData("OTEL_PROPAGATORS", "tracecontext,baggage,tenant-secret")]
    public void TelemetryDataEnvironmentVariable_FailsConfiguredValidationWithoutEchoingValue(
        string variableName,
        string privateValue)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Enabled"] = "false",
                [variableName] = privateValue
            })
            .Build();
        var services = new ServiceCollection();
        services.AddAgentObservability(configuration, new TestHostEnvironment("Testing"));
        using var provider = services.BuildServiceProvider();
        var validator = Assert.Single(
            provider.GetServices<IValidateOptions<AgentObservabilityOptions>>()
                .OfType<AgentObservabilityOptionsValidator>());
        var configured = configuration
            .GetSection(AgentObservabilityOptions.SectionName)
            .Get<AgentObservabilityOptions>()!;

        var result = validator.Validate(Options.DefaultName, configured);
        var message = string.Join(' ', result.Failures!);

        Assert.False(result.Succeeded);
        Assert.Contains(variableName, message, StringComparison.Ordinal);
        Assert.DoesNotContain(privateValue, message, StringComparison.Ordinal);
    }

    [Fact]
    public void TelemetryDataEnvironmentVariableSet_IsCompleteAndUnique()
    {
        var names = AgentTelemetryDataEnvironmentVariables.ForbiddenNames;
        var expected = new[]
        {
            "OTEL_PROPAGATORS",
            "OTEL_RESOURCE_ATTRIBUTES",
            "OTEL_SERVICE_NAME"
        };

        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(expected, names.Order(StringComparer.Ordinal));
        Assert.Empty(names.Intersect(AgentOtlpTransportEnvironmentVariables.ForbiddenNames, StringComparer.Ordinal));
    }

    [Fact]
    public void RuntimeInstrumentationEnvironmentVariableSet_IsCompleteUniqueAndDisjoint()
    {
        var exactNames = AgentRuntimeInstrumentationEnvironmentVariables.ForbiddenExactNames;
        var prefixes = AgentRuntimeInstrumentationEnvironmentVariables.ForbiddenPrefixes;
        var expectedExactNames = new[]
        {
            "CORECLR_ENABLE_PROFILING",
            "CORECLR_PROFILER",
            "CORECLR_PROFILER_PATH",
            "CORECLR_PROFILER_PATH_32",
            "CORECLR_PROFILER_PATH_64",
            "COR_ENABLE_PROFILING",
            "COR_PROFILER",
            "COR_PROFILER_PATH",
            "COR_PROFILER_PATH_32",
            "COR_PROFILER_PATH_64",
            "DOTNET_ADDITIONAL_DEPS",
            "DOTNET_SHARED_STORE",
            "DOTNET_STARTUP_HOOKS",
            "OTEL_CONFIG_FILE",
            "OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED",
            "OTEL_LOGS_EXPORTER",
            "OTEL_METRICS_EXPORTER",
            "OTEL_TRACES_EXPORTER"
        };
        var expectedPrefixes = new[]
        {
            "OTEL_DOTNET_AUTO_",
            "OTEL_DOTNET_EXPERIMENTAL_"
        };

        Assert.Equal(exactNames.Count, exactNames.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(prefixes.Count, prefixes.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(expectedExactNames, exactNames.Order(StringComparer.Ordinal));
        Assert.Equal(expectedPrefixes, prefixes.Order(StringComparer.Ordinal));
        Assert.Empty(exactNames.Intersect(AgentTelemetryDataEnvironmentVariables.ForbiddenNames, StringComparer.Ordinal));
        Assert.Empty(exactNames.Intersect(AgentOtlpTransportEnvironmentVariables.ForbiddenNames, StringComparer.Ordinal));
        Assert.DoesNotContain(exactNames, name => prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)));
    }

    [Fact]
    public void RuntimeInstrumentationExactEnvironmentVariables_AllFailWithoutEchoingValues()
    {
        foreach (var variableName in AgentRuntimeInstrumentationEnvironmentVariables.ForbiddenExactNames)
        {
            var privateValue = $"/private/tenant-production-canary/{variableName}";
            var result = ValidateConfiguredEnvironmentVariables(new Dictionary<string, string?>
            {
                [variableName] = privateValue
            });
            var message = string.Join(' ', result.Failures!);

            Assert.False(result.Succeeded);
            Assert.Contains(variableName, message, StringComparison.Ordinal);
            Assert.DoesNotContain(privateValue, message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("OTEL_DOTNET_AUTO_HOME", "/private/otel-auto")]
    [InlineData("OTEL_DOTNET_AUTO_PLUGINS", "Tenant.Secret.Plugin, Production.Canary.Plugin")]
    [InlineData("OTEL_DOTNET_EXPERIMENTAL_ASPNETCORE_INSTRUMENTATION_CAPTURE_REQUEST_HEADERS", "authorization,x-tenant-secret")]
    public void RuntimeInstrumentationPrefixEnvironmentVariables_FailWithoutEchoingValues(
        string variableName,
        string privateValue)
    {
        var result = ValidateConfiguredEnvironmentVariables(new Dictionary<string, string?>
        {
            [variableName] = privateValue
        });
        var message = string.Join(' ', result.Failures!);

        Assert.False(result.Succeeded);
        Assert.Contains(variableName, message, StringComparison.Ordinal);
        Assert.DoesNotContain(privateValue, message, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeInstrumentationEnvironmentVariables_AreReportedSortedAndWithoutDuplicates()
    {
        var result = new AgentObservabilityOptionsValidator(
            isProduction: false,
            forbiddenEnvironmentVariables:
            [
                "OTEL_DOTNET_AUTO_HOME",
                "DOTNET_STARTUP_HOOKS",
                "OTEL_DOTNET_AUTO_HOME",
                "CORECLR_PROFILER_PATH"
            ]).Validate(Options.DefaultName, new AgentObservabilityOptions());
        var message = Assert.Single(result.Failures!);

        Assert.False(result.Succeeded);
        Assert.Contains(
            "CORECLR_PROFILER_PATH, DOTNET_STARTUP_HOOKS, OTEL_DOTNET_AUTO_HOME",
            message,
            StringComparison.Ordinal);
        Assert.Equal(
            1,
            message.Split("OTEL_DOTNET_AUTO_HOME", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void RuntimeInstrumentationEnvironmentVariable_TriggersOptionsResolutionFailure()
    {
        const string privateHookPath = "/private/tenant-production-canary/startup-hook.dll";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "false",
                ["OpenTelemetry:Otlp:Enabled"] = "false",
                ["DOTNET_STARTUP_HOOKS"] = privateHookPath
            })
            .Build();
        var services = new ServiceCollection();
        services.AddAgentObservability(configuration, new TestHostEnvironment("Testing"));
        using var provider = services.BuildServiceProvider();

        var exception = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<AgentObservabilityOptions>>().Value);

        Assert.Contains("DOTNET_STARTUP_HOOKS", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(privateHookPath, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("DOTNET_EnableDiagnostics")]
    [InlineData("OTEL_EXPORTER_OTLP_COMPRESSION")]
    [InlineData("OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE")]
    [InlineData("OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION")]
    public void ReviewedRuntimeAndTelemetryEnvironmentVariables_AreNotBlanketRejected(string variableName)
    {
        Assert.False(AgentEnvironmentVariableGovernance.IsForbidden(variableName));
    }

    [Fact]
    public void OtlpForbiddenTransportEnvironmentVariableSet_IsCompleteAndUnique()
    {
        var names = AgentOtlpTransportEnvironmentVariables.ForbiddenNames;
        var commonSuffixes = new[]
        {
            "ENDPOINT",
            "HEADERS",
            "PROTOCOL",
            "TIMEOUT",
            "INSECURE",
            "CERTIFICATE",
            "CLIENT_CERTIFICATE",
            "CLIENT_KEY"
        };
        var expected = commonSuffixes
            .Select(suffix => $"OTEL_EXPORTER_OTLP_{suffix}")
            .Concat(
                new[] { "TRACES", "METRICS", "LOGS" }
                    .SelectMany(signal => commonSuffixes
                        .Append("COMPRESSION")
                        .Select(suffix => $"OTEL_EXPORTER_OTLP_{signal}_{suffix}")))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(expected, names.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(AgentOtlpCompression.EnvironmentVariableName, names);
    }

    [Fact]
    public void OtlpShadowHeaderEnvironmentVariable_FailsWithoutEchoingCredential()
    {
        const string credential = "Authorization=Bearer%20tenant-production-secret";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Endpoint"] = "https://collector:4317",
                ["OTEL_EXPORTER_OTLP_HEADERS"] = credential
            })
            .Build();
        var services = new ServiceCollection();
        services.AddAgentObservability(configuration, new TestHostEnvironment("Testing"));
        using var provider = services.BuildServiceProvider();
        var validator = Assert.Single(
            provider.GetServices<IValidateOptions<AgentObservabilityOptions>>()
                .OfType<AgentObservabilityOptionsValidator>());
        var configured = configuration
            .GetSection(AgentObservabilityOptions.SectionName)
            .Get<AgentObservabilityOptions>()!;

        var result = validator.Validate(Options.DefaultName, configured);
        var message = string.Join(' ', result.Failures!);

        Assert.False(result.Succeeded);
        Assert.Contains("OTEL_EXPORTER_OTLP_HEADERS", message, StringComparison.Ordinal);
        Assert.DoesNotContain(credential, message, StringComparison.Ordinal);
    }

    [Fact]
    public void OtlpMutualTlsMaterial_DoesNotPopulateStandardSdkAliases()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Endpoint"] = "https://collector:4317",
                ["OpenTelemetry:Otlp:TlsCaCertificatePath"] = material.CaCertificatePath,
                ["OpenTelemetry:Otlp:TlsClientCertificatePath"] = material.ClientCertificatePath,
                ["OpenTelemetry:Otlp:TlsClientKeyPath"] = material.ClientKeyPath
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();

        services.AddAgentObservability(configuration, new TestHostEnvironment("Testing"));
        using var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<TracerProvider>();

        Assert.Null(configuration[AgentOtlpTlsMaterial.CaCertificateEnvironmentVariableName]);
        Assert.Null(configuration[AgentOtlpTlsMaterial.ClientCertificateEnvironmentVariableName]);
        Assert.Null(configuration[AgentOtlpTlsMaterial.ClientKeyEnvironmentVariableName]);
    }

    [Theory]
    [InlineData(OtlpLoopbackTransport.HttpProtobuf, "HttpProtobuf", "/v1/traces", "HTTP/1.1")]
    [InlineData(
        OtlpLoopbackTransport.Grpc,
        "Grpc",
        "/opentelemetry.proto.collector.trace.v1.TraceService/Export",
        "HTTP/2")]
    public async Task OtlpMutualTls_AuthenticatesClientIdentityOnRealTlsWire(
        OtlpLoopbackTransport transport,
        string protocol,
        string tracePath,
        string expectedHttpProtocol)
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        await using var collector = await OtlpLoopbackCollector.StartAsync(
            transport,
            tls: new OtlpLoopbackTlsOptions(
                material.ServerCertificate,
                material.CertificateAuthority));

        using (var handler = new SocketsHttpHandler())
        {
            handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
            using var unauthenticatedClient = new HttpClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(collector.Endpoint, tracePath))
            {
                Content = new ByteArrayContent([]),
                Version = transport == OtlpLoopbackTransport.Grpc
                    ? HttpVersion.Version20
                    : HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            await Assert.ThrowsAsync<HttpRequestException>(
                () => unauthenticatedClient.SendAsync(request, CancellationToken.None));
        }

        using var services = CreateOtlpWireServiceProvider(
            collector.Endpoint,
            protocol,
            encodedHeaders: "X-Tenant=tenant-mtls",
            tlsMaterial: material);
        var configuredTls = services.GetRequiredService<IOptions<AgentObservabilityOptions>>().Value.Otlp;
        using (var probeClient = AgentOtlpSecureHttpClientFactory.CreateFactory(configuredTls)())
        using (var probeRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(collector.Endpoint, "/mtls-probe"))
        {
            Content = new ByteArrayContent([]),
            Version = transport == OtlpLoopbackTransport.Grpc ? HttpVersion.Version20 : HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        })
        using (var probeResponse = await probeClient.SendAsync(probeRequest, CancellationToken.None))
        {
            Assert.True(probeResponse.IsSuccessStatusCode);
        }

        var tracerProvider = services.GetRequiredService<TracerProvider>();
        using (var activity = AgentDiagnostics.ActivitySource.StartActivity("otlp-mtls-wire-test"))
        {
            Assert.NotNull(activity);
            Assert.True(activity.Recorded);
            activity.SetTag("test.transport", protocol);
        }

        Assert.True(tracerProvider.ForceFlush(timeoutMilliseconds: 5_000));
        var observed = await collector.WaitForRequestAsync(tracePath, TimeSpan.FromSeconds(10));

        Assert.Equal(expectedHttpProtocol, observed.Protocol);
        Assert.Equal("tenant-mtls", observed.GetRequiredHeader("X-Tenant"));
        Assert.Equal(material.ClientCertificateThumbprint, observed.ClientCertificateThumbprint);
        Assert.NotEmpty(observed.Body);
    }

    [Fact]
    public void OtlpMutualTls_PublicCaAndIntermediateClientBundle_AreStrictlyParsed()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        var caPem = File.ReadAllText(material.CaCertificatePath, new UTF8Encoding(false, true));
        var clientPem = File.ReadAllText(material.ClientCertificatePath, new UTF8Encoding(false, true));
        var caCertificates = new X509Certificate2Collection();
        var clientCertificates = new X509Certificate2Collection();
        try
        {
            caCertificates.ImportFromPem(caPem);
            clientCertificates.ImportFromPem(clientPem);
            Assert.Single(caCertificates);
            Assert.Equal(2, clientCertificates.Count);
            Assert.All(caCertificates.Cast<X509Certificate2>(), certificate => Assert.False(certificate.HasPrivateKey));
            Assert.DoesNotContain("PRIVATE KEY", caPem, StringComparison.Ordinal);

            var configured = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "https://collector:4317",
                TlsCaCertificatePath = material.CaCertificatePath,
                TlsClientCertificatePath = material.ClientCertificatePath,
                TlsClientKeyPath = material.ClientKeyPath
            };
            WindowsOtlpTestTransport.Configure(configured, material.DirectoryPath);
            using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(configured)();
        }
        finally
        {
            foreach (var certificate in caCertificates.Cast<X509Certificate2>())
                certificate.Dispose();
            foreach (var certificate in clientCertificates.Cast<X509Certificate2>())
                certificate.Dispose();
        }
    }

    [Fact]
    public void OtlpMutualTls_PrivateKeyTextBuffer_IsDeterministicallyZeroizable()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        var privateKeyCharacters = AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8SecretFile(
            material.ClientKeyPath,
            AgentOtlpTlsMaterial.MaximumPrivateKeyFileBytes);

        try
        {
            Assert.NotEmpty(privateKeyCharacters);
            Assert.Contains(privateKeyCharacters, character => character != '\0');
            AgentOtlpSecureHttpClientFactory.ValidateSinglePrivateKeyPem(privateKeyCharacters);
        }
        finally
        {
            AgentOtlpSecureHttpClientFactory.ClearSensitiveCharacters(privateKeyCharacters);
        }

        Assert.All(privateKeyCharacters, character => Assert.Equal('\0', character));
    }

    [Fact]
    public void OtlpTlsMaterialReader_RejectsFinalSymbolicLinkOrReparsePoint()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        string linkPath;
        if (OperatingSystem.IsWindows())
        {
            var targetDirectory = Directory.CreateDirectory(
                Path.Combine(material.DirectoryPath, "reparse-target"));
            linkPath = Path.Combine(material.DirectoryPath, "linked-key-directory");
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "/d",
                    "/c",
                    "mklink",
                    "/J",
                    linkPath,
                    targetDirectory.FullName
                }
            });
            Assert.NotNull(process);
            Assert.True(process.WaitForExit(10_000));
            Assert.Equal(0, process.ExitCode);
        }
        else
        {
            linkPath = Path.Combine(material.DirectoryPath, "linked-key.pem");
            File.CreateSymbolicLink(linkPath, material.ClientKeyPath);
        }

        try
        {
            var exception = Assert.Throws<InvalidOperationException>(
                () => AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8SecretFile(
                    linkPath,
                    AgentOtlpTlsMaterial.MaximumPrivateKeyFileBytes));

            Assert.Equal(
                "The configured OTLP TLS material could not be read as a stable regular-file snapshot.",
                exception.Message);
            Assert.DoesNotContain(linkPath, exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(material.ClientKeyPath, exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (OperatingSystem.IsWindows())
                Directory.Delete(linkPath);
            else
                File.Delete(linkPath);
        }
    }

    [Fact]
    public void OtlpTlsMaterialReader_DetectsOrPreventsSameLengthMutation()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        var mutablePath = Path.Combine(material.DirectoryPath, "mutable.pem");
        var original = new string('A', 8_192);
        var replacement = new string('B', original.Length);
        File.WriteAllText(mutablePath, original, new UTF8Encoding(false));
        var mutationApplied = false;
        var mutationPrevented = false;
        string? snapshot = null;
        InvalidOperationException? readFailure = null;

        try
        {
            snapshot = AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8File(
                mutablePath,
                maximumBytes: original.Length,
                phase =>
                {
                    if (phase != AgentOtlpTlsMaterialReadPhase.InitialSnapshotRead)
                        return;

                    try
                    {
                        File.WriteAllText(mutablePath, replacement, new UTF8Encoding(false));
                        mutationApplied = true;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        mutationPrevented = true;
                    }
                });
        }
        catch (InvalidOperationException exception)
        {
            readFailure = exception;
        }

        Assert.True(mutationApplied || mutationPrevented);
        if (mutationApplied)
        {
            Assert.NotNull(readFailure);
            Assert.Equal(
                "The configured OTLP TLS material could not be read as a stable regular-file snapshot.",
                readFailure.Message);
            Assert.Null(snapshot);
        }
        else
        {
            Assert.True(mutationPrevented);
            Assert.Null(readFailure);
            Assert.Equal(original, snapshot);
        }
    }

    [Fact]
    public void OtlpTlsMaterialReader_DetectsOrPreventsSameContentPathReplacement()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        var livePath = Path.Combine(material.DirectoryPath, "live.pem");
        var replacementPath = Path.Combine(material.DirectoryPath, "replacement.pem");
        var contents = new string('C', 8_192);
        File.WriteAllText(livePath, contents, new UTF8Encoding(false));
        File.WriteAllText(replacementPath, contents, new UTF8Encoding(false));
        var replacementApplied = false;
        var replacementPrevented = false;
        string? snapshot = null;
        InvalidOperationException? readFailure = null;

        try
        {
            snapshot = AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8File(
                livePath,
                maximumBytes: contents.Length,
                phase =>
                {
                    if (phase != AgentOtlpTlsMaterialReadPhase.InitialSnapshotRead)
                        return;

                    try
                    {
                        File.Move(replacementPath, livePath, overwrite: true);
                        replacementApplied = true;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        replacementPrevented = true;
                    }
                });
        }
        catch (InvalidOperationException exception)
        {
            readFailure = exception;
        }

        Assert.True(replacementApplied || replacementPrevented);
        if (replacementApplied)
        {
            Assert.NotNull(readFailure);
            Assert.Equal(
                "The configured OTLP TLS material could not be read as a stable regular-file snapshot.",
                readFailure.Message);
            Assert.Null(snapshot);
        }
        else
        {
            Assert.True(replacementPrevented);
            Assert.Null(readFailure);
            Assert.Equal(contents, snapshot);
        }
    }

    [Fact]
    public void OtlpMutualTlsFactory_RevalidatesMaterialAfterSuccessfulStartupValidation()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        var exporter = new AgentOtlpExporterOptions
        {
            Enabled = true,
            Endpoint = "https://collector:4317",
            TlsCaCertificatePath = material.CaCertificatePath,
            TlsClientCertificatePath = material.ClientCertificatePath,
            TlsClientKeyPath = material.ClientKeyPath
        };
        WindowsOtlpTestTransport.Configure(exporter, material.DirectoryPath);
        var observability = new AgentObservabilityOptions
        {
            Enabled = true,
            RequireMutualTlsInProduction = false,
            Otlp = exporter
        };
        var startupValidation = new AgentObservabilityOptionsValidator(isProduction: false)
            .Validate(Options.DefaultName, observability);
        Assert.True(startupValidation.Succeeded, string.Join(' ', startupValidation.Failures ?? []));
        var clientFactory = AgentOtlpSecureHttpClientFactory.CreateFactory(exporter);

        var originalKeyPath = Path.Combine(material.DirectoryPath, "original-key.pem");
        var originalPrivateKey = File.ReadAllText(material.ClientKeyPath, new UTF8Encoding(false, true));
        File.Move(material.ClientKeyPath, originalKeyPath);
        var linkCreated = false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var targetDirectory = Directory.CreateDirectory(
                    Path.Combine(material.DirectoryPath, "replacement-key-target"));
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    ArgumentList =
                    {
                        "/d",
                        "/c",
                        "mklink",
                        "/J",
                        material.ClientKeyPath,
                        targetDirectory.FullName
                    }
                });
                Assert.NotNull(process);
                Assert.True(process.WaitForExit(10_000));
                Assert.Equal(0, process.ExitCode);
            }
            else
            {
                File.CreateSymbolicLink(material.ClientKeyPath, originalKeyPath);
            }

            linkCreated = true;
            var exception = Assert.Throws<InvalidOperationException>(() => clientFactory());

            Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", exception.Message);
            Assert.DoesNotContain(material.ClientKeyPath, exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(originalKeyPath, exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(originalPrivateKey, exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (linkCreated)
            {
                if (OperatingSystem.IsWindows())
                    Directory.Delete(material.ClientKeyPath);
                else
                    File.Delete(material.ClientKeyPath);
            }

            if (File.Exists(originalKeyPath))
                File.Move(originalKeyPath, material.ClientKeyPath, overwrite: true);
        }
    }

    [Theory]
    [InlineData(nameof(ClientCertificateSemanticProfile.Expired), "not currently valid")]
    [InlineData(nameof(ClientCertificateSemanticProfile.WrongExtendedKeyUsage), "must permit client authentication")]
    public void OtlpMutualTlsFactory_RevalidatesClientCertificatePolicyAfterSuccessfulStartupValidation(
        string replacementProfileName,
        string expectedReplacementFailure)
    {
        var replacementProfile = Enum.Parse<ClientCertificateSemanticProfile>(replacementProfileName);
        using var material = TemporaryOtlpTlsMaterial.Create();
        using var replacement = TemporaryOtlpTlsMaterial.Create(replacementProfile);
        var exporter = CreateExporterOptions(material);
        var validator = new AgentObservabilityOptionsValidator(isProduction: false);
        var startupValidation = validator.Validate(
            Options.DefaultName,
            CreateObservabilityOptions(exporter));
        Assert.True(startupValidation.Succeeded, string.Join(' ', startupValidation.Failures ?? []));
        var replacementValidation = validator.Validate(
            Options.DefaultName,
            CreateObservabilityOptions(CreateExporterOptions(replacement)));
        Assert.False(replacementValidation.Succeeded);
        Assert.Contains(
            replacementValidation.Failures!,
            failure => failure.Contains(expectedReplacementFailure, StringComparison.Ordinal));
        var clientFactory = AgentOtlpSecureHttpClientFactory.CreateFactory(exporter);
        var replacementCertificatePem = File.ReadAllText(
            replacement.ClientCertificatePath,
            new UTF8Encoding(false, true));
        var replacementPrivateKeyPem = File.ReadAllText(
            replacement.ClientKeyPath,
            new UTF8Encoding(false, true));

        File.Copy(replacement.CaCertificatePath, material.CaCertificatePath, overwrite: true);
        File.Copy(replacement.ClientCertificatePath, material.ClientCertificatePath, overwrite: true);
        File.Copy(replacement.ClientKeyPath, material.ClientKeyPath, overwrite: true);
        AssertRegularTlsMaterialFiles(material);

        var exception = Assert.Throws<InvalidOperationException>(() => clientFactory());

        Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", exception.Message);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain(material.CaCertificatePath, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(material.ClientCertificatePath, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(material.ClientKeyPath, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(replacementCertificatePem, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(replacementPrivateKeyPem, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OtlpMutualTlsFactory_RevalidatesClientIntermediatePolicyAfterSuccessfulStartupValidation()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        var exporter = CreateExporterOptions(material);
        var validator = new AgentObservabilityOptionsValidator(isProduction: false);
        var startupValidation = validator.Validate(
            Options.DefaultName,
            CreateObservabilityOptions(exporter));
        Assert.True(startupValidation.Succeeded, string.Join(' ', startupValidation.Failures ?? []));
        var clientFactory = AgentOtlpSecureHttpClientFactory.CreateFactory(exporter);
        var originalBundlePem = File.ReadAllText(
            material.ClientCertificatePath,
            new UTF8Encoding(false, true));
        var originalCertificates = AgentOtlpSecureHttpClientFactory.LoadCertificateBundle(
            originalBundlePem,
            AgentOtlpSecureHttpClientFactory.MaximumClientCertificateCount,
            "client");
        string replacementBundlePem;
        try
        {
            replacementBundlePem = string.Concat(
                originalCertificates[0].ExportCertificatePem(),
                "\n",
                CreateCaCertificateReplacementPem(CaCertificateSemanticProfile.NonCertificateAuthority));
        }
        finally
        {
            foreach (var certificate in originalCertificates.Cast<X509Certificate2>())
                certificate.Dispose();
        }

        File.WriteAllText(material.ClientCertificatePath, replacementBundlePem, new UTF8Encoding(false));
        AssertRegularTlsMaterialFiles(material);
        var replacementValidation = validator.Validate(
            Options.DefaultName,
            CreateObservabilityOptions(exporter));
        Assert.False(replacementValidation.Succeeded);
        Assert.Contains(
            replacementValidation.Failures!,
            failure => failure.Contains(
                "chain entries after the leaf must be currently valid certificate authorities",
                StringComparison.Ordinal));

        var exception = Assert.Throws<InvalidOperationException>(() => clientFactory());

        Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", exception.Message);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain(material.ClientCertificatePath, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(replacementBundlePem, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OtlpMutualTls_ClientCertificateWithoutEku_RemainsAllowedByStartupAndFactoryPolicies()
    {
        using var material = TemporaryOtlpTlsMaterial.Create(ClientCertificateSemanticProfile.NoExtendedKeyUsage);
        var exporter = CreateExporterOptions(material);
        var startupValidation = new AgentObservabilityOptionsValidator(isProduction: false)
            .Validate(Options.DefaultName, CreateObservabilityOptions(exporter));

        Assert.True(startupValidation.Succeeded, string.Join(' ', startupValidation.Failures ?? []));
        using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(exporter)();
    }

    [Theory]
    [InlineData(nameof(CaCertificateSemanticProfile.Expired), "currently valid")]
    [InlineData(nameof(CaCertificateSemanticProfile.NonCertificateAuthority), "assert CA basic constraints")]
    public void OtlpMutualTlsFactory_RevalidatesCaCertificatePolicyAfterSuccessfulStartupValidation(
        string replacementProfileName,
        string expectedReplacementFailure)
    {
        var replacementProfile = Enum.Parse<CaCertificateSemanticProfile>(replacementProfileName);
        using var material = TemporaryOtlpTlsMaterial.Create();
        var exporter = CreateExporterOptions(material);
        var validator = new AgentObservabilityOptionsValidator(isProduction: false);
        var startupValidation = validator.Validate(
            Options.DefaultName,
            CreateObservabilityOptions(exporter));
        Assert.True(startupValidation.Succeeded, string.Join(' ', startupValidation.Failures ?? []));
        var clientFactory = AgentOtlpSecureHttpClientFactory.CreateFactory(exporter);
        var replacementCaPem = CreateCaCertificateReplacementPem(replacementProfile);

        File.WriteAllText(material.CaCertificatePath, replacementCaPem, new UTF8Encoding(false));
        AssertRegularTlsMaterialFiles(material);
        var replacementValidation = validator.Validate(
            Options.DefaultName,
            CreateObservabilityOptions(exporter));
        Assert.False(replacementValidation.Succeeded);
        Assert.Contains(
            replacementValidation.Failures!,
            failure => failure.Contains(expectedReplacementFailure, StringComparison.Ordinal));

        var exception = Assert.Throws<InvalidOperationException>(() => clientFactory());

        Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", exception.Message);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain(material.CaCertificatePath, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(replacementCaPem, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentObservability_SharedRuntimeStateRejectsDriftBetweenTraceAndMetricExporterConstruction()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        using var replacement = TemporaryOtlpTlsMaterial.Create();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Endpoint"] = "https://collector:4317",
                ["OpenTelemetry:Otlp:TlsCaCertificatePath"] = material.CaCertificatePath,
                ["OpenTelemetry:Otlp:TlsClientCertificatePath"] = material.ClientCertificatePath,
                ["OpenTelemetry:Otlp:TlsClientKeyPath"] = material.ClientKeyPath
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddAgentObservability(configuration, new TestHostEnvironment("Testing"));
        using var provider = services.BuildServiceProvider();

        _ = provider.GetRequiredService<TracerProvider>();
        CopyTlsMaterial(replacement, material);
        var exception = Assert.ThrowsAny<Exception>(
            () => provider.GetRequiredService<MeterProvider>());

        var root = exception.GetBaseException();
        Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", root.Message);
        Assert.DoesNotContain(material.CaCertificatePath, root.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(replacement.ClientCertificateThumbprint, root.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtlpMutualTlsReadiness_FailsClosedUntilExporterBaselineIsInitialized()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        var exporter = CreateExporterOptions(material);
        var runtimeState = new AgentOtlpTlsMaterialRuntimeState(observabilityEnabled: true, exporter);
        var healthCheck = new AgentOtlpTlsMaterialHealthCheck(runtimeState, TimeProvider.System);

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(
            "OTLP mutual TLS exporter transport identity is not initialized.",
            result.Description);
        AssertRuntimeHealthResultIsRedacted(result, material);
    }

    [Fact]
    public void OtlpMutualTlsRuntimeState_RequiresIdenticalExporterSnapshotsAndAllowsEquivalentRematerialization()
    {
        var now = DateTimeOffset.Parse("2026-08-26T06:00:00Z");
        using var material = TemporaryOtlpTlsMaterial.Create(referenceNow: now);
        using var replacement = TemporaryOtlpTlsMaterial.Create(referenceNow: now);
        var exporter = CreateExporterOptions(material);
        var runtimeState = new AgentOtlpTlsMaterialRuntimeState(observabilityEnabled: true, exporter);
        var clock = new MutableTimeProvider(now);
        var clientFactory = AgentOtlpSecureHttpClientFactory.CreateFactory(
            exporter,
            runtimeState,
            clock);

        using var firstClient = clientFactory();
        Assert.True(runtimeState.TryGetBaseline(out var baseline));
        Assert.NotNull(baseline);

        var originalCaPem = File.ReadAllText(material.CaCertificatePath, Encoding.UTF8);
        var originalClientCertificatePem = File.ReadAllText(material.ClientCertificatePath, Encoding.UTF8);
        var originalClientKeyPem = File.ReadAllText(material.ClientKeyPath, Encoding.UTF8);
        File.WriteAllText(material.CaCertificatePath, originalCaPem, new UTF8Encoding(false));
        File.WriteAllText(
            material.ClientCertificatePath,
            originalClientCertificatePem,
            new UTF8Encoding(false));
        File.WriteAllText(material.ClientKeyPath, originalClientKeyPem, new UTF8Encoding(false));
        using var equivalentClient = clientFactory();

        CopyTlsMaterial(replacement, material);
        var exception = Assert.Throws<InvalidOperationException>(() => clientFactory());

        Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", exception.Message);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain(material.CaCertificatePath, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(replacement.ClientCertificateThumbprint, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtlpMutualTlsFactory_ConcurrentTransportConstructionRemainsStable()
    {
        const int factoryCount = 12;
        var now = DateTimeOffset.Parse("2026-08-26T06:00:00Z");
        var materials = Enumerable.Range(0, factoryCount)
            .Select(_ => TemporaryOtlpTlsMaterial.Create(referenceNow: now))
            .ToArray();
        var clock = new MutableTimeProvider(now);
        var factories = materials
            .Select(material =>
            {
                var exporter = CreateExporterOptions(material);
                var runtimeState = new AgentOtlpTlsMaterialRuntimeState(
                    observabilityEnabled: true,
                    exporter);
                return AgentOtlpSecureHttpClientFactory.CreateFactory(
                    exporter,
                    runtimeState,
                    clock);
            })
            .ToArray();
        var clientTasks = Array.Empty<Task<HttpClient>>();
        var currentUserCaStoreThumbprints = materials
            .SelectMany(material => material.CurrentUserCaStoreThumbprints)
            .ToArray();
        using var start = new ManualResetEventSlim(initialState: false);
        using var ready = new CountdownEvent(factoryCount);

        try
        {
            clientTasks = factories
                .Select(factory => Task.Factory.StartNew(
                    () =>
                    {
                        ready.Signal();
                        start.Wait();
                        return factory();
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default))
                .ToArray();

            Assert.True(ready.Wait(TimeSpan.FromSeconds(30)));
            start.Set();
            var clients = await Task.WhenAll(clientTasks);

            Assert.Equal(factoryCount, clients.Length);
        }
        finally
        {
            start.Set();
            foreach (var clientTask in clientTasks.Where(task => task.IsCompletedSuccessfully))
                (await clientTask).Dispose();
            foreach (var material in materials)
                material.Dispose();
        }

        if (OperatingSystem.IsWindows())
        {
            using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            foreach (var thumbprint in currentUserCaStoreThumbprints)
            {
                Assert.Empty(store.Certificates.Find(
                    X509FindType.FindByThumbprint,
                    thumbprint,
                    validOnly: false));
            }
        }
    }

    [Fact]
    public async Task OtlpMutualTlsReadiness_RejectsValidPostInitializationReplacementWithoutClaimingHotReload()
    {
        var now = DateTimeOffset.Parse("2026-08-26T06:00:00Z");
        using var material = TemporaryOtlpTlsMaterial.Create(referenceNow: now);
        using var replacement = TemporaryOtlpTlsMaterial.Create(referenceNow: now);
        var exporter = CreateExporterOptions(material);
        var runtimeState = new AgentOtlpTlsMaterialRuntimeState(observabilityEnabled: true, exporter);
        var clock = new MutableTimeProvider(now);
        using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(
            exporter,
            runtimeState,
            clock)();
        var healthCheck = new AgentOtlpTlsMaterialHealthCheck(runtimeState, clock);

        var initial = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        CopyTlsMaterial(replacement, material);
        var changed = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, initial.Status);
        Assert.Equal(HealthStatus.Unhealthy, changed.Status);
        Assert.Equal(
            "OTLP mutual TLS material changed after exporter transport initialization; restart is required.",
            changed.Description);
        AssertRuntimeHealthResultIsRedacted(changed, material, replacement.ClientCertificateThumbprint);
    }

    [Fact]
    public async Task OtlpMutualTlsReadiness_RejectsUnreadableAndSemanticallyInvalidCurrentMaterialWithoutLeakage()
    {
        var now = DateTimeOffset.Parse("2026-08-26T06:00:00Z");
        using var material = TemporaryOtlpTlsMaterial.Create(referenceNow: now);
        using var expiredClient = TemporaryOtlpTlsMaterial.Create(
            ClientCertificateSemanticProfile.Expired,
            referenceNow: now);
        using var wrongEkuClient = TemporaryOtlpTlsMaterial.Create(
            ClientCertificateSemanticProfile.WrongExtendedKeyUsage,
            referenceNow: now);
        var exporter = CreateExporterOptions(material);
        var runtimeState = new AgentOtlpTlsMaterialRuntimeState(observabilityEnabled: true, exporter);
        var clock = new MutableTimeProvider(now);
        using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(
            exporter,
            runtimeState,
            clock)();
        var healthCheck = new AgentOtlpTlsMaterialHealthCheck(runtimeState, clock);
        var originalCaPem = File.ReadAllText(material.CaCertificatePath, Encoding.UTF8);
        var originalClientCertificatePem = File.ReadAllText(material.ClientCertificatePath, Encoding.UTF8);
        var originalClientKeyPem = File.ReadAllText(material.ClientKeyPath, Encoding.UTF8);

        async Task AssertRejectedAsync(Action mutate, params string[] forbiddenValues)
        {
            File.WriteAllText(material.CaCertificatePath, originalCaPem, new UTF8Encoding(false));
            File.WriteAllText(
                material.ClientCertificatePath,
                originalClientCertificatePem,
                new UTF8Encoding(false));
            File.WriteAllText(material.ClientKeyPath, originalClientKeyPem, new UTF8Encoding(false));
            var restored = await healthCheck.CheckHealthAsync(new HealthCheckContext());
            Assert.Equal(HealthStatus.Healthy, restored.Status);

            mutate();
            var rejected = await healthCheck.CheckHealthAsync(new HealthCheckContext());

            Assert.Equal(HealthStatus.Unhealthy, rejected.Status);
            Assert.Equal(
                "OTLP mutual TLS material is unavailable or no longer satisfies runtime policy.",
                rejected.Description);
            AssertRuntimeHealthResultIsRedacted(rejected, material, forbiddenValues);
        }

        const string malformedCertificate = "-----BEGIN CERTIFICATE-----\nnot-a-certificate\n-----END CERTIFICATE-----";
        await AssertRejectedAsync(
            () => File.WriteAllText(
                material.ClientCertificatePath,
                malformedCertificate,
                new UTF8Encoding(false)),
            malformedCertificate);
        await AssertRejectedAsync(
            () =>
            {
                File.Copy(expiredClient.ClientCertificatePath, material.ClientCertificatePath, overwrite: true);
                File.Copy(expiredClient.ClientKeyPath, material.ClientKeyPath, overwrite: true);
            },
            expiredClient.ClientCertificateThumbprint);
        await AssertRejectedAsync(
            () =>
            {
                File.Copy(wrongEkuClient.ClientCertificatePath, material.ClientCertificatePath, overwrite: true);
                File.Copy(wrongEkuClient.ClientKeyPath, material.ClientKeyPath, overwrite: true);
            },
            wrongEkuClient.ClientCertificateThumbprint);

        var nonCaPem = CreateCaCertificateReplacementPem(
            CaCertificateSemanticProfile.NonCertificateAuthority,
            now);
        await AssertRejectedAsync(
            () => File.WriteAllText(material.CaCertificatePath, nonCaPem, new UTF8Encoding(false)),
            nonCaPem);
        var expiredCaPem = CreateCaCertificateReplacementPem(
            CaCertificateSemanticProfile.Expired,
            now);
        await AssertRejectedAsync(
            () => File.WriteAllText(material.CaCertificatePath, expiredCaPem, new UTF8Encoding(false)),
            expiredCaPem);
    }

    [Fact]
    public async Task OtlpMutualTlsReadiness_UsesExactExpirationBoundariesAndFailClosedWarningHorizon()
    {
        var initialNow = DateTimeOffset.Parse("2026-08-26T06:00:00Z");
        using var material = TemporaryOtlpTlsMaterial.Create(
            referenceNow: initialNow,
            clientValidity: TimeSpan.FromHours(1));
        var exporter = CreateExporterOptions(material);
        var runtimeState = new AgentOtlpTlsMaterialRuntimeState(observabilityEnabled: true, exporter);
        var clock = new MutableTimeProvider(initialNow);
        using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(
            exporter,
            runtimeState,
            clock)();
        var healthCheck = new AgentOtlpTlsMaterialHealthCheck(runtimeState, clock);

        clock.UtcNow = material.ClientCertificateNotAfterUtc -
                       AgentOtlpTlsMaterialRuntimeState.ExpirationWarningHorizon -
                       TimeSpan.FromSeconds(1);
        var beforeWarning = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        clock.UtcNow = material.ClientCertificateNotAfterUtc -
                       AgentOtlpTlsMaterialRuntimeState.ExpirationWarningHorizon;
        var atWarning = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        clock.UtcNow = material.ClientCertificateNotAfterUtc;
        var atExpiration = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, beforeWarning.Status);
        Assert.Equal(HealthStatus.Degraded, atWarning.Status);
        Assert.Equal(
            "OTLP mutual TLS exporter transport material is approaching expiration; restart with renewed material is required.",
            atWarning.Description);
        Assert.Equal(HealthStatus.Unhealthy, atExpiration.Status);
        Assert.Equal(
            "OTLP mutual TLS exporter transport material has expired.",
            atExpiration.Description);
        AssertRuntimeHealthResultIsRedacted(atWarning, material);
        AssertRuntimeHealthResultIsRedacted(atExpiration, material);
    }

    [Fact]
    public async Task OtlpMutualTlsReadiness_IsHealthyWhenRuntimeMonitoringIsNotEnabled()
    {
        var exporter = new AgentOtlpExporterOptions
        {
            Enabled = false,
            Endpoint = "https://collector:4317"
        };
        var runtimeState = new AgentOtlpTlsMaterialRuntimeState(observabilityEnabled: true, exporter);
        var healthCheck = new AgentOtlpTlsMaterialHealthCheck(runtimeState, TimeProvider.System);

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("OTLP mutual TLS runtime material monitoring is not enabled.", result.Description);
        Assert.Null(result.Exception);
    }

    private static void CopyTlsMaterial(
        TemporaryOtlpTlsMaterial source,
        TemporaryOtlpTlsMaterial destination)
    {
        File.Copy(source.CaCertificatePath, destination.CaCertificatePath, overwrite: true);
        File.Copy(source.ClientCertificatePath, destination.ClientCertificatePath, overwrite: true);
        File.Copy(source.ClientKeyPath, destination.ClientKeyPath, overwrite: true);
        AssertRegularTlsMaterialFiles(destination);
    }

    private static void AssertRuntimeHealthResultIsRedacted(
        HealthCheckResult result,
        TemporaryOtlpTlsMaterial material,
        params string[] additionalForbiddenValues)
    {
        Assert.Null(result.Exception);
        Assert.Empty(result.Data);
        var description = Assert.IsType<string>(result.Description);
        Assert.DoesNotContain(material.CaCertificatePath, description, StringComparison.Ordinal);
        Assert.DoesNotContain(material.ClientCertificatePath, description, StringComparison.Ordinal);
        Assert.DoesNotContain(material.ClientKeyPath, description, StringComparison.Ordinal);
        Assert.DoesNotContain(material.ClientCertificateThumbprint, description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BEGIN CERTIFICATE", description, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", description, StringComparison.Ordinal);
        foreach (var forbiddenValue in additionalForbiddenValues.Where(value => !string.IsNullOrEmpty(value)))
            Assert.DoesNotContain(forbiddenValue, description, StringComparison.Ordinal);
    }

    private static AgentOtlpExporterOptions CreateExporterOptions(TemporaryOtlpTlsMaterial material)
    {
        var options = new AgentOtlpExporterOptions
        {
            Enabled = true,
            Endpoint = "https://collector:4317",
            TlsCaCertificatePath = material.CaCertificatePath,
            TlsClientCertificatePath = material.ClientCertificatePath,
            TlsClientKeyPath = material.ClientKeyPath
        };
        WindowsOtlpTestTransport.Configure(options, material.DirectoryPath);
        return options;
    }

    private static AgentObservabilityOptions CreateObservabilityOptions(AgentOtlpExporterOptions exporter) => new()
    {
        Enabled = true,
        RequireMutualTlsInProduction = false,
        Otlp = exporter
    };

    private static void ConfigureSyntheticWindowsTlsHelper(
        AgentOtlpExporterOptions options,
        string rootPath)
    {
        var bundle = Directory.CreateDirectory(Path.Combine(rootPath, "reviewed-node-helper"));
        var scratch = Directory.CreateDirectory(Path.Combine(rootPath, "node-helper-scratch"));
        var nodePath = Path.Combine(bundle.FullName, "node.exe");
        var workerPath = Path.Combine(bundle.FullName, "agent-otlp-node-worker.cjs");
        File.WriteAllText(nodePath, "synthetic node", new UTF8Encoding(false));
        File.WriteAllText(workerPath, "synthetic worker", new UTF8Encoding(false));
        options.WindowsTlsHelperNodePath = nodePath;
        options.WindowsTlsHelperScriptPath = workerPath;
        options.WindowsTlsHelperScratchPath = scratch.FullName;
    }

    private static void AssertRegularTlsMaterialFiles(TemporaryOtlpTlsMaterial material)
    {
        foreach (var path in new[]
                 {
                     material.CaCertificatePath,
                     material.ClientCertificatePath,
                     material.ClientKeyPath
                 })
        {
            var file = new FileInfo(path);
            file.Refresh();
            Assert.True(file.Exists);
            Assert.Equal((FileAttributes)0, file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint));
            Assert.Null(file.LinkTarget);
        }
    }

    private static string CreateCaCertificateReplacementPem(
        CaCertificateSemanticProfile profile,
        DateTimeOffset? referenceNow = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Coding Agent OTLP Replacement CA",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var isCertificateAuthority = profile != CaCertificateSemanticProfile.NonCertificateAuthority;
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(isCertificateAuthority, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            isCertificateAuthority
                ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign
                : X509KeyUsageFlags.DigitalSignature,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = referenceNow ?? DateTimeOffset.UtcNow;
        var notBefore = profile == CaCertificateSemanticProfile.Expired
            ? now.AddDays(-2)
            : now.AddHours(-1);
        var notAfter = profile == CaCertificateSemanticProfile.Expired
            ? now.AddDays(-1)
            : now.AddDays(1);
        using var certificate = request.CreateSelfSigned(notBefore, notAfter);
        return certificate.ExportCertificatePem();
    }

    [Fact]
    public void OtlpMutualTls_RejectsPrivateKeySmugglingBeforeExportWithoutLeakingMaterial()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        var privateKey = File.ReadAllText(material.ClientKeyPath, new UTF8Encoding(false, true));
        File.AppendAllText(material.CaCertificatePath, string.Concat("\n", privateKey), new UTF8Encoding(false));
        var configured = new AgentOtlpExporterOptions
        {
            Enabled = true,
            Endpoint = "https://collector:4317",
            TlsCaCertificatePath = material.CaCertificatePath,
            TlsClientCertificatePath = material.ClientCertificatePath,
            TlsClientKeyPath = material.ClientKeyPath
        };
        WindowsOtlpTestTransport.Configure(configured, material.DirectoryPath);

        var exception = Assert.Throws<InvalidOperationException>(
            () => AgentOtlpSecureHttpClientFactory.CreateFactory(configured)());
        Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", exception.Message);
        Assert.DoesNotContain(material.CaCertificatePath, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, exception.Message, StringComparison.Ordinal);

        var options = new AgentObservabilityOptions
        {
            Enabled = true,
            RequireMutualTlsInProduction = false,
            Otlp = configured
        };
        var validation = new AgentObservabilityOptionsValidator(isProduction: false)
            .Validate(Options.DefaultName, options);
        var validationMessage = string.Join(' ', validation.Failures!);
        Assert.False(validation.Succeeded);
        Assert.Contains("only a bounded, unique PEM certificate bundle", validationMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(material.CaCertificatePath, validationMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, validationMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OtlpMutualTls_RejectsDuplicateCertificatesAndMultiplePrivateKeys()
    {
        static AgentOtlpExporterOptions Configure(TemporaryOtlpTlsMaterial material)
        {
            var options = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "https://collector:4317",
                TlsCaCertificatePath = material.CaCertificatePath,
                TlsClientCertificatePath = material.ClientCertificatePath,
                TlsClientKeyPath = material.ClientKeyPath
            };
            WindowsOtlpTestTransport.Configure(options, material.DirectoryPath);
            return options;
        }

        using (var duplicateMaterial = TemporaryOtlpTlsMaterial.Create())
        {
            var duplicateBundle = File.ReadAllText(
                duplicateMaterial.ClientCertificatePath,
                new UTF8Encoding(false, true));
            File.AppendAllText(
                duplicateMaterial.ClientCertificatePath,
                string.Concat("\n", duplicateBundle),
                new UTF8Encoding(false));
            var exception = Assert.Throws<InvalidOperationException>(
                () => AgentOtlpSecureHttpClientFactory.CreateFactory(Configure(duplicateMaterial))());
            Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", exception.Message);
        }

        using var multipleKeyMaterial = TemporaryOtlpTlsMaterial.Create();
        var privateKey = File.ReadAllText(multipleKeyMaterial.ClientKeyPath, new UTF8Encoding(false, true));
        File.AppendAllText(
            multipleKeyMaterial.ClientKeyPath,
            string.Concat("\n", privateKey),
            new UTF8Encoding(false));
        var multipleKeyException = Assert.Throws<InvalidOperationException>(
            () => AgentOtlpSecureHttpClientFactory.CreateFactory(Configure(multipleKeyMaterial))());
        Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", multipleKeyException.Message);
        Assert.DoesNotContain(privateKey, multipleKeyException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionMutualTls_RequiresCompleteValidMaterialAndSupportsExplicitOptOut()
    {
        static AgentObservabilityOptions Create(bool requireMutualTls) => new()
        {
            Enabled = true,
            RequireExporterInProduction = true,
            RequireMutualTlsInProduction = requireMutualTls,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "https://collector:4317"
            }
        };

        var validator = new AgentObservabilityOptionsValidator(isProduction: true);
        var missing = validator.Validate(Options.DefaultName, Create(requireMutualTls: true));
        Assert.False(missing.Succeeded);
        Assert.Contains(missing.Failures!, failure =>
            failure.Contains("Production telemetry requires OTLP mutual TLS", StringComparison.Ordinal));

        var optedOut = validator.Validate(Options.DefaultName, Create(requireMutualTls: false));
        Assert.True(optedOut.Succeeded);

        const string omittedPrivatePath = "/var/run/secrets/private/collector-client.key";
        var partialOptions = Create(requireMutualTls: true);
        partialOptions.Otlp.TlsClientKeyPath = omittedPrivatePath;
        var partial = validator.Validate(Options.DefaultName, partialOptions);
        var partialMessage = string.Join(' ', partial.Failures!);
        Assert.False(partial.Succeeded);
        Assert.Contains("configured together", partialMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(omittedPrivatePath, partialMessage, StringComparison.Ordinal);

        using var material = TemporaryOtlpTlsMaterial.Create();
        var completeOptions = Create(requireMutualTls: true);
        completeOptions.Otlp.TlsCaCertificatePath = material.CaCertificatePath;
        completeOptions.Otlp.TlsClientCertificatePath = material.ClientCertificatePath;
        completeOptions.Otlp.TlsClientKeyPath = material.ClientKeyPath;
        var withoutWindowsHelper = validator.Validate(Options.DefaultName, completeOptions);
        if (OperatingSystem.IsWindows())
        {
            Assert.False(withoutWindowsHelper.Succeeded);
            Assert.Contains(withoutWindowsHelper.Failures!, failure =>
                failure.Contains("WindowsTlsHelperNodePath", StringComparison.Ordinal));
            ConfigureSyntheticWindowsTlsHelper(completeOptions.Otlp, material.DirectoryPath);
        }
        else
        {
            Assert.True(withoutWindowsHelper.Succeeded);
        }

        Assert.True(validator.Validate(Options.DefaultName, completeOptions).Succeeded);
    }

    [Fact]
    public void ProductionWindowsMutualTlsHelper_RequiresControlledRegularPaths()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var material = TemporaryOtlpTlsMaterial.Create();
        var options = CreateExporterOptions(material);
        ConfigureSyntheticWindowsTlsHelper(options, material.DirectoryPath);
        var failures = new List<string>();
        AgentOtlpWindowsTlsHelper.Validate(options, failures);
        Assert.Empty(failures);

        options.WindowsTlsHelperScriptPath = Path.Combine(material.DirectoryPath, "other", "agent-otlp-node-worker.cjs");
        Directory.CreateDirectory(Path.GetDirectoryName(options.WindowsTlsHelperScriptPath)!);
        File.WriteAllText(options.WindowsTlsHelperScriptPath, "synthetic worker", new UTF8Encoding(false));
        failures.Clear();
        AgentOtlpWindowsTlsHelper.Validate(options, failures);
        Assert.Contains(failures, failure => failure.Contains("share one reviewed bundle directory", StringComparison.Ordinal));

        ConfigureSyntheticWindowsTlsHelper(options, material.DirectoryPath);
        options.WindowsTlsHelperScratchPath = Path.GetDirectoryName(options.WindowsTlsHelperNodePath)!;
        failures.Clear();
        AgentOtlpWindowsTlsHelper.Validate(options, failures);
        Assert.Contains(failures, failure => failure.Contains("scratch directory must be separate", StringComparison.Ordinal));

        ConfigureSyntheticWindowsTlsHelper(options, material.DirectoryPath);
        options.WindowsTlsHelperNodePath = "relative\\node.exe";
        failures.Clear();
        AgentOtlpWindowsTlsHelper.Validate(options, failures);
        Assert.Contains(failures, failure => failure.Contains("absolute and canonical", StringComparison.Ordinal));
    }

    [Fact]
    public void OtlpWindowsTlsHelperPaths_BindAndRequireEnabledExporterWithoutEchoingValues()
    {
        const string nodePath = @"C:\private\reviewed-helper\node.exe";
        const string workerPath = @"C:\private\reviewed-helper\agent-otlp-node-worker.cjs";
        const string scratchPath = @"C:\private\helper-scratch";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Enabled"] = "false",
                ["OpenTelemetry:Otlp:WindowsTlsHelperNodePath"] = nodePath,
                ["OpenTelemetry:Otlp:WindowsTlsHelperScriptPath"] = workerPath,
                ["OpenTelemetry:Otlp:WindowsTlsHelperScratchPath"] = scratchPath
            })
            .Build();
        var configured = configuration
            .GetSection(AgentObservabilityOptions.SectionName)
            .Get<AgentObservabilityOptions>()!;

        Assert.Equal(nodePath, configured.Otlp.WindowsTlsHelperNodePath);
        Assert.Equal(workerPath, configured.Otlp.WindowsTlsHelperScriptPath);
        Assert.Equal(scratchPath, configured.Otlp.WindowsTlsHelperScratchPath);

        var result = new AgentObservabilityOptionsValidator(isProduction: false)
            .Validate(Options.DefaultName, configured);
        var message = string.Join(' ', result.Failures!);
        Assert.False(result.Succeeded);
        Assert.Contains("Windows helper paths", message, StringComparison.Ordinal);
        Assert.DoesNotContain(nodePath, message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(workerPath, message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(scratchPath, message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OtlpMutualTls_RejectsStaleInvalidOrSecretEchoingMaterialConfiguration()
    {
        using var material = TemporaryOtlpTlsMaterial.Create();
        var developmentValidator = new AgentObservabilityOptionsValidator(isProduction: false);
        var disabled = new AgentObservabilityOptions
        {
            Enabled = true,
            RequireMutualTlsInProduction = false,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = false,
                TlsClientKeyPath = material.ClientKeyPath
            }
        };
        var disabledResult = developmentValidator.Validate(Options.DefaultName, disabled);
        Assert.False(disabledResult.Succeeded);
        Assert.Contains(disabledResult.Failures!, failure =>
            failure.Contains("TLS material paths", StringComparison.Ordinal));

        static AgentObservabilityOptions WithPaths(string path) => new()
        {
            Enabled = true,
            RequireMutualTlsInProduction = false,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "https://collector:4317",
                TlsCaCertificatePath = path,
                TlsClientCertificatePath = path,
                TlsClientKeyPath = path
            }
        };

        var invalidPaths = new[]
        {
            "relative-secret.pem",
            material.CaCertificatePath + "\nprivate-path",
            Path.GetPathRoot(material.CaCertificatePath)! + new string('x', AgentOtlpTlsMaterial.MaximumPathLength)
        };
        foreach (var invalidPath in invalidPaths)
        {
            var result = developmentValidator.Validate(Options.DefaultName, WithPaths(invalidPath));
            var message = string.Join(' ', result.Failures!);
            Assert.False(result.Succeeded);
            Assert.DoesNotContain(invalidPath, message, StringComparison.Ordinal);
        }

        const string privateKeyContents = "not-a-private-key-production-secret";
        File.WriteAllText(material.ClientKeyPath, privateKeyContents, new UTF8Encoding(false));
        var malformedOptions = WithPaths(material.CaCertificatePath);
        malformedOptions.Otlp.TlsClientCertificatePath = material.ClientCertificatePath;
        malformedOptions.Otlp.TlsClientKeyPath = material.ClientKeyPath;
        var malformed = developmentValidator.Validate(Options.DefaultName, malformedOptions);
        var malformedMessage = string.Join(' ', malformed.Failures!);
        Assert.False(malformed.Succeeded);
        Assert.Contains("supported, matching key pair", malformedMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(material.ClientKeyPath, malformedMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKeyContents, malformedMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ExplicitBucketHistogram", "explicit_bucket_histogram", "ExplicitBucketHistogram")]
    [InlineData("base2_exponential_bucket_histogram", "base2_exponential_bucket_histogram", "Base2ExponentialBucketHistogram")]
    public void MetricDefaultHistogramAggregation_MapsThroughOfficialSdkConfiguration(
        string configuredAggregation,
        string expectedSdkConfiguration,
        string expectedSdkAggregation)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var configured = new AgentOtlpExporterOptions
        {
            Enabled = true,
            MetricDefaultHistogramAggregation = configuredAggregation
        };

        AgentObservabilityServiceCollectionExtensions.ConfigureMetricDefaultHistogramAggregation(
            configuration,
            configured);

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddOtlpExporter());
        using var provider = services.BuildServiceProvider();
        var readerOptions = provider.GetRequiredService<IOptionsMonitor<MetricReaderOptions>>().CurrentValue;
        var aggregationProperty = typeof(MetricReaderOptions).GetProperty(
            "DefaultHistogramAggregation",
            BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.Equal(
            expectedSdkConfiguration,
            configuration[AgentMetricDefaultHistogramAggregation.EnvironmentVariableName]);
        Assert.NotNull(aggregationProperty);
        Assert.Equal(expectedSdkAggregation, aggregationProperty.GetValue(readerOptions)?.ToString());
    }

    [Fact]
    public void MetricDefaultHistogramAggregation_IsValidatedAndProductionUsesExplicitBuckets()
    {
        static AgentObservabilityOptions Create(string aggregation, bool requiredInProduction = true) => new()
        {
            Enabled = true,
            RequireExporterInProduction = requiredInProduction,
            RequireMutualTlsInProduction = false,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "https://collector:4317",
                MetricDefaultHistogramAggregation = aggregation
            }
        };

        var developmentValidator = new AgentObservabilityOptionsValidator(isProduction: false);
        var productionValidator = new AgentObservabilityOptionsValidator(isProduction: true);

        Assert.True(developmentValidator.Validate(
            Options.DefaultName,
            Create("ExplicitBucketHistogram")).Succeeded);
        Assert.True(developmentValidator.Validate(
            Options.DefaultName,
            Create("Base2ExponentialBucketHistogram")).Succeeded);
        Assert.True(developmentValidator.Validate(
            Options.DefaultName,
            Create("explicit_bucket_histogram")).Succeeded);
        Assert.True(developmentValidator.Validate(
            Options.DefaultName,
            Create("base2_exponential_bucket_histogram")).Succeeded);

        var unknown = developmentValidator.Validate(Options.DefaultName, Create("adaptive_histogram"));
        Assert.False(unknown.Succeeded);
        Assert.Contains(unknown.Failures!, message =>
            message.Contains(
                "must be ExplicitBucketHistogram or Base2ExponentialBucketHistogram",
                StringComparison.Ordinal));

        var productionExponential = productionValidator.Validate(
            Options.DefaultName,
            Create("Base2ExponentialBucketHistogram"));
        Assert.False(productionExponential.Succeeded);
        Assert.Contains(productionExponential.Failures!, message =>
            message.Contains("MetricDefaultHistogramAggregation=ExplicitBucketHistogram", StringComparison.Ordinal));
        Assert.True(productionValidator.Validate(
            Options.DefaultName,
            Create("ExplicitBucketHistogram")).Succeeded);
        Assert.True(productionValidator.Validate(
            Options.DefaultName,
            Create("Base2ExponentialBucketHistogram", requiredInProduction: false)).Succeeded);
    }

    [Fact]
    public void MetricDefaultHistogramAggregationEnvironmentOverride_MustAgreeWithApplicationConfiguration()
    {
        var configured = new AgentObservabilityOptions
        {
            Enabled = true,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "https://collector:4317",
                MetricDefaultHistogramAggregation = "ExplicitBucketHistogram"
            }
        };
        var matching = new AgentObservabilityOptionsValidator(
            isProduction: false,
            metricsDefaultHistogramAggregationEnvironmentPreference: "explicit_bucket_histogram");
        var conflicting = new AgentObservabilityOptionsValidator(
            isProduction: false,
            metricsDefaultHistogramAggregationEnvironmentPreference: "base2_exponential_bucket_histogram");
        var unsupported = new AgentObservabilityOptionsValidator(
            isProduction: false,
            metricsDefaultHistogramAggregationEnvironmentPreference: "adaptive_histogram");
        var nonStandardPascalCase = new AgentObservabilityOptionsValidator(
            isProduction: false,
            metricsDefaultHistogramAggregationEnvironmentPreference: "ExplicitBucketHistogram");

        Assert.True(matching.Validate(Options.DefaultName, configured).Succeeded);
        foreach (var result in new[]
                 {
                     conflicting.Validate(Options.DefaultName, configured),
                     unsupported.Validate(Options.DefaultName, configured),
                     nonStandardPascalCase.Validate(Options.DefaultName, configured)
                 })
        {
            Assert.False(result.Succeeded);
            Assert.Contains(result.Failures!, message =>
                message.Contains(
                    AgentMetricDefaultHistogramAggregation.EnvironmentVariableName + " conflicts",
                    StringComparison.Ordinal));
        }
    }

    [Fact]
    public void MetricTemporalityPreference_IsValidatedAndProductionUsesCumulative()
    {
        static AgentObservabilityOptions Create(string preference, bool requiredInProduction = true) => new()
        {
            Enabled = true,
            RequireExporterInProduction = requiredInProduction,
            RequireMutualTlsInProduction = false,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "https://collector:4317",
                MetricTemporalityPreference = preference
            }
        };

        var developmentValidator = new AgentObservabilityOptionsValidator(isProduction: false);
        var productionValidator = new AgentObservabilityOptionsValidator(isProduction: true);

        Assert.True(developmentValidator.Validate(Options.DefaultName, Create("Cumulative")).Succeeded);
        Assert.True(developmentValidator.Validate(Options.DefaultName, Create("Delta")).Succeeded);
        Assert.True(developmentValidator.Validate(Options.DefaultName, Create("LowMemory")).Succeeded);

        var unknown = developmentValidator.Validate(Options.DefaultName, Create("stateless"));
        Assert.False(unknown.Succeeded);
        Assert.Contains(unknown.Failures!, message =>
            message.Contains("must be Cumulative, Delta, or LowMemory", StringComparison.Ordinal));

        var productionDelta = productionValidator.Validate(Options.DefaultName, Create("Delta"));
        Assert.False(productionDelta.Succeeded);
        Assert.Contains(productionDelta.Failures!, message =>
            message.Contains("MetricTemporalityPreference=Cumulative", StringComparison.Ordinal));
        Assert.True(productionValidator.Validate(Options.DefaultName, Create("Cumulative")).Succeeded);
        Assert.True(productionValidator.Validate(
            Options.DefaultName,
            Create("Delta", requiredInProduction: false)).Succeeded);
    }

    [Fact]
    public void MetricTemporalityEnvironmentOverride_MustAgreeWithApplicationConfiguration()
    {
        var configured = new AgentObservabilityOptions
        {
            Enabled = true,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "https://collector:4317",
                MetricTemporalityPreference = "Cumulative"
            }
        };
        var matching = new AgentObservabilityOptionsValidator(
            isProduction: false,
            metricsTemporalityEnvironmentPreference: "cumulative");
        var conflicting = new AgentObservabilityOptionsValidator(
            isProduction: false,
            metricsTemporalityEnvironmentPreference: "delta");
        var unsupported = new AgentObservabilityOptionsValidator(
            isProduction: false,
            metricsTemporalityEnvironmentPreference: "stateless");

        Assert.True(matching.Validate(Options.DefaultName, configured).Succeeded);
        foreach (var result in new[]
                 {
                     conflicting.Validate(Options.DefaultName, configured),
                     unsupported.Validate(Options.DefaultName, configured)
                 })
        {
            Assert.False(result.Succeeded);
            Assert.Contains(result.Failures!, message =>
                message.Contains(
                    "OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE conflicts",
                    StringComparison.Ordinal));
        }
    }

    [Fact]
    public void InvalidOtlpEndpoint_FailsOnStartup()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenTelemetry:Otlp:Enabled"] = "true",
                    ["OpenTelemetry:Otlp:Endpoint"] = "file:///tmp/collector"
                }));
        });

        var exception = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains("absolute HTTP or HTTPS URI", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HttpOtlpEndpoint_RequiresExplicitNonProductionOptIn()
    {
        var validator = new AgentObservabilityOptionsValidator(isProduction: false);
        var configured = new AgentObservabilityOptions
        {
            Enabled = true,
            Otlp = new AgentOtlpExporterOptions
            {
                Enabled = true,
                Endpoint = "http://collector:4317"
            }
        };

        var implicitPlaintext = validator.Validate(Options.DefaultName, configured);
        Assert.False(implicitPlaintext.Succeeded);
        Assert.Contains(implicitPlaintext.Failures!, message =>
            message.Contains("AllowInsecureEndpoint=true is required", StringComparison.Ordinal));

        configured.Otlp.AllowInsecureEndpoint = true;
        Assert.True(validator.Validate(Options.DefaultName, configured).Succeeded);

        configured.Otlp.Endpoint = "https://collector:4317";
        var staleOptIn = validator.Validate(Options.DefaultName, configured);
        Assert.False(staleOptIn.Succeeded);
        Assert.Contains(staleOptIn.Failures!, message =>
            message.Contains("must be false when the endpoint uses HTTPS", StringComparison.Ordinal));

        configured.Otlp.AllowInsecureEndpoint = false;
        Assert.True(validator.Validate(Options.DefaultName, configured).Succeeded);
    }

    [Fact]
    public void ProductionRequiredExporter_RequiresHttpsAndRejectsInsecureOptIn()
    {
        static AgentObservabilityOptions Create(
            string endpoint,
            bool allowInsecureEndpoint,
            bool requireExporterInProduction = true) => new()
            {
                Enabled = true,
                RequireExporterInProduction = requireExporterInProduction,
                RequireMutualTlsInProduction = false,
                Otlp = new AgentOtlpExporterOptions
                {
                    Enabled = true,
                    Endpoint = endpoint,
                    AllowInsecureEndpoint = allowInsecureEndpoint
                }
            };

        var validator = new AgentObservabilityOptionsValidator(isProduction: true);
        foreach (var result in new[]
                 {
                     validator.Validate(Options.DefaultName, Create("http://collector:4317", false)),
                     validator.Validate(Options.DefaultName, Create("http://collector:4317", true))
                 })
        {
            Assert.False(result.Succeeded);
            Assert.Contains(result.Failures!, message =>
                message.Contains("Endpoint to use HTTPS", StringComparison.Ordinal));
        }

        var unsafeFlag = validator.Validate(
            Options.DefaultName,
            Create("https://collector:4317", true));
        Assert.False(unsafeFlag.Succeeded);
        Assert.Contains(unsafeFlag.Failures!, message =>
            message.Contains("AllowInsecureEndpoint=false", StringComparison.Ordinal));

        Assert.True(validator.Validate(
            Options.DefaultName,
            Create("https://collector:4317", false)).Succeeded);
        Assert.True(validator.Validate(
            Options.DefaultName,
            Create("http://collector:4317", true, requireExporterInProduction: false)).Succeeded);
    }

    [Fact]
    public void ProductionWithoutExporter_FailsUnlessOperatorExplicitlyOptsOut()
    {
        var validator = new AgentObservabilityOptionsValidator(isProduction: true);
        var required = new AgentObservabilityOptions
        {
            Enabled = true,
            RequireExporterInProduction = true,
            RequireMutualTlsInProduction = false,
            Otlp = new AgentOtlpExporterOptions { Enabled = false }
        };
        var optedOut = new AgentObservabilityOptions
        {
            Enabled = true,
            RequireExporterInProduction = false,
            RequireMutualTlsInProduction = false,
            Otlp = new AgentOtlpExporterOptions { Enabled = false }
        };

        var requiredResult = validator.Validate(Options.DefaultName, required);
        var optedOutResult = validator.Validate(Options.DefaultName, optedOut);
        var sdkDisabledResult = new AgentObservabilityOptionsValidator(isProduction: true, sdkDisabled: true)
            .Validate(Options.DefaultName, new AgentObservabilityOptions
            {
                Enabled = true,
                RequireExporterInProduction = true,
                RequireMutualTlsInProduction = false,
                Otlp = new AgentOtlpExporterOptions
                {
                    Enabled = true,
                    Endpoint = "https://collector:4317"
                }
            });

        Assert.False(requiredResult.Succeeded);
        Assert.Contains(requiredResult.Failures!, message =>
            message.Contains("Production requires OpenTelemetry", StringComparison.Ordinal));
        Assert.True(optedOutResult.Succeeded);
        Assert.False(sdkDisabledResult.Succeeded);
        Assert.Contains(sdkDisabledResult.Failures!, message =>
            message.Contains("OTEL_SDK_DISABLED=true", StringComparison.Ordinal));
    }

    [Fact]
    public void UnconfiguredServiceInstanceId_IsExportedAsProcessUniqueToken()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        var resource = factory.Services.GetRequiredService<MeterProvider>().GetResource();
        var serviceInstanceId = Assert.IsType<string>(Assert.Single(
            resource.Attributes,
            attribute => attribute.Key == "service.instance.id").Value);

        Assert.Equal(ProcessInstanceToken.Length, serviceInstanceId.Length);
        Assert.All(serviceInstanceId, character => Assert.True(char.IsAsciiHexDigit(character)));
    }

    [Fact]
    public void ServiceInstanceIdentity_AppendsProcessUniqueTokenToConfiguredPodIdentity()
    {
        var firstProcess = AgentServiceInstanceIdentity.Create(
            "6f7cfaf0-45b7-42a0-b861-a07a2e48686f",
            ProcessInstanceToken);
        var restartedProcess = AgentServiceInstanceIdentity.Create(
            "6f7cfaf0-45b7-42a0-b861-a07a2e48686f",
            "fedcba9876543210fedcba9876543210");

        Assert.Equal(
            "6f7cfaf0-45b7-42a0-b861-a07a2e48686f.0123456789abcdef0123456789abcdef",
            firstProcess);
        Assert.NotEqual(firstProcess, restartedProcess);
    }

    [Fact]
    public void ServiceInstanceIdentity_UsesProcessUniqueTokenWhenNoPrefixIsConfigured()
    {
        Assert.Equal(ProcessInstanceToken, AgentServiceInstanceIdentity.Create(string.Empty, ProcessInstanceToken));
        Assert.Equal(ProcessInstanceToken, AgentServiceInstanceIdentity.Create("   ", ProcessInstanceToken));
    }

    [Fact]
    public void ServiceInstanceIdentity_RejectsMalformedProcessToken()
    {
        Assert.Throws<ArgumentException>(() => AgentServiceInstanceIdentity.Create("pod", "not-a-guid"));
        Assert.Throws<ArgumentException>(() => AgentServiceInstanceIdentity.Create(
            "pod",
            "0123456789abcdef0123456789abcdeg"));
    }

    [Fact]
    public void ServiceInstanceIdentityPrefix_ReservesSpaceForProcessUniqueSuffix()
    {
        var validator = new AgentObservabilityOptionsValidator(isProduction: false);
        var accepted = new AgentObservabilityOptions
        {
            ServiceInstanceId = new string('a', AgentObservabilityOptions.MaximumServiceInstancePrefixLength)
        };
        var rejected = new AgentObservabilityOptions
        {
            ServiceInstanceId = new string('a', AgentObservabilityOptions.MaximumServiceInstancePrefixLength + 1)
        };

        var acceptedResult = validator.Validate(Options.DefaultName, accepted);
        var rejectedResult = validator.Validate(Options.DefaultName, rejected);

        Assert.True(acceptedResult.Succeeded);
        Assert.False(rejectedResult.Succeeded);
        Assert.Contains(rejectedResult.Failures!, failure =>
            failure.Contains("process-unique suffix", StringComparison.Ordinal));
        Assert.Equal(
            255,
            AgentServiceInstanceIdentity.Create(accepted.ServiceInstanceId, ProcessInstanceToken).Length);
    }

    [Fact]
    public void AgentObservability_PropagatesTraceContextButNeverBaggage()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Enabled"] = "false"
            })
            .Build();
        var services = new ServiceCollection();

        services.AddAgentObservability(configuration, new TestHostEnvironment("Testing"));

        var activityContext = new ActivityContext(
            ActivityTraceId.CreateRandom(),
            ActivitySpanId.CreateRandom(),
            ActivityTraceFlags.Recorded,
            traceState: "vendor=value");
        var baggage = Baggage.Create(new Dictionary<string, string>
        {
            ["tenant-secret"] = "production-canary"
        });
        var propagationContext = new PropagationContext(activityContext, baggage);
        var carrier = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Propagators.DefaultTextMapPropagator.Inject(
            propagationContext,
            carrier,
            static (headers, key, value) => headers[key] = value);

        Assert.Contains("traceparent", carrier.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("tracestate", carrier.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("baggage", carrier.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "production-canary",
            string.Join(";", carrier.Select(pair => $"{pair.Key}={pair.Value}")),
            StringComparison.Ordinal);
        var propagatedFields = Propagators.DefaultTextMapPropagator.Fields;
        Assert.NotNull(propagatedFields);
        Assert.Equal(
            new[] { "traceparent", "tracestate" },
            propagatedFields.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(
            new[] { "traceparent", "tracestate" },
            DistributedContextPropagator.Current.Fields.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Null(DistributedContextPropagator.Current.ExtractBaggage(carrier: null, getter: null));
    }

    [Fact]
    public async Task HttpClientInstrumentation_EmitsTraceContextWithoutBaggageOnRealWire()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Enabled"] = "false"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAgentObservability(configuration, new TestHostEnvironment("Testing"));
        using var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<TracerProvider>();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = Assert.IsType<IPEndPoint>(listener.LocalEndpoint);
        var captureTask = CaptureSingleHttpRequestAsync(listener);
        using var source = new ActivitySource(AgentDiagnostics.SourceName);
        using var activity = source.StartActivity("baggage-wire-test", ActivityKind.Internal);
        Assert.NotNull(activity);
        activity.TraceStateString = "vendor=value";
        activity.AddBaggage("tenant-secret", "production-canary");
        var originalBaggage = Baggage.Current;
        Baggage.Current = Baggage.SetBaggage("tenant-secret", "production-canary", originalBaggage);

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await client.GetAsync(
                new Uri($"http://127.0.0.1:{endpoint.Port}/probe", UriKind.Absolute));
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        finally
        {
            Baggage.Current = originalBaggage;
        }

        var rawRequest = await captureTask;
        Assert.Contains("\r\ntraceparent:", rawRequest, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\r\ntracestate: vendor=value\r\n", rawRequest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\r\nbaggage:", rawRequest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("production-canary", rawRequest, StringComparison.Ordinal);
    }

    [Fact]
    public void SensitiveProcessor_RemovesPayloadHeadersCredentialsAndUrlQueries()
    {
        using var activity = new Activity("test");
        activity.SetTag("url.full", "https://user:password@example.test/v1/run?api_key=secret#fragment");
        activity.SetTag("http.target", "/v1/run?prompt=secret");
        activity.SetTag("url.query", "api_key=secret");
        activity.SetTag("http.request.header.authorization", "Bearer secret");
        activity.SetTag("gen_ai.prompt", "private prompt");
        activity.SetTag("process.command_args", "--api-key secret");
        activity.SetTag("db.statement", "select secret");
        activity.SetTag("http.request.method", "POST");
        activity.Start();

        new SensitiveTelemetryActivityProcessor().OnEnd(activity);

        Assert.Equal("https://example.test/v1/run", activity.GetTagItem("url.full"));
        Assert.Equal("/v1/run", activity.GetTagItem("http.target"));
        Assert.Null(activity.GetTagItem("url.query"));
        Assert.Null(activity.GetTagItem("http.request.header.authorization"));
        Assert.Null(activity.GetTagItem("gen_ai.prompt"));
        Assert.Null(activity.GetTagItem("process.command_args"));
        Assert.Null(activity.GetTagItem("db.statement"));
        Assert.Equal("POST", activity.GetTagItem("http.request.method"));
    }

    private static async Task<string> CaptureSingleHttpRequestAsync(TcpListener listener)
    {
        using var connection = await listener.AcceptTcpClientAsync();
        await using var stream = connection.GetStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var bytes = new List<byte>();
        var buffer = new byte[1024];
        while (bytes.Count < 32_768)
        {
            var count = await stream.ReadAsync(buffer, timeout.Token);
            if (count == 0)
                break;
            bytes.AddRange(buffer.AsSpan(0, count).ToArray());
            if (bytes.Count >= 4 &&
                bytes[^4] == (byte)'\r' &&
                bytes[^3] == (byte)'\n' &&
                bytes[^2] == (byte)'\r' &&
                bytes[^1] == (byte)'\n')
            {
                break;
            }
        }

        var response = Encoding.ASCII.GetBytes(
            "HTTP/1.1 204 No Content\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
        await stream.WriteAsync(response, timeout.Token);
        await stream.FlushAsync(timeout.Token);
        return Encoding.ASCII.GetString(bytes.ToArray());
    }

    private sealed class CapturingOtlpExporterEventListener : EventListener
    {
        private const string EventSourceName = "OpenTelemetry-Exporter-OpenTelemetryProtocol";
        private ConcurrentQueue<CapturedOtlpExporterEvent>? _events;

        public CapturingOtlpExporterEventListener()
        {
            _events = new ConcurrentQueue<CapturedOtlpExporterEvent>();
        }

        public CapturedOtlpExporterEvent[] Events => _events?.ToArray() ?? [];

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (string.Equals(eventSource.Name, EventSourceName, StringComparison.Ordinal))
                EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            var events = _events;
            if (events is null)
                return;

            events.Enqueue(new CapturedOtlpExporterEvent(
                eventData.EventId,
                eventData.Level,
                string.Join(
                    " | ",
                    eventData.Payload?.Select(value => value?.ToString() ?? string.Empty) ?? [])));
        }
    }

    private sealed record CapturedOtlpExporterEvent(int EventId, EventLevel Level, string Payload);

    private static void AssertHttpProtobufGzipRequest(
        OtlpLoopbackRequest request,
        string credentialValue,
        string expectedTenant)
    {
        Assert.Equal(HttpMethods.Post, request.Method);
        Assert.Equal("HTTP/1.1", request.Protocol);
        Assert.Equal("application/x-protobuf", request.ContentType);
        Assert.Equal($"Bearer {credentialValue}", request.GetRequiredHeader("Authorization"));
        Assert.Equal(expectedTenant, request.GetRequiredHeader("X-Tenant"));
        Assert.Equal("gzip", request.GetRequiredHeader("Content-Encoding"));
        Assert.True(request.Body.Length > 2, "A gzip member was expected.");
        Assert.Equal(0x1f, request.Body[0]);
        Assert.Equal(0x8b, request.Body[1]);

        var protobufPayload = DecompressGzip(request.Body);
        Assert.NotEmpty(protobufPayload);
        Assert.DoesNotContain(
            credentialValue,
            Encoding.UTF8.GetString(protobufPayload),
            StringComparison.Ordinal);
    }

    private static void AssertGrpcGzipRequest(
        OtlpLoopbackRequest request,
        string credentialValue,
        string expectedTenant)
    {
        Assert.Equal(HttpMethods.Post, request.Method);
        Assert.Equal("HTTP/2", request.Protocol);
        Assert.Equal("application/grpc", request.ContentType);
        Assert.Equal($"Bearer {credentialValue}", request.GetRequiredHeader("Authorization"));
        Assert.Equal(expectedTenant, request.GetRequiredHeader("X-Tenant"));
        Assert.Equal("gzip", request.GetRequiredHeader("grpc-encoding"));
        Assert.True(request.Body.Length > 5, "A compressed gRPC frame and payload were expected.");
        Assert.Equal(1, request.Body[0]);

        var compressedLength = checked((int)BinaryPrimitives.ReadUInt32BigEndian(request.Body.AsSpan(1, 4)));
        Assert.Equal(request.Body.Length - 5, compressedLength);
        var protobufPayload = DecompressGzip(request.Body.AsSpan(5, compressedLength).ToArray());
        Assert.NotEmpty(protobufPayload);
        Assert.DoesNotContain(
            credentialValue,
            Encoding.UTF8.GetString(protobufPayload),
            StringComparison.Ordinal);
    }

    private static byte[] DecompressGzip(byte[] compressedPayload)
    {
        using var input = new MemoryStream(compressedPayload, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    private static ServiceProvider CreateOtlpWireServiceProvider(
        Uri endpoint,
        string protocol,
        string encodedHeaders,
        string compression = "None",
        TemporaryOtlpTlsMaterial? tlsMaterial = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["OpenTelemetry:Enabled"] = "true",
            ["OpenTelemetry:Otlp:Enabled"] = "true",
            ["OpenTelemetry:Otlp:Endpoint"] = endpoint.AbsoluteUri,
            ["OpenTelemetry:Otlp:AllowInsecureEndpoint"] = tlsMaterial is null ? "true" : "false",
            ["OpenTelemetry:Otlp:Headers"] = encodedHeaders,
            ["OpenTelemetry:Otlp:Protocol"] = protocol,
            ["OpenTelemetry:Otlp:Compression"] = compression,
            ["OpenTelemetry:Otlp:ExportTimeoutMilliseconds"] = "5000",
            ["OpenTelemetry:Otlp:MetricExportIntervalMilliseconds"] = "300000",
            ["OpenTelemetry:Otlp:BatchScheduledDelayMilliseconds"] = "100"
        };
        if (tlsMaterial is not null)
        {
            settings["OpenTelemetry:Otlp:TlsCaCertificatePath"] = tlsMaterial.CaCertificatePath;
            settings["OpenTelemetry:Otlp:TlsClientCertificatePath"] = tlsMaterial.ClientCertificatePath;
            settings["OpenTelemetry:Otlp:TlsClientKeyPath"] = tlsMaterial.ClientKeyPath;
            WindowsOtlpTestTransport.Configure(settings, tlsMaterial.DirectoryPath);
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddAgentObservability(configuration, new TestHostEnvironment("Testing"));
        return services.BuildServiceProvider();
    }

    private enum ClientCertificateSemanticProfile
    {
        Valid,
        Expired,
        WrongExtendedKeyUsage,
        NoExtendedKeyUsage
    }

    private enum CaCertificateSemanticProfile
    {
        Expired,
        NonCertificateAuthority
    }

    private sealed class TemporaryOtlpTlsMaterial : IDisposable
    {
        private TemporaryOtlpTlsMaterial(
            string directoryPath,
            string caCertificatePath,
            string clientCertificatePath,
            string clientKeyPath,
            X509Certificate2 certificateAuthority,
            X509Certificate2 serverCertificate,
            string clientCertificateThumbprint,
            DateTimeOffset clientCertificateNotAfterUtc,
            string[] currentUserCaStoreThumbprints)
        {
            DirectoryPath = directoryPath;
            CaCertificatePath = caCertificatePath;
            ClientCertificatePath = clientCertificatePath;
            ClientKeyPath = clientKeyPath;
            CertificateAuthority = certificateAuthority;
            ServerCertificate = serverCertificate;
            ClientCertificateThumbprint = clientCertificateThumbprint;
            ClientCertificateNotAfterUtc = clientCertificateNotAfterUtc;
            CurrentUserCaStoreThumbprints = currentUserCaStoreThumbprints;
        }

        public string DirectoryPath { get; }
        public string CaCertificatePath { get; }
        public string ClientCertificatePath { get; }
        public string ClientKeyPath { get; }
        public X509Certificate2 CertificateAuthority { get; }
        public X509Certificate2 ServerCertificate { get; }
        public string ClientCertificateThumbprint { get; }
        public DateTimeOffset ClientCertificateNotAfterUtc { get; }
        public IReadOnlyList<string> CurrentUserCaStoreThumbprints { get; }

        public static TemporaryOtlpTlsMaterial Create(
            ClientCertificateSemanticProfile clientProfile = ClientCertificateSemanticProfile.Valid,
            DateTimeOffset? referenceNow = null,
            TimeSpan? clientValidity = null)
        {
            var now = referenceNow ?? DateTimeOffset.UtcNow;
            var directory = Directory.CreateTempSubdirectory("coding-agent-otlp-mtls-");
            var caPath = Path.Combine(directory.FullName, "ca.pem");
            var clientCertificatePath = Path.Combine(directory.FullName, "cert.pem");
            var clientKeyPath = Path.Combine(directory.FullName, "key.pem");
            using var caKey = RSA.Create(2048);
            var caRequest = new CertificateRequest(
                "CN=Coding Agent OTLP Test CA",
                caKey,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                true));
            caRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caRequest.PublicKey, false));
            using var caCertificate = caRequest.CreateSelfSigned(
                now.AddHours(-1),
                now.AddDays(2));

            using var serverKey = RSA.Create(2048);
            var serverRequest = new CertificateRequest(
                "CN=localhost",
                serverKey,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                true));
            var serverUsages = new OidCollection { new("1.3.6.1.5.5.7.3.1") };
            serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(serverUsages, true));
            var subjectAlternativeNames = new SubjectAlternativeNameBuilder();
            subjectAlternativeNames.AddDnsName("localhost");
            subjectAlternativeNames.AddIpAddress(IPAddress.Loopback);
            serverRequest.CertificateExtensions.Add(subjectAlternativeNames.Build());
            serverRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(serverRequest.PublicKey, false));
            using var issuedServerCertificate = serverRequest.Create(
                caCertificate,
                now.AddHours(-1),
                now.AddDays(1),
                RandomNumberGenerator.GetBytes(16));
            using var serverCertificate = issuedServerCertificate.CopyWithPrivateKey(serverKey);

            using var clientIssuerKey = RSA.Create(2048);
            var clientIssuerRequest = new CertificateRequest(
                "CN=Coding Agent OTLP Test Client Intermediate CA",
                clientIssuerKey,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            clientIssuerRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            clientIssuerRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
                true));
            clientIssuerRequest.CertificateExtensions.Add(
                new X509SubjectKeyIdentifierExtension(clientIssuerRequest.PublicKey, false));
            using var issuedClientIssuerCertificate = clientIssuerRequest.Create(
                caCertificate,
                now.AddHours(-1),
                now.AddDays(1),
                RandomNumberGenerator.GetBytes(16));
            using var clientIssuerCertificate = issuedClientIssuerCertificate.CopyWithPrivateKey(clientIssuerKey);

            using var clientKey = RSA.Create(2048);
            var clientRequest = new CertificateRequest(
                "CN=Coding Agent OTLP Test Client",
                clientKey,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            clientRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            clientRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature,
                true));
            if (clientProfile != ClientCertificateSemanticProfile.NoExtendedKeyUsage)
            {
                var clientUsages = new OidCollection
                {
                    new(clientProfile == ClientCertificateSemanticProfile.WrongExtendedKeyUsage
                        ? "1.3.6.1.5.5.7.3.1"
                        : "1.3.6.1.5.5.7.3.2")
                };
                clientRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(clientUsages, true));
            }
            clientRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(clientRequest.PublicKey, false));
            var clientNotBefore = clientProfile == ClientCertificateSemanticProfile.Expired
                ? now.AddMinutes(-50)
                : now.AddHours(-1);
            var clientNotAfter = clientProfile == ClientCertificateSemanticProfile.Expired
                ? now.AddMinutes(-10)
                : now.Add(clientValidity ?? TimeSpan.FromDays(1));
            using var issuedClientCertificate = clientRequest.Create(
                clientIssuerCertificate,
                clientNotBefore,
                clientNotAfter,
                RandomNumberGenerator.GetBytes(16));
            using var clientCertificate = issuedClientCertificate.CopyWithPrivateKey(clientKey);

            File.WriteAllText(caPath, caCertificate.ExportCertificatePem(), new UTF8Encoding(false));
            File.WriteAllText(
                clientCertificatePath,
                string.Concat(
                    clientCertificate.ExportCertificatePem(),
                    "\n",
                    clientIssuerCertificate.ExportCertificatePem()),
                new UTF8Encoding(false));
            File.WriteAllText(clientKeyPath, clientKey.ExportPkcs8PrivateKeyPem(), new UTF8Encoding(false));
            var persistedCertificateAuthority = X509CertificateLoader.LoadCertificate(
                caCertificate.Export(X509ContentType.Cert));
            var persistedServerCertificate = X509CertificateLoader.LoadPkcs12(
                serverCertificate.Export(X509ContentType.Pkcs12),
                password: null,
                OperatingSystem.IsWindows()
                    ? X509KeyStorageFlags.DefaultKeySet
                    : X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
            return new TemporaryOtlpTlsMaterial(
                directory.FullName,
                caPath,
                clientCertificatePath,
                clientKeyPath,
                persistedCertificateAuthority,
                persistedServerCertificate,
                clientCertificate.Thumbprint,
                new DateTimeOffset(clientCertificate.NotAfter.ToUniversalTime()),
                [caCertificate.Thumbprint, clientIssuerCertificate.Thumbprint]);
        }

        public void Dispose()
        {
            RemoveWindowsTestCertificatesFromCurrentUserStore();
            ServerCertificate.Dispose();
            CertificateAuthority.Dispose();
            try
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup must not mask the test result.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort cleanup must not mask the test result.
            }
        }

        private void RemoveWindowsTestCertificatesFromCurrentUserStore()
        {
            if (!OperatingSystem.IsWindows())
                return;

            try
            {
                using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                foreach (var thumbprint in CurrentUserCaStoreThumbprints)
                {
                    var matches = store.Certificates.Find(
                        X509FindType.FindByThumbprint,
                        thumbprint,
                        validOnly: false);
                    foreach (var certificate in matches)
                    {
                        store.Remove(certificate);
                        certificate.Dispose();
                    }
                }
            }
            catch (Exception exception) when (
                exception is CryptographicException or UnauthorizedAccessException or
                PlatformNotSupportedException)
            {
                // Best-effort cleanup must not mask the test result.
            }
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private static ValidateOptionsResult ValidateConfiguredEnvironmentVariables(
        IReadOnlyDictionary<string, string?> environmentVariables)
    {
        var values = new Dictionary<string, string?>(environmentVariables, StringComparer.Ordinal)
        {
            ["OpenTelemetry:Enabled"] = "false",
            ["OpenTelemetry:Otlp:Enabled"] = "false"
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        var services = new ServiceCollection();
        services.AddAgentObservability(configuration, new TestHostEnvironment("Testing"));
        using var provider = services.BuildServiceProvider();
        var validator = Assert.Single(
            provider.GetServices<IValidateOptions<AgentObservabilityOptions>>()
                .OfType<AgentObservabilityOptionsValidator>());
        var configured = configuration
            .GetSection(AgentObservabilityOptions.SectionName)
            .Get<AgentObservabilityOptions>()!;

        return validator.Validate(Options.DefaultName, configured);
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "CodingAgent.IntegrationTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed record CapturedMeasurement(
        string Name,
        long Value,
        KeyValuePair<string, object?>[] Tags)
    {
        public bool HasTag(string key, object value) =>
            Tags.Any(tag => tag.Key == key && Equals(tag.Value, value));
    }

    private sealed class CapturingHistogramExporter : BaseExporter<Metric>
    {
        private readonly ConcurrentDictionary<string, double[]> _finiteBoundaries = new(StringComparer.Ordinal);

        public double[] GetFiniteBoundaries(string metricName) =>
            _finiteBoundaries.TryGetValue(metricName, out var boundaries)
                ? boundaries
                : [];

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.Name is not (
                        AgentDiagnostics.OpenAIRequestBufferAdmissionWaitMetricName or
                        AgentDiagnostics.OpenAIResponseBufferAdmissionWaitMetricName or
                        AgentDiagnostics.RestrictedWorkspaceMaterializationDurationMetricName or
                        AgentDiagnostics.RestrictedWorkspaceMaterializationEntriesMetricName or
                        AgentDiagnostics.RestrictedWorkspaceMaterializationFilesMetricName or
                        AgentDiagnostics.RestrictedWorkspaceMaterializationBytesMetricName) ||
                    metric.MetricType != MetricType.Histogram)
                {
                    continue;
                }

                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var boundaries = new List<double>();
                    foreach (var bucket in point.GetHistogramBuckets())
                    {
                        if (double.IsFinite(bucket.ExplicitBound))
                            boundaries.Add(bucket.ExplicitBound);
                    }

                    _finiteBoundaries[metric.Name] = boundaries.ToArray();
                    break;
                }
            }

            return ExportResult.Success;
        }
    }

    private sealed class CapturingMetricExporter : BaseExporter<Metric>
    {
        private readonly ConcurrentDictionary<string, byte> _metricNames = new(StringComparer.Ordinal);

        public ICollection<string> MetricNames => _metricNames.Keys;

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
                _metricNames.TryAdd(metric.Name, 0);

            return ExportResult.Success;
        }
    }
}
