namespace CodingAgent.EventBenchmarks;

public enum EventBenchmarkProvider
{
    File,
    SqlServer
}

public sealed record EventBenchmarkOptions(
    EventBenchmarkProvider Provider,
    string? Path,
    string ConnectionStringEnvironmentVariable,
    string? OutputPath,
    bool ReplaceOutput,
    string? AcceptancePolicyPath,
    string? AcceptancePolicySha256,
    bool Json,
    bool ShowHelp,
    int Trials,
    int WarmupTrials,
    int PageSize,
    int JobLimit,
    int TimeoutSeconds,
    int MaxEventsPerJob,
    long MaxTotalReplayEvents,
    long MaxTotalPageReads);

public sealed record EventBenchmarkReport(
    string SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    string Provider,
    bool ReadOnly,
    EventBenchmarkWorkload Workload,
    EventBenchmarkDataset Dataset,
    StartupProjectionBenchmark StartupProjection,
    EventReplayBenchmark Replay,
    EventIntegritySummary Integrity,
    EventBenchmarkStability Stability,
    EventBenchmarkAcceptance Acceptance,
    EventBenchmarkEnvironment Environment,
    IReadOnlyList<string> Limitations);

public sealed record EventBenchmarkWorkload(
    int Trials,
    int WarmupTrials,
    int PageSize,
    int JobLimit,
    int MaxEventsPerJob,
    long MaxTotalReplayEvents,
    long MaxTotalPageReads,
    long ExpectedTotalReplayEvents,
    long ExpectedTotalPageReads,
    int SampledJobs);

public sealed record EventBenchmarkDataset(
    long TotalJobs,
    long ActiveJobs,
    long TerminalJobs,
    long TotalEvents,
    long EventPayloadBytes,
    long? PhysicalSnapshotBytes);

public sealed record StartupProjectionBenchmark(
    NumericStatistics DurationMilliseconds,
    LongRange ObservedJobs,
    LongRange ObservedEvents);

public sealed record EventReplayBenchmark(
    int SampledJobs,
    long ExpectedEventsPerTrial,
    long TotalEventsRead,
    long TotalPageReads,
    NumericStatistics PageReadDurationMilliseconds,
    NumericStatistics PageSize,
    NumericStatistics FullReplayDurationMilliseconds,
    double EventsPerSecond);

public sealed record EventIntegritySummary(
    int JobsChecked,
    long MissingSequences,
    long DuplicateOrOutOfOrderEvents,
    long JobIdMismatches,
    long EventCountMismatches,
    long LastSequenceMismatches,
    long OversizedPages,
    long NonAdvancingPages,
    long TotalReplayEventCountMismatches,
    bool InsufficientSample)
{
    public bool IsClean => !InsufficientSample &&
                           MissingSequences == 0 &&
                           DuplicateOrOutOfOrderEvents == 0 &&
                           JobIdMismatches == 0 &&
                           EventCountMismatches == 0 &&
                           LastSequenceMismatches == 0 &&
                           OversizedPages == 0 &&
                           NonAdvancingPages == 0 &&
                           TotalReplayEventCountMismatches == 0;
}

public sealed record EventBenchmarkStability(
    bool DatasetStable,
    bool StartupProjectionStable,
    int ChangedDatasetFields,
    int ChangedSampledTrajectories,
    long TotalJobsDelta,
    long ActiveJobsDelta,
    long TerminalJobsDelta,
    long TotalEventsDelta,
    long EventPayloadBytesDelta,
    long? PhysicalSnapshotBytesDelta)
{
    public bool IsStable => DatasetStable && StartupProjectionStable;
}

public sealed record EventBenchmarkAcceptancePolicy(
    string SchemaVersion,
    int MinimumMeasuredTrials,
    int MinimumWarmupTrials,
    int RequiredPageSize,
    int RequiredMaxEventsPerJob,
    long MinimumDatasetJobs,
    long MinimumDatasetEvents,
    int MinimumSampledJobs,
    int MinimumPageReadSamples,
    double MaximumStartupProjectionP95Milliseconds,
    double MaximumPageReadP95Milliseconds,
    double MaximumPageReadP99Milliseconds,
    double MaximumFullReplayP95Milliseconds,
    double MinimumEventsPerSecond);

public sealed record EventBenchmarkAcceptance(
    bool Evaluated,
    bool? Passed,
    string? PolicySchemaVersion,
    string? PolicySha256,
    EventBenchmarkAcceptancePolicy? Policy,
    IReadOnlyList<string> FailedChecks);

public sealed record LongRange(long Minimum, long Maximum);

public sealed record NumericStatistics(
    int Count,
    double? Minimum,
    double? Median,
    double? Mean,
    double? P95,
    double? P99,
    double? Maximum);

public sealed record EventBenchmarkEnvironment(
    string Framework,
    string OperatingSystem,
    string OsArchitecture,
    string ProcessArchitecture,
    int ProcessorCount,
    bool ServerGarbageCollection);
