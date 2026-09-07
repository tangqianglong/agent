using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using CodingAgent.EventRetention;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class EventRetentionCommandTests
{
    private static readonly DateTimeOffset OldCompletionTime = DateTimeOffset.Parse("2026-07-01T00:05:00Z");
    private static readonly DateTimeOffset RecentCompletionTime = DateTimeOffset.Parse("2026-08-05T00:05:00Z");
    private static readonly DateTimeOffset CutoffTime = DateTimeOffset.Parse("2026-08-01T00:00:00Z");

    [Fact]
    public async Task FileProvider_WritesCleanReadOnlyAggregatePlanForEligibleTerminalJobs()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var outputPath = Path.Combine(directory.Path, "artifacts", "retention-plan.json");
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            Guid.NewGuid(),
            AgentJobStatus.Succeeded,
            OldCompletionTime,
            [CreateEvent(1), CreateEvent(2)]));
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            Guid.NewGuid(),
            AgentJobStatus.Failed,
            RecentCompletionTime,
            [CreateEvent(1)]));
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            Guid.NewGuid(),
            AgentJobStatus.Running,
            null,
            [CreateEvent(1)]));
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventRetentionCommand.RunAsync(
            BuildFileArguments(storePath, outputPath, "--page-size", "1", "--json"),
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.SuccessExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        var artifact = await File.ReadAllTextAsync(outputPath);
        Assert.Equal(output.ToString().Trim(), artifact);
        using var document = JsonDocument.Parse(artifact);
        var root = document.RootElement;
        Assert.Equal("coding-agent-event-retention-plan/v1", root.GetProperty("schemaVersion").GetString());
        Assert.Equal("File", root.GetProperty("provider").GetString());
        Assert.True(root.GetProperty("readOnly").GetBoolean());
        Assert.False(root.GetProperty("destructiveActionsEnabled").GetBoolean());
        Assert.Equal("job.completedAt", root.GetProperty("policy").GetProperty("eligibilityTimestampSource").GetString());

        var dataset = root.GetProperty("dataset");
        Assert.Equal(3, dataset.GetProperty("totalJobs").GetInt64());
        Assert.Equal(1, dataset.GetProperty("activeJobs").GetInt64());
        Assert.Equal(2, dataset.GetProperty("terminalJobs").GetInt64());
        Assert.Equal(4, dataset.GetProperty("totalEvents").GetInt64());

        var candidates = root.GetProperty("candidates");
        Assert.Equal(1, candidates.GetProperty("eligibleJobs").GetInt64());
        Assert.Equal(2, candidates.GetProperty("eligibleEvents").GetInt64());
        Assert.Equal(1, candidates.GetProperty("succeededJobs").GetInt64());
        Assert.Equal(1, candidates.GetProperty("tooRecentTerminalJobs").GetInt64());
        Assert.True(root.GetProperty("integrity").GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task MembershipBinding_WritesStablePrivacyPreservingV2Plan()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var outputPath = Path.Combine(directory.Path, "retention-plan-v2.json");
        var secondOutputPath = Path.Combine(directory.Path, "retention-plan-v2-second.json");
        var jobId = Guid.NewGuid();
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            jobId,
            AgentJobStatus.Succeeded,
            OldCompletionTime,
            [CreateEvent(1), CreateEvent(2)]));
        var bindingEnvironment = SetBindingKey();
        try
        {
            var firstExitCode = await EventRetentionCommand.RunAsync(
                BuildFileArguments(storePath, outputPath, "--binding-key-env", bindingEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            var secondExitCode = await EventRetentionCommand.RunAsync(
                BuildFileArguments(storePath, secondOutputPath, "--binding-key-env", bindingEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventRetentionCommand.SuccessExitCode, firstExitCode);
            Assert.Equal(EventRetentionCommand.SuccessExitCode, secondExitCode);
            using var first = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
            using var second = JsonDocument.Parse(await File.ReadAllTextAsync(secondOutputPath));
            Assert.Equal("coding-agent-event-retention-plan/v2", first.RootElement.GetProperty("schemaVersion").GetString());
            var binding = first.RootElement.GetProperty("membershipBinding");
            Assert.Equal(EventRetentionMembership.Scheme, binding.GetProperty("scheme").GetString());
            Assert.Equal(32, binding.GetProperty("keyId").GetString()!.Length);
            Assert.Equal(64, binding.GetProperty("candidateSetHmacSha256").GetString()!.Length);
            Assert.Equal(1, binding.GetProperty("candidateCount").GetInt64());
            Assert.Equal(
                binding.GetProperty("candidateSetHmacSha256").GetString(),
                second.RootElement.GetProperty("membershipBinding").GetProperty("candidateSetHmacSha256").GetString());
            var artifact = await File.ReadAllTextAsync(outputPath);
            Assert.DoesNotContain(jobId.ToString(), artifact, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(jobId.ToString("N"), artifact, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(bindingEnvironment, null);
        }
    }

    [Fact]
    public async Task BindingKey_MissingOrMalformedEnvironmentFailsWithoutArtifactOrValueDisclosure()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            Guid.NewGuid(),
            AgentJobStatus.Succeeded,
            OldCompletionTime,
            [CreateEvent(1)]));
        var missingEnvironment = $"CODING_AGENT_RETENTION_BINDING_MISSING_{Guid.NewGuid():N}";
        var malformedEnvironment = $"CODING_AGENT_RETENTION_BINDING_BAD_{Guid.NewGuid():N}";
        const string malformedValue = "not-base64-binding-secret";
        Environment.SetEnvironmentVariable(missingEnvironment, null);
        Environment.SetEnvironmentVariable(malformedEnvironment, malformedValue);
        try
        {
            var missingPath = Path.Combine(directory.Path, "missing.json");
            var malformedPath = Path.Combine(directory.Path, "malformed.json");
            var missingError = new StringWriter();
            var malformedError = new StringWriter();
            var missingExitCode = await EventRetentionCommand.RunAsync(
                BuildFileArguments(storePath, missingPath, "--binding-key-env", missingEnvironment),
                new StringWriter(),
                missingError,
                CancellationToken.None);
            var malformedExitCode = await EventRetentionCommand.RunAsync(
                BuildFileArguments(storePath, malformedPath, "--binding-key-env", malformedEnvironment),
                new StringWriter(),
                malformedError,
                CancellationToken.None);

            Assert.Equal(EventRetentionCommand.ReadWriteFailureExitCode, missingExitCode);
            Assert.Equal(EventRetentionCommand.ReadWriteFailureExitCode, malformedExitCode);
            Assert.Contains(missingEnvironment, missingError.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(malformedValue, malformedError.ToString(), StringComparison.Ordinal);
            Assert.False(File.Exists(missingPath));
            Assert.False(File.Exists(malformedPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(malformedEnvironment, null);
        }
    }

    [Fact]
    public async Task DirectBindingKey_IsRejectedWithoutEchoingSecret()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var outputPath = Path.Combine(directory.Path, "plan.json");
        const string secret = "direct-membership-binding-secret";
        var error = new StringWriter();

        var exitCode = await EventRetentionCommand.RunAsync(
            BuildFileArguments(storePath, outputPath, $"--binding-key={secret}"),
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.UsageErrorExitCode, exitCode);
        Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public async Task AggregateArtifact_DoesNotLeakIdentifiersPromptsPathsPayloadsCommandsOrSecrets()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs-secret-store");
        var outputPath = Path.Combine(directory.Path, "artifacts", "retention-plan.json");
        var jobId = Guid.NewGuid();
        var snapshot = CreateSnapshot(
            jobId,
            AgentJobStatus.Succeeded,
            OldCompletionTime,
            [CreateEvent(1, "secret-event-type", "secret-event-message")]);
        snapshot.Job.Request.Task = "secret-task-prompt";
        snapshot.Job.Request.ProjectPath = "C:\\secret-project-path";
        snapshot.Job.Request.SourceIdentity = "secret-source-identity";
        snapshot.Job.CurrentMessage = "secret-current-message";
        snapshot.Job.FailureReason = "secret-failure-text";
        snapshot.Job.Result = new AgentRunResult
        {
            RunId = Guid.NewGuid(),
            ConversationId = Guid.NewGuid(),
            CorrelationId = "secret-correlation-id",
            Status = AgentRunStatus.Succeeded,
            CommitSha = "secret-commit-sha",
            FailureReason = "secret-result-failure",
            Validation = new ValidationSummary
            {
                Build = new CommandResult
                {
                    Status = CommandExecutionStatus.Succeeded,
                    FileName = "secret-command-file",
                    Arguments = "secret-command-arguments",
                    StandardOutput = "secret-command-output",
                    StandardError = "secret-command-error"
                }
            }
        };
        await SaveSnapshotAsync(storePath, snapshot);

        var exitCode = await EventRetentionCommand.RunAsync(
            BuildFileArguments(storePath, outputPath),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.SuccessExitCode, exitCode);
        var artifact = await File.ReadAllTextAsync(outputPath);
        foreach (var marker in new[]
                 {
                     jobId.ToString(),
                     jobId.ToString("N"),
                     snapshot.Job.Result.RunId.ToString(),
                     snapshot.Job.Result.ConversationId.ToString(),
                     storePath,
                     "secret-task-prompt",
                     "secret-project-path",
                     "secret-source-identity",
                     "secret-current-message",
                     "secret-failure-text",
                     "secret-event-type",
                     "secret-event-message",
                     "secret-correlation-id",
                     "secret-commit-sha",
                     "secret-result-failure",
                     "secret-command-file",
                     "secret-command-arguments",
                     "secret-command-output",
                     "secret-command-error"
                 })
        {
            Assert.DoesNotContain(marker, artifact, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task EmptyCandidateSet_WritesEvidenceAndFailsClosed()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var outputPath = Path.Combine(directory.Path, "retention-plan.json");
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            Guid.NewGuid(),
            AgentJobStatus.Failed,
            RecentCompletionTime,
            [CreateEvent(1)]));

        var exitCode = await EventRetentionCommand.RunAsync(
            BuildFileArguments(storePath, outputPath),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.IntegrityFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        Assert.Equal(0, document.RootElement.GetProperty("candidates").GetProperty("eligibleJobs").GetInt64());
        Assert.True(document.RootElement.GetProperty("integrity").GetProperty("insufficientSample").GetBoolean());
        Assert.False(document.RootElement.GetProperty("integrity").GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task SequenceGap_WritesAggregateEvidenceAndFailsClosed()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var outputPath = Path.Combine(directory.Path, "retention-plan.json");
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            Guid.NewGuid(),
            AgentJobStatus.Succeeded,
            OldCompletionTime,
            [CreateEvent(1), CreateEvent(3)]));

        var exitCode = await EventRetentionCommand.RunAsync(
            BuildFileArguments(storePath, outputPath, "--page-size", "1"),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.IntegrityFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.Equal(1, integrity.GetProperty("discoverySequenceSummaryMismatches").GetInt64());
        Assert.Equal(1, integrity.GetProperty("missingSequences").GetInt64());
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task LastEventSequenceMismatch_WritesAggregateEvidenceAndFailsClosed()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var outputPath = Path.Combine(directory.Path, "retention-plan.json");
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            Guid.NewGuid(),
            AgentJobStatus.Succeeded,
            OldCompletionTime,
            [CreateEvent(1)],
            lastEventSequence: 2));

        var exitCode = await EventRetentionCommand.RunAsync(
            BuildFileArguments(storePath, outputPath),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.IntegrityFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.Equal(1, integrity.GetProperty("discoveryLastSequenceMismatches").GetInt64());
        Assert.Equal(1, integrity.GetProperty("lastSequenceMismatches").GetInt64());
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task SampleEventLimit_TruncatesWithExplicitIntegrityFailure()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var outputPath = Path.Combine(directory.Path, "retention-plan.json");
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            Guid.NewGuid(),
            AgentJobStatus.Succeeded,
            OldCompletionTime,
            [CreateEvent(1), CreateEvent(2)]));

        var exitCode = await EventRetentionCommand.RunAsync(
            BuildFileArguments(storePath, outputPath, "--max-events-per-sample", "1"),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.IntegrityFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("validation").GetProperty("eventsRead").GetInt64());
        Assert.Equal(1, root.GetProperty("integrity").GetProperty("truncatedSamples").GetInt32());
        Assert.False(root.GetProperty("integrity").GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task FileProvider_RejectsOutputInsideJobStore()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        Directory.CreateDirectory(storePath);
        var outputPath = Path.Combine(storePath, "retention-plan.json");
        var error = new StringWriter();

        var exitCode = await EventRetentionCommand.RunAsync(
            BuildFileArguments(storePath, outputPath),
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.UsageErrorExitCode, exitCode);
        Assert.Contains("outside", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public async Task ExistingPlan_IsProtectedUnlessOverwriteIsExplicit()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "jobs");
        var outputPath = Path.Combine(directory.Path, "retention-plan.json");
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            Guid.NewGuid(),
            AgentJobStatus.Succeeded,
            OldCompletionTime,
            [CreateEvent(1)]));
        await File.WriteAllTextAsync(outputPath, "reviewed-existing-plan");
        var error = new StringWriter();

        var protectedExitCode = await EventRetentionCommand.RunAsync(
            BuildFileArguments(storePath, outputPath),
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.UsageErrorExitCode, protectedExitCode);
        Assert.Contains("--overwrite", error.ToString(), StringComparison.Ordinal);
        Assert.Equal("reviewed-existing-plan", await File.ReadAllTextAsync(outputPath));

        var overwriteExitCode = await EventRetentionCommand.RunAsync(
            BuildFileArguments(storePath, outputPath, "--overwrite"),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.SuccessExitCode, overwriteExitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        Assert.Equal("coding-agent-event-retention-plan/v1", document.RootElement.GetProperty("schemaVersion").GetString());
    }

    [Fact]
    public async Task SqlProvider_RejectsDirectConnectionStringWithoutEchoingSecret()
    {
        using var directory = new TemporaryDirectory();
        var outputPath = Path.Combine(directory.Path, "retention-plan.json");
        const string secret = "Server=secret-host;User ID=secret-user;Password=secret-password";
        var error = new StringWriter();

        var exitCode = await EventRetentionCommand.RunAsync(
            [
                "--provider", "sqlserver",
                "--cutoff-utc", CutoffTime.ToString("O"),
                "--output", outputPath,
                "--connection-string", secret
            ],
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.UsageErrorExitCode, exitCode);
        Assert.Contains("--connection-string-env", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-password", error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public async Task SqlProvider_MissingEnvironmentVariableFailsWithoutArtifact()
    {
        using var directory = new TemporaryDirectory();
        var outputPath = Path.Combine(directory.Path, "retention-plan.json");
        var variableName = $"CODING_AGENT_RETENTION_TEST_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(variableName, null);
        var error = new StringWriter();

        var exitCode = await EventRetentionCommand.RunAsync(
            [
                "--provider", "sqlserver",
                "--cutoff-utc", CutoffTime.ToString("O"),
                "--output", outputPath,
                "--connection-string-env", variableName
            ],
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.ReadWriteFailureExitCode, exitCode);
        Assert.Contains(variableName, error.ToString(), StringComparison.Ordinal);
        Assert.Contains("missing or empty", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public async Task CutoffViolatingMinimumTerminalAge_IsRejectedBeforeReadingSource()
    {
        using var directory = new TemporaryDirectory();
        var storePath = Path.Combine(directory.Path, "missing-jobs");
        var outputPath = Path.Combine(directory.Path, "retention-plan.json");
        var error = new StringWriter();

        var exitCode = await EventRetentionCommand.RunAsync(
            [
                "--provider", "file",
                "--path", storePath,
                "--cutoff-utc", "2099-01-01T00:00:00Z",
                "--output", outputPath
            ],
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.UsageErrorExitCode, exitCode);
        Assert.Contains("minimum terminal age", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public async Task Help_StatesReadOnlyPrivacySqlAuthorizationAndExitCodeContract()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventRetentionCommand.RunAsync(
            ["--help"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventRetentionCommand.SuccessExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        var help = output.ToString();
        Assert.Contains("read-only", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SELECT-only", help, StringComparison.Ordinal);
        Assert.Contains("aggregate counts", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No archive/delete/update action", help, StringComparison.Ordinal);
        Assert.Contains("Empty or unstable samples fail closed", help, StringComparison.Ordinal);
        Assert.Contains("Exit codes: 0", help, StringComparison.Ordinal);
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

    private static IReadOnlyList<string> BuildFileArguments(
        string storePath,
        string outputPath,
        params string[] additionalArguments)
    {
        var arguments = new List<string>
        {
            "--provider", "file",
            "--path", storePath,
            "--cutoff-utc", CutoffTime.ToString("O"),
            "--output", outputPath
        };
        arguments.AddRange(additionalArguments);
        return arguments;
    }

    private static AgentJobSnapshot CreateSnapshot(
        Guid jobId,
        AgentJobStatus status,
        DateTimeOffset? completedAt,
        IReadOnlyList<AgentJobEvent> events,
        long? lastEventSequence = null)
    {
        foreach (var jobEvent in events)
            jobEvent.JobId = jobId;

        var runStatus = status switch
        {
            AgentJobStatus.Succeeded => AgentRunStatus.Succeeded,
            AgentJobStatus.Failed => AgentRunStatus.Failed,
            AgentJobStatus.Cancelled => AgentRunStatus.Cancelled,
            _ => AgentRunStatus.Developing
        };
        return new AgentJobSnapshot(
            new AgentRunJob
            {
                JobId = jobId,
                Request = new AgentRunRequest
                {
                    ConversationId = Guid.NewGuid(),
                    Task = "fixture-task",
                    ProjectPath = "C:\\fixture-project",
                    SourceIdentity = "fixture-source-identity"
                },
                Status = status,
                RunStatus = runStatus,
                CurrentMessage = "fixture-current-message",
                Attempt = 1,
                LastEventSequence = lastEventSequence ?? (events.Count == 0 ? 0 : events.Max(jobEvent => jobEvent.Sequence)),
                CreatedAt = OldCompletionTime.AddMinutes(-10),
                StartedAt = OldCompletionTime.AddMinutes(-9),
                CompletedAt = completedAt
            },
            events.ToList());
    }

    private static AgentJobEvent CreateEvent(
        long sequence,
        string eventType = "fixture.event",
        string message = "fixture-message") => new()
        {
            Sequence = sequence,
            Progress = new AgentRunProgress
            {
                RunId = Guid.NewGuid(),
                Status = AgentRunStatus.Developing,
                EventType = eventType,
                Message = message,
                WorkItemId = "fixture-work-item",
                Role = "fixture-role",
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

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"coding-agent-event-retention-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
