using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CodingAgent.EventRetention;

public static partial class EventRetentionCommand
{
    public const int SuccessExitCode = 0;
    public const int UsageErrorExitCode = 2;
    public const int IntegrityFailureExitCode = 3;
    public const int ReadWriteFailureExitCode = 4;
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

        byte[]? membershipBindingKey = null;
        try
        {
            if (options.MembershipBindingKeyEnvironmentVariable is { } bindingEnvironment)
                membershipBindingKey = EventRetentionMembership.LoadKeyFromEnvironment(bindingEnvironment);
            await using var source = CreateSource(options);
            var report = await EventRetentionPlanner.RunAsync(
                source,
                options,
                membershipBindingKey,
                cancellationToken);
            var reportBytes = JsonSerializer.SerializeToUtf8Bytes(report, OutputJsonOptions);
            await WriteReportAtomicallyAsync(
                options.OutputPath,
                reportBytes,
                options.Overwrite,
                cancellationToken);
            var artifactHash = Convert.ToHexString(SHA256.HashData(reportBytes));

            if (options.Json)
                await output.WriteLineAsync(System.Text.Encoding.UTF8.GetString(reportBytes));
            else
                await WriteHumanReportAsync(report, artifactHash, output);

            return report.Integrity.IsClean ? SuccessExitCode : IntegrityFailureExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Event retention planning was cancelled.");
            return ReadWriteFailureExitCode;
        }
        catch (Exception exception) when (exception is EventRetentionSourceException or IOException or
            UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            await error.WriteLineAsync($"Event retention planning failed: {exception.Message}");
            return ReadWriteFailureExitCode;
        }
        finally
        {
            if (membershipBindingKey is not null)
                CryptographicOperations.ZeroMemory(membershipBindingKey);
        }
    }

    private static IEventRetentionSource CreateSource(EventRetentionOptions options)
    {
        if (options.Provider == EventRetentionProvider.File)
            return new FileEventRetentionSource(options.Path!);

        var connectionString = Environment.GetEnvironmentVariable(options.ConnectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new EventRetentionSourceException(
                $"Environment variable {options.ConnectionStringEnvironmentVariable} is missing or empty.");
        }
        return new SqlServerEventRetentionSource(connectionString, options.TimeoutSeconds);
    }

    private static bool TryParse(
        IReadOnlyList<string> args,
        out EventRetentionOptions options,
        out string error)
    {
        var provider = EventRetentionProvider.File;
        var providerSpecified = false;
        string? path = null;
        var connectionStringEnvironmentVariable = DefaultConnectionStringEnvironmentVariable;
        var connectionEnvironmentSpecified = false;
        string? outputPath = null;
        var cutoffUtc = default(DateTimeOffset);
        var cutoffSpecified = false;
        var minimumTerminalAgeHours = 168;
        var sampleJobs = 25;
        var pageSize = 250;
        var maxEventsPerSample = 100_000;
        var timeoutSeconds = 30;
        string? membershipBindingKeyEnvironmentVariable = null;
        var overwrite = false;
        var json = false;
        var showHelp = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (argument.StartsWith("--connection-string=", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(argument, "--connection-string", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    "Direct SQL connection strings are rejected; use --connection-string-env.",
                    out options,
                    out error);
            }
            if (argument.StartsWith("--binding-key=", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(argument, "--binding-key", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    "Direct membership binding keys are rejected; use --binding-key-env.",
                    out options,
                    out error);
            }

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
                        return Fail("--path requires a value.", out options, out error);
                    break;
                case "--connection-string-env":
                    if (!TryReadValue(args, ref index, out connectionStringEnvironmentVariable) ||
                        !EnvironmentVariableNamePattern().IsMatch(connectionStringEnvironmentVariable))
                    {
                        return Fail("--connection-string-env must be a valid environment variable name.", out options, out error);
                    }
                    connectionEnvironmentSpecified = true;
                    break;
                case "--output":
                    if (!TryReadValue(args, ref index, out outputPath))
                        return Fail("--output requires a value.", out options, out error);
                    break;
                case "--binding-key-env":
                    if (!TryReadValue(args, ref index, out membershipBindingKeyEnvironmentVariable) ||
                        !EnvironmentVariableNamePattern().IsMatch(membershipBindingKeyEnvironmentVariable))
                    {
                        return Fail("--binding-key-env must be a valid environment variable name.", out options, out error);
                    }
                    break;
                case "--cutoff-utc":
                    if (!TryReadValue(args, ref index, out var cutoffValue) ||
                        !DateTimeOffset.TryParse(
                            cutoffValue,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal,
                            out cutoffUtc))
                    {
                        return Fail("--cutoff-utc must be an ISO-8601 timestamp.", out options, out error);
                    }
                    cutoffUtc = cutoffUtc.ToUniversalTime();
                    cutoffSpecified = true;
                    break;
                case "--minimum-terminal-age-hours":
                    if (!TryReadBoundedInt(args, ref index, 24, 87_600, out minimumTerminalAgeHours))
                    {
                        return Fail(
                            "--minimum-terminal-age-hours must be between 24 and 87600.",
                            out options,
                            out error);
                    }
                    break;
                case "--sample-jobs":
                    if (!TryReadBoundedInt(args, ref index, 1, 1_000, out sampleJobs))
                        return Fail("--sample-jobs must be between 1 and 1000.", out options, out error);
                    break;
                case "--page-size":
                    if (!TryReadBoundedInt(args, ref index, 1, 1_000, out pageSize))
                        return Fail("--page-size must be between 1 and 1000.", out options, out error);
                    break;
                case "--max-events-per-sample":
                    if (!TryReadBoundedInt(args, ref index, 1, 1_000_000, out maxEventsPerSample))
                    {
                        return Fail(
                            "--max-events-per-sample must be between 1 and 1000000.",
                            out options,
                            out error);
                    }
                    break;
                case "--timeout-seconds":
                    if (!TryReadBoundedInt(args, ref index, 1, 600, out timeoutSeconds))
                        return Fail("--timeout-seconds must be between 1 and 600.", out options, out error);
                    break;
                case "--overwrite":
                    overwrite = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "--help":
                case "-h":
                    showHelp = true;
                    break;
                default:
                    return Fail("An unknown argument was supplied.", out options, out error);
            }
        }

        if (showHelp)
        {
            options = new EventRetentionOptions(
                provider,
                path,
                connectionStringEnvironmentVariable,
                outputPath ?? string.Empty,
                cutoffUtc,
                minimumTerminalAgeHours,
                sampleJobs,
                pageSize,
                maxEventsPerSample,
                timeoutSeconds,
                overwrite,
                json,
                membershipBindingKeyEnvironmentVariable,
                ShowHelp: true);
            error = string.Empty;
            return true;
        }
        if (!providerSpecified)
            return Fail("--provider is required and must be file or sqlserver.", out options, out error);
        if (!cutoffSpecified)
            return Fail("--cutoff-utc is required.", out options, out error);
        if (string.IsNullOrWhiteSpace(outputPath))
            return Fail("--output is required.", out options, out error);
        if (!string.Equals(Path.GetExtension(outputPath), ".json", StringComparison.OrdinalIgnoreCase))
            return Fail("--output must use a .json extension.", out options, out error);
        if (!TryGetFullPath(outputPath, out var fullOutputPath))
            return Fail("--output is not a valid path.", out options, out error);
        if (File.Exists(fullOutputPath) && !overwrite)
            return Fail("The output artifact already exists; use --overwrite to replace it.", out options, out error);
        if (cutoffUtc > DateTimeOffset.UtcNow.AddHours(-minimumTerminalAgeHours))
        {
            return Fail(
                "--cutoff-utc violates the configured minimum terminal age.",
                out options,
                out error);
        }

        if (provider == EventRetentionProvider.File)
        {
            if (string.IsNullOrWhiteSpace(path) || !TryGetFullPath(path, out var fullPath))
                return Fail("File mode requires a valid --path.", out options, out error);
            if (connectionEnvironmentSpecified)
                return Fail("--connection-string-env is only valid for sqlserver mode.", out options, out error);
            if (IsPathWithin(fullOutputPath, fullPath))
                return Fail("The output artifact must be outside the File Job Store directory.", out options, out error);
            path = fullPath;
        }
        else if (path is not null)
        {
            return Fail("--path is only valid for file mode.", out options, out error);
        }

        options = new EventRetentionOptions(
            provider,
            path,
            connectionStringEnvironmentVariable,
            fullOutputPath,
            cutoffUtc,
            minimumTerminalAgeHours,
            sampleJobs,
            pageSize,
            maxEventsPerSample,
            timeoutSeconds,
            overwrite,
            json,
            membershipBindingKeyEnvironmentVariable);
        error = string.Empty;
        return true;
    }

    private static async Task WriteHumanReportAsync(
        EventRetentionReport report,
        string artifactHash,
        TextWriter output)
    {
        await output.WriteLineAsync($"Retention schema   : {report.SchemaVersion}");
        await output.WriteLineAsync($"Provider           : {report.Provider} (read-only)");
        await output.WriteLineAsync($"Eligible jobs      : {report.Candidates.EligibleJobs}");
        await output.WriteLineAsync($"Eligible events    : {report.Candidates.EligibleEvents}");
        await output.WriteLineAsync($"Sampled jobs       : {report.Validation.SampledJobs}");
        await output.WriteLineAsync($"Integrity clean    : {report.Integrity.IsClean}");
        await output.WriteLineAsync($"Membership binding : {(report.MembershipBinding is null ? "none (v1 aggregate-only)" : $"{report.MembershipBinding.Scheme}, keyId {report.MembershipBinding.KeyId}")}");
        await output.WriteLineAsync($"Artifact SHA-256   : {artifactHash}");
    }

    private static async Task WriteReportAtomicallyAsync(
        string outputPath,
        ReadOnlyMemory<byte> reportBytes,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new IOException("The output path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.WriteThrough
                }))
            {
                await stream.WriteAsync(reportBytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    temporaryPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.Move(temporaryPath, fullPath, overwrite);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static bool IsPathWithin(string candidatePath, string directoryPath)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        var candidate = Path.GetFullPath(candidatePath);
        if (string.Equals(candidate, directory, PathComparison)) return true;
        return candidate.StartsWith(directory + Path.DirectorySeparatorChar, PathComparison);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool TryGetFullPath(string path, out string fullPath)
    {
        try
        {
            fullPath = Path.GetFullPath(path);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or
            NotSupportedException or UnauthorizedAccessException)
        {
            fullPath = string.Empty;
            return false;
        }
    }

    private static bool TryReadValue(IReadOnlyList<string> args, ref int index, out string value)
    {
        if (index + 1 >= args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            value = string.Empty;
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
        value = 0;
        return TryReadValue(args, ref index, out var raw) &&
               int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
               value >= minimum &&
               value <= maximum;
    }

    private static bool Fail(string message, out EventRetentionOptions options, out string error)
    {
        options = new EventRetentionOptions(
            EventRetentionProvider.File,
            null,
            DefaultConnectionStringEnvironmentVariable,
            string.Empty,
            default,
            168,
            25,
            250,
            100_000,
            30,
            false,
            false);
        error = message;
        return false;
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("CodingAgent read-only Event retention planner");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Required:");
        await writer.WriteLineAsync("  --provider file|sqlserver");
        await writer.WriteLineAsync("  --cutoff-utc <ISO-8601 timestamp>");
        await writer.WriteLineAsync("  --output <retention-plan.json>");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("File mode:");
        await writer.WriteLineAsync("  --path <job-store-directory>   output must be outside this directory");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("SQL mode (read-only):");
        await writer.WriteLineAsync($"  --connection-string-env <name> default: {DefaultConnectionStringEnvironmentVariable}");
        await writer.WriteLineAsync("  Direct connection strings are rejected; the SQL identity must be SELECT-only.");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Optional:");
        await writer.WriteLineAsync("  --minimum-terminal-age-hours <24-87600> default: 168");
        await writer.WriteLineAsync("  --sample-jobs <1-1000>                  default: 25");
        await writer.WriteLineAsync("  --page-size <1-1000>                    default: 250");
        await writer.WriteLineAsync("  --max-events-per-sample <1-1000000>     default: 100000");
        await writer.WriteLineAsync("  --timeout-seconds <1-600>                default: 30");
        await writer.WriteLineAsync("  --binding-key-env <name>                 emit a keyed candidate-set v2 commitment");
        await writer.WriteLineAsync("  --overwrite                              replace an existing reviewed plan");
        await writer.WriteLineAsync("  --json                                   also write the aggregate JSON to stdout");
        await writer.WriteLineAsync("  --help");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Without --binding-key-env, the v1 plan contains aggregate counts and integrity evidence only.");
        await writer.WriteLineAsync("With --binding-key-env, v2 adds a privacy-preserving candidate-set HMAC and keyId; the key must decode to 32 bytes.");
        await writer.WriteLineAsync("Neither schema contains JobId, Task/Prompt/Message, paths/sourceIdentity, Event payloads, source code, commands, or secrets.");
        await writer.WriteLineAsync("Direct binding keys are rejected; keep the environment value under KMS/HSM-backed secret custody.");
        await writer.WriteLineAsync("No archive/delete/update action exists in this tool. Empty or unstable samples fail closed.");
        await writer.WriteLineAsync("Exit codes: 0 clean plan; 2 usage error; 3 integrity/insufficient sample; 4 read/write failure.");
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentVariableNamePattern();
}
