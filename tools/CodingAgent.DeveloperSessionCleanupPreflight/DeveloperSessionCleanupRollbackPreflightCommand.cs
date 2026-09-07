using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodingAgent.DeveloperSessionCleanupPreflight;

public static class DeveloperSessionCleanupRollbackPreflightCommand
{
    public const int CleanExitCode = 0;
    public const int UsageErrorExitCode = 2;
    public const int BlockedExitCode = 3;
    public const int ScanIncompleteExitCode = 4;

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
        Func<DeveloperSessionCleanupRollbackPreflightOptions, TimeProvider, CancellationToken,
            Task<DeveloperSessionCleanupRollbackPreflightReport>>? scanner = null,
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
            return CleanExitCode;
        }

        timeProvider ??= TimeProvider.System;
        scanner ??= static (parsedOptions, clock, token) =>
            DeveloperSessionCleanupRollbackPreflightScanner.ScanAsync(
                parsedOptions,
                clock,
                token);

        DeveloperSessionCleanupRollbackPreflightReport report;
        try
        {
            report = await scanner(options, timeProvider, cancellationToken) ??
                CreateIncompleteReport(
                    timeProvider.GetUtcNow(),
                    DeveloperSessionCleanupRollbackScanFailureCode.UnexpectedFailure);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync(
                "Developer-session cleanup rollback preflight was cancelled before a complete decision was produced.");
            return ScanIncompleteExitCode;
        }
        catch (DeveloperSessionCleanupRollbackScanException exception)
        {
            report = CreateIncompleteReport(timeProvider.GetUtcNow(), exception.FailureCode);
        }
        catch (Exception)
        {
            report = CreateIncompleteReport(
                timeProvider.GetUtcNow(),
                DeveloperSessionCleanupRollbackScanFailureCode.UnexpectedFailure);
        }

        if (options.Json)
            await output.WriteLineAsync(JsonSerializer.Serialize(report, OutputJsonOptions));
        else
            await WriteHumanReportAsync(report, output);

        if (!report.ScanCompleted || !report.StableSnapshot)
            return ScanIncompleteExitCode;
        return report.Issues.Count == 0 ? CleanExitCode : BlockedExitCode;
    }

    private static DeveloperSessionCleanupRollbackPreflightReport CreateIncompleteReport(
        DateTimeOffset generatedAtUtc,
        DeveloperSessionCleanupRollbackScanFailureCode failureCode) =>
        new(
            DeveloperSessionCleanupRollbackPreflightReportProtocol.CurrentSchemaVersion,
            generatedAtUtc,
            false,
            failureCode.ToString(),
            false,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            []);

    private static async Task WriteHumanReportAsync(
        DeveloperSessionCleanupRollbackPreflightReport report,
        TextWriter output)
    {
        var status = !report.ScanCompleted || !report.StableSnapshot
            ? "INCOMPLETE"
            : report.Issues.Count == 0 ? "CLEAN" : "BLOCKED";
        await output.WriteLineAsync($"Developer-session cleanup rollback preflight: {status}");
        await output.WriteLineAsync($"Report schema: {report.SchemaVersion}");
        await output.WriteLineAsync($"Entries scanned: {report.EntriesScanned}");
        await output.WriteLineAsync($"Stable two-pass snapshot: {report.StableSnapshot}");

        if (!report.ScanCompleted || !report.StableSnapshot)
        {
            await output.WriteLineAsync(
                $"Failure category: {report.ScanFailureCode ?? "Unknown"}");
            await output.WriteLineAsync(
                "This incomplete scan is not rollback authorization. Fix the read path or stop concurrent mutation, then rerun from the beginning.");
            return;
        }

        await output.WriteLineAsync($"Active session entries: {report.ActiveSessionEntries}");
        await output.WriteLineAsync($"Quarantine entries: {report.QuarantineEntries}");
        await output.WriteLineAsync($"Pending custody records: {report.PendingCustodyRecords}");
        await output.WriteLineAsync($"Processing custody records: {report.ProcessingCustodyRecords}");
        await output.WriteLineAsync($"Settling custody records: {report.SettlingCustodyRecords}");
        await output.WriteLineAsync(
            $"Prepared settlement artifacts: {report.PreparedSettlementArtifacts}");
        await output.WriteLineAsync($"Exhausted custody records: {report.ExhaustedCustodyRecords}");
        await output.WriteLineAsync($"Cursor artifacts: {report.CursorArtifacts}");
        await output.WriteLineAsync($"Invalid cursor artifacts: {report.InvalidCursorArtifacts}");
        await output.WriteLineAsync(
            $"Unknown administrative artifacts: {report.UnknownAdministrativeArtifacts}");

        if (report.Issues.Count == 0)
        {
            await output.WriteLineAsync(
                "No active workspace, quarantine, custody, or unsafe administrative blocker was detected in the stable snapshot.");
            await output.WriteLineAsync(
                "This result authorizes only the cleanup-state portion of rollback; all other production rollback gates still apply.");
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
        out DeveloperSessionCleanupRollbackPreflightOptions options,
        out string error)
    {
        string? workspaceRoot = null;
        var maximumEntries = DeveloperSessionCleanupRollbackPreflightLimits.DefaultMaximumEntries;
        var stabilityDelayMilliseconds =
            DeveloperSessionCleanupRollbackPreflightLimits.DefaultStabilityDelayMilliseconds;
        var json = false;
        var showHelp = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (argument)
            {
                case "--workspace-root":
                    if (!seen.Add(argument))
                        return Fail("An option was provided more than once.", out options, out error);
                    if (!TryReadValue(args, ref index, out workspaceRoot) ||
                        !Path.IsPathFullyQualified(workspaceRoot))
                    {
                        return Fail(
                            "--workspace-root must be an absolute path.",
                            out options,
                            out error);
                    }
                    try
                    {
                        workspaceRoot = Path.TrimEndingDirectorySeparator(
                            Path.GetFullPath(workspaceRoot));
                    }
                    catch (Exception exception) when (
                        exception is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        return Fail(
                            "--workspace-root must be an absolute path.",
                            out options,
                            out error);
                    }
                    break;
                case "--max-entries":
                    if (!seen.Add(argument))
                        return Fail("An option was provided more than once.", out options, out error);
                    if (!TryReadValue(args, ref index, out var maximumEntriesValue) ||
                        !int.TryParse(maximumEntriesValue, out maximumEntries) ||
                        maximumEntries is < 1 or > DeveloperSessionCleanupRollbackPreflightLimits.MaximumAllowedEntries)
                    {
                        return Fail(
                            $"--max-entries must be an integer from 1 to {DeveloperSessionCleanupRollbackPreflightLimits.MaximumAllowedEntries}.",
                            out options,
                            out error);
                    }
                    break;
                case "--stability-delay-ms":
                    if (!seen.Add(argument))
                        return Fail("An option was provided more than once.", out options, out error);
                    if (!TryReadValue(args, ref index, out var stabilityDelayValue) ||
                        !int.TryParse(stabilityDelayValue, out stabilityDelayMilliseconds) ||
                        stabilityDelayMilliseconds is < 0 or > DeveloperSessionCleanupRollbackPreflightLimits.MaximumStabilityDelayMilliseconds)
                    {
                        return Fail(
                            $"--stability-delay-ms must be an integer from 0 to {DeveloperSessionCleanupRollbackPreflightLimits.MaximumStabilityDelayMilliseconds}.",
                            out options,
                            out error);
                    }
                    break;
                case "--json":
                    if (!seen.Add(argument))
                        return Fail("An option was provided more than once.", out options, out error);
                    json = true;
                    break;
                case "--help" or "-h":
                    if (!seen.Add("--help"))
                        return Fail("An option was provided more than once.", out options, out error);
                    showHelp = true;
                    break;
                default:
                    return Fail("An unknown argument was provided.", out options, out error);
            }
        }

        if (!showHelp && workspaceRoot is null)
        {
            return Fail(
                "--workspace-root is required.",
                out options,
                out error);
        }

        options = new DeveloperSessionCleanupRollbackPreflightOptions(
            workspaceRoot ?? Path.GetPathRoot(Environment.CurrentDirectory) ?? Environment.CurrentDirectory,
            maximumEntries,
            TimeSpan.FromMilliseconds(stabilityDelayMilliseconds),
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

    private static bool Fail(
        string message,
        out DeveloperSessionCleanupRollbackPreflightOptions options,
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
            "  dotnet CodingAgent.DeveloperSessionCleanupPreflight.dll --workspace-root <absolute-path> [--max-entries <1-1000000>] [--stability-delay-ms <0-60000>] [--json]");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync(
            "The tool performs two bounded, read-only top-level scans and never creates a missing directory or emits workspace paths, session identities, custody names, or exception details.");
        await writer.WriteLineAsync(
            "Run only after submission freeze and complete old-Worker drain, preferably from the exact production image with the workspace PVC mounted read-only.");
        await writer.WriteLineAsync(
            "Exit codes: 0 stable and clean, 2 usage error, 3 known rollback blocker, 4 incomplete or unstable scan.");
    }
}
