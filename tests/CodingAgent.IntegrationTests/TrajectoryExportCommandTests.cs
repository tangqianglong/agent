using System.Text.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using CodingAgent.TrajectoryExport;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class TrajectoryExportCommandTests
{
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse("2026-08-17T00:00:00Z");

    [Fact]
    public async Task FileProvider_ExportsSanitizedVersionedTrajectoryWithoutRawIdentifiersOrText()
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var outputPath = System.IO.Path.Combine(directory.Path, "artifacts", "trajectory.json");
        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            jobId,
            runId,
            conversationId,
            [
                CreateEvent(jobId, 1, "developer.secret-event-kind", "secret-event-message-one"),
                CreateEvent(jobId, 2, "unknown.secret-event-kind", "secret-event-message-two", AgentRunStatus.Pending)
            ]));
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await TrajectoryExportCommand.RunAsync(
            [
                "--provider", "file",
                "--path", storePath,
                "--job-id", jobId.ToString(),
                "--output", outputPath,
                "--page-size", "1",
                "--json"
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.SuccessExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        Assert.True(File.Exists(outputPath));
        var artifact = await File.ReadAllTextAsync(outputPath);
        Assert.Equal(output.ToString().Trim(), artifact);
        Assert.Contains("coding-agent-trajectory/v1", artifact, StringComparison.Ordinal);
        Assert.Contains("coding-agent-trajectory-redaction/v1", artifact, StringComparison.Ordinal);
        Assert.DoesNotContain(jobId.ToString(), artifact, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(runId.ToString(), artifact, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(conversationId.ToString(), artifact, StringComparison.OrdinalIgnoreCase);
        foreach (var marker in SensitiveMarkers)
            Assert.DoesNotContain(marker, artifact, StringComparison.OrdinalIgnoreCase);

        using var document = JsonDocument.Parse(artifact);
        var root = document.RootElement;
        Assert.Equal("File", root.GetProperty("provider").GetString());
        Assert.True(root.GetProperty("readOnly").GetBoolean());
        Assert.True(root.GetProperty("redaction").GetProperty("rawTextExcluded").GetBoolean());
        Assert.Equal(2, root.GetProperty("events").GetArrayLength());
        Assert.Equal(
            "Development",
            root.GetProperty("events")[0].GetProperty("category").GetString());
        Assert.Equal(
            "Other",
            root.GetProperty("events")[1].GetProperty("category").GetString());
        Assert.True(root.GetProperty("integrity").GetProperty("isClean").GetBoolean());
        Assert.True(root.GetProperty("job").GetProperty("result").GetProperty("hasCommit").GetBoolean());
        Assert.True(root.GetProperty("job").GetProperty("result").GetProperty("hasFailureReason").GetBoolean());
    }

    [Fact]
    public async Task SequenceGap_WritesSanitizedEvidenceAndReturnsIntegrityFailure()
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var outputPath = System.IO.Path.Combine(directory.Path, "trajectory.json");
        var jobId = Guid.NewGuid();
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            jobId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            [
                CreateEvent(jobId, 1, "job.started", "first"),
                CreateEvent(jobId, 3, "job.completed", "third")
            ]));
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await TrajectoryExportCommand.RunAsync(
            BuildFileArguments(storePath, jobId, outputPath),
            output,
            error,
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.IntegrityFailureExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.Equal(1, integrity.GetProperty("missingSequences").GetInt64());
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task EventTimestampBeforeJobCreation_IsIntegrityFailure()
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var outputPath = System.IO.Path.Combine(directory.Path, "trajectory.json");
        var jobId = Guid.NewGuid();
        var earlyEvent = CreateEvent(jobId, 1, "job.completed", "done");
        earlyEvent.Progress.Timestamp = BaseTime.AddMilliseconds(-1);
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            jobId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            [earlyEvent]));

        var exitCode = await TrajectoryExportCommand.RunAsync(
            BuildFileArguments(storePath, jobId, outputPath),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.IntegrityFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.Equal(1, integrity.GetProperty("timestampRegressions").GetInt32());
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task SubMillisecondEventTimestampRegression_IsIntegrityFailure()
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var outputPath = System.IO.Path.Combine(directory.Path, "trajectory.json");
        var jobId = Guid.NewGuid();
        var first = CreateEvent(jobId, 1, "developer.progress", "first");
        first.Progress.Timestamp = BaseTime.AddSeconds(1);
        var second = CreateEvent(jobId, 2, "job.completed", "second", AgentRunStatus.Succeeded);
        second.Progress.Timestamp = first.Progress.Timestamp.AddTicks(-1);
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            jobId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            [first, second]));

        var exitCode = await TrajectoryExportCommand.RunAsync(
            BuildFileArguments(storePath, jobId, outputPath),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.IntegrityFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.Equal(1, integrity.GetProperty("timestampRegressions").GetInt32());
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
    }

    [Theory]
    [InlineData("job-start-before-creation")]
    [InlineData("job-completion-before-start")]
    [InlineData("result-start-before-creation")]
    [InlineData("result-completion-before-start")]
    public async Task ReversedLifecycleTimestamp_IsIntegrityFailure(string mutation)
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var outputPath = System.IO.Path.Combine(directory.Path, "trajectory.json");
        var jobId = Guid.NewGuid();
        var snapshot = CreateSnapshot(
            jobId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            [CreateEvent(jobId, 1, "job.completed", "done", AgentRunStatus.Succeeded)]);

        switch (mutation)
        {
            case "job-start-before-creation":
                snapshot.Job.StartedAt = BaseTime.AddMilliseconds(-1);
                break;
            case "job-completion-before-start":
                snapshot.Job.CompletedAt = snapshot.Job.StartedAt!.Value.AddMilliseconds(-1);
                break;
            case "result-start-before-creation":
                snapshot.Job.Result!.StartedAt = BaseTime.AddMilliseconds(-1);
                break;
            case "result-completion-before-start":
                snapshot.Job.Result!.CompletedAt = snapshot.Job.Result.StartedAt.AddMilliseconds(-1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation));
        }

        await SaveSnapshotAsync(storePath, snapshot);

        var exitCode = await TrajectoryExportCommand.RunAsync(
            BuildFileArguments(storePath, jobId, outputPath),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.IntegrityFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.True(integrity.GetProperty("malformedSource").GetBoolean());
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task MaxEvents_TruncatesExplicitlyAndCannotReturnSuccess()
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var outputPath = System.IO.Path.Combine(directory.Path, "trajectory.json");
        var jobId = Guid.NewGuid();
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            jobId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            [
                CreateEvent(jobId, 1, "job.started", "first"),
                CreateEvent(jobId, 2, "developer.progress", "second"),
                CreateEvent(jobId, 3, "job.completed", "third")
            ]));
        var arguments = BuildFileArguments(storePath, jobId, outputPath).ToList();
        arguments.AddRange(["--max-events", "2"]);

        var exitCode = await TrajectoryExportCommand.RunAsync(
            arguments,
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.IntegrityFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.True(integrity.GetProperty("truncated").GetBoolean());
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
        Assert.Equal(2, document.RootElement.GetProperty("events").GetArrayLength());
    }

    [Fact]
    public async Task NonTerminalJob_IsExportedOnlyAsFailedIntegrityEvidence()
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var outputPath = System.IO.Path.Combine(directory.Path, "trajectory.json");
        var jobId = Guid.NewGuid();
        var snapshot = CreateSnapshot(
            jobId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            [CreateEvent(jobId, 1, "job.started", "running")]);
        snapshot.Job.Status = AgentJobStatus.Running;
        snapshot.Job.RunStatus = AgentRunStatus.Developing;
        snapshot.Job.CompletedAt = null;
        await SaveSnapshotAsync(storePath, snapshot);

        var exitCode = await TrajectoryExportCommand.RunAsync(
            BuildFileArguments(storePath, jobId, outputPath),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.IntegrityFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.True(integrity.GetProperty("nonTerminalSource").GetBoolean());
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task EmptyTerminalTrajectory_IsInsufficientAndCannotReturnSuccess()
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var outputPath = System.IO.Path.Combine(directory.Path, "trajectory.json");
        var jobId = Guid.NewGuid();
        var snapshot = CreateSnapshot(jobId, Guid.NewGuid(), Guid.NewGuid(), []);
        snapshot.Job.LastEventSequence = 0;
        await SaveSnapshotAsync(storePath, snapshot);

        var exitCode = await TrajectoryExportCommand.RunAsync(
            BuildFileArguments(storePath, jobId, outputPath),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.IntegrityFailureExitCode, exitCode);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.True(integrity.GetProperty("insufficientSample").GetBoolean());
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
    }

    [Theory]
    [InlineData("request")]
    [InlineData("result")]
    [InlineData("validation")]
    [InlineData("createdAt")]
    [InlineData("malformed")]
    public async Task AcceptanceRelevantSnapshotDrift_IsReportedAsConcurrentSourceChange(string drift)
    {
        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        AgentJobEvent[] events = [CreateEvent(jobId, 1, "job.completed", "done")];
        var initial = CreateSnapshot(jobId, runId, conversationId, events);
        var final = CreateSnapshot(jobId, runId, conversationId, events);
        switch (drift)
        {
            case "request":
                final.Job.Request.CommitChanges = !initial.Job.Request.CommitChanges;
                break;
            case "result":
                final.Job.Result!.LlmCalls++;
                break;
            case "validation":
                final.Job.Result!.Validation.Test!.Status = CommandExecutionStatus.Failed;
                break;
            case "createdAt":
                final.Job.CreatedAt = initial.Job.CreatedAt.AddSeconds(1);
                break;
            case "malformed":
                final.Job.Result!.Changes = null!;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(drift));
        }

        await using var source = new SequencedTrajectoryExportSource(initial, final);
        var report = await TrajectoryExporter.ExportAsync(
            source,
            jobId,
            pageSize: 1,
            maxEvents: 10,
            CancellationToken.None);

        Assert.True(report.Integrity.SourceChangedDuringExport);
        Assert.False(report.Integrity.IsClean);
    }

    [Fact]
    public async Task FileProvider_RejectsOutputInsideJobStore()
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var jobId = Guid.NewGuid();
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            jobId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            [CreateEvent(jobId, 1, "job.completed", "done")]));
        var outputPath = System.IO.Path.Combine(storePath, "trajectory.json");
        var error = new StringWriter();

        var exitCode = await TrajectoryExportCommand.RunAsync(
            BuildFileArguments(storePath, jobId, outputPath),
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.ReadWriteFailureExitCode, exitCode);
        Assert.Contains("must not be written inside", error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public async Task ExistingArtifact_IsPreservedUnlessOverwriteIsExplicit()
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var outputPath = System.IO.Path.Combine(directory.Path, "trajectory.json");
        var jobId = Guid.NewGuid();
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            jobId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            [CreateEvent(jobId, 1, "job.completed", "done")]));
        await File.WriteAllTextAsync(outputPath, "preserve-me");

        var exitCode = await TrajectoryExportCommand.RunAsync(
            BuildFileArguments(storePath, jobId, outputPath),
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.ReadWriteFailureExitCode, exitCode);
        Assert.Equal("preserve-me", await File.ReadAllTextAsync(outputPath));

        var overwriteArguments = BuildFileArguments(storePath, jobId, outputPath).ToList();
        overwriteArguments.Add("--overwrite");
        var overwriteExitCode = await TrajectoryExportCommand.RunAsync(
            overwriteArguments,
            new StringWriter(),
            new StringWriter(),
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.SuccessExitCode, overwriteExitCode);
        Assert.Contains(
            "coding-agent-trajectory/v1",
            await File.ReadAllTextAsync(outputPath),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlServerProvider_RejectsDirectConnectionStringWithoutEchoingSecret()
    {
        var secret = "Server=secret-host;Password=secret-value";
        var error = new StringWriter();

        var exitCode = await TrajectoryExportCommand.RunAsync(
            [
                "--provider", "sqlserver",
                "--job-id", Guid.NewGuid().ToString(),
                "--output", "trajectory.json",
                "--connection-string", secret
            ],
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.UsageErrorExitCode, exitCode);
        Assert.Contains("forbidden", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-host", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlServerProvider_MissingEnvironmentVariableFailsWithoutArtifact()
    {
        const string environmentVariable = "CODING_AGENT_TRAJECTORY_EXPORT_TEST_MISSING";
        Environment.SetEnvironmentVariable(environmentVariable, null);
        using var directory = new TemporaryDirectory();
        var outputPath = System.IO.Path.Combine(directory.Path, "trajectory.json");
        var error = new StringWriter();

        var exitCode = await TrajectoryExportCommand.RunAsync(
            [
                "--provider", "sqlserver",
                "--connection-string-env", environmentVariable,
                "--job-id", Guid.NewGuid().ToString(),
                "--output", outputPath
            ],
            new StringWriter(),
            error,
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.ReadWriteFailureExitCode, exitCode);
        Assert.Contains(environmentVariable, error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public async Task Help_ExplainsRedactionReadOnlyModeAndExitCodes()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await TrajectoryExportCommand.RunAsync(
            ["--help"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(TrajectoryExportCommand.SuccessExitCode, exitCode);
        Assert.Contains("SQL mode (read-only)", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("never contains JobId", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("3 incomplete/integrity failure", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    private static readonly string[] SensitiveMarkers =
    [
        "secret-task",
        "secret-project",
        "secret-source-identity",
        "secret-current-message",
        "secret-job-failure",
        "secret-correlation",
        "secret-commit-sha",
        "secret-result-failure",
        "secret-event-kind",
        "secret-event-message",
        "secret-work-item",
        "secret-role",
        "secret-command-file",
        "secret-command-arguments",
        "secret-command-stdout",
        "secret-command-stderr"
    ];

    private static IReadOnlyList<string> BuildFileArguments(string path, Guid jobId, string outputPath) =>
    [
        "--provider", "file",
        "--path", path,
        "--job-id", jobId.ToString(),
        "--output", outputPath,
        "--page-size", "2"
    ];

    private static AgentJobSnapshot CreateSnapshot(
        Guid jobId,
        Guid runId,
        Guid conversationId,
        IReadOnlyList<AgentJobEvent> events)
    {
        var restore = new CommandResult
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "secret-command-file",
            Arguments = "secret-command-arguments",
            ExitCode = 0,
            StandardOutput = "secret-command-stdout",
            StandardError = "secret-command-stderr",
            Duration = TimeSpan.FromSeconds(3)
        };
        return new AgentJobSnapshot(
            new AgentRunJob
            {
                JobId = jobId,
                Request = new AgentRunRequest
                {
                    ConversationId = conversationId,
                    Task = "secret-task",
                    ProjectPath = "C:\\secret-project",
                    SourceIdentity = "secret-source-identity",
                    CommitChanges = true,
                    RequireHumanApproval = true
                },
                Status = AgentJobStatus.Succeeded,
                RunStatus = AgentRunStatus.Succeeded,
                CurrentMessage = "secret-current-message",
                FailureReason = "secret-job-failure",
                Attempt = 1,
                LastEventSequence = events.Count == 0 ? 0 : events.Max(jobEvent => jobEvent.Sequence),
                CreatedAt = BaseTime,
                StartedAt = BaseTime.AddSeconds(1),
                CompletedAt = BaseTime.AddMinutes(1),
                Result = new AgentRunResult
                {
                    RunId = runId,
                    ConversationId = conversationId,
                    CorrelationId = "secret-correlation",
                    Status = AgentRunStatus.Succeeded,
                    LlmCalls = 4,
                    ReviewIterations = 2,
                    BuildFixIterations = 1,
                    CommitSha = "secret-commit-sha",
                    FailureReason = "secret-result-failure",
                    StartedAt = BaseTime.AddSeconds(1),
                    CompletedAt = BaseTime.AddMinutes(1),
                    Validation = new ValidationSummary { Restore = restore, Build = restore, Test = restore }
                }
            },
            events.ToList());
    }

    private static AgentJobEvent CreateEvent(
        Guid jobId,
        long sequence,
        string eventType,
        string message,
        AgentRunStatus status = AgentRunStatus.Developing) => new()
        {
            JobId = jobId,
            Sequence = sequence,
            Progress = new AgentRunProgress
            {
                RunId = Guid.NewGuid(),
                Status = status,
                EventType = eventType,
                Message = message,
                WorkItemId = "secret-work-item",
                Role = "secret-role",
                Attempt = 1,
                Timestamp = BaseTime.AddSeconds(sequence)
            }
        };

    private static async Task SaveSnapshotAsync(string path, AgentJobSnapshot snapshot)
    {
        var store = new FileAgentJobStore(path, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        await store.SaveAsync(snapshot, CancellationToken.None);
    }

    private sealed class SequencedTrajectoryExportSource(
        AgentJobSnapshot initialSnapshot,
        AgentJobSnapshot finalSnapshot) : ITrajectoryExportSource
    {
        private int _jobLoads;

        public string ProviderName => "Test";

        public IReadOnlyList<string> Limitations { get; } = [];

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(initialSnapshot.Job.JobId, jobId);
            var snapshot = Interlocked.Increment(ref _jobLoads) == 1
                ? initialSnapshot
                : finalSnapshot;
            return Task.FromResult<AgentJobSnapshot?>(snapshot);
        }

        public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
            Guid jobId,
            long afterSequence,
            int maxCount,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(initialSnapshot.Job.JobId, jobId);
            IReadOnlyList<AgentJobEvent> page = initialSnapshot.Events
                .Where(jobEvent => jobEvent.Sequence > afterSequence)
                .OrderBy(jobEvent => jobEvent.Sequence)
                .Take(maxCount)
                .ToArray();
            return Task.FromResult(page);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"coding-agent-trajectory-export-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, true);
        }
    }
}

