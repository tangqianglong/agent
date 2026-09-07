using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.TrajectoryExport;

internal interface ITrajectoryExportSource : IAsyncDisposable
{
    string ProviderName { get; }
    IReadOnlyList<string> Limitations { get; }
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken);
    Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken);
}

internal sealed class FileTrajectoryExportSource(string path) : ITrajectoryExportSource
{
    private readonly string _path = Path.GetFullPath(path);
    private readonly FileAgentJobStore _store = new(
        Path.GetFullPath(path),
        NullLogger<FileAgentJobStore>.Instance);

    public string ProviderName => "File";

    public IReadOnlyList<string> Limitations { get; } =
    [
        "The file provider loads complete job snapshots and is intended for offline export, not SQL Server validation.",
        "The artifact contains relative timings and aggregate outcomes only; it cannot reconstruct prompts, source code, patches, or command output."
    ];

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_path))
            throw new TrajectorySourceException("The configured job directory does not exist.");

        return _store.InitializeAsync(cancellationToken);
    }

    public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken) =>
        ((IAgentJobStore)_store).LoadJobAsync(jobId, cancellationToken);

    public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken) =>
        ((IAgentJobStore)_store).LoadEventPageAsync(jobId, afterSequence, maxCount, cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class TrajectorySourceException(string safeMessage, Exception? innerException = null)
    : InvalidOperationException(safeMessage, innerException);
