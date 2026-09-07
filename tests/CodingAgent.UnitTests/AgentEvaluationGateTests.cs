using CodingAgent.Application.Evaluation;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed class AgentEvaluationGateTests
{
    [Fact]
    public void EvaluationContract_UsesContentAddressedFixtureEvidenceV2()
    {
        Assert.Equal("coding-agent-evaluation-evidence/v2", AgentEvaluationContract.EvidenceSchemaVersion);
        Assert.Equal("coding-agent-evaluation-fixture-registry/v1", AgentEvaluationContract.FixtureRegistrySchemaVersion);
        Assert.Equal("coding-agent-evaluation-fixture-set/v1", AgentEvaluationContract.FixtureSetCommitmentVersion);
    }

    private const string SuiteDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string InputDigest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string RegistryArtifactDigest = "sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";

    [Fact]
    public void Evaluate_ExactReviewedTaskSetAndThresholds_Passes()
    {
        var suite = Suite(("compile", "compile the project\r\nthen test"), ("security", "review security"));
        var jobs = new[]
        {
            SuccessfulJob("compile the project\nthen test", 10, llmCalls: 4),
            SuccessfulJob("review security", 20, llmCalls: 6)
        };

        var evidence = Evaluate(suite, jobs);

        Assert.True(evidence.InputValid);
        Assert.True(evidence.Passed);
        Assert.Empty(evidence.InputIssues);
        Assert.Empty(evidence.ThresholdIssues);
        Assert.Equal(2, evidence.Tasks.Count);
        Assert.Equal(1, evidence.Summary.SuccessRate);
        Assert.Equal(20, evidence.Summary.P95DurationSeconds);
        Assert.Equal(5, evidence.Summary.AverageLlmCalls);
        Assert.Equal(SuiteDigest, evidence.SuiteArtifactSha256);
        Assert.Equal(InputDigest, evidence.InputArtifactSha256);
        Assert.Equal("production-fixtures", evidence.FixtureRegistryId);
        Assert.Equal("v1", evidence.FixtureRegistryVersion);
        Assert.Equal(RegistryArtifactDigest, evidence.FixtureRegistryArtifactSha256);
        Assert.Equal(suite.FixtureDigest, evidence.VerifiedFixtureDigest);
        Assert.Equal(1, evidence.FixtureFiles);
        Assert.Equal(7, evidence.FixtureBytes);
    }

    [Fact]
    public void Evaluate_MetricRegression_BlocksWithoutInvalidatingEvidence()
    {
        var suite = Suite(("compile", "compile"));
        suite.Thresholds.MaximumAverageLlmCalls = 3;
        var job = SuccessfulJob("compile", 10, llmCalls: 4);

        var evidence = Evaluate(suite, [job]);

        Assert.True(evidence.InputValid);
        Assert.False(evidence.Passed);
        var issue = Assert.Single(evidence.ThresholdIssues);
        Assert.Equal("average-llm-calls-above-maximum", issue.Code);
    }

    [Fact]
    public void Evaluate_MissingTaskAndUnknownReplacement_InvalidatesInput()
    {
        var suite = Suite(("compile", "compile"), ("test", "test"));
        var jobs = new[] { SuccessfulJob("compile", 10), SuccessfulJob("unreviewed", 10) };

        var evidence = Evaluate(suite, jobs);

        Assert.False(evidence.InputValid);
        Assert.False(evidence.Passed);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "missing-task-job" && issue.TaskId == "test");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "unknown-job-task");
        Assert.Empty(evidence.ThresholdIssues);
    }

    [Fact]
    public void Evaluate_DuplicateRunsForOneTask_CannotCherryPickBestAttempt()
    {
        var suite = Suite(("compile", "compile"));
        var jobs = new[] { SuccessfulJob("compile", 10), FailedJob("compile", 20) };

        var evidence = Evaluate(suite, jobs);

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "duplicate-task-job");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "job-set-size-mismatch");
        Assert.Empty(evidence.Tasks);
    }

    [Theory]
    [InlineData(AgentJobStatus.Running, AgentRunStatus.Developing, AgentRunStatus.Developing, "non-terminal-job")]
    [InlineData(AgentJobStatus.Succeeded, AgentRunStatus.Failed, AgentRunStatus.Succeeded, "inconsistent-terminal-status")]
    public void Evaluate_InvalidLifecycleEvidence_FailsClosed(
        AgentJobStatus jobStatus,
        AgentRunStatus runStatus,
        AgentRunStatus resultStatus,
        string expectedCode)
    {
        var suite = Suite(("compile", "compile"));
        var job = SuccessfulJob("compile", 10);
        job.Status = jobStatus;
        job.RunStatus = runStatus;
        job.Result!.Status = resultStatus;

        var evidence = Evaluate(suite, [job]);

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == expectedCode);
    }

    [Fact]
    public void Evaluate_MissingResultOrTimestamps_InvalidatesMetricEvidence()
    {
        var suite = Suite(("compile", "compile"));
        var job = SuccessfulJob("compile", 10);
        job.Result = null;
        job.CompletedAt = null;

        var evidence = Evaluate(suite, [job]);

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "missing-job-result");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "missing-job-timestamps");
        Assert.Empty(evidence.Tasks);
    }

    [Fact]
    public void Evaluate_InvalidOrDuplicateSuiteContract_IsRejected()
    {
        var suite = Suite(("compile", "compile"), ("test", "test"));
        suite.SchemaVersion = "coding-agent-evaluation-suite/latest";
        suite.Tasks[1].TaskId = "compile";
        suite.Tasks[1].RequestTaskSha256 = suite.Tasks[0].RequestTaskSha256;
        suite.Thresholds.MinimumSuccessRate = double.NaN;

        var evidence = Evaluate(suite, [SuccessfulJob("compile", 10)]);

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "unsupported-suite-schema");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "duplicate-task-id");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "duplicate-task-digest");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "invalid-minimum-success-rate");
    }

    [Fact]
    public void Evaluate_NullTaskDefinition_IsRejectedWithoutCrash()
    {
        var suite = Suite(("compile", "compile"));
        suite.Tasks = [null!];

        var evidence = AgentEvaluationGate.Evaluate(
            suite,
            [],
            SuiteDigest,
            InputDigest,
            FixtureVerification(suite),
            DateTimeOffset.Parse("2026-08-21T00:00:00Z"));

        Assert.False(evidence.InputValid);
        Assert.False(evidence.Passed);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "null-task-definition");
        Assert.Empty(evidence.Tasks);
    }

    [Fact]
    public void Evaluate_NullRequestTask_IsRejectedWithoutCrash()
    {
        var suite = Suite(("compile", "compile"));
        suite.Tasks[0].RequestTask = null!;

        var evidence = AgentEvaluationGate.Evaluate(
            suite,
            [SuccessfulJob("compile", 10)],
            SuiteDigest,
            InputDigest,
            FixtureVerification(suite),
            DateTimeOffset.Parse("2026-08-21T00:00:00Z"));

        Assert.False(evidence.InputValid);
        Assert.False(evidence.Passed);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "invalid-task-request");
    }

    [Fact]
    public void Evaluate_InvalidSuiteIdentity_ReturnsIssuesInsteadOfThrowing()
    {
        var suite = Suite(("compile", "compile"));
        suite.SuiteId = "INVALID/suite";

        var evidence = AgentEvaluationGate.Evaluate(
            suite,
            [SuccessfulJob("compile", 10)],
            SuiteDigest,
            InputDigest,
            FixtureVerification(suite),
            DateTimeOffset.Parse("2026-08-21T00:00:00Z"));

        Assert.False(evidence.InputValid);
        Assert.False(evidence.Passed);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "invalid-suite-id");
    }

    [Fact]
    public void Evaluate_NullJobEntry_ReturnsIssuesInsteadOfThrowing()
    {
        var suite = Suite(("compile", "compile"));

        var evidence = AgentEvaluationGate.Evaluate(
            suite,
            new AgentRunJob?[] { null },
            SuiteDigest,
            InputDigest,
            FixtureVerification(suite),
            DateTimeOffset.Parse("2026-08-21T00:00:00Z"));

        Assert.False(evidence.InputValid);
        Assert.False(evidence.Passed);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "null-job");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "missing-task-job");
        Assert.Equal(0, evidence.Summary.TotalJobs);
    }

    [Theory]
    [InlineData("SHA256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("sha256:abc")]
    public void Evaluate_NonCanonicalArtifactDigest_IsRejected(string digest)
    {
        var suite = Suite(("compile", "compile"));

        var evidence = AgentEvaluationGate.Evaluate(
            suite,
            [SuccessfulJob("compile", 10)],
            digest,
            InputDigest,
            FixtureVerification(suite),
            DateTimeOffset.Parse("2026-08-21T00:00:00Z"));

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "invalid-suite-artifact-digest");
    }

    [Fact]
    public void Evaluate_SourceIdentityMustBindSuiteTaskAndFixture()
    {
        var suite = Suite(("compile", "compile"));
        var job = SuccessfulJob("compile", 10);
        job.Request.SourceIdentity = "benchmark://wrong";

        var evidence = Evaluate(suite, [job]);

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "source-identity-mismatch");
    }
    [Fact]
    public void Evaluate_MissingValidationResult_InvalidatesMetricEvidence()
    {
        var suite = Suite(("compile", "compile"));
        var job = SuccessfulJob("compile", 10);
        job.Result!.Validation = null!;

        var evidence = Evaluate(suite, [job]);

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "missing-validation-result");
        Assert.Empty(evidence.ThresholdIssues);
    }

    [Fact]
    public void Evaluate_MalformedNestedMetricEvidence_IsRejectedWithoutCrash()
    {
        var suite = Suite(("compile", "compile"));
        var job = SuccessfulJob("compile", 10);
        job.Result!.Validation.QualityGates = null!;
        job.Result.PatchSelections = [null!];

        var evidence = Evaluate(suite, [job]);

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "invalid-validation-quality-gates");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "null-patch-selection");
        Assert.False(Assert.Single(evidence.Tasks).ValidationPassed);
    }

    [Fact]
    public void Evaluate_AggregateLlmCallOverflow_IsRejectedAndSummarySaturates()
    {
        var suite = Suite(("compile", "compile"), ("test", "test"));
        var first = SuccessfulJob("compile", 10, int.MaxValue);
        var second = SuccessfulJob("test", 10, int.MaxValue);

        var evidence = Evaluate(suite, [first, second]);

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "llm-call-total-overflow");
        Assert.Equal(int.MaxValue, evidence.Summary.TotalLlmCalls);
    }

    [Fact]
    public void Evaluate_NegativeCountersAndAttempt_AreRejected()
    {
        var suite = Suite(("compile", "compile"));
        var job = SuccessfulJob("compile", 10);
        job.Attempt = 0;
        job.Result!.LlmCalls = -1;

        var evidence = Evaluate(suite, [job]);

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "invalid-job-attempt");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "negative-result-counter");
    }


    [Fact]
    public void Evaluate_UnverifiedOrMismatchedFixtureEvidence_InvalidatesInput()
    {
        var suite = Suite(("compile", "compile"));
        var job = SuccessfulJob("compile", 10);
        var verification = FixtureVerification(suite);
        verification = new AgentEvaluationFixtureVerification
        {
            RegistryId = verification.RegistryId,
            RegistryVersion = verification.RegistryVersion,
            SuiteId = "wrong-suite",
            SuiteVersion = verification.SuiteVersion,
            RegistryArtifactSha256 = "not-a-digest",
            VerifiedFixtureDigest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
            TotalFiles = 0,
            TotalBytes = -1
        };

        var evidence = AgentEvaluationGate.Evaluate(
            suite,
            [job],
            SuiteDigest,
            InputDigest,
            verification,
            DateTimeOffset.Parse("2026-08-21T00:00:00Z"));

        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "fixture-registry-suite-mismatch");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "invalid-fixture-registry-artifact-digest");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "verified-fixture-digest-mismatch");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "invalid-verified-fixture-count");
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "invalid-verified-fixture-bytes");
    }

    [Fact]
    public void ComputeFixtureSetDigest_IsOrderIndependentAndBindsPathLengthKindAndContent()
    {
        var first = new AgentEvaluationFixtureEntry
        {
            Path = "repo/a.txt",
            Kind = "file",
            Length = 1,
            Sha256 = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        };
        var second = new AgentEvaluationFixtureEntry
        {
            Path = "repo/b.txt",
            Kind = "file",
            Length = 2,
            Sha256 = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        };

        var digest = AgentEvaluationContract.ComputeFixtureSetDigest([first, second]);

        Assert.Equal(digest, AgentEvaluationContract.ComputeFixtureSetDigest([second, first]));
        second.Length++;
        Assert.NotEqual(digest, AgentEvaluationContract.ComputeFixtureSetDigest([first, second]));
    }

    [Fact]
    public void ComputeTaskDigest_NormalizesOnlyLineEndings()
    {
        Assert.Equal(
            AgentEvaluationContract.ComputeTaskDigest("a\nb"),
            AgentEvaluationContract.ComputeTaskDigest("a\r\nb"));
        Assert.NotEqual(
            AgentEvaluationContract.ComputeTaskDigest("a\nb"),
            AgentEvaluationContract.ComputeTaskDigest("a\nb "));
    }

    private static AgentEvaluationEvidence Evaluate(
        AgentEvaluationSuite suite,
        IEnumerable<AgentRunJob> jobs)
    {
        var materialized = jobs.ToArray();
        foreach (var job in materialized.Where(job => string.IsNullOrEmpty(job.Request.SourceIdentity)))
        {
            var digest = AgentEvaluationContract.ComputeTaskDigest(job.Request.Task);
            var task = suite.Tasks.FirstOrDefault(candidate => candidate.RequestTaskSha256 == digest);
            if (task is not null)
            {
                job.Request.SourceIdentity = AgentEvaluationContract.BuildBenchmarkSourceIdentity(
                    suite.SuiteId,
                    suite.SuiteVersion,
                    task.TaskId,
                    suite.FixtureDigest);
            }
        }

        return AgentEvaluationGate.Evaluate(
            suite,
            materialized,
            SuiteDigest,
            InputDigest,
            FixtureVerification(suite),
            DateTimeOffset.Parse("2026-08-21T00:00:00Z"));
    }


    private static AgentEvaluationFixtureVerification FixtureVerification(AgentEvaluationSuite suite) => new()
    {
        RegistryId = "production-fixtures",
        RegistryVersion = "v1",
        SuiteId = suite.SuiteId,
        SuiteVersion = suite.SuiteVersion,
        RegistryArtifactSha256 = RegistryArtifactDigest,
        VerifiedFixtureDigest = suite.FixtureDigest,
        TotalFiles = 1,
        TotalBytes = 7
    };

    private static AgentEvaluationSuite Suite(params (string Id, string Task)[] tasks) => new()
    {
        SchemaVersion = AgentEvaluationContract.SuiteSchemaVersion,
        SuiteId = "production-smoke",
        SuiteVersion = "v1",
        FixtureDigest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
        Tasks = tasks.Select(task => new AgentEvaluationTaskDefinition
        {
            TaskId = task.Id,
            RequestTask = task.Task,
            RequestTaskSha256 = AgentEvaluationContract.ComputeTaskDigest(task.Task)
        }).ToList(),
        Thresholds = new AgentEvaluationThresholds
        {
            MinimumSuccessRate = 1,
            MinimumValidationPassRate = 1,
            MaximumP95DurationSeconds = 60,
            MaximumAverageLlmCalls = 10,
            MaximumAverageReviewIterations = 3,
            MaximumAverageBuildFixIterations = 2,
            MaximumDeterministicFallbackRate = 0.5
        }
    };

    private static AgentRunJob SuccessfulJob(string task, double durationSeconds, int llmCalls = 1)
    {
        var started = DateTimeOffset.Parse("2026-08-21T00:00:00Z");
        return new AgentRunJob
        {
            JobId = Guid.NewGuid(),
            Request = new AgentRunRequest { Task = task, ProjectPath = "/fixture" },
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            Attempt = 1,
            StartedAt = started,
            CompletedAt = started.AddSeconds(durationSeconds),
            Result = new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                LlmCalls = llmCalls,
                ReviewIterations = 1,
                BuildFixIterations = 0,
                Validation = SuccessfulValidation(),
                PatchSelections = [new PatchSelectionResult { UsedFallback = false }]
            }
        };
    }

    private static AgentRunJob FailedJob(string task, double durationSeconds)
    {
        var job = SuccessfulJob(task, durationSeconds);
        job.Status = AgentJobStatus.Failed;
        job.RunStatus = AgentRunStatus.Failed;
        job.Result!.Status = AgentRunStatus.Failed;
        job.Result.Validation = new ValidationSummary();
        return job;
    }

    private static ValidationSummary SuccessfulValidation()
    {
        static CommandResult Success() => new() { Status = CommandExecutionStatus.Succeeded };
        return new ValidationSummary { Restore = Success(), Build = Success(), Test = Success() };
    }
}

