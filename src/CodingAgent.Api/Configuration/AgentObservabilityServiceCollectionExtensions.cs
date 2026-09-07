using System.Diagnostics;
using CodingAgent.Api.Health;
using CodingAgent.Api.Observability;
using CodingAgent.Api.Security;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Observability;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace CodingAgent.Api.Configuration;

public static class AgentObservabilityServiceCollectionExtensions
{
    public static IServiceCollection AddAgentObservability(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var section = configuration.GetSection(AgentObservabilityOptions.SectionName);
        var configured = section.Get<AgentObservabilityOptions>() ?? new AgentObservabilityOptions();
        configured.Otlp ??= new AgentOtlpExporterOptions();
        var tlsMaterialRuntimeState = new AgentOtlpTlsMaterialRuntimeState(
            configured.Enabled,
            configured.Otlp);
        services.AddSingleton(tlsMaterialRuntimeState);
        var sdkDisabled = bool.TryParse(configuration["OTEL_SDK_DISABLED"], out var disabled) && disabled;
        var metricsTemporalityEnvironmentPreference =
            configuration["OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE"];
        var metricsDefaultHistogramAggregationEnvironmentPreference =
            configuration[AgentMetricDefaultHistogramAggregation.EnvironmentVariableName];
        var compressionEnvironmentPreference = configuration[AgentOtlpCompression.EnvironmentVariableName];
        var forbiddenEnvironmentVariables = configuration
            .AsEnumerable()
            .Where(entry => entry.Value is not null)
            .Select(entry => entry.Key)
            .Where(AgentEnvironmentVariableGovernance.IsForbidden)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (configured.Otlp.Enabled)
            ConfigureMetricDefaultHistogramAggregation(configuration, configured.Otlp);

        services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<AgentObservabilityOptions>>(
            new AgentObservabilityOptionsValidator(
                environment.IsProduction(),
                sdkDisabled,
                metricsTemporalityEnvironmentPreference,
                metricsDefaultHistogramAggregationEnvironmentPreference,
                compressionEnvironmentPreference,
                forbiddenEnvironmentVariables));
        services.AddOptions<AgentObservabilityOptions>()
            .Bind(section)
            .ValidateOnStart();
        services.AddSingleton(provider =>
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentObservabilityOptions>>().Value);

        // Lifecycle StartingAsync blocks all hosted StartAsync calls, including concurrent Host startup.
        // Diagnostics are used by business code even when exporting is disabled.
        services.AddSingleton<AgentDiagnosticsStartupService>();
        services.AddSingleton<IHostedService>(provider =>
            provider.GetRequiredService<AgentDiagnosticsStartupService>());

        if (!configured.Enabled)
            return services;

        // Baggage is arbitrary caller-controlled data and must not cross process boundaries.
        // Keep W3C trace correlation while preventing inbound extraction and outbound propagation
        // of tenant identifiers, credentials, prompts, or other payload accidentally placed in baggage.
        Sdk.SetDefaultTextMapPropagator(new TraceContextPropagator());
        DistributedContextPropagator.Current = TraceContextOnlyDistributedContextPropagator.Instance;

        services.AddSingleton<AgentProcessMetrics>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<AgentProcessMetrics>());
        services.AddSingleton<AgentSelfDiagnosticsStartupService>();
        services.AddSingleton<IHostedService>(provider =>
            provider.GetRequiredService<AgentSelfDiagnosticsStartupService>());

        var serviceInstanceId = AgentServiceInstanceIdentity.Create(configured.ServiceInstanceId);
        var serviceVersion = typeof(AgentObservabilityServiceCollectionExtensions).Assembly
            .GetName().Version?.ToString();
        var openTelemetry = services.AddOpenTelemetry()
            .ConfigureResource(resource =>
            {
                resource.AddService(
                    serviceName: string.IsNullOrWhiteSpace(configured.ServiceName) ? "invalid-service-name" : configured.ServiceName,
                    serviceNamespace: NullIfWhiteSpace(configured.ServiceNamespace),
                    serviceVersion: serviceVersion,
                    autoGenerateServiceInstanceId: false);
                resource.AddAttributes([new KeyValuePair<string, object>("service.instance.id", serviceInstanceId)]);
            });

        openTelemetry.WithTracing(tracing =>
        {
            tracing
                .AddSource(AgentDiagnostics.SourceName)
                .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(
                    double.IsFinite(configured.TraceSamplingRatio)
                        ? Math.Clamp(configured.TraceSamplingRatio, 0, 1)
                        : 1)))
                .AddAspNetCoreInstrumentation(options =>
                {
                    // Bodies, headers and exception payloads are intentionally not enriched.
                    options.RecordException = false;
                })
                .AddHttpClientInstrumentation(options =>
                {
                    // Export method/host/status/timing only; never opt into header or body capture.
                    options.RecordException = false;
                })
                .AddProcessor(new SensitiveTelemetryActivityProcessor());

            if (configured.Otlp.Enabled)
            {
                tracing.AddOtlpExporter(options =>
                    ConfigureTraceExporter(options, configured.Otlp, tlsMaterialRuntimeState));
            }
        });

        openTelemetry.WithMetrics(metrics =>
        {
            // AgentDiagnostics.SourceName also registers the durable LLM token-budget counters.
            // They are observational only; SQL reservation/settlement remains authoritative.
            metrics
                .AddMeter(
                    AgentDiagnostics.SourceName,
                    AgentProcessMetrics.MeterName,
                    AgentOperatorTlsRotationMetrics.MeterName,
                    AgentListenerConnectionAdmission.MeterName,
                    AgentSubmissionAdmissionGate.MeterName,
                    AgentReadinessCoordinator.MeterName,
                    "Microsoft.AspNetCore.Server.Kestrel")
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation();

            if (configured.Otlp.Enabled)
            {
                metrics.AddOtlpExporter((exporterOptions, readerOptions) =>
                {
                    ConfigureExporter(exporterOptions, configured.Otlp, "metrics", tlsMaterialRuntimeState);
                    ConfigureMetricReader(readerOptions, configured.Otlp);
                });
            }
            else
            {
                // Keep the configured Meter subscription active in development/test without requiring
                // a collector. The reader aggregates and discards locally; no payload leaves the process.
                metrics.AddReader(new PeriodicExportingMetricReader(
                    new DiscardingMetricExporter(),
                    exportIntervalMilliseconds: 300_000,
                    exportTimeoutMilliseconds: 1_000));
            }
        });

        // IHostedService stops in reverse registration order. OpenTelemetry inserts its no-op-on-stop
        // hosted service at index zero; business services registered later stop first, then this service
        // shuts down providers while the diagnostics listener remains active. Direct provider injection
        // creates providers after the listener, so provider disposal occurs before it. Shutdown
        // joins batch/periodic workers; an empty SDK flush queue is not enough to prove completion.
        services.AddSingleton<IAgentTelemetryProviderShutdown, AgentTelemetryProviderShutdown>();
        services.AddSingleton<AgentTelemetryShutdownService>();
        services.AddSingleton<IHostedService>(provider =>
            provider.GetRequiredService<AgentTelemetryShutdownService>());

        return services;
    }

    internal static void ConfigureMetricDefaultHistogramAggregation(
        IConfiguration configuration,
        AgentOtlpExporterOptions configured)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configured);

        if (!AgentMetricDefaultHistogramAggregation.TryParse(
                configured.MetricDefaultHistogramAggregation,
                out var aggregation))
        {
            return;
        }

        // OpenTelemetry .NET 1.17 exposes DefaultHistogramAggregation only through its OTLP
        // IConfiguration adapter. Capture the original external value before this call for validation,
        // then provide the normalized application-authoritative value to the official SDK adapter.
        configuration[AgentMetricDefaultHistogramAggregation.EnvironmentVariableName] =
            AgentMetricDefaultHistogramAggregation.ToSdkConfigurationValue(aggregation);
    }

    internal static void ConfigureMetricReader(
        MetricReaderOptions readerOptions,
        AgentOtlpExporterOptions configured)
    {
        ArgumentNullException.ThrowIfNull(readerOptions);
        ArgumentNullException.ThrowIfNull(configured);

        if (!AgentMetricTemporality.TryParse(configured.MetricTemporalityPreference, out var preference))
        {
            throw new InvalidOperationException(
                "OpenTelemetry metric temporality must be validated before the OTLP reader is configured.");
        }

        readerOptions.TemporalityPreference = preference switch
        {
            AgentMetricTemporalityMode.Cumulative => MetricReaderTemporalityPreference.Cumulative,
            AgentMetricTemporalityMode.Delta => MetricReaderTemporalityPreference.Delta,
            AgentMetricTemporalityMode.LowMemory => MetricReaderTemporalityPreference.LowMemory,
            _ => throw new InvalidOperationException("Unsupported OpenTelemetry metric temporality preference.")
        };
        readerOptions.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds =
            configured.MetricExportIntervalMilliseconds;
        readerOptions.PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds =
            configured.ExportTimeoutMilliseconds;
    }

    private static void ConfigureTraceExporter(
        OtlpExporterOptions exporterOptions,
        AgentOtlpExporterOptions configured,
        AgentOtlpTlsMaterialRuntimeState tlsMaterialRuntimeState)
    {
        ConfigureExporter(exporterOptions, configured, "traces", tlsMaterialRuntimeState);
        exporterOptions.ExportProcessorType = ExportProcessorType.Batch;
        exporterOptions.BatchExportProcessorOptions.ScheduledDelayMilliseconds = configured.BatchScheduledDelayMilliseconds;
        exporterOptions.BatchExportProcessorOptions.ExporterTimeoutMilliseconds = configured.ExportTimeoutMilliseconds;
        exporterOptions.BatchExportProcessorOptions.MaxQueueSize = configured.BatchMaxQueueSize;
        exporterOptions.BatchExportProcessorOptions.MaxExportBatchSize = configured.BatchMaxExportBatchSize;
    }

    internal static void ConfigureExporter(
        OtlpExporterOptions exporterOptions,
        AgentOtlpExporterOptions configured,
        string signal) =>
        ConfigureExporter(exporterOptions, configured, signal, tlsMaterialRuntimeState: null);

    private static void ConfigureExporter(
        OtlpExporterOptions exporterOptions,
        AgentOtlpExporterOptions configured,
        string signal,
        AgentOtlpTlsMaterialRuntimeState? tlsMaterialRuntimeState)
    {
        exporterOptions.Protocol = configured.Protocol.Equals("HttpProtobuf", StringComparison.OrdinalIgnoreCase)
            ? OtlpExportProtocol.HttpProtobuf
            : OtlpExportProtocol.Grpc;
        exporterOptions.Endpoint = BuildSignalEndpoint(configured.Endpoint, exporterOptions.Protocol, signal);
        exporterOptions.Headers = NullIfWhiteSpace(configured.Headers);
        exporterOptions.TimeoutMilliseconds = configured.ExportTimeoutMilliseconds;
        if (AgentOtlpTlsMaterial.GetConfiguredPathCount(configured) == AgentOtlpTlsMaterial.RequiredPathCount)
        {
            exporterOptions.HttpClientFactory = tlsMaterialRuntimeState is null
                ? AgentOtlpSecureHttpClientFactory.CreateFactory(configured)
                : AgentOtlpSecureHttpClientFactory.CreateFactory(
                    configured,
                    tlsMaterialRuntimeState,
                    TimeProvider.System);
        }

        if (!AgentOtlpCompression.TryParse(configured.Compression, out var compression))
        {
            throw new InvalidOperationException(
                "OpenTelemetry OTLP compression must be validated before the exporter is configured.");
        }

        exporterOptions.Compression = compression switch
        {
            AgentOtlpCompressionMode.None => OtlpExportCompression.None,
            AgentOtlpCompressionMode.Gzip => OtlpExportCompression.GZip,
            _ => throw new InvalidOperationException("Unsupported OpenTelemetry OTLP compression mode.")
        };
    }

    private static Uri BuildSignalEndpoint(string endpoint, OtlpExportProtocol protocol, string signal)
    {
        var baseUri = new Uri(endpoint, UriKind.Absolute);
        if (protocol == OtlpExportProtocol.Grpc)
            return baseUri;

        var normalized = baseUri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
            ? baseUri
            : new Uri(baseUri.AbsoluteUri + '/', UriKind.Absolute);
        return new Uri(normalized, $"v1/{signal}");
    }

    private static string? NullIfWhiteSpace(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

internal static class AgentServiceInstanceIdentity
{
    private const int ProcessUniqueSuffixLength = 32;
    private static readonly string ProcessUniqueSuffix = Guid.NewGuid().ToString("N");

    public static string Create(string? configuredPrefix) =>
        Create(configuredPrefix, ProcessUniqueSuffix);

    internal static string Create(string? configuredPrefix, string processUniqueSuffix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processUniqueSuffix);
        if (processUniqueSuffix.Length != ProcessUniqueSuffixLength ||
            processUniqueSuffix.Any(character => !char.IsAsciiHexDigit(character)))
        {
            throw new ArgumentException(
                "The process-unique service instance suffix must contain exactly 32 ASCII hexadecimal characters.",
                nameof(processUniqueSuffix));
        }

        return string.IsNullOrWhiteSpace(configuredPrefix)
            ? processUniqueSuffix
            : string.Concat(configuredPrefix, ".", processUniqueSuffix);
    }
}

/// <summary>
/// Defense-in-depth scrubber for tags created by framework instrumentation or future enrichers.
/// It deliberately drops payload-like attributes and removes credentials/query strings from URLs.
/// </summary>
public sealed class SensitiveTelemetryActivityProcessor : BaseProcessor<Activity>
{
    public override void OnEnd(Activity activity)
    {
        foreach (var tag in activity.TagObjects.ToArray())
        {
            if (ShouldDropTag(tag.Key))
            {
                activity.SetTag(tag.Key, null);
                continue;
            }

            if (tag.Value is not string value)
                continue;

            if (tag.Key.Equals("url.full", StringComparison.OrdinalIgnoreCase) ||
                tag.Key.Equals("http.url", StringComparison.OrdinalIgnoreCase))
            {
                activity.SetTag(tag.Key, SanitizeAbsoluteUrl(value));
            }
            else if (tag.Key.Equals("url.query", StringComparison.OrdinalIgnoreCase))
            {
                activity.SetTag(tag.Key, null);
            }
            else if (tag.Key.Equals("http.target", StringComparison.OrdinalIgnoreCase))
            {
                activity.SetTag(tag.Key, StripQueryAndFragment(value));
            }
        }
    }

    private static bool ShouldDropTag(string key)
    {
        var normalized = key.ToLowerInvariant();
        return normalized.StartsWith("http.request.header.", StringComparison.Ordinal) ||
               normalized.StartsWith("http.response.header.", StringComparison.Ordinal) ||
               normalized.Contains("authorization", StringComparison.Ordinal) ||
               normalized.Contains("api_key", StringComparison.Ordinal) ||
               normalized.Contains("apikey", StringComparison.Ordinal) ||
               normalized.Contains("password", StringComparison.Ordinal) ||
               normalized.Contains("credential", StringComparison.Ordinal) ||
               normalized.Contains("secret", StringComparison.Ordinal) ||
               normalized.Contains("access_token", StringComparison.Ordinal) ||
               normalized.Contains("refresh_token", StringComparison.Ordinal) ||
               normalized.Contains("id_token", StringComparison.Ordinal) ||
               normalized.Contains("prompt", StringComparison.Ordinal) ||
               normalized.Contains("request.body", StringComparison.Ordinal) ||
               normalized.Contains("response.body", StringComparison.Ordinal) ||
               normalized.Contains("input.value", StringComparison.Ordinal) ||
               normalized.Contains("output.value", StringComparison.Ordinal) ||
               normalized.Contains("source.code", StringComparison.Ordinal) ||
               normalized.Contains("code.text", StringComparison.Ordinal) ||
               normalized.Contains("command.arg", StringComparison.Ordinal) ||
               normalized.Equals("process.command_line", StringComparison.Ordinal) ||
               normalized.Equals("process.command_args", StringComparison.Ordinal) ||
               normalized.Equals("db.statement", StringComparison.Ordinal) ||
               normalized.Equals("exception.message", StringComparison.Ordinal) ||
               normalized.Equals("exception.stacktrace", StringComparison.Ordinal) ||
               normalized.Equals("error.message", StringComparison.Ordinal);
    }

    private static string? SanitizeAbsoluteUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return null;

        var sanitized = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        };
        return sanitized.Uri.AbsoluteUri;
    }

    private static string StripQueryAndFragment(string value)
    {
        var delimiter = value.IndexOfAny(['?', '#']);
        return delimiter < 0 ? value : value[..delimiter];
    }
}
internal sealed class DiscardingMetricExporter : BaseExporter<Metric>
{
    public override ExportResult Export(in Batch<Metric> batch) => ExportResult.Success;
}



