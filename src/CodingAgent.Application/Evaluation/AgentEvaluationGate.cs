using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Evaluation;

public static partial class AgentEvaluationContract
{
    public const string SuiteSchemaVersion = "coding-agent-evaluation-suite/v1";
    public const string EvidenceSchemaVersion = "coding-agent-evaluation-evidence/v2";
    public const int MaximumTasks = 1_000;

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifierRegex();

    [GeneratedRegex("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256DigestRegex();

    public static bool IsSafeIdentifier(string? value) =>
        value is not null && SafeIdentifierRegex().IsMatch(value);

    public static bool IsSha256Digest(string? value) =>
        value is not null && Sha256DigestRegex().IsMatch(value);

    public static string ComputeTaskDigest(string task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var normalized = task.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))
            .ToLowerInvariant();
    }
    public static string BuildBenchmarkSourceIdentity(
        string suiteId,
        string suiteVersion,
        string taskId,
        string fixtureDigest)
    {
        if (!IsSafeIdentifier(suiteId) || !IsSafeIdentifier(suiteVersion) || !IsSafeIdentifier(taskId))
            throw new ArgumentException("Benchmark source identity components must be canonical identifiers.");
        if (!IsSha256Digest(fixtureDigest))
            throw new ArgumentException("Benchmark fixture digest must be canonical.", nameof(fixtureDigest));
        return $"benchmark://{suiteId}/{suiteVersion}/{taskId}@{fixtureDigest}";
    }
}

public sealed class AgentEvaluationSuite
{
    public string SchemaVersion { get; set; } = string.Empty;
    public string SuiteId { get; set; } = string.Empty;
    public string SuiteVersion { get; set; } = string.Empty;
    public string FixtureDigest { get; set; } = string.Empty;
    public List<AgentEvaluationTaskDefinition> Tasks { get; set; } = [];
    public AgentEvaluationThresholds Thresholds { get; set; } = new();
}

public sealed class AgentEvaluationTaskDefinition
{
    public string TaskId { get; set; } = string.Empty;
    public string RequestTask { get; set; } = string.Empty;
    public string RequestTaskSha256 { get; set; } = string.Empty;
}

public sealed class AgentEvaluationThresholds
{
    public double MinimumSuccessRate { get; set; }
    public double MinimumValidationPassRate { get; set; }
    public double MaximumP95DurationSeconds { get; set; }
    public double MaximumAverageLlmCalls { get; set; }
    public double MaximumAverageReviewIterations { get; set; }
    public double MaximumAverageBuildFixIterations { get; set; }
    public double MaximumDeterministicFallbackRate { get; set; }
}

public sealed class AgentEvaluationGateIssue
{
    public string Code { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string? TaskId { get; init; }
    public Guid? JobId { get; init; }
}

public sealed class AgentEvaluationTaskResult
{
    public string TaskId { get; init; } = string.Empty;
    public Guid JobId { get; init; }
    public AgentJobStatus JobStatus { get; init; }
    public AgentRunStatus RunStatus { get; init; }
    public int Attempt { get; init; }
    public bool ValidationPassed { get; init; }
    public double DurationSeconds { get; init; }
    public int LlmCalls { get; init; }
    public int ReviewIterations { get; init; }
    public int BuildFixIterations { get; init; }
    public int PatchSelections { get; init; }
    public int DeterministicFallbacks { get; init; }
}

public sealed class AgentEvaluationEvidence
{
    public string SchemaVersion { get; init; } = AgentEvaluationContract.EvidenceSchemaVersion;
    public DateTimeOffset EvaluatedAtUtc { get; init; }
    public string SuiteId { get; init; } = string.Empty;
    public string SuiteVersion { get; init; } = string.Empty;
    public string FixtureDigest { get; init; } = string.Empty;
    public string FixtureRegistryId { get; init; } = string.Empty;
    public string FixtureRegistryVersion { get; init; } = string.Empty;
    public string FixtureRegistryArtifactSha256 { get; init; } = string.Empty;
    public string VerifiedFixtureDigest { get; init; } = string.Empty;
    public int FixtureFiles { get; init; }
    public long FixtureBytes { get; init; }
    public string SuiteArtifactSha256 { get; init; } = string.Empty;
    public string InputArtifactSha256 { get; init; } = string.Empty;
    public bool InputValid { get; init; }
    public bool Passed { get; init; }
    public AgentRunEvaluationSummary Summary { get; init; } = new();
    public IReadOnlyList<AgentEvaluationTaskResult> Tasks { get; init; } = [];
    public IReadOnlyList<AgentEvaluationGateIssue> InputIssues { get; init; } = [];
    public IReadOnlyList<AgentEvaluationGateIssue> ThresholdIssues { get; init; } = [];
}

/// <summary>
/// Evaluates an exact, versioned task set. Unknown, duplicate, missing, non-terminal, or incomplete
/// jobs invalidate the input instead of allowing operators to cherry-pick a favorable subset.
/// </summary>
public static class AgentEvaluationGate
{
    public static AgentEvaluationEvidence Evaluate(
        AgentEvaluationSuite suite,
        IEnumerable<AgentRunJob?> jobs,
        string suiteArtifactSha256,
        string inputArtifactSha256,
        AgentEvaluationFixtureVerification fixtureVerification,
        DateTimeOffset evaluatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(suite);
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(fixtureVerification);

        var inputIssues = ValidateSuite(suite).ToList();
        if (!AgentEvaluationContract.IsSha256Digest(suiteArtifactSha256))
            inputIssues.Add(Issue("invalid-suite-artifact-digest", "Suite artifact digest must be canonical sha256:<lowercase-hex>."));
        if (!AgentEvaluationContract.IsSha256Digest(inputArtifactSha256))
            inputIssues.Add(Issue("invalid-input-artifact-digest", "Input artifact digest must be canonical sha256:<lowercase-hex>."));
        foreach (var issue in ValidateFixtureVerification(suite, fixtureVerification))
            inputIssues.Add(issue);

        var jobEntries = jobs.ToArray();
        var allJobs = jobEntries.OfType<AgentRunJob>().ToArray();
        var nullJobCount = jobEntries.Length - allJobs.Length;
        if (nullJobCount > 0)
        {
            inputIssues.Add(Issue(
                "null-job",
                $"Evaluation input contains {nullJobCount} null job {(nullJobCount == 1 ? "entry" : "entries")}."));
        }

        var taskEntries = suite.Tasks ?? [];
        var taskDefinitions = taskEntries.OfType<AgentEvaluationTaskDefinition>().ToArray();
        var tasksByDigest = taskDefinitions
            .Select(task => new { Task = task, Digest = task.RequestTaskSha256 ?? string.Empty })
            .Where(item => AgentEvaluationContract.IsSha256Digest(item.Digest))
            .GroupBy(item => item.Digest, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.Task).ToArray(),
                StringComparer.Ordinal);
        var jobsByDigest = allJobs
            .GroupBy(job => AgentEvaluationContract.ComputeTaskDigest(job.Request?.Task ?? string.Empty), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);

        foreach (var duplicateJobId in allJobs.GroupBy(job => job.JobId).Where(group => group.Count() > 1))
        {
            inputIssues.Add(Issue(
                "duplicate-job-id",
                $"Job id {duplicateJobId.Key:N} appears more than once in the evaluation input.",
                jobId: duplicateJobId.Key));
        }

        foreach (var job in allJobs)
        {
            if (job.Request is null)
            {
                inputIssues.Add(Issue(
                    "missing-job-request",
                    "Job has no request payload.",
                    jobId: job.JobId));
            }

            var digest = AgentEvaluationContract.ComputeTaskDigest(job.Request?.Task ?? string.Empty);
            if (!tasksByDigest.ContainsKey(digest))
            {
                inputIssues.Add(Issue(
                    "unknown-job-task",
                    $"Job {job.JobId:N} does not match any task in the reviewed suite.",
                    jobId: job.JobId));
            }
        }

        var taskResults = new List<AgentEvaluationTaskResult>();
        foreach (var task in taskDefinitions.OrderBy(task => task.TaskId ?? string.Empty, StringComparer.Ordinal))
        {
            var taskDigest = task.RequestTaskSha256 ?? string.Empty;
            if (!AgentEvaluationContract.IsSha256Digest(taskDigest))
                continue;

            if (!jobsByDigest.TryGetValue(taskDigest, out var matchingJobs) || matchingJobs.Length == 0)
            {
                inputIssues.Add(Issue("missing-task-job", "The reviewed task has no matching job.", task.TaskId));
                continue;
            }

            if (matchingJobs.Length != 1)
            {
                inputIssues.Add(Issue(
                    "duplicate-task-job",
                    $"The reviewed task has {matchingJobs.Length} matching jobs; exactly one is required.",
                    task.TaskId));
                continue;
            }

            var job = matchingJobs[0];
            ValidateJob(suite, task, job, inputIssues);
            if (job.Result is null || !job.StartedAt.HasValue || !job.CompletedAt.HasValue)
                continue;

            var result = job.Result;
            var selections = (result.PatchSelections ?? []).OfType<PatchSelectionResult>().ToArray();
            taskResults.Add(new AgentEvaluationTaskResult
            {
                TaskId = task.TaskId ?? string.Empty,
                JobId = job.JobId,
                JobStatus = job.Status,
                RunStatus = job.RunStatus,
                Attempt = job.Attempt,
                ValidationPassed = result.Validation?.IsSuccessful == true,
                DurationSeconds = Math.Max(0, (job.CompletedAt.Value - job.StartedAt.Value).TotalSeconds),
                LlmCalls = result.LlmCalls,
                ReviewIterations = result.ReviewIterations,
                BuildFixIterations = result.BuildFixIterations,
                PatchSelections = selections.Length,
                DeterministicFallbacks = selections.Count(selection => selection.UsedFallback)
            });
        }

        if (jobEntries.Length != taskEntries.Count)
        {
            inputIssues.Add(Issue(
                "job-set-size-mismatch",
                $"Evaluation input has {jobEntries.Length} jobs but the suite requires exactly {taskEntries.Count}."));
        }

        if (HasLlmCallTotalOverflow(allJobs))
        {
            inputIssues.Add(Issue(
                "llm-call-total-overflow",
                "Aggregate LLM call count exceeds the evidence schema integer range."));
        }

        var inputValid = inputIssues.Count == 0;
        var summary = AgentRunEvaluator.Evaluate(allJobs);
        var thresholdIssues = inputValid
            ? EvaluateThresholds(suite.Thresholds, summary).ToArray()
            : [];

        return new AgentEvaluationEvidence
        {
            EvaluatedAtUtc = evaluatedAtUtc.ToUniversalTime(),
            SuiteId = suite.SuiteId ?? string.Empty,
            SuiteVersion = suite.SuiteVersion ?? string.Empty,
            FixtureDigest = suite.FixtureDigest ?? string.Empty,
            FixtureRegistryId = fixtureVerification.RegistryId ?? string.Empty,
            FixtureRegistryVersion = fixtureVerification.RegistryVersion ?? string.Empty,
            FixtureRegistryArtifactSha256 = fixtureVerification.RegistryArtifactSha256 ?? string.Empty,
            VerifiedFixtureDigest = fixtureVerification.VerifiedFixtureDigest ?? string.Empty,
            FixtureFiles = fixtureVerification.TotalFiles,
            FixtureBytes = fixtureVerification.TotalBytes,
            SuiteArtifactSha256 = suiteArtifactSha256 ?? string.Empty,
            InputArtifactSha256 = inputArtifactSha256 ?? string.Empty,
            InputValid = inputValid,
            Passed = inputValid && thresholdIssues.Length == 0,
            Summary = summary,
            Tasks = taskResults.OrderBy(task => task.TaskId, StringComparer.Ordinal).ToArray(),
            InputIssues = inputIssues
                .OrderBy(issue => issue.Code, StringComparer.Ordinal)
                .ThenBy(issue => issue.TaskId, StringComparer.Ordinal)
                .ThenBy(issue => issue.JobId)
                .ToArray(),
            ThresholdIssues = thresholdIssues
        };
    }

    private static IEnumerable<AgentEvaluationGateIssue> ValidateFixtureVerification(
        AgentEvaluationSuite suite,
        AgentEvaluationFixtureVerification verification)
    {
        if (!AgentEvaluationContract.IsSafeIdentifier(verification.RegistryId))
            yield return Issue("invalid-fixture-registry-id", "Fixture registry id must use the canonical identifier grammar.");
        if (!AgentEvaluationContract.IsSafeIdentifier(verification.RegistryVersion))
            yield return Issue("invalid-fixture-registry-version", "Fixture registry version must use the canonical identifier grammar.");
        if (!string.Equals(verification.SuiteId, suite.SuiteId, StringComparison.Ordinal) ||
            !string.Equals(verification.SuiteVersion, suite.SuiteVersion, StringComparison.Ordinal))
            yield return Issue("fixture-registry-suite-mismatch", "Fixture registry verification does not bind this suite id and version.");
        if (!AgentEvaluationContract.IsSha256Digest(verification.RegistryArtifactSha256))
            yield return Issue("invalid-fixture-registry-artifact-digest", "Fixture registry artifact digest must be canonical sha256:<lowercase-hex>.");
        if (!AgentEvaluationContract.IsSha256Digest(verification.VerifiedFixtureDigest))
            yield return Issue("invalid-verified-fixture-digest", "Verified fixture digest must be canonical sha256:<lowercase-hex>.");
        else if (!string.Equals(verification.VerifiedFixtureDigest, suite.FixtureDigest, StringComparison.Ordinal))
            yield return Issue("verified-fixture-digest-mismatch", "Verified fixture digest does not match the reviewed suite fixture digest.");
        if (verification.TotalFiles is < 1 or > AgentEvaluationContract.MaximumFixtureFiles)
            yield return Issue("invalid-verified-fixture-count", "Verified fixture file count is outside the supported range.");
        if (verification.TotalBytes is < 0 or > AgentEvaluationContract.MaximumFixtureTotalBytes)
            yield return Issue("invalid-verified-fixture-bytes", "Verified fixture byte count is outside the supported range.");
    }
    private static IEnumerable<AgentEvaluationGateIssue> ValidateSuite(AgentEvaluationSuite suite)
    {
        if (!string.Equals(suite.SchemaVersion, AgentEvaluationContract.SuiteSchemaVersion, StringComparison.Ordinal))
            yield return Issue("unsupported-suite-schema", $"Suite schema must be {AgentEvaluationContract.SuiteSchemaVersion}.");
        if (!AgentEvaluationContract.IsSafeIdentifier(suite.SuiteId))
            yield return Issue("invalid-suite-id", "Suite id must use 1-128 lowercase letters, digits, dots, underscores, or hyphens.");
        if (!AgentEvaluationContract.IsSafeIdentifier(suite.SuiteVersion))
            yield return Issue("invalid-suite-version", "Suite version must use 1-128 lowercase letters, digits, dots, underscores, or hyphens.");
        if (!AgentEvaluationContract.IsSha256Digest(suite.FixtureDigest))
            yield return Issue("invalid-fixture-digest", "Fixture digest must be canonical sha256:<lowercase-hex>.");
        if (suite.Tasks is null || suite.Tasks.Count is < 1 or > AgentEvaluationContract.MaximumTasks)
        {
            yield return Issue(
                "invalid-task-count",
                $"Suite must define between 1 and {AgentEvaluationContract.MaximumTasks} tasks.");
            yield break;
        }

        var taskDefinitions = suite.Tasks.OfType<AgentEvaluationTaskDefinition>().ToArray();
        var nullTaskCount = suite.Tasks.Count - taskDefinitions.Length;
        if (nullTaskCount > 0)
        {
            yield return Issue(
                "null-task-definition",
                $"Suite contains {nullTaskCount} null task {(nullTaskCount == 1 ? "definition" : "definitions")}.");
        }

        foreach (var task in taskDefinitions)
        {
            if (!AgentEvaluationContract.IsSafeIdentifier(task.TaskId))
                yield return Issue("invalid-task-id", "Task id is outside the canonical identifier grammar.", task.TaskId);

            var requestTaskValid = IsValidTaskRequest(task.RequestTask);
            if (!requestTaskValid)
                yield return Issue("invalid-task-request", "Task request must contain 1-100000 characters and no unsupported control characters.", task.TaskId);

            if (!AgentEvaluationContract.IsSha256Digest(task.RequestTaskSha256))
            {
                yield return Issue("invalid-task-digest", "Task request digest must be canonical sha256:<lowercase-hex>.", task.TaskId);
            }
            else if (requestTaskValid &&
                     !string.Equals(AgentEvaluationContract.ComputeTaskDigest(task.RequestTask), task.RequestTaskSha256, StringComparison.Ordinal))
            {
                yield return Issue("task-request-digest-mismatch", "Task request does not match its reviewed SHA-256 digest.", task.TaskId);
            }
        }

        foreach (var group in taskDefinitions
                     .GroupBy(task => task.TaskId ?? string.Empty, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            yield return Issue("duplicate-task-id", "Task id appears more than once.", group.Key);
        }

        foreach (var group in taskDefinitions
                     .GroupBy(task => task.RequestTaskSha256 ?? string.Empty, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            yield return Issue("duplicate-task-digest", "Task request digest appears more than once.", group.First().TaskId);
        }

        if (suite.Thresholds is null)
        {
            yield return Issue("missing-thresholds", "Suite thresholds are required.");
            yield break;
        }

        foreach (var issue in ValidateThresholds(suite.Thresholds))
            yield return issue;
    }

    private static bool IsValidTaskRequest(string? requestTask) =>
        !string.IsNullOrWhiteSpace(requestTask) &&
        requestTask.Length <= 100_000 &&
        !requestTask.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t');

    private static bool HasLlmCallTotalOverflow(IEnumerable<AgentRunJob> jobs)
    {
        long total = 0;
        foreach (var job in jobs)
        {
            var count = job.Result?.LlmCalls;
            if (!count.HasValue || count.Value < 0)
                continue;
            total += count.Value;
            if (total > int.MaxValue)
                return true;
        }

        return false;
    }

    private static IEnumerable<AgentEvaluationGateIssue> ValidateThresholds(AgentEvaluationThresholds thresholds)
    {
        if (!IsRatio(thresholds.MinimumSuccessRate))
            yield return Issue("invalid-minimum-success-rate", "Minimum success rate must be finite and between 0 and 1.");
        if (!IsRatio(thresholds.MinimumValidationPassRate))
            yield return Issue("invalid-minimum-validation-pass-rate", "Minimum validation pass rate must be finite and between 0 and 1.");
        if (!IsNonNegativeFinite(thresholds.MaximumP95DurationSeconds))
            yield return Issue("invalid-maximum-p95-duration", "Maximum p95 duration must be finite and non-negative.");
        if (!IsNonNegativeFinite(thresholds.MaximumAverageLlmCalls))
            yield return Issue("invalid-maximum-average-llm-calls", "Maximum average LLM calls must be finite and non-negative.");
        if (!IsNonNegativeFinite(thresholds.MaximumAverageReviewIterations))
            yield return Issue("invalid-maximum-average-review-iterations", "Maximum average review iterations must be finite and non-negative.");
        if (!IsNonNegativeFinite(thresholds.MaximumAverageBuildFixIterations))
            yield return Issue("invalid-maximum-average-build-fix-iterations", "Maximum average build-fix iterations must be finite and non-negative.");
        if (!IsRatio(thresholds.MaximumDeterministicFallbackRate))
            yield return Issue("invalid-maximum-fallback-rate", "Maximum deterministic fallback rate must be finite and between 0 and 1.");
    }

    private static void ValidateJob(
        AgentEvaluationSuite suite,
        AgentEvaluationTaskDefinition task,
        AgentRunJob job,
        ICollection<AgentEvaluationGateIssue> issues)
    {
        if (AgentEvaluationContract.IsSafeIdentifier(suite.SuiteId) &&
            AgentEvaluationContract.IsSafeIdentifier(suite.SuiteVersion) &&
            AgentEvaluationContract.IsSafeIdentifier(task.TaskId) &&
            AgentEvaluationContract.IsSha256Digest(suite.FixtureDigest))
        {
            var expectedSourceIdentity = AgentEvaluationContract.BuildBenchmarkSourceIdentity(
                suite.SuiteId,
                suite.SuiteVersion,
                task.TaskId,
                suite.FixtureDigest);
            if (!string.Equals(job.Request?.SourceIdentity, expectedSourceIdentity, StringComparison.Ordinal))
            {
                issues.Add(Issue(
                    "source-identity-mismatch",
                    "Task job does not bind the reviewed suite, task, and fixture digest in its source identity.",
                    task.TaskId,
                    job.JobId));
            }
        }
        if (!job.IsTerminal)
            issues.Add(Issue("non-terminal-job", "Task job is not terminal.", task.TaskId, job.JobId));
        if (!job.StartedAt.HasValue || !job.CompletedAt.HasValue)
            issues.Add(Issue("missing-job-timestamps", "Task job must contain start and completion timestamps.", task.TaskId, job.JobId));
        else if (job.CompletedAt.Value < job.StartedAt.Value)
            issues.Add(Issue("invalid-job-duration", "Task job completion precedes its start time.", task.TaskId, job.JobId));
        if (job.Result is null)
        {
            issues.Add(Issue("missing-job-result", "Task job has no result; metric evidence is incomplete.", task.TaskId, job.JobId));
            return;
        }

        if (!IsConsistentTerminal(job.Status, job.RunStatus, job.Result.Status))
        {
            issues.Add(Issue(
                "inconsistent-terminal-status",
                $"Job status {job.Status}, run status {job.RunStatus}, and result status {job.Result.Status} are inconsistent.",
                task.TaskId,
                job.JobId));
        }
        if (job.Result.LlmCalls < 0 || job.Result.ReviewIterations < 0 || job.Result.BuildFixIterations < 0)
            issues.Add(Issue("negative-result-counter", "Result counters must be non-negative.", task.TaskId, job.JobId));
        if (job.Result.Validation is null)
        {
            issues.Add(Issue(
                "missing-validation-result",
                "Task job has no validation result; validation-rate evidence is incomplete.",
                task.TaskId,
                job.JobId));
        }
        else if (job.Result.Validation.QualityGates is null)
        {
            issues.Add(Issue(
                "invalid-validation-quality-gates",
                "Validation quality-gate results cannot be null.",
                task.TaskId,
                job.JobId));
        }
        else if (job.Result.Validation.QualityGates.Values.Any(result => result is null))
        {
            issues.Add(Issue(
                "null-quality-gate-result",
                "Validation quality-gate results cannot contain null entries.",
                task.TaskId,
                job.JobId));
        }

        if (job.Result.PatchSelections is null)
        {
            issues.Add(Issue(
                "missing-patch-selections",
                "Task job has no patch-selection collection; fallback-rate evidence is incomplete.",
                task.TaskId,
                job.JobId));
        }
        else if (job.Result.PatchSelections.Any(selection => selection is null))
        {
            issues.Add(Issue(
                "null-patch-selection",
                "Patch-selection evidence cannot contain null entries.",
                task.TaskId,
                job.JobId));
        }

        if (job.Attempt < 1)
            issues.Add(Issue("invalid-job-attempt", "Job attempt must be at least 1.", task.TaskId, job.JobId));
    }

    private static bool IsConsistentTerminal(
        AgentJobStatus jobStatus,
        AgentRunStatus runStatus,
        AgentRunStatus resultStatus) =>
        jobStatus switch
        {
            AgentJobStatus.Succeeded => runStatus == AgentRunStatus.Succeeded && resultStatus == AgentRunStatus.Succeeded,
            AgentJobStatus.Cancelled => runStatus == AgentRunStatus.Cancelled && resultStatus == AgentRunStatus.Cancelled,
            AgentJobStatus.Failed => runStatus is AgentRunStatus.Failed or AgentRunStatus.TimedOut or AgentRunStatus.MaxIterationsExceeded &&
                                     resultStatus == runStatus,
            _ => false
        };

    private static IEnumerable<AgentEvaluationGateIssue> EvaluateThresholds(
        AgentEvaluationThresholds thresholds,
        AgentRunEvaluationSummary summary)
    {
        if (summary.SuccessRate < thresholds.MinimumSuccessRate)
            yield return ThresholdIssue("success-rate-below-minimum", summary.SuccessRate, thresholds.MinimumSuccessRate, minimum: true);
        if (summary.ValidationPassRate < thresholds.MinimumValidationPassRate)
            yield return ThresholdIssue("validation-pass-rate-below-minimum", summary.ValidationPassRate, thresholds.MinimumValidationPassRate, minimum: true);
        if (summary.P95DurationSeconds > thresholds.MaximumP95DurationSeconds)
            yield return ThresholdIssue("p95-duration-above-maximum", summary.P95DurationSeconds, thresholds.MaximumP95DurationSeconds);
        if (summary.AverageLlmCalls > thresholds.MaximumAverageLlmCalls)
            yield return ThresholdIssue("average-llm-calls-above-maximum", summary.AverageLlmCalls, thresholds.MaximumAverageLlmCalls);
        if (summary.AverageReviewIterations > thresholds.MaximumAverageReviewIterations)
            yield return ThresholdIssue("average-review-iterations-above-maximum", summary.AverageReviewIterations, thresholds.MaximumAverageReviewIterations);
        if (summary.AverageBuildFixIterations > thresholds.MaximumAverageBuildFixIterations)
            yield return ThresholdIssue("average-build-fix-iterations-above-maximum", summary.AverageBuildFixIterations, thresholds.MaximumAverageBuildFixIterations);
        if (summary.DeterministicFallbackRate > thresholds.MaximumDeterministicFallbackRate)
            yield return ThresholdIssue("fallback-rate-above-maximum", summary.DeterministicFallbackRate, thresholds.MaximumDeterministicFallbackRate);
    }

    private static AgentEvaluationGateIssue ThresholdIssue(
        string code,
        double actual,
        double threshold,
        bool minimum = false) =>
        Issue(
            code,
            $"Observed value {actual:R} is {(minimum ? "below minimum" : "above maximum")} {threshold:R}.");

    private static bool IsRatio(double value) => double.IsFinite(value) && value is >= 0 and <= 1;
    private static bool IsNonNegativeFinite(double value) => double.IsFinite(value) && value >= 0;

    private static AgentEvaluationGateIssue Issue(
        string code,
        string message,
        string? taskId = null,
        Guid? jobId = null) =>
        new() { Code = code, Message = message, TaskId = taskId, JobId = jobId };
}




