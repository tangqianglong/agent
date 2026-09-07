using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodingAgent.DeveloperSessionResultPreflight;

public static class DeveloperSessionResultPreflightCommand
{
    public const int CompatibleExitCode = 0;
    public const int UsageErrorExitCode = 2;
    public const int IncompatibleExitCode = 3;
    public const int ScanIncompleteExitCode = 4;

    private const int DefaultTimeoutSeconds = 600;
    private static readonly JsonSerializerOptions OutputJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken,
        Func<DeveloperSessionResultPreflightOptions, IDeveloperSessionResultRecordSource>? sourceFactory = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (!TryParse(args, out var options, out var parseError))
        {
            await error.WriteLineAsync(parseError);
            await WriteUsageAsync(error);
            return UsageErrorExitCode;
        }

        if (options.ShowHelp)
        {
            await WriteUsageAsync(output);
            return CompatibleExitCode;
        }

        sourceFactory ??= static parsedOptions => new SqlServerDeveloperSessionResultRecordSource(
            parsedOptions.ConnectionStringEnvironmentVariable,
            parsedOptions.TimeoutSeconds);
        timeProvider ??= TimeProvider.System;

        DeveloperSessionResultPreflightReport report;
        try
        {
            var source = sourceFactory(options) ??
                throw new DeveloperSessionResultScanException(
                    DeveloperSessionResultScanFailureCode.SourceConfigurationInvalid);
            report = await DeveloperSessionResultPreflightScanner.ScanAsync(
                source,
                timeProvider,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync(
                "Developer completion-result preflight was cancelled before a complete decision was produced.");
            return ScanIncompleteExitCode;
        }
        catch (DeveloperSessionResultScanException exception)
        {
            report = new DeveloperSessionResultPreflightReport(
                DeveloperSessionResultPreflightReportProtocol.CurrentSchemaVersion,
                timeProvider.GetUtcNow(),
                false,
                exception.FailureCode.ToString(),
                0,
                0,
                0,
                0,
                0,
                [],
                []);
        }

        if (options.Json)
            await output.WriteLineAsync(JsonSerializer.Serialize(report, OutputJsonOptions));
        else
            await WriteHumanReportAsync(report, output);

        if (!report.ScanCompleted)
            return ScanIncompleteExitCode;
        return report.Issues.Count == 0 ? CompatibleExitCode : IncompatibleExitCode;
    }

    private static async Task WriteHumanReportAsync(
        DeveloperSessionResultPreflightReport report,
        TextWriter output)
    {
        var status = !report.ScanCompleted
            ? "INCOMPLETE"
            : report.Issues.Count == 0 ? "CLEAN" : "BLOCKED";
        await output.WriteLineAsync($"Developer completion-result preflight: {status}");
        await output.WriteLineAsync($"Report schema: {report.SchemaVersion}");
        await output.WriteLineAsync($"Generated at UTC: {report.GeneratedAtUtc:O}");
        await output.WriteLineAsync($"Records scanned: {report.RecordsScanned}");
        await output.WriteLineAsync($"Checkpoints scanned: {report.CheckpointsScanned}");
        await output.WriteLineAsync($"Completion results scanned: {report.CompletionResultsScanned}");
        await output.WriteLineAsync($"Completed checkpoints: {report.CompletedCheckpoints}");
        await output.WriteLineAsync($"Compatible completed results: {report.CompatibleCompletedResults}");

        if (report.SchemaDistribution.Count == 0)
        {
            await output.WriteLineAsync("Schema distribution: none");
        }
        else
        {
            await output.WriteLineAsync("Schema distribution:");
            foreach (var schema in report.SchemaDistribution)
            {
                var label = schema.SchemaVersion?.ToString() ?? "missing";
                await output.WriteLineAsync($"  schema {label}: {schema.Count}");
            }
        }

        if (!report.ScanCompleted)
        {
            await output.WriteLineAsync($"Scan failure category: {report.ScanFailureCode ?? "Unknown"}");
            await output.WriteLineAsync(
                "This partial scan is not rollout authorization. Fix the read path and rerun from the beginning.");
            return;
        }

        if (report.Issues.Count == 0)
        {
            await output.WriteLineAsync("No incompatible or corrupt rows were detected.");
            return;
        }

        await output.WriteLineAsync("Blockers:");
        foreach (var issue in report.Issues)
        {
            await output.WriteLineAsync($"  {issue.Code}: {issue.Count}");
            await output.WriteLineAsync($"    {issue.Description}");
            await output.WriteLineAsync($"    Remediation: {issue.Remediation}");
        }
    }

    private static bool TryParse(
        IReadOnlyList<string> args,
        out DeveloperSessionResultPreflightOptions options,
        out string error)
    {
        var connectionStringEnvironmentVariable =
            SqlServerDeveloperSessionResultRecordSource.DefaultConnectionStringEnvironmentVariable;
        var timeoutSeconds = DefaultTimeoutSeconds;
        var json = false;
        var showHelp = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (argument)
            {
                case "--connection-string-env":
                    if (!TryReadValue(args, ref index, out connectionStringEnvironmentVariable) ||
                        !IsEnvironmentVariableName(connectionStringEnvironmentVariable))
                    {
                        return Fail(
                            "--connection-string-env must be a valid environment variable name.",
                            out options,
                            out error);
                    }
                    break;
                case "--timeout-seconds":
                    if (!TryReadValue(args, ref index, out var timeoutValue) ||
                        !int.TryParse(timeoutValue, out timeoutSeconds) ||
                        timeoutSeconds is < 1 or > 7200)
                    {
                        return Fail(
                            "--timeout-seconds must be an integer from 1 to 7200.",
                            out options,
                            out error);
                    }
                    break;
                case "--json":
                    json = true;
                    break;
                case "--help" or "-h":
                    showHelp = true;
                    break;
                default:
                    return Fail($"Unknown argument: {argument}", out options, out error);
            }
        }

        options = new DeveloperSessionResultPreflightOptions(
            connectionStringEnvironmentVariable,
            timeoutSeconds,
            json,
            showHelp);
        error = string.Empty;
        return true;
    }

    private static bool TryReadValue(
        IReadOnlyList<string> args,
        ref int index,
        out string value)
    {
        if (index + 1 >= args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            value = string.Empty;
            return false;
        }

        value = args[++index];
        return !string.IsNullOrWhiteSpace(value);
    }

    private static bool IsEnvironmentVariableName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !(char.IsAsciiLetter(value[0]) || value[0] == '_'))
        {
            return false;
        }

        return value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    private static bool Fail(
        string message,
        out DeveloperSessionResultPreflightOptions options,
        out string error)
    {
        options = default!;
        error = message;
        return false;
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("Usage:");
        await writer.WriteLineAsync(
            "  dotnet run --project tools/CodingAgent.DeveloperSessionResultPreflight -- [--connection-string-env <name>] [--timeout-seconds <1-7200>] [--json]");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync(
            "The connection string is accepted only through an environment variable. The tool forces ApplicationIntent=ReadOnly, disables pooling/retry, runs one streaming serializable SELECT, and never emits payloads or file paths.");
        await writer.WriteLineAsync(
            "Run only after submission freeze and old-Worker drain, using a SELECT-only SQL identity.");
        await writer.WriteLineAsync(
            "Exit codes: 0 clean, 2 usage error, 3 incompatible/corrupt rows, 4 incomplete scan.");
    }
}

public sealed record DeveloperSessionResultPreflightOptions(
    string ConnectionStringEnvironmentVariable,
    int TimeoutSeconds,
    bool Json,
    bool ShowHelp);
