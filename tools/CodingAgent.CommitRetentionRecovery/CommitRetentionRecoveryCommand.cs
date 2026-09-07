using System.Buffers;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.CommitRetentionRecovery;

internal sealed record CommitRetentionRecoveryCommandServices(
    TimeProvider TimeProvider,
    Func<string, string?> GetEnvironmentVariable,
    Func<string, ICommitRetentionRecoveryDatabase> DatabaseFactory,
    Func<string, ICommitRetentionRecoveryGit> GitFactory,
    ICommitRetentionRecoveryEvidencePublisher EvidencePublisher)
{
    internal static CommitRetentionRecoveryCommandServices Production { get; } = new(
        TimeProvider.System,
        Environment.GetEnvironmentVariable,
        static connectionString => new SqlServerCommitRetentionRecoveryDatabase(connectionString),
        CommitRetentionRecoveryGit.CreateProduction,
        new CommitRetentionRecoveryEvidencePublisher());
}

internal sealed record CommitRetentionRecoveryOptions(
    bool ShowHelp,
    bool Apply,
    string? RepositoryRoot,
    string? ApprovalEnvelopePath,
    string? ApprovalEnvelopeSha256,
    string? AdmissionFreezeEvidencePath,
    string? WorkerDrainEvidencePath,
    string? WorkerFenceEvidencePath,
    string? PublisherAttestationPath,
    string? EvidencePath);

internal static class CommitRetentionRecoveryCommand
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
            CommitRetentionRecoveryCommandServices.Production,
            cancellationToken);

    internal static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        CommitRetentionRecoveryCommandServices services,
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

        CommitRetentionRecoveryApprovalDocument approvalDocument;
        CommitRetentionRecoveryPublisherAttestation? publisherAttestation = null;
        string repositoryRoot;
        try
        {
            repositoryRoot = ValidateRepositoryRoot(
                options.RepositoryRoot!,
                options.Apply);
            approvalDocument = await CommitRetentionRecoveryJson.LoadApprovalAsync(
                options.ApprovalEnvelopePath!,
                options.ApprovalEnvelopeSha256!,
                services.TimeProvider.GetUtcNow(),
                cancellationToken);
            VerifyEvidenceHash(
                options.AdmissionFreezeEvidencePath!,
                approvalDocument.Approval.AdmissionFreezeEvidenceSha256,
                "AdmissionFreezeEvidenceSha256Mismatch",
                cancellationToken);
            VerifyEvidenceHash(
                options.WorkerDrainEvidencePath!,
                approvalDocument.Approval.WorkerDrainEvidenceSha256,
                "WorkerDrainEvidenceSha256Mismatch",
                cancellationToken);
            VerifyEvidenceHash(
                options.WorkerFenceEvidencePath!,
                approvalDocument.Approval.WorkerFenceEvidenceSha256,
                "WorkerFenceEvidenceSha256Mismatch",
                cancellationToken);
            var pathIdentity = RepositoryPathIdentity.Compute(repositoryRoot);
            if (!string.Equals(
                    pathIdentity,
                    approvalDocument.Approval.RepositoryIdentity,
                    StringComparison.Ordinal))
            {
                throw new RecoveryInputException(
                    RecoveryInputFailureKind.Conflict,
                    "RepositoryIdentityMismatch");
            }

            if (options.PublisherAttestationPath is not null)
            {
                publisherAttestation =
                    await CommitRetentionRecoveryJson.LoadPublisherAttestationAsync(
                        options.PublisherAttestationPath,
                        cancellationToken);
            }
        }
        catch (RecoveryInputException exception)
        {
            return await WriteInputFailureAsync(exception, error);
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("source_error: Cancelled");
            return SourceExitCode;
        }
        catch
        {
            await error.WriteLineAsync("source_error: ApprovalEvidenceOrRepositoryLoadFailed");
            return SourceExitCode;
        }

        var publisherDecision = CommitRetentionRecoveryPublisherPolicy.Authorize(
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

        CommitRetentionRecoveryEvidenceTarget evidenceTarget;
        try
        {
            evidenceTarget = services.EvidencePublisher.ValidateTarget(options.EvidencePath!);
        }
        catch (CommitRetentionRecoveryEvidencePublicationException exception)
        {
            await error.WriteLineAsync($"publication_error: {exception.Code}");
            return PublicationExitCode;
        }
        catch
        {
            await error.WriteLineAsync("publication_error: EvidenceTargetValidationFailed");
            return PublicationExitCode;
        }

        var connectionString = services.GetEnvironmentVariable(
            CommitRetentionRecoveryProtocol.ConnectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await error.WriteLineAsync(
                $"policy_error: {CommitRetentionRecoveryProtocol.ConnectionStringEnvironmentVariable} is required for --apply");
            return PolicyExitCode;
        }

        CommitRetentionRecoveryDatabaseResult databaseResult;
        try
        {
            var git = services.GitFactory(repositoryRoot);
            var discoveredRoot = await git.GetRepositoryRootAsync(repositoryRoot, cancellationToken);
            if (string.IsNullOrWhiteSpace(discoveredRoot) || !PathEquals(discoveredRoot, repositoryRoot))
                throw new RecoveryInputException(
                    RecoveryInputFailureKind.Conflict,
                    "RepositoryRootMismatch");
            if (!string.Equals(
                    RepositoryPathIdentity.Compute(discoveredRoot),
                    approvalDocument.Approval.RepositoryIdentity,
                    StringComparison.Ordinal))
            {
                throw new RecoveryInputException(
                    RecoveryInputFailureKind.Conflict,
                    "DiscoveredRepositoryIdentityMismatch");
            }

            var database = services.DatabaseFactory(connectionString);
            var opened = await database.OpenAsync(
                approvalDocument.Approval,
                approvalDocument.Sha256,
                cancellationToken);
            await using (opened.Session)
            {
                if (opened.ExistingResult is not null)
                {
                    databaseResult = opened.ExistingResult;
                }
                else
                {
                    var observation = await ReconcileAsync(
                        git,
                        repositoryRoot,
                        approvalDocument.Approval,
                        cancellationToken);
                    databaseResult = await opened.Session.RecordAsync(
                        observation,
                        CancellationToken.None);
                }
            }
        }
        catch (RecoveryInputException exception)
        {
            return await WriteInputFailureAsync(exception, error);
        }
        catch (CommitRetentionRecoveryDatabaseException exception)
        {
            var (prefix, exitCode) = exception.FailureKind switch
            {
                CommitRetentionRecoveryDatabaseFailureKind.Policy => ("policy_error", PolicyExitCode),
                CommitRetentionRecoveryDatabaseFailureKind.Conflict => ("conflict_error", ConflictExitCode),
                _ => ("database_error", DatabaseExitCode)
            };
            await error.WriteLineAsync($"{prefix}: {exception.Code}");
            return exitCode;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("source_error: Cancelled");
            return SourceExitCode;
        }
        catch
        {
            await error.WriteLineAsync("source_error: RecoveryExecutionFailed");
            return SourceExitCode;
        }

        var evidence = CreateEvidence(approvalDocument, databaseResult);
        try
        {
            await services.EvidencePublisher.PublishAsync(
                evidenceTarget,
                evidence,
                cancellationToken);
        }
        catch (CommitRetentionRecoveryEvidencePublicationException exception)
        {
            await error.WriteLineAsync(
                $"publication_error: {exception.Code}; SQL recovery evidence is durable; rerun the same RecoveryId only to republish evidence");
            return PublicationExitCode;
        }
        catch
        {
            await error.WriteLineAsync(
                "publication_error: EvidenceAtomicPublicationFailed; SQL recovery evidence is durable; rerun the same RecoveryId only to republish evidence");
            return PublicationExitCode;
        }

        await output.WriteLineAsync(Encoding.UTF8.GetString(
            WriteApplyResult(approvalDocument, databaseResult)));
        return databaseResult.Observation.Completed
            ? SuccessExitCode
            : IsConflictOutcome(databaseResult.Observation.OutcomeCode)
                ? ConflictExitCode
                : SourceExitCode;
    }

    internal static async Task<CommitRetentionRecoveryObservation> ReconcileAsync(
        ICommitRetentionRecoveryGit git,
        string repositoryRoot,
        CommitRetentionRecoveryApproval approval,
        CancellationToken cancellationToken)
    {
        if (!await git.ValidateRepositorySafetyAsync(repositoryRoot, cancellationToken))
        {
            return new(
                CommitRetentionRecoveryObservationStatus.NotObserved,
                null,
                CommitRetentionRecoveryDeleteStatus.NotAttempted,
                CommitRetentionRecoveryObservationStatus.NotObserved,
                null,
                "repository-safety-check-failed",
                false);
        }

        var before = await git.InspectReferenceAsync(
            repositoryRoot,
            approval.ReferenceName,
            cancellationToken);
        var beforeStatus = Map(before.Status);
        var beforeObjectId = NormalizeObjectId(before.ObjectId);
        if (before.Status == GitInspectionStatus.Missing)
        {
            return new(
                beforeStatus,
                null,
                CommitRetentionRecoveryDeleteStatus.NotAttempted,
                CommitRetentionRecoveryObservationStatus.Missing,
                null,
                "reference-already-missing",
                true);
        }
        if (before.Status == GitInspectionStatus.Failed)
        {
            return new(
                beforeStatus,
                null,
                CommitRetentionRecoveryDeleteStatus.NotAttempted,
                CommitRetentionRecoveryObservationStatus.NotObserved,
                null,
                "reference-inspection-failed",
                false);
        }
        if (!string.Equals(beforeObjectId, approval.ExpectedObjectId, StringComparison.Ordinal))
        {
            return new(
                beforeStatus,
                beforeObjectId,
                CommitRetentionRecoveryDeleteStatus.NotAttempted,
                beforeStatus,
                beforeObjectId,
                "reference-moved",
                false);
        }

        var deletion = await git.DeleteReferenceIfMatchesAsync(
            repositoryRoot,
            approval.ReferenceName,
            approval.ExpectedObjectId,
            cancellationToken);
        var after = await git.InspectReferenceAsync(
            repositoryRoot,
            approval.ReferenceName,
            CancellationToken.None);
        var afterStatus = Map(after.Status);
        var afterObjectId = NormalizeObjectId(after.ObjectId);
        var deleteStatus = Map(deletion.Status);
        if (after.Status == GitInspectionStatus.Missing)
        {
            return new(
                beforeStatus,
                beforeObjectId,
                deleteStatus,
                afterStatus,
                null,
                "reference-deleted",
                true);
        }
        if (after.Status == GitInspectionStatus.Found &&
            !string.Equals(afterObjectId, approval.ExpectedObjectId, StringComparison.Ordinal))
        {
            return new(
                beforeStatus,
                beforeObjectId,
                deleteStatus,
                afterStatus,
                afterObjectId,
                "reference-moved",
                false);
        }

        var outcome = deletion.Status switch
        {
            GitReferenceUpdateStatus.Conflict => "delete-conflict",
            GitReferenceUpdateStatus.Failed => "delete-command-failed",
            GitReferenceUpdateStatus.Indeterminate => "delete-outcome-indeterminate",
            _ => "delete-outcome-unverified"
        };
        return new(
            beforeStatus,
            beforeObjectId,
            deleteStatus,
            afterStatus,
            afterObjectId,
            outcome,
            false);
    }

    internal static bool TryParse(
        IReadOnlyList<string> args,
        out CommitRetentionRecoveryOptions options,
        out string error)
    {
        options = default!;
        error = string.Empty;
        if (args.Count == 1 && string.Equals(args[0], "--help", StringComparison.Ordinal))
        {
            options = new(true, false, null, null, null, null, null, null, null, null);
            return true;
        }

        var apply = false;
        string? repositoryRoot = null;
        string? approvalPath = null;
        string? approvalSha256 = null;
        string? freezeEvidencePath = null;
        string? drainEvidencePath = null;
        string? fenceEvidencePath = null;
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
                case "--repository-root":
                    if (repositoryRoot is not null || !TryReadAbsolutePath(args, ref index, out repositoryRoot))
                        return Fail("--repository-root must be specified exactly once with an absolute path.", out options, out error);
                    break;
                case "--approval-envelope":
                    if (approvalPath is not null || !TryReadAbsolutePath(args, ref index, out approvalPath))
                        return Fail("--approval-envelope must be specified exactly once with an absolute path.", out options, out error);
                    break;
                case "--approval-envelope-sha256":
                    if (approvalSha256 is not null || !TryReadValue(args, ref index, out approvalSha256) ||
                        !CommitRetentionRecoveryProtocol.IsLowercaseSha256(approvalSha256))
                        return Fail("--approval-envelope-sha256 must be lowercase SHA-256.", out options, out error);
                    break;
                case "--admission-freeze-evidence":
                    if (freezeEvidencePath is not null || !TryReadAbsolutePath(args, ref index, out freezeEvidencePath))
                        return Fail("--admission-freeze-evidence must be an absolute path.", out options, out error);
                    break;
                case "--worker-drain-evidence":
                    if (drainEvidencePath is not null || !TryReadAbsolutePath(args, ref index, out drainEvidencePath))
                        return Fail("--worker-drain-evidence must be an absolute path.", out options, out error);
                    break;
                case "--worker-fence-evidence":
                    if (fenceEvidencePath is not null || !TryReadAbsolutePath(args, ref index, out fenceEvidencePath))
                        return Fail("--worker-fence-evidence must be an absolute path.", out options, out error);
                    break;
                case "--publisher-attestation":
                    if (publisherAttestationPath is not null || !TryReadAbsolutePath(args, ref index, out publisherAttestationPath))
                        return Fail("--publisher-attestation must be specified at most once with an absolute path.", out options, out error);
                    break;
                case "--evidence":
                    if (evidencePath is not null || !TryReadAbsolutePath(args, ref index, out evidencePath))
                        return Fail("--evidence must be specified at most once with an absolute path.", out options, out error);
                    break;
                default:
                    return Fail($"Unknown option: {args[index]}", out options, out error);
            }
        }

        if (repositoryRoot is null || approvalPath is null || approvalSha256 is null ||
            freezeEvidencePath is null || drainEvidencePath is null || fenceEvidencePath is null)
        {
            return Fail(
                "--repository-root, approval envelope/digest, and all freeze/drain/fence evidence paths are required.",
                out options,
                out error);
        }
        if (apply && publisherAttestationPath is null)
            return Fail("--publisher-attestation is required with --apply.", out options, out error);
        if (apply && evidencePath is null)
            return Fail("--evidence is required with --apply.", out options, out error);

        options = new(
            false,
            apply,
            repositoryRoot,
            approvalPath,
            approvalSha256,
            freezeEvidencePath,
            drainEvidencePath,
            fenceEvidencePath,
            publisherAttestationPath,
            evidencePath);
        return true;
    }

    private static string ValidateRepositoryRoot(string path, bool requireExisting)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new RecoveryInputException(RecoveryInputFailureKind.Source, "RepositoryRootNotAbsolute");
        var full = Path.GetFullPath(path);
        var canonical = Path.TrimEndingDirectorySeparator(full);
        if (!PathEquals(path, canonical))
            throw new RecoveryInputException(RecoveryInputFailureKind.Source, "RepositoryRootNotCanonical");
        if (requireExisting && !Directory.Exists(canonical))
            throw new RecoveryInputException(RecoveryInputFailureKind.Source, "RepositoryRootMissing");
        return canonical;
    }

    private static void VerifyEvidenceHash(
        string path,
        string expectedSha256,
        string mismatchCode,
        CancellationToken cancellationToken)
    {
        var bytes = CommitRetentionRecoveryFileSafety.ReadStableRegularFile(
            path,
            CommitRetentionRecoveryProtocol.MaximumInputBytes,
            cancellationToken);
        var observed = CommitRetentionRecoveryProtocol.ComputeSha256Hex(bytes);
        if (!string.Equals(observed, expectedSha256, StringComparison.Ordinal))
            throw new RecoveryInputException(RecoveryInputFailureKind.Conflict, mismatchCode);
    }

    private static CommitRetentionRecoveryEvidence CreateEvidence(
        CommitRetentionRecoveryApprovalDocument approvalDocument,
        CommitRetentionRecoveryDatabaseResult result) => new(
            CommitRetentionRecoveryProtocol.EvidenceSchemaVersion,
            approvalDocument.Sha256,
            result.RecoveryId,
            result.RetentionId,
            approvalDocument.Approval.RepositoryIdentity,
            approvalDocument.Approval.ReferenceName,
            approvalDocument.Approval.ExpectedObjectId,
            result.WasRecorded,
            result.ResultingRevision,
            result.ResultingStatus,
            result.RecordedAt,
            result.Observation.BeforeStatus,
            result.Observation.BeforeObjectId,
            result.Observation.DeleteStatus,
            result.Observation.AfterStatus,
            result.Observation.AfterObjectId,
            result.Observation.OutcomeCode,
            result.Observation.Completed);

    private static CommitRetentionRecoveryObservationStatus Map(GitInspectionStatus status) =>
        status switch
        {
            GitInspectionStatus.Found => CommitRetentionRecoveryObservationStatus.Found,
            GitInspectionStatus.Missing => CommitRetentionRecoveryObservationStatus.Missing,
            _ => CommitRetentionRecoveryObservationStatus.Failed
        };

    private static CommitRetentionRecoveryDeleteStatus Map(GitReferenceUpdateStatus status) =>
        status switch
        {
            GitReferenceUpdateStatus.Updated => CommitRetentionRecoveryDeleteStatus.Updated,
            GitReferenceUpdateStatus.AlreadyUpdated => CommitRetentionRecoveryDeleteStatus.AlreadyUpdated,
            GitReferenceUpdateStatus.Conflict => CommitRetentionRecoveryDeleteStatus.Conflict,
            GitReferenceUpdateStatus.Failed => CommitRetentionRecoveryDeleteStatus.Failed,
            _ => CommitRetentionRecoveryDeleteStatus.Indeterminate
        };

    private static string? NormalizeObjectId(string? objectId) =>
        CommitRetentionRecoveryProtocol.IsLowercaseHex(objectId?.ToLowerInvariant(), 40, 64)
            ? objectId!.ToLowerInvariant()
            : null;

    private static bool IsConflictOutcome(string outcomeCode) =>
        outcomeCode is "reference-moved" or "delete-conflict";

    private static async Task<int> WriteInputFailureAsync(
        RecoveryInputException exception,
        TextWriter error)
    {
        var prefix = exception.FailureKind == RecoveryInputFailureKind.Conflict
            ? "conflict_error"
            : "source_error";
        await error.WriteLineAsync($"{prefix}: {exception.Code}");
        return exception.FailureKind == RecoveryInputFailureKind.Conflict
            ? ConflictExitCode
            : SourceExitCode;
    }

    private static byte[] WriteDryRunPlan(
        CommitRetentionRecoveryApprovalDocument approvalDocument,
        CommitRetentionRecoveryPublisherDecision publisherDecision) =>
        WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("mode", "dry-run");
            writer.WriteBoolean("databaseCalled", false);
            writer.WriteBoolean("gitCalled", false);
            writer.WriteBoolean("applyAuthorized", publisherDecision.IsAuthorized);
            writer.WriteString("publisherPolicy", publisherDecision.Code);
            writer.WriteString("approvalEnvelopeSha256", approvalDocument.Sha256);
            writer.WriteString("recoveryId", approvalDocument.Approval.RecoveryId.ToString("D"));
            writer.WriteString("retentionId", approvalDocument.Approval.RetentionId.ToString("D"));
            writer.WriteNumber("expectedRevision", approvalDocument.Approval.ExpectedRevision);
            writer.WriteString("repositoryIdentity", approvalDocument.Approval.RepositoryIdentity);
            writer.WriteString("referenceName", approvalDocument.Approval.ReferenceName);
            writer.WriteString("expectedObjectId", approvalDocument.Approval.ExpectedObjectId);
            writer.WriteNumber(
                "expectedAdmissionControlVersion",
                approvalDocument.Approval.ExpectedAdmissionControlVersion);
            writer.WriteString("getStoredProcedure", CommitRetentionRecoveryProtocol.GetStoredProcedureName);
            writer.WriteString("recordStoredProcedure", CommitRetentionRecoveryProtocol.RecordStoredProcedureName);
            writer.WriteEndObject();
        });

    private static byte[] WriteApplyResult(
        CommitRetentionRecoveryApprovalDocument approvalDocument,
        CommitRetentionRecoveryDatabaseResult result) =>
        WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("mode", "apply");
            writer.WriteBoolean("databaseCalled", true);
            writer.WriteBoolean("wasRecorded", result.WasRecorded);
            writer.WriteString("status", result.Observation.Completed ? "completed" : "manual-recovery-retained");
            writer.WriteString("approvalEnvelopeSha256", approvalDocument.Sha256);
            writer.WriteString("recoveryId", result.RecoveryId.ToString("D"));
            writer.WriteString("retentionId", result.RetentionId.ToString("D"));
            writer.WriteNumber("resultingRevision", result.ResultingRevision);
            writer.WriteNumber("resultingStatus", result.ResultingStatus);
            writer.WriteString("outcomeCode", result.Observation.OutcomeCode);
            writer.WriteString("recordedAt", CommitRetentionRecoveryProtocol.FormatTimestamp(result.RecordedAt));
            writer.WriteBoolean("evidencePublished", true);
            writer.WriteEndObject();
        });

    private static byte[] WriteJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            write(writer);
        return buffer.WrittenSpan.ToArray();
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("Production CommitRetention ManualRecovery utility (dry-run by default)");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Usage:");
        await writer.WriteLineAsync("  dotnet run --project tools/CodingAgent.CommitRetentionRecovery --");
        await writer.WriteLineAsync("    --repository-root <absolute-canonical-repository-root>");
        await writer.WriteLineAsync("    --approval-envelope <absolute-canonical-json-path>");
        await writer.WriteLineAsync("    --approval-envelope-sha256 <lowercase-sha256>");
        await writer.WriteLineAsync("    --admission-freeze-evidence <absolute-path>");
        await writer.WriteLineAsync("    --worker-drain-evidence <absolute-path>");
        await writer.WriteLineAsync("    --worker-fence-evidence <absolute-path>");
        await writer.WriteLineAsync("    [--publisher-attestation <absolute-canonical-json-path>]");
        await writer.WriteLineAsync("    [--apply --evidence <absolute-new-json-path>]");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Dry-run reads no connection string and performs no Git command.");
        await writer.WriteLineAsync("Apply accepts only a protected workflow publisher and a dedicated operator connection string.");
        await writer.WriteLineAsync("Exit codes: 0 completed/idempotent, 2 usage, 3 source/unverified, 4 conflict, 5 policy, 6 database, 7 publication.");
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
        out CommitRetentionRecoveryOptions options,
        out string error)
    {
        options = default!;
        error = message;
        return false;
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
