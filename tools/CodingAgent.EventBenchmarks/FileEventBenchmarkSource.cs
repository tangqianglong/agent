using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.EventBenchmarks;

internal sealed class FileEventBenchmarkSource(string path) : IEventBenchmarkSource
{
    private static readonly JsonSerializerOptions EventJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path = Path.GetFullPath(path);
    private readonly FileAgentJobStore _store = new(
        Path.GetFullPath(path),
        NullLogger<FileAgentJobStore>.Instance);

    public string ProviderName => "File";

    public IReadOnlyList<string> Limitations { get; } =
    [
        "The file provider loads complete snapshots; its replay profile is not a substitute for SQL Server validation.",
        "physicalSnapshotBytes includes complete job snapshots, while eventPayloadBytes measures serialized event envelopes only.",
        "Timing includes local filesystem, JSON serialization, process scheduling, and benchmark harness overhead."
    ];

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_path))
            throw new InvalidOperationException($"Job directory does not exist: {_path}");

        return _store.InitializeAsync(cancellationToken);
    }

    public async Task<EventBenchmarkDiscovery> DiscoverAsync(
        int jobLimit,
        CancellationToken cancellationToken)
    {
        var snapshots = await _store.LoadAsync(cancellationToken);
        long eventPayloadBytes = 0;
        foreach (var snapshot in snapshots)
        {
            foreach (var jobEvent in snapshot.Events)
                eventPayloadBytes += JsonSerializer.SerializeToUtf8Bytes(jobEvent, EventJsonOptions).LongLength;
        }

        long physicalBytes = 0;
        foreach (var file in Directory.EnumerateFiles(_path, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            physicalBytes += new FileInfo(file).Length;
        }

        var trajectories = snapshots
            .Where(snapshot => snapshot.Events.Count > 0)
            .OrderByDescending(snapshot => snapshot.Events.Count)
            .ThenBy(snapshot => snapshot.Job.JobId)
            .Take(jobLimit)
            .Select(snapshot => new EventBenchmarkTrajectory(
                snapshot.Job.JobId,
                snapshot.Events.Count,
                snapshot.Job.LastEventSequence))
            .ToArray();
        var activeJobs = snapshots.LongCount(snapshot => !snapshot.Job.IsTerminal);
        var totalEvents = snapshots.Sum(snapshot => (long)snapshot.Events.Count);
        return new EventBenchmarkDiscovery(
            new EventBenchmarkDataset(
                snapshots.Count,
                activeJobs,
                snapshots.Count - activeJobs,
                totalEvents,
                eventPayloadBytes,
                physicalBytes),
            trajectories);
    }

    public async Task<StartupProjectionObservation> LoadStartupProjectionAsync(
        CancellationToken cancellationToken)
    {
        var snapshots = await ((IAgentJobStore)_store).LoadStartupAsync(cancellationToken);
        return new StartupProjectionObservation(
            snapshots.Count,
            snapshots.Sum(snapshot => (long)snapshot.Events.Count));
    }

    public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken) =>
        ((IAgentJobStore)_store).LoadEventPageAsync(jobId, afterSequence, maxCount, cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
