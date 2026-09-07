using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Domain.Models;

namespace CodingAgent.EventRetention;

internal interface IEventRetentionSource : IAsyncDisposable
{
    string ProviderName { get; }
    string EligibilityTimestampSource { get; }
    IReadOnlyList<string> Limitations { get; }
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<RetentionDiscovery> DiscoverAsync(
        DateTimeOffset cutoffUtc,
        int sampleJobs,
        CancellationToken cancellationToken);
    Task<RetentionJobObservation?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken);
    Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken);
}

internal sealed class FileEventRetentionSource : IEventRetentionSource
{
    private readonly string _path;
    private readonly JsonSerializerOptions _jsonOptions = EventRetentionJson.CreatePersistenceOptions();

    public FileEventRetentionSource(string path) => _path = Path.GetFullPath(path);

    public string ProviderName => "File";
    public string EligibilityTimestampSource => "job.completedAt";

    public IReadOnlyList<string> Limitations { get; } =
    [
        "The file provider uses Job.CompletedAt because the file store has no durable UpdatedAt column; SQL uses agent.AgentJobs.UpdatedAt.",
        "This tool only creates a read-only candidate plan. It never archives, deletes, truncates, or restores Job/Event data.",
        "A clean file-provider report validates the CLI and integrity contract, not SQL query plans, locks, permissions, or production retention execution."
    ];

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(_path))
            throw new EventRetentionSourceException("The configured job directory does not exist.");
        return Task.CompletedTask;
    }

    public async Task<RetentionDiscovery> DiscoverAsync(
        DateTimeOffset cutoffUtc,
        int sampleJobs,
        CancellationToken cancellationToken)
    {
        var files = Directory.EnumerateFiles(_path, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToArray();
        var parsed = new List<(AgentJobSnapshot Snapshot, byte[] Bytes)>();
        var malformedJobs = 0;
        long physicalBytes = 0;
        using var sourceFingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes;
            try
            {
                bytes = await File.ReadAllBytesAsync(file, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new EventRetentionSourceException("A persisted job file could not be read.", exception);
            }

            physicalBytes += bytes.LongLength;
            AppendFingerprintPart(sourceFingerprint, Path.GetFileName(file));
            sourceFingerprint.AppendData(bytes);

            try
            {
                var snapshot = JsonSerializer.Deserialize<AgentJobSnapshot>(bytes, _jsonOptions);
                if (snapshot?.Job is null)
                {
                    malformedJobs++;
                    continue;
                }

                snapshot = snapshot with { Events = snapshot.Events ?? [] };
                var expectedName = $"{snapshot.Job.JobId:N}.json";
                if (snapshot.Job.JobId == Guid.Empty ||
                    !string.Equals(Path.GetFileName(file), expectedName, StringComparison.OrdinalIgnoreCase))
                {
                    malformedJobs++;
                    continue;
                }
                parsed.Add((snapshot, bytes));
            }
            catch (JsonException)
            {
                malformedJobs++;
            }
        }

        var duplicateJobIds = parsed
            .GroupBy(item => item.Snapshot.Job.JobId)
            .Count(group => group.Count() > 1);
        var unique = parsed
            .GroupBy(item => item.Snapshot.Job.JobId)
            .Select(group => group.First())
            .ToArray();

        long totalEvents = 0;
        long eventPayloadBytes = 0;
        long terminalJobs = 0;
        long eligibleJobs = 0;
        long eligibleEvents = 0;
        long eligibleEventPayloadBytes = 0;
        long succeededJobs = 0;
        long failedJobs = 0;
        long cancelledJobs = 0;
        long tooRecentTerminalJobs = 0;
        long missingTimestampTerminalJobs = 0;
        long sequenceSummaryMismatches = 0;
        long lastSequenceMismatches = 0;
        long eventJobIdMismatches = 0;
        var eligibleCandidates = new List<RetentionCandidate>();

        foreach (var item in unique)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = item.Snapshot;
            var serializedEventBytes = snapshot.Events.Sum(jobEvent =>
                (long)JsonSerializer.SerializeToUtf8Bytes(jobEvent, _jsonOptions).Length);
            totalEvents += snapshot.Events.Count;
            eventPayloadBytes += serializedEventBytes;
            if (!snapshot.Job.IsTerminal) continue;

            terminalJobs++;
            if (snapshot.Job.CompletedAt is not { } completedAt)
            {
                missingTimestampTerminalJobs++;
                continue;
            }
            if (completedAt >= cutoffUtc)
            {
                tooRecentTerminalJobs++;
                continue;
            }

            eligibleJobs++;
            eligibleEvents += snapshot.Events.Count;
            eligibleEventPayloadBytes += serializedEventBytes;
            switch (snapshot.Job.Status)
            {
                case AgentJobStatus.Succeeded:
                    succeededJobs++;
                    break;
                case AgentJobStatus.Failed:
                    failedJobs++;
                    break;
                case AgentJobStatus.Cancelled:
                    cancelledJobs++;
                    break;
            }

            var orderedSequences = snapshot.Events.Select(jobEvent => jobEvent.Sequence).Order().ToArray();
            var minimumSequence = orderedSequences.Length == 0 ? 0 : orderedSequences[0];
            var maximumSequence = orderedSequences.Length == 0 ? 0 : orderedSequences[^1];
            if (!HasContiguousSequences(orderedSequences))
                sequenceSummaryMismatches++;
            if (snapshot.Job.LastEventSequence != maximumSequence)
                lastSequenceMismatches++;
            eventJobIdMismatches += snapshot.Events.LongCount(jobEvent => jobEvent.JobId != snapshot.Job.JobId);

            eligibleCandidates.Add(new RetentionCandidate(
                snapshot.Job.JobId,
                snapshot.Job.Status,
                completedAt,
                snapshot.Events.Count,
                serializedEventBytes,
                minimumSequence,
                maximumSequence,
                snapshot.Job.LastEventSequence,
                ComputeSha256Hex(JsonSerializer.SerializeToUtf8Bytes(snapshot.Job, _jsonOptions))));
        }

        var candidates = new EventRetentionCandidateSummary(
            eligibleJobs,
            eligibleEvents,
            eligibleEventPayloadBytes,
            succeededJobs,
            failedJobs,
            cancelledJobs,
            tooRecentTerminalJobs,
            missingTimestampTerminalJobs);
        var samples = SelectSamples(eligibleCandidates, sampleJobs);
        var fingerprint = Convert.ToHexString(sourceFingerprint.GetHashAndReset());
        var dataset = new EventRetentionDataset(
            unique.LongLength,
            unique.LongCount(item => !item.Snapshot.Job.IsTerminal),
            terminalJobs,
            totalEvents,
            eventPayloadBytes,
            physicalBytes);
        var issues = new RetentionDiscoveryIssues(
            duplicateJobIds,
            malformedJobs,
            sequenceSummaryMismatches,
            lastSequenceMismatches,
            eventJobIdMismatches);
        return new RetentionDiscovery(
            dataset,
            candidates,
            samples,
            eligibleCandidates.Select(ToMembershipCandidate).ToArray(),
            fingerprint,
            issues);
    }

    public async Task<RetentionJobObservation?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var path = Path.Combine(_path, $"{jobId:N}.json");
        if (!File.Exists(path)) return null;

        try
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            var snapshot = JsonSerializer.Deserialize<AgentJobSnapshot>(bytes, _jsonOptions);
            if (snapshot?.Job is null || snapshot.Job.JobId != jobId)
                throw new EventRetentionSourceException("A sampled job file has an invalid identity.");
            return new RetentionJobObservation(
                snapshot.Job.Status,
                snapshot.Job.CompletedAt,
                snapshot.Job.LastEventSequence,
                ComputeSha256Hex(JsonSerializer.SerializeToUtf8Bytes(snapshot.Job, _jsonOptions)));
        }
        catch (JsonException exception)
        {
            throw new EventRetentionSourceException("A sampled job file contains invalid JSON.", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new EventRetentionSourceException("A sampled job file could not be read.", exception);
        }
    }

    public async Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken)
    {
        if (maxCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCount));

        var path = Path.Combine(_path, $"{jobId:N}.json");
        if (!File.Exists(path)) return [];
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            var snapshot = JsonSerializer.Deserialize<AgentJobSnapshot>(bytes, _jsonOptions);
            if (snapshot?.Job is null || snapshot.Job.JobId != jobId)
                throw new EventRetentionSourceException("A sampled job file has an invalid identity.");
            return (snapshot.Events ?? [])
                .Where(jobEvent => jobEvent.Sequence > afterSequence)
                .OrderBy(jobEvent => jobEvent.Sequence)
                .Take(maxCount)
                .ToArray();
        }
        catch (JsonException exception)
        {
            throw new EventRetentionSourceException("A sampled job file contains invalid JSON.", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new EventRetentionSourceException("A sampled job file could not be read.", exception);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal static EventRetentionMembershipCandidate ToMembershipCandidate(RetentionCandidate candidate) =>
        new(
            candidate.JobId,
            candidate.Status,
            candidate.EligibilityTimestamp,
            candidate.EventCount,
            candidate.MinimumSequence,
            candidate.MaximumSequence,
            candidate.LastEventSequence);

    internal static IReadOnlyList<RetentionCandidate> SelectSamples(
        IEnumerable<RetentionCandidate> candidates,
        int sampleJobs) =>
        candidates
            .OrderByDescending(candidate => candidate.EventCount)
            .ThenBy(candidate => candidate.EligibilityTimestamp)
            .ThenBy(candidate => candidate.JobId)
            .Take(sampleJobs)
            .ToArray();

    internal static bool HasContiguousSequences(IReadOnlyList<long> orderedSequences)
    {
        for (var index = 0; index < orderedSequences.Count; index++)
        {
            if (orderedSequences[index] != index + 1L)
                return false;
        }
        return true;
    }

    internal static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));

    internal static void AppendFingerprintPart(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        hash.AppendData(BitConverter.GetBytes(bytes.Length));
        hash.AppendData(bytes);
    }
}

internal sealed class EventRetentionSourceException(string safeMessage, Exception? innerException = null)
    : InvalidOperationException(safeMessage, innerException);
