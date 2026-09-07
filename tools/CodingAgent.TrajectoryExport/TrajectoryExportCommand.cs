using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CodingAgent.TrajectoryExport;

public static partial class TrajectoryExportCommand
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

        try
        {
            ValidateOutputBoundary(options);
            if (File.Exists(options.OutputPath) && !options.Overwrite)
                throw new TrajectorySourceException(
                    "The output file already exists; use --overwrite only after reviewing the existing artifact.");

            await using var source = CreateSource(options);
            var report = await TrajectoryExporter.ExportAsync(
                source,
                options.JobId,
                options.PageSize,
                options.MaxEvents,
                cancellationToken);
            var reportBytes = JsonSerializer.SerializeToUtf8Bytes(report, OutputJsonOptions);
            await WriteReportAtomicallyAsync(
                options.OutputPath,
                reportBytes,
                options.Overwrite,
                cancellationToken);
            var sha256 = Convert.ToHexString(SHA256.HashData(reportBytes));

            if (options.Json)
            {
                await output.WriteLineAsync(Encoding.UTF8.GetString(reportBytes));
            }
            else
            {
                await output.WriteLineAsync($"Trajectory schema : {report.SchemaVersion}");
                await output.WriteLineAsync($"Provider          : {report.Provider} (read-only)");
                await output.WriteLineAsync($"Events exported   : {report.Events.Count}");
                await output.WriteLineAsync($"Integrity clean   : {report.Integrity.IsClean}");
                await output.WriteLineAsync($"Artifact SHA-256  : {sha256}");
            }

            return report.Integrity.IsClean ? SuccessExitCode : IntegrityFailureExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Trajectory export was cancelled.");
            return ReadWriteFailureExitCode;
        }
        catch (TrajectorySourceException exception)
        {
            await error.WriteLineAsync($"Trajectory export failed: {exception.Message}");
            return ReadWriteFailureExitCode;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            JsonException or ArgumentException or OverflowException)
        {
            await error.WriteLineAsync("Trajectory export failed during a local read, serialization, or atomic write.");
            return ReadWriteFailureExitCode;
        }
    }

    private static ITrajectoryExportSource CreateSource(TrajectoryExportOptions options)
    {
        if (options.Provider == TrajectoryExportProvider.File)
            return new FileTrajectoryExportSource(options.Path!);

        var connectionString = Environment.GetEnvironmentVariable(options.ConnectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new TrajectorySourceException(
                $"Environment variable {options.ConnectionStringEnvironmentVariable} is missing or empty.");
        }

        return new SqlServerTrajectoryExportSource(connectionString);
    }

    private static bool TryParse(
        IReadOnlyList<string> args,
        out TrajectoryExportOptions options,
        out string error)
    {
        TrajectoryExportProvider? provider = null;
        string? path = null;
        var connectionStringEnvironmentVariable = DefaultConnectionStringEnvironmentVariable;
        Guid? jobId = null;
        string? outputPath = null;
        var pageSize = 250;
        var maxEvents = 100_000;
        var overwrite = false;
        var json = false;
        var showHelp = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (argument is "--help" or "-h")
            {
                showHelp = true;
                continue;
            }

            if (!argument.StartsWith("--", StringComparison.Ordinal))
                return Fail("Unexpected positional argument.", out options, out error);
            if (!seen.Add(argument))
                return Fail($"Option {argument} may be specified only once.", out options, out error);

            switch (argument)
            {
                case "--provider":
                    if (!TryReadValue(args, ref index, out var providerValue) ||
                        !Enum.TryParse<TrajectoryExportProvider>(providerValue, true, out var parsedProvider))
                    {
                        return Fail("--provider must be file or sqlserver.", out options, out error);
                    }
                    provider = parsedProvider;
                    break;
                case "--path":
                    if (!TryReadValue(args, ref index, out path))
                        return Fail("--path requires a job-store directory.", out options, out error);
                    break;
                case "--connection-string-env":
                    if (!TryReadValue(args, ref index, out connectionStringEnvironmentVariable) ||
                        !EnvironmentVariableNamePattern().IsMatch(connectionStringEnvironmentVariable))
                    {
                        return Fail(
                            "--connection-string-env must be a valid environment variable name.",
                            out options,
                            out error);
                    }
                    break;
                case "--connection-string":
                    return Fail(
                        "Direct connection strings are forbidden; use --connection-string-env.",
                        out options,
                        out error);
                case "--job-id":
                    if (!TryReadValue(args, ref index, out var jobIdValue) ||
                        !Guid.TryParse(jobIdValue, out var parsedJobId) ||
                        parsedJobId == Guid.Empty)
                    {
                        return Fail("--job-id requires a non-empty GUID.", out options, out error);
                    }
                    jobId = parsedJobId;
                    break;
                case "--output":
                    if (!TryReadValue(args, ref index, out outputPath))
                        return Fail("--output requires a JSON artifact path.", out options, out error);
                    break;
                case "--page-size":
                    if (!TryReadBoundedInt(args, ref index, 1, 1_000, out pageSize))
                        return Fail("--page-size must be between 1 and 1000.", out options, out error);
                    break;
                case "--max-events":
                    if (!TryReadBoundedInt(args, ref index, 1, 1_000_000, out maxEvents))
                        return Fail("--max-events must be between 1 and 1000000.", out options, out error);
                    break;
                case "--overwrite":
                    overwrite = true;
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    return Fail($"Unknown option {argument}.", out options, out error);
            }
        }

        if (showHelp)
        {
            options = new TrajectoryExportOptions(
                TrajectoryExportProvider.File,
                null,
                connectionStringEnvironmentVariable,
                Guid.Empty,
                string.Empty,
                pageSize,
                maxEvents,
                overwrite,
                json,
                true);
            error = string.Empty;
            return true;
        }

        if (provider is null)
            return Fail("--provider is required and must be file or sqlserver.", out options, out error);
        if (jobId is null)
            return Fail("--job-id is required.", out options, out error);
        if (string.IsNullOrWhiteSpace(outputPath))
            return Fail("--output is required.", out options, out error);
        if (!string.Equals(Path.GetExtension(outputPath), ".json", StringComparison.OrdinalIgnoreCase))
            return Fail("--output must use a .json extension.", out options, out error);
        if (provider == TrajectoryExportProvider.File)
        {
            if (string.IsNullOrWhiteSpace(path))
                return Fail("File provider requires --path.", out options, out error);
            if (seen.Contains("--connection-string-env"))
            {
                return Fail(
                    "--connection-string-env is valid only for the sqlserver provider.",
                    out options,
                    out error);
            }
        }
        else if (seen.Contains("--path"))
        {
            return Fail("--path is valid only for the file provider.", out options, out error);
        }

        if (!TryGetFullPath(outputPath, out var normalizedOutputPath))
            return Fail("--output is not a valid filesystem path.", out options, out error);

        options = new TrajectoryExportOptions(
            provider.Value,
            path,
            connectionStringEnvironmentVariable,
            jobId.Value,
            normalizedOutputPath,
            pageSize,
            maxEvents,
            overwrite,
            json);
        error = string.Empty;
        return true;
    }

    private static void ValidateOutputBoundary(TrajectoryExportOptions options)
    {
        if (options.Provider != TrajectoryExportProvider.File)
            return;

        var sourcePath = Path.GetFullPath(options.Path!);
        var outputPath = Path.GetFullPath(options.OutputPath);
        var relative = Path.GetRelativePath(sourcePath, outputPath);
        if (!relative.StartsWith("..", StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative))
        {
            throw new TrajectorySourceException(
                "The output artifact must not be written inside the file job-store directory.");
        }
    }

    private static async Task WriteReportAtomicallyAsync(
        string outputPath,
        byte[] reportBytes,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("Output path must have a parent directory.", nameof(outputPath));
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

    private static bool TryReadBoundedInt(
        IReadOnlyList<string> args,
        ref int index,
        int minimum,
        int maximum,
        out int value)
    {
        value = 0;
        return TryReadValue(args, ref index, out var raw) &&
            int.TryParse(raw, out value) &&
            value >= minimum &&
            value <= maximum;
    }

    private static bool Fail(
        string message,
        out TrajectoryExportOptions options,
        out string error)
    {
        options = new TrajectoryExportOptions(
            TrajectoryExportProvider.File,
            null,
            DefaultConnectionStringEnvironmentVariable,
            Guid.Empty,
            string.Empty,
            250,
            100_000,
            false,
            false);
        error = message;
        return false;
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("CodingAgent sanitized trajectory export");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Required:");
        await writer.WriteLineAsync("  --provider file|sqlserver");
        await writer.WriteLineAsync("  --job-id <guid>");
        await writer.WriteLineAsync("  --output <artifact.json>");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("File mode:");
        await writer.WriteLineAsync("  --path <job-store-directory>");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("SQL mode (read-only):");
        await writer.WriteLineAsync($"  --connection-string-env <name>  default: {DefaultConnectionStringEnvironmentVariable}");
        await writer.WriteLineAsync("  Direct connection strings are rejected; the SQL identity must be SELECT-only.");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Optional:");
        await writer.WriteLineAsync("  --page-size <1-1000>        default: 250");
        await writer.WriteLineAsync("  --max-events <1-1000000>   default: 100000; truncation fails integrity");
        await writer.WriteLineAsync("  --overwrite                 replace an existing reviewed artifact");
        await writer.WriteLineAsync("  --json                      also write sanitized JSON to stdout");
        await writer.WriteLineAsync("  --help");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("The v1 artifact never contains JobId, RunId, ConversationId, task/prompt/message text,");
        await writer.WriteLineAsync("paths/sourceIdentity, plans/patches/source, command lines/output, failure text, or commit hashes.");
        await writer.WriteLineAsync("Only terminal, stable, complete trajectories pass integrity.");
        await writer.WriteLineAsync("Exit codes: 0 clean export; 2 usage error; 3 incomplete/integrity failure; 4 read/write failure.");
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentVariableNamePattern();
}
