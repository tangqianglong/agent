using System.Buffers;
using System.Text;
using System.Text.Json;

namespace CodingAgent.LlmTokenReservationRecovery;

internal sealed record LlmTokenReservationRecoveryCommandServices(
    TimeProvider TimeProvider,
    Func<string, string?> GetEnvironmentVariable,
    Func<string, ILlmTokenReservationRecoveryDatabase> DatabaseFactory,
    ILlmTokenReservationRecoveryEvidencePublisher EvidencePublisher)
{
    internal static LlmTokenReservationRecoveryCommandServices Production { get; } = new(
        TimeProvider.System,
        Environment.GetEnvironmentVariable,
        static connectionString =>
            new SqlServerLlmTokenReservationRecoveryDatabase(connectionString),
        new LlmTokenReservationRecoveryEvidencePublisher());
}

internal sealed record LlmTokenReservationRecoveryOptions(
    bool ShowHelp,
    bool Apply,
    string? ApprovalEnvelopePath,
    string? ApprovalEnvelopeSha256,
    string? PublisherAttestationPath,
    string? EvidencePath);

internal static class LlmTokenReservationRecoveryCommand
{
    internal const int SuccessExitCode = 0;
    internal const int UsageExitCode = 2;
    internal const int SourceExitCode = 3;
    internal const int ConflictExitCode = 4;
    internal const int PolicyExitCode = 5;
    internal const int DatabaseExitCode = 6;
    internal const int PublicationExitCode = 7;

    internal static Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            args,
            output,
            error,
            LlmTokenReservationRecoveryCommandServices.Production,
            cancellationToken);

    internal static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        LlmTokenReservationRecoveryCommandServices services,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(services);

        if (!TryParse(args, out var options, out var parseError))
        {
            await error.WriteLineAsync($"usage_error: {parseError}");
            await WriteUsageAsync(error);
            return UsageExitCode;
        }
        if (options.ShowHelp)
        {
            await WriteUsageAsync(output);
            return SuccessExitCode;
        }

        LlmTokenReservationRecoveryApprovalDocument approvalDocument;
        LlmTokenReservationRecoveryPublisherAttestation? publisherAttestation = null;
        try
        {
            var nowUtc = services.TimeProvider.GetUtcNow();
            approvalDocument = await LlmTokenReservationRecoveryJson.LoadApprovalAsync(
                options.ApprovalEnvelopePath!,
                options.ApprovalEnvelopeSha256!,
                nowUtc,
                cancellationToken);
            if (options.PublisherAttestationPath is not null)
            {
                publisherAttestation =
                    await LlmTokenReservationRecoveryJson.LoadPublisherAttestationAsync(
                        options.PublisherAttestationPath,
                        cancellationToken);
            }
        }
        catch (RecoveryInputException exception)
        {
            var prefix = exception.FailureKind == RecoveryInputFailureKind.Conflict
                ? "conflict_error"
                : "source_error";
            await error.WriteLineAsync($"{prefix}: {exception.Code}");
            return exception.FailureKind == RecoveryInputFailureKind.Conflict
                ? ConflictExitCode
                : SourceExitCode;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("source_error: Cancelled");
            return SourceExitCode;
        }
        catch
        {
            await error.WriteLineAsync("source_error: ApprovalOrAttestationLoadFailed");
            return SourceExitCode;
        }

        var publisherDecision = LlmTokenReservationRecoveryPublisherPolicy.Authorize(
            publisherAttestation,
            approvalDocument,
            services.TimeProvider.GetUtcNow(),
            services.GetEnvironmentVariable);

        if (!options.Apply)
        {
            await output.WriteLineAsync(Encoding.UTF8.GetString(
                WriteDryRunPlan(approvalDocument, publisherDecision)));
            return SuccessExitCode;
        }

        if (!publisherDecision.IsAuthorized)
        {
            await error.WriteLineAsync($"policy_error: {publisherDecision.Code}");
            return PolicyExitCode;
        }

        var connectionString = services.GetEnvironmentVariable(
            LlmTokenReservationRecoveryProtocol.ConnectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await error.WriteLineAsync("source_error: RecoveryConnectionStringMissing");
            return SourceExitCode;
        }

        LlmTokenReservationRecoveryEvidenceTarget evidenceTarget;
        try
        {
            evidenceTarget = services.EvidencePublisher.ValidateTarget(options.EvidencePath!);
        }
        catch (LlmTokenReservationRecoveryEvidencePublicationException exception)
        {
            await error.WriteLineAsync($"publication_error: {exception.Code}; database was not called");
            return PublicationExitCode;
        }
        catch
        {
            await error.WriteLineAsync(
                "publication_error: EvidenceTargetPreflightFailed; database was not called");
            return PublicationExitCode;
        }

        LlmTokenReservationRecoveryDatabaseResult databaseResult;
        try
        {
            var database = services.DatabaseFactory(connectionString);
            databaseResult = await database.ApplyAsync(
                approvalDocument.Approval,
                cancellationToken);
        }
        catch (LlmTokenReservationRecoveryDatabaseException exception)
        {
            var (prefix, exitCode) = exception.FailureKind switch
            {
                LlmTokenReservationRecoveryDatabaseFailureKind.Policy =>
                    ("policy_error", PolicyExitCode),
                LlmTokenReservationRecoveryDatabaseFailureKind.Conflict =>
                    ("conflict_error", ConflictExitCode),
                _ => ("database_error", DatabaseExitCode)
            };
            await error.WriteLineAsync($"{prefix}: {exception.Code}");
            return exitCode;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync(
                "database_error: CancelledOrOutcomeUnknown; manual reconciliation required before any retry");
            return DatabaseExitCode;
        }
        catch
        {
            await error.WriteLineAsync("database_error: DatabaseOperationFailed");
            return DatabaseExitCode;
        }

        if (databaseResult.RecoveryId != approvalDocument.Approval.RecoveryId ||
            databaseResult.AppliedAt == default)
        {
            await error.WriteLineAsync("database_error: StoredProcedureResultInvalid");
            return DatabaseExitCode;
        }

        var evidence = new LlmTokenReservationRecoveryEvidence(
            LlmTokenReservationRecoveryProtocol.EvidenceSchemaVersion,
            approvalDocument.Sha256,
            databaseResult.WasApplied,
            databaseResult.RecoveryId,
            databaseResult.AppliedAt);
        try
        {
            await services.EvidencePublisher.PublishAsync(
                evidenceTarget,
                evidence,
                cancellationToken);
        }
        catch (LlmTokenReservationRecoveryEvidencePublicationException exception)
        {
            await error.WriteLineAsync(
                $"publication_error: {exception.Code}; database transaction succeeded, manual reconciliation required, do not retry the database mutation");
            return PublicationExitCode;
        }
        catch
        {
            await error.WriteLineAsync(
                "publication_error: EvidenceAtomicPublicationFailed; database transaction succeeded, manual reconciliation required, do not retry the database mutation");
            return PublicationExitCode;
        }

        await output.WriteLineAsync(Encoding.UTF8.GetString(
            WriteApplyResult(approvalDocument, databaseResult)));
        return SuccessExitCode;
    }

    internal static bool TryParse(
        IReadOnlyList<string> args,
        out LlmTokenReservationRecoveryOptions options,
        out string error)
    {
        options = default!;
        error = string.Empty;
        if (args.Count == 1 && string.Equals(args[0], "--help", StringComparison.Ordinal))
        {
            options = new(true, false, null, null, null, null);
            return true;
        }

        var apply = false;
        string? approvalPath = null;
        string? approvalSha256 = null;
        string? publisherAttestationPath = null;
        string? evidencePath = null;

        for (var index = 0; index < args.Count; index++)
        {
            switch (args[index])
            {
                case "--apply":
                    if (apply)
                        return Fail("--apply may be specified at most once.", out options, out error);
                    apply = true;
                    break;
                case "--approval-envelope":
                    if (approvalPath is not null ||
                        !TryReadAbsolutePath(args, ref index, out approvalPath))
                    {
                        return Fail(
                            "--approval-envelope must be specified exactly once with an absolute path.",
                            out options,
                            out error);
                    }
                    break;
                case "--approval-envelope-sha256":
                    if (approvalSha256 is not null ||
                        !TryReadValue(args, ref index, out approvalSha256) ||
                        !LlmTokenReservationRecoveryProtocol.IsLowercaseSha256(approvalSha256))
                    {
                        return Fail(
                            "--approval-envelope-sha256 must be specified exactly once as lowercase SHA-256.",
                            out options,
                            out error);
                    }
                    break;
                case "--publisher-attestation":
                    if (publisherAttestationPath is not null ||
                        !TryReadAbsolutePath(args, ref index, out publisherAttestationPath))
                    {
                        return Fail(
                            "--publisher-attestation must be specified at most once with an absolute path.",
                            out options,
                            out error);
                    }
                    break;
                case "--evidence":
                    if (evidencePath is not null ||
                        !TryReadAbsolutePath(args, ref index, out evidencePath))
                    {
                        return Fail(
                            "--evidence must be specified at most once with an absolute path.",
                            out options,
                            out error);
                    }
                    break;
                default:
                    return Fail($"Unknown option: {args[index]}", out options, out error);
            }
        }

        if (approvalPath is null || approvalSha256 is null)
        {
            return Fail(
                "--approval-envelope and --approval-envelope-sha256 are required.",
                out options,
                out error);
        }
        if (apply && publisherAttestationPath is null)
        {
            return Fail(
                "--publisher-attestation is required with --apply.",
                out options,
                out error);
        }
        if (apply && evidencePath is null)
        {
            return Fail("--evidence is required with --apply.", out options, out error);
        }

        options = new(
            false,
            apply,
            approvalPath,
            approvalSha256,
            publisherAttestationPath,
            evidencePath);
        return true;
    }

    private static byte[] WriteDryRunPlan(
        LlmTokenReservationRecoveryApprovalDocument approvalDocument,
        LlmTokenReservationRecoveryPublisherDecision publisherDecision) =>
        WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("mode", "dry-run");
            writer.WriteBoolean("validated", true);
            writer.WriteBoolean("databaseCalled", false);
            writer.WriteBoolean("applyAuthorized", publisherDecision.IsAuthorized);
            writer.WriteString("publisherPolicy", publisherDecision.Code);
            writer.WriteString("approvalEnvelopeSha256", approvalDocument.Sha256);
            writer.WriteString("recoveryId", approvalDocument.Approval.RecoveryId.ToString("D"));
            writer.WriteString("runAttemptId", approvalDocument.Approval.RunAttemptId.ToString("D"));
            writer.WriteString("operationId", approvalDocument.Approval.OperationId.ToString("D"));
            writer.WriteNumber("dispatchNo", approvalDocument.Approval.DispatchNo);
            writer.WriteString("failureClass", approvalDocument.Approval.FailureClass);
            writer.WriteString("errorCode", approvalDocument.Approval.ErrorCode);
            writer.WriteNumber("reservedInputTokens", approvalDocument.Approval.ReservedInputTokens);
            writer.WriteNumber("reservedOutputTokens", approvalDocument.Approval.ReservedOutputTokens);
            writer.WriteNumber("reservedTotalTokens", approvalDocument.Approval.ReservedTotalTokens);
            writer.WriteNumber(
                "runReservedTotalTokensBefore",
                approvalDocument.Approval.RunReservedTotalTokensBefore);
            writer.WriteNumber(
                "runReservedTotalTokensAfter",
                approvalDocument.Approval.RunReservedTotalTokensAfter);
            writer.WriteString(
                "approvalExpiresAt",
                LlmTokenReservationRecoveryProtocol.FormatTimestamp(
                    approvalDocument.Approval.ApprovalExpiresAt));
            writer.WriteString(
                "storedProcedure",
                LlmTokenReservationRecoveryProtocol.StoredProcedureName);
            writer.WriteEndObject();
        });

    private static byte[] WriteApplyResult(
        LlmTokenReservationRecoveryApprovalDocument approvalDocument,
        LlmTokenReservationRecoveryDatabaseResult result) =>
        WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("mode", "apply");
            writer.WriteBoolean("databaseCalled", true);
            writer.WriteBoolean("wasApplied", result.WasApplied);
            writer.WriteString("status", result.WasApplied ? "applied" : "idempotent");
            writer.WriteString("approvalEnvelopeSha256", approvalDocument.Sha256);
            writer.WriteString("recoveryId", result.RecoveryId.ToString("D"));
            writer.WriteString(
                "appliedAt",
                LlmTokenReservationRecoveryProtocol.FormatTimestamp(result.AppliedAt));
            writer.WriteBoolean("evidencePublished", true);
            writer.WriteEndObject();
        });

    private static byte[] WriteJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("Production LLM token reservation recovery (dry-run by default)");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Usage:");
        await writer.WriteLineAsync(
            "  dotnet run --project tools/CodingAgent.LlmTokenReservationRecovery --");
        await writer.WriteLineAsync(
            "    --approval-envelope <absolute-canonical-json-path>");
        await writer.WriteLineAsync(
            "    --approval-envelope-sha256 <lowercase-sha256>");
        await writer.WriteLineAsync(
            "    [--publisher-attestation <absolute-canonical-json-path>]");
        await writer.WriteLineAsync("    [--apply --evidence <absolute-new-json-path>]");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync(
            "Without --apply, no connection string is read and no database command is created.");
        await writer.WriteLineAsync(
            "Apply requires a canonical github-protected-workflow/v1 publisher attestation.");
        await writer.WriteLineAsync("A local/v1 publisher is never authorized for apply.");
        await writer.WriteLineAsync(
            "Apply uses only CODING_AGENT_LLM_TOKEN_RESERVATION_RECOVERY_CONNECTION_STRING.");
        await writer.WriteLineAsync(
            "Apply publishes evidence only to a new path after the database result is validated.");
        await writer.WriteLineAsync(
            "Exit codes: 0 success, 2 usage, 3 source, 4 conflict, 5 policy, 6 database, 7 publication.");
    }

    private static bool TryReadAbsolutePath(
        IReadOnlyList<string> args,
        ref int index,
        out string value) =>
        TryReadValue(args, ref index, out value) && Path.IsPathFullyQualified(value);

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
        out LlmTokenReservationRecoveryOptions options,
        out string error)
    {
        options = default!;
        error = message;
        return false;
    }
}

