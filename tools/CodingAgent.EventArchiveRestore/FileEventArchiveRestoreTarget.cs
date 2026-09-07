using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Domain.Models;
using CodingAgent.EventArchive;

namespace CodingAgent.EventArchiveRestore;

internal sealed class FileEventArchiveRestoreTarget : IEventArchiveRestoreTarget
{
    private const string IntentMarker = "coding-agent-event-archive-restore/file-target-must-not-exist/v1";
    private readonly string _targetPath;
    private readonly int _maximumSnapshotBytes;
    private readonly HashSet<Guid> _writtenJobIds = [];
    private string? _stagingPath;
    private int _expectedJobs;
    private bool _committed;

    public FileEventArchiveRestoreTarget(
        string targetPath,
        int maximumSnapshotBytes,
        byte[] evidenceKey)
    {
        if (maximumSnapshotBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumSnapshotBytes));
        _targetPath = EventArchivePathSafety.NormalizePath(targetPath);
        _maximumSnapshotBytes = maximumSnapshotBytes;
        IdentityHmacSha256 = EventArchiveRestoreCrypto.ComputeTargetIdentity(
            evidenceKey,
            $"file\0{_targetPath}");
        IntentMarkerSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(IntentMarker)));
    }

    public EventArchiveRestoreTargetProvider Provider => EventArchiveRestoreTargetProvider.File;
    public string IdentityHmacSha256 { get; }
    public string IntentMarkerSha256 { get; }
    public bool Transactional => false;
    public bool AtomicPublish => true;

    public Task InitializeAsync(EventArchiveManifest manifest, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(manifest.Provider, "File", StringComparison.Ordinal))
        {
            throw new EventArchiveIntegrityException(
                "A File restore target accepts only File-provider archives so eligibility semantics remain authoritative.");
        }
        if (_stagingPath is not null)
            throw new InvalidOperationException("The File restore target is already initialized.");
        if (File.Exists(_targetPath) || Directory.Exists(_targetPath))
        {
            throw new EventArchiveIntegrityException(
                "The File restore target already exists; restore never overwrites or merges a target.");
        }

        _expectedJobs = manifest.Content.Jobs;
        _stagingPath = EventArchivePathSafety.CreateStagingDirectory(_targetPath);
        return Task.CompletedTask;
    }

    public async Task WriteAsync(EventArchiveEnvelope envelope, CancellationToken cancellationToken)
    {
        var staging = _stagingPath
            ?? throw new InvalidOperationException("The File restore target is not initialized.");
        if (_committed)
            throw new InvalidOperationException("The File restore target is already committed.");
        var jobId = envelope.Snapshot.Job.JobId;
        if (!_writtenJobIds.Add(jobId))
            throw new EventArchiveIntegrityException("The restore stream contains a duplicate Job identifier.");

        var path = Path.Combine(staging, $"{jobId:N}.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            envelope.Snapshot,
            EventArchiveJson.CreatePersistenceOptions(indented: true));
        try
        {
            if (bytes.Length <= 0 || bytes.Length > _maximumSnapshotBytes)
                throw new EventArchiveIntegrityException("A restored File Job snapshot exceeds the configured byte limit.");
            await EventArchivePathSafety.WriteNewFileAsync(path, bytes, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public Task<EventArchiveRestoreTargetReadback> ReadBackAsync(
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        var staging = _stagingPath
            ?? throw new InvalidOperationException("The File restore target is not initialized.");
        if (_writtenJobIds.Count != _expectedJobs)
            throw new EventArchiveIntegrityException("The File restore target Job count is incomplete.");
        return ReadDirectoryAsync(
            staging,
            _maximumSnapshotBytes,
            _expectedJobs,
            evidenceKey,
            cancellationToken);
    }

    public static Task<EventArchiveRestoreTargetReadback> ReadCommittedAsync(
        string targetPath,
        int maximumSnapshotBytes,
        int expectedJobs,
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        if (maximumSnapshotBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumSnapshotBytes));
        if (expectedJobs < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedJobs));
        var target = EventArchivePathSafety.NormalizePath(targetPath);
        if (!Directory.Exists(target) || File.Exists(target))
            throw new EventArchiveIntegrityException("The committed File restore target directory does not exist.");
        return ReadDirectoryAsync(
            target,
            maximumSnapshotBytes,
            expectedJobs,
            evidenceKey,
            cancellationToken);
    }

    private static async Task<EventArchiveRestoreTargetReadback> ReadDirectoryAsync(
        string directory,
        int maximumSnapshotBytes,
        int expectedJobs,
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        EventArchivePathSafety.EnsureNoReparsePoints(directory, includeLeaf: true);
        var entries = Directory.GetFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly);
        if (entries.Length != expectedJobs)
            throw new EventArchiveIntegrityException("The File restore target contains an unexpected entry count.");

        var semanticEntries = new List<EventArchiveRestoreSemanticEntry>(entries.Length);
        long events = 0;
        var seen = new HashSet<Guid>();
        foreach (var path in entries.OrderBy(item => item, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EventArchivePathSafety.EnsureNoReparsePoints(path, includeLeaf: true);
            if (!File.Exists(path) || !string.Equals(Path.GetExtension(path), ".json", StringComparison.Ordinal))
                throw new EventArchiveIntegrityException("The File restore target contains an unexpected entry.");
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var fileJobId))
                throw new EventArchiveIntegrityException("A restored File Job filename is invalid.");

            var bytes = await EventArchivePathSafety.ReadBoundedFileAsync(
                path,
                maximumSnapshotBytes,
                "A restored File Job snapshot",
                cancellationToken);
            try
            {
                AgentJobSnapshot snapshot;
                try
                {
                    snapshot = JsonSerializer.Deserialize<AgentJobSnapshot>(
                        bytes,
                        EventArchiveJson.CreatePersistenceOptions())
                        ?? throw new EventArchiveIntegrityException("A restored File Job snapshot is empty.");
                }
                catch (JsonException exception)
                {
                    throw new EventArchiveIntegrityException(
                        "A restored File Job snapshot contains invalid JSON.",
                        exception);
                }

                if (snapshot.Job is null || snapshot.Events is null ||
                    snapshot.Job.JobId != fileJobId || !seen.Add(fileJobId) ||
                    snapshot.Job.CompletedAt is not { } eligibilityTimestamp)
                {
                    throw new EventArchiveIntegrityException("A restored File Job snapshot identity is invalid.");
                }
                var envelope = new EventArchiveEnvelope(
                    EventArchiveCreator.RecordSchemaVersion,
                    eligibilityTimestamp,
                    snapshot);
                semanticEntries.Add(EventArchiveRestoreCrypto.CreateSemanticEntry(evidenceKey, envelope));
                events += snapshot.Events.LongCount();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        return new EventArchiveRestoreTargetReadback(
            semanticEntries,
            semanticEntries.Count,
            events);
    }

    public Task CommitAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var staging = _stagingPath
            ?? throw new InvalidOperationException("The File restore target is not initialized.");
        if (_committed)
            throw new InvalidOperationException("The File restore target is already committed.");
        EventArchivePathSafety.Publish(staging, _targetPath);
        _committed = true;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (!_committed && _stagingPath is not null)
            EventArchivePathSafety.DeleteOwnedStaging(_stagingPath, _targetPath);
        return ValueTask.CompletedTask;
    }
}
