using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.Domain.Models;
using CodingAgent.EventArchive;

namespace CodingAgent.EventArchiveRestore;

internal sealed class EventArchiveRestoreArchiveReader(
    EventArchiveRestoreOptions options,
    byte[] masterKey,
    byte[] evidenceKey,
    EventArchiveVerificationResult preflight)
{
    private const int MaximumManifestBytes = 8 * 1024 * 1024;
    private readonly string _archivePath = EventArchivePathSafety.NormalizePath(options.ArchivePath);

    public async Task<EventArchiveRestoreArchivePassResult> ReadAsync(
        Func<EventArchiveEnvelope, CancellationToken, Task>? consumer,
        CancellationToken cancellationToken)
    {
        var (manifest, manifestSha256) = await LoadPinnedManifestAsync(cancellationToken);
        EnsureExpectedArchiveTree(manifest);

        var semanticEntries = new List<EventArchiveRestoreSemanticEntry>(manifest.Segments.Count);
        var sourceEntries = new List<EventArchiveSourceSnapshotEntry>(manifest.Segments.Count);
        var contentTreeEntries = new List<EventArchiveContentTreeEntry>(manifest.Segments.Count + 1)
        {
            new(EventArchiveCreator.ManifestFileName, manifestSha256)
        };
        var seenJobIds = new HashSet<Guid>();
        long events = 0;
        long plaintextBytes = 0;
        long compressedBytes = 0;
        long ciphertextBytes = 0;
        var succeededJobs = 0;
        var failedJobs = 0;
        var cancelledJobs = 0;

        foreach (var segment in manifest.Segments.OrderBy(item => item.Index))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateSegmentMetadata(manifest, segment);
            if (!EventArchivePathSafety.IsSafeSegmentPath(_archivePath, segment.FileName, out var segmentPath))
                throw new EventArchiveIntegrityException("An archive segment path is unsafe.");
            if (!File.Exists(segmentPath))
                throw new EventArchiveIntegrityException("An archive segment is missing.");

            var ciphertext = await EventArchivePathSafety.ReadBoundedFileAsync(
                segmentPath,
                options.MaxSnapshotBytes,
                "An archive segment",
                cancellationToken);
            try
            {
                var ciphertextSha256 = Convert.ToHexString(SHA256.HashData(ciphertext));
                if (ciphertext.LongLength != segment.CiphertextBytes ||
                    !EventArchiveCrypto.FixedTimeEqualsHex(segment.CiphertextSha256, ciphertextSha256))
                {
                    throw new EventArchiveIntegrityException("An archive segment ciphertext changed between restore passes.");
                }
                contentTreeEntries.Add(new EventArchiveContentTreeEntry(segment.FileName, ciphertextSha256));

                var compressed = EventArchiveCrypto.Decrypt(masterKey, manifest.ArchiveId, segment, ciphertext);
                try
                {
                    if (compressed.LongLength != segment.CompressedBytes ||
                        !EventArchiveCrypto.FixedTimeEqualsHex(
                            segment.CompressedHmacSha256,
                            EventArchiveCrypto.ComputeSegmentCompressedHmac(
                                masterKey,
                                manifest.ArchiveId,
                                segment.Index,
                                compressed)))
                    {
                        throw new EventArchiveIntegrityException("An archive segment compressed payload failed integrity validation.");
                    }

                    var plaintext = EventArchiveCrypto.DecompressBounded(compressed, options.MaxSnapshotBytes);
                    try
                    {
                        if (plaintext.LongLength != segment.PlaintextBytes ||
                            !EventArchiveCrypto.FixedTimeEqualsHex(
                                segment.PlaintextHmacSha256,
                                EventArchiveCrypto.ComputeSegmentPlaintextHmac(
                                    masterKey,
                                    manifest.ArchiveId,
                                    segment.Index,
                                    plaintext)))
                        {
                            throw new EventArchiveIntegrityException("An archive segment plaintext failed integrity validation.");
                        }

                        EventArchiveEnvelope envelope;
                        try
                        {
                            envelope = JsonSerializer.Deserialize<EventArchiveEnvelope>(
                                plaintext,
                                EventArchiveJson.CreatePersistenceOptions())
                                ?? throw new EventArchiveIntegrityException("An archive record is empty.");
                        }
                        catch (JsonException exception)
                        {
                            throw new EventArchiveIntegrityException("An archive record contains invalid JSON.", exception);
                        }

                        ValidateEnvelope(manifest, segment, envelope, seenJobIds);
                        var plaintextSha256 = Convert.ToHexString(SHA256.HashData(plaintext));
                        sourceEntries.Add(new EventArchiveSourceSnapshotEntry(
                            envelope.Snapshot.Job.JobId,
                            envelope.EligibilityTimestampUtc,
                            plaintextSha256));
                        semanticEntries.Add(EventArchiveRestoreCrypto.CreateSemanticEntry(evidenceKey, envelope));
                        events += envelope.Snapshot.Events.LongCount();
                        plaintextBytes += plaintext.LongLength;
                        compressedBytes += compressed.LongLength;
                        ciphertextBytes += ciphertext.LongLength;
                        switch (envelope.Snapshot.Job.Status)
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
                        if (consumer is not null)
                            await consumer(envelope, cancellationToken);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(plaintext);
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(compressed);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(ciphertext);
            }
        }

        EnsureExpectedArchiveTree(manifest);
        var contentTree = EventArchiveContentTree.Compute(contentTreeEntries);
        if (!EventArchiveCrypto.FixedTimeEqualsHex(preflight.ArchiveContentTreeSha256, contentTree) ||
            preflight.ArchiveContentTreeEntries != contentTreeEntries.Count)
        {
            throw new EventArchiveIntegrityException("The encrypted archive content tree changed between restore passes.");
        }
        if (!EventArchiveCrypto.FixedTimeEqualsHex(
                manifest.Content.SourceSnapshotHmacSha256,
                EventArchiveCrypto.ComputeSourceSnapshotHmac(masterKey, sourceEntries)))
        {
            throw new EventArchiveIntegrityException("The archive source snapshot fingerprint is inconsistent.");
        }
        if (semanticEntries.Count != manifest.Content.Jobs ||
            events != manifest.Content.Events ||
            succeededJobs != manifest.Content.SucceededJobs ||
            failedJobs != manifest.Content.FailedJobs ||
            cancelledJobs != manifest.Content.CancelledJobs ||
            plaintextBytes != manifest.Content.PlaintextBytes ||
            compressedBytes != manifest.Content.CompressedBytes ||
            ciphertextBytes != manifest.Content.CiphertextBytes)
        {
            throw new EventArchiveIntegrityException("The restore pass aggregate does not match the authenticated manifest.");
        }

        return new EventArchiveRestoreArchivePassResult(
            manifest,
            manifestSha256,
            contentTree,
            contentTreeEntries.Count,
            semanticEntries,
            semanticEntries.Count,
            events);
    }

    private async Task<(EventArchiveManifest Manifest, string Sha256)> LoadPinnedManifestAsync(
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_archivePath))
            throw new EventArchiveReadWriteException("The archive directory does not exist.");
        EventArchivePathSafety.EnsureNoReparsePoints(_archivePath, includeLeaf: true);
        var manifestPath = Path.Combine(_archivePath, EventArchiveCreator.ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new EventArchiveIntegrityException("The archive manifest is missing.");
        var bytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            manifestPath,
            MaximumManifestBytes,
            "The archive manifest",
            cancellationToken);
        try
        {
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
            if (!EventArchiveCrypto.FixedTimeEqualsHex(preflight.ManifestSha256, sha256))
                throw new EventArchiveIntegrityException("The archive manifest changed after preflight verification.");
            EventArchiveManifest manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<EventArchiveManifest>(
                    bytes,
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException("The archive manifest is empty.");
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException("The archive manifest contains invalid JSON.", exception);
            }
            if (manifest.ArchiveId != preflight.Report.ArchiveId ||
                !string.Equals(manifest.SchemaVersion, preflight.ManifestSchemaVersion, StringComparison.Ordinal) ||
                !string.Equals(manifest.Encryption.KeyId, preflight.ArchiveKeyId, StringComparison.Ordinal))
            {
                throw new EventArchiveIntegrityException("The archive manifest identity changed after preflight verification.");
            }
            return (manifest, sha256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void EnsureExpectedArchiveTree(EventArchiveManifest manifest)
    {
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            EventArchiveCreator.ManifestFileName,
            "segments"
        };
        foreach (var segment in manifest.Segments)
            expected.Add(segment.FileName.Replace('/', Path.DirectorySeparatorChar));

        var pending = new Stack<string>();
        pending.Push(_archivePath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in Directory.GetFileSystemEntries(directory))
            {
                EventArchivePathSafety.EnsureNoReparsePoints(entry, includeLeaf: true);
                var relative = Path.GetRelativePath(_archivePath, entry);
                if (!expected.Contains(relative))
                    throw new EventArchiveIntegrityException("The archive contains an unexpected file or directory.");
                if (Directory.Exists(entry)) pending.Push(entry);
            }
        }
    }

    private void ValidateSegmentMetadata(EventArchiveManifest manifest, EventArchiveSegment segment)
    {
        var expectedName = $"segments/{segment.Index:D8}.cae";
        if (segment.Index <= 0 || segment.Index > manifest.Segments.Count ||
            !string.Equals(segment.FileName, expectedName, StringComparison.Ordinal) ||
            segment.EventCount < 0 || segment.EventCount > options.MaxEventsPerJob ||
            segment.LastEventSequence != segment.EventCount ||
            segment.PlaintextBytes <= 0 || segment.PlaintextBytes > options.MaxSnapshotBytes ||
            segment.CompressedBytes <= 0 || segment.CompressedBytes > options.MaxSnapshotBytes ||
            segment.CiphertextBytes != segment.CompressedBytes ||
            segment.CiphertextBytes > options.MaxSnapshotBytes)
        {
            throw new EventArchiveIntegrityException("The archive contains invalid segment metadata.");
        }
    }

    private static void ValidateEnvelope(
        EventArchiveManifest manifest,
        EventArchiveSegment segment,
        EventArchiveEnvelope envelope,
        HashSet<Guid> seenJobIds)
    {
        if (!string.Equals(envelope.SchemaVersion, EventArchiveCreator.RecordSchemaVersion, StringComparison.Ordinal) ||
            envelope.Snapshot?.Job is null || envelope.Snapshot.Events is null)
        {
            throw new EventArchiveIntegrityException("An archive record is malformed.");
        }
        var job = envelope.Snapshot.Job;
        var events = envelope.Snapshot.Events;
        if (job.JobId == Guid.Empty || !seenJobIds.Add(job.JobId))
            throw new EventArchiveIntegrityException("An archive contains an empty or duplicate Job identifier.");
        if (!EventArchiveSourceValidation.IsTerminal(job.Status) ||
            envelope.EligibilityTimestampUtc >= manifest.Window.CutoffUtc ||
            manifest.Window.FromUtc is { } fromUtc && envelope.EligibilityTimestampUtc < fromUtc ||
            string.Equals(manifest.Provider, "File", StringComparison.Ordinal) &&
            job.CompletedAt != envelope.EligibilityTimestampUtc)
        {
            throw new EventArchiveIntegrityException("An archive Job is outside the authenticated eligibility contract.");
        }
        if (events.LongCount() != segment.EventCount || job.LastEventSequence != segment.LastEventSequence)
            throw new EventArchiveIntegrityException("An archive Job/Event aggregate is inconsistent.");
        long expectedSequence = 1;
        DateTimeOffset? previousTimestamp = null;
        foreach (var jobEvent in events)
        {
            if (jobEvent.Sequence != expectedSequence || jobEvent.JobId != job.JobId)
                throw new EventArchiveIntegrityException("An archive Job contains an invalid Event identity or sequence.");
            if (previousTimestamp.HasValue && jobEvent.Progress.Timestamp < previousTimestamp.Value)
                throw new EventArchiveIntegrityException("An archive Job Event timeline regressed.");
            previousTimestamp = jobEvent.Progress.Timestamp;
            expectedSequence++;
        }
        if ((events.Count == 0 ? 0 : events[^1].Sequence) != job.LastEventSequence)
            throw new EventArchiveIntegrityException("An archive Job LastEventSequence is inconsistent.");
        if (envelope.Snapshot.Idempotency is { } idempotency &&
            (!IsLowerSha256(idempotency.KeyHash) || !IsLowerSha256(idempotency.RequestHash)))
        {
            throw new EventArchiveIntegrityException("An archive Job contains malformed idempotency metadata.");
        }
    }

    private static bool IsLowerSha256(string value) =>
        value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
