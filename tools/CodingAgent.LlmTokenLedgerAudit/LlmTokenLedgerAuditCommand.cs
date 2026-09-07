using System.Globalization;
using System.Text;

namespace CodingAgent.LlmTokenLedgerAudit;

public static class LlmTokenLedgerAuditCommand
{
    public const int PassedExitCode = 0;
    public const int UsageErrorExitCode = 2;
    public const int ReconciliationFailureExitCode = 3;
    public const int SourceFailureExitCode = 4;
    public const int DatasetLimitExitCode = 5;
    public const int EvidencePublicationFailureExitCode = 6;
    public const int IdentityPolicyFailureExitCode = 7;
    public const string DefaultConnectionStringEnvironmentVariable = "ConnectionStrings__CodingAgent";
    public const int DefaultTimeoutSeconds = 60;
    public const int DefaultMaximumRowsPerResultSet = 100_000;

    public static Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken) =>
        RunWithSourceAsync(
            args,
            output,
            error,
            new SqlServerLlmTokenLedgerSource(),
            cancellationToken);

    internal static async Task<int> RunWithSourceAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        ILlmTokenLedgerSource source,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(source);

        if (!TryParse(args, out var options, out var parseError))
        {
            await error.WriteLineAsync(parseError);
            await WriteUsageAsync(error);
            return UsageErrorExitCode;
        }
        if (options.ShowHelp)
        {
            await WriteUsageAsync(output);
            return PassedExitCode;
        }

        LlmTokenLedgerSourceSnapshot snapshot;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            snapshot = await source.ReadAsync(
                options.ConnectionStringEnvironmentVariable,
                options.TimeoutSeconds,
                options.MaximumRowsPerResultSet,
                timeout.Token);
        }
        catch (LlmTokenLedgerLimitExceededException exception)
        {
            await error.WriteLineAsync(
                $"LLM token ledger audit stopped because {exception.ResultSet} exceeded the configured row limit.");
            return DatasetLimitExitCode;
        }
        catch (LlmTokenLedgerSourceException exception)
        {
            await error.WriteLineAsync(
                $"LLM token ledger audit could not acquire a consistent read-only snapshot: {exception.FailureCode}.");
            return SourceFailureExitCode;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync(
                cancellationToken.IsCancellationRequested
                    ? "LLM token ledger audit was cancelled."
                    : "LLM token ledger audit exceeded its bounded timeout.");
            return SourceFailureExitCode;
        }

        var report = LlmTokenLedgerAuditScanner.Scan(snapshot, options.Mode);
        LlmTokenLedgerEvidencePublication? evidence = null;
        if (options.EvidencePath is not null)
        {
            try
            {
                evidence = await LlmTokenLedgerEvidenceWriter.WriteAsync(
                    options.EvidencePath,
                    report,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await error.WriteLineAsync("LLM token ledger evidence publication was cancelled.");
                return EvidencePublicationFailureExitCode;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                await error.WriteLineAsync(
                    "LLM token ledger evidence could not be published atomically to a new file.");
                return EvidencePublicationFailureExitCode;
            }
        }

        if (options.Json)
        {
            var bytes = LlmTokenLedgerCanonicalJson.SerializeReport(report, indented: true);
            await output.WriteLineAsync(Encoding.UTF8.GetString(bytes));
        }
        else
        {
            await WriteHumanReportAsync(report, evidence, output);
        }

        if (!report.IdentityPolicy.SelectOnly)
            return IdentityPolicyFailureExitCode;
        return report.Passed ? PassedExitCode : ReconciliationFailureExitCode;
    }

    private static bool TryParse(
        IReadOnlyList<string> args,
        out LlmTokenLedgerAuditOptions options,
        out string error)
    {
        LlmTokenLedgerAuditMode mode = default;
        var modeSpecified = false;
        var connectionStringEnvironmentVariable = DefaultConnectionStringEnvironmentVariable;
        var timeoutSeconds = DefaultTimeoutSeconds;
        var maximumRows = DefaultMaximumRowsPerResultSet;
        string? evidencePath = null;
        var json = false;
        var showHelp = false;

        for (var index = 0; index < args.Count; index++)
        {
            switch (args[index])
            {
                case "--mode":
                    if (!TryReadValue(args, ref index, out var modeValue) ||
                        !TryParseMode(modeValue, out mode))
                    {
                        return Fail("--mode must be online or quiescent.", out options, out error);
                    }
                    modeSpecified = true;
                    break;
                case "--connection-string-env":
                    if (!TryReadValue(args, ref index, out connectionStringEnvironmentVariable) ||
                        !IsEnvironmentVariableName(connectionStringEnvironmentVariable))
                    {
                        return Fail(
                            "--connection-string-env must be a portable environment variable name.",
                            out options,
                            out error);
                    }
                    break;
                case "--timeout-seconds":
                    if (!TryReadBoundedInt(args, ref index, 1, 600, out timeoutSeconds))
                    {
                        return Fail(
                            "--timeout-seconds must be an integer from 1 to 600.",
                            out options,
                            out error);
                    }
                    break;
                case "--max-rows":
                    if (!TryReadBoundedInt(args, ref index, 1, 1_000_000, out maximumRows))
                    {
                        return Fail(
                            "--max-rows must be an integer from 1 to 1000000.",
                            out options,
                            out error);
                    }
                    break;
                case "--evidence":
                    if (!TryReadValue(args, ref index, out evidencePath))
                        return Fail("--evidence requires a new JSON file path.", out options, out error);
                    break;
                case "--json":
                    json = true;
                    break;
                case "--help" or "-h":
                    showHelp = true;
                    break;
                default:
                    return Fail($"Unknown argument: {args[index]}", out options, out error);
            }
        }

        if (!showHelp && !modeSpecified)
            return Fail("--mode is required and must be online or quiescent.", out options, out error);

        options = new LlmTokenLedgerAuditOptions(
            mode,
            connectionStringEnvironmentVariable,
            timeoutSeconds,
            maximumRows,
            evidencePath,
            json,
            showHelp);
        error = string.Empty;
        return true;
    }

    private static bool TryParseMode(string value, out LlmTokenLedgerAuditMode mode)
    {
        if (string.Equals(value, "online", StringComparison.OrdinalIgnoreCase))
        {
            mode = LlmTokenLedgerAuditMode.Online;
            return true;
        }
        if (string.Equals(value, "quiescent", StringComparison.OrdinalIgnoreCase))
        {
            mode = LlmTokenLedgerAuditMode.Quiescent;
            return true;
        }

        mode = default;
        return false;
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
               int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
               value >= minimum &&
               value <= maximum;
    }

    private static bool IsEnvironmentVariableName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !(char.IsAsciiLetter(value[0]) || value[0] == '_'))
        {
            return false;
        }

        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character == '_');
    }

    private static bool Fail(
        string message,
        out LlmTokenLedgerAuditOptions options,
        out string error)
    {
        options = default!;
        error = message;
        return false;
    }

    private static async Task WriteHumanReportAsync(
        LlmTokenLedgerAuditReport report,
        LlmTokenLedgerEvidencePublication? evidence,
        TextWriter output)
    {
        await output.WriteLineAsync("Durable LLM token ledger audit completed.");
        await output.WriteLineAsync($"schema:                         {report.SchemaVersion}");
        await output.WriteLineAsync($"mode:                           {report.Mode}");
        await output.WriteLineAsync($"capturedAtUtc:                  {report.GeneratedAtUtc:O}");
        await output.WriteLineAsync($"datasetSha256:                  {report.DatasetSha256}");
        await output.WriteLineAsync($"identity.selectOnly:            {report.IdentityPolicy.SelectOnly}");
        await output.WriteLineAsync($"rows.runAttempts:               {report.Rows.RunAttempts}");
        await output.WriteLineAsync($"rows.operations:                {report.Rows.Operations}");
        await output.WriteLineAsync($"rows.dispatches:                {report.Rows.Dispatches}");
        await output.WriteLineAsync($"dispatches.held:                {report.Rows.HeldDispatches}");
        await output.WriteLineAsync($"dispatches.settled:             {report.Rows.SettledDispatches}");
        await output.WriteLineAsync($"dispatches.released:            {report.Rows.ReleasedDispatches}");
        await output.WriteLineAsync($"recoveries.rows:                {report.Rows.RecoveryEvidenceRows}");
        await output.WriteLineAsync($"exposure.expiredRunningHolds:   {report.Exposure.ExpiredRunningAttemptHeldDispatches}");
        await output.WriteLineAsync($"exposure.terminalAttemptHolds:  {report.Exposure.TerminalAttemptHeldDispatches}");
        await output.WriteLineAsync($"legacy.runAttempts:             {report.Exposure.LegacyRunAttempts}");
        await output.WriteLineAsync($"legacy.dispatches:              {report.Exposure.LegacyDispatches}");
        await output.WriteLineAsync($"issues.total:                   {report.Issues.Sum(value => value.Count)}");
        foreach (var issue in report.Issues)
            await output.WriteLineAsync($"issue.{issue.Code}: {issue.Count}");
        await output.WriteLineAsync($"passed:                         {report.Passed}");
        if (evidence is not null)
        {
            await output.WriteLineAsync("evidence.published:             True");
            await output.WriteLineAsync($"evidence.sha256:                {evidence.Sha256}");
            await output.WriteLineAsync($"evidence.bytes:                 {evidence.ByteLength}");
        }
        await output.WriteLineAsync(
            "The audit used a SQL SNAPSHOT transaction and did not request or emit prompts, responses, model IDs, routes, or endpoints.");
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("CodingAgent durable LLM token ledger reconciliation (read-only)");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Usage:");
        await writer.WriteLineAsync("  dotnet run --project tools/CodingAgent.LlmTokenLedgerAudit -- --mode online|quiescent");
        await writer.WriteLineAsync("    [--connection-string-env <name>] [--timeout-seconds <1-600>]");
        await writer.WriteLineAsync("    [--max-rows <1-1000000>] [--evidence <new-json-file>] [--json]");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("online reports unresolved holds as exposure; quiescent permits validated Released reservations but fails if any RunAttempt is Running or any reservation is Held.");
        await writer.WriteLineAsync("SNAPSHOT isolation must already be enabled. ApplicationIntent=ReadOnly is only a routing hint;");
        await writer.WriteLineAsync("the SQL principal must have SELECT-only effective permissions on the audited ledger.");
        await writer.WriteLineAsync("Evidence is bounded canonical JSON, is atomically published, and never overwrites an existing path.");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Exit codes: 0 passed, 2 usage, 3 reconciliation, 4 source/snapshot, 5 row limit,");
        await writer.WriteLineAsync("            6 evidence publication, 7 SQL identity is not SELECT-only.");
    }
}
