using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodingAgent.EventRetention;

namespace CodingAgent.EventArchive;

public static partial class EventArchiveCommand
{
    public const int SuccessExitCode = 0;
    public const int UsageErrorExitCode = 2;
    public const int IntegrityFailureExitCode = 3;
    public const int ReadWriteFailureExitCode = 4;
    public const string DefaultConnectionStringEnvironmentVariable = "ConnectionStrings__CodingAgent";
    public const string DefaultKeyEnvironmentVariable = "CODING_AGENT_EVENT_ARCHIVE_KEY";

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

        byte[]? masterKey = null;
        byte[]? membershipBindingKey = null;
        byte[]? evidenceKey = null;
        byte[]? custodyKey = null;
        try
        {
            if (options.Operation == EventArchiveOperation.VerifyEvidence)
            {
                if (options.EvidenceKeyEnvironmentVariable is { } evidenceEnvironment)
                {
                    evidenceKey = EventArchiveVerificationEvidenceWriter.LoadAuthenticationKey(
                        evidenceEnvironment);
                }
                var evidenceCheck = await EventArchiveVerificationEvidenceVerifier.VerifyAsync(
                    options,
                    evidenceKey,
                    cancellationToken);
                await WriteVerificationEvidenceCheckReportAsync(evidenceCheck, options.Json, output);
                return evidenceCheck.Integrity.IsClean ? SuccessExitCode : IntegrityFailureExitCode;
            }
            if (options.Operation is EventArchiveOperation.RecordCustody or EventArchiveOperation.VerifyCustody)
            {
                evidenceKey = EventArchiveVerificationEvidenceWriter.LoadAuthenticationKey(
                    options.EvidenceKeyEnvironmentVariable!);
                custodyKey = EventArchiveVerificationEvidenceWriter.LoadAuthenticationKey(
                    options.CustodyKeyEnvironmentVariable!);
                if (options.Operation == EventArchiveOperation.RecordCustody)
                {
                    var receipt = await EventArchiveCustodyReceiptManager.RecordAsync(
                        options,
                        evidenceKey,
                        custodyKey,
                        cancellationToken);
                    await WriteCustodyReceiptAsync(receipt, options.Json, output);
                    return SuccessExitCode;
                }

                var custodyCheck = await EventArchiveCustodyReceiptManager.VerifyAsync(
                    options,
                    evidenceKey,
                    custodyKey,
                    cancellationToken);
                await WriteCustodyReceiptCheckAsync(custodyCheck, options.Json, output);
                return custodyCheck.Integrity.IsClean ? SuccessExitCode : IntegrityFailureExitCode;
            }

            masterKey = EventArchiveCrypto.LoadMasterKey(options.KeyEnvironmentVariable);
            if (options.Operation == EventArchiveOperation.Verify)
            {
                var verificationResult = await EventArchiveVerifier.VerifyDetailedAsync(
                    options,
                    masterKey,
                    cancellationToken);
                EventArchiveVerificationEvidence? evidence = null;
                if (verificationResult.Report.Integrity.IsClean && options.EvidencePath is not null)
                {
                    if (options.EvidenceKeyEnvironmentVariable is { } evidenceEnvironment)
                    {
                        evidenceKey = EventArchiveVerificationEvidenceWriter.LoadAuthenticationKey(
                            evidenceEnvironment);
                    }
                    evidence = await EventArchiveVerificationEvidenceWriter.WriteAsync(
                        options,
                        verificationResult,
                        masterKey,
                        evidenceKey,
                        cancellationToken);
                }
                await WriteVerificationReportAsync(
                    verificationResult.Report,
                    options.Json,
                    evidence,
                    output);
                return verificationResult.Report.Integrity.IsClean ? SuccessExitCode : IntegrityFailureExitCode;
            }

            if (options.MembershipBindingKeyEnvironmentVariable is { } bindingEnvironment)
                membershipBindingKey = EventRetentionMembership.LoadKeyFromEnvironment(bindingEnvironment);
            await using var source = CreateSource(options);
            var result = await EventArchiveCreator.CreateAsync(
                source,
                options,
                masterKey,
                membershipBindingKey,
                cancellationToken);
            var verification = await EventArchiveVerifier.VerifyAsync(
                options with { Operation = EventArchiveOperation.Verify },
                masterKey,
                cancellationToken);
            await WriteCreateReportAsync(result, verification, options.Json, output);
            return verification.Integrity.IsClean ? SuccessExitCode : IntegrityFailureExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Event archive operation was cancelled.");
            return ReadWriteFailureExitCode;
        }
        catch (Exception exception) when (exception is EventArchiveIntegrityException or
            EventArchiveAuthenticationException)
        {
            await error.WriteLineAsync($"Event archive integrity check failed: {exception.Message}");
            return IntegrityFailureExitCode;
        }
        catch (Exception exception) when (exception is EventArchiveReadWriteException or
            IOException or UnauthorizedAccessException or JsonException or CryptographicException or
            InvalidOperationException or ArgumentException)
        {
            await error.WriteLineAsync($"Event archive operation failed: {exception.Message}");
            return ReadWriteFailureExitCode;
        }
        finally
        {
            if (masterKey is not null) CryptographicOperations.ZeroMemory(masterKey);
            if (membershipBindingKey is not null) CryptographicOperations.ZeroMemory(membershipBindingKey);
            if (evidenceKey is not null) CryptographicOperations.ZeroMemory(evidenceKey);
            if (custodyKey is not null) CryptographicOperations.ZeroMemory(custodyKey);
        }
    }

    private static IEventArchiveSource CreateSource(EventArchiveOptions options)
    {
        if (options.Provider == EventArchiveProvider.File)
            return new FileEventArchiveSource(options.SourcePath!, options.MaxSnapshotBytes);
        var connectionString = Environment.GetEnvironmentVariable(options.ConnectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new EventArchiveReadWriteException(
                $"Environment variable {options.ConnectionStringEnvironmentVariable} is missing or empty.");
        }
        return new SqlServerEventArchiveSource(connectionString, options.TimeoutSeconds);
    }

    private static bool TryParse(
        IReadOnlyList<string> args,
        out EventArchiveOptions options,
        out string error)
    {
        if (args.Count == 0)
            return Fail("An operation is required: create, verify, verify-evidence, record-custody, or verify-custody.", out options, out error);
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            options = Defaults(EventArchiveOperation.Verify) with { ShowHelp = true };
            error = string.Empty;
            return true;
        }

        EventArchiveOperation operation;
        if (string.Equals(args[0], "create", StringComparison.OrdinalIgnoreCase))
            operation = EventArchiveOperation.Create;
        else if (string.Equals(args[0], "verify", StringComparison.OrdinalIgnoreCase))
            operation = EventArchiveOperation.Verify;
        else if (string.Equals(args[0], "verify-evidence", StringComparison.OrdinalIgnoreCase))
            operation = EventArchiveOperation.VerifyEvidence;
        else if (string.Equals(args[0], "record-custody", StringComparison.OrdinalIgnoreCase))
            operation = EventArchiveOperation.RecordCustody;
        else if (string.Equals(args[0], "verify-custody", StringComparison.OrdinalIgnoreCase))
            operation = EventArchiveOperation.VerifyCustody;
        else
        {
            return Fail(
                "The operation must be create, verify, verify-evidence, record-custody, or verify-custody.",
                out options,
                out error);
        }

        var provider = EventArchiveProvider.File;
        var providerSpecified = false;
        string? sourcePath = null;
        var connectionEnvironment = DefaultConnectionStringEnvironmentVariable;
        var connectionEnvironmentSpecified = false;
        string? planPath = null;
        string? archivePath = null;
        var keyEnvironment = DefaultKeyEnvironmentVariable;
        var archiveKeyEnvironmentSpecified = false;
        string? membershipBindingKeyEnvironmentVariable = null;
        string? evidencePath = null;
        string? evidenceKeyEnvironmentVariable = null;
        string? verifierPolicyPath = null;
        string? verifierPolicySha256 = null;
        string? storageObservationPath = null;
        string? storageObservationSha256 = null;
        string? custodyReceiptPath = null;
        string? custodyKeyEnvironmentVariable = null;
        DateTimeOffset? minimumRetentionUntilUtc = null;
        var maximumObservationAgeMinutes = 60;
        var maximumObservationAgeMinutesSpecified = false;
        DateTimeOffset? fromUtc = null;
        DateTimeOffset? cutoffUtc = null;
        var maxPlanAgeHours = 24;
        var maxPlanAgeHoursSpecified = false;
        var maxJobs = 1000;
        var pageSize = 250;
        var pageSizeSpecified = false;
        var maxEventsPerJob = 1_000_000;
        var maxEventsPerJobSpecified = false;
        var maxSnapshotBytes = 64 * 1024 * 1024;
        var timeoutSeconds = 30;
        var timeoutSecondsSpecified = false;
        var json = false;

        for (var index = 1; index < args.Count; index++)
        {
            var argument = args[index];
            if (argument.StartsWith("--connection-string=", StringComparison.OrdinalIgnoreCase))
                return Fail("Direct SQL connection strings are rejected; use --connection-string-env.", out options, out error);
            if (argument.StartsWith("--key=", StringComparison.OrdinalIgnoreCase))
                return Fail("Direct archive keys are rejected; use --key-env.", out options, out error);
            if (argument.StartsWith("--binding-key=", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(argument, "--binding-key", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    "Direct membership binding keys are rejected; use --binding-key-env.",
                    out options,
                    out error);
            }
            if (argument.StartsWith("--evidence-key=", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(argument, "--evidence-key", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    "Direct verification evidence keys are rejected; use --evidence-key-env.",
                    out options,
                    out error);
            }
            if (argument.StartsWith("--custody-key=", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(argument, "--custody-key", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    "Direct custody receipt keys are rejected; use --custody-key-env.",
                    out options,
                    out error);
            }
            switch (argument)
            {
                case "--provider":
                    if (!TryReadValue(args, ref index, out var providerValue) ||
                        !Enum.TryParse(providerValue, ignoreCase: true, out provider))
                    {
                        return Fail("--provider must be file or sqlserver.", out options, out error);
                    }
                    providerSpecified = true;
                    break;
                case "--path":
                    if (!TryReadValue(args, ref index, out sourcePath))
                        return Fail("--path requires a File Job Store directory.", out options, out error);
                    break;
                case "--connection-string-env":
                    if (!TryReadValue(args, ref index, out connectionEnvironment) ||
                        !EnvironmentVariableNamePattern().IsMatch(connectionEnvironment))
                    {
                        return Fail("--connection-string-env requires a valid environment variable name.", out options, out error);
                    }
                    connectionEnvironmentSpecified = true;
                    break;
                case "--connection-string":
                    return Fail("Direct SQL connection strings are rejected; use --connection-string-env.", out options, out error);
                case "--plan":
                    if (!TryReadValue(args, ref index, out planPath))
                        return Fail("--plan requires a reviewed retention plan path.", out options, out error);
                    break;
                case "--archive":
                    if (!TryReadValue(args, ref index, out archivePath))
                        return Fail("--archive requires an archive directory path.", out options, out error);
                    break;
                case "--key-env":
                    if (!TryReadValue(args, ref index, out keyEnvironment) ||
                        !EnvironmentVariableNamePattern().IsMatch(keyEnvironment))
                    {
                        return Fail("--key-env requires a valid environment variable name.", out options, out error);
                    }
                    archiveKeyEnvironmentSpecified = true;
                    break;
                case "--key":
                    return Fail("Direct archive keys are rejected; use --key-env.", out options, out error);
                case "--binding-key-env":
                    if (!TryReadValue(args, ref index, out membershipBindingKeyEnvironmentVariable) ||
                        !EnvironmentVariableNamePattern().IsMatch(membershipBindingKeyEnvironmentVariable))
                    {
                        return Fail("--binding-key-env requires a valid environment variable name.", out options, out error);
                    }
                    break;
                case "--evidence":
                    if (!TryReadValue(args, ref index, out evidencePath))
                        return Fail("--evidence requires a new detached JSON file path.", out options, out error);
                    break;
                case "--evidence-key-env":
                    if (!TryReadValue(args, ref index, out evidenceKeyEnvironmentVariable) ||
                        !EnvironmentVariableNamePattern().IsMatch(evidenceKeyEnvironmentVariable))
                    {
                        return Fail("--evidence-key-env requires a valid environment variable name.", out options, out error);
                    }
                    break;
                case "--verifier-policy":
                    if (!TryReadValue(args, ref index, out verifierPolicyPath))
                        return Fail("--verifier-policy requires a reviewed policy JSON path.", out options, out error);
                    break;
                case "--verifier-policy-sha256":
                    if (!TryReadValue(args, ref index, out verifierPolicySha256) ||
                        !UpperSha256Pattern().IsMatch(verifierPolicySha256))
                    {
                        return Fail("--verifier-policy-sha256 requires exactly 64 uppercase hexadecimal characters.", out options, out error);
                    }
                    break;
                case "--storage-observation":
                    if (!TryReadValue(args, ref index, out storageObservationPath))
                        return Fail("--storage-observation requires a detached storage observation JSON path.", out options, out error);
                    break;
                case "--storage-observation-sha256":
                    if (!TryReadValue(args, ref index, out storageObservationSha256) ||
                        !UpperSha256Pattern().IsMatch(storageObservationSha256))
                    {
                        return Fail("--storage-observation-sha256 requires exactly 64 uppercase hexadecimal characters.", out options, out error);
                    }
                    break;
                case "--custody-receipt":
                    if (!TryReadValue(args, ref index, out custodyReceiptPath))
                        return Fail("--custody-receipt requires a detached custody receipt JSON path.", out options, out error);
                    break;
                case "--custody-key-env":
                    if (!TryReadValue(args, ref index, out custodyKeyEnvironmentVariable) ||
                        !EnvironmentVariableNamePattern().IsMatch(custodyKeyEnvironmentVariable))
                    {
                        return Fail("--custody-key-env requires a valid environment variable name.", out options, out error);
                    }
                    break;
                case "--custody-key":
                    return Fail("Direct custody receipt keys are rejected; use --custody-key-env.", out options, out error);
                case "--minimum-retention-until-utc":
                    if (!TryReadTimestamp(args, ref index, out var parsedMinimumRetention))
                    {
                        return Fail(
                            "--minimum-retention-until-utc requires an ISO-8601 timestamp with an explicit UTC offset.",
                            out options,
                            out error);
                    }
                    minimumRetentionUntilUtc = parsedMinimumRetention;
                    break;
                case "--max-observation-age-minutes":
                    if (!TryReadBoundedInt(args, ref index, 1, 1440, out maximumObservationAgeMinutes))
                        return Fail("--max-observation-age-minutes must be between 1 and 1440.", out options, out error);
                    maximumObservationAgeMinutesSpecified = true;
                    break;
                case "--from-utc":
                    if (!TryReadTimestamp(args, ref index, out var parsedFrom))
                        return Fail("--from-utc requires an ISO-8601 timestamp with an explicit UTC offset.", out options, out error);
                    fromUtc = parsedFrom;
                    break;
                case "--cutoff-utc":
                    if (!TryReadTimestamp(args, ref index, out var parsedCutoff))
                        return Fail("--cutoff-utc requires an ISO-8601 timestamp with an explicit UTC offset.", out options, out error);
                    cutoffUtc = parsedCutoff;
                    break;
                case "--max-plan-age-hours":
                    if (!TryReadBoundedInt(args, ref index, 1, 168, out maxPlanAgeHours))
                        return Fail("--max-plan-age-hours must be between 1 and 168.", out options, out error);
                    maxPlanAgeHoursSpecified = true;
                    break;
                case "--max-jobs":
                    if (!TryReadBoundedInt(args, ref index, 1, 100_000, out maxJobs))
                        return Fail("--max-jobs must be between 1 and 100000.", out options, out error);
                    break;
                case "--page-size":
                    if (!TryReadBoundedInt(args, ref index, 1, 1000, out pageSize))
                        return Fail("--page-size must be between 1 and 1000.", out options, out error);
                    pageSizeSpecified = true;
                    break;
                case "--max-events-per-job":
                    if (!TryReadBoundedInt(args, ref index, 1, 10_000_000, out maxEventsPerJob))
                        return Fail("--max-events-per-job must be between 1 and 10000000.", out options, out error);
                    maxEventsPerJobSpecified = true;
                    break;
                case "--max-snapshot-bytes":
                    if (!TryReadBoundedInt(args, ref index, 1_048_576, 536_870_912, out maxSnapshotBytes))
                        return Fail("--max-snapshot-bytes must be between 1048576 and 536870912.", out options, out error);
                    break;
                case "--timeout-seconds":
                    if (!TryReadBoundedInt(args, ref index, 1, 600, out timeoutSeconds))
                        return Fail("--timeout-seconds must be between 1 and 600.", out options, out error);
                    timeoutSecondsSpecified = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "--help":
                case "-h":
                    options = Defaults(operation) with { ShowHelp = true };
                    error = string.Empty;
                    return true;
                default:
                    return Fail($"Unknown argument: {argument}", out options, out error);
            }
        }

        if (string.IsNullOrWhiteSpace(archivePath))
            return Fail("--archive is required.", out options, out error);
        archivePath = EventArchivePathSafety.NormalizePath(archivePath);
        if (evidencePath is not null)
            evidencePath = EventArchivePathSafety.NormalizePath(evidencePath);
        if (verifierPolicyPath is not null)
            verifierPolicyPath = EventArchivePathSafety.NormalizePath(verifierPolicyPath);
        if (storageObservationPath is not null)
            storageObservationPath = EventArchivePathSafety.NormalizePath(storageObservationPath);
        if (custodyReceiptPath is not null)
            custodyReceiptPath = EventArchivePathSafety.NormalizePath(custodyReceiptPath);
        if ((verifierPolicyPath is null) != (verifierPolicySha256 is null))
        {
            return Fail(
                "--verifier-policy and --verifier-policy-sha256 must be supplied together.",
                out options,
                out error);
        }
        if ((storageObservationPath is null) != (storageObservationSha256 is null))
        {
            return Fail(
                "--storage-observation and --storage-observation-sha256 must be supplied together.",
                out options,
                out error);
        }
        if (evidenceKeyEnvironmentVariable is not null && evidencePath is null)
            return Fail("--evidence-key-env requires --evidence.", out options, out error);
        if (operation == EventArchiveOperation.Verify && evidenceKeyEnvironmentVariable is not null &&
            string.Equals(evidenceKeyEnvironmentVariable, keyEnvironment, StringComparison.Ordinal))
        {
            return Fail(
                "The verification evidence key environment must be distinct from the archive key environment.",
                out options,
                out error);
        }
        var hasCustodyOptions = storageObservationPath is not null ||
                                storageObservationSha256 is not null ||
                                custodyReceiptPath is not null ||
                                custodyKeyEnvironmentVariable is not null ||
                                minimumRetentionUntilUtc.HasValue ||
                                maximumObservationAgeMinutesSpecified;
        if (operation == EventArchiveOperation.Create)
        {
            if (evidencePath is not null || evidenceKeyEnvironmentVariable is not null ||
                verifierPolicyPath is not null || hasCustodyOptions)
            {
                return Fail(
                    "create does not accept detached verification evidence, verifier policy, or custody options.",
                    out options,
                    out error);
            }
            if (!providerSpecified)
                return Fail("create requires --provider file|sqlserver.", out options, out error);
            if (string.IsNullOrWhiteSpace(planPath))
                return Fail("create requires --plan.", out options, out error);
            if (!cutoffUtc.HasValue)
                return Fail("create requires --cutoff-utc.", out options, out error);
            if (fromUtc.HasValue && fromUtc.Value >= cutoffUtc.Value)
                return Fail("--from-utc must be earlier than --cutoff-utc.", out options, out error);
            planPath = EventArchivePathSafety.NormalizePath(planPath);
            if (provider == EventArchiveProvider.File)
            {
                if (string.IsNullOrWhiteSpace(sourcePath))
                    return Fail("File create mode requires --path.", out options, out error);
                sourcePath = EventArchivePathSafety.NormalizePath(sourcePath);
                try
                {
                    EventArchivePathSafety.EnsureDistinctTrees(sourcePath, archivePath, planPath);
                }
                catch (EventArchiveIntegrityException exception)
                {
                    return Fail(exception.Message, out options, out error);
                }
            }
            else if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                return Fail("SQL create mode does not accept --path.", out options, out error);
            }
        }
        else if (operation == EventArchiveOperation.Verify)
        {
            if (providerSpecified || connectionEnvironmentSpecified || sourcePath is not null ||
                planPath is not null || membershipBindingKeyEnvironmentVariable is not null ||
                fromUtc.HasValue || cutoffUtc.HasValue || maxPlanAgeHoursSpecified ||
                timeoutSecondsSpecified || verifierPolicyPath is not null || hasCustodyOptions)
            {
                return Fail(
                    "verify accepts only archive, archive key, detached evidence output, verifier bounds, json, and help options; verifier policy options are accepted only by verify-evidence.",
                    out options,
                    out error);
            }
        }
        else if (operation == EventArchiveOperation.VerifyEvidence)
        {
            if (evidencePath is null)
                return Fail("verify-evidence requires --evidence.", out options, out error);
            if (archiveKeyEnvironmentSpecified || providerSpecified || connectionEnvironmentSpecified ||
                sourcePath is not null || planPath is not null ||
                membershipBindingKeyEnvironmentVariable is not null || fromUtc.HasValue ||
                cutoffUtc.HasValue || maxPlanAgeHoursSpecified || pageSizeSpecified ||
                maxEventsPerJobSpecified || timeoutSecondsSpecified || hasCustodyOptions)
            {
                return Fail(
                    "verify-evidence accepts only archive, detached evidence authentication, verifier policy, verifier bounds, json, and help options; it never accepts the archive key, source options, or custody options.",
                    out options,
                    out error);
            }
        }
        else
        {
            if (evidencePath is null || evidenceKeyEnvironmentVariable is null)
            {
                return Fail(
                    "record-custody and verify-custody require --evidence and --evidence-key-env.",
                    out options,
                    out error);
            }
            if (storageObservationPath is null || storageObservationSha256 is null)
            {
                return Fail(
                    "record-custody and verify-custody require a digest-pinned --storage-observation.",
                    out options,
                    out error);
            }
            if (custodyReceiptPath is null || custodyKeyEnvironmentVariable is null)
            {
                return Fail(
                    "record-custody and verify-custody require --custody-receipt and --custody-key-env.",
                    out options,
                    out error);
            }
            if (!minimumRetentionUntilUtc.HasValue)
            {
                return Fail(
                    "record-custody and verify-custody require --minimum-retention-until-utc.",
                    out options,
                    out error);
            }
            if (string.Equals(
                    evidenceKeyEnvironmentVariable,
                    custodyKeyEnvironmentVariable,
                    StringComparison.Ordinal))
            {
                return Fail(
                    "The custody receipt key environment must be distinct from the evidence key environment.",
                    out options,
                    out error);
            }
            if (archiveKeyEnvironmentSpecified || providerSpecified || connectionEnvironmentSpecified ||
                sourcePath is not null || planPath is not null ||
                membershipBindingKeyEnvironmentVariable is not null || fromUtc.HasValue ||
                cutoffUtc.HasValue || maxPlanAgeHoursSpecified || pageSizeSpecified ||
                maxEventsPerJobSpecified || timeoutSecondsSpecified)
            {
                return Fail(
                    "custody operations accept only archive, authenticated evidence, optional verifier policy, digest-pinned storage observation, receipt authentication, retention bounds, verifier bounds, json, and help options; they never accept the archive key or source options.",
                    out options,
                    out error);
            }
        }
        options = new EventArchiveOptions(
            operation,
            provider,
            sourcePath,
            connectionEnvironment,
            planPath,
            archivePath,
            keyEnvironment,
            fromUtc,
            cutoffUtc,
            maxPlanAgeHours,
            maxJobs,
            pageSize,
            maxEventsPerJob,
            maxSnapshotBytes,
            timeoutSeconds,
            json,
            membershipBindingKeyEnvironmentVariable,
            ShowHelp: false,
            evidencePath,
            evidenceKeyEnvironmentVariable,
            verifierPolicyPath,
            verifierPolicySha256,
            storageObservationPath,
            storageObservationSha256,
            custodyReceiptPath,
            custodyKeyEnvironmentVariable,
            minimumRetentionUntilUtc,
            maximumObservationAgeMinutes);
        error = string.Empty;
        return true;
    }

    private static EventArchiveOptions Defaults(EventArchiveOperation operation) =>
        new(
            operation,
            EventArchiveProvider.File,
            null,
            DefaultConnectionStringEnvironmentVariable,
            null,
            string.Empty,
            DefaultKeyEnvironmentVariable,
            null,
            null,
            24,
            1000,
            250,
            1_000_000,
            64 * 1024 * 1024,
            30,
            false);

    private static async Task WriteCreateReportAsync(
        EventArchiveCreateResult result,
        EventArchiveVerificationReport verification,
        bool json,
        TextWriter output)
    {
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(
                new
                {
                    schemaVersion = result.Manifest.SchemaVersion,
                    result.Manifest.ArchiveId,
                    result.Manifest.CreatedAtUtc,
                    result.Manifest.Provider,
                    result.Manifest.SourceMutationEnabled,
                    result.Manifest.RestoreMutationEnabled,
                    result.Manifest.Content,
                    result.ManifestSha256,
                    planEligibleJobs = result.PlanEligibleJobs,
                    planEligibleEvents = result.PlanEligibleEvents,
                    verification = verification.Integrity
                },
                EventArchiveJson.CreatePersistenceOptions(indented: true)));
            return;
        }
        await output.WriteLineAsync("Encrypted Event archive created and verified.");
        await output.WriteLineAsync($"schema:                    {result.Manifest.SchemaVersion}");
        await output.WriteLineAsync($"archiveId:                 {result.Manifest.ArchiveId:D}");
        await output.WriteLineAsync($"provider:                  {result.Manifest.Provider}");
        await output.WriteLineAsync($"jobs/events:               {result.Manifest.Content.Jobs} / {result.Manifest.Content.Events}");
        await output.WriteLineAsync($"sourceMutationEnabled:     {result.Manifest.SourceMutationEnabled}");
        await output.WriteLineAsync($"restoreMutationEnabled:    {result.Manifest.RestoreMutationEnabled}");
        await output.WriteLineAsync($"manifest SHA-256:          {result.ManifestSha256}");
        await output.WriteLineAsync($"verification.isClean:      {verification.Integrity.IsClean}");
        await output.WriteLineAsync("No source rows/files were deleted or updated; no restore was written.");
    }

    private static async Task WriteVerificationReportAsync(
        EventArchiveVerificationReport report,
        bool json,
        EventArchiveVerificationEvidence? evidence,
        TextWriter output)
    {
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(
                report,
                EventArchiveJson.CreatePersistenceOptions(indented: true)));
            return;
        }
        await output.WriteLineAsync("Event archive verification completed.");
        await output.WriteLineAsync($"schema:                    {report.SchemaVersion}");
        await output.WriteLineAsync($"archiveId:                 {report.ArchiveId:D}");
        await output.WriteLineAsync($"jobs/events:               {report.Jobs} / {report.Events}");
        await output.WriteLineAsync($"readOnly:                  {report.ReadOnly}");
        await output.WriteLineAsync($"restoreMutationEnabled:    {report.RestoreMutationEnabled}");
        await output.WriteLineAsync($"integrity.isClean:         {report.Integrity.IsClean}");
        if (evidence is not null)
        {
            await output.WriteLineAsync($"evidence.schema:           {evidence.SchemaVersion}");
            await output.WriteLineAsync($"evidence.authenticated:    {evidence.Authentication.IsAuthenticated}");
            await output.WriteLineAsync($"evidence.contentTree:      {evidence.Subject.ArchiveContentTreeSha256}");
        }
        await output.WriteLineAsync("Verifier did not write a restore or mutate the archive.");
    }

    private static async Task WriteVerificationEvidenceCheckReportAsync(
        EventArchiveVerificationEvidenceCheckReport report,
        bool json,
        TextWriter output)
    {
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(
                report,
                EventArchiveJson.CreatePersistenceOptions(indented: true)));
            return;
        }
        await output.WriteLineAsync("Detached verification evidence check completed.");
        await output.WriteLineAsync($"schema:                    {report.SchemaVersion}");
        await output.WriteLineAsync($"evidenceId:                {report.EvidenceId:D}");
        await output.WriteLineAsync($"archiveId:                 {report.ArchiveId:D}");
        await output.WriteLineAsync($"readOnly:                  {report.ReadOnly}");
        await output.WriteLineAsync($"evidence.authenticated:    {report.EvidenceAuthenticated}");
        await output.WriteLineAsync($"compatibility.mode:        {report.Compatibility.Mode}");
        await output.WriteLineAsync($"compatibility.satisfied:   {report.Compatibility.IsSatisfied}");
        await output.WriteLineAsync($"verifierArtifact.allowed:  {report.Compatibility.VerifierArtifactAllowed}");
        await output.WriteLineAsync($"authentication.valid:      {report.Integrity.EvidenceAuthenticationValid}");
        await output.WriteLineAsync($"manifest.matches:          {report.Integrity.ManifestSha256Matches}");
        await output.WriteLineAsync($"contentTree.matches:       {report.Integrity.ArchiveContentTreeSha256Matches}");
        await output.WriteLineAsync($"integrity.isClean:         {report.Integrity.IsClean}");
        await output.WriteLineAsync("Evidence checker did not decrypt payloads, write a restore, or mutate the archive/evidence.");
    }

    private static async Task WriteCustodyReceiptAsync(
        EventArchiveCustodyReceipt receipt,
        bool json,
        TextWriter output)
    {
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(
                receipt,
                EventArchiveJson.CreatePersistenceOptions(indented: true)));
            return;
        }
        await output.WriteLineAsync("Archive custody receipt recorded.");
        await output.WriteLineAsync($"schema:                    {receipt.SchemaVersion}");
        await output.WriteLineAsync($"receiptId:                 {receipt.ReceiptId:D}");
        await output.WriteLineAsync($"archiveId:                 {receipt.Subject.ArchiveId:D}");
        await output.WriteLineAsync($"storage.provider:           {receipt.Storage.StorageObject.Provider}");
        await output.WriteLineAsync($"storage.objectVersion:      {receipt.Storage.StorageObject.ObjectVersion}");
        await output.WriteLineAsync($"storage.etag:               {receipt.Storage.StorageObject.ETag}");
        await output.WriteLineAsync($"retention.mode:             {receipt.Storage.Retention.Mode}");
        await output.WriteLineAsync($"retention.until:            {receipt.Storage.Retention.RetainUntilUtc:O}");
        await output.WriteLineAsync($"receipt.authenticated:      {receipt.Authentication.IsAuthenticated}");
        await output.WriteLineAsync("Custody recording did not mutate the archive, storage object, evidence, policy, or observation.");
    }

    private static async Task WriteCustodyReceiptCheckAsync(
        EventArchiveCustodyReceiptCheckReport report,
        bool json,
        TextWriter output)
    {
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(
                report,
                EventArchiveJson.CreatePersistenceOptions(indented: true)));
            return;
        }
        await output.WriteLineAsync("Archive custody receipt verification completed.");
        await output.WriteLineAsync($"schema:                    {report.SchemaVersion}");
        await output.WriteLineAsync($"receiptId:                 {report.ReceiptId:D}");
        await output.WriteLineAsync($"archiveId:                 {report.ArchiveId:D}");
        await output.WriteLineAsync($"readOnly:                  {report.ReadOnly}");
        await output.WriteLineAsync($"receipt.authenticated:     {report.ReceiptAuthenticated}");
        await output.WriteLineAsync($"evidence.clean:             {report.EvidenceCheck.Integrity.IsClean}");
        await output.WriteLineAsync($"receipt.stable:            {report.Integrity.ReceiptArtifactSha256Matches}");
        await output.WriteLineAsync($"observation.matches:       {report.Integrity.StorageObservationSha256Matches}");
        await output.WriteLineAsync($"retention.satisfied:       {report.Integrity.RetentionRequirementSatisfied}");
        await output.WriteLineAsync($"receipt.authentication:    {report.Integrity.ReceiptAuthenticationValid}");
        await output.WriteLineAsync($"integrity.isClean:         {report.Integrity.IsClean}");
        await output.WriteLineAsync("Custody verification did not mutate the archive, storage object, receipt, evidence, policy, or observation.");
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

    private static bool TryReadTimestamp(
        IReadOnlyList<string> args,
        ref int index,
        out DateTimeOffset value)
    {
        value = default;
        if (!TryReadValue(args, ref index, out var raw) || !ExplicitOffsetPattern().IsMatch(raw)) return false;
        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out value);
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
               value >= minimum && value <= maximum;
    }

    private static bool Fail(string message, out EventArchiveOptions options, out string error)
    {
        options = Defaults(EventArchiveOperation.Verify);
        error = message;
        return false;
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("CodingAgent encrypted Event archive creator, verifier, and read-only custody recorder");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Create:");
        await writer.WriteLineAsync("  CodingAgent.EventArchive create --provider file|sqlserver --plan <retention-plan.json>");
        await writer.WriteLineAsync("    --cutoff-utc <ISO-8601> --archive <new-directory> --key-env <name>");
        await writer.WriteLineAsync("    v2 plan: --binding-key-env <name> (separate 32-byte candidate-set HMAC key)");
        await writer.WriteLineAsync("  File: --path <job-store-directory>");
        await writer.WriteLineAsync($"  SQL:  --connection-string-env <name> (default {DefaultConnectionStringEnvironmentVariable})");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Verify (read-only; decrypts and fully validates; never writes a restore):");
        await writer.WriteLineAsync("  CodingAgent.EventArchive verify --archive <directory> --key-env <name>");
        await writer.WriteLineAsync("    Optional: --evidence <new-detached.json> --evidence-key-env <separate-name>");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Verify detached evidence against encrypted copy bytes (read-only; no archive key):");
        await writer.WriteLineAsync("  CodingAgent.EventArchive verify-evidence --archive <copied-directory> --evidence <detached.json>");
        await writer.WriteLineAsync("    Authenticated production evidence: --evidence-key-env <name>");
        await writer.WriteLineAsync("    Optional reviewed allowlist: --verifier-policy <policy.json>");
        await writer.WriteLineAsync("      --verifier-policy-sha256 <64-uppercase-hex>");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Record or verify detached custody receipt (no archive key or storage mutation):");
        await writer.WriteLineAsync("  CodingAgent.EventArchive record-custody|verify-custody --archive <copied-directory>");
        await writer.WriteLineAsync("    --evidence <authenticated.json> --evidence-key-env <name>");
        await writer.WriteLineAsync("    --storage-observation <detached.json> --storage-observation-sha256 <64-uppercase-hex>");
        await writer.WriteLineAsync("    --custody-receipt <detached.json> --custody-key-env <separate-name>");
        await writer.WriteLineAsync("    --minimum-retention-until-utc <ISO-8601>");
        await writer.WriteLineAsync("    Optional: --max-observation-age-minutes <1-1440> (default 60)");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Optional bounded controls:");
        await writer.WriteLineAsync("  --from-utc <ISO-8601>       lower batch bound for create");
        await writer.WriteLineAsync("  --max-plan-age-hours <1-168> default: 24");
        await writer.WriteLineAsync("  --max-jobs <1-100000>         default: 1000");
        await writer.WriteLineAsync("  --page-size <1-1000>          default: 250");
        await writer.WriteLineAsync("  --max-events-per-job <1-10000000> default: 1000000");
        await writer.WriteLineAsync("  --max-snapshot-bytes <1048576-536870912> default: 67108864");
        await writer.WriteLineAsync("  --timeout-seconds <1-600>      default: 30");
        await writer.WriteLineAsync("  --json");
        await writer.WriteLineAsync("  --help");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync($"Key default: {DefaultKeyEnvironmentVariable}; it must contain exactly 32 base64-decoded bytes.");
        await writer.WriteLineAsync("Direct archive/binding/evidence/custody keys and SQL connection strings are rejected. SQL create requires a SELECT-only identity.");
        await writer.WriteLineAsync("A v2 retention plan requires the matching binding key and an unbounded archive window; v1 remains aggregate-only.");
        await writer.WriteLineAsync("Detached evidence is atomic, never overwrites, stays outside the archive tree, and can be HMAC-authenticated with a distinct key.");
        await writer.WriteLineAsync("verify-evidence validates authenticated evidence plus current encrypted copy bytes without loading the archive key; it does not replace full verify.");
        await writer.WriteLineAsync("By default verify-evidence trusts only evidence produced by the exact current verifier artifact; a digest-pinned reviewed policy may allow exact older artifacts and only reader-supported schemas.");
        await writer.WriteLineAsync("Custody recording requires clean authenticated evidence, a digest-pinned fresh provider observation, an explicit future retention floor, compliance/external-WORM lock, redacted storage identities, and a distinct receipt HMAC key.");
        await writer.WriteLineAsync("Custody operations never call a cloud API and never upload, overwrite, delete, restore, or decrypt archive payloads; the observation must come from an authenticated external control plane.");
        await writer.WriteLineAsync("Create never overwrites an archive, reads the source twice, encrypts each Job with AES-256-GCM,");
        await writer.WriteLineAsync("authenticates the manifest, publishes atomically, and immediately runs the read-only verifier.");
        await writer.WriteLineAsync("No source delete/update/truncate and no restore-write code path exists in v1.");
        await writer.WriteLineAsync("Exit codes: 0 clean create/verify/evidence/custody operation; 2 usage; 3 integrity/authentication; 4 read/write/runtime failure.");
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentVariableNamePattern();

    [GeneratedRegex("(?:Z|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitOffsetPattern();

    [GeneratedRegex("^[0-9A-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex UpperSha256Pattern();
}

