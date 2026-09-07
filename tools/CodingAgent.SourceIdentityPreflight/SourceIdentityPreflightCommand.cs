using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.SourceIdentityPreflight;

public static class SourceIdentityPreflightCommand
{
    public const int CompatibleExitCode = 0;
    public const int UsageErrorExitCode = 2;
    public const int IncompatibleExitCode = 3;
    public const int ReadFailureExitCode = 4;

    private static readonly JsonSerializerOptions InputJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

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
            return CompatibleExitCode;
        }

        IReadOnlyList<AgentRunJob> jobs;
        var readIssues = new List<PreflightIssue>();
        try
        {
            jobs = options.Provider switch
            {
                PreflightProvider.File => await LoadFilesAsync(options, readIssues, cancellationToken),
                PreflightProvider.SqlServer => await LoadSqlServerAsync(options, readIssues, cancellationToken),
                _ => throw new InvalidOperationException($"Unsupported provider {options.Provider}.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Source identity preflight was cancelled.");
            return ReadFailureExitCode;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqlException or InvalidOperationException or ArgumentException)
        {
            await error.WriteLineAsync($"Could not read persisted jobs for source identity preflight: {exception.Message}");
            return ReadFailureExitCode;
        }

        AddDuplicateJobIssues(jobs, readIssues);
        var compatibilityIssues = ExplicitSourceIdentityPreflight.Inspect(jobs)
            .Select(issue => new PreflightIssue(
                issue.JobId,
                issue.Status.ToString(),
                issue.Code.ToString(),
                issue.Message,
                issue.Remediation));
        var issues = readIssues.Concat(compatibilityIssues)
            .OrderBy(issue => issue.JobId)
            .ThenBy(issue => issue.Code, StringComparer.Ordinal)
            .ToArray();
        var nonTerminalJobs = jobs.Count(job => !job.IsTerminal);
        var blockedJobIds = issues.Where(issue => issue.JobId.HasValue).Select(issue => issue.JobId!.Value).ToHashSet();
        var report = new SourceIdentityPreflightReport(
            DateTimeOffset.UtcNow,
            options.Provider.ToString(),
            jobs.Count,
            nonTerminalJobs,
            jobs.Count(job => !job.IsTerminal && !blockedJobIds.Contains(job.JobId)),
            issues);

        if (options.Json)
            await output.WriteLineAsync(JsonSerializer.Serialize(report, OutputJsonOptions));
        else
            await WriteHumanReportAsync(report, output);

        return issues.Length == 0 ? CompatibleExitCode : IncompatibleExitCode;
    }

    private static async Task<IReadOnlyList<AgentRunJob>> LoadFilesAsync(
        PreflightOptions options,
        List<PreflightIssue> issues,
        CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(options.Path ?? Path.Combine("src", "CodingAgent.Api", "App_Data", "jobs"));
        if (!Directory.Exists(path))
            throw new InvalidOperationException($"Job directory does not exist: {path}");

        var jobs = new List<AgentRunJob>();
        foreach (var file in Directory.EnumerateFiles(path, "*.json", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var snapshot = JsonSerializer.Deserialize<PersistedJobSnapshot>(
                    await File.ReadAllTextAsync(file, cancellationToken),
                    InputJsonOptions);
                if (snapshot?.Job is null)
                    throw new JsonException("Snapshot has no job payload.");
                if (snapshot.Job.JobId == Guid.Empty)
                    throw new JsonException("Snapshot job id is empty.");
                if (!Enum.IsDefined(snapshot.Job.Status))
                    throw new JsonException($"Snapshot has invalid job status {(int)snapshot.Job.Status}.");
                jobs.Add(snapshot.Job);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                issues.Add(new PreflightIssue(
                    null,
                    null,
                    "InvalidPersistedSnapshot",
                    $"Persisted job file {Path.GetFileName(file)} could not be inspected: {exception.Message}",
                    "Quarantine or restore the snapshot from a trusted backup before changing source-lock mode."));
            }
        }

        return jobs;
    }

    private static async Task<IReadOnlyList<AgentRunJob>> LoadSqlServerAsync(
        PreflightOptions options,
        List<PreflightIssue> issues,
        CancellationToken cancellationToken)
    {
        var variableName = options.ConnectionStringEnvironmentVariable ?? "CODING_AGENT_SQL_PREFLIGHT_CONNECTION";
        var configured = Environment.GetEnvironmentVariable(variableName);
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException($"Environment variable {variableName} is not configured.");

        var connectionBuilder = new SqlConnectionStringBuilder(configured)
        {
            ApplicationName = "CodingAgent.SourceIdentityPreflight",
            ApplicationIntent = ApplicationIntent.ReadOnly,
            ConnectRetryCount = 0,
            Pooling = false
        };
        var jobs = new List<AgentRunJob>();
        await using var connection = new SqlConnection(connectionBuilder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = options.TimeoutSeconds;
        command.CommandText = """
            SELECT JobId, Status, Payload
            FROM agent.AgentJobs WITH (READCOMMITTEDLOCK)
            ORDER BY CreatedAt, JobId;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var jobId = reader.GetGuid(0);
            var statusValue = reader.GetByte(1);
            try
            {
                var status = (AgentJobStatus)statusValue;
                if (!Enum.IsDefined(status))
                    throw new JsonException($"SQL status value {statusValue} is invalid.");
                var job = JsonSerializer.Deserialize<AgentRunJob>(reader.GetString(2), InputJsonOptions)
                    ?? throw new JsonException("Payload deserialized to null.");
                if (job.JobId != jobId)
                    throw new JsonException("Payload job id does not match the SQL primary key.");
                if (job.Status != status)
                    throw new JsonException("Payload status does not match the SQL status column.");
                jobs.Add(job);
            }
            catch (JsonException exception)
            {
                issues.Add(new PreflightIssue(
                    jobId,
                    statusValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "InvalidSqlJobPayload",
                    $"SQL job {jobId} could not be inspected safely: {exception.Message}",
                    "Freeze the job and restore or reconcile the row from trusted audit evidence; do not patch Payload ad hoc."));
            }
        }

        return jobs;
    }

    private static void AddDuplicateJobIssues(IReadOnlyList<AgentRunJob> jobs, List<PreflightIssue> issues)
    {
        foreach (var duplicate in jobs.GroupBy(job => job.JobId).Where(group => group.Count() > 1))
        {
            issues.Add(new PreflightIssue(
                duplicate.Key,
                null,
                "DuplicateJobId",
                $"Job id {duplicate.Key} appears in multiple persisted snapshots.",
                "Quarantine duplicate snapshots and retain the authoritative record before startup."));
        }
    }

    private static async Task WriteHumanReportAsync(SourceIdentityPreflightReport report, TextWriter output)
    {
        await output.WriteLineAsync($"Explicit source identity preflight ({report.Provider})");
        await output.WriteLineAsync($"Jobs: {report.TotalJobs} total, {report.NonTerminalJobs} non-terminal, {report.CompatibleNonTerminalJobs} compatible non-terminal");
        if (report.Issues.Count == 0)
        {
            await output.WriteLineAsync("READY: no persisted-job blockers were found for Explicit source-lock mode.");
            return;
        }

        await output.WriteLineAsync($"BLOCKED: {report.Issues.Count} issue(s) require operator action.");
        foreach (var issue in report.Issues)
        {
            var job = issue.JobId?.ToString() ?? "unknown-job";
            await output.WriteLineAsync($"- [{issue.Code}] {job}: {issue.Message}");
            await output.WriteLineAsync($"  Remediation: {issue.Remediation}");
        }
    }

    private static bool TryParse(
        IReadOnlyList<string> args,
        out PreflightOptions options,
        out string error)
    {
        var provider = PreflightProvider.File;
        var providerSpecified = false;
        string? path = null;
        string? connectionStringEnvironmentVariable = null;
        var json = false;
        var showHelp = false;
        var timeoutSeconds = 30;
        var timeoutSpecified = false;
        var seenArguments = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (!seenArguments.Add(argument))
                return Fail($"Argument may only be specified once: {argument}", out options, out error);

            switch (argument)
            {
                case "--provider":
                    if (!TryReadValue(args, ref index, out var providerValue))
                        return Fail("--provider requires file or sqlserver.", out options, out error);
                    if (string.Equals(providerValue, "file", StringComparison.OrdinalIgnoreCase))
                        provider = PreflightProvider.File;
                    else if (string.Equals(providerValue, "sqlserver", StringComparison.OrdinalIgnoreCase))
                        provider = PreflightProvider.SqlServer;
                    else
                        return Fail("--provider must be file or sqlserver.", out options, out error);
                    providerSpecified = true;
                    break;
                case "--path":
                    if (!TryReadValue(args, ref index, out path))
                        return Fail("--path requires a directory.", out options, out error);
                    break;
                case "--connection-string-env":
                    if (!TryReadValue(args, ref index, out connectionStringEnvironmentVariable))
                        return Fail("--connection-string-env requires an environment variable name.", out options, out error);
                    if (!IsEnvironmentVariableName(connectionStringEnvironmentVariable))
                        return Fail("--connection-string-env must be a portable environment variable name.", out options, out error);
                    break;
                case "--timeout-seconds":
                    if (!TryReadValue(args, ref index, out var timeoutValue) ||
                        !int.TryParse(timeoutValue, out timeoutSeconds) || timeoutSeconds is < 1 or > 600)
                    {
                        return Fail("--timeout-seconds must be an integer from 1 to 600.", out options, out error);
                    }
                    timeoutSpecified = true;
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
            options = new PreflightOptions(provider, path, connectionStringEnvironmentVariable, json, showHelp, timeoutSeconds);
            error = string.Empty;
            return true;
        }

        if (!providerSpecified)
            return Fail("--provider is required and must be file or sqlserver.", out options, out error);
        if (provider == PreflightProvider.SqlServer && path is not null)
            return Fail("--path is only valid with --provider file.", out options, out error);
        if (provider == PreflightProvider.File && connectionStringEnvironmentVariable is not null)
            return Fail("--connection-string-env is only valid with --provider sqlserver.", out options, out error);
        if (provider == PreflightProvider.File && timeoutSpecified)
            return Fail("--timeout-seconds is only valid with --provider sqlserver.", out options, out error);

        options = new PreflightOptions(
            provider,
            path,
            connectionStringEnvironmentVariable,
            json,
            showHelp,
            timeoutSeconds);
        error = string.Empty;
        return true;
    }

    private static bool TryReadValue(IReadOnlyList<string> args, ref int index, out string? value)
    {
        if (index + 1 >= args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            value = null;
            return false;
        }

        value = args[++index];
        return !string.IsNullOrWhiteSpace(value);
    }

    private static bool IsEnvironmentVariableName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !(char.IsAsciiLetter(value[0]) || value[0] == '_'))
            return false;

        return value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    private static bool Fail(string message, out PreflightOptions options, out string error)
    {
        options = default!;
        error = message;
        return false;
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("Usage:");
        await writer.WriteLineAsync("  dotnet run --project tools/CodingAgent.SourceIdentityPreflight -- --provider file [--path <jobs-dir>] [--json]");
        await writer.WriteLineAsync("  dotnet run --project tools/CodingAgent.SourceIdentityPreflight -- --provider sqlserver [--connection-string-env <name>] [--timeout-seconds <1-600>] [--json]");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("SQL mode is read-only and never accepts a connection string on the command line.");
        await writer.WriteLineAsync("Exit codes: 0 compatible, 2 usage error, 3 blockers found, 4 read/query failure.");
    }

    private sealed record PersistedJobSnapshot(AgentRunJob? Job);
}

public enum PreflightProvider
{
    File,
    SqlServer
}

public sealed record PreflightOptions(
    PreflightProvider Provider,
    string? Path,
    string? ConnectionStringEnvironmentVariable,
    bool Json,
    bool ShowHelp,
    int TimeoutSeconds);

public sealed record PreflightIssue(
    Guid? JobId,
    string? Status,
    string Code,
    string Message,
    string Remediation);

public sealed record SourceIdentityPreflightReport(
    DateTimeOffset GeneratedAtUtc,
    string Provider,
    int TotalJobs,
    int NonTerminalJobs,
    int CompatibleNonTerminalJobs,
    IReadOnlyList<PreflightIssue> Issues);
