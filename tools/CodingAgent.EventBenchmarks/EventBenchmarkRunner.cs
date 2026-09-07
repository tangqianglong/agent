using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using CodingAgent.Domain.Models;

namespace CodingAgent.EventBenchmarks;

internal static class EventBenchmarkRunner
{
    public const string ReportSchemaVersion = "coding-agent-event-benchmark/v2";

    public static async Task<EventBenchmarkReport> RunAsync(
        IEventBenchmarkSource source,
        EventBenchmarkOptions options,
        LoadedEventBenchmarkAcceptancePolicy? loadedPolicy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);

        await source.InitializeAsync(cancellationToken);
        var initialDiscovery = await source.DiscoverAsync(options.JobLimit, cancellationToken);
        var expectedEventsPerTrial = CalculateExpectedEventsPerTrial(initialDiscovery.Trajectories);
        var expectedTotalReplayEvents = CheckedMultiply(
            expectedEventsPerTrial,
            options.Trials,
            "Expected total replay event count exceeds Int64 capacity.");
        var expectedPageReadsPerTrial = CalculateExpectedPageReadsPerTrial(
            initialDiscovery.Trajectories,
            options.PageSize);
        var expectedTotalPageReads = CheckedMultiply(
            expectedPageReadsPerTrial,
            options.Trials,
            "Expected total page-read count exceeds Int64 capacity.");
        if (expectedTotalReplayEvents > options.MaxTotalReplayEvents)
        {
            throw new InvalidOperationException(
                $"Expected replay workload ({expectedTotalReplayEvents} events) exceeds --max-total-replay-events ({options.MaxTotalReplayEvents}).");
        }
        if (expectedTotalPageReads > options.MaxTotalPageReads)
        {
            throw new InvalidOperationException(
                $"Expected replay workload ({expectedTotalPageReads} page reads) exceeds --max-total-page-reads ({options.MaxTotalPageReads}).");
        }

        for (var warmup = 0; warmup < options.WarmupTrials; warmup++)
            _ = await source.LoadStartupProjectionAsync(cancellationToken);

        var startupDurations = new List<double>(options.Trials);
        var startupJobs = new List<long>(options.Trials);
        var startupEvents = new List<long>(options.Trials);
        for (var trial = 0; trial < options.Trials; trial++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            var observation = await source.LoadStartupProjectionAsync(cancellationToken);
            startupDurations.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            startupJobs.Add(observation.Jobs);
            startupEvents.Add(observation.Events);
        }

        var pageDurations = new List<double>();
        var pageSizes = new List<double>();
        var replayDurations = new List<double>();
        long totalEventsRead = 0;
        long totalPageReads = 0;
        long missingSequences = 0;
        long duplicateOrOutOfOrderEvents = 0;
        long jobIdMismatches = 0;
        long eventCountMismatches = 0;
        long lastSequenceMismatches = 0;
        long oversizedPages = 0;
        long nonAdvancingPages = 0;
        long totalReplayEventCountMismatches = 0;

        for (var trial = 0; trial < options.Trials; trial++)
        {
            long eventsReadForTrial = 0;
            foreach (var trajectory in initialDiscovery.Trajectories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var replayStarted = Stopwatch.GetTimestamp();
                long afterSequence = 0;
                long previousSequence = 0;
                long eventsReadForTrajectory = 0;
                var nonAdvancing = false;

                while (true)
                {
                    if (totalPageReads >= options.MaxTotalPageReads)
                    {
                        throw new InvalidOperationException(
                            "Observed page reads exceeded the configured process budget.");
                    }

                    var pageStarted = Stopwatch.GetTimestamp();
                    var page = await source.LoadEventPageAsync(
                        trajectory.JobId,
                        afterSequence,
                        options.PageSize,
                        cancellationToken);
                    pageDurations.Add(Stopwatch.GetElapsedTime(pageStarted).TotalMilliseconds);
                    pageSizes.Add(page.Count);
                    totalPageReads++;
                    if (page.Count == 0) break;

                    if (page.Count > options.PageSize)
                        oversizedPages++;
                    if (page.Count > options.MaxTotalReplayEvents - totalEventsRead)
                    {
                        throw new InvalidOperationException(
                            "Observed replay events exceeded the configured process budget.");
                    }

                    var maximumSequence = afterSequence;
                    foreach (var jobEvent in page)
                    {
                        totalEventsRead++;
                        eventsReadForTrial++;
                        eventsReadForTrajectory++;
                        maximumSequence = Math.Max(maximumSequence, jobEvent.Sequence);
                        InspectEvent(
                            trajectory,
                            jobEvent,
                            previousSequence,
                            ref missingSequences,
                            ref duplicateOrOutOfOrderEvents,
                            ref jobIdMismatches);
                        previousSequence = Math.Max(previousSequence, jobEvent.Sequence);
                    }

                    if (maximumSequence <= afterSequence)
                    {
                        nonAdvancingPages++;
                        nonAdvancing = true;
                        break;
                    }

                    afterSequence = maximumSequence;
                }

                replayDurations.Add(Stopwatch.GetElapsedTime(replayStarted).TotalMilliseconds);
                if (eventsReadForTrajectory != trajectory.EventCount)
                    eventCountMismatches++;
                if (!nonAdvancing && afterSequence != trajectory.ExpectedLastSequence)
                    lastSequenceMismatches++;
            }

            if (eventsReadForTrial != expectedEventsPerTrial)
                totalReplayEventCountMismatches++;
        }

        var finalDiscovery = await source.DiscoverAsync(options.JobLimit, cancellationToken);
        var startupJobRange = CalculateRange(startupJobs);
        var startupEventRange = CalculateRange(startupEvents);
        var stability = CalculateStability(
            initialDiscovery,
            finalDiscovery,
            startupJobRange,
            startupEventRange);
        var totalReplayMilliseconds = replayDurations.Sum();
        var eventsPerSecond = totalReplayMilliseconds <= 0
            ? 0
            : totalEventsRead / (totalReplayMilliseconds / 1000d);
        var integrity = new EventIntegritySummary(
            initialDiscovery.Trajectories.Count,
            missingSequences,
            duplicateOrOutOfOrderEvents,
            jobIdMismatches,
            eventCountMismatches,
            lastSequenceMismatches,
            oversizedPages,
            nonAdvancingPages,
            totalReplayEventCountMismatches,
            initialDiscovery.Trajectories.Count == 0 ||
            initialDiscovery.Trajectories.All(trajectory => trajectory.EventCount == 0));
        var workload = new EventBenchmarkWorkload(
            options.Trials,
            options.WarmupTrials,
            options.PageSize,
            options.JobLimit,
            options.MaxEventsPerJob,
            options.MaxTotalReplayEvents,
            options.MaxTotalPageReads,
            expectedTotalReplayEvents,
            expectedTotalPageReads,
            initialDiscovery.Trajectories.Count);
        var startupProjection = new StartupProjectionBenchmark(
            CalculateStatistics(startupDurations),
            startupJobRange,
            startupEventRange);
        var replay = new EventReplayBenchmark(
            initialDiscovery.Trajectories.Count,
            expectedEventsPerTrial,
            totalEventsRead,
            totalPageReads,
            CalculateStatistics(pageDurations),
            CalculateStatistics(pageSizes),
            CalculateStatistics(replayDurations),
            eventsPerSecond);
        var acceptance = EvaluateAcceptance(
            source.ProviderName,
            workload,
            initialDiscovery.Dataset,
            startupProjection,
            replay,
            integrity,
            stability,
            loadedPolicy);

        return new EventBenchmarkReport(
            ReportSchemaVersion,
            DateTimeOffset.UtcNow,
            source.ProviderName,
            true,
            workload,
            initialDiscovery.Dataset,
            startupProjection,
            replay,
            integrity,
            stability,
            acceptance,
            CreateEnvironment(),
            source.Limitations);
    }

    private static EventBenchmarkAcceptance EvaluateAcceptance(
        string provider,
        EventBenchmarkWorkload workload,
        EventBenchmarkDataset dataset,
        StartupProjectionBenchmark startupProjection,
        EventReplayBenchmark replay,
        EventIntegritySummary integrity,
        EventBenchmarkStability stability,
        LoadedEventBenchmarkAcceptancePolicy? loadedPolicy)
    {
        if (loadedPolicy is null)
            return new EventBenchmarkAcceptance(false, null, null, null, null, []);

        var policy = loadedPolicy.Policy;
        var failedChecks = new List<string>();
        AddFailureUnless(
            string.Equals(provider, EventBenchmarkProvider.SqlServer.ToString(), StringComparison.Ordinal),
            "provider-sqlserver",
            failedChecks);
        AddFailureUnless(integrity.IsClean, "integrity-clean", failedChecks);
        AddFailureUnless(stability.IsStable, "dataset-stability", failedChecks);
        AddFailureUnless(workload.Trials >= policy.MinimumMeasuredTrials, "measured-trials", failedChecks);
        AddFailureUnless(workload.WarmupTrials >= policy.MinimumWarmupTrials, "warmup-trials", failedChecks);
        AddFailureUnless(workload.PageSize == policy.RequiredPageSize, "page-size", failedChecks);
        AddFailureUnless(
            workload.MaxEventsPerJob == policy.RequiredMaxEventsPerJob,
            "max-events-per-job",
            failedChecks);
        AddFailureUnless(dataset.TotalJobs >= policy.MinimumDatasetJobs, "dataset-jobs", failedChecks);
        AddFailureUnless(dataset.TotalEvents >= policy.MinimumDatasetEvents, "dataset-events", failedChecks);
        AddFailureUnless(workload.SampledJobs >= policy.MinimumSampledJobs, "sampled-jobs", failedChecks);
        AddFailureUnless(
            replay.PageReadDurationMilliseconds.Count >= policy.MinimumPageReadSamples,
            "page-read-samples",
            failedChecks);
        AddFailureUnless(
            IsAtMost(
                startupProjection.DurationMilliseconds.P95,
                policy.MaximumStartupProjectionP95Milliseconds),
            "startup-projection-p95",
            failedChecks);
        AddFailureUnless(
            IsAtMost(replay.PageReadDurationMilliseconds.P95, policy.MaximumPageReadP95Milliseconds),
            "page-read-p95",
            failedChecks);
        AddFailureUnless(
            IsAtMost(replay.PageReadDurationMilliseconds.P99, policy.MaximumPageReadP99Milliseconds),
            "page-read-p99",
            failedChecks);
        AddFailureUnless(
            IsAtMost(replay.FullReplayDurationMilliseconds.P95, policy.MaximumFullReplayP95Milliseconds),
            "full-replay-p95",
            failedChecks);
        AddFailureUnless(
            double.IsFinite(replay.EventsPerSecond) && replay.EventsPerSecond >= policy.MinimumEventsPerSecond,
            "events-per-second",
            failedChecks);

        return new EventBenchmarkAcceptance(
            true,
            failedChecks.Count == 0,
            policy.SchemaVersion,
            loadedPolicy.Sha256,
            policy,
            failedChecks);
    }

    private static bool IsAtMost(double? observed, double maximum) =>
        observed is { } value && double.IsFinite(value) && value <= maximum;

    private static void AddFailureUnless(bool condition, string check, ICollection<string> failures)
    {
        if (!condition) failures.Add(check);
    }

    private static long CalculateExpectedEventsPerTrial(
        IReadOnlyList<EventBenchmarkTrajectory> trajectories)
    {
        long total = 0;
        foreach (var trajectory in trajectories)
        {
            if (trajectory.EventCount < 0)
                throw new InvalidOperationException("Discovered trajectory has a negative event count.");
            total = CheckedAdd(total, trajectory.EventCount, "Expected replay event count exceeds Int64 capacity.");
        }

        return total;
    }

    private static long CalculateExpectedPageReadsPerTrial(
        IReadOnlyList<EventBenchmarkTrajectory> trajectories,
        int pageSize)
    {
        long total = 0;
        foreach (var trajectory in trajectories)
        {
            if (trajectory.EventCount < 0)
                throw new InvalidOperationException("Discovered trajectory has a negative event count.");
            var nonEmptyPages = trajectory.EventCount == 0
                ? 0
                : ((trajectory.EventCount - 1) / pageSize) + 1;
            total = CheckedAdd(
                total,
                CheckedAdd(nonEmptyPages, 1, "Expected page-read count exceeds Int64 capacity."),
                "Expected page-read count exceeds Int64 capacity.");
        }

        return total;
    }

    private static long CheckedAdd(long left, long right, string message)
    {
        try
        {
            return checked(left + right);
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException(message, exception);
        }
    }

    private static long CheckedMultiply(long left, long right, string message)
    {
        try
        {
            return checked(left * right);
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException(message, exception);
        }
    }

    private static EventBenchmarkStability CalculateStability(
        EventBenchmarkDiscovery initial,
        EventBenchmarkDiscovery final,
        LongRange startupJobs,
        LongRange startupEvents)
    {
        var changedDatasetFields = 0;
        CountChange(initial.Dataset.TotalJobs, final.Dataset.TotalJobs, ref changedDatasetFields);
        CountChange(initial.Dataset.ActiveJobs, final.Dataset.ActiveJobs, ref changedDatasetFields);
        CountChange(initial.Dataset.TerminalJobs, final.Dataset.TerminalJobs, ref changedDatasetFields);
        CountChange(initial.Dataset.TotalEvents, final.Dataset.TotalEvents, ref changedDatasetFields);
        CountChange(initial.Dataset.EventPayloadBytes, final.Dataset.EventPayloadBytes, ref changedDatasetFields);
        if (initial.Dataset.PhysicalSnapshotBytes != final.Dataset.PhysicalSnapshotBytes)
            changedDatasetFields++;

        var initialTrajectories = initial.Trajectories.ToDictionary(trajectory => trajectory.JobId);
        var finalTrajectories = final.Trajectories.ToDictionary(trajectory => trajectory.JobId);
        var changedTrajectories = initialTrajectories.Keys
            .Union(finalTrajectories.Keys)
            .Count(jobId =>
                !initialTrajectories.TryGetValue(jobId, out var initialTrajectory) ||
                !finalTrajectories.TryGetValue(jobId, out var finalTrajectory) ||
                initialTrajectory.EventCount != finalTrajectory.EventCount ||
                initialTrajectory.ExpectedLastSequence != finalTrajectory.ExpectedLastSequence);
        var startupProjectionStable = startupJobs.Minimum == startupJobs.Maximum &&
                                      startupEvents.Minimum == startupEvents.Maximum;

        return new EventBenchmarkStability(
            changedDatasetFields == 0 && changedTrajectories == 0,
            startupProjectionStable,
            changedDatasetFields,
            changedTrajectories,
            checked(final.Dataset.TotalJobs - initial.Dataset.TotalJobs),
            checked(final.Dataset.ActiveJobs - initial.Dataset.ActiveJobs),
            checked(final.Dataset.TerminalJobs - initial.Dataset.TerminalJobs),
            checked(final.Dataset.TotalEvents - initial.Dataset.TotalEvents),
            checked(final.Dataset.EventPayloadBytes - initial.Dataset.EventPayloadBytes),
            initial.Dataset.PhysicalSnapshotBytes is { } initialPhysical &&
            final.Dataset.PhysicalSnapshotBytes is { } finalPhysical
                ? checked(finalPhysical - initialPhysical)
                : null);
    }

    private static void CountChange(long initial, long final, ref int changedFields)
    {
        if (initial != final) changedFields++;
    }

    private static void InspectEvent(
        EventBenchmarkTrajectory trajectory,
        AgentJobEvent jobEvent,
        long previousSequence,
        ref long missingSequences,
        ref long duplicateOrOutOfOrderEvents,
        ref long jobIdMismatches)
    {
        if (jobEvent.JobId != trajectory.JobId)
            jobIdMismatches++;
        if (jobEvent.Sequence <= previousSequence)
        {
            duplicateOrOutOfOrderEvents++;
            return;
        }

        if (jobEvent.Sequence > previousSequence + 1)
        {
            missingSequences = CheckedAdd(
                missingSequences,
                jobEvent.Sequence - previousSequence - 1,
                "Observed missing sequence count exceeds Int64 capacity.");
        }
    }

    internal static NumericStatistics CalculateStatistics(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        if (ordered.Length == 0)
            return new NumericStatistics(0, null, null, null, null, null, null);

        var median = ordered.Length % 2 == 0
            ? (ordered[(ordered.Length / 2) - 1] + ordered[ordered.Length / 2]) / 2d
            : ordered[ordered.Length / 2];
        var p95Index = PercentileIndex(ordered.Length, 0.95d);
        var p99Index = PercentileIndex(ordered.Length, 0.99d);
        return new NumericStatistics(
            ordered.Length,
            ordered[0],
            median,
            ordered.Average(),
            ordered[p95Index],
            ordered[p99Index],
            ordered[^1]);
    }

    private static int PercentileIndex(int count, double percentile) =>
        Math.Clamp((int)Math.Ceiling(count * percentile) - 1, 0, count - 1);

    private static LongRange CalculateRange(IReadOnlyCollection<long> values) =>
        values.Count == 0
            ? new LongRange(0, 0)
            : new LongRange(values.Min(), values.Max());

    private static EventBenchmarkEnvironment CreateEnvironment() => new(
        RuntimeInformation.FrameworkDescription,
        RuntimeInformation.OSDescription,
        RuntimeInformation.OSArchitecture.ToString(),
        RuntimeInformation.ProcessArchitecture.ToString(),
        Environment.ProcessorCount,
        GCSettings.IsServerGC);
}
