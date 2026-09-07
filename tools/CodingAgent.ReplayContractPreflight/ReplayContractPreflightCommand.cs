using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;

namespace CodingAgent.ReplayContractPreflight;

public static class ReplayContractPreflightCommand
{
    private const int DefaultTimeoutSeconds = 300;

    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            args,
            output,
            error,
            ReplayContractManifestLoader.LoadAsync,
            static (environmentVariable, timeoutSeconds) =>
                new SqlServerReplayContractRecordSource(environmentVariable, timeoutSeconds),
            static (options, nowUtc) => ReplayWriterArtifactAdmissionLoader.Load(
                options.TargetArtifactRoot!,
                options.CompatibilityPolicyPath,
                options.CompatibilityPolicySha256,
                options.CompatibilitySignaturePath,
                options.CompatibilityTrustBundlePath,
                options.CompatibilityTrustBundleSha256,
                options.MinimumPolicySequence,
                options.MinimumTrustBundleSequence,
                nowUtc),
            static (options, manifest, targetWriterArtifact, nowUtc) =>
                ReplayCommandTargetEnvironmentEvidenceLoader.Load(
                    options.TargetEnvironmentEvidencePath!,
                    options.TargetEnvironmentEvidenceSha256!,
                    options.TargetEnvironmentAttestationSignaturePath!,
                    options.TargetEnvironmentAttestationTrustBundlePath!,
                    options.TargetEnvironmentAttestationTrustBundleSha256!,
                    options.TargetImageDigest!,
                    options.MinimumTargetEnvironmentAttestationSequence!.Value,
                    options.MinimumTargetEnvironmentTrustBundleSequence!.Value,
                    manifest,
                    targetWriterArtifact,
                    nowUtc),
            TimeProvider.System,
            cancellationToken);

    internal static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        Func<string, CancellationToken, Task<ReplayContractManifestEnvelope>> manifestLoader,
        Func<string, int, IReplayContractRecordSource> sourceFactory,
        Func<ReplayContractPreflightOptions, DateTimeOffset, ReplayWriterArtifactAdmissionContext> admissionLoader,
        Func<ReplayContractPreflightOptions, ReplayContractManifestEnvelope, AgentWriterArtifactIdentity,
            DateTimeOffset, ReplayCommandTargetEnvironmentEvidenceContext> targetEnvironmentLoader,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(manifestLoader);
        ArgumentNullException.ThrowIfNull(sourceFactory);
        ArgumentNullException.ThrowIfNull(admissionLoader);
        ArgumentNullException.ThrowIfNull(targetEnvironmentLoader);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (!TryParse(args, out var options, out var parseError))
        {
            await error.WriteLineAsync(parseError);
            await WriteUsageAsync(error);
            return 2;
        }
        if (options.ShowHelp)
        {
            await WriteUsageAsync(output);
            return 0;
        }

        ReplayContractManifestEnvelope manifest;
        try
        {
            manifest = await manifestLoader(options.ManifestPath!, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("manifest_error: Cancelled");
            return 4;
        }
        catch (ReplayContractManifestException exception)
        {
            await error.WriteLineAsync($"manifest_error: {exception.FailureCode}");
            return IsManifestReadFailure(exception.FailureCode) ? 4 : 3;
        }
        catch
        {
            await error.WriteLineAsync("manifest_error: InternalFailure");
            return 4;
        }

        ReplayWriterArtifactAdmissionContext admission;
        DateTimeOffset admissionTimeUtc;
        try
        {
            admissionTimeUtc = timeProvider.GetUtcNow();
            admission = admissionLoader(options, admissionTimeUtc);
        }
        catch (ReplayWriterArtifactAdmissionException exception)
        {
            await error.WriteLineAsync($"compatibility_error: {exception.FailureCode}");
            if (exception.PolicyFailureCode is not null)
                await error.WriteLineAsync($"compatibility_policy_error: {exception.PolicyFailureCode}");
            if (exception.TrustFailureCode is not null)
                await error.WriteLineAsync($"compatibility_trust_error: {exception.TrustFailureCode}");
            return exception.FailureCode is ReplayWriterArtifactAdmissionFailureCode.PolicyRejected or
                ReplayWriterArtifactAdmissionFailureCode.TrustRejected ? 3 : 4;
        }
        catch
        {
            await error.WriteLineAsync("compatibility_error: InternalFailure");
            return 4;
        }

        ReplayCommandTargetEnvironmentEvidenceContext targetEnvironment;
        try
        {
            targetEnvironment = targetEnvironmentLoader(
                options,
                manifest,
                admission.Target,
                admissionTimeUtc);
        }
        catch (ReplayCommandTargetEnvironmentEvidenceException exception)
        {
            await error.WriteLineAsync($"target_environment_error: {exception.FailureCode}");
            if (exception.TrustFailureCode is not null)
            {
                await error.WriteLineAsync(
                    $"target_environment_trust_error: {exception.TrustFailureCode}");
            }
            return IsTargetEnvironmentReadFailure(exception.FailureCode) ? 4 : 3;
        }
        catch
        {
            await error.WriteLineAsync("target_environment_error: InternalFailure");
            return 4;
        }

        ReplayContractPreflightReport report;
        try
        {
            report = await ReplayContractPreflightScanner.ScanAsync(
                sourceFactory(
                    options.ConnectionStringEnvironmentVariable,
                    options.TimeoutSeconds),
                manifest,
                admission.Policy,
                admission.Target,
                targetEnvironment.DeploymentRoute,
                targetEnvironment.Fingerprint,
                timeProvider,
                cancellationToken);
        }
        catch
        {
            await error.WriteLineAsync("preflight_error: InternalFailure");
            return 4;
        }

        if (options.Json)
            await output.WriteLineAsync(JsonSerializer.Serialize(report, ReportJsonOptions));
        else
            await WriteHumanReportAsync(output, report);

        if (!report.ScanCompleted)
            return 4;
        return report.Issues.Count == 0 ? 0 : 3;
    }

    internal static bool TryParse(
        IReadOnlyList<string> args,
        out ReplayContractPreflightOptions options,
        out string error)
    {
        string? manifestPath = null;
        string? targetArtifactRoot = null;
        string? targetEnvironmentEvidencePath = null;
        string? targetEnvironmentEvidenceSha256 = null;
        string? targetImageDigest = null;
        string? targetEnvironmentAttestationSignaturePath = null;
        string? targetEnvironmentAttestationTrustBundlePath = null;
        string? targetEnvironmentAttestationTrustBundleSha256 = null;
        long? minimumTargetEnvironmentAttestationSequence = null;
        long? minimumTargetEnvironmentTrustBundleSequence = null;
        string? compatibilityPolicyPath = null;
        string? compatibilityPolicySha256 = null;
        string? compatibilitySignaturePath = null;
        string? compatibilityTrustBundlePath = null;
        string? compatibilityTrustBundleSha256 = null;
        long? minimumPolicySequence = null;
        long? minimumTrustBundleSequence = null;
        var connectionStringEnvironmentVariable =
            SqlServerReplayContractRecordSource.DefaultConnectionStringEnvironmentVariable;
        var timeoutSeconds = DefaultTimeoutSeconds;
        var connectionStringEnvironmentVariableSpecified = false;
        var timeoutSecondsSpecified = false;
        var json = false;
        var showHelp = false;

        for (var index = 0; index < args.Count; index++)
        {
            switch (args[index])
            {
                case "--manifest":
                    if (manifestPath is not null ||
                        !TryReadValue(args, ref index, out manifestPath))
                    {
                        return Fail(
                            "--manifest must be specified exactly once with a file path.",
                            out options,
                            out error);
                    }
                    break;
                case "--target-artifact-root":
                    if (targetArtifactRoot is not null ||
                        !TryReadValue(args, ref index, out targetArtifactRoot))
                    {
                        return Fail(
                            "--target-artifact-root must be specified exactly once with an absolute directory path.",
                            out options,
                            out error);
                    }
                    break;
                case "--target-environment-evidence":
                    if (targetEnvironmentEvidencePath is not null ||
                        !TryReadValue(args, ref index, out targetEnvironmentEvidencePath))
                    {
                        return Fail(
                            "--target-environment-evidence must be specified exactly once with an absolute file path.",
                            out options,
                            out error);
                    }
                    break;
                case "--target-environment-evidence-sha256":
                    if (targetEnvironmentEvidenceSha256 is not null ||
                        !TryReadValue(args, ref index, out targetEnvironmentEvidenceSha256))
                    {
                        return Fail(
                            "--target-environment-evidence-sha256 must be specified exactly once with a lowercase SHA-256 pin.",
                            out options,
                            out error);
                    }
                    break;
                case "--target-image-digest":
                    if (targetImageDigest is not null ||
                        !TryReadValue(args, ref index, out targetImageDigest))
                    {
                        return Fail(
                            "--target-image-digest must be specified exactly once as sha256:<lowercase-hex>.",
                            out options,
                            out error);
                    }
                    break;
                case "--target-environment-attestation-signature":
                    if (targetEnvironmentAttestationSignaturePath is not null ||
                        !TryReadValue(
                            args,
                            ref index,
                            out targetEnvironmentAttestationSignaturePath))
                    {
                        return Fail(
                            "--target-environment-attestation-signature must be specified exactly once with an absolute file path.",
                            out options,
                            out error);
                    }
                    break;
                case "--target-environment-attestation-trust-bundle":
                    if (targetEnvironmentAttestationTrustBundlePath is not null ||
                        !TryReadValue(
                            args,
                            ref index,
                            out targetEnvironmentAttestationTrustBundlePath))
                    {
                        return Fail(
                            "--target-environment-attestation-trust-bundle must be specified exactly once with an absolute file path.",
                            out options,
                            out error);
                    }
                    break;
                case "--target-environment-attestation-trust-bundle-sha256":
                    if (targetEnvironmentAttestationTrustBundleSha256 is not null ||
                        !TryReadValue(
                            args,
                            ref index,
                            out targetEnvironmentAttestationTrustBundleSha256))
                    {
                        return Fail(
                            "--target-environment-attestation-trust-bundle-sha256 must be specified exactly once with a lowercase SHA-256 pin.",
                            out options,
                            out error);
                    }
                    break;
                case "--minimum-target-environment-attestation-sequence":
                    if (minimumTargetEnvironmentAttestationSequence is not null ||
                        !TryReadValue(
                            args,
                            ref index,
                            out var minimumTargetAttestationSequenceValue) ||
                        !long.TryParse(
                            minimumTargetAttestationSequenceValue,
                            out var parsedMinimumTargetAttestationSequence) ||
                        parsedMinimumTargetAttestationSequence <= 0)
                    {
                        return Fail(
                            "--minimum-target-environment-attestation-sequence must be specified exactly once as a positive integer.",
                            out options,
                            out error);
                    }
                    minimumTargetEnvironmentAttestationSequence =
                        parsedMinimumTargetAttestationSequence;
                    break;
                case "--minimum-target-environment-trust-bundle-sequence":
                    if (minimumTargetEnvironmentTrustBundleSequence is not null ||
                        !TryReadValue(
                            args,
                            ref index,
                            out var minimumTargetTrustBundleSequenceValue) ||
                        !long.TryParse(
                            minimumTargetTrustBundleSequenceValue,
                            out var parsedMinimumTargetTrustBundleSequence) ||
                        parsedMinimumTargetTrustBundleSequence <= 0)
                    {
                        return Fail(
                            "--minimum-target-environment-trust-bundle-sequence must be specified exactly once as a positive integer.",
                            out options,
                            out error);
                    }
                    minimumTargetEnvironmentTrustBundleSequence =
                        parsedMinimumTargetTrustBundleSequence;
                    break;
                case "--compatibility-policy":
                    if (compatibilityPolicyPath is not null ||
                        !TryReadValue(args, ref index, out compatibilityPolicyPath))
                    {
                        return Fail(
                            "--compatibility-policy must be specified at most once with an absolute file path.",
                            out options,
                            out error);
                    }
                    break;
                case "--compatibility-policy-sha256":
                    if (compatibilityPolicySha256 is not null ||
                        !TryReadValue(args, ref index, out compatibilityPolicySha256))
                    {
                        return Fail(
                            "--compatibility-policy-sha256 must be specified at most once with a pinned digest.",
                            out options,
                            out error);
                    }
                    break;
                case "--compatibility-signature":
                    if (compatibilitySignaturePath is not null ||
                        !TryReadValue(args, ref index, out compatibilitySignaturePath))
                    {
                        return Fail(
                            "--compatibility-signature must be specified at most once with an absolute file path.",
                            out options,
                            out error);
                    }
                    break;
                case "--compatibility-trust-bundle":
                    if (compatibilityTrustBundlePath is not null ||
                        !TryReadValue(args, ref index, out compatibilityTrustBundlePath))
                    {
                        return Fail(
                            "--compatibility-trust-bundle must be specified at most once with an absolute file path.",
                            out options,
                            out error);
                    }
                    break;
                case "--compatibility-trust-bundle-sha256":
                    if (compatibilityTrustBundleSha256 is not null ||
                        !TryReadValue(args, ref index, out compatibilityTrustBundleSha256))
                    {
                        return Fail(
                            "--compatibility-trust-bundle-sha256 must be specified at most once with a pinned digest.",
                            out options,
                            out error);
                    }
                    break;
                case "--minimum-policy-sequence":
                    if (minimumPolicySequence is not null ||
                        !TryReadValue(args, ref index, out var minimumPolicySequenceValue) ||
                        !long.TryParse(minimumPolicySequenceValue, out var parsedMinimumPolicySequence) ||
                        parsedMinimumPolicySequence <= 0)
                    {
                        return Fail(
                            "--minimum-policy-sequence must be specified at most once as a positive integer.",
                            out options,
                            out error);
                    }
                    minimumPolicySequence = parsedMinimumPolicySequence;
                    break;
                case "--minimum-trust-bundle-sequence":
                    if (minimumTrustBundleSequence is not null ||
                        !TryReadValue(args, ref index, out var minimumTrustBundleSequenceValue) ||
                        !long.TryParse(minimumTrustBundleSequenceValue, out var parsedMinimumTrustBundleSequence) ||
                        parsedMinimumTrustBundleSequence <= 0)
                    {
                        return Fail(
                            "--minimum-trust-bundle-sequence must be specified at most once as a positive integer.",
                            out options,
                            out error);
                    }
                    minimumTrustBundleSequence = parsedMinimumTrustBundleSequence;
                    break;
                case "--connection-string-env":
                    if (connectionStringEnvironmentVariableSpecified ||
                        !TryReadValue(
                            args,
                            ref index,
                            out connectionStringEnvironmentVariable) ||
                        !IsEnvironmentVariableName(connectionStringEnvironmentVariable))
                    {
                        return Fail(
                            "--connection-string-env must be specified at most once with a valid environment variable name.",
                            out options,
                            out error);
                    }
                    connectionStringEnvironmentVariableSpecified = true;
                    break;
                case "--timeout-seconds":
                    if (timeoutSecondsSpecified ||
                        !TryReadValue(args, ref index, out var timeoutValue) ||
                        !int.TryParse(timeoutValue, out timeoutSeconds) ||
                        timeoutSeconds is < 1 or > 7200)
                    {
                        return Fail(
                            "--timeout-seconds must be specified at most once as an integer from 1 to 7200.",
                            out options,
                            out error);
                    }
                    timeoutSecondsSpecified = true;
                    break;
                case "--json":
                    if (json)
                        return Fail("--json may be specified only once.", out options, out error);
                    json = true;
                    break;
                case "--help" or "-h":
                    if (showHelp)
                        return Fail("--help may be specified only once.", out options, out error);
                    showHelp = true;
                    break;
                default:
                    return Fail("Unknown argument.", out options, out error);
            }
        }

        if (!showHelp && string.IsNullOrWhiteSpace(manifestPath))
        {
            return Fail(
                "--manifest is required and must identify a reviewed immutable manifest.",
                out options,
                out error);
        }
        if (!showHelp && (string.IsNullOrWhiteSpace(targetArtifactRoot) ||
                          !Path.IsPathFullyQualified(targetArtifactRoot)))
        {
            return Fail(
                "--target-artifact-root is required and must identify an absolute immutable deployment directory.",
                out options,
                out error);
        }
        if (!showHelp &&
            (string.IsNullOrWhiteSpace(targetEnvironmentEvidencePath) ||
             !Path.IsPathFullyQualified(targetEnvironmentEvidencePath) ||
             !CommandCaptureContract.IsLowerSha256(targetEnvironmentEvidenceSha256) ||
             string.IsNullOrWhiteSpace(targetEnvironmentAttestationSignaturePath) ||
             !Path.IsPathFullyQualified(targetEnvironmentAttestationSignaturePath) ||
             string.IsNullOrWhiteSpace(targetEnvironmentAttestationTrustBundlePath) ||
             !Path.IsPathFullyQualified(targetEnvironmentAttestationTrustBundlePath) ||
             !CommandCaptureContract.IsLowerSha256(
                 targetEnvironmentAttestationTrustBundleSha256) ||
             !CommandTargetEnvironmentAttestationSignatureProtocol.IsCanonicalTargetImageDigest(
                 targetImageDigest) ||
             minimumTargetEnvironmentAttestationSequence is null or <= 0 ||
             minimumTargetEnvironmentTrustBundleSequence is null or <= 0))
        {
            return Fail(
                "Target-environment evidence, detached signature, digest-pinned trust bundle, exact image digest, and both external sequence floors are required together with canonical absolute paths and values.",
                out options,
                out error);
        }

        var compatibilityInputs = new object?[]
        {
            compatibilityPolicyPath,
            compatibilityPolicySha256,
            compatibilitySignaturePath,
            compatibilityTrustBundlePath,
            compatibilityTrustBundleSha256,
            minimumPolicySequence,
            minimumTrustBundleSequence
        };
        var compatibilityInputCount = compatibilityInputs.Count(value => value switch
        {
            string text => !string.IsNullOrWhiteSpace(text),
            null => false,
            _ => true
        });
        if (!showHelp && compatibilityInputCount is not 0 &&
            compatibilityInputCount != compatibilityInputs.Length)
        {
            return Fail(
                "All compatibility policy, detached signature, trust bundle, pinned digest, and sequence-floor arguments must be specified together.",
                out options,
                out error);
        }
        if (!showHelp && compatibilityPolicyPath is not null &&
            (!Path.IsPathFullyQualified(compatibilityPolicyPath) ||
             !Path.IsPathFullyQualified(compatibilitySignaturePath!) ||
             !Path.IsPathFullyQualified(compatibilityTrustBundlePath!)))
        {
            return Fail(
                "Compatibility policy, signature, and trust bundle paths must be absolute immutable file paths.",
                out options,
                out error);
        }

        options = new ReplayContractPreflightOptions(
            manifestPath,
            targetArtifactRoot,
            targetEnvironmentEvidencePath,
            targetEnvironmentEvidenceSha256,
            targetImageDigest,
            targetEnvironmentAttestationSignaturePath,
            targetEnvironmentAttestationTrustBundlePath,
            targetEnvironmentAttestationTrustBundleSha256,
            minimumTargetEnvironmentAttestationSequence,
            minimumTargetEnvironmentTrustBundleSequence,
            compatibilityPolicyPath,
            compatibilityPolicySha256,
            compatibilitySignaturePath,
            compatibilityTrustBundlePath,
            compatibilityTrustBundleSha256,
            minimumPolicySequence,
            minimumTrustBundleSequence,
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

    private static bool IsManifestReadFailure(ReplayContractManifestFailureCode code) =>
        code is ReplayContractManifestFailureCode.ManifestReadFailed or
            ReplayContractManifestFailureCode.ManifestChangedDuringRead;

    private static bool IsTargetEnvironmentReadFailure(
        ReplayCommandTargetEnvironmentEvidenceFailureCode code) =>
        code is ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceFileNotFound or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceReparsePoint or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceSizeInvalid or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceChangedDuringRead or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceReadFailed or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureFileNotFound or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureReparsePoint or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureSizeInvalid or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureChangedDuringRead or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureReadFailed or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleFileNotFound or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleReparsePoint or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleSizeInvalid or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleChangedDuringRead or
            ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleReadFailed;

    private static bool Fail(
        string message,
        out ReplayContractPreflightOptions options,
        out string error)
    {
        options = default!;
        error = message;
        return false;
    }

    private static async Task WriteHumanReportAsync(
        TextWriter writer,
        ReplayContractPreflightReport report)
    {
        await writer.WriteLineAsync($"schema_version: {report.SchemaVersion}");
        await writer.WriteLineAsync($"generated_at_utc: {report.GeneratedAtUtc:O}");
        await writer.WriteLineAsync($"manifest_id: {report.ManifestId}");
        await writer.WriteLineAsync($"manifest_sha256: {report.ManifestSha256}");
        await writer.WriteLineAsync($"target_orchestrator_version: {report.TargetOrchestratorVersion}");
        await writer.WriteLineAsync($"target_worker_version: {report.TargetWorkerVersion}");
        await writer.WriteLineAsync($"scan_completed: {report.ScanCompleted.ToString().ToLowerInvariant()}");
        if (report.ScanFailureCode is not null)
            await writer.WriteLineAsync($"scan_failure_code: {report.ScanFailureCode}");
        await writer.WriteLineAsync($"run_groups_scanned: {report.RunGroupsScanned}");
        await writer.WriteLineAsync($"run_records_scanned: {report.RunRecordsScanned}");
        await writer.WriteLineAsync($"compatible_run_records: {report.CompatibleRunRecords}");
        await writer.WriteLineAsync($"node_groups_scanned: {report.NodeGroupsScanned}");
        await writer.WriteLineAsync($"node_records_scanned: {report.NodeRecordsScanned}");
        await writer.WriteLineAsync($"compatible_node_records: {report.CompatibleNodeRecords}");
        await writer.WriteLineAsync($"action_groups_scanned: {report.ActionGroupsScanned}");
        await writer.WriteLineAsync($"action_records_scanned: {report.ActionRecordsScanned}");
        await writer.WriteLineAsync($"compatible_action_records: {report.CompatibleActionRecords}");
        await writer.WriteLineAsync($"llm_operation_groups_scanned: {report.LlmOperationGroupsScanned}");
        await writer.WriteLineAsync($"llm_operation_records_scanned: {report.LlmOperationRecordsScanned}");
        await writer.WriteLineAsync(
            $"compatible_llm_operation_records: {report.CompatibleLlmOperationRecords}");
        await writer.WriteLineAsync(
            $"developer_tool_session_records_scanned: {report.DeveloperToolSessionRecordsScanned}");
        await writer.WriteLineAsync(
            $"compatible_developer_tool_session_records: {report.CompatibleDeveloperToolSessionRecords}");
        await writer.WriteLineAsync($"issue_kinds: {report.Issues.Count}");
        foreach (var issue in report.Issues)
            await writer.WriteLineAsync($"issue: {issue.Code} count={issue.Count}");
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("Usage:");
        await writer.WriteLineAsync(
            "  dotnet run --project tools/CodingAgent.ReplayContractPreflight -- --manifest <reviewed-manifest.json> --target-artifact-root <absolute-deployment-directory> --target-environment-evidence <absolute-attestation.json> --target-environment-evidence-sha256 <lowercase-sha256> --target-image-digest <sha256:lowercase-hex> --target-environment-attestation-signature <absolute-signature.json> --target-environment-attestation-trust-bundle <absolute-trust-bundle.json> --target-environment-attestation-trust-bundle-sha256 <lowercase-sha256> --minimum-target-environment-attestation-sequence <positive-integer> --minimum-target-environment-trust-bundle-sequence <positive-integer> [--compatibility-policy <absolute-policy.json> --compatibility-policy-sha256 <lowercase-sha256> --compatibility-signature <absolute-signature.json> --compatibility-trust-bundle <absolute-trust-bundle.json> --compatibility-trust-bundle-sha256 <lowercase-sha256> --minimum-policy-sequence <positive-integer> --minimum-trust-bundle-sequence <positive-integer>] [--connection-string-env <name>] [--timeout-seconds <1-7200>] [--json]");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync(
            "The connection string is accepted only through an environment variable. The tool forces ApplicationIntent=ReadOnly, disables pooling/retry, and scans only grouped replay metadata in one serializable transaction.");
        await writer.WriteLineAsync(
            "The target identity is recomputed from immutable deployment bytes. Every cross-artifact grant requires a digest-pinned policy, detached ECDSA P-256 signature, digest-pinned public trust bundle, key/policy revocation checks, and control-plane monotonic sequence floors.");
        await writer.WriteLineAsync(
            "The target-environment attestation is raw-byte digest pinned, strictly parsed, independently signed with ECDSA P-256, bound to an exact Docker image/manifest/writer artifact/descriptor, checked against a pinned public trust bundle, and rejected below external attestation or trust-bundle sequence floors. It is still deployment admission evidence, not container-instance or runtime-capture evidence.");
        await writer.WriteLineAsync(
            "Run only after submission freeze and old-Worker drain, using SELECT-only access to the seven required durable tables, including AgentJobs. Reports never emit durable IDs, keys, paths, commands, payloads, receipts, writer digests, lease owners, connection strings, or SQL exception text.");
        await writer.WriteLineAsync(
            "Exit codes: 0 compatible, 2 usage error, 3 incompatible/corrupt manifest or journal metadata, 4 incomplete read/schema/permission/cancellation failure.");
    }
}

public sealed record ReplayContractPreflightOptions(
    string? ManifestPath,
    string? TargetArtifactRoot,
    string? TargetEnvironmentEvidencePath,
    string? TargetEnvironmentEvidenceSha256,
    string? TargetImageDigest,
    string? TargetEnvironmentAttestationSignaturePath,
    string? TargetEnvironmentAttestationTrustBundlePath,
    string? TargetEnvironmentAttestationTrustBundleSha256,
    long? MinimumTargetEnvironmentAttestationSequence,
    long? MinimumTargetEnvironmentTrustBundleSequence,
    string? CompatibilityPolicyPath,
    string? CompatibilityPolicySha256,
    string? CompatibilitySignaturePath,
    string? CompatibilityTrustBundlePath,
    string? CompatibilityTrustBundleSha256,
    long? MinimumPolicySequence,
    long? MinimumTrustBundleSequence,
    string ConnectionStringEnvironmentVariable,
    int TimeoutSeconds,
    bool Json,
    bool ShowHelp);
