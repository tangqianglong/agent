using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using CodingAgent.EventBenchmarks;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class EventBenchmarkCommandTests
{
    [Fact]
    public async Task FileProvider_ProducesVersionedAggregateReportWithoutSensitivePayloads()
    {
        using var directory = new TemporaryDirectory();
        var firstJobId = Guid.NewGuid();
        var secondJobId = Guid.NewGuid();
        await SaveSnapshotAsync(directory.Path, CreateSnapshot(
            firstJobId,
            [CreateEvent(firstJobId, 1, "secret-message-alpha"), CreateEvent(firstJobId, 2, "done")]));
        await SaveSnapshotAsync(directory.Path, CreateSnapshot(
            secondJobId,
            [
                CreateEvent(secondJobId, 1, "secret-message-beta"),
                CreateEvent(secondJobId, 2, "working"),
                CreateEvent(secondJobId, 3, "done")
            ]));
        var reportPath = System.IO.Path.Combine(directory.Path, "reports", "events.json");
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventBenchmarkCommand.RunAsync(
            [
                "--provider", "file",
                "--path", directory.Path,
                "--trials", "2",
                "--warmup-trials", "0",
                "--page-size", "2",
                "--job-limit", "5",
                "--output", reportPath,
                "--json"
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkCommand.SuccessExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        Assert.True(File.Exists(reportPath));
        using var document = JsonDocument.Parse(output.ToString());
        var root = document.RootElement;
        Assert.Equal("coding-agent-event-benchmark/v2", root.GetProperty("schemaVersion").GetString());
        Assert.Equal("File", root.GetProperty("provider").GetString());
        Assert.True(root.GetProperty("readOnly").GetBoolean());
        Assert.Equal(2, root.GetProperty("dataset").GetProperty("totalJobs").GetInt64());
        Assert.Equal(5, root.GetProperty("dataset").GetProperty("totalEvents").GetInt64());
        Assert.Equal(10, root.GetProperty("replay").GetProperty("totalEventsRead").GetInt64());
        Assert.Equal(10, root.GetProperty("replay").GetProperty("totalPageReads").GetInt64());
        Assert.Equal(2, root.GetProperty("integrity").GetProperty("jobsChecked").GetInt32());
        Assert.True(root.GetProperty("integrity").GetProperty("isClean").GetBoolean());
        Assert.True(root.GetProperty("stability").GetProperty("isStable").GetBoolean());
        Assert.False(root.GetProperty("acceptance").GetProperty("evaluated").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("acceptance").GetProperty("passed").ValueKind);
        Assert.True(root.GetProperty("replay").GetProperty("pageReadDurationMilliseconds").GetProperty("p99").GetDouble() >= 0);

        var serializedReport = await File.ReadAllTextAsync(reportPath);
        Assert.DoesNotContain("secret-task", serializedReport, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-message", serializedReport, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-source", serializedReport, StringComparison.Ordinal);
        Assert.DoesNotContain(firstJobId.ToString(), serializedReport, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secondJobId.ToString(), serializedReport, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SequenceGap_ReturnsIntegrityFailureAndPersistsEvidence()
    {
        using var directory = new TemporaryDirectory();
        var jobId = Guid.NewGuid();
        await SaveSnapshotAsync(directory.Path, CreateSnapshot(
            jobId,
            [CreateEvent(jobId, 1, "first"), CreateEvent(jobId, 3, "third")]));
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventBenchmarkCommand.RunAsync(
            [
                "--provider", "file",
                "--path", directory.Path,
                "--trials", "1",
                "--warmup-trials", "0",
                "--page-size", "2",
                "--job-limit", "1",
                "--json"
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkCommand.IntegrityFailureExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        using var document = JsonDocument.Parse(output.ToString());
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
        Assert.Equal(1, integrity.GetProperty("missingSequences").GetInt64());
        Assert.Equal(0, integrity.GetProperty("eventCountMismatches").GetInt64());
    }

    [Fact]
    public async Task SqlServerProvider_RejectsCommandLineConnectionString()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventBenchmarkCommand.RunAsync(
            ["--provider", "sqlserver", "--connection-string", "Server=secret-host;Password=secret-value"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkCommand.UsageErrorExitCode, exitCode);
        Assert.Contains("Unknown argument: --connection-string", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-host", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlServerProvider_MissingEnvironmentVariableFailsWithoutCreatingReport()
    {
        const string environmentVariable = "CODING_AGENT_EVENT_BENCHMARK_TEST_MISSING";
        Environment.SetEnvironmentVariable(environmentVariable, null);
        using var directory = new TemporaryDirectory();
        var reportPath = System.IO.Path.Combine(directory.Path, "report.json");
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventBenchmarkCommand.RunAsync(
            [
                "--provider", "sqlserver",
                "--connection-string-env", environmentVariable,
                "--output", reportPath
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkCommand.ReadFailureExitCode, exitCode);
        Assert.Contains(environmentVariable, error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(reportPath));
    }

    [Fact]
    public async Task EmptyDataset_IsRejectedAsInsufficientForAProductionBenchmark()
    {
        using var directory = new TemporaryDirectory();
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventBenchmarkCommand.RunAsync(
            [
                "--provider", "file",
                "--path", directory.Path,
                "--trials", "1",
                "--warmup-trials", "0",
                "--json"
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkCommand.IntegrityFailureExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        using var document = JsonDocument.Parse(output.ToString());
        var integrity = document.RootElement.GetProperty("integrity");
        Assert.True(integrity.GetProperty("insufficientSample").GetBoolean());
        Assert.False(integrity.GetProperty("isClean").GetBoolean());
    }

    [Fact]
    public async Task Help_ExplainsReadOnlyModeAndExitCodes()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventBenchmarkCommand.RunAsync(
            ["--help"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkCommand.SuccessExitCode, exitCode);
        Assert.Contains("SQL mode is read-only", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("3 integrity failure", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("5 acceptance threshold failure", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task ExistingReport_IsNotOverwrittenWithoutExplicitAdvisoryOptIn()
    {
        using var directory = new TemporaryDirectory();
        var storePath = System.IO.Path.Combine(directory.Path, "jobs");
        var jobId = Guid.NewGuid();
        await SaveSnapshotAsync(storePath, CreateSnapshot(
            jobId,
            [CreateEvent(jobId, 1, "event")]));
        var reportPath = System.IO.Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(reportPath, "sentinel");
        var output = new StringWriter();
        var error = new StringWriter();

        var rejectedExitCode = await EventBenchmarkCommand.RunAsync(
            [
                "--provider", "file",
                "--path", storePath,
                "--trials", "1",
                "--warmup-trials", "0",
                "--output", reportPath
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkCommand.ReadFailureExitCode, rejectedExitCode);
        Assert.Equal("sentinel", await File.ReadAllTextAsync(reportPath));
        Assert.Contains("will not be replaced", error.ToString(), StringComparison.Ordinal);

        output.GetStringBuilder().Clear();
        error.GetStringBuilder().Clear();
        var replacedExitCode = await EventBenchmarkCommand.RunAsync(
            [
                "--provider", "file",
                "--path", storePath,
                "--trials", "1",
                "--warmup-trials", "0",
                "--output", reportPath,
                "--replace-output"
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkCommand.SuccessExitCode, replacedExitCode);
        Assert.Equal(string.Empty, error.ToString());
        Assert.NotEqual("sentinel", await File.ReadAllTextAsync(reportPath));
    }

    [Fact]
    public async Task FileProvider_CannotEvaluateProductionAcceptancePolicy()
    {
        using var directory = new TemporaryDirectory();
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventBenchmarkCommand.RunAsync(
            [
                "--provider", "file",
                "--path", directory.Path,
                "--output", System.IO.Path.Combine(directory.Path, "report.json"),
                "--acceptance-policy", System.IO.Path.Combine(directory.Path, "policy.json"),
                "--acceptance-policy-sha256", new string('a', 64)
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkCommand.UsageErrorExitCode, exitCode);
        Assert.Contains("only valid with --provider sqlserver", error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(System.IO.Path.Combine(directory.Path, "report.json")));
    }

    [Fact]
    public async Task ProductionAcceptancePolicy_CannotReplaceExistingEvidence()
    {
        using var directory = new TemporaryDirectory();
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await EventBenchmarkCommand.RunAsync(
            [
                "--provider", "sqlserver",
                "--output", System.IO.Path.Combine(directory.Path, "report.json"),
                "--replace-output",
                "--acceptance-policy", System.IO.Path.Combine(directory.Path, "policy.json"),
                "--acceptance-policy-sha256", new string('a', 64)
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkCommand.UsageErrorExitCode, exitCode);
        Assert.Contains("forbidden", error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(System.IO.Path.Combine(directory.Path, "report.json")));
    }

    [Fact]
    public async Task AcceptancePolicyLoader_BindsExactStrictPolicyBytes()
    {
        using var directory = new TemporaryDirectory();
        var policyPath = System.IO.Path.Combine(directory.Path, "policy.json");
        var policyJson = CreatePolicyJson();
        await File.WriteAllTextAsync(policyPath, policyJson, new UTF8Encoding(false));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(policyJson)));

        var loaded = await EventBenchmarkAcceptancePolicyLoader.LoadAsync(
            policyPath,
            digest,
            CancellationToken.None);

        Assert.Equal(EventBenchmarkAcceptancePolicyLoader.PolicySchemaVersion, loaded.Policy.SchemaVersion);
        Assert.Equal(1, loaded.Policy.RequiredPageSize);
        Assert.Equal(5_000, loaded.Policy.RequiredMaxEventsPerJob);
        Assert.Equal(digest, loaded.Sha256);
        await Assert.ThrowsAsync<EventBenchmarkPolicyValidationException>(() =>
            EventBenchmarkAcceptancePolicyLoader.LoadAsync(
                policyPath,
                new string('0', 64),
                CancellationToken.None));
    }

    [Fact]
    public async Task AcceptancePolicyLoader_RejectsDuplicatePropertiesEvenWhenDigestMatches()
    {
        using var directory = new TemporaryDirectory();
        var policyPath = System.IO.Path.Combine(directory.Path, "policy.json");
        var policyJson = CreatePolicyJson().Replace(
            "\"minimumMeasuredTrials\": 5,",
            "\"minimumMeasuredTrials\": 5,\n  \"minimumMeasuredTrials\": 5,",
            StringComparison.Ordinal);
        await File.WriteAllTextAsync(policyPath, policyJson, new UTF8Encoding(false));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(policyJson)));

        var exception = await Assert.ThrowsAsync<EventBenchmarkPolicyValidationException>(() =>
            EventBenchmarkAcceptancePolicyLoader.LoadAsync(
                policyPath,
                digest,
                CancellationToken.None));

        Assert.Contains("duplicated", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcceptancePolicyLoader_RejectsUtf8BomEvenWhenDigestMatches()
    {
        using var directory = new TemporaryDirectory();
        var policyPath = System.IO.Path.Combine(directory.Path, "policy.json");
        var payload = Encoding.UTF8.GetBytes(CreatePolicyJson());
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(payload).ToArray();
        await File.WriteAllBytesAsync(policyPath, bytes);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));

        var exception = await Assert.ThrowsAsync<EventBenchmarkPolicyValidationException>(() =>
            EventBenchmarkAcceptancePolicyLoader.LoadAsync(
                policyPath,
                digest,
                CancellationToken.None));

        Assert.Contains("byte-order mark", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcceptancePolicyLoader_RejectsUnknownPropertiesEvenWhenDigestMatches()
    {
        using var directory = new TemporaryDirectory();
        var policyPath = System.IO.Path.Combine(directory.Path, "policy.json");
        var policyJson = CreatePolicyJson().Replace(
            "\"minimumMeasuredTrials\": 5,",
            "\"minimumMeasuredTrials\": 5,\n  \"unreviewedOverride\": true,",
            StringComparison.Ordinal);
        await File.WriteAllTextAsync(policyPath, policyJson, new UTF8Encoding(false));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(policyJson)));

        var exception = await Assert.ThrowsAsync<EventBenchmarkPolicyValidationException>(() =>
            EventBenchmarkAcceptancePolicyLoader.LoadAsync(
                policyPath,
                digest,
                CancellationToken.None));

        Assert.Contains("not allowed", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcceptancePolicyLoader_RejectsInvalidThresholdEvenWhenDigestMatches()
    {
        using var directory = new TemporaryDirectory();
        var policyPath = System.IO.Path.Combine(directory.Path, "policy.json");
        var policyJson = CreatePolicyJson().Replace(
            "\"minimumEventsPerSecond\": 0.000001",
            "\"minimumEventsPerSecond\": 0",
            StringComparison.Ordinal);
        await File.WriteAllTextAsync(policyPath, policyJson, new UTF8Encoding(false));
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(policyJson)));

        var exception = await Assert.ThrowsAsync<EventBenchmarkPolicyValidationException>(() =>
            EventBenchmarkAcceptancePolicyLoader.LoadAsync(
                policyPath,
                digest,
                CancellationToken.None));

        Assert.Contains("finite positive", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Runner_DigestPinnedSqlPolicyProducesExplicitPass()
    {
        await using var source = new MutableBenchmarkSource(datasetChanges: false);
        var report = await EventBenchmarkRunner.RunAsync(
            source,
            CreateProductionOptions(),
            CreateLoadedPolicy(),
            CancellationToken.None);

        Assert.Equal("coding-agent-event-benchmark/v2", report.SchemaVersion);
        Assert.True(report.Integrity.IsClean);
        Assert.True(report.Stability.IsStable);
        Assert.True(report.Acceptance.Evaluated);
        Assert.True(report.Acceptance.Passed);
        Assert.Empty(report.Acceptance.FailedChecks);
        Assert.Equal(new string('a', 64), report.Acceptance.PolicySha256);
        Assert.Equal(105, report.Replay.PageReadDurationMilliseconds.Count);
        Assert.NotNull(report.Replay.PageReadDurationMilliseconds.P99);
    }

    [Fact]
    public async Task Runner_DatasetMutationFailsDigestPinnedAcceptanceWithoutInventingIntegrityFailure()
    {
        await using var source = new MutableBenchmarkSource(datasetChanges: true);
        var report = await EventBenchmarkRunner.RunAsync(
            source,
            CreateProductionOptions(),
            CreateLoadedPolicy(),
            CancellationToken.None);

        Assert.True(report.Integrity.IsClean);
        Assert.False(report.Stability.IsStable);
        Assert.False(report.Stability.DatasetStable);
        Assert.Equal(1, report.Stability.TotalEventsDelta);
        Assert.Equal(1, report.Stability.ChangedSampledTrajectories);
        Assert.True(report.Acceptance.Evaluated);
        Assert.False(report.Acceptance.Passed);
        Assert.Contains("dataset-stability", report.Acceptance.FailedChecks);
    }

    [Fact]
    public async Task Runner_ExpectedReplayEventBudgetFailsBeforeMeasuredReads()
    {
        await using var source = new MutableBenchmarkSource(datasetChanges: false);
        var options = CreateProductionOptions() with { MaxTotalReplayEvents = 99 };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EventBenchmarkRunner.RunAsync(source, options, null, CancellationToken.None));

        Assert.Contains("--max-total-replay-events", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, source.StartupProjectionLoadCount);
        Assert.Equal(0, source.EventPageLoadCount);
    }

    [Fact]
    public async Task Runner_ExpectedPageReadBudgetFailsBeforeMeasuredReads()
    {
        await using var source = new MutableBenchmarkSource(datasetChanges: false);
        var options = CreateProductionOptions() with { MaxTotalPageReads = 104 };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EventBenchmarkRunner.RunAsync(source, options, null, CancellationToken.None));

        Assert.Contains("--max-total-page-reads", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, source.StartupProjectionLoadCount);
        Assert.Equal(0, source.EventPageLoadCount);
    }

    [Fact]
    public async Task Runner_ObservedReplayEventBudgetStopsUnexpectedOverRead()
    {
        await using var source = new MutableBenchmarkSource(
            datasetChanges: false,
            actualEventCount: 21);
        var options = CreateProductionOptions() with
        {
            Trials = 1,
            WarmupTrials = 0,
            PageSize = 100,
            MaxTotalReplayEvents = 20
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EventBenchmarkRunner.RunAsync(source, options, null, CancellationToken.None));

        Assert.Contains("Observed replay events", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, source.EventPageLoadCount);
    }

    [Fact]
    public async Task Runner_ObservedPageReadBudgetStopsUnexpectedShortPages()
    {
        await using var source = new MutableBenchmarkSource(
            datasetChanges: false,
            actualEventCount: 200,
            maxItemsPerPage: 1);
        var options = CreateProductionOptions() with
        {
            Trials = 1,
            WarmupTrials = 0,
            PageSize = 20,
            MaxTotalPageReads = 100
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EventBenchmarkRunner.RunAsync(source, options, null, CancellationToken.None));

        Assert.Contains("Observed page reads", exception.Message, StringComparison.Ordinal);
        Assert.Equal(100, source.EventPageLoadCount);
    }

    [Fact]
    public async Task Runner_PolicyPinsPageSizeAndStartupProjectionCap()
    {
        await using var source = new MutableBenchmarkSource(datasetChanges: false);
        var options = CreateProductionOptions() with
        {
            Trials = 10,
            PageSize = 2,
            MaxEventsPerJob = 4_999
        };

        var report = await EventBenchmarkRunner.RunAsync(
            source,
            options,
            CreateLoadedPolicy(),
            CancellationToken.None);

        Assert.False(report.Acceptance.Passed);
        Assert.Equal(
            ["page-size", "max-events-per-job"],
            report.Acceptance.FailedChecks);
    }

    [Fact]
    public async Task Runner_LaterReplayCountDriftCannotRemainIntegrityClean()
    {
        await using var source = new MutableBenchmarkSource(
            datasetChanges: false,
            replayChanges: true);
        var options = CreateProductionOptions() with
        {
            Trials = 2,
            WarmupTrials = 0,
            PageSize = 1
        };

        var report = await EventBenchmarkRunner.RunAsync(
            source,
            options,
            null,
            CancellationToken.None);

        Assert.False(report.Integrity.IsClean);
        Assert.Equal(1, report.Integrity.EventCountMismatches);
        Assert.Equal(1, report.Integrity.LastSequenceMismatches);
        Assert.Equal(1, report.Integrity.TotalReplayEventCountMismatches);
    }

    private static EventBenchmarkOptions CreateProductionOptions() => new(
        EventBenchmarkProvider.SqlServer,
        null,
        EventBenchmarkCommand.DefaultConnectionStringEnvironmentVariable,
        "report.json",
        false,
        "policy.json",
        new string('a', 64),
        false,
        false,
        5,
        1,
        1,
        1,
        30,
        5_000,
        10_000_000,
        1_000_000);

    private static LoadedEventBenchmarkAcceptancePolicy CreateLoadedPolicy() => new(
        new EventBenchmarkAcceptancePolicy(
            EventBenchmarkAcceptancePolicyLoader.PolicySchemaVersion,
            5,
            1,
            1,
            5_000,
            1,
            20,
            1,
            100,
            60_000,
            60_000,
            60_000,
            60_000,
            0.000_001),
        new string('a', 64));

    private static string CreatePolicyJson() =>
        """
        {
          "schemaVersion": "coding-agent-event-benchmark-policy/v1",
          "minimumMeasuredTrials": 5,
          "minimumWarmupTrials": 1,
          "requiredPageSize": 1,
          "requiredMaxEventsPerJob": 5000,
          "minimumDatasetJobs": 1,
          "minimumDatasetEvents": 20,
          "minimumSampledJobs": 1,
          "minimumPageReadSamples": 100,
          "maximumStartupProjectionP95Milliseconds": 60000,
          "maximumPageReadP95Milliseconds": 60000,
          "maximumPageReadP99Milliseconds": 60000,
          "maximumFullReplayP95Milliseconds": 60000,
          "minimumEventsPerSecond": 0.000001
        }
        """;

    private sealed class MutableBenchmarkSource(
        bool datasetChanges,
        bool replayChanges = false,
        int actualEventCount = 20,
        int? maxItemsPerPage = null) : IEventBenchmarkSource
    {
        private readonly Guid _jobId = Guid.NewGuid();
        private int _discoveries;
        private int _replayAttempts;

        public string ProviderName => "SqlServer";

        public IReadOnlyList<string> Limitations => [];

        public int StartupProjectionLoadCount { get; private set; }

        public int EventPageLoadCount { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<EventBenchmarkDiscovery> DiscoverAsync(int jobLimit, CancellationToken cancellationToken)
        {
            var changed = datasetChanges && Interlocked.Increment(ref _discoveries) > 1;
            var eventCount = changed ? 21 : 20;
            return Task.FromResult(new EventBenchmarkDiscovery(
                new EventBenchmarkDataset(1, 0, 1, eventCount, eventCount * 100, null),
                [new EventBenchmarkTrajectory(_jobId, eventCount, eventCount)]));
        }

        public Task<StartupProjectionObservation> LoadStartupProjectionAsync(CancellationToken cancellationToken)
        {
            StartupProjectionLoadCount++;
            return Task.FromResult(new StartupProjectionObservation(1, 20));
        }

        public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
            Guid jobId,
            long afterSequence,
            int maxCount,
            CancellationToken cancellationToken)
        {
            EventPageLoadCount++;
            if (afterSequence == 0) _replayAttempts++;
            var replayEventCount = replayChanges && _replayAttempts > 1 ? 19 : actualEventCount;
            var effectivePageSize = Math.Min(maxCount, maxItemsPerPage ?? maxCount);
            var page = Enumerable.Range(1, replayEventCount)
                .Where(sequence => sequence > afterSequence)
                .Take(effectivePageSize)
                .Select(sequence => new AgentJobEvent
                {
                    JobId = _jobId,
                    Sequence = sequence,
                    Progress = new AgentRunProgress
                    {
                        Status = AgentRunStatus.Developing,
                        EventType = "benchmark-test",
                        Message = "event",
                        Timestamp = DateTimeOffset.Parse("2026-08-26T00:00:00Z").AddSeconds(sequence)
                    }
                })
                .ToArray();
            return Task.FromResult<IReadOnlyList<AgentJobEvent>>(page);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static AgentJobSnapshot CreateSnapshot(Guid jobId, IReadOnlyList<AgentJobEvent> events) =>
        new(
            new AgentRunJob
            {
                JobId = jobId,
                Request = new AgentRunRequest
                {
                    Task = "secret-task",
                    ProjectPath = "C:\\secret-project",
                    SourceIdentity = "secret-source"
                },
                Status = AgentJobStatus.Succeeded,
                RunStatus = AgentRunStatus.Succeeded,
                CurrentMessage = "complete",
                LastEventSequence = events.Max(jobEvent => jobEvent.Sequence),
                CreatedAt = DateTimeOffset.Parse("2026-08-17T00:00:00Z"),
                CompletedAt = DateTimeOffset.Parse("2026-08-17T00:01:00Z")
            },
            events.ToList());

    private static AgentJobEvent CreateEvent(Guid jobId, long sequence, string message) => new()
    {
        JobId = jobId,
        Sequence = sequence,
        Progress = new AgentRunProgress
        {
            Status = AgentRunStatus.Developing,
            EventType = "test",
            Message = message,
            Timestamp = DateTimeOffset.Parse("2026-08-17T00:00:00Z").AddSeconds(sequence)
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
                $"coding-agent-event-benchmark-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, true);
        }
    }
}
