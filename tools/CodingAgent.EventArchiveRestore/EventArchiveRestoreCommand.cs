using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodingAgent.EventArchive;

namespace CodingAgent.EventArchiveRestore;

public static partial class EventArchiveRestoreCommand
{
    public const int SuccessExitCode = 0;
    public const int UsageErrorExitCode = 2;
    public const int IntegrityFailureExitCode = 3;
    public const int ReadWriteFailureExitCode = 4;
    public const string DefaultArchiveKeyEnvironmentVariable = "CODING_AGENT_EVENT_ARCHIVE_KEY";
    public const string DefaultEvidenceKeyEnvironmentVariable =
        "CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY";
    public const string DefaultConnectionStringEnvironmentVariable = "ConnectionStrings__CodingAgent";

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

        byte[]? archiveKey = null;
        byte[]? evidenceKey = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            evidenceKey = EventArchiveRestoreCrypto.LoadKey(
                options.EvidenceKeyEnvironmentVariable,
                "restore evidence authentication");
            if (options.Operation == EventArchiveRestoreOperation.VerifyEvidence)
            {
                var report = await EventArchiveRestoreEvidenceManager.VerifyAsync(
                    options,
                    evidenceKey,
                    timeout.Token);
                await WriteEvidenceCheckAsync(report, options.Json, output);
                return report.IsClean ? SuccessExitCode : IntegrityFailureExitCode;
            }

            ValidateOperationPaths(options);
            var runtimePolicy = await EventArchiveRestoreRuntimePolicyManager.ReadAsync(
                options.RuntimePolicyPath!,
                timeout.Token);
            var runtimeObservation =
                await EventArchiveRestoreRuntimeObservationManager.ReadVerifiedAsync(
                    options.RuntimeObservationEnvelopePath!,
                    options.RuntimeObservationTrustBundlePath!,
                    options.RuntimeObservationTrustBundleSha256!,
                    options.RuntimeObservationMinimumSequence,
                    options.RuntimeObservationMinimumTrustBundleSequence,
                    runtimePolicy,
                    DateTimeOffset.UtcNow,
                    timeout.Token);
            archiveKey = EventArchiveRestoreCrypto.LoadKey(
                options.ArchiveKeyEnvironmentVariable,
                "archive encryption");
            if (CryptographicOperations.FixedTimeEquals(archiveKey, evidenceKey))
            {
                throw new EventArchiveIntegrityException(
                    "Archive encryption and restore evidence must use different key material.");
            }

            var evidence = options.Operation == EventArchiveRestoreOperation.Restore
                ? await RestoreAsync(
                    options,
                    archiveKey,
                    evidenceKey,
                    runtimePolicy,
                    runtimeObservation,
                    timeout.Token)
                : await RecoverEvidenceAsync(
                    options,
                    archiveKey,
                    evidenceKey,
                    runtimePolicy,
                    runtimeObservation,
                    timeout.Token);
            await WriteRestoreResultAsync(evidence, options.Json, output);
            return SuccessExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Event archive restore was cancelled.");
            return ReadWriteFailureExitCode;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("Event archive restore exceeded its configured timeout.");
            return ReadWriteFailureExitCode;
        }
        catch (Exception exception) when (exception is EventArchiveIntegrityException or
            EventArchiveAuthenticationException)
        {
            await error.WriteLineAsync($"Event archive restore integrity check failed: {exception.Message}");
            return IntegrityFailureExitCode;
        }
        catch (Exception exception) when (exception is EventArchiveReadWriteException or
            IOException or UnauthorizedAccessException or JsonException or CryptographicException or
            InvalidOperationException or ArgumentException)
        {
            await error.WriteLineAsync($"Event archive restore failed: {exception.Message}");
            return ReadWriteFailureExitCode;
        }
        finally
        {
            if (archiveKey is not null) CryptographicOperations.ZeroMemory(archiveKey);
            if (evidenceKey is not null) CryptographicOperations.ZeroMemory(evidenceKey);
        }
    }

    private static async Task<EventArchiveRestoreEvidence> RestoreAsync(
        EventArchiveRestoreOptions options,
        byte[] archiveKey,
        byte[] evidenceKey,
        EventArchiveRestoreRuntimePolicy runtimePolicy,
        EventArchiveRestoreRuntimeObservation runtimeObservation,
        CancellationToken cancellationToken)
    {
        var restoreId = Guid.NewGuid();
        var startedAtUtc = DateTimeOffset.UtcNow;
        var (preflight, expected, expectedSemantic) = await ReadAndVerifyArchiveAsync(
            options,
            archiveKey,
            evidenceKey,
            cancellationToken);

        await using var target = CreateTarget(options, evidenceKey);
        await target.InitializeAsync(expected.Manifest, cancellationToken);
        var reader = new EventArchiveRestoreArchiveReader(
            options,
            archiveKey,
            evidenceKey,
            preflight);
        var writePass = await reader.ReadAsync(target.WriteAsync, cancellationToken);
        EnsurePassesMatch(expected, writePass, evidenceKey);
        var writeSemantic = EventArchiveRestoreCrypto.ComputeSemanticAggregate(
            evidenceKey,
            writePass.SemanticEntries);
        if (!EventArchiveCrypto.FixedTimeEqualsHex(expectedSemantic, writeSemantic))
            throw new EventArchiveIntegrityException("The archive semantic content changed during the write pass.");

        var preCommitReadback = await target.ReadBackAsync(evidenceKey, cancellationToken);
        var preCommitSemantic = EnsureTargetReadbackMatches(
            expected,
            expectedSemantic,
            preCommitReadback,
            evidenceKey,
            "pre-commit");

        var subject = CreateSubject(expected);
        var targetEvidence = CreateTargetEvidence(target);
        var execution = CreateExecution(target, expected, expectedSemantic, preCommitSemantic);
        var integrity = CreateCleanIntegrity();
        var limitations = CreateLimitations(target.Provider);
        await EventArchiveRestoreRuntimePolicyManager.EnsureStableAsync(
            options.RuntimePolicyPath!,
            runtimePolicy,
            cancellationToken);
        await EnsureRuntimeObservationStableAsync(
            options,
            runtimePolicy,
            runtimeObservation,
            cancellationToken);
        var preparedReceipt = await EventArchiveRestorePreparedReceiptManager.WriteAsync(
            options,
            new EventArchiveRestorePreparedReceiptUnsigned(
                EventArchiveRestorePreparedReceiptManager.SchemaVersion,
                restoreId,
                startedAtUtc,
                DateTimeOffset.UtcNow,
                subject,
                targetEvidence,
                execution,
                preflight.Report,
                integrity,
                limitations,
                runtimePolicy,
                runtimeObservation),
            evidenceKey,
            cancellationToken);

        await target.CommitAsync(cancellationToken);
        var targetCommittedAtUtc = DateTimeOffset.UtcNow;
        var postCommitReadback = await ReadCommittedTargetAsync(
            options,
            target,
            expected.Manifest,
            evidenceKey,
            cancellationToken);
        var postCommitSemantic = EnsureTargetReadbackMatches(
            expected,
            expectedSemantic,
            postCommitReadback,
            evidenceKey,
            "post-commit");
        if (!EventArchiveCrypto.FixedTimeEqualsHex(preCommitSemantic, postCommitSemantic))
            throw new EventArchiveIntegrityException("The committed restore target changed after pre-commit readback.");
        var postCommitTargetVerifiedAtUtc = DateTimeOffset.UtcNow;
        await EventArchiveRestoreRuntimePolicyManager.EnsureStableAsync(
            options.RuntimePolicyPath!,
            runtimePolicy,
            cancellationToken);
        await EnsureRuntimeObservationStableAsync(
            options,
            runtimePolicy,
            runtimeObservation,
            cancellationToken);

        var unsigned = new EventArchiveRestoreEvidenceUnsigned(
            EventArchiveRestoreEvidenceManager.SchemaVersion,
            restoreId,
            startedAtUtc,
            targetCommittedAtUtc,
            subject,
            targetEvidence,
            execution,
            preflight.Report,
            integrity,
            limitations,
            new EventArchiveRestorePublication(
                EventArchiveRestoreEvidenceManager.DirectPublicationMode,
                EventArchiveRestorePreparedReceiptManager.SchemaVersion,
                preparedReceipt.FileSha256,
                PreparedReceiptAuthenticationValid: true,
                targetCommittedAtUtc,
                postCommitTargetVerifiedAtUtc,
                EvidencePublishedAtUtc: DateTimeOffset.UtcNow,
                RecoveryCommandReadOnly: false,
                PublicationRuntimePolicy: runtimePolicy,
                RuntimePolicyReadPasses: 3,
                RuntimePolicyStableAcrossPasses: true,
                PublicationRuntimeObservation: runtimeObservation,
                RuntimeObservationReadPasses: 3,
                RuntimeObservationStableAcrossPasses: true),
            runtimePolicy,
            runtimeObservation);
        return await EventArchiveRestoreEvidenceManager.WriteAsync(
            options,
            unsigned,
            evidenceKey,
            cancellationToken);
    }

    private static async Task<EventArchiveRestoreEvidence> RecoverEvidenceAsync(
        EventArchiveRestoreOptions options,
        byte[] archiveKey,
        byte[] evidenceKey,
        EventArchiveRestoreRuntimePolicy publicationRuntimePolicy,
        EventArchiveRestoreRuntimeObservation publicationRuntimeObservation,
        CancellationToken cancellationToken)
    {
        var prepared = await EventArchiveRestorePreparedReceiptManager.ReadVerifiedAsync(
            options,
            evidenceKey,
            cancellationToken);
        var receipt = prepared.Receipt;
        if (!string.Equals(
                receipt.SchemaVersion,
                EventArchiveRestorePreparedReceiptManager.SchemaVersion,
                StringComparison.Ordinal) ||
            !EventArchiveRestoreRuntimePolicyManager.Validate(receipt.RuntimePolicy) ||
            !EventArchiveRestoreRuntimeObservationManager.BindsPolicy(
                receipt.RuntimeObservation,
                receipt.RuntimePolicy))
        {
            throw new EventArchiveIntegrityException(
                "Evidence recovery requires a runtime-observation-bound v3 prepared receipt; legacy receipts remain verify-only.");
        }
        var (preflight, expected, expectedSemantic) = await ReadAndVerifyArchiveAsync(
            options,
            archiveKey,
            evidenceKey,
            cancellationToken);
        _ = preflight;
        EnsureArchiveMatchesPreparedReceipt(expected, expectedSemantic, receipt);

        await using var target = CreateTarget(options, evidenceKey);
        EnsureTargetMatchesPreparedReceipt(target, receipt);
        var committedReadback = await ReadCommittedTargetAsync(
            options,
            target,
            expected.Manifest,
            evidenceKey,
            cancellationToken);
        var committedSemantic = EnsureTargetReadbackMatches(
            expected,
            expectedSemantic,
            committedReadback,
            evidenceKey,
            "recovery");
        if (!EventArchiveCrypto.FixedTimeEqualsHex(
                receipt.Execution.RestoredSemanticHmacSha256,
                committedSemantic))
        {
            throw new EventArchiveIntegrityException(
                "The committed restore target does not match the authenticated prepared receipt.");
        }
        var postCommitTargetVerifiedAtUtc = DateTimeOffset.UtcNow;
        await EventArchiveRestoreRuntimePolicyManager.EnsureStableAsync(
            options.RuntimePolicyPath!,
            publicationRuntimePolicy,
            cancellationToken);
        await EnsureRuntimeObservationStableAsync(
            options,
            publicationRuntimePolicy,
            publicationRuntimeObservation,
            cancellationToken);

        var unsigned = new EventArchiveRestoreEvidenceUnsigned(
            EventArchiveRestoreEvidenceManager.SchemaVersion,
            receipt.RestoreId,
            receipt.StartedAtUtc,
            postCommitTargetVerifiedAtUtc,
            receipt.Subject,
            receipt.Target,
            receipt.Execution,
            receipt.PreflightVerification,
            receipt.Integrity,
            receipt.Limitations,
            new EventArchiveRestorePublication(
                EventArchiveRestoreEvidenceManager.RecoveredPublicationMode,
                EventArchiveRestorePreparedReceiptManager.SchemaVersion,
                prepared.FileSha256,
                PreparedReceiptAuthenticationValid: true,
                TargetCommittedAtUtc: null,
                postCommitTargetVerifiedAtUtc,
                EvidencePublishedAtUtc: DateTimeOffset.UtcNow,
                RecoveryCommandReadOnly: true,
                PublicationRuntimePolicy: publicationRuntimePolicy,
                RuntimePolicyReadPasses: 2,
                RuntimePolicyStableAcrossPasses: true,
                PublicationRuntimeObservation: publicationRuntimeObservation,
                RuntimeObservationReadPasses: 2,
                RuntimeObservationStableAcrossPasses: true),
            receipt.RuntimePolicy!,
            receipt.RuntimeObservation!);
        return await EventArchiveRestoreEvidenceManager.WriteAsync(
            options,
            unsigned,
            evidenceKey,
            cancellationToken);
    }

    private static async Task<(
        EventArchiveVerificationResult Preflight,
        EventArchiveRestoreArchivePassResult Expected,
        string ExpectedSemantic)> ReadAndVerifyArchiveAsync(
        EventArchiveRestoreOptions options,
        byte[] archiveKey,
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        var preflight = await EventArchiveVerifier.VerifyDetailedAsync(
            CreateArchiveVerificationOptions(options),
            archiveKey,
            cancellationToken);
        if (!preflight.Report.Integrity.IsClean)
            throw new EventArchiveIntegrityException("The full archive preflight verification is not clean.");

        var reader = new EventArchiveRestoreArchiveReader(
            options,
            archiveKey,
            evidenceKey,
            preflight);
        var expected = await reader.ReadAsync(consumer: null, cancellationToken);
        var expectedSemantic = EventArchiveRestoreCrypto.ComputeSemanticAggregate(
            evidenceKey,
            expected.SemanticEntries);
        return (preflight, expected, expectedSemantic);
    }

    private static IEventArchiveRestoreTarget CreateTarget(
        EventArchiveRestoreOptions options,
        byte[] evidenceKey)
    {
        if (options.TargetProvider == EventArchiveRestoreTargetProvider.File)
        {
            return new FileEventArchiveRestoreTarget(
                options.TargetPath!,
                options.MaxSnapshotBytes,
                evidenceKey);
        }

        var connectionString = Environment.GetEnvironmentVariable(
            options.ConnectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new EventArchiveReadWriteException(
                $"Environment variable {options.ConnectionStringEnvironmentVariable} is missing or empty.");
        }
        var marker = Environment.GetEnvironmentVariable(
            options.TargetMarkerSha256EnvironmentVariable!);
        if (string.IsNullOrWhiteSpace(marker) || !UpperSha256Regex().IsMatch(marker))
        {
            throw new EventArchiveReadWriteException(
                $"Environment variable {options.TargetMarkerSha256EnvironmentVariable} must contain one uppercase SHA-256 digest.");
        }
        return new SqlServerEventArchiveRestoreTarget(
            connectionString,
            options.ExpectedDatabase!,
            marker,
            options.TimeoutSeconds,
            options.MaxJobs,
            options.MaxEventsPerJob,
            options.Operation == EventArchiveRestoreOperation.RecoverEvidence,
            evidenceKey);
    }

    private static Task<EventArchiveRestoreTargetReadback> ReadCommittedTargetAsync(
        EventArchiveRestoreOptions options,
        IEventArchiveRestoreTarget target,
        EventArchiveManifest manifest,
        byte[] evidenceKey,
        CancellationToken cancellationToken) =>
        target switch
        {
            FileEventArchiveRestoreTarget => FileEventArchiveRestoreTarget.ReadCommittedAsync(
                options.TargetPath!,
                options.MaxSnapshotBytes,
                manifest.Content.Jobs,
                evidenceKey,
                cancellationToken),
            SqlServerEventArchiveRestoreTarget sqlTarget => sqlTarget.ReadCommittedAsync(
                manifest,
                evidenceKey,
                cancellationToken),
            _ => throw new InvalidOperationException("The restore target provider is unsupported.")
        };

    private static EventArchiveOptions CreateArchiveVerificationOptions(
        EventArchiveRestoreOptions options) =>
        new(
            EventArchiveOperation.Verify,
            EventArchiveProvider.File,
            SourcePath: null,
            options.ConnectionStringEnvironmentVariable,
            PlanPath: null,
            options.ArchivePath,
            options.ArchiveKeyEnvironmentVariable,
            FromUtc: null,
            CutoffUtc: null,
            MaxPlanAgeHours: 24,
            options.MaxJobs,
            PageSize: Math.Min(options.MaxJobs, 250),
            options.MaxEventsPerJob,
            options.MaxSnapshotBytes,
            options.TimeoutSeconds,
            options.Json);

    private static EventArchiveRestoreSubject CreateSubject(
        EventArchiveRestoreArchivePassResult expected) =>
        new(
            expected.Manifest.ArchiveId,
            expected.Manifest.SchemaVersion,
            expected.ManifestSha256,
            expected.ArchiveContentTreeSha256,
            expected.ArchiveContentTreeEntries,
            expected.Manifest.Encryption.KeyId);

    private static EventArchiveRestoreTarget CreateTargetEvidence(
        IEventArchiveRestoreTarget target) =>
        new(
            target.Provider.ToString(),
            target.IdentityHmacSha256,
            target.IntentMarkerSha256,
            InitiallyEmpty: true,
            ExistingRowsMutationEnabled: false,
            SchemaMutationEnabled: false);

    private static EventArchiveRestoreExecution CreateExecution(
        IEventArchiveRestoreTarget target,
        EventArchiveRestoreArchivePassResult expected,
        string expectedSemantic,
        string restoredSemantic) =>
        new(
            ArchiveReadOnly: true,
            SourceMutationEnabled: false,
            TargetMutationEnabled: true,
            target.Transactional,
            target.AtomicPublish,
            FullArchiveReadPasses: 3,
            expected.Jobs,
            expected.Events,
            expectedSemantic,
            restoredSemantic);

    private static EventArchiveRestoreIntegrity CreateCleanIntegrity() =>
        new(
            PreflightVerificationClean: true,
            ArchiveStableAcrossPasses: true,
            TargetInitiallyEmpty: true,
            RestoredJobCountMatches: true,
            RestoredEventCountMatches: true,
            RestoredSemanticHmacMatches: true,
            IsClean: true);

    private static string EnsureTargetReadbackMatches(
        EventArchiveRestoreArchivePassResult expected,
        string expectedSemantic,
        EventArchiveRestoreTargetReadback readback,
        byte[] evidenceKey,
        string phase)
    {
        var restoredSemantic = EventArchiveRestoreCrypto.ComputeSemanticAggregate(
            evidenceKey,
            readback.SemanticEntries);
        if (readback.Jobs != expected.Jobs ||
            readback.Events != expected.Events ||
            !EventArchiveCrypto.FixedTimeEqualsHex(expectedSemantic, restoredSemantic))
        {
            throw new EventArchiveIntegrityException(
                $"The restore target {phase} semantic readback does not match the archive.");
        }
        return restoredSemantic;
    }

    private static void EnsureArchiveMatchesPreparedReceipt(
        EventArchiveRestoreArchivePassResult expected,
        string expectedSemantic,
        EventArchiveRestorePreparedReceipt receipt)
    {
        var subject = CreateSubject(expected);
        if (subject.ArchiveId != receipt.Subject.ArchiveId ||
            !string.Equals(
                subject.ManifestSchemaVersion,
                receipt.Subject.ManifestSchemaVersion,
                StringComparison.Ordinal) ||
            !EventArchiveCrypto.FixedTimeEqualsHex(
                subject.ManifestSha256,
                receipt.Subject.ManifestSha256) ||
            !EventArchiveCrypto.FixedTimeEqualsHex(
                subject.ArchiveContentTreeSha256,
                receipt.Subject.ArchiveContentTreeSha256) ||
            subject.ArchiveContentTreeEntries != receipt.Subject.ArchiveContentTreeEntries ||
            !EventArchiveCrypto.FixedTimeEqualsHex(
                subject.ArchiveKeyId,
                receipt.Subject.ArchiveKeyId) ||
            expected.Jobs != receipt.Execution.Jobs ||
            expected.Events != receipt.Execution.Events ||
            !EventArchiveCrypto.FixedTimeEqualsHex(
                expectedSemantic,
                receipt.Execution.ExpectedSemanticHmacSha256))
        {
            throw new EventArchiveIntegrityException(
                "The current archive does not match the authenticated prepared receipt.");
        }
    }

    private static void EnsureTargetMatchesPreparedReceipt(
        IEventArchiveRestoreTarget target,
        EventArchiveRestorePreparedReceipt receipt)
    {
        var current = CreateTargetEvidence(target);
        if (!string.Equals(current.Provider, receipt.Target.Provider, StringComparison.Ordinal) ||
            !EventArchiveCrypto.FixedTimeEqualsHex(
                current.IdentityHmacSha256,
                receipt.Target.IdentityHmacSha256) ||
            !EventArchiveCrypto.FixedTimeEqualsHex(
                current.IntentMarkerSha256,
                receipt.Target.IntentMarkerSha256) ||
            current.InitiallyEmpty != receipt.Target.InitiallyEmpty ||
            current.ExistingRowsMutationEnabled != receipt.Target.ExistingRowsMutationEnabled ||
            current.SchemaMutationEnabled != receipt.Target.SchemaMutationEnabled ||
            target.Transactional != receipt.Execution.Transactional ||
            target.AtomicPublish != receipt.Execution.AtomicPublish)
        {
            throw new EventArchiveIntegrityException(
                "The configured restore target does not match the authenticated prepared receipt.");
        }
    }

    private static void EnsurePassesMatch(
        EventArchiveRestoreArchivePassResult expected,
        EventArchiveRestoreArchivePassResult actual,
        byte[] evidenceKey)
    {
        if (expected.Manifest.ArchiveId != actual.Manifest.ArchiveId ||
            !EventArchiveCrypto.FixedTimeEqualsHex(expected.ManifestSha256, actual.ManifestSha256) ||
            !EventArchiveCrypto.FixedTimeEqualsHex(
                expected.ArchiveContentTreeSha256,
                actual.ArchiveContentTreeSha256) ||
            expected.ArchiveContentTreeEntries != actual.ArchiveContentTreeEntries ||
            expected.Jobs != actual.Jobs || expected.Events != actual.Events)
        {
            throw new EventArchiveIntegrityException("The archive changed between restore passes.");
        }
        var expectedSemantic = EventArchiveRestoreCrypto.ComputeSemanticAggregate(
            evidenceKey,
            expected.SemanticEntries);
        var actualSemantic = EventArchiveRestoreCrypto.ComputeSemanticAggregate(
            evidenceKey,
            actual.SemanticEntries);
        if (!EventArchiveCrypto.FixedTimeEqualsHex(expectedSemantic, actualSemantic))
            throw new EventArchiveIntegrityException("The archive semantic content changed between restore passes.");
    }

    private static IReadOnlyList<string> CreateLimitations(
        EventArchiveRestoreTargetProvider provider)
    {
        var common = new[]
        {
            "The authenticated prepared receipt is written before target commit and is not a success signal; receipt publication, target commit, post-commit readback, and final evidence publication are not one atomic transaction.",
            "Evidence-only recovery proves that the target matched the authenticated archive and prepared receipt at recovery readback time; it cannot prove the original commit time, absence of intermediate mutation, or uninterrupted custody.",
            "This evidence authenticates the restore process and semantic result; it does not prove external KMS/HSM custody, WORM retention, disaster-site independence, failover behavior, or production RTO/RPO.",
            "Runtime policy digests are authenticated controller/operator-supplied expectations that remained byte-stable across command reads; they are not independent measurement or enforcement proof for the image, tool artifact, sandbox, environment, egress, workload identity, or policy attestation.",
            "The runtime observation proves that a pinned organizational key signed the exact short-lived DSSE/in-toto statement and that every required check reported success; this verifier does not independently prove that the observer correctly read Kubernetes or that the cluster enforced those controls. Historical evidence verification authenticates the embedded observation binding but does not re-read the DSSE envelope, trust bundle, or current cluster state."
        };
        return provider == EventArchiveRestoreTargetProvider.File
            ?
            [
                "The target was atomically published only after complete archive verification and semantic readback, but host filesystem durability still depends on the underlying storage implementation.",
                .. common,
                "The restored File Job Store remains isolated until an operator separately reviews and activates it."
            ]
            :
            [
                "The SQL restore committed only after complete archive verification and transaction-local semantic readback; database HA, log shipping, backup policy, and failover behavior are outside this evidence.",
                .. common,
                "The SQL recovery connection must use a separately provisioned SELECT-only identity. ApplicationIntent=ReadOnly is a routing intent, not an authorization boundary; executable preflight rejects target mutation and privilege-management permissions.",
                "The SQL restore requires an empty marker-bound isolated database and leaves restored Jobs terminal, unleased, unrouted, and ineligible for execution."
            ];
    }

    private static Task EnsureRuntimeObservationStableAsync(
        EventArchiveRestoreOptions options,
        EventArchiveRestoreRuntimePolicy runtimePolicy,
        EventArchiveRestoreRuntimeObservation runtimeObservation,
        CancellationToken cancellationToken) =>
        EventArchiveRestoreRuntimeObservationManager.EnsureStableAsync(
            options.RuntimeObservationEnvelopePath!,
            options.RuntimeObservationTrustBundlePath!,
            options.RuntimeObservationTrustBundleSha256!,
            options.RuntimeObservationMinimumSequence,
            options.RuntimeObservationMinimumTrustBundleSequence,
            runtimePolicy,
            runtimeObservation,
            DateTimeOffset.UtcNow,
            cancellationToken);

    private static void ValidateOperationPaths(EventArchiveRestoreOptions options)
    {
        var archive = EventArchivePathSafety.NormalizePath(options.ArchivePath);
        var evidence = EventArchivePathSafety.NormalizePath(options.EvidencePath);
        var receipt = EventArchiveRestorePreparedReceiptManager.GetPath(options);
        var runtimePolicy = EventArchivePathSafety.NormalizePath(options.RuntimePolicyPath!);
        var runtimeObservation = EventArchivePathSafety.NormalizePath(
            options.RuntimeObservationEnvelopePath!);
        var runtimeObservationTrustBundle = EventArchivePathSafety.NormalizePath(
            options.RuntimeObservationTrustBundlePath!);
        EventArchivePathSafety.EnsureDetachedFromArchive(archive, evidence, "Restore evidence");
        EventArchivePathSafety.EnsureDetachedFromArchive(archive, receipt, "Restore prepared receipt");
        EventArchivePathSafety.EnsureDetachedFromArchive(archive, runtimePolicy, "Restore runtime policy");
        EventArchivePathSafety.EnsureDetachedFromArchive(
            archive,
            runtimeObservation,
            "Restore runtime observation");
        EventArchivePathSafety.EnsureDetachedFromArchive(
            archive,
            runtimeObservationTrustBundle,
            "Restore runtime observation trust bundle");
        EnsureExistingRegularArtifact(runtimePolicy, "restore runtime policy");
        EnsureExistingRegularArtifact(runtimeObservation, "restore runtime observation");
        EnsureExistingRegularArtifact(
            runtimeObservationTrustBundle,
            "restore runtime observation trust bundle");
        var detachedArtifacts = new[]
        {
            (Path: runtimePolicy, Name: "runtime policy"),
            (Path: runtimeObservation, Name: "runtime observation"),
            (Path: runtimeObservationTrustBundle, Name: "runtime observation trust bundle")
        };
        for (var index = 0; index < detachedArtifacts.Length; index++)
        {
            var artifact = detachedArtifacts[index];
            if (TreesOverlap(artifact.Path, evidence) || TreesOverlap(artifact.Path, receipt))
            {
                throw new EventArchiveIntegrityException(
                    $"The restore {artifact.Name} must be distinct from evidence and the prepared receipt.");
            }
            for (var otherIndex = index + 1; otherIndex < detachedArtifacts.Length; otherIndex++)
            {
                if (TreesOverlap(artifact.Path, detachedArtifacts[otherIndex].Path))
                {
                    throw new EventArchiveIntegrityException(
                        "The restore runtime policy, runtime observation, and trust bundle must be distinct files.");
                }
            }
            EventArchivePathSafety.EnsureNoReparsePoints(artifact.Path, includeLeaf: true);
        }

        var evidenceParent = Path.GetDirectoryName(evidence)
            ?? throw new EventArchiveReadWriteException("The restore evidence output has no parent directory.");
        if (options.Operation == EventArchiveRestoreOperation.Restore)
        {
            if (File.Exists(evidence) || Directory.Exists(evidence))
            {
                throw new EventArchiveIntegrityException(
                    "The restore evidence output already exists; restore never overwrites evidence.");
            }
            if (File.Exists(receipt) || Directory.Exists(receipt))
            {
                throw new EventArchiveIntegrityException(
                    "The restore prepared receipt already exists; restore refuses target mutation.");
            }
            Directory.CreateDirectory(evidenceParent);
            EventArchivePathSafety.EnsureNoReparsePoints(evidenceParent, includeLeaf: true);
        }
        else
        {
            if (File.Exists(evidence) || Directory.Exists(evidence))
            {
                throw new EventArchiveIntegrityException(
                    "The restore evidence output already exists; recovery never overwrites evidence.");
            }
            if (!File.Exists(receipt) || Directory.Exists(receipt))
            {
                throw new EventArchiveIntegrityException(
                    "Evidence recovery requires the regular prepared receipt file.");
            }
            EventArchivePathSafety.EnsureNoReparsePoints(evidenceParent, includeLeaf: true);
            EventArchivePathSafety.EnsureNoReparsePoints(receipt, includeLeaf: true);
        }

        if (options.TargetProvider != EventArchiveRestoreTargetProvider.File) return;
        var target = EventArchivePathSafety.NormalizePath(options.TargetPath!);
        if (TreesOverlap(archive, target))
            throw new EventArchiveIntegrityException("The File restore target must not overlap the archive tree.");
        if (TreesOverlap(target, evidence) || TreesOverlap(target, receipt) ||
            TreesOverlap(target, runtimePolicy) || TreesOverlap(target, runtimeObservation) ||
            TreesOverlap(target, runtimeObservationTrustBundle))
        {
            throw new EventArchiveIntegrityException(
                "The File restore target must not overlap restore evidence, the prepared receipt, runtime policy, runtime observation, or trust bundle.");
        }

        if (options.Operation == EventArchiveRestoreOperation.Restore)
        {
            if (File.Exists(target) || Directory.Exists(target))
            {
                throw new EventArchiveIntegrityException(
                    "The File restore target already exists; restore never overwrites or merges a target.");
            }
        }
        else
        {
            if (!Directory.Exists(target) || File.Exists(target))
            {
                throw new EventArchiveIntegrityException(
                    "Evidence recovery requires the existing committed File restore target directory.");
            }
            EventArchivePathSafety.EnsureNoReparsePoints(target, includeLeaf: true);
        }
    }

    private static void EnsureExistingRegularArtifact(string path, string name)
    {
        if (!File.Exists(path) || Directory.Exists(path))
        {
            throw new EventArchiveIntegrityException(
                $"The {name} must be an existing regular file.");
        }
    }

    private static bool TreesOverlap(string first, string second) =>
        EventArchivePathSafety.IsWithin(first, second) ||
        EventArchivePathSafety.IsWithin(second, first);

    private static bool TryParse(
        IReadOnlyList<string> args,
        out EventArchiveRestoreOptions options,
        out string error)
    {
        if (args.Count == 0)
        {
            return Fail(
                "An operation is required: restore, recover-evidence, or verify-evidence.",
                out options,
                out error);
        }
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            options = Defaults(EventArchiveRestoreOperation.Restore) with { ShowHelp = true };
            error = string.Empty;
            return true;
        }

        EventArchiveRestoreOperation operation;
        if (string.Equals(args[0], "restore", StringComparison.OrdinalIgnoreCase))
            operation = EventArchiveRestoreOperation.Restore;
        else if (string.Equals(args[0], "recover-evidence", StringComparison.OrdinalIgnoreCase))
            operation = EventArchiveRestoreOperation.RecoverEvidence;
        else if (string.Equals(args[0], "verify-evidence", StringComparison.OrdinalIgnoreCase))
            operation = EventArchiveRestoreOperation.VerifyEvidence;
        else
        {
            return Fail(
                "The operation must be restore, recover-evidence, or verify-evidence.",
                out options,
                out error);
        }

        string? archivePath = null;
        var archiveKeyEnvironment = DefaultArchiveKeyEnvironmentVariable;
        EventArchiveRestoreTargetProvider? provider = null;
        string? targetPath = null;
        var connectionEnvironment = DefaultConnectionStringEnvironmentVariable;
        string? expectedDatabase = null;
        string? markerEnvironment = null;
        string? evidencePath = null;
        var evidenceKeyEnvironment = DefaultEvidenceKeyEnvironmentVariable;
        string? runtimePolicyPath = null;
        string? runtimeObservationEnvelopePath = null;
        string? runtimeObservationTrustBundlePath = null;
        string? runtimeObservationTrustBundleSha256 = null;
        long runtimeObservationMinimumSequence = 0;
        long runtimeObservationMinimumTrustBundleSequence = 0;
        var maxJobs = 1000;
        var maxEventsPerJob = 1_000_000;
        var maxSnapshotBytes = 64 * 1024 * 1024;
        var timeoutSeconds = 300;
        var json = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var index = 1; index < args.Count; index++)
        {
            var argument = args[index];
            if (IsDirectSecretArgument(argument))
            {
                return Fail(
                    "Direct keys, SQL connection strings, and target markers are rejected; use environment-variable options.",
                    out options,
                    out error);
            }
            if (argument is "--json")
            {
                if (!seen.Add(argument))
                    return Fail("An option was specified more than once.", out options, out error);
                json = true;
                continue;
            }
            if (argument is "--help" or "-h")
            {
                options = Defaults(operation) with { ShowHelp = true };
                error = string.Empty;
                return true;
            }
            if (!TryReadValue(args, ref index, argument, seen, out var value, out error))
            {
                options = Defaults(operation);
                return false;
            }

            switch (argument.ToLowerInvariant())
            {
                case "--archive":
                    archivePath = value;
                    break;
                case "--key-env":
                    archiveKeyEnvironment = value;
                    break;
                case "--target-provider":
                    if (string.Equals(value, "file", StringComparison.OrdinalIgnoreCase))
                        provider = EventArchiveRestoreTargetProvider.File;
                    else if (string.Equals(value, "sqlserver", StringComparison.OrdinalIgnoreCase))
                        provider = EventArchiveRestoreTargetProvider.SqlServer;
                    else
                        return Fail("--target-provider must be file or sqlserver.", out options, out error);
                    break;
                case "--target":
                    targetPath = value;
                    break;
                case "--connection-string-env":
                    connectionEnvironment = value;
                    break;
                case "--expected-database":
                    expectedDatabase = value;
                    break;
                case "--target-marker-sha256-env":
                    markerEnvironment = value;
                    break;
                case "--evidence":
                    evidencePath = value;
                    break;
                case "--evidence-key-env":
                    evidenceKeyEnvironment = value;
                    break;
                case "--runtime-policy":
                    runtimePolicyPath = value;
                    break;
                case "--runtime-observation":
                    runtimeObservationEnvelopePath = value;
                    break;
                case "--runtime-observation-trust-bundle":
                    runtimeObservationTrustBundlePath = value;
                    break;
                case "--runtime-observation-trust-bundle-sha256":
                    if (!LowerSha256Regex().IsMatch(value))
                    {
                        return Fail(
                            "--runtime-observation-trust-bundle-sha256 must be exactly 64 lowercase hexadecimal characters.",
                            out options,
                            out error);
                    }
                    runtimeObservationTrustBundleSha256 = value;
                    break;
                case "--runtime-observation-min-sequence":
                    if (!TryParsePositiveLong(value, out runtimeObservationMinimumSequence))
                    {
                        return Fail(
                            "--runtime-observation-min-sequence must be a positive integer.",
                            out options,
                            out error);
                    }
                    break;
                case "--runtime-observation-min-trust-bundle-sequence":
                    if (!TryParsePositiveLong(value, out runtimeObservationMinimumTrustBundleSequence))
                    {
                        return Fail(
                            "--runtime-observation-min-trust-bundle-sequence must be a positive integer.",
                            out options,
                            out error);
                    }
                    break;
                case "--max-jobs":
                    if (!TryParseBoundedInt(value, 1, 100_000, out maxJobs))
                        return Fail("--max-jobs must be between 1 and 100000.", out options, out error);
                    break;
                case "--max-events-per-job":
                    if (!TryParseBoundedInt(value, 1, 10_000_000, out maxEventsPerJob))
                        return Fail("--max-events-per-job must be between 1 and 10000000.", out options, out error);
                    break;
                case "--max-snapshot-bytes":
                    if (!TryParseBoundedInt(value, 1_048_576, 536_870_912, out maxSnapshotBytes))
                    {
                        return Fail(
                            "--max-snapshot-bytes must be between 1048576 and 536870912.",
                            out options,
                            out error);
                    }
                    break;
                case "--timeout-seconds":
                    if (!TryParseBoundedInt(value, 1, 600, out timeoutSeconds))
                        return Fail("--timeout-seconds must be between 1 and 600.", out options, out error);
                    break;
                default:
                    return Fail("An unsupported argument was provided.", out options, out error);
            }
        }

        if (evidencePath is null)
            return Fail("--evidence is required.", out options, out error);
        if (!IsEnvironmentName(evidenceKeyEnvironment))
            return Fail("--evidence-key-env must be a valid environment variable name.", out options, out error);

        if (operation == EventArchiveRestoreOperation.VerifyEvidence)
        {
            if (seen.Any(item => item is not "--evidence" and not "--evidence-key-env" and
                    not "--timeout-seconds" and not "--json"))
            {
                return Fail(
                    "verify-evidence accepts only evidence, evidence-key-env, timeout-seconds, and json.",
                    out options,
                    out error);
            }
            options = Defaults(operation) with
            {
                EvidencePath = evidencePath,
                EvidenceKeyEnvironmentVariable = evidenceKeyEnvironment,
                TimeoutSeconds = timeoutSeconds,
                Json = json
            };
            error = string.Empty;
            return true;
        }

        if (archivePath is null)
            return Fail("--archive is required for restore or evidence recovery.", out options, out error);
        if (runtimePolicyPath is null)
            return Fail("--runtime-policy is required for restore or evidence recovery.", out options, out error);
        if (runtimeObservationEnvelopePath is null)
        {
            return Fail(
                "--runtime-observation is required for restore or evidence recovery.",
                out options,
                out error);
        }
        if (runtimeObservationTrustBundlePath is null)
        {
            return Fail(
                "--runtime-observation-trust-bundle is required for restore or evidence recovery.",
                out options,
                out error);
        }
        if (runtimeObservationTrustBundleSha256 is null)
        {
            return Fail(
                "--runtime-observation-trust-bundle-sha256 is required for restore or evidence recovery.",
                out options,
                out error);
        }
        if (runtimeObservationMinimumSequence <= 0)
        {
            return Fail(
                "--runtime-observation-min-sequence is required for restore or evidence recovery.",
                out options,
                out error);
        }
        if (runtimeObservationMinimumTrustBundleSequence <= 0)
        {
            return Fail(
                "--runtime-observation-min-trust-bundle-sequence is required for restore or evidence recovery.",
                out options,
                out error);
        }
        if (!IsEnvironmentName(archiveKeyEnvironment) || !IsEnvironmentName(connectionEnvironment))
        {
            return Fail(
                "Key and connection-string environment options must be valid variable names.",
                out options,
                out error);
        }
        if (string.Equals(archiveKeyEnvironment, evidenceKeyEnvironment, StringComparison.Ordinal))
        {
            return Fail(
                "Archive and restore evidence keys must use separate environment variables.",
                out options,
                out error);
        }
        if (provider is null)
            return Fail("--target-provider file|sqlserver is required.", out options, out error);

        if (provider == EventArchiveRestoreTargetProvider.File)
        {
            if (targetPath is null)
            {
                var qualifier = operation == EventArchiveRestoreOperation.Restore ? "new" : "existing";
                return Fail(
                    $"A File {OperationName(operation)} requires --target <{qualifier}-directory>.",
                    out options,
                    out error);
            }
            if (expectedDatabase is not null || markerEnvironment is not null ||
                seen.Contains("--connection-string-env"))
            {
                return Fail(
                    $"SQL target options are not valid for a File {OperationName(operation)}.",
                    out options,
                    out error);
            }
        }
        else
        {
            if (targetPath is not null)
            {
                return Fail(
                    $"A SQL Server {OperationName(operation)} does not accept --target.",
                    out options,
                    out error);
            }
            if (string.IsNullOrWhiteSpace(expectedDatabase))
            {
                return Fail(
                    $"A SQL Server {OperationName(operation)} requires --expected-database.",
                    out options,
                    out error);
            }
            if (markerEnvironment is null || !IsEnvironmentName(markerEnvironment))
            {
                return Fail(
                    $"A SQL Server {OperationName(operation)} requires a valid --target-marker-sha256-env.",
                    out options,
                    out error);
            }
        }

        options = new EventArchiveRestoreOptions(
            operation,
            archivePath,
            archiveKeyEnvironment,
            provider.Value,
            targetPath,
            connectionEnvironment,
            expectedDatabase,
            markerEnvironment,
            evidencePath,
            evidenceKeyEnvironment,
            runtimePolicyPath,
            runtimeObservationEnvelopePath,
            runtimeObservationTrustBundlePath,
            runtimeObservationTrustBundleSha256,
            runtimeObservationMinimumSequence,
            runtimeObservationMinimumTrustBundleSequence,
            maxJobs,
            maxEventsPerJob,
            maxSnapshotBytes,
            timeoutSeconds,
            json);
        error = string.Empty;
        return true;
    }

    private static string OperationName(EventArchiveRestoreOperation operation) =>
        operation == EventArchiveRestoreOperation.Restore ? "restore" : "evidence recovery";

    private static bool TryReadValue(
        IReadOnlyList<string> args,
        ref int index,
        string argument,
        HashSet<string> seen,
        out string value,
        out string error)
    {
        value = string.Empty;
        if (!argument.StartsWith("--", StringComparison.Ordinal) || !seen.Add(argument))
        {
            error = "An option is invalid or was specified more than once.";
            return false;
        }
        if (index + 1 >= args.Count || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            error = "An option is missing its required value.";
            return false;
        }
        value = args[++index];
        error = string.Empty;
        return true;
    }

    private static bool IsDirectSecretArgument(string argument) =>
        argument.StartsWith("--key=", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(argument, "--key", StringComparison.OrdinalIgnoreCase) ||
        argument.StartsWith("--evidence-key=", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(argument, "--evidence-key", StringComparison.OrdinalIgnoreCase) ||
        argument.StartsWith("--connection-string=", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(argument, "--connection-string", StringComparison.OrdinalIgnoreCase) ||
        argument.StartsWith("--target-marker-sha256=", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(argument, "--target-marker-sha256", StringComparison.OrdinalIgnoreCase);

    private static EventArchiveRestoreOptions Defaults(EventArchiveRestoreOperation operation) =>
        new(
            operation,
            ArchivePath: string.Empty,
            DefaultArchiveKeyEnvironmentVariable,
            EventArchiveRestoreTargetProvider.File,
            TargetPath: null,
            DefaultConnectionStringEnvironmentVariable,
            ExpectedDatabase: null,
            TargetMarkerSha256EnvironmentVariable: null,
            EvidencePath: string.Empty,
            DefaultEvidenceKeyEnvironmentVariable,
            RuntimePolicyPath: null,
            RuntimeObservationEnvelopePath: null,
            RuntimeObservationTrustBundlePath: null,
            RuntimeObservationTrustBundleSha256: null,
            RuntimeObservationMinimumSequence: 0,
            RuntimeObservationMinimumTrustBundleSequence: 0,
            MaxJobs: 1000,
            MaxEventsPerJob: 1_000_000,
            MaxSnapshotBytes: 64 * 1024 * 1024,
            TimeoutSeconds: 300,
            Json: false);

    private static bool Fail(
        string message,
        out EventArchiveRestoreOptions options,
        out string error)
    {
        options = Defaults(EventArchiveRestoreOperation.Restore);
        error = message;
        return false;
    }

    private static bool TryParseBoundedInt(string raw, int minimum, int maximum, out int value) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
        value >= minimum && value <= maximum;

    private static bool TryParsePositiveLong(string raw, out long value) =>
        long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;

    private static bool IsEnvironmentName(string value) => EnvironmentNameRegex().IsMatch(value);

    private static async Task WriteRestoreResultAsync(
        EventArchiveRestoreEvidence evidence,
        bool json,
        TextWriter writer)
    {
        if (json)
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(
                evidence,
                EventArchiveJson.CreatePersistenceOptions(indented: true)));
            return;
        }
        await writer.WriteLineAsync($"RestoreId: {evidence.RestoreId:D}");
        await writer.WriteLineAsync($"ArchiveId: {evidence.Subject.ArchiveId:D}");
        await writer.WriteLineAsync($"TargetProvider: {evidence.Target.Provider}");
        await writer.WriteLineAsync($"PublicationMode: {evidence.Publication?.Mode ?? "legacy"}");
        await writer.WriteLineAsync($"Jobs: {evidence.Execution.Jobs}");
        await writer.WriteLineAsync($"Events: {evidence.Execution.Events}");
        await writer.WriteLineAsync($"FullArchiveReadPasses: {evidence.Execution.FullArchiveReadPasses}");
        await writer.WriteLineAsync($"IntegrityClean: {evidence.Integrity.IsClean}");
        await writer.WriteLineAsync($"RestoreRuntimePolicyClaimsSha256: {evidence.RuntimePolicy?.ClaimsSha256 ?? "legacy"}");
        await writer.WriteLineAsync($"PublicationRuntimePolicyClaimsSha256: {evidence.Publication?.PublicationRuntimePolicy?.ClaimsSha256 ?? "legacy"}");
        await writer.WriteLineAsync($"RuntimePolicyReadPasses: {evidence.Publication?.RuntimePolicyReadPasses?.ToString(CultureInfo.InvariantCulture) ?? "legacy"}");
        await writer.WriteLineAsync($"RuntimePolicyStableAcrossPasses: {evidence.Publication?.RuntimePolicyStableAcrossPasses?.ToString() ?? "legacy"}");
        await writer.WriteLineAsync($"EvidenceAuthenticated: {evidence.Authentication.Algorithm}");
    }

    private static async Task WriteEvidenceCheckAsync(
        EventArchiveRestoreEvidenceCheckReport report,
        bool json,
        TextWriter writer)
    {
        if (json)
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(
                report,
                EventArchiveJson.CreatePersistenceOptions(indented: true)));
            return;
        }
        await writer.WriteLineAsync($"RestoreId: {report.RestoreId:D}");
        await writer.WriteLineAsync($"ArchiveId: {report.ArchiveId:D}");
        await writer.WriteLineAsync($"ReadOnly: {report.ReadOnly}");
        await writer.WriteLineAsync($"AuthenticationValid: {report.AuthenticationValid}");
        await writer.WriteLineAsync($"IntegrityClean: {report.IntegrityClean}");
        await writer.WriteLineAsync($"PreparedReceiptRequired: {report.PreparedReceiptRequired}");
        await writer.WriteLineAsync($"PreparedReceiptValid: {report.PreparedReceiptValid}");
        await writer.WriteLineAsync($"PublicationValid: {report.PublicationValid}");
        await writer.WriteLineAsync($"RuntimePolicyRequired: {report.RuntimePolicyRequired}");
        await writer.WriteLineAsync($"RuntimePolicyValid: {report.RuntimePolicyValid}");
        await writer.WriteLineAsync($"RuntimeObservationRequired: {report.RuntimeObservationRequired}");
        await writer.WriteLineAsync($"RuntimeObservationValid: {report.RuntimeObservationValid}");
        await writer.WriteLineAsync($"IsClean: {report.IsClean}");
    }

    private static async Task WriteRuntimeObservationUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("    --runtime-observation <strict-dsse-json>");
        await writer.WriteLineAsync("    --runtime-observation-trust-bundle <strict-json>");
        await writer.WriteLineAsync("    --runtime-observation-trust-bundle-sha256 <64-lowercase-hex>");
        await writer.WriteLineAsync("    --runtime-observation-min-sequence <positive-integer>");
        await writer.WriteLineAsync("    --runtime-observation-min-trust-bundle-sequence <positive-integer>");
    }

    private static async Task WriteUsageAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("CodingAgent isolated Event archive restore, evidence recovery, and evidence verifier");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Restore to a new File Job Store directory:");
        await writer.WriteLineAsync("  CodingAgent.EventArchiveRestore restore --archive <directory> --key-env <name>");
        await writer.WriteLineAsync("    --target-provider file --target <new-directory>");
        await writer.WriteLineAsync("    --evidence <new-detached.json> --evidence-key-env <separate-name>");
        await writer.WriteLineAsync("    --runtime-policy <strict-read-only-json>");
        await WriteRuntimeObservationUsageAsync(writer);
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Restore to an empty marker-bound isolated SQL Server database:");
        await writer.WriteLineAsync("  CodingAgent.EventArchiveRestore restore --archive <directory> --key-env <name>");
        await writer.WriteLineAsync("    --target-provider sqlserver --connection-string-env <name>");
        await writer.WriteLineAsync("    --expected-database <exact-name> --target-marker-sha256-env <name>");
        await writer.WriteLineAsync("    --evidence <new-detached.json> --evidence-key-env <separate-name>");
        await writer.WriteLineAsync("    --runtime-policy <strict-read-only-json>");
        await WriteRuntimeObservationUsageAsync(writer);
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Recover final evidence after target commit when only the prepared receipt remains:");
        await writer.WriteLineAsync("  CodingAgent.EventArchiveRestore recover-evidence --archive <directory> --key-env <name>");
        await writer.WriteLineAsync("    --target-provider file --target <existing-directory>");
        await writer.WriteLineAsync("    --evidence <missing-detached.json> --evidence-key-env <separate-name>");
        await writer.WriteLineAsync("    --runtime-policy <strict-read-only-json>");
        await WriteRuntimeObservationUsageAsync(writer);
        await writer.WriteLineAsync("  Use the equivalent SQL target options shown above for a committed SQL target.");
        await writer.WriteLineAsync("SQL evidence recovery must use a separately provisioned SELECT-only identity assigned only to coding_agent_event_archive_restore_recovery; ApplicationIntent=ReadOnly is only a routing intent, not an authorization boundary, and executable preflight rejects target mutation or privilege-management permissions.");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Verify authenticated restore evidence and its schema-matched sibling prepared receipt (read-only):");
        await writer.WriteLineAsync("  CodingAgent.EventArchiveRestore verify-evidence --evidence <detached.json>");
        await writer.WriteLineAsync("    --evidence-key-env <name>");
        await writer.WriteLineAsync();
        await writer.WriteLineAsync("Bounded controls: --max-jobs <1-100000> --max-events-per-job <1-10000000>");
        await writer.WriteLineAsync("  --max-snapshot-bytes <1048576-536870912> --timeout-seconds <1-600> --json");
        await writer.WriteLineAsync("Keys, target markers, and SQL connection strings are accepted only through named environment-variable inputs; direct values are rejected.");
        await writer.WriteLineAsync("Restore reads the complete archive three times, reads both the strict runtime policy and signed runtime observation three times, writes an authenticated v3 prepared receipt before commit, then requires a separate committed-target readback before publishing v4 final evidence.");
        await writer.WriteLineAsync("Evidence recovery reads its current runtime policy and signed runtime observation twice. The observation is trusted only because a pinned organizational key signed the DSSE statement; verification does not independently prove that the observer correctly read Kubernetes or that the cluster enforced the claimed controls.");
        await writer.WriteLineAsync("A prepared receipt is never a success signal. Recovery never overwrites evidence and performs no archive, target, or receipt mutation, but it cannot prove the original commit time or atomicity across detached artifacts and target publication.");
        await writer.WriteLineAsync("Neither direct nor recovered evidence proves KMS/HSM/WORM custody, HA/failover behavior, or production RTO/RPO.");
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentNameRegex();

    [GeneratedRegex("^[0-9A-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex UpperSha256Regex();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex LowerSha256Regex();
}
