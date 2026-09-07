using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;

namespace CodingAgent.EventBenchmarks;

public static class EventBenchmarkCommand
{
    public const int SuccessExitCode = 0;
    public const int UsageErrorExitCode = 2;
    public const int IntegrityFailureExitCode = 3;
    public const int ReadFailureExitCode = 4;
    public const int AcceptanceFailureExitCode = 5;
    public const string DefaultConnectionStringEnvironmentVariable = "ConnectionStrings__CodingAgent";

    private static readonly JsonSerializerOptions OutputJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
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
            return SuccessExitCode;
        }

        try
        {
            LoadedEventBenchmarkAcceptancePolicy? loadedPolicy = null;
            if (options.AcceptancePolicyPath is not null)
            {
                loadedPolicy = await EventBenchmarkAcceptancePolicyLoader.LoadAsync(
                    options.AcceptancePolicyPath,
                    options.AcceptancePolicySha256!,
                    cancellationToken);
            }

            await using var source = CreateSource(options);
            var report = await EventBenchmarkRunner.RunAsync(source, options, loadedPolicy, cancellationToken);
            var reportJson = JsonSerializer.Serialize(report, OutputJsonOptions);
            if (options.OutputPath is not null)
            {
                await WriteReportAtomicallyAsync(
                    options.OutputPath,
                    reportJson,
                    options.ReplaceOutput,
                    cancellationToken);
            }

            if (options.Json)
                await output.WriteLineAsync(reportJson);
            else
                await WriteHumanReportAsync(report, options.OutputPath, output);

            if (!report.Integrity.IsClean)
                return IntegrityFailureExitCode;
            if (report.Acceptance.Evaluated && report.Acceptance.Passed != true)
                return AcceptanceFailureExitCode;
            return SuccessExitCode;
        }
        catch (EventBenchmarkPolicyValidationException exception)
        {
            await error.WriteLineAsync($"Event benchmark acceptance policy is invalid: {exception.Message}");
            return UsageErrorExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Event benchmark was cancelled.");
            return ReadFailureExitCode;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            JsonException or SqlException or InvalidOperationException or ArgumentException)
        {
            await error.WriteLineAsync($"Event benchmark failed: {exception.Message}");
            return ReadFailureExitCode;
        }
    }

    private static IEventBenchmarkSource CreateSource(EventBenchmarkOptions options)
    {
        if (options.Provider == EventBenchmarkProvider.File)
        {
            var path = options.Path ?? Path.Combine("src", "CodingAgent.Api", "App_Data", "jobs");
            return new FileEventBenchmarkSource(path);
        }

        var connectionString = Environment.GetEnvironmentVariable(options.ConnectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Environment variable {options.ConnectionStringEnvironmentVariable} is missing or empty.");
        }

        return new SqlServerEventBenchmarkSource(
            connectionString,
            options.TimeoutSeconds,
            options.MaxEventsPerJob);
    }

    private static bool TryParse(
        IReadOnlyList<string> args,
        out EventBenchmarkOptions options,
        out string error)
    {
        var provider = EventBenchmarkProvider.File;
        var providerSpecified = false;
        string? path = null;
        var connectionStringEnvironmentVariable = DefaultConnectionStringEnvironmentVariable;
        var connectionStringEnvironmentSpecified = false;
        string? outputPath = null;
        var replaceOutput = false;
        string? acceptancePolicyPath = null;
        string? acceptancePolicySha256 = null;
        var json = false;
        var showHelp = false;
        var trials = 5;
        var warmupTrials = 1;
        var pageSize = 250;
        var jobLimit = 25;
        var timeoutSeconds = 30;
        var timeoutSpecified = false;
        var maxEventsPerJob = 5_000;
        var maxEventsSpecified = false;
        long maxTotalReplayEvents = 10_000_000;
        long maxTotalPageReads = 1_000_000;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (argument)
            {
                case "--provider":
                    if (!TryReadValue(args, ref index, out var providerValue) ||
                        !Enum.TryParse(providerValue, true, out provider))
                    {
                        return Fail("--provider is required and must be file or sqlserver.", out options, out error);
                    }
                    providerSpecified = true;
                    break;
                case "--path":
                    if (!TryReadValue(args, ref index, out path))
                        return Fail("--path requires a directory.", out options, out error);
                    break;
                case "--connection-string-env":
                    if (!TryReadValue(args, ref index, out connectionStringEnvironmentVariable) ||
                        !IsEnvironmentVariableName(connectionStringEnvironmentVariable))
                    {
                        return Fail(
                            "--connection-string-env requires a portable environment variable name.",
                            out options,
                            out error);
                    }
                    connectionStringEnvironmentSpecified = true;
                    break;
                case "--output":
                    if (!TryReadValue(args, ref index, out outputPath))
                        return Fail("--output requires a file path.", out options, out error);
                    break;
                case "--replace-output":
                    replaceOutput = true;
                    break;
                case "--acceptance-policy":
                    if (!TryReadValue(args, ref index, out acceptancePolicyPath))
                        return Fail("--acceptance-policy requires a JSON file path.", out options, out error);
                    break;
                case "--acceptance-policy-sha256":
                    if (!TryReadValue(args, ref index, out acceptancePolicySha256) ||
                        !EventBenchmarkAcceptancePolicyLoader.IsCanonicalSha256(acceptancePolicySha256))
                    {
                        return Fail(
                            "--acceptance-policy-sha256 requires 64 lowercase hexadecimal characters.",
                            out options,
                            out error);
                    }
                    break;
                case "--trials":
                    if (!TryReadBoundedInt(args, ref index, 1, 50, out trials))
                        return Fail("--trials must be an integer from 1 to 50.", out options, out error);
                    break;
                case "--warmup-trials":
                    if (!TryReadBoundedInt(args, ref index, 0, 10, out warmupTrials))
                        return Fail("--warmup-trials must be an integer from 0 to 10.", out options, out error);
                    break;
                case "--page-size":
                    if (!TryReadBoundedInt(args, ref index, 1, 5_000, out pageSize))
                        return Fail("--page-size must be an integer from 1 to 5000.", out options, out error);
                    break;
                case "--job-limit":
                    if (!TryReadBoundedInt(args, ref index, 1, 1_000, out jobLimit))
                        return Fail("--job-limit must be an integer from 1 to 1000.", out options, out error);
                    break;
                case "--timeout-seconds":
                    if (!TryReadBoundedInt(args, ref index, 1, 600, out timeoutSeconds))
                        return Fail("--timeout-seconds must be an integer from 1 to 600.", out options, out error);
                    timeoutSpecified = true;
                    break;
                case "--max-events-per-job":
                    if (!TryReadBoundedInt(args, ref index, 100, 100_000, out maxEventsPerJob))
                    {
                        return Fail(
                            "--max-events-per-job must be an integer from 100 to 100000.",
                            out options,
                            out error);
                    }
                    maxEventsSpecified = true;
                    break;
                case "--max-total-replay-events":
                    if (!TryReadBoundedLong(args, ref index, 1, 100_000_000, out maxTotalReplayEvents))
                    {
                        return Fail(
                            "--max-total-replay-events must be an integer from 1 to 100000000.",
                            out options,
                            out error);
                    }
                    break;
                case "--max-total-page-reads":
                    if (!TryReadBoundedLong(args, ref index, 100, 10_000_000, out maxTotalPageReads))
                    {
                        return Fail(
                            "--max-total-page-reads must be an integer from 100 to 10000000.",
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

        if (showHelp)
        {
            options = new EventBenchmarkOptions(
                provider,
                path,
                connectionStringEnvironmentVariable ?? DefaultConnectionStringEnvironmentVariable,
                outputPath,
                replaceOutput,
                acceptancePolicyPath,
                acceptancePolicySha256,
                json,
                true,
                trials,
                warmupTrials,
                pageSize,
                jobLimit,
                timeoutSeconds,
                maxEventsPerJob,
                maxTotalReplayEvents,
                maxTotalPageReads);
            error = string.Empty;
            return true;
        }

        if (!providerSpecified)
            return Fail("--provider is required and must be file or sqlserver.", out options, out error);
        if (provider == EventBenchmarkProvider.SqlServer && path is not null)
            return Fail("--path is only valid with --provider file.", out options, out error);
        if (provider == EventBenchmarkProvider.File && connectionStringEnvironmentSpecified)
        {
            return Fail(
                "--connection-string-env is only valid with --provider sqlserver.",
                out options,
                out error);
        }
        if (provider == EventBenchmarkProvider.File && timeoutSpecified)
            return Fail("--timeout-seconds is only valid with --provider sqlserver.", out options, out error);
        if (provider == EventBenchmarkProvider.File && maxEventsSpecified)
        {
            return Fail(
                "--max-events-per-job is only valid with --provider sqlserver.",
                out options,
                out error);
        }
        if ((acceptancePolicyPath is null) != (acceptancePolicySha256 is null))
        {
            return Fail(
                "--acceptance-policy and --acceptance-policy-sha256 must be provided together.",
                out options,
                out error);
        }
        if (acceptancePolicyPath is not null && provider != EventBenchmarkProvider.SqlServer)
        {
            return Fail(
                "Digest-pinned acceptance policies are only valid with --provider sqlserver.",
                out options,
                out error);
        }
        if (acceptancePolicyPath is not null && outputPath is null)
        {
            return Fail(
                "--output is required when an acceptance policy is evaluated.",
                out options,
                out error);
        }
        if (replaceOutput && outputPath is null)
            return Fail("--replace-output requires --output.", out options, out error);
        if (replaceOutput && acceptancePolicyPath is not null)
        {
            return Fail(
                "--replace-output is forbidden when an acceptance policy is evaluated.",
                out options,
                out error);
        }

        options = new EventBenchmarkOptions(
            provider,
            path,
            connectionStringEnvironmentVariable ?? DefaultConnectionStringEnvironmentVariable,
            outputPath,
            replaceOutput,
            acceptancePolicyPath,
            acceptancePolicySha256,
            json,
            false,
            trials,
            warmupTrials,
            pageSize,
            jobLimit,
            timeoutSeconds,
            maxEventsPerJob,
            maxTotalReplayEvents,
            maxTotalPageReads);
        error = string.Empty;
        return true;
    }

    private static bool TryReadValue(
        IReadOnlyList<string> args,
        ref int index,
        out string? value)
    {
        if (index + 1 >= args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            value = null;
            return false;
        }

        value = args[++index];
        return !string.IsNullOrWhiteSpace(value);
    }

    private static bool TryReadBoundedInt(
        IReadOnlyList<string> args,
        ref int index,
        int minimum,
        int maximum,
        out int value)
    {
        if (!TryReadValue(args, ref index, out var raw) ||
            !int.TryParse(raw, out value) ||
            value < minimum ||
            value > maximum)
        {
            value = default;
            return false;
        }

        return true;
    }

    private static bool TryReadBoundedLong(
        IReadOnlyList<string> args,
        ref int index,
        long minimum,
        long maximum,
        out long value)
    {
        if (!TryReadValue(args, ref index, out var raw) ||
            !long.TryParse(raw, out value) ||
            value < minimum ||
            value > maximum)
        {
            value = default;
            return false;
        }

        return true;
    }

    private static bool IsEnvironmentVariableName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !(char.IsAsciiLetter(value[0]) || value[0] == '_'))
            return false;

        return value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    private static bool Fail(string message, out EventBenchmarkOptions options, out string error)
    {
        options = default!;
        error = message;
        return false;
    }

    private static async Task WriteReportAtomicallyAsync(
        string outputPath,
        string reportJson,
        bool replaceExisting,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(outputPath);
        if (Directory.Exists(fullPath))
            throw new InvalidOperationException($"Benchmark output path is a directory: {fullPath}");
        if (!replaceExisting && File.Exists(fullPath))
        {
            throw new InvalidOperationException(
                $"Benchmark output already exists and will not be replaced: {fullPath}");
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
        var temporaryPath = fullPath + $".tmp-{Guid.NewGuid():N}";
        var normalizedJson = reportJson.ReplaceLineEndings("\n");
        try
        {
            await File.WriteAllBytesAsync(
                temporaryPath,
                new UTF8Encoding(false).GetBytes(normalizedJson),
                cancellationToken);
            File.Move(temporaryPath, fullPath, replaceExisting);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static async Task WriteHumanReportAsync(
        EventBenchmarkReport report,
        string? outputPath,
        TextWriter writer)
    {
        await writer.WriteLineAsync($"Event benchmark ({report.Provider}, read-only)");
        await writer.WriteLineAsync(
            $"Dataset           : {report.Dataset.TotalJobs} jobs, {report.Dataset.TotalEvents} events, {report.Dataset.EventPayloadBytes} payload bytes");
        await writer.WriteLineAsync(
            $"Startup projection: {Format(report.StartupProjection.DurationMilliseconds.Median)} ms median / {Format(report.StartupProjection.DurationMilliseconds.P95)} ms p95");
        await writer.WriteLineAsync(
            $"Replay             : {report.Replay.SampledJobs} jobs, {report.Replay.TotalEventsRead} events, {report.Replay.TotalPageReads} page reads");
        await writer.WriteLineAsync(
            $"Page read          : {Format(report.Replay.PageReadDurationMilliseconds.Median)} ms median / {Format(report.Replay.PageReadDurationMilliseconds.P95)} ms p95 / {Format(report.Replay.PageReadDurationMilliseconds.P99)} ms p99");
        await writer.WriteLineAsync(
            $"Throughput         : {report.Replay.EventsPerSecond:F1} events/s (client-observed)");
        await writer.WriteLineAsync(
            $"Integrity          : {(report.Integrity.IsClean ? "clean" : "FAILED")}");
        await writer.WriteLineAsync(
            $"Dataset stability  : {(report.Stability.IsStable ? "stable" : "CHANGED")}");
        await writer.WriteLineAsync(
            report.Acceptance.Evaluated
                ? $"Acceptance         : {(report.Acceptance.Passed == true ? "passed" : "FAILED")} ({report.Acceptance.PolicySha256})"
                : "Acceptance         : not evaluated (advisory report)");
        if (outputPath is not null)
            await writer.WriteLineAsync($"JSON report        : {Path.GetFullPath(outputPath)}");
    }

    private static string Format(double? value) => value?.ToString("F3") ?? "n/a";

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("Usage:");
        await writer.WriteLineAsync("  dotnet run --project tools/CodingAgent.EventBenchmarks -- --provider file [--path <jobs-dir>] [options]");
        await writer.WriteLineAsync("  dotnet run --project tools/CodingAgent.EventBenchmarks -- --provider sqlserver [--connection-string-env <name>] [options]");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Options:");
        await writer.WriteLineAsync("  --output <file>             Atomically write the versioned JSON report without replacing existing evidence.");
        await writer.WriteLineAsync("  --replace-output            Allow replacement only for advisory reports; forbidden with an acceptance policy.");
        await writer.WriteLineAsync("  --acceptance-policy <file>  Evaluate a strict SQL production policy (requires --output and digest).");
        await writer.WriteLineAsync("  --acceptance-policy-sha256 <hex> Reviewed lowercase SHA-256 of the exact policy bytes.");
        await writer.WriteLineAsync("  --json                      Also write the JSON report to stdout.");
        await writer.WriteLineAsync("  --trials <1-50>             Measured trials (default 5).");
        await writer.WriteLineAsync("  --warmup-trials <0-10>      Startup warmups (default 1).");
        await writer.WriteLineAsync("  --page-size <1-5000>        Event page size (default 250).");
        await writer.WriteLineAsync("  --job-limit <1-1000>        Largest trajectories sampled (default 25).");
        await writer.WriteLineAsync("  --timeout-seconds <1-600>   SQL command timeout (default 30).");
        await writer.WriteLineAsync("  --max-events-per-job <100-100000> SQL startup projection cap (default 5000).");
        await writer.WriteLineAsync("  --max-total-replay-events <1-100000000> Hard process budget across all trials (default 10000000).");
        await writer.WriteLineAsync("  --max-total-page-reads <100-10000000> Hard process budget across all trials (default 1000000).");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("SQL mode is read-only and never accepts a connection string on the command line.");
        await writer.WriteLineAsync("File-provider reports are advisory and cannot evaluate a production acceptance policy.");
        await writer.WriteLineAsync($"Default SQL environment variable: {DefaultConnectionStringEnvironmentVariable}");
        await writer.WriteLineAsync("Exit codes: 0 clean/pass, 2 usage or policy error, 3 integrity failure, 4 read/query/publication failure, 5 acceptance threshold failure.");
    }
}
