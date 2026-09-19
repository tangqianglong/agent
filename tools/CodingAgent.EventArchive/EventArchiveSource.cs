using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.Domain.Models;

namespace CodingAgent.EventArchive;

internal interface IEventArchiveSource : IAsyncDisposable
{
    string ProviderName { get; }
    string EligibilityTimestampSource { get; }
    IReadOnlyList<string> Limitations { get; }
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<EventArchiveCandidate>> DiscoverAsync(
        DateTimeOffset? fromUtc,
        DateTimeOffset cutoffUtc,
        int maxJobs,
        CancellationToken cancellationToken);
    Task<EventArchiveJobObservation?> LoadCompleteJobAsync(
        EventArchiveCandidate candidate,
        int pageSize,
        int maxEventsPerJob,
        CancellationToken cancellationToken);
}

internal sealed class FileEventArchiveSource : IEventArchiveSource
{
    private readonly string _storagePath;
    private readonly int _maxSnapshotBytes;
    private readonly JsonSerializerOptions _jsonOptions = EventArchiveJson.CreatePersistenceOptions();
    private Dictionary<Guid, string> _candidateFiles = [];

    public FileEventArchiveSource(string storagePath, int maxSnapshotBytes)
    {
        _storagePath = EventArchivePathSafety.NormalizePath(storagePath);
        _maxSnapshotBytes = maxSnapshotBytes;
    }

    public string ProviderName => "File";
    public string EligibilityTimestampSource => "AgentRunJob.CompletedAt";
    public IReadOnlyList<string> Limitations { get; } =
    [
        "File Job Store archive batches use each terminal Job's CompletedAt timestamp.",
        "The source is read twice and compared byte-semantically, but only a quiescent source or filesystem snapshot provides transaction-wide consistency.",
        "The archive is encrypted and authenticated, but directory ACLs, key custody, backup retention, and off-host replication remain deployment responsibilities."
    ];

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(_storagePath))
            throw new EventArchiveReadWriteException("The File Job Store directory does not exist.");
        EventArchivePathSafety.EnsureNoReparsePoints(_storagePath, includeLeaf: true);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<EventArchiveCandidate>> DiscoverAsync(
        DateTimeOffset? fromUtc,
        DateTimeOffset cutoffUtc,
        int maxJobs,
        CancellationToken cancellationToken)
    {
        var candidates = new List<EventArchiveCandidate>();
        var candidateFiles = new Dictionary<Guid, string>();
        var seenJobIds = new HashSet<Guid>();
        foreach (var file in Directory.EnumerateFiles(_storagePath, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EventArchivePathSafety.EnsureNoReparsePoints(file, includeLeaf: true);
            var snapshot = await ReadSnapshotAsync(file, cancellationToken);
            if (!seenJobIds.Add(snapshot.Job.JobId))
                throw new EventArchiveIntegrityException("The File Job Store contains duplicate Job identifiers.");
            var expectedName = $"{snapshot.Job.JobId:N}.json";
            if (!string.Equals(Path.GetFileName(file), expectedName, StringComparison.OrdinalIgnoreCase))
                throw new EventArchiveIntegrityException("A File Job Store filename does not match its persisted Job identifier.");

            if (!snapshot.Job.IsTerminal || snapshot.Job.CompletedAt is not { } eligibilityTimestamp)
                continue;
            if (eligibilityTimestamp >= cutoffUtc ||
                (fromUtc.HasValue && eligibilityTimestamp < fromUtc.Value))
            {
                continue;
            }

            var candidate = EventArchiveSourceValidation.CreateCandidate(snapshot, eligibilityTimestamp);
            candidates.Add(candidate);
            candidateFiles.Add(candidate.JobId, file);
            if (candidates.Count > maxJobs)
                throw new EventArchiveIntegrityException(
                    $"The archive window contains more than the configured {maxJobs} Job batch limit.");
        }

        candidates.Sort(EventArchiveSourceValidation.CompareCandidates);
        _candidateFiles = candidateFiles;
        return candidates;
    }

    public async Task<EventArchiveJobObservation?> LoadCompleteJobAsync(
        EventArchiveCandidate candidate,
        int pageSize,
        int maxEventsPerJob,
        CancellationToken cancellationToken)
    {
        _ = pageSize;
        if (!_candidateFiles.TryGetValue(candidate.JobId, out var file) || !File.Exists(file)) return null;
        var snapshot = await ReadSnapshotAsync(file, cancellationToken);
        var eligibilityTimestamp = snapshot.Job.CompletedAt;
        if (!eligibilityTimestamp.HasValue) return null;
        var current = EventArchiveSourceValidation.CreateCandidate(snapshot, eligibilityTimestamp.Value);
        EventArchiveSourceValidation.EnsureCandidateUnchanged(candidate, current);
        if (snapshot.Events.Count > maxEventsPerJob)
            throw new EventArchiveIntegrityException(
                $"An archive candidate exceeds the configured {maxEventsPerJob} Event per Job limit.");
        return new EventArchiveJobObservation(eligibilityTimestamp.Value, snapshot);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<AgentJobSnapshot> ReadSnapshotAsync(string path, CancellationToken cancellationToken)
    {
        var bytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            path,
            _maxSnapshotBytes,
            "A persisted File Job snapshot",
            cancellationToken);
        try
        {
            return JsonSerializer.Deserialize<AgentJobSnapshot>(bytes, _jsonOptions)
                ?? throw new EventArchiveIntegrityException("A persisted File Job snapshot is empty.");
        }
        catch (JsonException exception)
        {
            throw new EventArchiveIntegrityException("A persisted File Job snapshot contains invalid JSON.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}

internal static class EventArchiveSourceValidation
{
    private static readonly JsonSerializerOptions JsonOptions = EventArchiveJson.CreatePersistenceOptions();

    public static EventArchiveCandidate CreateCandidate(
        AgentJobSnapshot snapshot,
        DateTimeOffset eligibilityTimestamp)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(snapshot.Job);
        var events = snapshot.Events ?? [];
        var eventCount = events.LongCount();
        var minimumSequence = eventCount == 0 ? 0 : events.Min(item => item.Sequence);
        var maximumSequence = eventCount == 0 ? 0 : events.Max(item => item.Sequence);
        var metadataBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ArchiveJobMetadata(snapshot.Job, snapshot.Idempotency, snapshot.Owner),
            JsonOptions);
        return new EventArchiveCandidate(
            snapshot.Job.JobId,
            snapshot.Job.Status,
            eligibilityTimestamp,
            eventCount,
            minimumSequence,
            maximumSequence,
            snapshot.Job.LastEventSequence,
            Convert.ToHexString(SHA256.HashData(metadataBytes)));
    }

    public static void EnsureCandidateUnchanged(
        EventArchiveCandidate expected,
        EventArchiveCandidate actual)
    {
        if (expected != actual)
            throw new EventArchiveIntegrityException("An archive candidate changed while the archive was being created.");
    }

    public static int CompareCandidates(EventArchiveCandidate left, EventArchiveCandidate right)
    {
        var timestamp = left.EligibilityTimestampUtc.CompareTo(right.EligibilityTimestampUtc);
        return timestamp != 0 ? timestamp : left.JobId.CompareTo(right.JobId);
    }

    public static bool IsTerminal(AgentJobStatus status) =>
        status is AgentJobStatus.Succeeded or AgentJobStatus.Failed or AgentJobStatus.Cancelled;

    private sealed record ArchiveJobMetadata(
        AgentRunJob Job,
        AgentJobIdempotency? Idempotency,
        AgentResourceOwner Owner);
}
