using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using CodingAgent.EventArchive;
using CodingAgent.EventArchiveRestore;
using CodingAgent.EventRetention;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class EventArchiveRestoreCommandTests
{
    private static readonly DateTimeOffset OldCompletionTime =
        DateTimeOffset.Parse("2026-07-01T00:05:00Z");
    private static readonly DateTimeOffset CutoffTime =
        DateTimeOffset.Parse("2026-08-01T00:00:00Z");

    [Fact]
    public async Task FileRestore_VerifiesThreePassesPublishesAndAuthenticatesEvidence()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "restored-jobs");
        var evidencePath = Path.Combine(fixture.RootPath, "evidence", "restore.json");
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var archiveBefore = await SnapshotFileHashesAsync(fixture.ArchivePath);
            var output = new StringWriter();
            var error = new StringWriter();
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(
                    fixture,
                    targetPath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    "--json"),
                output,
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, exitCode);
            Assert.Equal(string.Empty, error.ToString());
            Assert.True(Directory.Exists(targetPath));
            Assert.True(File.Exists(evidencePath));
            var preparedReceiptPath = GetPreparedReceiptPath(evidencePath);
            Assert.True(File.Exists(preparedReceiptPath));
            Assert.Equal(archiveBefore, await SnapshotFileHashesAsync(fixture.ArchivePath));
            Assert.Empty(Directory.EnumerateDirectories(
                fixture.RootPath,
                ".coding-agent-event-archive-*",
                SearchOption.AllDirectories));

            var restoredPath = Path.Combine(targetPath, $"{fixture.Snapshot.Job.JobId:N}.json");
            var restored = JsonSerializer.Deserialize<AgentJobSnapshot>(
                await File.ReadAllBytesAsync(restoredPath),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.Equal(
                JsonSerializer.Serialize(fixture.Snapshot, EventArchiveJson.CreatePersistenceOptions()),
                JsonSerializer.Serialize(restored, EventArchiveJson.CreatePersistenceOptions()));

            var evidence = JsonSerializer.Deserialize<EventArchiveRestoreEvidence>(
                await File.ReadAllBytesAsync(evidencePath),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.Equal(EventArchiveRestoreEvidenceManager.SchemaVersion, evidence.SchemaVersion);
            Assert.Equal("File", evidence.Target.Provider);
            Assert.True(evidence.Target.InitiallyEmpty);
            Assert.False(evidence.Target.ExistingRowsMutationEnabled);
            Assert.False(evidence.Target.SchemaMutationEnabled);
            Assert.True(evidence.Execution.ArchiveReadOnly);
            Assert.True(evidence.Execution.AtomicPublish);
            Assert.False(evidence.Execution.Transactional);
            Assert.Equal(3, evidence.Execution.FullArchiveReadPasses);
            Assert.Equal(1, evidence.Execution.Jobs);
            Assert.Equal(2, evidence.Execution.Events);
            Assert.Equal(evidence.Execution.ExpectedSemanticHmacSha256, evidence.Execution.RestoredSemanticHmacSha256);
            Assert.True(evidence.Integrity.IsClean);
            Assert.NotNull(evidence.Publication);
            Assert.Equal(EventArchiveRestoreEvidenceManager.DirectPublicationMode, evidence.Publication.Mode);
            Assert.Equal(EventArchiveRestorePreparedReceiptManager.SchemaVersion, evidence.Publication.PreparedReceiptSchemaVersion);
            Assert.True(evidence.Publication.PreparedReceiptAuthenticationValid);
            Assert.NotNull(evidence.Publication.TargetCommittedAtUtc);
            Assert.False(evidence.Publication.RecoveryCommandReadOnly);
            Assert.NotNull(evidence.RuntimePolicy);
            Assert.Equal(evidence.RuntimePolicy, evidence.Publication.PublicationRuntimePolicy);
            Assert.Equal(3, evidence.Publication.RuntimePolicyReadPasses);
            Assert.True(evidence.Publication.RuntimePolicyStableAcrossPasses);
            Assert.NotNull(evidence.RuntimeObservation);
            Assert.Equal(evidence.RuntimeObservation, evidence.Publication.PublicationRuntimeObservation);
            Assert.Equal(3, evidence.Publication.RuntimeObservationReadPasses);
            Assert.True(evidence.Publication.RuntimeObservationStableAcrossPasses);
            Assert.Contains(
                evidence.Limitations,
                value => value.Contains("pinned organizational key signed", StringComparison.Ordinal));
            Assert.Contains(
                evidence.Limitations,
                value => value.Contains("does not re-read the DSSE envelope", StringComparison.Ordinal));
            var receipt = JsonSerializer.Deserialize<EventArchiveRestorePreparedReceipt>(
                await File.ReadAllBytesAsync(preparedReceiptPath),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.Equal(EventArchiveRestorePreparedReceiptManager.SchemaVersion, receipt.SchemaVersion);
            Assert.Equal(evidence.RuntimePolicy, receipt.RuntimePolicy);
            Assert.Equal(evidence.RuntimeObservation, receipt.RuntimeObservation);
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(preparedReceiptPath))),
                evidence.Publication.PreparedReceiptSha256);
            Assert.DoesNotContain(targetPath, await File.ReadAllTextAsync(evidencePath), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(fixture.RootPath, await File.ReadAllTextAsync(evidencePath), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("archive-fixture-task", await File.ReadAllTextAsync(evidencePath), StringComparison.Ordinal);

            var verifyOutput = new StringWriter();
            var verifyError = new StringWriter();
            var verifyExitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence", "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--timeout-seconds", "30", "--json"
                ],
                verifyOutput,
                verifyError,
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, verifyExitCode);
            Assert.Equal(string.Empty, verifyError.ToString());
            var check = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                verifyOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.True(check.ReadOnly);
            Assert.True(check.AuthenticationValid);
            Assert.True(check.IntegrityClean);
            Assert.True(check.PreparedReceiptRequired);
            Assert.True(check.PreparedReceiptValid);
            Assert.True(check.PublicationValid);
            Assert.True(check.RuntimePolicyRequired);
            Assert.True(check.RuntimePolicyValid);
            Assert.True(check.RuntimeObservationRequired);
            Assert.True(check.RuntimeObservationValid);
            Assert.True(check.IsClean);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task FileRestore_RejectsExistingTargetBeforeArchiveReadOrMutation()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "existing-target");
        Directory.CreateDirectory(targetPath);
        var sentinel = Path.Combine(targetPath, "sentinel.txt");
        await File.WriteAllTextAsync(sentinel, "do-not-touch");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            Assert.Equal("do-not-touch", await File.ReadAllTextAsync(sentinel));
            Assert.False(File.Exists(evidencePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task FileRestore_RejectsArchiveTargetAndEvidenceTreeOverlap()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var targetOverlap = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(
                    fixture,
                    Path.Combine(fixture.ArchivePath, "restore-target"),
                    Path.Combine(fixture.RootPath, "target-overlap-evidence.json"),
                    evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            var evidenceOverlap = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(
                    fixture,
                    Path.Combine(fixture.RootPath, "restore-target"),
                    Path.Combine(fixture.ArchivePath, "restore-evidence.json"),
                    evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, targetOverlap);
            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, evidenceOverlap);
            Assert.False(Directory.Exists(Path.Combine(fixture.ArchivePath, "restore-target")));
            Assert.False(File.Exists(Path.Combine(fixture.ArchivePath, "restore-evidence.json")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task FileRestore_WrongArchiveKeyOrUnexpectedArchiveEntryCreatesNoTarget()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var wrongArchiveKey = SetRandomKey("CODING_AGENT_RESTORE_WRONG_ARCHIVE");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var wrongTarget = Path.Combine(fixture.RootPath, "wrong-key-target");
            var wrongArguments = BuildFileRestoreArguments(
                fixture,
                wrongTarget,
                Path.Combine(fixture.RootPath, "wrong-key-evidence.json"),
                evidenceKey).ToArray();
            ReplaceOptionValue(wrongArguments, "--key-env", wrongArchiveKey);
            var wrongExitCode = await EventArchiveRestoreCommand.RunAsync(
                wrongArguments,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, wrongExitCode);
            Assert.False(Directory.Exists(wrongTarget));

            await File.WriteAllTextAsync(Path.Combine(fixture.ArchivePath, "unexpected.txt"), "unexpected");
            var extraTarget = Path.Combine(fixture.RootPath, "extra-entry-target");
            var extraExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(
                    fixture,
                    extraTarget,
                    Path.Combine(fixture.RootPath, "extra-entry-evidence.json"),
                    evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, extraExitCode);
            Assert.False(Directory.Exists(extraTarget));
        }
        finally
        {
            Environment.SetEnvironmentVariable(wrongArchiveKey, null);
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task Restore_RejectsArchiveAndEvidenceKeyMaterialReuse()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var reusedEnvironment = $"CODING_AGENT_RESTORE_REUSED_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(
            reusedEnvironment,
            Environment.GetEnvironmentVariable(fixture.ArchiveKeyEnvironment));
        try
        {
            var targetPath = Path.Combine(fixture.RootPath, "reused-key-target");
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(
                    fixture,
                    targetPath,
                    Path.Combine(fixture.RootPath, "reused-key-evidence.json"),
                    reusedEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            Assert.False(Directory.Exists(targetPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(reusedEnvironment, null);
        }
    }

    [Fact]
    public async Task Restore_ExistingEvidencePreventsTargetMutation()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var evidencePath = Path.Combine(fixture.RootPath, "existing-evidence.json");
        await File.WriteAllTextAsync(evidencePath, "sentinel-evidence");
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            Assert.False(Directory.Exists(targetPath));
            Assert.Equal("sentinel-evidence", await File.ReadAllTextAsync(evidencePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task FileRecovery_RebuildsEvidenceWithoutMutatingArchiveTargetOrReceipt()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);
            var directEvidence = JsonSerializer.Deserialize<EventArchiveRestoreEvidence>(
                await File.ReadAllBytesAsync(evidencePath),
                EventArchiveJson.CreatePersistenceOptions())!;
            var recoveryRuntimePolicyPath = await WriteRuntimePolicyAsync(
                fixture.RootPath,
                "recovery-runtime-policy.json",
                '2');
            var recoveryRuntimeObservation = await WriteRuntimeObservationAsync(
                recoveryRuntimePolicyPath,
                fixture.RootPath,
                "recovery-runtime");

            File.Delete(evidencePath);
            var archiveBefore = await SnapshotFileHashesAsync(fixture.ArchivePath);
            var targetBefore = await SnapshotFileHashesAsync(targetPath);
            var receiptBefore = SHA256.HashData(await File.ReadAllBytesAsync(receiptPath));
            var output = new StringWriter();
            var error = new StringWriter();
            var recoveryArguments = BuildFileRecoveryArguments(
                fixture,
                targetPath,
                evidencePath,
                evidenceKey,
                "--json").ToArray();
            ReplaceOptionValue(recoveryArguments, "--runtime-policy", recoveryRuntimePolicyPath);
            ReplaceRuntimeObservationOptions(recoveryArguments, recoveryRuntimeObservation);
            var recoveryExitCode = await EventArchiveRestoreCommand.RunAsync(
                recoveryArguments,
                output,
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, recoveryExitCode);
            Assert.Equal(string.Empty, error.ToString());
            Assert.Equal(archiveBefore, await SnapshotFileHashesAsync(fixture.ArchivePath));
            Assert.Equal(targetBefore, await SnapshotFileHashesAsync(targetPath));
            var receiptAfter = SHA256.HashData(await File.ReadAllBytesAsync(receiptPath));
            Assert.True(CryptographicOperations.FixedTimeEquals(receiptBefore, receiptAfter));

            var evidence = JsonSerializer.Deserialize<EventArchiveRestoreEvidence>(
                await File.ReadAllBytesAsync(evidencePath),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.Equal(EventArchiveRestoreEvidenceManager.RecoveredPublicationMode, evidence.Publication!.Mode);
            Assert.Null(evidence.Publication.TargetCommittedAtUtc);
            Assert.True(evidence.Publication.RecoveryCommandReadOnly);
            Assert.Equal(evidence.CompletedAtUtc, evidence.Publication.PostCommitTargetVerifiedAtUtc);
            Assert.Equal(Convert.ToHexString(receiptBefore), evidence.Publication.PreparedReceiptSha256);
            Assert.Equal(directEvidence.RuntimePolicy, evidence.RuntimePolicy);
            Assert.NotEqual(evidence.RuntimePolicy, evidence.Publication.PublicationRuntimePolicy);
            Assert.Equal(2, evidence.Publication.RuntimePolicyReadPasses);
            Assert.True(evidence.Publication.RuntimePolicyStableAcrossPasses);
            Assert.Equal(directEvidence.RuntimeObservation, evidence.RuntimeObservation);
            Assert.NotEqual(
                evidence.RuntimeObservation,
                evidence.Publication.PublicationRuntimeObservation);
            Assert.Equal(
                recoveryRuntimeObservation.ObservationId,
                evidence.Publication.PublicationRuntimeObservation!.ObservationId);
            Assert.Equal(2, evidence.Publication.RuntimeObservationReadPasses);
            Assert.True(evidence.Publication.RuntimeObservationStableAcrossPasses);

            var verifyOutput = new StringWriter();
            var verifyExitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence", "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKey, "--json"
                ],
                verifyOutput,
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, verifyExitCode);
            var report = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                verifyOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.True(report.AuthenticationValid);
            Assert.True(report.PreparedReceiptValid);
            Assert.True(report.PublicationValid);
            Assert.True(report.RuntimeObservationRequired);
            Assert.True(report.RuntimeObservationValid);
            Assert.True(report.IsClean);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task FileRecovery_TamperedCommittedPayloadFailsWithoutEvidencePublication()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);
            File.Delete(evidencePath);

            var restoredPath = Path.Combine(targetPath, $"{fixture.Snapshot.Job.JobId:N}.json");
            var node = JsonNode.Parse(await File.ReadAllTextAsync(restoredPath))!.AsObject();
            node["job"]!["currentMessage"] = "tampered-after-commit";
            await File.WriteAllTextAsync(restoredPath, node.ToJsonString());

            var recoveryExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRecoveryArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, recoveryExitCode);
            Assert.False(File.Exists(evidencePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task FileRecovery_TamperedPreparedReceiptFailsWithoutEvidencePublication()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);
            File.Delete(evidencePath);

            var receipt = JsonNode.Parse(await File.ReadAllTextAsync(receiptPath))!.AsObject();
            receipt["execution"]!["jobs"] = 2;
            await File.WriteAllTextAsync(receiptPath, receipt.ToJsonString());

            var recoveryExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRecoveryArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, recoveryExitCode);
            Assert.False(File.Exists(evidencePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyEvidence_V4RequiresExactSiblingPreparedReceipt(bool removeReceipt)
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);

            if (removeReceipt)
                File.Delete(receiptPath);
            else
                await File.AppendAllTextAsync(receiptPath, Environment.NewLine);

            var output = new StringWriter();
            var verifyExitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence", "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKey, "--json"
                ],
                output,
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, verifyExitCode);
            var report = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                output.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.True(report.AuthenticationValid);
            Assert.True(report.PreparedReceiptRequired);
            Assert.False(report.PreparedReceiptValid);
            Assert.True(report.PublicationValid);
            Assert.False(report.IsClean);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task Recovery_ExistingFinalEvidenceFailsWithoutMutation()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);
            var evidenceBefore = await File.ReadAllBytesAsync(evidencePath);
            var targetBefore = await SnapshotFileHashesAsync(targetPath);
            var receiptBefore = await File.ReadAllBytesAsync(receiptPath);

            var recoveryExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRecoveryArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, recoveryExitCode);
            Assert.Equal(evidenceBefore, await File.ReadAllBytesAsync(evidencePath));
            Assert.Equal(targetBefore, await SnapshotFileHashesAsync(targetPath));
            Assert.Equal(receiptBefore, await File.ReadAllBytesAsync(receiptPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task Restore_ExistingPreparedReceiptPreventsTargetMutation()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        Directory.CreateDirectory(Path.GetDirectoryName(receiptPath)!);
        await File.WriteAllTextAsync(receiptPath, "sentinel-receipt");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, restoreExitCode);
            Assert.False(Directory.Exists(targetPath));
            Assert.False(File.Exists(evidencePath));
            Assert.Equal("sentinel-receipt", await File.ReadAllTextAsync(receiptPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_AcceptsAuthenticatedLegacyV1WithoutPreparedReceipt()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        byte[]? evidenceKey = null;
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);
            var current = JsonSerializer.Deserialize<EventArchiveRestoreEvidence>(
                await File.ReadAllBytesAsync(evidencePath),
                EventArchiveJson.CreatePersistenceOptions())!;
            var unsigned = new EventArchiveRestoreEvidenceUnsignedV1(
                EventArchiveRestoreEvidenceManager.LegacySchemaVersion,
                current.RestoreId,
                current.StartedAtUtc,
                current.CompletedAtUtc,
                current.Subject,
                current.Target,
                current.Execution,
                current.PreflightVerification,
                current.Integrity,
                current.Limitations);
            evidenceKey = Convert.FromBase64String(
                Environment.GetEnvironmentVariable(evidenceKeyEnvironment)!);
            var authentication = EventArchiveRestoreEvidenceManager.ComputeAuthentication(
                unsigned,
                evidenceKey,
                "coding-agent-event-archive-restore-evidence/authentication/v1");
            var legacy = new EventArchiveRestoreEvidence(
                unsigned.SchemaVersion,
                unsigned.RestoreId,
                unsigned.StartedAtUtc,
                unsigned.CompletedAtUtc,
                unsigned.Subject,
                unsigned.Target,
                unsigned.Execution,
                unsigned.PreflightVerification,
                unsigned.Integrity,
                unsigned.Limitations,
                Publication: null,
                authentication);
            await File.WriteAllBytesAsync(
                evidencePath,
                JsonSerializer.SerializeToUtf8Bytes(
                    legacy,
                    EventArchiveJson.CreatePersistenceOptions(indented: true)));
            File.Delete(receiptPath);

            var output = new StringWriter();
            var verifyExitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence", "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment, "--json"
                ],
                output,
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, verifyExitCode);
            var report = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                output.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.True(report.AuthenticationValid);
            Assert.False(report.PreparedReceiptRequired);
            Assert.True(report.PreparedReceiptValid);
            Assert.True(report.PublicationValid);
            Assert.False(report.RuntimePolicyRequired);
            Assert.True(report.RuntimePolicyValid);
            Assert.True(report.IsClean);
        }
        finally
        {
            if (evidenceKey is not null) CryptographicOperations.ZeroMemory(evidenceKey);
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_AcceptsAuthenticatedLegacyV2WithLegacyV1Receipt()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        byte[]? evidenceKey = null;
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);

            var currentEvidence = JsonSerializer.Deserialize<EventArchiveRestoreEvidence>(
                await File.ReadAllBytesAsync(evidencePath),
                EventArchiveJson.CreatePersistenceOptions())!;
            var currentReceipt = JsonSerializer.Deserialize<EventArchiveRestorePreparedReceipt>(
                await File.ReadAllBytesAsync(receiptPath),
                EventArchiveJson.CreatePersistenceOptions())!;
            evidenceKey = Convert.FromBase64String(
                Environment.GetEnvironmentVariable(evidenceKeyEnvironment)!);

            var receiptUnsigned = new EventArchiveRestorePreparedReceiptUnsignedV1(
                EventArchiveRestorePreparedReceiptManager.LegacySchemaVersion,
                currentReceipt.RestoreId,
                currentReceipt.StartedAtUtc,
                currentReceipt.PreparedAtUtc,
                currentReceipt.Subject,
                currentReceipt.Target,
                currentReceipt.Execution,
                currentReceipt.PreflightVerification,
                currentReceipt.Integrity,
                currentReceipt.Limitations);
            var receiptAuthentication = EventArchiveRestoreEvidenceManager.ComputeAuthentication(
                receiptUnsigned,
                evidenceKey,
                "coding-agent-event-archive-restore-prepared-receipt/authentication/v1");
            var legacyReceipt = new EventArchiveRestorePreparedReceipt(
                receiptUnsigned.SchemaVersion,
                receiptUnsigned.RestoreId,
                receiptUnsigned.StartedAtUtc,
                receiptUnsigned.PreparedAtUtc,
                receiptUnsigned.Subject,
                receiptUnsigned.Target,
                receiptUnsigned.Execution,
                receiptUnsigned.PreflightVerification,
                receiptUnsigned.Integrity,
                receiptUnsigned.Limitations,
                receiptAuthentication);
            var receiptBytes = JsonSerializer.SerializeToUtf8Bytes(
                legacyReceipt,
                EventArchiveJson.CreatePersistenceOptions(indented: true));
            await File.WriteAllBytesAsync(receiptPath, receiptBytes);
            var receiptSha256 = Convert.ToHexString(SHA256.HashData(receiptBytes));

            var publicationV2 = new EventArchiveRestorePublicationV2(
                EventArchiveRestoreEvidenceManager.DirectPublicationMode,
                EventArchiveRestorePreparedReceiptManager.LegacySchemaVersion,
                receiptSha256,
                PreparedReceiptAuthenticationValid: true,
                currentEvidence.CompletedAtUtc,
                currentEvidence.Publication!.PostCommitTargetVerifiedAtUtc,
                currentEvidence.Publication.EvidencePublishedAtUtc,
                RecoveryCommandReadOnly: false);
            var evidenceUnsigned = new EventArchiveRestoreEvidenceUnsignedV2(
                EventArchiveRestoreEvidenceManager.PostCommitSchemaVersion,
                currentEvidence.RestoreId,
                currentEvidence.StartedAtUtc,
                currentEvidence.CompletedAtUtc,
                currentEvidence.Subject,
                currentEvidence.Target,
                currentEvidence.Execution,
                currentEvidence.PreflightVerification,
                currentEvidence.Integrity,
                currentEvidence.Limitations,
                publicationV2);
            var evidenceAuthentication = EventArchiveRestoreEvidenceManager.ComputeAuthentication(
                evidenceUnsigned,
                evidenceKey,
                "coding-agent-event-archive-restore-evidence/authentication/v1");
            var legacyEvidence = new EventArchiveRestoreEvidence(
                evidenceUnsigned.SchemaVersion,
                evidenceUnsigned.RestoreId,
                evidenceUnsigned.StartedAtUtc,
                evidenceUnsigned.CompletedAtUtc,
                evidenceUnsigned.Subject,
                evidenceUnsigned.Target,
                evidenceUnsigned.Execution,
                evidenceUnsigned.PreflightVerification,
                evidenceUnsigned.Integrity,
                evidenceUnsigned.Limitations,
                new EventArchiveRestorePublication(
                    publicationV2.Mode,
                    publicationV2.PreparedReceiptSchemaVersion,
                    publicationV2.PreparedReceiptSha256,
                    publicationV2.PreparedReceiptAuthenticationValid,
                    publicationV2.TargetCommittedAtUtc,
                    publicationV2.PostCommitTargetVerifiedAtUtc,
                    publicationV2.EvidencePublishedAtUtc,
                    publicationV2.RecoveryCommandReadOnly),
                evidenceAuthentication);
            await File.WriteAllBytesAsync(
                evidencePath,
                JsonSerializer.SerializeToUtf8Bytes(
                    legacyEvidence,
                    EventArchiveJson.CreatePersistenceOptions(indented: true)));

            var output = new StringWriter();
            var verifyExitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence", "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment, "--json"
                ],
                output,
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, verifyExitCode);
            var report = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                output.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.True(report.AuthenticationValid);
            Assert.True(report.PreparedReceiptRequired);
            Assert.True(report.PreparedReceiptValid);
            Assert.True(report.PublicationValid);
            Assert.False(report.RuntimePolicyRequired);
            Assert.True(report.RuntimePolicyValid);
            Assert.True(report.IsClean);
        }
        finally
        {
            if (evidenceKey is not null) CryptographicOperations.ZeroMemory(evidenceKey);
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_AcceptsAuthenticatedV3WithV2ReceiptButRecoveryRejectsWithoutMutation()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        byte[]? evidenceKey = null;
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);

            var currentEvidence = JsonSerializer.Deserialize<EventArchiveRestoreEvidence>(
                await File.ReadAllBytesAsync(evidencePath),
                EventArchiveJson.CreatePersistenceOptions())!;
            var currentReceipt = JsonSerializer.Deserialize<EventArchiveRestorePreparedReceipt>(
                await File.ReadAllBytesAsync(receiptPath),
                EventArchiveJson.CreatePersistenceOptions())!;
            evidenceKey = Convert.FromBase64String(
                Environment.GetEnvironmentVariable(evidenceKeyEnvironment)!);

            var receiptUnsigned = new EventArchiveRestorePreparedReceiptUnsignedV2(
                EventArchiveRestorePreparedReceiptManager.RuntimePolicySchemaVersion,
                currentReceipt.RestoreId,
                currentReceipt.StartedAtUtc,
                currentReceipt.PreparedAtUtc,
                currentReceipt.Subject,
                currentReceipt.Target,
                currentReceipt.Execution,
                currentReceipt.PreflightVerification,
                currentReceipt.Integrity,
                currentReceipt.Limitations,
                currentReceipt.RuntimePolicy!);
            var receiptAuthentication = EventArchiveRestoreEvidenceManager.ComputeAuthentication(
                receiptUnsigned,
                evidenceKey,
                "coding-agent-event-archive-restore-prepared-receipt/authentication/v1");
            var legacyReceipt = new EventArchiveRestorePreparedReceipt(
                receiptUnsigned.SchemaVersion,
                receiptUnsigned.RestoreId,
                receiptUnsigned.StartedAtUtc,
                receiptUnsigned.PreparedAtUtc,
                receiptUnsigned.Subject,
                receiptUnsigned.Target,
                receiptUnsigned.Execution,
                receiptUnsigned.PreflightVerification,
                receiptUnsigned.Integrity,
                receiptUnsigned.Limitations,
                receiptAuthentication,
                receiptUnsigned.RuntimePolicy);
            var receiptBytes = JsonSerializer.SerializeToUtf8Bytes(
                legacyReceipt,
                EventArchiveJson.CreatePersistenceOptions(indented: true));
            await File.WriteAllBytesAsync(receiptPath, receiptBytes);
            var receiptSha256 = Convert.ToHexString(SHA256.HashData(receiptBytes));

            var currentPublication = currentEvidence.Publication!;
            var publicationV3 = new EventArchiveRestorePublication(
                currentPublication.Mode,
                EventArchiveRestorePreparedReceiptManager.RuntimePolicySchemaVersion,
                receiptSha256,
                PreparedReceiptAuthenticationValid: true,
                currentPublication.TargetCommittedAtUtc,
                currentPublication.PostCommitTargetVerifiedAtUtc,
                currentPublication.EvidencePublishedAtUtc,
                currentPublication.RecoveryCommandReadOnly,
                currentPublication.PublicationRuntimePolicy,
                currentPublication.RuntimePolicyReadPasses,
                currentPublication.RuntimePolicyStableAcrossPasses);
            var evidenceUnsigned = new EventArchiveRestoreEvidenceUnsignedV3(
                EventArchiveRestoreEvidenceManager.RuntimePolicySchemaVersion,
                currentEvidence.RestoreId,
                currentEvidence.StartedAtUtc,
                currentEvidence.CompletedAtUtc,
                currentEvidence.Subject,
                currentEvidence.Target,
                currentEvidence.Execution,
                currentEvidence.PreflightVerification,
                currentEvidence.Integrity,
                currentEvidence.Limitations,
                publicationV3,
                currentEvidence.RuntimePolicy!);
            var evidenceAuthentication = EventArchiveRestoreEvidenceManager.ComputeAuthentication(
                evidenceUnsigned,
                evidenceKey,
                "coding-agent-event-archive-restore-evidence/authentication/v1");
            var legacyEvidence = new EventArchiveRestoreEvidence(
                evidenceUnsigned.SchemaVersion,
                evidenceUnsigned.RestoreId,
                evidenceUnsigned.StartedAtUtc,
                evidenceUnsigned.CompletedAtUtc,
                evidenceUnsigned.Subject,
                evidenceUnsigned.Target,
                evidenceUnsigned.Execution,
                evidenceUnsigned.PreflightVerification,
                evidenceUnsigned.Integrity,
                evidenceUnsigned.Limitations,
                evidenceUnsigned.Publication,
                evidenceAuthentication,
                evidenceUnsigned.RuntimePolicy);
            await File.WriteAllBytesAsync(
                evidencePath,
                JsonSerializer.SerializeToUtf8Bytes(
                    legacyEvidence,
                    EventArchiveJson.CreatePersistenceOptions(indented: true)));

            var output = new StringWriter();
            var verifyExitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence", "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment, "--json"
                ],
                output,
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, verifyExitCode);
            var report = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                output.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.True(report.AuthenticationValid);
            Assert.True(report.PreparedReceiptRequired);
            Assert.True(report.PreparedReceiptValid);
            Assert.True(report.PublicationValid);
            Assert.True(report.RuntimePolicyRequired);
            Assert.True(report.RuntimePolicyValid);
            Assert.False(report.RuntimeObservationRequired);
            Assert.True(report.RuntimeObservationValid);
            Assert.True(report.IsClean);

            File.Delete(evidencePath);
            var targetBefore = await SnapshotFileHashesAsync(targetPath);
            var receiptBefore = await File.ReadAllBytesAsync(receiptPath);
            var recoveryError = new StringWriter();
            var recoveryExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRecoveryArguments(fixture, targetPath, evidencePath, evidenceKeyEnvironment),
                new StringWriter(),
                recoveryError,
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, recoveryExitCode);
            Assert.Contains("legacy receipts remain verify-only", recoveryError.ToString(), StringComparison.Ordinal);
            Assert.False(File.Exists(evidencePath));
            Assert.Equal(targetBefore, await SnapshotFileHashesAsync(targetPath));
            Assert.Equal(receiptBefore, await File.ReadAllBytesAsync(receiptPath));
        }
        finally
        {
            if (evidenceKey is not null) CryptographicOperations.ZeroMemory(evidenceKey);
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Theory]
    [InlineData("--runtime-observation")]
    [InlineData("--runtime-observation-trust-bundle")]
    [InlineData("--runtime-observation-trust-bundle-sha256")]
    [InlineData("--runtime-observation-min-sequence")]
    [InlineData("--runtime-observation-min-trust-bundle-sequence")]
    public async Task Restore_RequiresCompleteRuntimeObservationCliContract(string missingOption)
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, $"target-{Guid.NewGuid():N}");
        var evidencePath = Path.Combine(fixture.RootPath, $"evidence-{Guid.NewGuid():N}.json");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var arguments = RemoveOptionWithValue(
                BuildFileRestoreArguments(
                    fixture,
                    targetPath,
                    evidencePath,
                    evidenceKey).ToArray(),
                missingOption);
            var error = new StringWriter();

            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                arguments,
                new StringWriter(),
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.UsageErrorExitCode, exitCode);
            Assert.Contains("runtime-observation", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(targetPath));
            Assert.False(File.Exists(evidencePath));
            Assert.False(File.Exists(GetPreparedReceiptPath(evidencePath)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Theory]
    [InlineData("uppercase-trust-digest")]
    [InlineData("zero-observation-sequence")]
    [InlineData("negative-trust-sequence")]
    [InlineData("overflow-observation-sequence")]
    public async Task Restore_RejectsInvalidRuntimeObservationCliExpectations(string mutation)
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, $"target-{mutation}");
        var evidencePath = Path.Combine(fixture.RootPath, $"evidence-{mutation}.json");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var arguments = BuildFileRestoreArguments(
                fixture,
                targetPath,
                evidencePath,
                evidenceKey).ToArray();
            switch (mutation)
            {
                case "uppercase-trust-digest":
                    ReplaceOptionValue(
                        arguments,
                        "--runtime-observation-trust-bundle-sha256",
                        fixture.RuntimeObservation.TrustBundleSha256.ToUpperInvariant());
                    break;
                case "zero-observation-sequence":
                    ReplaceOptionValue(arguments, "--runtime-observation-min-sequence", "0");
                    break;
                case "negative-trust-sequence":
                    ReplaceOptionValue(
                        arguments,
                        "--runtime-observation-min-trust-bundle-sequence",
                        "-1");
                    break;
                case "overflow-observation-sequence":
                    ReplaceOptionValue(
                        arguments,
                        "--runtime-observation-min-sequence",
                        "9223372036854775808");
                    break;
                default:
                    throw new InvalidOperationException("Unsupported test mutation.");
            }

            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                arguments,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.UsageErrorExitCode, exitCode);
            Assert.False(Directory.Exists(targetPath));
            Assert.False(File.Exists(evidencePath));
            Assert.False(File.Exists(GetPreparedReceiptPath(evidencePath)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task Restore_RejectsRuntimeObservationPathAliasingBeforeTargetMutation()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target-observation-alias");
        var evidencePath = Path.Combine(fixture.RootPath, "evidence-observation-alias.json");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var arguments = BuildFileRestoreArguments(
                fixture,
                targetPath,
                evidencePath,
                evidenceKey).ToArray();
            ReplaceOptionValue(
                arguments,
                "--runtime-observation",
                fixture.RuntimePolicyPath);

            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                arguments,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            Assert.False(Directory.Exists(targetPath));
            Assert.False(File.Exists(evidencePath));
            Assert.False(File.Exists(GetPreparedReceiptPath(evidencePath)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Theory]
    [InlineData("observation-leaf")]
    [InlineData("trust-bundle-leaf")]
    [InlineData("observation-parent")]
    [InlineData("trust-bundle-parent")]
    public async Task Restore_RejectsRuntimeObservationReparsePointsBeforeTargetMutationWhenSupported(
        string mutation)
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, $"target-{mutation}");
        var evidencePath = Path.Combine(fixture.RootPath, $"evidence-{mutation}.json");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var arguments = BuildFileRestoreArguments(
                fixture,
                targetPath,
                evidencePath,
                evidenceKey).ToArray();
            string option;
            string linkPath;
            if (mutation.EndsWith("-leaf", StringComparison.Ordinal))
            {
                var target = mutation.StartsWith("observation-", StringComparison.Ordinal)
                    ? fixture.RuntimeObservation.EnvelopePath
                    : fixture.RuntimeObservation.TrustBundlePath;
                option = mutation.StartsWith("observation-", StringComparison.Ordinal)
                    ? "--runtime-observation"
                    : "--runtime-observation-trust-bundle";
                linkPath = Path.Combine(fixture.RootPath, $"{mutation}.json");
                if (!TryCreateFileSymbolicLink(linkPath, target)) return;
            }
            else
            {
                var targetDirectory = Path.Combine(fixture.RootPath, $"{mutation}-target");
                Directory.CreateDirectory(targetDirectory);
                var source = mutation.StartsWith("observation-", StringComparison.Ordinal)
                    ? fixture.RuntimeObservation.EnvelopePath
                    : fixture.RuntimeObservation.TrustBundlePath;
                var fileName = Path.GetFileName(source);
                await File.WriteAllBytesAsync(
                    Path.Combine(targetDirectory, fileName),
                    await File.ReadAllBytesAsync(source));
                var linkedDirectory = Path.Combine(fixture.RootPath, $"{mutation}-link");
                if (!TryCreateDirectorySymbolicLink(linkedDirectory, targetDirectory)) return;
                option = mutation.StartsWith("observation-", StringComparison.Ordinal)
                    ? "--runtime-observation"
                    : "--runtime-observation-trust-bundle";
                linkPath = Path.Combine(linkedDirectory, fileName);
            }
            ReplaceOptionValue(arguments, option, linkPath);

            var error = new StringWriter();
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                arguments,
                new StringWriter(),
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            Assert.Contains("reparse", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(targetPath));
            Assert.False(File.Exists(evidencePath));
            Assert.False(File.Exists(GetPreparedReceiptPath(evidencePath)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task Restore_RejectsObservationBoundToDifferentRuntimePolicyBeforeTargetMutation()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target-policy-mismatch");
        var evidencePath = Path.Combine(fixture.RootPath, "evidence-policy-mismatch.json");
        var mismatchedPolicyPath = await WriteRuntimePolicyAsync(
            fixture.RootPath,
            "runtime-policy-mismatch.json",
            attestationDigestCharacter: '9');
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var arguments = BuildFileRestoreArguments(
                fixture,
                targetPath,
                evidencePath,
                evidenceKey).ToArray();
            ReplaceOptionValue(arguments, "--runtime-policy", mismatchedPolicyPath);
            var error = new StringWriter();

            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                arguments,
                new StringWriter(),
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            Assert.Contains("integrity check failed", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(new string('9', 64), error.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(targetPath));
            Assert.False(File.Exists(evidencePath));
            Assert.False(File.Exists(GetPreparedReceiptPath(evidencePath)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("sequence-rollback")]
    [InlineData("read-only-probe")]
    [InlineData("sentinel-probe")]
    [InlineData("deny-egress-probe")]
    public async Task Restore_RejectsUntrustedRuntimeObservationBeforeTargetMutation(string mutation)
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, $"target-observation-{mutation}");
        var evidencePath = Path.Combine(fixture.RootPath, $"evidence-observation-{mutation}.json");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            RuntimeObservationTestInput observation;
            switch (mutation)
            {
                case "expired":
                    observation = await WriteRuntimeObservationAsync(
                        fixture.RuntimePolicyPath,
                        fixture.RootPath,
                        mutation,
                        issuedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-10),
                        expiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(-1));
                    break;
                case "read-only-probe":
                    observation = await WriteRuntimeObservationAsync(
                        fixture.RuntimePolicyPath,
                        fixture.RootPath,
                        mutation,
                        readOnlyMountProbePassed: false);
                    break;
                case "sentinel-probe":
                    observation = await WriteRuntimeObservationAsync(
                        fixture.RuntimePolicyPath,
                        fixture.RootPath,
                        mutation,
                        sentinelSecretProbePassed: false);
                    break;
                case "deny-egress-probe":
                    observation = await WriteRuntimeObservationAsync(
                        fixture.RuntimePolicyPath,
                        fixture.RootPath,
                        mutation,
                        denyEgressProbePassed: false);
                    break;
                case "sequence-rollback":
                    observation = fixture.RuntimeObservation;
                    break;
                default:
                    throw new InvalidOperationException("Unsupported test mutation.");
            }

            var arguments = BuildFileRestoreArguments(
                fixture,
                targetPath,
                evidencePath,
                evidenceKey).ToArray();
            ReplaceRuntimeObservationOptions(arguments, observation);
            if (mutation == "sequence-rollback")
                ReplaceOptionValue(arguments, "--runtime-observation-min-sequence", "8");

            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                arguments,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            Assert.False(Directory.Exists(targetPath));
            Assert.False(File.Exists(evidencePath));
            Assert.False(File.Exists(GetPreparedReceiptPath(evidencePath)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    [InlineData("lowercase")]
    public async Task Restore_InvalidRuntimePolicyFailsBeforeTargetMutation(string mutation)
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, $"target-{mutation}");
        var evidencePath = Path.Combine(fixture.RootPath, $"evidence-{mutation}.json");
        var policyPath = Path.Combine(fixture.RootPath, $"runtime-policy-{mutation}.json");
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var valid = await File.ReadAllTextAsync(fixture.RuntimePolicyPath);
            string invalid;
            if (mutation == "missing")
            {
                var node = JsonNode.Parse(valid)!.AsObject();
                node.Remove("policyAttestationSha256");
                invalid = node.ToJsonString() + "\n";
            }
            else if (mutation == "unknown")
            {
                var node = JsonNode.Parse(valid)!.AsObject();
                node["unknownDigestSha256"] = new string('9', 64);
                invalid = node.ToJsonString() + "\n";
            }
            else if (mutation == "duplicate")
            {
                invalid = valid.Replace(
                    "{",
                    "{\"schemaVersion\":\"coding-agent-event-archive-restore-runtime-policy/v1\",",
                    StringComparison.Ordinal);
            }
            else
            {
                invalid = valid.Replace(new string('A', 64), new string('a', 64), StringComparison.Ordinal);
            }
            await File.WriteAllBytesAsync(policyPath, Encoding.UTF8.GetBytes(invalid));
            var arguments = BuildFileRestoreArguments(
                fixture,
                targetPath,
                evidencePath,
                evidenceKeyEnvironment).ToArray();
            ReplaceOptionValue(arguments, "--runtime-policy", policyPath);
            var archiveBefore = await SnapshotFileHashesAsync(fixture.ArchivePath);

            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                arguments,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            Assert.False(Directory.Exists(targetPath));
            Assert.False(File.Exists(evidencePath));
            Assert.False(File.Exists(GetPreparedReceiptPath(evidencePath)));
            Assert.Equal(archiveBefore, await SnapshotFileHashesAsync(fixture.ArchivePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task RuntimePolicyManager_RejectsRawBundleDriftWithIdenticalClaims()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var expected = await EventArchiveRestoreRuntimePolicyManager.ReadAsync(
            fixture.RuntimePolicyPath,
            CancellationToken.None);
        var bundle = JsonSerializer.Deserialize<EventArchiveRestoreRuntimePolicyBundle>(
            await File.ReadAllBytesAsync(fixture.RuntimePolicyPath),
            EventArchiveJson.CreatePersistenceOptions())!;
        var reformatted = JsonSerializer.Serialize(
                bundle,
                EventArchiveJson.CreatePersistenceOptions(indented: true))
            .Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        await File.WriteAllBytesAsync(fixture.RuntimePolicyPath, Encoding.UTF8.GetBytes(reformatted));
        var current = await EventArchiveRestoreRuntimePolicyManager.ReadAsync(
            fixture.RuntimePolicyPath,
            CancellationToken.None);

        Assert.Equal(expected.ClaimsSha256, current.ClaimsSha256);
        Assert.NotEqual(expected.BundleSha256, current.BundleSha256);
        await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
            EventArchiveRestoreRuntimePolicyManager.EnsureStableAsync(
                fixture.RuntimePolicyPath,
                expected,
                CancellationToken.None));
    }

    [Fact]
    public async Task VerifyEvidence_RuntimePolicyFieldTamperInvalidatesAuthentication()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);

            var node = JsonNode.Parse(await File.ReadAllTextAsync(evidencePath))!.AsObject();
            var replacement = new string('9', 64);
            node["runtimePolicy"]!["bundleSha256"] = replacement;
            node["publication"]!["publicationRuntimePolicy"]!["bundleSha256"] = replacement;
            await File.WriteAllTextAsync(evidencePath, node.ToJsonString());
            var output = new StringWriter();
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence", "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKey, "--json"
                ],
                output,
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            var report = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                output.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.False(report.AuthenticationValid);
            Assert.True(report.RuntimePolicyRequired);
            Assert.True(report.RuntimePolicyValid);
            Assert.False(report.IsClean);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyEvidence_RuntimeObservationFieldTamperInvalidatesAuthenticationAndBinding(
        bool publicationObservation)
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);

            var node = JsonNode.Parse(await File.ReadAllTextAsync(evidencePath))!.AsObject();
            var observation = publicationObservation
                ? node["publication"]!["publicationRuntimeObservation"]!
                : node["runtimeObservation"]!;
            observation["sourceDocumentSha256"] = new string('9', 64);
            await File.WriteAllTextAsync(evidencePath, node.ToJsonString());

            var output = new StringWriter();
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence", "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKey, "--json"
                ],
                output,
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            var report = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                output.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.False(report.AuthenticationValid);
            Assert.True(report.RuntimeObservationRequired);
            Assert.False(report.RuntimeObservationValid);
            Assert.False(report.IsClean);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_DetectsAuthenticatedFieldTamper()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var targetPath = Path.Combine(fixture.RootPath, "target");
        var evidencePath = Path.Combine(fixture.RootPath, "restore-evidence.json");
        var evidenceKey = SetRandomKey("CODING_AGENT_RESTORE_EVIDENCE");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildFileRestoreArguments(fixture, targetPath, evidencePath, evidenceKey),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);

            var node = JsonNode.Parse(await File.ReadAllTextAsync(evidencePath))!.AsObject();
            node["execution"]!["jobs"] = 2;
            await File.WriteAllTextAsync(evidencePath, node.ToJsonString());
            var output = new StringWriter();
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence", "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKey, "--json"
                ],
                output,
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, exitCode);
            var report = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                output.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.False(report.AuthenticationValid);
            Assert.False(report.IsClean);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKey, null);
        }
    }

    [Fact]
    public async Task ArchiveReader_DetectsDriftBetweenValidatedPasses()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var evidenceKey = RandomNumberGenerator.GetBytes(32);
        var archiveKey = Convert.FromBase64String(
            Environment.GetEnvironmentVariable(fixture.ArchiveKeyEnvironment)!);
        try
        {
            var restoreOptions = new EventArchiveRestoreOptions(
                EventArchiveRestoreOperation.Restore,
                fixture.ArchivePath,
                fixture.ArchiveKeyEnvironment,
                EventArchiveRestoreTargetProvider.File,
                Path.Combine(fixture.RootPath, "unused-target"),
                EventArchiveRestoreCommand.DefaultConnectionStringEnvironmentVariable,
                null,
                null,
                Path.Combine(fixture.RootPath, "unused-evidence.json"),
                "UNUSED_EVIDENCE_KEY",
                fixture.RuntimePolicyPath,
                RuntimeObservationEnvelopePath: null,
                RuntimeObservationTrustBundlePath: null,
                RuntimeObservationTrustBundleSha256: null,
                RuntimeObservationMinimumSequence: 0,
                RuntimeObservationMinimumTrustBundleSequence: 0,
                MaxJobs: 1000,
                1_000_000,
                64 * 1024 * 1024,
                30,
                false);
            var verificationOptions = new EventArchiveOptions(
                EventArchiveOperation.Verify,
                EventArchiveProvider.File,
                null,
                EventArchiveCommand.DefaultConnectionStringEnvironmentVariable,
                null,
                fixture.ArchivePath,
                fixture.ArchiveKeyEnvironment,
                null,
                null,
                24,
                1000,
                250,
                1_000_000,
                64 * 1024 * 1024,
                30,
                false);
            var preflight = await EventArchiveVerifier.VerifyDetailedAsync(
                verificationOptions,
                archiveKey,
                CancellationToken.None);
            var reader = new EventArchiveRestoreArchiveReader(
                restoreOptions,
                archiveKey,
                evidenceKey,
                preflight);
            await reader.ReadAsync(null, CancellationToken.None);
            await File.AppendAllTextAsync(
                Path.Combine(fixture.ArchivePath, "segments", "00000001.cae"),
                "drift");

            await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
                reader.ReadAsync(null, CancellationToken.None));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(evidenceKey);
            CryptographicOperations.ZeroMemory(archiveKey);
        }
    }

    [Fact]
    public async Task FileTarget_FailureDisposesOwnedStagingWithoutPublishing()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var manifest = JsonSerializer.Deserialize<EventArchiveManifest>(
            await File.ReadAllBytesAsync(Path.Combine(fixture.ArchivePath, EventArchiveCreator.ManifestFileName)),
            EventArchiveJson.CreatePersistenceOptions())!;
        var targetPath = Path.Combine(fixture.RootPath, "failed-target");
        var evidenceKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            await using (var target = new FileEventArchiveRestoreTarget(
                             targetPath,
                             64 * 1024 * 1024,
                             evidenceKey))
            {
                await target.InitializeAsync(manifest, CancellationToken.None);
                var envelope = new EventArchiveEnvelope(
                    EventArchiveCreator.RecordSchemaVersion,
                    OldCompletionTime,
                    fixture.Snapshot);
                await target.WriteAsync(envelope, CancellationToken.None);
                await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
                    target.WriteAsync(envelope, CancellationToken.None));
            }

            Assert.False(Directory.Exists(targetPath));
            Assert.Empty(Directory.EnumerateDirectories(
                fixture.RootPath,
                ".coding-agent-event-archive-*",
                SearchOption.AllDirectories));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(evidenceKey);
        }
    }

    [Fact]
    public async Task DirectSecretsAreRejectedWithoutEchoingValues()
    {
        const string key = "direct-archive-key-secret";
        const string evidenceKey = "direct-evidence-key-secret";
        const string connection = "Server=secret;Password=do-not-echo";
        const string marker = "direct-marker-secret";
        var cases = new[]
        {
            new[] { "restore", "--key", key },
            new[] { "restore", $"--evidence-key={evidenceKey}" },
            new[] { "restore", $"--connection-string={connection}" },
            new[] { "restore", "--target-marker-sha256", marker }
        };

        foreach (var arguments in cases)
        {
            var error = new StringWriter();
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                arguments,
                new StringWriter(),
                error,
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.UsageErrorExitCode, exitCode);
            Assert.DoesNotContain(key, error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(evidenceKey, error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(connection, error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("do-not-echo", error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(marker, error.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task HelpDescribesIsolationNoOverwriteAndThreePassBoundary()
    {
        var output = new StringWriter();
        var exitCode = await EventArchiveRestoreCommand.RunAsync(
            ["--help"],
            output,
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, exitCode);
        var help = output.ToString();
        Assert.Contains("empty marker-bound isolated SQL Server database", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never overwrites", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("three times", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recover-evidence", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("prepared receipt is never a success signal", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cannot prove the original commit time", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("environment-variable", help, StringComparison.OrdinalIgnoreCase);
    }

    private static void ReplaceOptionValue(string[] arguments, string option, string value)
    {
        var index = Array.IndexOf(arguments, option);
        Assert.InRange(index, 0, arguments.Length - 2);
        arguments[index + 1] = value;
    }

    private static string[] RemoveOptionWithValue(string[] arguments, string option)
    {
        var values = arguments.ToList();
        var index = values.IndexOf(option);
        Assert.InRange(index, 0, values.Count - 2);
        values.RemoveRange(index, 2);
        return values.ToArray();
    }

    private static void ReplaceRuntimeObservationOptions(
        string[] arguments,
        RuntimeObservationTestInput observation)
    {
        ReplaceOptionValue(arguments, "--runtime-observation", observation.EnvelopePath);
        ReplaceOptionValue(
            arguments,
            "--runtime-observation-trust-bundle",
            observation.TrustBundlePath);
        ReplaceOptionValue(
            arguments,
            "--runtime-observation-trust-bundle-sha256",
            observation.TrustBundleSha256);
    }

    private static string GetPreparedReceiptPath(string evidencePath) =>
        evidencePath + ".prepared.json";

    private static IReadOnlyList<string> BuildFileRecoveryArguments(
        ArchiveFixture fixture,
        string targetPath,
        string evidencePath,
        string evidenceKeyEnvironment,
        params string[] additional)
    {
        var arguments = BuildFileRestoreArguments(
            fixture,
            targetPath,
            evidencePath,
            evidenceKeyEnvironment,
            additional).ToArray();
        arguments[0] = "recover-evidence";
        return arguments;
    }

    private static IReadOnlyList<string> BuildFileRestoreArguments(
        ArchiveFixture fixture,
        string targetPath,
        string evidencePath,
        string evidenceKeyEnvironment,
        params string[] additional)
    {
        var arguments = new List<string>
        {
            "restore",
            "--archive", fixture.ArchivePath,
            "--key-env", fixture.ArchiveKeyEnvironment,
            "--target-provider", "file",
            "--target", targetPath,
            "--evidence", evidencePath,
            "--evidence-key-env", evidenceKeyEnvironment,
            "--runtime-policy", fixture.RuntimePolicyPath,
            "--runtime-observation", fixture.RuntimeObservation.EnvelopePath,
            "--runtime-observation-trust-bundle", fixture.RuntimeObservation.TrustBundlePath,
            "--runtime-observation-trust-bundle-sha256", fixture.RuntimeObservation.TrustBundleSha256,
            "--runtime-observation-min-sequence", "1",
            "--runtime-observation-min-trust-bundle-sequence", "1",
            "--timeout-seconds", "30"
        };
        arguments.AddRange(additional);
        return arguments;
    }

    private static async Task CreateCleanPlanAsync(string storePath, string planPath)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await EventRetentionCommand.RunAsync(
            [
                "--provider", "file",
                "--path", storePath,
                "--cutoff-utc", CutoffTime.ToString("O"),
                "--output", planPath
            ],
            output,
            error,
            CancellationToken.None);
        Assert.Equal(EventRetentionCommand.SuccessExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
    }

    private static async Task SaveSnapshotAsync(string path, AgentJobSnapshot snapshot)
    {
        var store = new FileAgentJobStore(path, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        await store.SaveAsync(snapshot, CancellationToken.None);
    }

    private static AgentJobSnapshot CreateSnapshot(Guid jobId)
    {
        var events = new List<AgentJobEvent>
        {
            CreateEvent(jobId, 1),
            CreateEvent(jobId, 2)
        };
        return new AgentJobSnapshot(
            new AgentRunJob
            {
                JobId = jobId,
                Request = new AgentRunRequest
                {
                    ConversationId = Guid.NewGuid(),
                    Task = "archive-fixture-task",
                    ProjectPath = "C:\\archive-fixture",
                    SourceIdentity = "archive-fixture-source"
                },
                Status = AgentJobStatus.Succeeded,
                RunStatus = AgentRunStatus.Succeeded,
                CurrentMessage = "archive-fixture-message",
                LastEventSequence = events.Count,
                CreatedAt = OldCompletionTime.AddMinutes(-10),
                StartedAt = OldCompletionTime.AddMinutes(-9),
                CompletedAt = OldCompletionTime
            },
            events)
        {
            Idempotency = new AgentJobIdempotency(new string('a', 64), new string('b', 64))
        };
    }

    private static AgentJobEvent CreateEvent(Guid jobId, long sequence) => new()
    {
        JobId = jobId,
        Sequence = sequence,
        Progress = new AgentRunProgress
        {
            RunId = Guid.NewGuid(),
            Status = AgentRunStatus.Developing,
            EventType = "archive.fixture",
            Message = "archive-fixture-event",
            WorkItemId = "archive-work-item",
            Role = "developer",
            Attempt = 1,
            Timestamp = OldCompletionTime.AddMinutes(-8).AddSeconds(sequence)
        }
    };

    private static async Task<string> WriteRuntimePolicyAsync(
        string root,
        string fileName,
        char attestationDigestCharacter = '1')
    {
        var path = Path.Combine(root, fileName);
        var bundle = new EventArchiveRestoreRuntimePolicyBundle(
            EventArchiveRestoreRuntimePolicyManager.SchemaVersion,
            new string('A', 64),
            new string('B', 64),
            new string('C', 64),
            new string('D', 64),
            new string('E', 64),
            new string('F', 64),
            new string(attestationDigestCharacter, 64));
        var json = JsonSerializer.Serialize(bundle, EventArchiveJson.CreatePersistenceOptions());
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes(json + "\n"));
        return path;
    }

    private static Task<RuntimeObservationTestInput> WriteRuntimeObservationAsync(
        string runtimePolicyPath,
        string root,
        string filePrefix,
        long observationSequence = 7,
        long bundleSequence = 5,
        long minimumObservationSequence = 1,
        bool imageDigestObserved = true,
        bool toolArtifactVerified = true,
        bool sandboxPolicyObserved = true,
        bool environmentPolicyObserved = true,
        bool egressPolicyObserved = true,
        bool workloadIdentityVerified = true,
        bool policyAttestationVerified = true,
        bool readOnlyMountProbePassed = true,
        bool sentinelSecretProbePassed = true,
        bool denyEgressProbePassed = true,
        DateTimeOffset? issuedAtUtc = null,
        DateTimeOffset? expiresAtUtc = null,
        IReadOnlyList<Guid>? revokedObservationIds = null) =>
        EventArchiveRestoreRuntimeObservationTestFactory.CreateAsync(
            runtimePolicyPath,
            root,
            filePrefix,
            observationSequence,
            bundleSequence,
            minimumObservationSequence,
            imageDigestObserved,
            toolArtifactVerified,
            sandboxPolicyObserved,
            environmentPolicyObserved,
            egressPolicyObserved,
            workloadIdentityVerified,
            policyAttestationVerified,
            readOnlyMountProbePassed,
            sentinelSecretProbePassed,
            denyEgressProbePassed,
            issuedAtUtc,
            expiresAtUtc,
            revokedObservationIds);

    private static bool TryCreateFileSymbolicLink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          PlatformNotSupportedException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCreateDirectorySymbolicLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          PlatformNotSupportedException or NotSupportedException)
        {
            return false;
        }
    }

    private static string SetRandomKey(string prefix)
    {
        var environment = $"{prefix}_{Guid.NewGuid():N}";
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            Environment.SetEnvironmentVariable(environment, Convert.ToBase64String(key));
            return environment;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static async Task<string[]> SnapshotFileHashesAsync(string root)
    {
        var values = new List<string>();
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .OrderBy(path => Path.GetRelativePath(root, path), StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            values.Add($"{relative}:{Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)))}");
        }
        return values.ToArray();
    }

    private sealed class ArchiveFixture : IDisposable
    {
        private readonly TemporaryDirectory _directory;

        private ArchiveFixture(
            TemporaryDirectory directory,
            string archivePath,
            string archiveKeyEnvironment,
            string runtimePolicyPath,
            RuntimeObservationTestInput runtimeObservation,
            AgentJobSnapshot snapshot)
        {
            _directory = directory;
            ArchivePath = archivePath;
            ArchiveKeyEnvironment = archiveKeyEnvironment;
            RuntimePolicyPath = runtimePolicyPath;
            RuntimeObservation = runtimeObservation;
            Snapshot = snapshot;
        }

        public string RootPath => _directory.Path;
        public string ArchivePath { get; }
        public string ArchiveKeyEnvironment { get; }
        public string RuntimePolicyPath { get; }
        public RuntimeObservationTestInput RuntimeObservation { get; }
        public AgentJobSnapshot Snapshot { get; }

        public static async Task<ArchiveFixture> CreateAsync()
        {
            var directory = new TemporaryDirectory();
            var archiveKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_ARCHIVE");
            try
            {
                var storePath = Path.Combine(directory.Path, "jobs");
                var planPath = Path.Combine(directory.Path, "retention-plan.json");
                var archivePath = Path.Combine(directory.Path, "archive");
                var snapshot = CreateSnapshot(Guid.NewGuid());
                await SaveSnapshotAsync(storePath, snapshot);
                await CreateCleanPlanAsync(storePath, planPath);
                var output = new StringWriter();
                var error = new StringWriter();
                var exitCode = await EventArchiveCommand.RunAsync(
                    [
                        "create", "--provider", "file", "--path", storePath,
                        "--plan", planPath, "--cutoff-utc", CutoffTime.ToString("O"),
                        "--archive", archivePath, "--key-env", archiveKeyEnvironment
                    ],
                    output,
                    error,
                    CancellationToken.None);
                Assert.Equal(EventArchiveCommand.SuccessExitCode, exitCode);
                Assert.Equal(string.Empty, error.ToString());
                var runtimePolicyPath = await WriteRuntimePolicyAsync(directory.Path, "runtime-policy.json");
                var runtimeObservation = await WriteRuntimeObservationAsync(
                    runtimePolicyPath,
                    directory.Path,
                    "runtime");
                return new ArchiveFixture(
                    directory,
                    archivePath,
                    archiveKeyEnvironment,
                    runtimePolicyPath,
                    runtimeObservation,
                    snapshot);
            }
            catch
            {
                Environment.SetEnvironmentVariable(archiveKeyEnvironment, null);
                directory.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(ArchiveKeyEnvironment, null);
            _directory.Dispose();
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"coding-agent-event-archive-restore-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
