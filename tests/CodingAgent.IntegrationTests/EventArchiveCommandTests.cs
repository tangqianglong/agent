using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using CodingAgent.EventArchive;
using CodingAgent.EventRetention;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class EventArchiveCommandTests
{
    private static readonly DateTimeOffset OldCompletionTime = DateTimeOffset.Parse("2026-07-01T00:05:00Z");
    private static readonly DateTimeOffset CutoffTime = DateTimeOffset.Parse("2026-08-01T00:00:00Z");

    [Fact]
    public async Task FileCreate_EncryptsPublishesAndImmediatelyVerifiesWithoutMutatingSource()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "evidence", "retention-plan.json");
        var archivePath = Path.Combine(directory.Path, "archives", "batch-0001");
        var jobId = Guid.NewGuid();
        const string secret = "archive-secret-prompt-9f5e";
        var snapshot = CreateSnapshot(jobId, AgentJobStatus.Succeeded, [CreateEvent(1), CreateEvent(2)]);
        snapshot.Job.Request.Task = secret;
        snapshot.Job.Request.ProjectPath = "C:\\secret-archive-project";
        await SaveSnapshotAsync(storePath, snapshot);
        await CreateCleanPlanAsync(storePath, planPath);
        var sourceFile = Path.Combine(storePath, $"{jobId:N}.json");
        var sourceBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(sourceFile)));
        var keyEnvironment = SetArchiveKey();
        try
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var exitCode = await EventArchiveCommand.RunAsync(
                BuildCreateArguments(storePath, planPath, archivePath, keyEnvironment, "--json"),
                output,
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.SuccessExitCode, exitCode);
            Assert.Equal(string.Empty, error.ToString());
            Assert.True(File.Exists(Path.Combine(archivePath, "manifest.json")));
            Assert.True(File.Exists(Path.Combine(archivePath, "segments", "00000001.cae")));
            using var result = JsonDocument.Parse(output.ToString());
            Assert.Equal("coding-agent-event-archive-manifest/v1", result.RootElement.GetProperty("schemaVersion").GetString());
            Assert.False(result.RootElement.GetProperty("sourceMutationEnabled").GetBoolean());
            Assert.False(result.RootElement.GetProperty("restoreMutationEnabled").GetBoolean());
            Assert.True(result.RootElement.GetProperty("verification").GetProperty("isClean").GetBoolean());

            var manifest = await File.ReadAllTextAsync(Path.Combine(archivePath, "manifest.json"));
            Assert.DoesNotContain(jobId.ToString(), manifest, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, manifest, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-archive-project", manifest, StringComparison.Ordinal);
            var ciphertext = await File.ReadAllBytesAsync(Path.Combine(archivePath, "segments", "00000001.cae"));
            Assert.False(ciphertext.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) >= 0);
            var sourceAfter = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(sourceFile)));
            Assert.Equal(sourceBefore, sourceAfter);
            Assert.Single(Directory.EnumerateFiles(storePath, "*.json", SearchOption.TopDirectoryOnly));

            var verifyOutput = new StringWriter();
            var verifyError = new StringWriter();
            var verifyExitCode = await EventArchiveCommand.RunAsync(
                ["verify", "--archive", archivePath, "--key-env", keyEnvironment, "--json"],
                verifyOutput,
                verifyError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.SuccessExitCode, verifyExitCode);
            Assert.Equal(string.Empty, verifyError.ToString());
            using var verification = JsonDocument.Parse(verifyOutput.ToString());
            Assert.True(verification.RootElement.GetProperty("readOnly").GetBoolean());
            Assert.False(verification.RootElement.GetProperty("restoreMutationEnabled").GetBoolean());
            Assert.True(verification.RootElement.GetProperty("integrity").GetProperty("isClean").GetBoolean());
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyEnvironment, null);
        }
    }

    [Fact]
    public async Task V2Plan_MatchingCandidateSetCreatesAndVerifiesArchive()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "retention-plan-v2.json");
        var archivePath = Path.Combine(directory.Path, "archive-v2");
        await SaveSnapshotAsync(
            storePath,
            CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1), CreateEvent(2)]));
        var bindingEnvironment = SetBindingKey();
        var archiveKeyEnvironment = SetArchiveKey();
        try
        {
            await CreateCleanPlanAsync(storePath, planPath, bindingEnvironment);
            var error = new StringWriter();
            var exitCode = await EventArchiveCommand.RunAsync(
                BuildCreateArguments(
                    storePath,
                    planPath,
                    archivePath,
                    archiveKeyEnvironment,
                    "--binding-key-env", bindingEnvironment),
                new StringWriter(),
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.SuccessExitCode, exitCode);
            Assert.Equal(string.Empty, error.ToString());
            using var manifest = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(archivePath, "manifest.json")));
            Assert.Equal(
                "coding-agent-event-retention-plan/v2",
                manifest.RootElement.GetProperty("planEvidence").GetProperty("schemaVersion").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(bindingEnvironment, null);
            Environment.SetEnvironmentVariable(archiveKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task V2Plan_RejectsSameAggregateMemberReplacement()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "retention-plan-v2.json");
        var archivePath = Path.Combine(directory.Path, "archive");
        var plannedJobId = Guid.NewGuid();
        await SaveSnapshotAsync(
            storePath,
            CreateSnapshot(plannedJobId, AgentJobStatus.Succeeded, [CreateEvent(1), CreateEvent(2)]));
        var bindingEnvironment = SetBindingKey();
        var archiveKeyEnvironment = SetArchiveKey();
        try
        {
            await CreateCleanPlanAsync(storePath, planPath, bindingEnvironment);
            File.Delete(Path.Combine(storePath, $"{plannedJobId:N}.json"));
            await SaveSnapshotAsync(
                storePath,
                CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1), CreateEvent(2)]));
            var error = new StringWriter();

            var exitCode = await EventArchiveCommand.RunAsync(
                BuildCreateArguments(
                    storePath,
                    planPath,
                    archivePath,
                    archiveKeyEnvironment,
                    "--binding-key-env", bindingEnvironment),
                new StringWriter(),
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
            Assert.Contains("candidate set", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(archivePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(bindingEnvironment, null);
            Environment.SetEnvironmentVariable(archiveKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task V2Plan_RejectsMissingAndWrongBindingKeys()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "retention-plan-v2.json");
        await SaveSnapshotAsync(
            storePath,
            CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1)]));
        var bindingEnvironment = SetBindingKey();
        var wrongBindingEnvironment = SetBindingKey();
        var archiveKeyEnvironment = SetArchiveKey();
        try
        {
            await CreateCleanPlanAsync(storePath, planPath, bindingEnvironment);
            var missingError = new StringWriter();
            var wrongError = new StringWriter();
            var missingExitCode = await EventArchiveCommand.RunAsync(
                BuildCreateArguments(
                    storePath,
                    planPath,
                    Path.Combine(directory.Path, "archive-missing"),
                    archiveKeyEnvironment),
                new StringWriter(),
                missingError,
                CancellationToken.None);
            var wrongExitCode = await EventArchiveCommand.RunAsync(
                BuildCreateArguments(
                    storePath,
                    planPath,
                    Path.Combine(directory.Path, "archive-wrong"),
                    archiveKeyEnvironment,
                    "--binding-key-env", wrongBindingEnvironment),
                new StringWriter(),
                wrongError,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, missingExitCode);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, wrongExitCode);
            Assert.Contains("requires --binding-key-env", missingError.ToString(), StringComparison.Ordinal);
            Assert.Contains("key identifier", wrongError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(directory.Path, "archive-missing")));
            Assert.False(Directory.Exists(Path.Combine(directory.Path, "archive-wrong")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(bindingEnvironment, null);
            Environment.SetEnvironmentVariable(wrongBindingEnvironment, null);
            Environment.SetEnvironmentVariable(archiveKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task V2PlanBindingJson_UnknownDuplicateAndMalformedFieldsFailClosed()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "retention-plan-v2.json");
        await SaveSnapshotAsync(
            storePath,
            CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1)]));
        var bindingEnvironment = SetBindingKey();
        var archiveKeyEnvironment = SetArchiveKey();
        try
        {
            await CreateCleanPlanAsync(storePath, planPath, bindingEnvironment);
            var original = await File.ReadAllTextAsync(planPath);
            using var plan = JsonDocument.Parse(original);
            var binding = plan.RootElement.GetProperty("membershipBinding");
            var scheme = binding.GetProperty("scheme").GetString()!;
            var commitment = binding.GetProperty("candidateSetHmacSha256").GetString()!;
            var schemeProperty = $"\"scheme\": \"{scheme}\"";
            var commitmentProperty = $"\"candidateSetHmacSha256\": \"{commitment}\"";
            var mutations = new[]
            {
                original.Replace(schemeProperty, $"{schemeProperty}, \"unexpected\": true", StringComparison.Ordinal),
                original.Replace(schemeProperty, $"{schemeProperty}, \"scheme\": \"{scheme}\"", StringComparison.Ordinal),
                original.Replace(commitmentProperty, "\"candidateSetHmacSha256\": \"00\"", StringComparison.Ordinal)
            };
            Assert.All(mutations, mutation => Assert.NotEqual(original, mutation));

            for (var index = 0; index < mutations.Length; index++)
            {
                await File.WriteAllTextAsync(planPath, mutations[index]);
                var archivePath = Path.Combine(directory.Path, $"archive-{index}");
                var exitCode = await EventArchiveCommand.RunAsync(
                    BuildCreateArguments(
                        storePath,
                        planPath,
                        archivePath,
                        archiveKeyEnvironment,
                        "--binding-key-env", bindingEnvironment),
                    new StringWriter(),
                    new StringWriter(),
                    CancellationToken.None);
                Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
                Assert.False(Directory.Exists(archivePath));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(bindingEnvironment, null);
            Environment.SetEnvironmentVariable(archiveKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task Verify_FailsClosedWhenCiphertextIsTampered()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var segmentPath = Path.Combine(fixture.ArchivePath, "segments", "00000001.cae");
        var bytes = await File.ReadAllBytesAsync(segmentPath);
        bytes[0] ^= 0x5A;
        await File.WriteAllBytesAsync(segmentPath, bytes);
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventArchiveCommand.RunAsync(
            ["verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment, "--json"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        using var report = JsonDocument.Parse(output.ToString());
        Assert.Equal(1, report.RootElement.GetProperty("integrity").GetProperty("ciphertextHashMismatches").GetInt32());
        Assert.False(report.RootElement.GetProperty("integrity").GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task Verify_RejectsWrongKeyWithoutEchoingSecret()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var wrongKeyEnvironment = $"CODING_AGENT_ARCHIVE_WRONG_{Guid.NewGuid():N}";
        const string secretKeyText = "wrong-key-secret-material";
        var wrongKey = SHA256.HashData(Encoding.UTF8.GetBytes(secretKeyText));
        Environment.SetEnvironmentVariable(wrongKeyEnvironment, Convert.ToBase64String(wrongKey));
        try
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var exitCode = await EventArchiveCommand.RunAsync(
                ["verify", "--archive", fixture.ArchivePath, "--key-env", wrongKeyEnvironment],
                output,
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
            Assert.Contains("key does not match", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secretKeyText, error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(wrongKey), error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(wrongKeyEnvironment, null);
            CryptographicOperations.ZeroMemory(wrongKey);
        }
    }

    [Fact]
    public async Task Verify_ReportsUnexpectedEntries()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.ArchivePath, "unexpected.txt"), "not part of manifest");
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventArchiveCommand.RunAsync(
            ["verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment, "--json"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        using var report = JsonDocument.Parse(output.ToString());
        Assert.True(report.RootElement.GetProperty("integrity").GetProperty("unexpectedEntries").GetInt32() > 0);
    }

    [Fact]
    public async Task Verify_RejectsUnmappedManifestPropertiesBeforeAuthentication()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var manifestPath = Path.Combine(fixture.ArchivePath, "manifest.json");
        var json = await File.ReadAllTextAsync(manifestPath);
        json = json.Insert(json.IndexOf('{') + 1, "\"unmappedSecurityPolicy\":\"ignore-me\",");
        await File.WriteAllTextAsync(manifestPath, json);
        var error = new StringWriter();

        var exitCode = await EventArchiveCommand.RunAsync(
            ["verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment],
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
        Assert.Contains("invalid JSON", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_RejectsDuplicateManifestPropertiesBeforeAuthentication()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var manifestPath = Path.Combine(fixture.ArchivePath, "manifest.json");
        var json = await File.ReadAllTextAsync(manifestPath);
        json = json.Insert(
            json.IndexOf('{') + 1,
            "\"schemaVersion\":\"coding-agent-event-archive-manifest/v1\",");
        await File.WriteAllTextAsync(manifestPath, json);
        var error = new StringWriter();

        var exitCode = await EventArchiveCommand.RunAsync(
            ["verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment],
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
        Assert.Contains("invalid JSON", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_RejectsAuthenticatedNonContiguousSegmentIndexes()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        await RewriteAuthenticatedManifestAsync(
            fixture,
            manifest => manifest with
            {
                Segments =
                [
                    manifest.Segments[0] with
                    {
                        Index = 2,
                        FileName = "segments/00000002.cae"
                    }
                ]
            });
        var error = new StringWriter();

        var exitCode = await EventArchiveCommand.RunAsync(
            ["verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment],
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
        Assert.Contains("non-contiguous segment metadata", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_RejectsAuthenticatedInvalidNonceLength()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        await RewriteAuthenticatedManifestAsync(
            fixture,
            manifest => manifest with
            {
                Segments =
                [
                    manifest.Segments[0] with
                    {
                        NonceBase64 = Convert.ToBase64String(new byte[EventArchiveCrypto.NonceBytes - 1])
                    }
                ]
            });
        var error = new StringWriter();

        var exitCode = await EventArchiveCommand.RunAsync(
            ["verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment],
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
        Assert.Contains("segment metadata", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public async Task Create_RefusesExistingArchiveAndPreservesSentinel()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "plan.json");
        var archivePath = Path.Combine(directory.Path, "archive");
        await SaveSnapshotAsync(storePath, CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1)]));
        await CreateCleanPlanAsync(storePath, planPath);
        Directory.CreateDirectory(archivePath);
        var sentinelPath = Path.Combine(archivePath, "sentinel.txt");
        await File.WriteAllTextAsync(sentinelPath, "preserve-me");
        var keyEnvironment = SetArchiveKey();
        try
        {
            var exitCode = await EventArchiveCommand.RunAsync(
                BuildCreateArguments(storePath, planPath, archivePath, keyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
            Assert.Equal("preserve-me", await File.ReadAllTextAsync(sentinelPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyEnvironment, null);
        }
    }

    [Fact]
    public async Task Create_RejectsArchiveInsideFileJobStore()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "plan.json");
        await SaveSnapshotAsync(storePath, CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1)]));
        await CreateCleanPlanAsync(storePath, planPath);
        var archivePath = Path.Combine(storePath, "archive");
        var keyEnvironment = SetArchiveKey();
        try
        {
            var error = new StringWriter();
            var exitCode = await EventArchiveCommand.RunAsync(
                BuildCreateArguments(storePath, planPath, archivePath, keyEnvironment),
                new StringWriter(),
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.UsageErrorExitCode, exitCode);
            Assert.Contains("must not overlap", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(archivePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyEnvironment, null);
        }
    }

    [Fact]
    public async Task Create_FailsWhenSourceNoLongerMatchesCleanPlan()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "plan.json");
        var archivePath = Path.Combine(directory.Path, "archive");
        var snapshot = CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1), CreateEvent(2)]);
        await SaveSnapshotAsync(storePath, snapshot);
        await CreateCleanPlanAsync(storePath, planPath);
        var changedEvents = new List<AgentJobEvent>
        {
            CreateEvent(1),
            CreateEvent(3)
        };
        foreach (var jobEvent in changedEvents)
            jobEvent.JobId = snapshot.Job.JobId;

        snapshot.Job.LastEventSequence = 3;
        snapshot = snapshot with { Events = changedEvents };
        await SaveSnapshotAsync(storePath, snapshot);
        var keyEnvironment = SetArchiveKey();
        try
        {
            var exitCode = await EventArchiveCommand.RunAsync(
                BuildCreateArguments(storePath, planPath, archivePath, keyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
            Assert.False(Directory.Exists(archivePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyEnvironment, null);
        }
    }

    [Fact]
    public async Task Create_RequiresExactReviewedCutoff()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "plan.json");
        var archivePath = Path.Combine(directory.Path, "archive");
        await SaveSnapshotAsync(storePath, CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1)]));
        await CreateCleanPlanAsync(storePath, planPath);
        var keyEnvironment = SetArchiveKey();
        try
        {
            var arguments = BuildCreateArguments(storePath, planPath, archivePath, keyEnvironment).ToList();
            var cutoffIndex = arguments.IndexOf("--cutoff-utc") + 1;
            arguments[cutoffIndex] = CutoffTime.AddDays(1).ToString("O");
            var exitCode = await EventArchiveCommand.RunAsync(
                arguments,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
            Assert.False(Directory.Exists(archivePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyEnvironment, null);
        }
    }

    [Fact]
    public async Task Create_EnforcesBoundedJobBatch()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "plan.json");
        var archivePath = Path.Combine(directory.Path, "archive");
        await SaveSnapshotAsync(storePath, CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1)]));
        await SaveSnapshotAsync(storePath, CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Failed, [CreateEvent(1)]));
        await CreateCleanPlanAsync(storePath, planPath);
        var keyEnvironment = SetArchiveKey();
        try
        {
            var exitCode = await EventArchiveCommand.RunAsync(
                BuildCreateArguments(storePath, planPath, archivePath, keyEnvironment, "--max-jobs", "1"),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
            Assert.False(Directory.Exists(archivePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyEnvironment, null);
        }
    }

    [Fact]
    public void CandidateDigest_IncludesOwnerIdentity()
    {
        var snapshot = CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1)]);
        var firstOwner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var secondOwner = new AgentResourceOwner(firstOwner.TenantIdSha256, new string('c', 64));

        var first = EventArchiveSourceValidation.CreateCandidate(
            snapshot with { Owner = firstOwner },
            OldCompletionTime);
        var second = EventArchiveSourceValidation.CreateCandidate(
            snapshot with { Owner = secondOwner },
            OldCompletionTime);

        Assert.NotEqual(first.JobMetadataDigest, second.JobMetadataDigest);
        Assert.Equal(first with { JobMetadataDigest = second.JobMetadataDigest }, second);
    }

    [Fact]
    public async Task Create_DetectsSourceChangeDuringSecondPassAndCleansOwnedStaging()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "plan-source");
        var planPath = Path.Combine(directory.Path, "plan.json");
        var archivePath = Path.Combine(directory.Path, "archive");
        var snapshot = CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1)]);
        await SaveSnapshotAsync(storePath, snapshot);
        await CreateCleanPlanAsync(storePath, planPath);
        var candidate = EventArchiveSourceValidation.CreateCandidate(snapshot, OldCompletionTime);
        var source = new ChangingArchiveSource(candidate, snapshot);
        var options = new EventArchiveOptions(
            EventArchiveOperation.Create,
            EventArchiveProvider.File,
            storePath,
            EventArchiveCommand.DefaultConnectionStringEnvironmentVariable,
            planPath,
            archivePath,
            "UNUSED_TEST_KEY",
            null,
            CutoffTime,
            24,
            1000,
            250,
            1000,
            4 * 1024 * 1024,
            30,
            false);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
                EventArchiveCreator.CreateAsync(source, options, key, CancellationToken.None));
            Assert.False(Directory.Exists(archivePath));
            Assert.Empty(Directory.EnumerateDirectories(directory.Path, ".coding-agent-event-archive-*", SearchOption.AllDirectories));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            await source.DisposeAsync();
        }
    }

    [Fact]
    public async Task MissingKeyEnvironment_ReturnsReadWriteFailureWithoutArtifact()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var planPath = Path.Combine(directory.Path, "plan.json");
        var archivePath = Path.Combine(directory.Path, "archive");
        await SaveSnapshotAsync(storePath, CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1)]));
        await CreateCleanPlanAsync(storePath, planPath);
        var missingEnvironment = $"CODING_AGENT_ARCHIVE_MISSING_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(missingEnvironment, null);
        var error = new StringWriter();

        var exitCode = await EventArchiveCommand.RunAsync(
            BuildCreateArguments(storePath, planPath, archivePath, missingEnvironment),
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.ReadWriteFailureExitCode, exitCode);
        Assert.Contains(missingEnvironment, error.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(archivePath));
    }

    [Fact]
    public async Task DirectKeyAndSqlConnectionStringAreRejectedWithoutEchoingValues()
    {
        const string key = "direct-super-secret-key";
        const string bindingKey = "direct-super-secret-binding-key";
        const string connectionString = "Server=secret-host;Password=secret-password";
        var keyError = new StringWriter();
        var bindingError = new StringWriter();
        var connectionError = new StringWriter();

        var keyExitCode = await EventArchiveCommand.RunAsync(
            ["verify", "--archive", "archive", "--key", key],
            new StringWriter(),
            keyError,
            CancellationToken.None);
        var bindingExitCode = await EventArchiveCommand.RunAsync(
            ["create", $"--binding-key={bindingKey}"],
            new StringWriter(),
            bindingError,
            CancellationToken.None);
        var connectionExitCode = await EventArchiveCommand.RunAsync(
            ["create", $"--connection-string={connectionString}"],
            new StringWriter(),
            connectionError,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.UsageErrorExitCode, keyExitCode);
        Assert.Equal(EventArchiveCommand.UsageErrorExitCode, bindingExitCode);
        Assert.Equal(EventArchiveCommand.UsageErrorExitCode, connectionExitCode);
        Assert.DoesNotContain(key, keyError.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(bindingKey, bindingError.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(connectionString, connectionError.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-password", connectionError.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlModeMissingConnectionEnvironmentFailsBeforeAnyArchiveWrite()
    {
        using var directory = new TemporaryDirectory();
        var planPath = Path.Combine(directory.Path, "plan.json");
        await File.WriteAllTextAsync(planPath, "{}");
        var archivePath = Path.Combine(directory.Path, "archive");
        var connectionEnvironment = $"CODING_AGENT_SQL_MISSING_{Guid.NewGuid():N}";
        var keyEnvironment = SetArchiveKey();
        Environment.SetEnvironmentVariable(connectionEnvironment, null);
        try
        {
            var error = new StringWriter();
            var exitCode = await EventArchiveCommand.RunAsync(
                [
                    "create", "--provider", "sqlserver", "--plan", planPath,
                    "--cutoff-utc", CutoffTime.ToString("O"), "--archive", archivePath,
                    "--key-env", keyEnvironment, "--connection-string-env", connectionEnvironment
                ],
                new StringWriter(),
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.ReadWriteFailureExitCode, exitCode);
            Assert.Contains(connectionEnvironment, error.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(archivePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyEnvironment, null);
        }
    }

    [Fact]
    public async Task Verify_WritesAuthenticatedDetachedEvidenceWithoutMutatingArchive()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var evidencePath = Path.Combine(Path.GetDirectoryName(fixture.ArchivePath)!, "evidence", "verification.json");
        var archiveBefore = await SnapshotFileHashesAsync(fixture.ArchivePath);
        var evidenceKeyEnvironment = SetEvidenceKey();
        try
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var exitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                    "--evidence", evidencePath, "--evidence-key-env", evidenceKeyEnvironment, "--json"
                ],
                output,
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.SuccessExitCode, exitCode);
            Assert.Equal(string.Empty, error.ToString());
            Assert.True(File.Exists(evidencePath));
            var evidence = JsonSerializer.Deserialize<EventArchiveVerificationEvidence>(
                await File.ReadAllBytesAsync(evidencePath),
                EventArchiveJson.CreatePersistenceOptions())
                ?? throw new InvalidOperationException("Verification evidence could not be loaded.");
            Assert.Equal(EventArchiveVerificationEvidenceWriter.SchemaVersion, evidence.SchemaVersion);
            Assert.True(evidence.Authentication.IsAuthenticated);
            Assert.Equal(EventArchiveVerificationEvidenceWriter.AuthenticationAlgorithm, evidence.Authentication.Algorithm);
            Assert.NotEqual(evidence.Subject.ArchiveKeyId, evidence.Authentication.KeyId);
            Assert.Equal(64, evidence.Subject.ManifestSha256.Length);
            Assert.Equal(64, evidence.Subject.ArchiveContentTreeSha256.Length);
            Assert.Equal(2, evidence.Subject.ArchiveContentTreeEntries);
            Assert.Equal(64, evidence.Verifier.ArtifactSha256.Length);
            Assert.True(evidence.Verification.Integrity.IsClean);
            Assert.Contains(evidence.Limitations, item => item.Contains("does not prove later archive immutability", StringComparison.Ordinal));
            var evidenceKey = Convert.FromBase64String(
                Environment.GetEnvironmentVariable(evidenceKeyEnvironment)
                ?? throw new InvalidOperationException("Evidence test key is missing."));
            try
            {
                Assert.True(EventArchiveVerificationEvidenceWriter.VerifyAuthentication(evidence, evidenceKey));
                var tampered = evidence with
                {
                    Subject = evidence.Subject with { ArchiveContentTreeSha256 = new string('A', 64) }
                };
                Assert.False(EventArchiveVerificationEvidenceWriter.VerifyAuthentication(tampered, evidenceKey));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(evidenceKey);
            }
            Assert.Equal(archiveBefore, await SnapshotFileHashesAsync(fixture.ArchivePath));
            Assert.Empty(Directory.EnumerateFiles(
                Path.GetDirectoryName(evidencePath)!,
                ".coding-agent-event-archive-evidence-*",
                SearchOption.TopDirectoryOnly));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task Verify_CanWriteExplicitlyUnauthenticatedEvidence()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var evidencePath = Path.Combine(Path.GetDirectoryName(fixture.ArchivePath)!, "unauthenticated-evidence.json");

        var exitCode = await EventArchiveCommand.RunAsync(
            [
                "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                "--evidence", evidencePath
            ],
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.SuccessExitCode, exitCode);
        var evidence = JsonSerializer.Deserialize<EventArchiveVerificationEvidence>(
            await File.ReadAllBytesAsync(evidencePath),
            EventArchiveJson.CreatePersistenceOptions())
            ?? throw new InvalidOperationException("Verification evidence could not be loaded.");
        Assert.False(evidence.Authentication.IsAuthenticated);
        Assert.Equal("none", evidence.Authentication.Algorithm);
        Assert.Null(evidence.Authentication.KeyId);
        Assert.Null(evidence.Authentication.EvidenceHmacSha256);
        Assert.Contains(evidence.Limitations, item => item.Contains("not authenticated", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Verify_EvidenceNeverOverwritesAndMustRemainOutsideArchiveTree()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var existingEvidencePath = Path.Combine(parent, "existing-evidence.json");
        const string sentinel = "operator-reviewed-evidence";
        await File.WriteAllTextAsync(existingEvidencePath, sentinel);
        var existingError = new StringWriter();
        var existingExitCode = await EventArchiveCommand.RunAsync(
            [
                "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                "--evidence", existingEvidencePath
            ],
            new StringWriter(),
            existingError,
            CancellationToken.None);

        var nestedEvidencePath = Path.Combine(fixture.ArchivePath, "verification-evidence.json");
        var nestedError = new StringWriter();
        var nestedExitCode = await EventArchiveCommand.RunAsync(
            [
                "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                "--evidence", nestedEvidencePath
            ],
            new StringWriter(),
            nestedError,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, existingExitCode);
        Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, nestedExitCode);
        Assert.Equal(sentinel, await File.ReadAllTextAsync(existingEvidencePath));
        Assert.False(File.Exists(nestedEvidencePath));
        Assert.Contains("never overwrites", existingError.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("detached", nestedError.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_RejectsReusedOrDirectEvidenceKeysWithoutEchoingSecret()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var evidencePath = Path.Combine(Path.GetDirectoryName(fixture.ArchivePath)!, "verification.json");
        var reusedEnvironment = $"CODING_AGENT_EVIDENCE_KEY_{Guid.NewGuid():N}";
        var encodedArchiveKey = Environment.GetEnvironmentVariable(fixture.KeyEnvironment)
            ?? throw new InvalidOperationException("Archive test key is missing.");
        Environment.SetEnvironmentVariable(reusedEnvironment, encodedArchiveKey);
        const string directSecret = "direct-evidence-secret-that-must-not-be-echoed";
        try
        {
            var reusedError = new StringWriter();
            var reusedExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                    "--evidence", evidencePath, "--evidence-key-env", reusedEnvironment
                ],
                new StringWriter(),
                reusedError,
                CancellationToken.None);
            var directError = new StringWriter();
            var directExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                    "--evidence", evidencePath, "--evidence-key", directSecret
                ],
                new StringWriter(),
                directError,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, reusedExitCode);
            Assert.Equal(EventArchiveCommand.UsageErrorExitCode, directExitCode);
            Assert.False(File.Exists(evidencePath));
            Assert.Contains("distinct", reusedError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(encodedArchiveKey, reusedError.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(directSecret, directError.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(reusedEnvironment, null);
        }
    }

    [Fact]
    public async Task Verify_DoesNotWriteEvidenceForDirtyArchive()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fixture.ArchivePath, "unexpected.txt"), "unexpected");
        var evidencePath = Path.Combine(Path.GetDirectoryName(fixture.ArchivePath)!, "verification.json");

        var exitCode = await EventArchiveCommand.RunAsync(
            [
                "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                "--evidence", evidencePath
            ],
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
        Assert.False(File.Exists(evidencePath));
    }

    [Fact]
    public async Task Verify_RejectsCreateOnlyEnvironmentOptions()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var bindingError = new StringWriter();
        var bindingExitCode = await EventArchiveCommand.RunAsync(
            [
                "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                "--binding-key-env", "UNUSED_BINDING_KEY"
            ],
            new StringWriter(),
            bindingError,
            CancellationToken.None);
        var connectionError = new StringWriter();
        var connectionExitCode = await EventArchiveCommand.RunAsync(
            [
                "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                "--connection-string-env", "UNUSED_CONNECTION_STRING"
            ],
            new StringWriter(),
            connectionError,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.UsageErrorExitCode, bindingExitCode);
        Assert.Equal(EventArchiveCommand.UsageErrorExitCode, connectionExitCode);
        Assert.Contains("verify accepts only", bindingError.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("verify accepts only", connectionError.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VerifyEvidence_AcceptsAuthenticatedEvidenceForOriginalAndIndependentCopyWithoutMutatingInputs()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "detached", "verification.json");
        var copyPath = Path.Combine(parent, "archive-copy");
        var evidenceKeyEnvironment = SetEvidenceKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            CopyDirectory(fixture.ArchivePath, copyPath);
            var originalBefore = await SnapshotFileHashesAsync(fixture.ArchivePath);
            var copyBefore = await SnapshotFileHashesAsync(copyPath);
            var evidenceBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(evidencePath)));

            foreach (var archivePath in new[] { fixture.ArchivePath, copyPath })
            {
                var output = new StringWriter();
                var error = new StringWriter();
                var exitCode = await EventArchiveCommand.RunAsync(
                    [
                        "verify-evidence", "--archive", archivePath, "--evidence", evidencePath,
                        "--evidence-key-env", evidenceKeyEnvironment, "--json"
                    ],
                    output,
                    error,
                    CancellationToken.None);

                Assert.Equal(EventArchiveCommand.SuccessExitCode, exitCode);
                Assert.Equal(string.Empty, error.ToString());
                var report = JsonSerializer.Deserialize<EventArchiveVerificationEvidenceCheckReport>(
                    output.ToString(),
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new InvalidOperationException("Evidence check report could not be loaded.");
                Assert.Equal(EventArchiveVerificationEvidenceVerifier.SchemaVersion, report.SchemaVersion);
                Assert.True(report.ReadOnly);
                Assert.True(report.EvidenceAuthenticated);
                Assert.Equal(
                    EventArchiveVerificationEvidenceCompatibilityPolicy.BuiltInMode,
                    report.Compatibility.Mode);
                Assert.Equal(
                    EventArchiveVerificationEvidenceCompatibilityPolicy.BuiltInPolicySchemaVersion,
                    report.Compatibility.PolicySchemaVersion);
                Assert.Null(report.Compatibility.PolicyId);
                Assert.True(report.Compatibility.PolicyTimeWindowValid);
                Assert.True(report.Compatibility.EvidenceSchemaAllowed);
                Assert.True(report.Compatibility.ManifestSchemaAllowed);
                Assert.True(report.Compatibility.VerificationSchemaAllowed);
                Assert.True(report.Compatibility.VerifierArtifactAllowed);
                Assert.True(report.Compatibility.IsSatisfied);
                Assert.True(report.Integrity.EvidenceAuthenticationValid);
                Assert.True(report.Integrity.ManifestSha256Matches);
                Assert.True(report.Integrity.ArchiveContentTreeSha256Matches);
                Assert.True(report.Integrity.ArchiveContentTreeEntryCountMatches);
                Assert.True(report.Integrity.ManifestArchiveIdMatches);
                Assert.True(report.Integrity.ManifestArchiveKeyIdMatches);
                Assert.True(report.Integrity.IsClean);
            }

            Assert.Equal(originalBefore, await SnapshotFileHashesAsync(fixture.ArchivePath));
            Assert.Equal(copyBefore, await SnapshotFileHashesAsync(copyPath));
            Assert.Equal(evidenceBefore, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(evidencePath))));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_DetectsSegmentAndManifestCopyDrift()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var segmentCopy = Path.Combine(parent, "segment-copy");
            CopyDirectory(fixture.ArchivePath, segmentCopy);
            await File.AppendAllTextAsync(
                Path.Combine(segmentCopy, "segments", "00000001.cae"),
                "copy-drift");
            var segmentOutput = new StringWriter();
            var segmentExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", segmentCopy, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment, "--json"
                ],
                segmentOutput,
                new StringWriter(),
                CancellationToken.None);
            var segmentReport = JsonSerializer.Deserialize<EventArchiveVerificationEvidenceCheckReport>(
                segmentOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;

            var manifestCopy = Path.Combine(parent, "manifest-copy");
            CopyDirectory(fixture.ArchivePath, manifestCopy);
            await File.AppendAllTextAsync(Path.Combine(manifestCopy, EventArchiveCreator.ManifestFileName), " ");
            var manifestOutput = new StringWriter();
            var manifestExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", manifestCopy, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment, "--json"
                ],
                manifestOutput,
                new StringWriter(),
                CancellationToken.None);
            var manifestReport = JsonSerializer.Deserialize<EventArchiveVerificationEvidenceCheckReport>(
                manifestOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, segmentExitCode);
            Assert.True(segmentReport.Integrity.ManifestSha256Matches);
            Assert.False(segmentReport.Integrity.ArchiveContentTreeSha256Matches);
            Assert.False(segmentReport.Integrity.IsClean);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, manifestExitCode);
            Assert.False(manifestReport.Integrity.ManifestSha256Matches);
            Assert.False(manifestReport.Integrity.ArchiveContentTreeSha256Matches);
            Assert.False(manifestReport.Integrity.IsClean);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_FailsClosedForMissingWrongOrUnauthenticatedEvidenceKey()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var authenticatedPath = Path.Combine(parent, "authenticated.json");
        var unauthenticatedPath = Path.Combine(parent, "unauthenticated.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        var wrongKeyEnvironment = SetEvidenceKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, authenticatedPath, evidenceKeyEnvironment);
            var missingOutput = new StringWriter();
            var missingExitCode = await EventArchiveCommand.RunAsync(
                ["verify-evidence", "--archive", fixture.ArchivePath, "--evidence", authenticatedPath, "--json"],
                missingOutput,
                new StringWriter(),
                CancellationToken.None);
            var missingReport = JsonSerializer.Deserialize<EventArchiveVerificationEvidenceCheckReport>(
                missingOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;

            var wrongOutput = new StringWriter();
            var wrongExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", authenticatedPath,
                    "--evidence-key-env", wrongKeyEnvironment, "--json"
                ],
                wrongOutput,
                new StringWriter(),
                CancellationToken.None);
            var wrongReport = JsonSerializer.Deserialize<EventArchiveVerificationEvidenceCheckReport>(
                wrongOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;

            var createUnauthenticatedExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                    "--evidence", unauthenticatedPath
                ],
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            var unauthenticatedOutput = new StringWriter();
            var unauthenticatedExitCode = await EventArchiveCommand.RunAsync(
                ["verify-evidence", "--archive", fixture.ArchivePath, "--evidence", unauthenticatedPath, "--json"],
                unauthenticatedOutput,
                new StringWriter(),
                CancellationToken.None);
            var unauthenticatedReport = JsonSerializer.Deserialize<EventArchiveVerificationEvidenceCheckReport>(
                unauthenticatedOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, missingExitCode);
            Assert.True(missingReport.EvidenceAuthenticated);
            Assert.False(missingReport.Integrity.EvidenceAuthenticationValid);
            Assert.False(missingReport.Integrity.IsClean);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, wrongExitCode);
            Assert.False(wrongReport.Integrity.EvidenceAuthenticationValid);
            Assert.False(wrongReport.Integrity.IsClean);
            Assert.Equal(EventArchiveCommand.SuccessExitCode, createUnauthenticatedExitCode);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, unauthenticatedExitCode);
            Assert.False(unauthenticatedReport.EvidenceAuthenticated);
            Assert.False(unauthenticatedReport.Integrity.EvidenceAuthenticationValid);
            Assert.False(unauthenticatedReport.Integrity.IsClean);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
            Environment.SetEnvironmentVariable(wrongKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_RejectsAuthenticatedEvidenceTamperingAcrossSubjectVerifierAndCounters()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var evidence = JsonSerializer.Deserialize<EventArchiveVerificationEvidence>(
                await File.ReadAllBytesAsync(evidencePath),
                EventArchiveJson.CreatePersistenceOptions())!;
            var mutations = new EventArchiveVerificationEvidence[]
            {
                evidence with
                {
                    Subject = evidence.Subject with
                    {
                        ArchiveContentTreeSha256 = DifferentHex(evidence.Subject.ArchiveContentTreeSha256)
                    }
                },
                evidence with
                {
                    Verifier = evidence.Verifier with
                    {
                        ArtifactSha256 = DifferentHex(evidence.Verifier.ArtifactSha256)
                    }
                },
                evidence with
                {
                    Verification = evidence.Verification with
                    {
                        Integrity = evidence.Verification.Integrity with
                        {
                            ManifestErrors = 1,
                            IsClean = false
                        }
                    }
                }
            };

            for (var index = 0; index < mutations.Length; index++)
            {
                var tamperedPath = Path.Combine(parent, $"tampered-{index}.json");
                await File.WriteAllBytesAsync(
                    tamperedPath,
                    JsonSerializer.SerializeToUtf8Bytes(
                        mutations[index],
                        EventArchiveJson.CreatePersistenceOptions(indented: true)));
                var exitCode = await EventArchiveCommand.RunAsync(
                    [
                        "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", tamperedPath,
                        "--evidence-key-env", evidenceKeyEnvironment
                    ],
                    new StringWriter(),
                    new StringWriter(),
                    CancellationToken.None);
                Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_UsesStrictJsonAndRejectsUnknownOrDuplicateProperties()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var json = await File.ReadAllTextAsync(evidencePath);
            var invalidDocuments = new[]
            {
                json.Insert(json.IndexOf('{') + 1, "\"unexpected\":true,"),
                json.Insert(
                    json.IndexOf('{') + 1,
                    $"\"schemaVersion\":\"{EventArchiveVerificationEvidenceWriter.SchemaVersion}\",")
            };
            for (var index = 0; index < invalidDocuments.Length; index++)
            {
                var invalidPath = Path.Combine(parent, $"invalid-{index}.json");
                await File.WriteAllTextAsync(invalidPath, invalidDocuments[index]);
                var error = new StringWriter();
                var exitCode = await EventArchiveCommand.RunAsync(
                    [
                        "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", invalidPath,
                        "--evidence-key-env", evidenceKeyEnvironment
                    ],
                    new StringWriter(),
                    error,
                    CancellationToken.None);
                Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
                Assert.Contains("invalid JSON", error.ToString(), StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_RejectsNestedEvidenceAndUnexpectedEntries()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var nestedEvidencePath = Path.Combine(fixture.ArchivePath, "nested-evidence.json");
            File.Copy(evidencePath, nestedEvidencePath);
            var nestedError = new StringWriter();
            var nestedExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", nestedEvidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment
                ],
                new StringWriter(),
                nestedError,
                CancellationToken.None);
            File.Delete(nestedEvidencePath);

            var extraEntryCopy = Path.Combine(parent, "extra-entry-copy");
            CopyDirectory(fixture.ArchivePath, extraEntryCopy);
            await File.WriteAllTextAsync(Path.Combine(extraEntryCopy, "unexpected.txt"), "unexpected");
            var extraError = new StringWriter();
            var extraExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", extraEntryCopy, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment
                ],
                new StringWriter(),
                extraError,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, nestedExitCode);
            Assert.Contains("detached", nestedError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, extraExitCode);
            Assert.Contains("archive", extraError.ToString(), StringComparison.OrdinalIgnoreCase);


        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [ArchiveSymbolicLinkTheory]
    [InlineData("archive", "reparse")]
    [InlineData("manifest", "reparse")]
    [InlineData("segments", "reparse")]
    [InlineData("segment", "reparse")]
    [InlineData("evidence", "reparse")]
    [InlineData("unexpected-root-entry", "archive root")]
    [InlineData("unexpected-segment-entry", "segment set")]
    public async Task VerifyEvidence_RejectsSymbolicLinksWithoutChangingBoundSource(
        string placement,
        string expectedDiagnostic)
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        var links = new List<(string Path, bool IsDirectory)>();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var manifestPath = Path.Combine(fixture.ArchivePath, "manifest.json");
            var segmentsPath = Path.Combine(fixture.ArchivePath, "segments");
            var segmentPath = Path.Combine(segmentsPath, "00000001.cae");
            Assert.Equal(new[] { segmentPath }, Directory.GetFiles(segmentsPath));
            var sourceHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in new[] { manifestPath, segmentPath, evidencePath })
            {
                sourceHashes.Add(path, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))));
            }
            var original = await VerifyAsync(fixture.ArchivePath, evidencePath);
            Assert.Equal(EventArchiveCommand.SuccessExitCode, original.ExitCode);
            Assert.Equal(string.Empty, original.Error);

            var archivePath = Path.Combine(parent, "linked-copy");
            var selectedEvidencePath = evidencePath;
            if (placement == "archive")
            {
                CreateLink(archivePath, fixture.ArchivePath, isDirectory: true);
            }
            else
            {
                Directory.CreateDirectory(archivePath);
                var copiedManifest = Path.Combine(archivePath, "manifest.json");
                if (placement == "manifest") CreateLink(copiedManifest, manifestPath, isDirectory: false);
                else File.Copy(manifestPath, copiedManifest);

                var copiedSegments = Path.Combine(archivePath, "segments");
                if (placement == "segments") CreateLink(copiedSegments, segmentsPath, isDirectory: true);
                else
                {
                    Directory.CreateDirectory(copiedSegments);
                    var copiedSegment = Path.Combine(copiedSegments, "00000001.cae");
                    if (placement == "segment") CreateLink(copiedSegment, segmentPath, isDirectory: false);
                    else File.Copy(segmentPath, copiedSegment);
                }

                if (placement is "unexpected-root-entry" or "unexpected-segment-entry")
                {
                    var extraParent = placement == "unexpected-root-entry" ? archivePath : copiedSegments;
                    CreateLink(Path.Combine(extraParent, "segment-link.cae"), segmentPath, isDirectory: false);
                }
                if (placement == "evidence")
                {
                    selectedEvidencePath = Path.Combine(parent, "linked-evidence.json");
                    CreateLink(selectedEvidencePath, evidencePath, isDirectory: false);
                }
            }
            Assert.Single(links);
            var result = await VerifyAsync(archivePath, selectedEvidencePath);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, result.ExitCode);
            Assert.Contains(expectedDiagnostic, result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(parent, result.Error, StringComparison.OrdinalIgnoreCase);
            foreach (var (path, hash) in sourceHashes)
            {
                Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))));
            }
            var after = await VerifyAsync(fixture.ArchivePath, evidencePath);
            Assert.Equal(EventArchiveCommand.SuccessExitCode, after.ExitCode);
            Assert.Equal(string.Empty, after.Error);

            void CreateLink(string path, string target, bool isDirectory)
            {
                if (isDirectory) Directory.CreateSymbolicLink(path, target);
                else File.CreateSymbolicLink(path, target);
                links.Add((path, isDirectory));
                Assert.True((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0);
            }

            async Task<(int ExitCode, string Error)> VerifyAsync(string archive, string evidence)
            {
                var error = new StringWriter();
                var exitCode = await EventArchiveCommand.RunAsync(
                    [
                        "verify-evidence", "--archive", archive, "--evidence", evidence,
                        "--evidence-key-env", evidenceKeyEnvironment
                    ],
                    new StringWriter(),
                    error,
                    CancellationToken.None);
                return (exitCode, error.ToString());
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
            // Unlink before recursive fixture cleanup; never traverse the source target.
            foreach (var (path, isDirectory) in links)
            {
                if (isDirectory) Directory.Delete(path, recursive: false);
                else File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task VerifyEvidence_RejectsArchiveKeyCreateOptionsAndDirectSecretWithoutEcho()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        const string directSecret = "detached-reader-secret-must-not-be-echoed";
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var archiveKeyError = new StringWriter();
            var archiveKeyExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--key-env", fixture.KeyEnvironment
                ],
                new StringWriter(),
                archiveKeyError,
                CancellationToken.None);
            var providerError = new StringWriter();
            var providerExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--provider", "file"
                ],
                new StringWriter(),
                providerError,
                CancellationToken.None);
            var directError = new StringWriter();
            var directExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--evidence-key", directSecret
                ],
                new StringWriter(),
                directError,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.UsageErrorExitCode, archiveKeyExitCode);
            Assert.Equal(EventArchiveCommand.UsageErrorExitCode, providerExitCode);
            Assert.Equal(EventArchiveCommand.UsageErrorExitCode, directExitCode);
            Assert.Contains("never accepts the archive key", archiveKeyError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("source options", providerError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Direct verification evidence keys", directError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(directSecret, directError.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task CreateAndVerify_RejectVerifierPolicyOptions()
    {
        var archivePath = Path.Combine(Path.GetTempPath(), $"archive-{Guid.NewGuid():N}");
        var policyPath = Path.Combine(Path.GetTempPath(), $"verifier-policy-{Guid.NewGuid():N}.json");
        var digest = new string('A', 64);

        var createError = new StringWriter();
        var createExitCode = await EventArchiveCommand.RunAsync(
            [
                "create", "--archive", archivePath,
                "--verifier-policy", policyPath,
                "--verifier-policy-sha256", digest
            ],
            new StringWriter(),
            createError,
            CancellationToken.None);
        var verifyError = new StringWriter();
        var verifyExitCode = await EventArchiveCommand.RunAsync(
            [
                "verify", "--archive", archivePath,
                "--verifier-policy", policyPath,
                "--verifier-policy-sha256", digest
            ],
            new StringWriter(),
            verifyError,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.UsageErrorExitCode, createExitCode);
        Assert.Equal(EventArchiveCommand.UsageErrorExitCode, verifyExitCode);
        Assert.Contains("create does not accept", createError.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("only by verify-evidence", verifyError.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VerifyEvidence_AcceptsDigestPinnedReviewedVerifierPolicyWithoutMutatingInputs()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var policyPath = Path.Combine(parent, "policies", "reviewed-verifiers.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var evidence = await LoadEvidenceAsync(evidencePath);
            var policy = CreateVerifierPolicy(evidence.Verifier);
            var policySha256 = await WritePolicyAsync(policyPath, policy);
            var archiveBefore = await SnapshotFileHashesAsync(fixture.ArchivePath);
            var evidenceBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(evidencePath)));
            var policyBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(policyPath)));
            var output = new StringWriter();
            var error = new StringWriter();

            var exitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--verifier-policy", policyPath,
                    "--verifier-policy-sha256", policySha256,
                    "--json"
                ],
                output,
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.SuccessExitCode, exitCode);
            Assert.Equal(string.Empty, error.ToString());
            var report = JsonSerializer.Deserialize<EventArchiveVerificationEvidenceCheckReport>(
                output.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.Equal(EventArchiveVerificationEvidenceVerifier.SchemaVersion, report.SchemaVersion);
            Assert.Equal(
                EventArchiveVerificationEvidenceCompatibilityPolicy.ExternalMode,
                report.Compatibility.Mode);
            Assert.Equal(
                EventArchiveVerificationEvidenceCompatibilityPolicy.ExternalPolicySchemaVersion,
                report.Compatibility.PolicySchemaVersion);
            Assert.Equal(policy.PolicyId, report.Compatibility.PolicyId);
            Assert.Equal(policySha256, report.Compatibility.TrustRootSha256);
            Assert.True(report.Compatibility.PolicyTimeWindowValid);
            Assert.True(report.Compatibility.EvidenceSchemaAllowed);
            Assert.True(report.Compatibility.ManifestSchemaAllowed);
            Assert.True(report.Compatibility.VerificationSchemaAllowed);
            Assert.True(report.Compatibility.VerifierArtifactAllowed);
            Assert.True(report.Compatibility.IsSatisfied);
            Assert.True(report.Integrity.IsClean);
            Assert.Equal(archiveBefore, await SnapshotFileHashesAsync(fixture.ArchivePath));
            Assert.Equal(evidenceBefore, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(evidencePath))));
            Assert.Equal(policyBefore, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(policyPath))));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_PolicyFailsClosedForUntrustedVerifierAndExpiredWindow()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var policyPath = Path.Combine(parent, "reviewed-verifiers.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var evidence = await LoadEvidenceAsync(evidencePath);
            var untrustedPolicy = CreateVerifierPolicy(
                evidence.Verifier with { ArtifactSha256 = DifferentHex(evidence.Verifier.ArtifactSha256) });
            var untrustedDigest = await WritePolicyAsync(policyPath, untrustedPolicy);
            var untrustedOutput = new StringWriter();

            var untrustedExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--verifier-policy", policyPath,
                    "--verifier-policy-sha256", untrustedDigest,
                    "--json"
                ],
                untrustedOutput,
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, untrustedExitCode);
            var untrustedReport = JsonSerializer.Deserialize<EventArchiveVerificationEvidenceCheckReport>(
                untrustedOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.False(untrustedReport.Compatibility.VerifierArtifactAllowed);
            Assert.False(untrustedReport.Compatibility.IsSatisfied);
            Assert.False(untrustedReport.Integrity.IsClean);

            var expiredPolicy = CreateVerifierPolicy(
                evidence.Verifier,
                DateTimeOffset.UtcNow.AddDays(-2),
                DateTimeOffset.UtcNow.AddDays(-1));
            var expiredDigest = await WritePolicyAsync(policyPath, expiredPolicy, overwrite: true);
            var expiredOutput = new StringWriter();
            var expiredExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--verifier-policy", policyPath,
                    "--verifier-policy-sha256", expiredDigest,
                    "--json"
                ],
                expiredOutput,
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, expiredExitCode);
            var expiredReport = JsonSerializer.Deserialize<EventArchiveVerificationEvidenceCheckReport>(
                expiredOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.False(expiredReport.Compatibility.PolicyTimeWindowValid);
            Assert.True(expiredReport.Compatibility.VerifierArtifactAllowed);
            Assert.False(expiredReport.Compatibility.IsSatisfied);
            Assert.False(expiredReport.Integrity.IsClean);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task VerifyEvidence_PolicyRequiresPinnedStrictSupportedDetachedArtifact()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var policyPath = Path.Combine(parent, "reviewed-verifiers.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var evidence = await LoadEvidenceAsync(evidencePath);
            var policy = CreateVerifierPolicy(evidence.Verifier);
            var policyDigest = await WritePolicyAsync(policyPath, policy);

            var missingDigestError = new StringWriter();
            var missingDigestExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--verifier-policy", policyPath
                ],
                new StringWriter(),
                missingDigestError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.UsageErrorExitCode, missingDigestExitCode);
            Assert.Contains("supplied together", missingDigestError.ToString(), StringComparison.OrdinalIgnoreCase);

            var wrongDigestError = new StringWriter();
            var wrongDigestExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--verifier-policy", policyPath,
                    "--verifier-policy-sha256", DifferentHex(policyDigest)
                ],
                new StringWriter(),
                wrongDigestError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, wrongDigestExitCode);
            Assert.Contains("pinned digest", wrongDigestError.ToString(), StringComparison.OrdinalIgnoreCase);

            var unsupported = policy with
            {
                EvidenceSchemaVersions = ["coding-agent-event-archive-verification-evidence/v2"]
            };
            var unsupportedDigest = await WritePolicyAsync(policyPath, unsupported, overwrite: true);
            var unsupportedError = new StringWriter();
            var unsupportedExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--verifier-policy", policyPath,
                    "--verifier-policy-sha256", unsupportedDigest
                ],
                new StringWriter(),
                unsupportedError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, unsupportedExitCode);
            Assert.Contains("unsupported", unsupportedError.ToString(), StringComparison.OrdinalIgnoreCase);

            var validJson = await File.ReadAllTextAsync(policyPath);
            var unknownJson = validJson.Insert(validJson.IndexOf('{') + 1, "\"unknown\":true,");
            await File.WriteAllTextAsync(policyPath, unknownJson);
            var unknownDigest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(policyPath)));
            var unknownError = new StringWriter();
            var unknownExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--verifier-policy", policyPath,
                    "--verifier-policy-sha256", unknownDigest
                ],
                new StringWriter(),
                unknownError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, unknownExitCode);
            Assert.Contains("invalid JSON", unknownError.ToString(), StringComparison.OrdinalIgnoreCase);

            var nestedPolicyPath = Path.Combine(fixture.ArchivePath, "policy.json");
            var nestedDigest = await WritePolicyAsync(nestedPolicyPath, policy);
            var nestedError = new StringWriter();
            var nestedExitCode = await EventArchiveCommand.RunAsync(
                [
                    "verify-evidence", "--archive", fixture.ArchivePath, "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--verifier-policy", nestedPolicyPath,
                    "--verifier-policy-sha256", nestedDigest
                ],
                new StringWriter(),
                nestedError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, nestedExitCode);
            Assert.Contains("detached", nestedError.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task CustodyReceipt_RecordsAndVerifiesPinnedFreshComplianceObservationWithoutMutatingInputs()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var observationPath = Path.Combine(parent, "storage-observation.json");
        var receiptPath = Path.Combine(parent, "custody", "receipt.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        var custodyKeyEnvironment = SetCustodyKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var evidence = await LoadEvidenceAsync(evidencePath);
            var minimumRetentionUntilUtc = DateTimeOffset.UtcNow.AddDays(30);
            var observation = CreateStorageObservation(
                evidence,
                observedAtUtc: evidence.VerifiedAtUtc.AddSeconds(1),
                retainUntilUtc: minimumRetentionUntilUtc.AddDays(60));
            var observationSha256 = await WriteStorageObservationAsync(observationPath, observation);
            var archiveBefore = await SnapshotFileHashesAsync(fixture.ArchivePath);
            var evidenceBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(evidencePath)));
            var observationBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(observationPath)));

            var recordOutput = new StringWriter();
            var recordError = new StringWriter();
            var recordExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "record-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    observationSha256,
                    receiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc,
                    "--json"),
                recordOutput,
                recordError,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.SuccessExitCode, recordExitCode);
            Assert.Equal(string.Empty, recordError.ToString());
            Assert.True(File.Exists(receiptPath));
            var receipt = JsonSerializer.Deserialize<EventArchiveCustodyReceipt>(
                await File.ReadAllBytesAsync(receiptPath),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.Equal(EventArchiveCustodyReceiptManager.ReceiptSchemaVersion, receipt.SchemaVersion);
            Assert.True(receipt.ReadOnly);
            Assert.False(receipt.ArchiveMutationEnabled);
            Assert.False(receipt.StorageMutationEnabled);
            Assert.Equal(observationSha256, receipt.Storage.ArtifactSha256);
            Assert.Equal(observation.StorageObject.ObjectVersion, receipt.Storage.StorageObject.ObjectVersion);
            Assert.Equal(observation.StorageObject.ETag, receipt.Storage.StorageObject.ETag);
            Assert.Equal(observation.StorageObject.LocatorSha256, receipt.Storage.StorageObject.LocatorSha256);
            Assert.True(receipt.Authentication.IsAuthenticated);
            var receiptText = await File.ReadAllTextAsync(receiptPath);
            Assert.DoesNotContain("s3://", receiptText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("redacted-account:production-archive", receiptText, StringComparison.Ordinal);
            Assert.DoesNotContain($"redacted-locator:{evidence.Subject.ArchiveId:D}", receiptText, StringComparison.Ordinal);
            using (var recordJson = JsonDocument.Parse(recordOutput.ToString()))
            {
                Assert.Equal(
                    EventArchiveCustodyReceiptManager.ReceiptSchemaVersion,
                    recordJson.RootElement.GetProperty("schemaVersion").GetString());
            }

            var verifyOutput = new StringWriter();
            var verifyError = new StringWriter();
            var verifyExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "verify-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    observationSha256,
                    receiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc,
                    "--json"),
                verifyOutput,
                verifyError,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.SuccessExitCode, verifyExitCode);
            Assert.Equal(string.Empty, verifyError.ToString());
            using var check = JsonDocument.Parse(verifyOutput.ToString());
            Assert.Equal(
                EventArchiveCustodyReceiptManager.CheckSchemaVersion,
                check.RootElement.GetProperty("schemaVersion").GetString());
            Assert.True(check.RootElement.GetProperty("readOnly").GetBoolean());
            Assert.True(check.RootElement.GetProperty("integrity").GetProperty("isClean").GetBoolean());
            Assert.Equal(archiveBefore, await SnapshotFileHashesAsync(fixture.ArchivePath));
            Assert.Equal(
                evidenceBefore,
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(evidencePath))));
            Assert.Equal(
                observationBefore,
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(observationPath))));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
            Environment.SetEnvironmentVariable(custodyKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task CustodyReceipt_RejectsMalformedNestedReceiptWithoutRewritingIt()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var observationPath = Path.Combine(parent, "storage-observation.json");
        var receiptPath = Path.Combine(parent, "receipt.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        var custodyKeyEnvironment = SetCustodyKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var evidence = await LoadEvidenceAsync(evidencePath);
            var minimumRetentionUntilUtc = DateTimeOffset.UtcNow.AddDays(30);
            var observation = CreateStorageObservation(
                evidence,
                evidence.VerifiedAtUtc.AddSeconds(1),
                minimumRetentionUntilUtc.AddDays(60));
            var observationDigest = await WriteStorageObservationAsync(observationPath, observation);
            var arguments = BuildCustodyArguments(
                "record-custody",
                fixture.ArchivePath,
                evidencePath,
                evidenceKeyEnvironment,
                observationPath,
                observationDigest,
                receiptPath,
                custodyKeyEnvironment,
                minimumRetentionUntilUtc);
            var recordExitCode = await EventArchiveCommand.RunAsync(
                arguments,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.SuccessExitCode, recordExitCode);

            var receipt = JsonSerializer.Deserialize<EventArchiveCustodyReceipt>(
                await File.ReadAllBytesAsync(receiptPath),
                EventArchiveJson.CreatePersistenceOptions())!;
            var malformed = receipt with
            {
                Storage = receipt.Storage with
                {
                    StorageObject = receipt.Storage.StorageObject with { Provider = "unsupported-provider" }
                }
            };
            var malformedBytes = JsonSerializer.SerializeToUtf8Bytes(
                malformed,
                EventArchiveJson.CreatePersistenceOptions(indented: true));
            await File.WriteAllBytesAsync(receiptPath, malformedBytes);
            var receiptBeforeVerification = await File.ReadAllBytesAsync(receiptPath);

            var error = new StringWriter();
            var exitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "verify-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    observationDigest,
                    receiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc),
                new StringWriter(),
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, exitCode);
            Assert.Contains("invalid or unsupported shape", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(receiptBeforeVerification, await File.ReadAllBytesAsync(receiptPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
            Environment.SetEnvironmentVariable(custodyKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task CustodyReceipt_FailsClosedForWrongPinUnsupportedRetentionStrictJsonAndKeyReuse()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var observationPath = Path.Combine(parent, "storage-observation.json");
        var receiptPath = Path.Combine(parent, "receipt.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        var custodyKeyEnvironment = SetCustodyKey();
        var equivalentCustodyKeyEnvironment = $"CODING_AGENT_ARCHIVE_CUSTODY_EQUIVALENT_KEY_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(
            equivalentCustodyKeyEnvironment,
            Environment.GetEnvironmentVariable(evidenceKeyEnvironment));
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var evidence = await LoadEvidenceAsync(evidencePath);
            var minimumRetentionUntilUtc = DateTimeOffset.UtcNow.AddDays(30);
            var validObservation = CreateStorageObservation(
                evidence,
                evidence.VerifiedAtUtc.AddSeconds(1),
                minimumRetentionUntilUtc.AddDays(60));
            var validDigest = await WriteStorageObservationAsync(observationPath, validObservation);

            var wrongPinError = new StringWriter();
            var wrongPinExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "record-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    DifferentHex(validDigest),
                    receiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc),
                new StringWriter(),
                wrongPinError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, wrongPinExitCode);
            Assert.Contains("SHA-256", wrongPinError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(receiptPath));

            var governance = validObservation with
            {
                Retention = validObservation.Retention with { Mode = "governance" }
            };
            var governanceDigest = await WriteStorageObservationAsync(observationPath, governance, overwrite: true);
            var governanceError = new StringWriter();
            var governanceExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "record-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    governanceDigest,
                    receiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc),
                new StringWriter(),
                governanceError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, governanceExitCode);
            Assert.Contains("retention", governanceError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(receiptPath));

            var validJson = JsonSerializer.Serialize(
                validObservation,
                EventArchiveJson.CreatePersistenceOptions(indented: true));
            var unknownJson = validJson.Insert(validJson.IndexOf('{') + 1, "\"unknown\":true,");
            await File.WriteAllTextAsync(observationPath, unknownJson);
            var unknownDigest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(observationPath)));
            var unknownError = new StringWriter();
            var unknownExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "record-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    unknownDigest,
                    receiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc),
                new StringWriter(),
                unknownError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, unknownExitCode);
            Assert.Contains("invalid JSON", unknownError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(receiptPath));

            var reuseError = new StringWriter();
            var reuseExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "record-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    unknownDigest,
                    receiptPath,
                    evidenceKeyEnvironment,
                    minimumRetentionUntilUtc),
                new StringWriter(),
                reuseError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.UsageErrorExitCode, reuseExitCode);
            Assert.Contains("distinct", reuseError.ToString(), StringComparison.OrdinalIgnoreCase);

            var equivalentMaterialError = new StringWriter();
            var equivalentMaterialExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "record-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    unknownDigest,
                    receiptPath,
                    equivalentCustodyKeyEnvironment,
                    minimumRetentionUntilUtc),
                new StringWriter(),
                equivalentMaterialError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, equivalentMaterialExitCode);
            Assert.Contains("distinct", equivalentMaterialError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(receiptPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
            Environment.SetEnvironmentVariable(custodyKeyEnvironment, null);
            Environment.SetEnvironmentVariable(equivalentCustodyKeyEnvironment, null);
        }
    }

    [Fact]
    public async Task VerifyCustody_DetectsReceiptTamperingObservationDriftAndDirectSecretWithoutEcho()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var observationPath = Path.Combine(parent, "storage-observation.json");
        var receiptPath = Path.Combine(parent, "receipt.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        var custodyKeyEnvironment = SetCustodyKey();
        const string directSecret = "custody-secret-must-not-be-echoed";
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var evidence = await LoadEvidenceAsync(evidencePath);
            var minimumRetentionUntilUtc = DateTimeOffset.UtcNow.AddDays(30);
            var observation = CreateStorageObservation(
                evidence,
                evidence.VerifiedAtUtc.AddSeconds(1),
                minimumRetentionUntilUtc.AddDays(60));
            var observationDigest = await WriteStorageObservationAsync(observationPath, observation);
            var custodyArguments = BuildCustodyArguments(
                "record-custody",
                fixture.ArchivePath,
                evidencePath,
                evidenceKeyEnvironment,
                observationPath,
                observationDigest,
                receiptPath,
                custodyKeyEnvironment,
                minimumRetentionUntilUtc);
            var recordExitCode = await EventArchiveCommand.RunAsync(
                custodyArguments,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.SuccessExitCode, recordExitCode);
            var originalReceiptBytes = await File.ReadAllBytesAsync(receiptPath);
            var receipt = JsonSerializer.Deserialize<EventArchiveCustodyReceipt>(
                originalReceiptBytes,
                EventArchiveJson.CreatePersistenceOptions())!;
            var tampered = receipt with
            {
                Storage = receipt.Storage with
                {
                    StorageObject = receipt.Storage.StorageObject with { ObjectVersion = "tampered-version" }
                }
            };
            await File.WriteAllBytesAsync(
                receiptPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    tampered,
                    EventArchiveJson.CreatePersistenceOptions(indented: true)));

            var tamperedOutput = new StringWriter();
            var tamperedExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "verify-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    observationDigest,
                    receiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc,
                    "--json"),
                tamperedOutput,
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, tamperedExitCode);
            using (var check = JsonDocument.Parse(tamperedOutput.ToString()))
            {
                Assert.False(check.RootElement.GetProperty("integrity").GetProperty("receiptAuthenticationValid").GetBoolean());
                Assert.False(check.RootElement.GetProperty("integrity").GetProperty("isClean").GetBoolean());
            }

            await File.WriteAllBytesAsync(receiptPath, originalReceiptBytes);
            var driftedObservation = observation with
            {
                StorageObject = observation.StorageObject with { ETag = "drifted-etag" }
            };
            await WriteStorageObservationAsync(observationPath, driftedObservation, overwrite: true);
            var driftError = new StringWriter();
            var driftExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "verify-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    observationDigest,
                    receiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc),
                new StringWriter(),
                driftError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, driftExitCode);
            Assert.Contains("SHA-256", driftError.ToString(), StringComparison.OrdinalIgnoreCase);

            var directError = new StringWriter();
            var directExitCode = await EventArchiveCommand.RunAsync(
                [
                    "record-custody", "--archive", fixture.ArchivePath,
                    "--custody-key", directSecret
                ],
                new StringWriter(),
                directError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.UsageErrorExitCode, directExitCode);
            Assert.Contains("Direct custody receipt keys", directError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(directSecret, directError.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
            Environment.SetEnvironmentVariable(custodyKeyEnvironment, null);
        }
    }

    [Fact]
    public void CustodyObservationFreshnessRejectsStaleAndExcessFutureSkew()
    {
        var capturedAtUtc = new DateTimeOffset(2026, 8, 18, 12, 0, 0, TimeSpan.Zero);

        Assert.True(EventArchiveCustodyReceiptManager.IsObservationFresh(
            capturedAtUtc.AddMinutes(-60),
            capturedAtUtc,
            maximumAgeMinutes: 60));
        Assert.False(EventArchiveCustodyReceiptManager.IsObservationFresh(
            capturedAtUtc.AddMinutes(-60).AddTicks(-1),
            capturedAtUtc,
            maximumAgeMinutes: 60));
        Assert.True(EventArchiveCustodyReceiptManager.IsObservationFresh(
            capturedAtUtc.AddMinutes(5),
            capturedAtUtc,
            maximumAgeMinutes: 60));
        Assert.False(EventArchiveCustodyReceiptManager.IsObservationFresh(
            capturedAtUtc.AddMinutes(5).AddTicks(1),
            capturedAtUtc,
            maximumAgeMinutes: 60));
    }

    [Fact]
    public async Task CustodyReceipt_RejectsInvalidFreshnessRetentionPathAndSourceOptionsAndNeverOverwrites()
    {
        using var fixture = await ArchiveFixture.CreateAsync();
        var parent = Path.GetDirectoryName(fixture.ArchivePath)!;
        var evidencePath = Path.Combine(parent, "verification.json");
        var observationPath = Path.Combine(parent, "storage-observation.json");
        var receiptPath = Path.Combine(parent, "custody", "receipt.json");
        var evidenceKeyEnvironment = SetEvidenceKey();
        var custodyKeyEnvironment = SetCustodyKey();
        try
        {
            await CreateAuthenticatedEvidenceAsync(fixture, evidencePath, evidenceKeyEnvironment);
            var evidence = await LoadEvidenceAsync(evidencePath);
            var minimumRetentionUntilUtc = DateTimeOffset.UtcNow.AddDays(30);
            var observation = CreateStorageObservation(
                evidence,
                evidence.VerifiedAtUtc.AddSeconds(1),
                minimumRetentionUntilUtc.AddDays(60));
            var observationDigest = await WriteStorageObservationAsync(observationPath, observation);

            var excessiveFloorPath = Path.Combine(parent, "custody", "excessive-floor.json");
            var excessiveFloorError = new StringWriter();
            var excessiveFloorExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "record-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    observationDigest,
                    excessiveFloorPath,
                    custodyKeyEnvironment,
                    observation.Retention.RetainUntilUtc.AddDays(1)),
                new StringWriter(),
                excessiveFloorError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, excessiveFloorExitCode);
            Assert.Contains("retention", excessiveFloorError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(excessiveFloorPath));

            var invalidFutureObservation = observation with
            {
                ObservedAtUtc = DateTimeOffset.UtcNow.AddMinutes(10)
            };
            invalidFutureObservation = invalidFutureObservation with
            {
                Retention = invalidFutureObservation.Retention with
                {
                    RetainUntilUtc = invalidFutureObservation.ObservedAtUtc.AddDays(90)
                }
            };
            var invalidFutureDigest = await WriteStorageObservationAsync(
                observationPath,
                invalidFutureObservation,
                overwrite: true);
            var futureReceiptPath = Path.Combine(parent, "custody", "future.json");
            var futureError = new StringWriter();
            var futureExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "record-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    invalidFutureDigest,
                    futureReceiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc),
                new StringWriter(),
                futureError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, futureExitCode);
            Assert.Contains("future timestamp", futureError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(futureReceiptPath));

            observationDigest = await WriteStorageObservationAsync(observationPath, observation, overwrite: true);
            var nestedReceiptPath = Path.Combine(fixture.ArchivePath, "custody-receipt.json");
            var nestedError = new StringWriter();
            var nestedExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "record-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    observationDigest,
                    nestedReceiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc),
                new StringWriter(),
                nestedError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, nestedExitCode);
            Assert.Contains("detached", nestedError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(nestedReceiptPath));

            var archiveKeyArguments = BuildCustodyArguments(
                "record-custody",
                fixture.ArchivePath,
                evidencePath,
                evidenceKeyEnvironment,
                observationPath,
                observationDigest,
                receiptPath,
                custodyKeyEnvironment,
                minimumRetentionUntilUtc).ToList();
            archiveKeyArguments.AddRange(["--key-env", fixture.KeyEnvironment]);
            var archiveKeyError = new StringWriter();
            var archiveKeyExitCode = await EventArchiveCommand.RunAsync(
                archiveKeyArguments,
                new StringWriter(),
                archiveKeyError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.UsageErrorExitCode, archiveKeyExitCode);
            Assert.Contains("never accept the archive key", archiveKeyError.ToString(), StringComparison.OrdinalIgnoreCase);

            var sourceArguments = BuildCustodyArguments(
                "record-custody",
                fixture.ArchivePath,
                evidencePath,
                evidenceKeyEnvironment,
                observationPath,
                observationDigest,
                receiptPath,
                custodyKeyEnvironment,
                minimumRetentionUntilUtc).ToList();
            sourceArguments.AddRange(["--provider", "file"]);
            var sourceError = new StringWriter();
            var sourceExitCode = await EventArchiveCommand.RunAsync(
                sourceArguments,
                new StringWriter(),
                sourceError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.UsageErrorExitCode, sourceExitCode);
            Assert.Contains("source options", sourceError.ToString(), StringComparison.OrdinalIgnoreCase);

            var custodyArguments = BuildCustodyArguments(
                "record-custody",
                fixture.ArchivePath,
                evidencePath,
                evidenceKeyEnvironment,
                observationPath,
                observationDigest,
                receiptPath,
                custodyKeyEnvironment,
                minimumRetentionUntilUtc);
            var recordExitCode = await EventArchiveCommand.RunAsync(
                custodyArguments,
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.SuccessExitCode, recordExitCode);
            var originalReceipt = await File.ReadAllBytesAsync(receiptPath);

            var overwriteError = new StringWriter();
            var overwriteExitCode = await EventArchiveCommand.RunAsync(
                custodyArguments,
                new StringWriter(),
                overwriteError,
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.IntegrityFailureExitCode, overwriteExitCode);
            Assert.Contains("never overwrites", overwriteError.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(receiptPath));
            Assert.Empty(Directory.EnumerateFiles(
                Path.GetDirectoryName(receiptPath)!,
                ".coding-agent-event-archive-evidence-*.tmp",
                SearchOption.TopDirectoryOnly));

            var verifyExitCode = await EventArchiveCommand.RunAsync(
                BuildCustodyArguments(
                    "verify-custody",
                    fixture.ArchivePath,
                    evidencePath,
                    evidenceKeyEnvironment,
                    observationPath,
                    observationDigest,
                    receiptPath,
                    custodyKeyEnvironment,
                    minimumRetentionUntilUtc),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveCommand.SuccessExitCode, verifyExitCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(evidenceKeyEnvironment, null);
            Environment.SetEnvironmentVariable(custodyKeyEnvironment, null);
        }
    }
    [Fact]
    public async Task HelpDocumentsEncryptionReadOnlyVerificationAndNoDeleteOrRestoreWrite()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventArchiveCommand.RunAsync(
            ["--help"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventArchiveCommand.SuccessExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        var help = output.ToString();
        Assert.Contains("AES-256-GCM", help, StringComparison.Ordinal);
        Assert.Contains("binding-key-env", help, StringComparison.Ordinal);
        Assert.Contains("evidence-key-env", help, StringComparison.Ordinal);
        Assert.Contains("verify-evidence", help, StringComparison.Ordinal);
        Assert.Contains("record-custody", help, StringComparison.Ordinal);
        Assert.Contains("verify-custody", help, StringComparison.Ordinal);
        Assert.Contains("storage-observation", help, StringComparison.Ordinal);
        Assert.Contains("minimum-retention-until-utc", help, StringComparison.Ordinal);
        Assert.Contains("custody-key-env", help, StringComparison.Ordinal);
        Assert.Contains("never call a cloud API", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never upload, overwrite", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("verifier-policy", help, StringComparison.Ordinal);
        Assert.Contains("exact current verifier artifact", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no archive key", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("does not replace full verify", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stays outside the archive tree", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("v2 retention plan", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SELECT-only", help, StringComparison.Ordinal);
        Assert.Contains("read-only verifier", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never overwrites", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No source delete/update/truncate", help, StringComparison.Ordinal);
        Assert.Contains("no restore-write", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Exit codes: 0", help, StringComparison.Ordinal);
    }

    private static IReadOnlyList<string> BuildCreateArguments(
        string storePath,
        string planPath,
        string archivePath,
        string keyEnvironment,
        params string[] additionalArguments)
    {
        var arguments = new List<string>
        {
            "create",
            "--provider", "file",
            "--path", storePath,
            "--plan", planPath,
            "--cutoff-utc", CutoffTime.ToString("O"),
            "--archive", archivePath,
            "--key-env", keyEnvironment
        };
        arguments.AddRange(additionalArguments);
        return arguments;
    }

    private static async Task CreateCleanPlanAsync(
        string storePath,
        string planPath,
        string? bindingKeyEnvironment = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var arguments = new List<string>
        {
            "--provider", "file",
            "--path", storePath,
            "--cutoff-utc", CutoffTime.ToString("O"),
            "--output", planPath
        };
        if (bindingKeyEnvironment is not null)
        {
            arguments.Add("--binding-key-env");
            arguments.Add(bindingKeyEnvironment);
        }
        var exitCode = await EventRetentionCommand.RunAsync(
            arguments,
            output,
            error,
            CancellationToken.None);
        Assert.Equal(EventRetentionCommand.SuccessExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
    }

    private static async Task RewriteAuthenticatedManifestAsync(
        ArchiveFixture fixture,
        Func<EventArchiveManifest, EventArchiveManifest> mutate)
    {
        var manifestPath = Path.Combine(fixture.ArchivePath, "manifest.json");
        var manifest = JsonSerializer.Deserialize<EventArchiveManifest>(
            await File.ReadAllBytesAsync(manifestPath),
            EventArchiveJson.CreatePersistenceOptions())
            ?? throw new InvalidOperationException("Archive test manifest could not be loaded.");
        var mutated = mutate(manifest);
        var encodedKey = Environment.GetEnvironmentVariable(fixture.KeyEnvironment)
            ?? throw new InvalidOperationException("Archive test key is missing.");
        var key = Convert.FromBase64String(encodedKey);
        try
        {
            var authentication = EventArchiveCrypto.ComputeManifestAuthentication(
                key,
                EventArchiveCreator.ToUnsignedManifest(mutated));
            mutated = mutated with { ManifestAuthenticationHmacSha256 = authentication };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                mutated,
                EventArchiveJson.CreatePersistenceOptions(indented: true));
            await File.WriteAllBytesAsync(manifestPath, bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
    private static string SetBindingKey()
    {
        var environment = $"CODING_AGENT_RETENTION_BINDING_KEY_{Guid.NewGuid():N}";
        var key = RandomNumberGenerator.GetBytes(EventRetentionMembership.KeySizeBytes);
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

    private static async Task CreateAuthenticatedEvidenceAsync(
        ArchiveFixture fixture,
        string evidencePath,
        string evidenceKeyEnvironment)
    {
        var exitCode = await EventArchiveCommand.RunAsync(
            [
                "verify", "--archive", fixture.ArchivePath, "--key-env", fixture.KeyEnvironment,
                "--evidence", evidencePath, "--evidence-key-env", evidenceKeyEnvironment
            ],
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);
        Assert.Equal(EventArchiveCommand.SuccessExitCode, exitCode);
        Assert.True(File.Exists(evidencePath));
    }

    private static async Task<EventArchiveVerificationEvidence> LoadEvidenceAsync(string path) =>
        JsonSerializer.Deserialize<EventArchiveVerificationEvidence>(
            await File.ReadAllBytesAsync(path),
            EventArchiveJson.CreatePersistenceOptions())
        ?? throw new InvalidOperationException("Verification evidence could not be loaded.");

    private static EventArchiveVerificationEvidencePolicy CreateVerifierPolicy(
        EventArchiveVerifierIdentity verifier,
        DateTimeOffset? validFromUtc = null,
        DateTimeOffset? validUntilUtc = null) =>
        new(
            EventArchiveVerificationEvidenceCompatibilityPolicy.ExternalPolicySchemaVersion,
            Guid.NewGuid(),
            validFromUtc ?? DateTimeOffset.UtcNow.AddHours(-1),
            validUntilUtc ?? DateTimeOffset.UtcNow.AddDays(1),
            RequireAuthenticatedEvidence: true,
            [EventArchiveVerificationEvidenceWriter.SchemaVersion],
            [EventArchiveCreator.ManifestSchemaVersion],
            [EventArchiveCreator.VerificationSchemaVersion],
            [verifier],
            ["Reviewed allowlist entries are exact artifact identities and do not replace public signatures or transparency logs."]);

    private static async Task<string> WritePolicyAsync(
        string path,
        EventArchiveVerificationEvidencePolicy policy,
        bool overwrite = false)
    {
        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        if (File.Exists(path) && !overwrite)
            throw new IOException("The policy test artifact already exists.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            policy,
            EventArchiveJson.CreatePersistenceOptions(indented: true));
        await File.WriteAllBytesAsync(path, bytes);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            File.Copy(file, target, overwrite: false);
        }
    }

    private static string DifferentHex(string value) =>
        (value[0] == 'A' ? 'B' : 'A') + value[1..];

    private static string SetEvidenceKey()
    {
        var environment = $"CODING_AGENT_ARCHIVE_EVIDENCE_KEY_{Guid.NewGuid():N}";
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

    private static string SetCustodyKey()
    {
        var environment = $"CODING_AGENT_ARCHIVE_CUSTODY_KEY_{Guid.NewGuid():N}";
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

    private static IReadOnlyList<string> BuildCustodyArguments(
        string operation,
        string archivePath,
        string evidencePath,
        string evidenceKeyEnvironment,
        string observationPath,
        string observationSha256,
        string receiptPath,
        string custodyKeyEnvironment,
        DateTimeOffset minimumRetentionUntilUtc,
        params string[] additionalArguments)
    {
        var arguments = new List<string>
        {
            operation,
            "--archive", archivePath,
            "--evidence", evidencePath,
            "--evidence-key-env", evidenceKeyEnvironment,
            "--storage-observation", observationPath,
            "--storage-observation-sha256", observationSha256,
            "--custody-receipt", receiptPath,
            "--custody-key-env", custodyKeyEnvironment,
            "--minimum-retention-until-utc", minimumRetentionUntilUtc.ToString("O"),
            "--max-observation-age-minutes", "60"
        };
        arguments.AddRange(additionalArguments);
        return arguments;
    }

    private static EventArchiveStorageObservation CreateStorageObservation(
        EventArchiveVerificationEvidence evidence,
        DateTimeOffset observedAtUtc,
        DateTimeOffset retainUntilUtc) =>
        new(
            EventArchiveCustodyReceiptManager.ObservationSchemaVersion,
            Guid.NewGuid(),
            observedAtUtc,
            evidence.Subject,
            new EventArchiveStorageObjectIdentity(
                "aws-s3",
                Sha256Text($"redacted-locator:{evidence.Subject.ArchiveId:D}"),
                Sha256Text("redacted-account:production-archive"),
                "s3-version-id",
                $"version-{Guid.NewGuid():N}",
                $"etag-{Guid.NewGuid():N}",
                ContentLengthBytes: 4096,
                Sha256Text($"stored-object:{evidence.Subject.ArchiveContentTreeSha256}"),
                Sha256Text("authenticated-provider-metadata")),
            new EventArchiveStorageRetention(
                "compliance",
                LockEnabled: true,
                retainUntilUtc,
                LegalHoldInEffect: false),
            new EventArchiveStorageObserver(
                Sha256Text("custody-control-plane-identity"),
                "test-provider-observer",
                "1.0.0",
                AuthenticatedProviderApi: true),
            ["Provider metadata is supplied by an external authenticated control-plane observation."]);

    private static async Task<string> WriteStorageObservationAsync(
        string path,
        EventArchiveStorageObservation observation,
        bool overwrite = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && !overwrite)
            throw new IOException("The storage observation test artifact already exists.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            observation,
            EventArchiveJson.CreatePersistenceOptions(indented: true));
        await File.WriteAllBytesAsync(path, bytes);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string Sha256Text(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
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

    private static string SetArchiveKey()
    {
        var environment = $"CODING_AGENT_ARCHIVE_KEY_{Guid.NewGuid():N}";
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

    private static AgentJobSnapshot CreateSnapshot(
        Guid jobId,
        AgentJobStatus status,
        IReadOnlyList<AgentJobEvent> events)
    {
        foreach (var jobEvent in events) jobEvent.JobId = jobId;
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
                Status = status,
                RunStatus = status switch
                {
                    AgentJobStatus.Succeeded => AgentRunStatus.Succeeded,
                    AgentJobStatus.Failed => AgentRunStatus.Failed,
                    AgentJobStatus.Cancelled => AgentRunStatus.Cancelled,
                    _ => AgentRunStatus.Developing
                },
                CurrentMessage = "archive-fixture-message",
                LastEventSequence = events.Count == 0 ? 0 : events.Max(item => item.Sequence),
                CreatedAt = OldCompletionTime.AddMinutes(-10),
                StartedAt = OldCompletionTime.AddMinutes(-9),
                CompletedAt = OldCompletionTime
            },
            events.ToList())
        {
            Idempotency = new AgentJobIdempotency(
                Sha256Text($"archive-fixture-key:{jobId:N}").ToLowerInvariant(),
                Sha256Text($"archive-fixture-request:{jobId:N}").ToLowerInvariant())
        };
    }

    private static AgentJobEvent CreateEvent(long sequence) => new()
    {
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

    private static async Task SaveSnapshotAsync(string path, AgentJobSnapshot snapshot)
    {
        var store = new FileAgentJobStore(path, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        await store.SaveAsync(snapshot, CancellationToken.None);
    }

    private sealed class ChangingArchiveSource(
        EventArchiveCandidate candidate,
        AgentJobSnapshot snapshot) : IEventArchiveSource
    {
        private int _discoveries;

        public string ProviderName => "File";
        public string EligibilityTimestampSource => "AgentRunJob.CompletedAt";
        public IReadOnlyList<string> Limitations => [];
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<EventArchiveCandidate>> DiscoverAsync(
            DateTimeOffset? fromUtc,
            DateTimeOffset cutoffUtc,
            int maxJobs,
            CancellationToken cancellationToken)
        {
            _ = fromUtc;
            _ = cutoffUtc;
            _ = maxJobs;
            _ = cancellationToken;
            _discoveries++;
            var result = _discoveries == 1
                ? candidate
                : candidate with { JobMetadataDigest = new string('F', 64) };
            return Task.FromResult<IReadOnlyList<EventArchiveCandidate>>([result]);
        }

        public Task<EventArchiveJobObservation?> LoadCompleteJobAsync(
            EventArchiveCandidate requested,
            int pageSize,
            int maxEventsPerJob,
            CancellationToken cancellationToken)
        {
            _ = requested;
            _ = pageSize;
            _ = maxEventsPerJob;
            _ = cancellationToken;
            return Task.FromResult<EventArchiveJobObservation?>(
                new EventArchiveJobObservation(OldCompletionTime, snapshot));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ArchiveFixture : IDisposable
    {
        private readonly TemporaryDirectory _directory;

        private ArchiveFixture(TemporaryDirectory directory, string archivePath, string keyEnvironment)
        {
            _directory = directory;
            ArchivePath = archivePath;
            KeyEnvironment = keyEnvironment;
        }

        public string ArchivePath { get; }
        public string KeyEnvironment { get; }

        public static async Task<ArchiveFixture> CreateAsync()
        {
            var directory = new TemporaryDirectory();
            try
            {
                var storePath = Path.Combine(directory.Path, "jobs");
                var planPath = Path.Combine(directory.Path, "plan.json");
                var archivePath = Path.Combine(directory.Path, "archive");
                await SaveSnapshotAsync(
                    storePath,
                    CreateSnapshot(Guid.NewGuid(), AgentJobStatus.Succeeded, [CreateEvent(1), CreateEvent(2)]));
                await CreateCleanPlanAsync(storePath, planPath);
                var keyEnvironment = SetArchiveKey();
                var exitCode = await EventArchiveCommand.RunAsync(
                    BuildCreateArguments(storePath, planPath, archivePath, keyEnvironment),
                    new StringWriter(),
                    new StringWriter(),
                    CancellationToken.None);
                Assert.Equal(EventArchiveCommand.SuccessExitCode, exitCode);
                return new ArchiveFixture(directory, archivePath, keyEnvironment);
            }
            catch
            {
                directory.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(KeyEnvironment, null);
            _directory.Dispose();
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"coding-agent-event-archive-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}






