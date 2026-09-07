using CodingAgent.Domain.Models;

namespace CodingAgent.EventBenchmarks;

internal interface IEventBenchmarkSource : IAsyncDisposable
{
    string ProviderName { get; }

    IReadOnlyList<string> Limitations { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<EventBenchmarkDiscovery> DiscoverAsync(int jobLimit, CancellationToken cancellationToken);

    Task<StartupProjectionObservation> LoadStartupProjectionAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken);
}

internal sealed record EventBenchmarkDiscovery(
    EventBenchmarkDataset Dataset,
    IReadOnlyList<EventBenchmarkTrajectory> Trajectories);

internal sealed record EventBenchmarkTrajectory(
    Guid JobId,
    long EventCount,
    long ExpectedLastSequence);

internal sealed record StartupProjectionObservation(long Jobs, long Events);
