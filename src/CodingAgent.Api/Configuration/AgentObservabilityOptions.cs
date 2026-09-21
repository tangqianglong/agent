using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Options;

namespace CodingAgent.Api.Configuration;

public sealed class AgentObservabilityOptions
{
    public const string SectionName = "OpenTelemetry";
    public const int MaximumServiceInstancePrefixLength = 222;
    public const int MinimumShutdownFlushSafetyMarginMilliseconds = 5_000;

    public bool Enabled { get; set; } = true;
    public string ServiceName { get; set; } = "coding-agent-api";
    public string ServiceNamespace { get; set; } = "CodingAgent";
    public string ServiceInstanceId { get; set; } = string.Empty;
    public double TraceSamplingRatio { get; set; } = 1.0;
    public bool RequireExporterInProduction { get; set; } = true;
    public bool RequireMutualTlsInProduction { get; set; } = true;
    public int ShutdownFlushTimeoutMilliseconds { get; set; } = 65_000;
    public int SelfDiagnosticsLogIntervalSeconds { get; set; } = 60;
    public AgentOtlpExporterOptions Otlp { get; set; } = new();
}

public sealed class AgentOtlpExporterOptions
{
    public bool Enabled { get; set; }
    public string Endpoint { get; set; } = string.Empty;
    public bool AllowInsecureEndpoint { get; set; }
    public string Headers { get; set; } = string.Empty;
    public string TlsCaCertificatePath { get; set; } = string.Empty;
    public string TlsClientCertificatePath { get; set; } = string.Empty;
    public string TlsClientKeyPath { get; set; } = string.Empty;
    public string WindowsTlsHelperNodePath { get; set; } = string.Empty;
    public string WindowsTlsHelperScriptPath { get; set; } = string.Empty;
    public string WindowsTlsHelperScratchPath { get; set; } = string.Empty;
    public string Protocol { get; set; } = "Grpc";
    public string Compression { get; set; } = "None";
    public int ExportTimeoutMilliseconds { get; set; } = 30_000;
    public int MetricExportIntervalMilliseconds { get; set; } = 60_000;
    public string MetricTemporalityPreference { get; set; } = "Cumulative";
    public string MetricDefaultHistogramAggregation { get; set; } = "ExplicitBucketHistogram";
    public int BatchScheduledDelayMilliseconds { get; set; } = 5_000;
    public int BatchMaxQueueSize { get; set; } = 2_048;
    public int BatchMaxExportBatchSize { get; set; } = 512;
}

public sealed class AgentObservabilityOptionsValidator(
    bool isProduction,
    bool sdkDisabled = false,
    string? metricsTemporalityEnvironmentPreference = null,
    string? metricsDefaultHistogramAggregationEnvironmentPreference = null,
    string? compressionEnvironmentPreference = null,
    IReadOnlyCollection<string>? forbiddenEnvironmentVariables = null)
    : IValidateOptions<AgentObservabilityOptions>
{
    public ValidateOptionsResult Validate(string? name, AgentObservabilityOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ServiceName) || options.ServiceName.Length > 255)
            failures.Add("OpenTelemetry:ServiceName is required and must be at most 255 characters.");
        if ((options.ServiceNamespace?.Length ?? 0) > 255)
            failures.Add("OpenTelemetry:ServiceNamespace must be at most 255 characters.");
        if ((options.ServiceInstanceId?.Length ?? 0) > AgentObservabilityOptions.MaximumServiceInstancePrefixLength)
        {
            failures.Add(
                $"OpenTelemetry:ServiceInstanceId must be at most {AgentObservabilityOptions.MaximumServiceInstancePrefixLength} characters " +
                "because the process-unique suffix is appended at startup.");
        }
        if (!double.IsFinite(options.TraceSamplingRatio) || options.TraceSamplingRatio is < 0 or > 1)
            failures.Add("OpenTelemetry:TraceSamplingRatio must be between 0 and 1.");
        if (options.ShutdownFlushTimeoutMilliseconds is < 1_000 or > 300_000)
        {
            failures.Add(
                "OpenTelemetry:ShutdownFlushTimeoutMilliseconds must be between 1000 and 300000.");
        }
        if (options.SelfDiagnosticsLogIntervalSeconds is < 1 or > 3_600)
        {
            failures.Add(
                "OpenTelemetry:SelfDiagnosticsLogIntervalSeconds must be between 1 and 3600.");
        }

        if (options.Otlp is null)
        {
            failures.Add("OpenTelemetry:Otlp configuration is required.");
            return ValidateOptionsResult.Fail(failures);
        }

        if (forbiddenEnvironmentVariables is not null)
        {
            var forbiddenNames = forbiddenEnvironmentVariables
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (forbiddenNames.Length > 0)
            {
                failures.Add(
                    "Unsupported runtime instrumentation or OpenTelemetry SDK environment variables are configured: " +
                    string.Join(", ", forbiddenNames) +
                    ". Remove these variables. The application configuration and reviewed runtime image are authoritative; " +
                    "startup validation is defense in depth and cannot undo a profiler or startup hook loaded before Main. " +
                    "Variable values are intentionally omitted.");
            }
        }

        if (!options.Enabled && options.Otlp.Enabled)
            failures.Add("OpenTelemetry:Otlp cannot be enabled when OpenTelemetry:Enabled is false.");

        if (isProduction && options.RequireExporterInProduction)
        {
            if (!options.Enabled || !options.Otlp.Enabled)
            {
                failures.Add(
                    "Production requires OpenTelemetry with an OTLP exporter. " +
                    "Set OpenTelemetry:Otlp:Enabled=true and configure its endpoint, or explicitly set " +
                    "OpenTelemetry:RequireExporterInProduction=false to accept telemetry loss.");
            }

            if (sdkDisabled)
            {
                failures.Add(
                    "Production telemetry is required, but OTEL_SDK_DISABLED=true disables the OpenTelemetry SDK. " +
                    "Remove that setting or explicitly set OpenTelemetry:RequireExporterInProduction=false.");
            }
        }

        ValidateExporter(
            options.Otlp,
            options.RequireExporterInProduction,
            options.RequireMutualTlsInProduction,
            failures);
        if (isProduction && options.Enabled && options.Otlp.Enabled)
        {
            var minimumShutdownFlushTimeout =
                (2 * options.Otlp.ExportTimeoutMilliseconds) +
                AgentObservabilityOptions.MinimumShutdownFlushSafetyMarginMilliseconds;
            if (options.ShutdownFlushTimeoutMilliseconds < minimumShutdownFlushTimeout)
            {
                failures.Add(
                    "Production OpenTelemetry:ShutdownFlushTimeoutMilliseconds must reserve two sequential " +
                    "OTLP signal export timeouts plus 5000 milliseconds of shutdown safety margin.");
            }
        }
        if (options.Otlp.Enabled)
        {
            ValidateMetricTemporality(
                options.Otlp.MetricTemporalityPreference,
                options.RequireExporterInProduction,
                failures);
            ValidateMetricDefaultHistogramAggregation(
                options.Otlp.MetricDefaultHistogramAggregation,
                options.RequireExporterInProduction,
                failures);
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private void ValidateExporter(
        AgentOtlpExporterOptions options,
        bool exporterRequiredInProduction,
        bool mutualTlsRequiredInProduction,
        ICollection<string> failures)
    {
        if (!options.Enabled)
        {
            if (!string.IsNullOrWhiteSpace(options.Endpoint) ||
                options.AllowInsecureEndpoint ||
                !string.IsNullOrWhiteSpace(options.Headers) ||
                AgentOtlpTlsMaterial.IsConfigured(options) ||
                AgentOtlpWindowsTlsHelper.IsConfigured(options) ||
                !string.Equals(options.Compression, "None", StringComparison.OrdinalIgnoreCase))
            {
                failures.Add(
                    "OpenTelemetry:Otlp:Endpoint, AllowInsecureEndpoint, Headers, TLS material paths, Windows " +
                    "helper paths, and non-default Compression require OpenTelemetry:Otlp:Enabled=true.");
            }

            return;
        }

        if (!TryValidateEndpoint(options.Endpoint, out var endpoint, out var endpointFailure))
        {
            failures.Add(endpointFailure);
        }
        else if (isProduction && exporterRequiredInProduction)
        {
            if (!string.Equals(endpoint!.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add(
                    "Production telemetry requires OpenTelemetry:Otlp:Endpoint to use HTTPS " +
                    "when OpenTelemetry:RequireExporterInProduction=true.");
            }

            if (options.AllowInsecureEndpoint)
            {
                failures.Add(
                    "Production telemetry requires OpenTelemetry:Otlp:AllowInsecureEndpoint=false " +
                    "when OpenTelemetry:RequireExporterInProduction=true.");
            }
        }
        else
        {
            var isHttp = string.Equals(endpoint!.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
            if (isHttp && !options.AllowInsecureEndpoint)
            {
                failures.Add(
                    "OpenTelemetry:Otlp:AllowInsecureEndpoint=true is required for an HTTP endpoint; " +
                    "use HTTPS unless plaintext telemetry transport is explicitly accepted.");
            }
            else if (!isHttp && options.AllowInsecureEndpoint)
            {
                failures.Add(
                    "OpenTelemetry:Otlp:AllowInsecureEndpoint must be false when the endpoint uses HTTPS.");
            }
        }

        if (!string.Equals(options.Protocol, "Grpc", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(options.Protocol, "HttpProtobuf", StringComparison.OrdinalIgnoreCase))
        {
            failures.Add("OpenTelemetry:Otlp:Protocol must be Grpc or HttpProtobuf.");
        }

        ValidateCompression(options.Compression, failures);
        ValidateHeaders(options.Headers, failures);
        ValidateTlsMaterial(options, endpoint, mutualTlsRequiredInProduction, failures);
        if (options.ExportTimeoutMilliseconds is < 100 or > 120_000)
            failures.Add("OpenTelemetry:Otlp:ExportTimeoutMilliseconds must be between 100 and 120000.");
        if (options.MetricExportIntervalMilliseconds is < 1_000 or > 300_000)
            failures.Add("OpenTelemetry:Otlp:MetricExportIntervalMilliseconds must be between 1000 and 300000.");
        if (options.BatchScheduledDelayMilliseconds is < 100 or > 60_000)
            failures.Add("OpenTelemetry:Otlp:BatchScheduledDelayMilliseconds must be between 100 and 60000.");
        if (options.BatchMaxQueueSize is < 128 or > 100_000)
            failures.Add("OpenTelemetry:Otlp:BatchMaxQueueSize must be between 128 and 100000.");
        if (options.BatchMaxExportBatchSize < 1 || options.BatchMaxExportBatchSize > options.BatchMaxQueueSize)
            failures.Add("OpenTelemetry:Otlp:BatchMaxExportBatchSize must be positive and no greater than BatchMaxQueueSize.");
    }

    private void ValidateTlsMaterial(
        AgentOtlpExporterOptions options,
        Uri? endpoint,
        bool mutualTlsRequiredInProduction,
        ICollection<string> failures)
    {
        var configuredPathCount = AgentOtlpTlsMaterial.GetConfiguredPathCount(options);
        if (configuredPathCount is > 0 and < AgentOtlpTlsMaterial.RequiredPathCount)
        {
            failures.Add(
                "OpenTelemetry:Otlp mutual TLS requires TlsCaCertificatePath, " +
                "TlsClientCertificatePath, and TlsClientKeyPath to be configured together; " +
                "configured path values are intentionally omitted.");
            return;
        }

        if (isProduction && mutualTlsRequiredInProduction && configuredPathCount == 0)
        {
            failures.Add(
                "Production telemetry requires OTLP mutual TLS. Configure OpenTelemetry:Otlp:" +
                "TlsCaCertificatePath, TlsClientCertificatePath, and TlsClientKeyPath, or explicitly set " +
                "OpenTelemetry:RequireMutualTlsInProduction=false to accept server-authenticated TLS only.");
            return;
        }

        if (configuredPathCount == 0)
        {
            if (AgentOtlpWindowsTlsHelper.IsConfigured(options))
            {
                failures.Add(
                    "OpenTelemetry:Otlp Windows TLS helper paths require complete mutual TLS material; " +
                    "configured path values are intentionally omitted.");
            }

            return;
        }

        if (endpoint is not null &&
            !string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            failures.Add("OpenTelemetry:Otlp mutual TLS material requires an HTTPS endpoint.");
        }

        AgentOtlpTlsMaterial.Validate(options, failures);
        if (isProduction && OperatingSystem.IsWindows())
            AgentOtlpWindowsTlsHelper.Validate(options, failures);
    }

    private void ValidateCompression(string? configuredCompression, ICollection<string> failures)
    {
        if (!AgentOtlpCompression.TryParse(configuredCompression, out var compression))
        {
            failures.Add("OpenTelemetry:Otlp:Compression must be None or Gzip.");
            return;
        }

        if (compressionEnvironmentPreference is not null &&
            (!AgentOtlpCompression.TryParse(compressionEnvironmentPreference, out var environmentCompression) ||
             environmentCompression != compression))
        {
            failures.Add(
                $"{AgentOtlpCompression.EnvironmentVariableName} conflicts with " +
                "OpenTelemetry:Otlp:Compression. Remove the environment variable or set both to the same " +
                "supported value; the environment value is intentionally omitted.");
        }
    }

    private void ValidateMetricTemporality(
        string? configuredPreference,
        bool exporterRequiredInProduction,
        ICollection<string> failures)
    {
        if (!AgentMetricTemporality.TryParse(configuredPreference, out var preference))
        {
            failures.Add(
                "OpenTelemetry:Otlp:MetricTemporalityPreference must be Cumulative, Delta, or LowMemory.");
            return;
        }

        if (isProduction &&
            exporterRequiredInProduction &&
            preference != AgentMetricTemporalityMode.Cumulative)
        {
            failures.Add(
                "Production telemetry requires OpenTelemetry:Otlp:MetricTemporalityPreference=Cumulative " +
                "when OpenTelemetry:RequireExporterInProduction=true.");
        }

        if (!string.IsNullOrWhiteSpace(metricsTemporalityEnvironmentPreference) &&
            (!AgentMetricTemporality.TryParse(metricsTemporalityEnvironmentPreference, out var environmentPreference) ||
             environmentPreference != preference))
        {
            failures.Add(
                "OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE conflicts with " +
                "OpenTelemetry:Otlp:MetricTemporalityPreference. Remove the environment variable or set both " +
                "to the same supported value.");
        }
    }

    private void ValidateMetricDefaultHistogramAggregation(
        string? configuredAggregation,
        bool exporterRequiredInProduction,
        ICollection<string> failures)
    {
        if (!AgentMetricDefaultHistogramAggregation.TryParse(configuredAggregation, out var aggregation))
        {
            failures.Add(
                "OpenTelemetry:Otlp:MetricDefaultHistogramAggregation must be " +
                "ExplicitBucketHistogram or Base2ExponentialBucketHistogram.");
            return;
        }

        if (isProduction &&
            exporterRequiredInProduction &&
            aggregation != AgentMetricDefaultHistogramAggregationMode.ExplicitBucketHistogram)
        {
            failures.Add(
                "Production telemetry requires " +
                "OpenTelemetry:Otlp:MetricDefaultHistogramAggregation=ExplicitBucketHistogram " +
                "when OpenTelemetry:RequireExporterInProduction=true.");
        }

        if (!string.IsNullOrWhiteSpace(metricsDefaultHistogramAggregationEnvironmentPreference) &&
            (!AgentMetricDefaultHistogramAggregation.TryParseSdkConfigurationValue(
                metricsDefaultHistogramAggregationEnvironmentPreference,
                out var environmentAggregation) ||
             environmentAggregation != aggregation))
        {
            failures.Add(
                $"{AgentMetricDefaultHistogramAggregation.EnvironmentVariableName} conflicts with " +
                "OpenTelemetry:Otlp:MetricDefaultHistogramAggregation. Remove the environment variable or set both " +
                "to the same supported value.");
        }
    }

    private static bool TryValidateEndpoint(string? value, out Uri? endpoint, out string failure)
    {
        endpoint = null;
        failure = "OpenTelemetry:Otlp:Endpoint must be an absolute HTTP or HTTPS URI without user info, query, or fragment.";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        if (string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        endpoint = uri;
        failure = string.Empty;
        return true;
    }

    private static void ValidateHeaders(string? value, ICollection<string> failures)
    {
        var failure = AgentOtlpHeaders.GetValidationFailure(value);
        if (failure is not null)
            failures.Add(failure);
    }
}

internal static class AgentOtlpHeaders
{
    public const int MaximumEncodedLength = 16_384;
    public const int MaximumHeaderCount = 32;
    public const int MaximumHeaderNameLength = 128;
    public const int MaximumHeaderValueLength = 4_096;

    private static readonly HashSet<string> ReservedHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Content-Encoding",
        "Content-Length",
        "Content-Type",
        "Host",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "TE",
        "Trailer",
        "Transfer-Encoding",
        "Upgrade",
        "User-Agent",
        "baggage",
        "traceparent",
        "tracestate"
    };

    public static string? GetValidationFailure(string? encodedHeaders)
    {
        if (string.IsNullOrWhiteSpace(encodedHeaders))
            return null;

        if (encodedHeaders.Length > MaximumEncodedLength)
        {
            return $"OpenTelemetry:Otlp:Headers must be at most {MaximumEncodedLength} encoded characters.";
        }

        string decodedHeaders;
        try
        {
            // OpenTelemetry .NET 1.17.0 decodes the complete option before splitting entries.
            // Validate that exact semantic representation so startup acceptance cannot differ
            // from the export client created later.
            decodedHeaders = Uri.UnescapeDataString(encodedHeaders);
        }
        catch (UriFormatException)
        {
            return "OpenTelemetry:Otlp:Headers contains invalid URI escaping.";
        }

        if (decodedHeaders.Length > MaximumEncodedLength)
        {
            return $"OpenTelemetry:Otlp:Headers must decode to at most {MaximumEncodedLength} characters.";
        }

        if (decodedHeaders.Count(character => character == ',') !=
                encodedHeaders.Count(character => character == ',') ||
            decodedHeaders.Count(character => character == '=') !=
                encodedHeaders.Count(character => character == '='))
        {
            return "OpenTelemetry:Otlp:Headers must not percent-encode comma or equals delimiters.";
        }

        if (decodedHeaders.Any(IsForbiddenHeaderCharacter))
        {
            return "OpenTelemetry:Otlp:Headers decoded names and values cannot contain control or line-separator characters.";
        }

        var entries = decodedHeaders.Split(',', StringSplitOptions.None);
        if (entries.Length > MaximumHeaderCount)
        {
            return $"OpenTelemetry:Otlp:Headers must contain at most {MaximumHeaderCount} entries.";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                return "OpenTelemetry:Otlp:Headers cannot contain empty entries.";
            }

            var separator = entry.IndexOf('=');
            if (separator <= 0)
            {
                return "OpenTelemetry:Otlp:Headers must use comma-separated name=value entries.";
            }

            var headerName = entry[..separator].Trim();
            var headerValue = entry[(separator + 1)..].Trim();
            if (headerName.Length == 0 || !headerName.All(IsHeaderNameCharacter))
            {
                return "OpenTelemetry:Otlp:Headers contains an invalid HTTP header name.";
            }

            if (headerName.Length > MaximumHeaderNameLength)
            {
                return $"OpenTelemetry:Otlp:Headers names must be at most {MaximumHeaderNameLength} characters.";
            }

            if (headerValue.Length > MaximumHeaderValueLength)
            {
                return $"OpenTelemetry:Otlp:Headers values must be at most {MaximumHeaderValueLength} characters.";
            }

            if (!names.Add(headerName))
            {
                return "OpenTelemetry:Otlp:Headers cannot contain duplicate header names (case-insensitive).";
            }

            if (ReservedHeaderNames.Contains(headerName) ||
                headerName.StartsWith("grpc-", StringComparison.OrdinalIgnoreCase))
            {
                return "OpenTelemetry:Otlp:Headers cannot set transport-controlled, gRPC-reserved, or trace-propagation headers.";
            }
        }

        return null;
    }

    private static bool IsForbiddenHeaderCharacter(char value) =>
        char.IsControl(value) ||
        char.IsSurrogate(value) ||
        char.GetUnicodeCategory(value) is
            System.Globalization.UnicodeCategory.LineSeparator or
            System.Globalization.UnicodeCategory.ParagraphSeparator;

    private static bool IsHeaderNameCharacter(char value) =>
        char.IsAsciiLetterOrDigit(value) || value is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
}

internal static class AgentOtlpTlsMaterial
{
    public const int RequiredPathCount = 3;
    public const int MaximumPathLength = 4_096;
    public const int MaximumCertificateFileBytes = 1_048_576;
    public const int MaximumPrivateKeyFileBytes = 262_144;
    public const string CaCertificateEnvironmentVariableName = "OTEL_EXPORTER_OTLP_CERTIFICATE";
    public const string ClientCertificateEnvironmentVariableName = "OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE";
    public const string ClientKeyEnvironmentVariableName = "OTEL_EXPORTER_OTLP_CLIENT_KEY";

    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    public static bool IsConfigured(AgentOtlpExporterOptions options) =>
        GetConfiguredPathCount(options) > 0;

    public static int GetConfiguredPathCount(AgentOtlpExporterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var count = 0;
        if (!string.IsNullOrWhiteSpace(options.TlsCaCertificatePath))
            count++;
        if (!string.IsNullOrWhiteSpace(options.TlsClientCertificatePath))
            count++;
        if (!string.IsNullOrWhiteSpace(options.TlsClientKeyPath))
            count++;
        return count;
    }

    public static void Validate(AgentOtlpExporterOptions options, ICollection<string> failures)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(failures);

        var caValid = ValidatePathAndFile(
            options.TlsCaCertificatePath,
            "TLS CA certificate",
            MaximumCertificateFileBytes,
            failures);
        var clientCertificateValid = ValidatePathAndFile(
            options.TlsClientCertificatePath,
            "TLS client certificate",
            MaximumCertificateFileBytes,
            failures);
        var clientKeyValid = ValidatePathAndFile(
            options.TlsClientKeyPath,
            "TLS client private key",
            MaximumPrivateKeyFileBytes,
            failures);
        if (!caValid || !clientCertificateValid || !clientKeyValid)
            return;

        ValidateCertificateMaterial(options, failures);
    }

    private static bool ValidatePathAndFile(
        string path,
        string materialName,
        int maximumFileBytes,
        ICollection<string> failures)
    {
        if (path.Length > MaximumPathLength)
        {
            failures.Add($"OpenTelemetry:Otlp {materialName} path must be at most {MaximumPathLength} characters.");
            return false;
        }

        if (!string.Equals(path, path.Trim(), StringComparison.Ordinal) || path.Any(IsForbiddenPathCharacter))
        {
            failures.Add(
                $"OpenTelemetry:Otlp {materialName} path must not contain surrounding whitespace, " +
                "control characters, surrogates, or line separators.");
            return false;
        }

        if (!IsCanonicalAbsolutePath(path))
        {
            failures.Add($"OpenTelemetry:Otlp {materialName} path must be absolute and canonical.");
            return false;
        }

        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & FileAttributes.Directory) != 0)
            {
                failures.Add($"OpenTelemetry:Otlp {materialName} file is missing or not a regular file.");
                return false;
            }

            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LinkTarget is not null)
            {
                failures.Add($"OpenTelemetry:Otlp {materialName} file must not be a symbolic link or reparse point.");
                return false;
            }

            if (file.Length <= 0 || file.Length > maximumFileBytes)
            {
                failures.Add(
                    $"OpenTelemetry:Otlp {materialName} file must be non-empty and no larger than " +
                    $"{maximumFileBytes} bytes.");
                return false;
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1,
                FileOptions.SequentialScan);
            _ = stream.ReadByte();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            failures.Add($"OpenTelemetry:Otlp {materialName} file is missing or unreadable.");
            return false;
        }
    }

    private static void ValidateCertificateMaterial(
        AgentOtlpExporterOptions options,
        ICollection<string> failures)
    {
        var now = TimeProvider.System.GetUtcNow();
        X509Certificate2Collection? caCertificates = null;
        try
        {
            var caPem = AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8File(
                options.TlsCaCertificatePath,
                MaximumCertificateFileBytes);
            caCertificates = AgentOtlpSecureHttpClientFactory.LoadCertificateBundle(
                caPem,
                AgentOtlpSecureHttpClientFactory.MaximumCaCertificateCount,
                "CA");
            ValidateCaCertificateBundleSemantics(caCertificates, failures, now);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or CryptographicException or
            ArgumentException or InvalidOperationException or DecoderFallbackException)
        {
            failures.Add(
                "OpenTelemetry:Otlp TLS CA certificate file must contain only a bounded, unique PEM certificate bundle.");
        }
        finally
        {
            DisposeCertificates(caCertificates);
        }

        X509Certificate2Collection? clientCertificates = null;
        char[]? clientKeyPem = null;
        try
        {
            var clientCertificatePem = AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8File(
                options.TlsClientCertificatePath,
                MaximumCertificateFileBytes);
            clientCertificates = AgentOtlpSecureHttpClientFactory.LoadCertificateBundle(
                clientCertificatePem,
                AgentOtlpSecureHttpClientFactory.MaximumClientCertificateCount,
                "client");
            clientKeyPem = AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8SecretFile(
                options.TlsClientKeyPath,
                MaximumPrivateKeyFileBytes);
            X509Certificate2 clientCertificate;
            try
            {
                AgentOtlpSecureHttpClientFactory.ValidateSinglePrivateKeyPem(clientKeyPem);
                clientCertificate = X509Certificate2.CreateFromPem(
                    clientCertificatePem.AsSpan(),
                    clientKeyPem);
            }
            finally
            {
                AgentOtlpSecureHttpClientFactory.ClearSensitiveCharacters(clientKeyPem);
                clientKeyPem = null;
            }

            using (clientCertificate)
            {
                ValidateClientCertificateBundleSemantics(
                    clientCertificate,
                    clientCertificates,
                    failures,
                    now);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or CryptographicException or
            ArgumentException or InvalidOperationException or DecoderFallbackException)
        {
            failures.Add(
                "OpenTelemetry:Otlp TLS client certificate and private key files must contain a bounded leaf-first certificate bundle and one supported, matching key pair.");
        }
        finally
        {
            if (clientKeyPem is not null)
                AgentOtlpSecureHttpClientFactory.ClearSensitiveCharacters(clientKeyPem);
            DisposeCertificates(clientCertificates);
        }
    }

    internal static void ValidateCaCertificateBundleSemantics(
        X509Certificate2Collection caCertificates,
        ICollection<string> failures,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(caCertificates);
        ArgumentNullException.ThrowIfNull(failures);

        foreach (var caCertificate in caCertificates.Cast<X509Certificate2>())
        {
            if (!HasStrongPublicKey(caCertificate))
            {
                failures.Add("OpenTelemetry:Otlp every TLS CA certificate must have a supported strong public key (RSA >= 2048 or ECDSA >= 256 bits).");
                break;
            }
        }

        foreach (var caCertificate in caCertificates.Cast<X509Certificate2>())
        {
            if (!AgentOtlpCertificateSignaturePolicy.IsSupported(caCertificate))
            {
                failures.Add("OpenTelemetry:Otlp every TLS CA certificate must use a supported SHA-2 signature digest profile.");
                break;
            }
        }

        foreach (var caCertificate in caCertificates.Cast<X509Certificate2>())
        {
            if (!IsCurrentlyValid(caCertificate, now))
            {
                failures.Add("OpenTelemetry:Otlp every TLS CA certificate must be currently valid.");
                break;
            }
        }

        foreach (var caCertificate in caCertificates.Cast<X509Certificate2>())
        {
            if (!IsCertificateAuthority(caCertificate))
            {
                failures.Add(
                    "OpenTelemetry:Otlp every TLS CA certificate must assert CA basic constraints.");
                break;
            }
        }
    }

    internal static void ValidateClientCertificateBundleSemantics(
        X509Certificate2 clientCertificate,
        X509Certificate2Collection clientCertificates,
        ICollection<string> failures,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(clientCertificate);
        ArgumentNullException.ThrowIfNull(clientCertificates);
        ArgumentNullException.ThrowIfNull(failures);
        var initialFailureCount = failures.Count;

        if (!clientCertificate.HasPrivateKey ||
            !CryptographicOperations.FixedTimeEquals(
                clientCertificate.RawDataMemory.Span,
                clientCertificates[0].RawDataMemory.Span))
        {
            failures.Add(
                "OpenTelemetry:Otlp TLS client certificate bundle must place the matching private-key leaf first.");
        }

        if (!HasStrongPublicKey(clientCertificate))
        {
            failures.Add("OpenTelemetry:Otlp TLS client certificate must have a supported strong public key (RSA >= 2048 or ECDSA >= 256 bits).");
        }

        if (!AgentOtlpCertificateSignaturePolicy.IsSupported(clientCertificate))
        {
            failures.Add("OpenTelemetry:Otlp TLS client certificate must use a supported SHA-2 signature digest profile.");
        }

        if (!IsCurrentlyValid(clientCertificate, now))
        {
            failures.Add("OpenTelemetry:Otlp TLS client certificate is not currently valid.");
        }

        var enhancedKeyUsage = clientCertificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().ToArray();
        if (enhancedKeyUsage.Length > 0 &&
            !enhancedKeyUsage.SelectMany(extension => extension.EnhancedKeyUsages.Cast<Oid>())
                .Any(oid => string.Equals(oid.Value, ClientAuthenticationOid, StringComparison.Ordinal)))
        {
            failures.Add("OpenTelemetry:Otlp TLS client certificate must permit client authentication.");
        }

        for (var index = 1; index < clientCertificates.Count; index++)
        {
            if (!HasStrongPublicKey(clientCertificates[index]))
            {
                failures.Add("OpenTelemetry:Otlp every TLS client chain entry must have a supported strong public key (RSA >= 2048 or ECDSA >= 256 bits).");
                break;
            }

            if (!AgentOtlpCertificateSignaturePolicy.IsSupported(clientCertificates[index]))
            {
                failures.Add("OpenTelemetry:Otlp every TLS client chain entry must use a supported SHA-2 signature digest profile.");
                break;
            }

            if (!IsCurrentlyValid(clientCertificates[index], now) ||
                !IsCertificateAuthority(clientCertificates[index]))
            {
                failures.Add(
                    "OpenTelemetry:Otlp TLS client certificate chain entries after the leaf must be currently valid certificate authorities.");
                break;
            }
        }

        // Reuse the outgoing-presentation policy, never the independent Collector trust bundle.
        // Keep semantic failures redacted and shared by startup validation, inspection and factory.
        if (failures.Count == initialFailureCount)
        {
            try
            {
                var intermediates = new X509Certificate2Collection(
                    clientCertificates.Cast<X509Certificate2>().Skip(1).ToArray());
                AgentTlsPresentationChainPolicy.Validate(
                    clientCertificate, intermediates, now, ClientAuthenticationOid, "OTLP supplied client");
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidOperationException or CryptographicException)
            {
                failures.Add(
                    "OpenTelemetry:Otlp TLS client certificate chain must form a contiguous signature-valid path with valid constraints.");
            }
        }
    }

    // Keep the OTLP policy aligned with the operator TLS minimum; never delegate it to native defaults.
    internal static bool HasStrongPublicKey(X509Certificate2 certificate)
    {
        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is not null)
            return rsa.KeySize >= 2_048;

        using var ecdsa = certificate.GetECDsaPublicKey();
        return ecdsa is not null && ecdsa.KeySize >= 256;
    }

    private static bool IsCertificateAuthority(X509Certificate2 certificate) =>
        certificate.Extensions
            .OfType<X509BasicConstraintsExtension>()
            .Any(extension => extension.CertificateAuthority);

    private static void DisposeCertificates(X509Certificate2Collection? certificates)
    {
        if (certificates is null)
            return;

        foreach (var certificate in certificates.Cast<X509Certificate2>())
            certificate.Dispose();
    }

    private static bool IsCanonicalAbsolutePath(string path)
    {
        if (path.StartsWith("/", StringComparison.Ordinal))
        {
            if (path.Length == 1 || path.EndsWith("/", StringComparison.Ordinal) || path.Contains('\\'))
                return false;

            return path.Split('/', StringSplitOptions.None)
                .Skip(1)
                .All(segment => segment.Length > 0 && segment is not "." and not "..");
        }

        try
        {
            if (!Path.IsPathFullyQualified(path))
                return false;

            var fullPath = Path.GetFullPath(path);
            return string.Equals(
                path,
                fullPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsCurrentlyValid(X509Certificate2 certificate, DateTimeOffset now)
    {
        var notBeforeUtc = new DateTimeOffset(certificate.NotBefore.ToUniversalTime());
        var notAfterUtc = new DateTimeOffset(certificate.NotAfter.ToUniversalTime());
        return now >= notBeforeUtc && now < notAfterUtc;
    }

    private static bool IsForbiddenPathCharacter(char value) =>
        char.IsControl(value) ||
        char.IsSurrogate(value) ||
        char.GetUnicodeCategory(value) is
            System.Globalization.UnicodeCategory.LineSeparator or
            System.Globalization.UnicodeCategory.ParagraphSeparator;
}

internal static class AgentOtlpWindowsTlsHelper
{
    public const int RequiredPathCount = 3;
    public const int MaximumPathLength = 240;
    private const string ExpectedNodeFileName = "node.exe";
    private const string ExpectedWorkerFileName = "agent-otlp-node-worker.cjs";

    public static bool IsConfigured(AgentOtlpExporterOptions options) =>
        GetConfiguredPathCount(options) > 0;

    public static int GetConfiguredPathCount(AgentOtlpExporterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var count = 0;
        if (!string.IsNullOrWhiteSpace(options.WindowsTlsHelperNodePath))
            count++;
        if (!string.IsNullOrWhiteSpace(options.WindowsTlsHelperScriptPath))
            count++;
        if (!string.IsNullOrWhiteSpace(options.WindowsTlsHelperScratchPath))
            count++;
        return count;
    }

    public static void Validate(AgentOtlpExporterOptions options, ICollection<string> failures)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(failures);

        if (GetConfiguredPathCount(options) != RequiredPathCount)
        {
            failures.Add(
                "Production Windows OTLP mutual TLS requires WindowsTlsHelperNodePath, " +
                "WindowsTlsHelperScriptPath, and WindowsTlsHelperScratchPath to be configured together; " +
                "configured path values are intentionally omitted.");
            return;
        }

        var nodeValid = ValidateFile(
            options.WindowsTlsHelperNodePath,
            "Windows TLS helper Node executable",
            ExpectedNodeFileName,
            failures);
        var workerValid = ValidateFile(
            options.WindowsTlsHelperScriptPath,
            "Windows TLS helper worker",
            ExpectedWorkerFileName,
            failures);
        var scratchValid = ValidateDirectory(
            options.WindowsTlsHelperScratchPath,
            "Windows TLS helper scratch directory",
            failures);
        if (!nodeValid || !workerValid || !scratchValid)
            return;

        var nodeDirectory = Path.GetDirectoryName(options.WindowsTlsHelperNodePath)!;
        var workerDirectory = Path.GetDirectoryName(options.WindowsTlsHelperScriptPath)!;
        if (!string.Equals(nodeDirectory, workerDirectory, StringComparison.OrdinalIgnoreCase))
        {
            failures.Add(
                "OpenTelemetry:Otlp Windows TLS helper Node and worker files must share one reviewed bundle directory.");
        }

        if (string.Equals(
                nodeDirectory,
                options.WindowsTlsHelperScratchPath,
                StringComparison.OrdinalIgnoreCase))
        {
            failures.Add(
                "OpenTelemetry:Otlp Windows TLS helper scratch directory must be separate from the reviewed bundle directory.");
        }
    }

    private static bool ValidateFile(
        string path,
        string description,
        string expectedFileName,
        ICollection<string> failures)
    {
        if (!ValidatePath(path, description, failures))
            return false;
        if (!string.Equals(Path.GetFileName(path), expectedFileName, StringComparison.OrdinalIgnoreCase))
        {
            failures.Add($"OpenTelemetry:Otlp {description} must use the reviewed file name {expectedFileName}.");
            return false;
        }

        try
        {
            var file = new FileInfo(path);
            file.Refresh();
            if (!file.Exists || (file.Attributes & FileAttributes.Directory) != 0 || file.Length <= 0)
            {
                failures.Add($"OpenTelemetry:Otlp {description} is missing, empty, or not a regular file.");
                return false;
            }

            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LinkTarget is not null)
            {
                failures.Add($"OpenTelemetry:Otlp {description} must not be a symbolic link or reparse point.");
                return false;
            }

            if (!ValidateDirectoryChain(file.Directory!, description, failures))
                return false;
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1,
                FileOptions.SequentialScan);
            _ = stream.ReadByte();
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            failures.Add($"OpenTelemetry:Otlp {description} is missing or unreadable.");
            return false;
        }
    }

    private static bool ValidateDirectory(
        string path,
        string description,
        ICollection<string> failures)
    {
        if (!ValidatePath(path, description, failures))
            return false;
        try
        {
            var directory = new DirectoryInfo(path);
            directory.Refresh();
            if (!directory.Exists || directory.Parent is null)
            {
                failures.Add($"OpenTelemetry:Otlp {description} is missing or not an admitted directory.");
                return false;
            }

            return ValidateDirectoryChain(directory, description, failures);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            failures.Add($"OpenTelemetry:Otlp {description} is missing or unreadable.");
            return false;
        }
    }

    private static bool ValidatePath(
        string path,
        string description,
        ICollection<string> failures)
    {
        if (path.Length is 0 or > MaximumPathLength ||
            !string.Equals(path, path.Trim(), StringComparison.Ordinal) ||
            path.Any(IsForbiddenPathCharacter))
        {
            failures.Add(
                $"OpenTelemetry:Otlp {description} path must be non-empty, at most {MaximumPathLength} " +
                "characters, and contain no surrounding whitespace, control characters, surrogates, or line separators.");
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(path) ||
                !string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"OpenTelemetry:Otlp {description} path must be absolute and canonical.");
                return false;
            }

            var root = Path.GetPathRoot(path);
            if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\')
            {
                failures.Add($"OpenTelemetry:Otlp {description} path must use a fixed local Windows drive.");
                return false;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed ||
                !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"OpenTelemetry:Otlp {description} path must use a ready fixed local NTFS volume.");
                return false;
            }

            return true;
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            failures.Add($"OpenTelemetry:Otlp {description} path is invalid or inaccessible.");
            return false;
        }
    }

    private static bool ValidateDirectoryChain(
        DirectoryInfo directory,
        string description,
        ICollection<string> failures)
    {
        for (DirectoryInfo? current = directory; current is not null; current = current.Parent)
        {
            current.Refresh();
            if (!current.Exists ||
                (current.Attributes & FileAttributes.ReparsePoint) != 0 ||
                current.LinkTarget is not null)
            {
                failures.Add(
                    $"OpenTelemetry:Otlp {description} path must not traverse a symbolic link or reparse point.");
                return false;
            }
        }

        return true;
    }

    private static bool IsForbiddenPathCharacter(char value) =>
        char.IsControl(value) ||
        char.IsSurrogate(value) ||
        char.GetUnicodeCategory(value) is
            System.Globalization.UnicodeCategory.LineSeparator or
            System.Globalization.UnicodeCategory.ParagraphSeparator;
}
internal enum AgentOtlpCompressionMode
{
    None,
    Gzip
}

internal static class AgentOtlpCompression
{
    public const string EnvironmentVariableName = "OTEL_EXPORTER_OTLP_COMPRESSION";

    public static bool TryParse(string? value, out AgentOtlpCompressionMode mode)
    {
        if (string.Equals(value, "None", StringComparison.OrdinalIgnoreCase))
        {
            mode = AgentOtlpCompressionMode.None;
            return true;
        }

        if (string.Equals(value, "Gzip", StringComparison.OrdinalIgnoreCase))
        {
            mode = AgentOtlpCompressionMode.Gzip;
            return true;
        }

        mode = default;
        return false;
    }
}

internal static class AgentEnvironmentVariableGovernance
{
    public static bool IsForbidden(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        return AgentOtlpTransportEnvironmentVariables.ForbiddenNames.Contains(name, StringComparer.Ordinal) ||
               AgentTelemetryDataEnvironmentVariables.ForbiddenNames.Contains(name, StringComparer.Ordinal) ||
               AgentRuntimeInstrumentationEnvironmentVariables.ForbiddenExactNames.Contains(name, StringComparer.Ordinal) ||
               AgentRuntimeInstrumentationEnvironmentVariables.ForbiddenPrefixes.Any(
                   prefix => name.StartsWith(prefix, StringComparison.Ordinal));
    }
}

internal static class AgentRuntimeInstrumentationEnvironmentVariables
{
    public static IReadOnlyList<string> ForbiddenExactNames { get; } = Array.AsReadOnly(new[]
    {
        // Startup hooks and additional dependency stores can execute or resolve code before application validation.
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_SHARED_STORE",
        "DOTNET_STARTUP_HOOKS",
        // CoreCLR profiler activation can occur before Main. Legacy COR_* names remain supported by the runtime tooling.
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
        // Exporter and file-based configuration selectors can create a second telemetry pipeline outside reviewed wiring.
        "OTEL_CONFIG_FILE",
        "OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED",
        "OTEL_LOGS_EXPORTER",
        "OTEL_METRICS_EXPORTER",
        "OTEL_TRACES_EXPORTER"
    });

    public static IReadOnlyList<string> ForbiddenPrefixes { get; } = Array.AsReadOnly(new[]
    {
        // Reject all current and future .NET auto-instrumentation switches rather than chasing individual additions.
        "OTEL_DOTNET_AUTO_",
        "OTEL_DOTNET_EXPERIMENTAL_"
    });
}

internal static class AgentTelemetryDataEnvironmentVariables
{
    public static IReadOnlyList<string> ForbiddenNames { get; } = Array.AsReadOnly(new[]
    {
        // Resource identity is application-authoritative and must not accept unreviewed attributes.
        "OTEL_RESOURCE_ATTRIBUTES",
        "OTEL_SERVICE_NAME",
        // The application installs a trace-context-only propagator. Environment overrides could
        // re-enable arbitrary baggage propagation through auto-instrumentation or future SDK wiring.
        "OTEL_PROPAGATORS"
    });
}

internal static class AgentOtlpTransportEnvironmentVariables
{
    public static IReadOnlyList<string> ForbiddenNames { get; } = Array.AsReadOnly(new[]
    {
        "OTEL_EXPORTER_OTLP_ENDPOINT",
        "OTEL_EXPORTER_OTLP_HEADERS",
        "OTEL_EXPORTER_OTLP_PROTOCOL",
        "OTEL_EXPORTER_OTLP_TIMEOUT",
        "OTEL_EXPORTER_OTLP_INSECURE",
        "OTEL_EXPORTER_OTLP_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT",
        "OTEL_EXPORTER_OTLP_TRACES_HEADERS",
        "OTEL_EXPORTER_OTLP_TRACES_PROTOCOL",
        "OTEL_EXPORTER_OTLP_TRACES_TIMEOUT",
        "OTEL_EXPORTER_OTLP_TRACES_INSECURE",
        "OTEL_EXPORTER_OTLP_TRACES_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_TRACES_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_TRACES_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_TRACES_COMPRESSION",
        "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_METRICS_HEADERS",
        "OTEL_EXPORTER_OTLP_METRICS_PROTOCOL",
        "OTEL_EXPORTER_OTLP_METRICS_TIMEOUT",
        "OTEL_EXPORTER_OTLP_METRICS_INSECURE",
        "OTEL_EXPORTER_OTLP_METRICS_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_METRICS_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_METRICS_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_METRICS_COMPRESSION",
        "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_LOGS_HEADERS",
        "OTEL_EXPORTER_OTLP_LOGS_PROTOCOL",
        "OTEL_EXPORTER_OTLP_LOGS_TIMEOUT",
        "OTEL_EXPORTER_OTLP_LOGS_INSECURE",
        "OTEL_EXPORTER_OTLP_LOGS_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_LOGS_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_LOGS_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_LOGS_COMPRESSION"
    });
}

internal enum AgentMetricTemporalityMode
{
    Cumulative,
    Delta,
    LowMemory
}

internal static class AgentMetricTemporality
{
    public static bool TryParse(string? value, out AgentMetricTemporalityMode mode)
    {
        if (string.Equals(value, "Cumulative", StringComparison.OrdinalIgnoreCase))
        {
            mode = AgentMetricTemporalityMode.Cumulative;
            return true;
        }

        if (string.Equals(value, "Delta", StringComparison.OrdinalIgnoreCase))
        {
            mode = AgentMetricTemporalityMode.Delta;
            return true;
        }

        if (string.Equals(value, "LowMemory", StringComparison.OrdinalIgnoreCase))
        {
            mode = AgentMetricTemporalityMode.LowMemory;
            return true;
        }

        mode = default;
        return false;
    }
}

internal enum AgentMetricDefaultHistogramAggregationMode
{
    ExplicitBucketHistogram,
    Base2ExponentialBucketHistogram
}

internal static class AgentMetricDefaultHistogramAggregation
{
    public const string EnvironmentVariableName =
        "OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION";

    public static bool TryParse(string? value, out AgentMetricDefaultHistogramAggregationMode mode)
    {
        if (string.Equals(value, "ExplicitBucketHistogram", StringComparison.OrdinalIgnoreCase))
        {
            mode = AgentMetricDefaultHistogramAggregationMode.ExplicitBucketHistogram;
            return true;
        }

        if (string.Equals(value, "Base2ExponentialBucketHistogram", StringComparison.OrdinalIgnoreCase))
        {
            mode = AgentMetricDefaultHistogramAggregationMode.Base2ExponentialBucketHistogram;
            return true;
        }

        return TryParseSdkConfigurationValue(value, out mode);
    }

    public static bool TryParseSdkConfigurationValue(
        string? value,
        out AgentMetricDefaultHistogramAggregationMode mode)
    {
        if (string.Equals(value, "explicit_bucket_histogram", StringComparison.OrdinalIgnoreCase))
        {
            mode = AgentMetricDefaultHistogramAggregationMode.ExplicitBucketHistogram;
            return true;
        }

        if (string.Equals(value, "base2_exponential_bucket_histogram", StringComparison.OrdinalIgnoreCase))
        {
            mode = AgentMetricDefaultHistogramAggregationMode.Base2ExponentialBucketHistogram;
            return true;
        }

        mode = default;
        return false;
    }

    public static string ToSdkConfigurationValue(AgentMetricDefaultHistogramAggregationMode mode) => mode switch
    {
        AgentMetricDefaultHistogramAggregationMode.ExplicitBucketHistogram => "explicit_bucket_histogram",
        AgentMetricDefaultHistogramAggregationMode.Base2ExponentialBucketHistogram =>
            "base2_exponential_bucket_histogram",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported histogram aggregation mode.")
    };
}
