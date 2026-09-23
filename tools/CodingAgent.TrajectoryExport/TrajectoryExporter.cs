using CodingAgent.Domain.Models;

namespace CodingAgent.TrajectoryExport;

internal static class TrajectoryExporter
{
    public const string ReportSchemaVersion = "coding-agent-trajectory/v1";
    public const string RedactionPolicyVersion = "coding-agent-trajectory-redaction/v1";

    private static readonly string[] ExcludedFieldClasses =
    [
        "job/run/conversation/source identifiers",
        "task, prompt, model response, and conversation text",
        "project, workspace, repository, and source identity paths",
        "event messages, work item identifiers, and role names",
        "plans, patches, reviews, and source code",
        "command file names, arguments, stdout, and stderr",
        "failure text, commit hashes, approval branches, and worktree metadata"
    ];

    public static async Task<SanitizedTrajectoryReport> ExportAsync(
        ITrajectoryExportSource source,
        Guid jobId,
        int pageSize,
        int maxEvents,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (jobId == Guid.Empty) throw new ArgumentException("Job ID must not be empty.", nameof(jobId));
        if (pageSize <= 0) throw new ArgumentOutOfRangeException(nameof(pageSize));
        if (maxEvents <= 0) throw new ArgumentOutOfRangeException(nameof(maxEvents));

        await source.InitializeAsync(cancellationToken);
        var initialSnapshot = await source.LoadJobAsync(jobId, cancellationToken)
            ?? throw new TrajectorySourceException("The requested job was not found.");
        var initialJob = initialSnapshot.Job;
        var initialJobSummary = CreateJobSummary(initialJob);
        var initialSnapshotMalformed = HasMalformedJob(initialJob);
        var expectedLastSequence = Math.Max(0, initialJob.LastEventSequence);
        var events = new List<SanitizedTrajectoryEvent>(Math.Min(maxEvents, 4096));
        long afterSequence = 0;
        long missingSequences = 0;
        var duplicateOrOutOfOrderEvents = 0;
        var jobIdMismatches = 0;
        var timestampRegressions = 0;
        var oversizedPages = 0;
        var nonAdvancingPages = 0;
        var truncated = false;
        var sourceChangedDuringExport = initialJob.LastEventSequence < 0;
        var malformedSource = initialSnapshotMalformed;
        long? previousElapsedMilliseconds = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await source.LoadEventPageAsync(
                jobId,
                afterSequence,
                pageSize,
                cancellationToken);
            if (page.Count > pageSize)
                oversizedPages++;
            if (page.Count == 0)
                break;

            var cursorBeforePage = afterSequence;
            foreach (var jobEvent in page)
            {
                if (jobEvent.Sequence > expectedLastSequence)
                {
                    sourceChangedDuringExport = true;
                    break;
                }

                if (events.Count >= maxEvents)
                {
                    truncated = true;
                    break;
                }

                if (jobEvent.JobId != jobId)
                    jobIdMismatches++;

                if (jobEvent.Sequence <= afterSequence)
                {
                    duplicateOrOutOfOrderEvents++;
                }
                else
                {
                    if (jobEvent.Sequence > afterSequence + 1)
                        missingSequences += jobEvent.Sequence - afterSequence - 1;
                    afterSequence = jobEvent.Sequence;
                }

                var progress = jobEvent.Progress;
                if (progress is null)
                {
                    malformedSource = true;
                    progress = new AgentRunProgress
                    {
                        Status = AgentRunStatus.Pending,
                        EventType = string.Empty,
                        Timestamp = initialJob.CreatedAt
                    };
                }

                var elapsedMilliseconds = CalculateElapsedMilliseconds(
                    initialJob.CreatedAt,
                    progress.Timestamp);
                if (progress.Timestamp < initialJob.CreatedAt ||
                    previousElapsedMilliseconds is not null &&
                    elapsedMilliseconds < previousElapsedMilliseconds.Value)
                {
                    timestampRegressions++;
                }
                previousElapsedMilliseconds = elapsedMilliseconds;

                events.Add(new SanitizedTrajectoryEvent(
                    jobEvent.Sequence,
                    elapsedMilliseconds,
                    progress.Status,
                    ClassifyEvent(progress.EventType, progress.Status),
                    progress.Attempt,
                    progress.Approved));
            }

            if (sourceChangedDuringExport || truncated)
                break;
            if (afterSequence <= cursorBeforePage)
            {
                nonAdvancingPages++;
                break;
            }
            if (afterSequence >= expectedLastSequence)
                break;
        }

        if (!truncated && !sourceChangedDuringExport && afterSequence < expectedLastSequence)
        {
            if (events.Count >= maxEvents)
                truncated = true;
            else
                missingSequences += expectedLastSequence - afterSequence;
        }

        var finalSnapshot = await source.LoadJobAsync(jobId, cancellationToken);
        if (finalSnapshot is null ||
            finalSnapshot.Job.LastEventSequence != initialJob.LastEventSequence ||
            finalSnapshot.Job.CreatedAt != initialJob.CreatedAt ||
            HasMalformedJob(finalSnapshot.Job) != initialSnapshotMalformed ||
            CreateJobSummary(finalSnapshot.Job) != initialJobSummary)
        {
            sourceChangedDuringExport = true;
        }

        var lastSequenceMismatch = initialJob.LastEventSequence != afterSequence;
        var nonTerminalSource = !initialJob.IsTerminal;
        var insufficientSample = events.Count == 0;
        var integrityIsClean =
            missingSequences == 0 &&
            duplicateOrOutOfOrderEvents == 0 &&
            jobIdMismatches == 0 &&
            timestampRegressions == 0 &&
            oversizedPages == 0 &&
            nonAdvancingPages == 0 &&
            !lastSequenceMismatch &&
            !sourceChangedDuringExport &&
            !nonTerminalSource &&
            !insufficientSample &&
            !malformedSource &&
            !truncated;
        var integrity = new TrajectoryIntegritySummary(
            initialJob.LastEventSequence,
            afterSequence,
            events.Count,
            missingSequences,
            duplicateOrOutOfOrderEvents,
            jobIdMismatches,
            timestampRegressions,
            oversizedPages,
            nonAdvancingPages,
            lastSequenceMismatch,
            sourceChangedDuringExport,
            nonTerminalSource,
            insufficientSample,
            malformedSource,
            truncated,
            integrityIsClean);

        return new SanitizedTrajectoryReport(
            ReportSchemaVersion,
            RedactionPolicyVersion,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            source.ProviderName,
            true,
            CreateJobSummary(initialJob),
            events,
            integrity,
            new TrajectoryRedactionSummary(true, ExcludedFieldClasses),
            source.Limitations);
    }

    private static SanitizedTrajectoryJob CreateJobSummary(AgentRunJob job)
    {
        var startedAt = job.StartedAt ?? job.Result?.StartedAt ?? job.CreatedAt;
        var completedAt = job.CompletedAt ?? job.Result?.CompletedAt ?? startedAt;
        var request = job.Request ?? new AgentRunRequest();
        return new SanitizedTrajectoryJob(
            job.Status,
            job.RunStatus,
            job.Attempt,
            job.CancellationRequested,
            job.IsTerminal,
            CalculateDurationMilliseconds(startedAt, completedAt),
            request.CommitChanges,
            request.RequireHumanApproval,
            request.ApprovalMode,
            job.Result is null ? null : CreateResultSummary(job.Result));
    }

    private static SanitizedTrajectoryResult CreateResultSummary(AgentRunResult result) => new(
        result.Status,
        result.LlmCalls,
        result.ReviewIterations,
        result.BuildFixIterations,
        result.Changes?.Count ?? 0,
        result.Reviews?.Count ?? 0,
        result.PatchSelections?.Count ?? 0,
        !string.IsNullOrWhiteSpace(result.CommitSha),
        !string.IsNullOrWhiteSpace(result.FailureReason),
        CreateValidationSummary(result.Validation));

    private static SanitizedValidationSummary CreateValidationSummary(ValidationSummary? validation)
    {
        validation ??= new ValidationSummary();
        var qualityGates = validation.QualityGates?.Values.ToArray() ?? [];
        return new SanitizedValidationSummary(
            validation.IsSuccessful,
            CreateCommandSummary(validation.Restore),
            CreateCommandSummary(validation.Build),
            CreateCommandSummary(validation.Test),
            qualityGates.Length,
            qualityGates.Count(result => result.Status == CommandExecutionStatus.Succeeded),
            qualityGates.Count(result => result.Status is
                CommandExecutionStatus.Failed or
                CommandExecutionStatus.TimedOut or
                CommandExecutionStatus.Cancelled or
                CommandExecutionStatus.Rejected),
            qualityGates.Count(result => result.Status == CommandExecutionStatus.Skipped));
    }

    private static SanitizedCommandSummary? CreateCommandSummary(CommandResult? result) =>
        result is null
            ? null
            : new SanitizedCommandSummary(
                result.Status,
                result.ExitCode,
                CalculateDurationMilliseconds(TimeSpan.Zero, result.Duration),
                result.TotalTests,
                result.PassedTests,
                result.FailedTests,
                result.SkippedTests);


    private static bool HasMalformedJob(AgentRunJob job) =>
        job.Request is null ||
        IsBefore(job.StartedAt, job.CreatedAt) ||
        IsBefore(job.CompletedAt, job.CreatedAt) ||
        IsBefore(job.CompletedAt, job.StartedAt) ||
        HasMalformedResult(job.Result, job.CreatedAt);

    private static bool HasMalformedResult(AgentRunResult? result, DateTimeOffset jobCreatedAt) =>
        result is not null &&
        (result.Changes is null ||
         result.Reviews is null ||
         result.PatchSelections is null ||
         result.Validation is null ||
         result.Validation.QualityGates is null ||
         result.StartedAt < jobCreatedAt ||
         IsBefore(result.CompletedAt, jobCreatedAt) ||
         IsBefore(result.CompletedAt, result.StartedAt));

    private static bool IsBefore(DateTimeOffset? value, DateTimeOffset? lowerBound) =>
        value is DateTimeOffset timestamp &&
        lowerBound is DateTimeOffset minimum &&
        timestamp < minimum;

    private static TrajectoryEventCategory ClassifyEvent(string? eventType, AgentRunStatus status)
    {
        var value = eventType?.Trim() ?? string.Empty;
        if (value.StartsWith("job.", StringComparison.OrdinalIgnoreCase))
            return TrajectoryEventCategory.Job;
        if (value.StartsWith("approval.", StringComparison.OrdinalIgnoreCase))
            return TrajectoryEventCategory.Approval;
        if (value.StartsWith("planner.", StringComparison.OrdinalIgnoreCase) || status == AgentRunStatus.Planning)
            return TrajectoryEventCategory.Planning;
        if (value.StartsWith("developer.", StringComparison.OrdinalIgnoreCase) || status == AgentRunStatus.Developing)
            return TrajectoryEventCategory.Development;
        if (value.StartsWith("reviewer.", StringComparison.OrdinalIgnoreCase) || status == AgentRunStatus.Reviewing)
            return TrajectoryEventCategory.Review;
        if (value.StartsWith("validator.", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("validation.", StringComparison.OrdinalIgnoreCase) ||
            status == AgentRunStatus.Validating)
        {
            return TrajectoryEventCategory.Validation;
        }
        if (value.StartsWith("integration.", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("source.", StringComparison.OrdinalIgnoreCase) ||
            status == AgentRunStatus.Integrating)
        {
            return TrajectoryEventCategory.Integration;
        }
        if (value.StartsWith("judge.", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("selection.", StringComparison.OrdinalIgnoreCase))
        {
            return TrajectoryEventCategory.Selection;
        }

        return TrajectoryEventCategory.Other;
    }

    private static long CalculateElapsedMilliseconds(DateTimeOffset origin, DateTimeOffset timestamp) =>
        CalculateDurationMilliseconds(origin, timestamp);

    private static long CalculateDurationMilliseconds(DateTimeOffset start, DateTimeOffset end) =>
        CalculateDurationMilliseconds(TimeSpan.Zero, end - start);

    private static long CalculateDurationMilliseconds(TimeSpan minimum, TimeSpan duration)
    {
        var bounded = duration < minimum ? minimum : duration;
        return checked((long)Math.Round(bounded.TotalMilliseconds, MidpointRounding.AwayFromZero));
    }
}

