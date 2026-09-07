using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.Domain.Models;

namespace CodingAgent.EventArchive;

internal static class EventArchiveVerifier
{
    private const int MaximumManifestBytes = 8 * 1024 * 1024;

    public static async Task<EventArchiveVerificationReport> VerifyAsync(
        EventArchiveOptions options,
        byte[] masterKey,
        CancellationToken cancellationToken) =>
        (await VerifyDetailedAsync(options, masterKey, cancellationToken)).Report;

    public static async Task<EventArchiveVerificationResult> VerifyDetailedAsync(
        EventArchiveOptions options,
        byte[] masterKey,
        CancellationToken cancellationToken)
    {
        var archivePath = EventArchivePathSafety.NormalizePath(options.ArchivePath);
        if (!Directory.Exists(archivePath))
            throw new EventArchiveReadWriteException("The archive directory does not exist.");
        EventArchivePathSafety.EnsureNoReparsePoints(archivePath, includeLeaf: true);
        var manifestPath = Path.Combine(archivePath, EventArchiveCreator.ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new EventArchiveIntegrityException("The archive manifest is missing.");
        var manifestBytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            manifestPath,
            MaximumManifestBytes,
            "The archive manifest",
            cancellationToken);
        EventArchiveManifest manifest;
        string manifestSha256;
        try
        {
            try
            {
                manifestSha256 = Convert.ToHexString(SHA256.HashData(manifestBytes));
                manifest = JsonSerializer.Deserialize<EventArchiveManifest>(
                    manifestBytes,
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException("The archive manifest is empty.");
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException("The archive manifest contains invalid JSON.", exception);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(manifestBytes);
        }

        ValidateAuthenticatedManifest(manifest, options, masterKey);
        var counters = new EventArchiveValidationCounters();
        CountUnexpectedEntries(archivePath, manifest, counters);
        var contentTreeEntries = new List<EventArchiveContentTreeEntry>(manifest.Segments.Count + 1)
        {
            new(EventArchiveCreator.ManifestFileName, manifestSha256)
        };

        var seenJobIds = new HashSet<Guid>();
        var sourceEntries = new List<EventArchiveSourceSnapshotEntry>(manifest.Segments.Count);
        long jobs = 0;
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
            if (!ValidateSegmentMetadata(manifest, segment, options, counters)) continue;
            if (!EventArchivePathSafety.IsSafeSegmentPath(archivePath, segment.FileName, out var segmentPath))
            {
                counters.SegmentMetadataMismatches++;
                continue;
            }
            if (!File.Exists(segmentPath))
            {
                counters.MissingSegments++;
                continue;
            }
            try
            {
                EventArchivePathSafety.EnsureNoReparsePoints(segmentPath, includeLeaf: true);
                byte[] ciphertext;
                try
                {
                    ciphertext = await EventArchivePathSafety.ReadBoundedFileAsync(
                        segmentPath,
                        options.MaxSnapshotBytes,
                        "An archive segment",
                        cancellationToken);
                }
                catch (EventArchiveIntegrityException)
                {
                    counters.SegmentMetadataMismatches++;
                    continue;
                }

                try
                {
                    var ciphertextSha256 = Convert.ToHexString(SHA256.HashData(ciphertext));
                    contentTreeEntries.Add(new EventArchiveContentTreeEntry(segment.FileName, ciphertextSha256));
                    if (ciphertext.LongLength != segment.CiphertextBytes)
                    {
                        counters.SegmentMetadataMismatches++;
                        continue;
                    }
                    if (!EventArchiveCrypto.FixedTimeEqualsHex(
                            segment.CiphertextSha256,
                            ciphertextSha256))
                    {
                        counters.CiphertextHashMismatches++;
                        continue;
                    }

                    byte[] compressed;
                    try
                    {
                        compressed = EventArchiveCrypto.Decrypt(
                            masterKey,
                            manifest.ArchiveId,
                            segment,
                            ciphertext);
                    }
                    catch (EventArchiveAuthenticationException)
                    {
                        counters.AuthenticationFailures++;
                        continue;
                    }
                    catch (EventArchiveIntegrityException)
                    {
                        counters.SegmentMetadataMismatches++;
                        continue;
                    }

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
                            counters.PlaintextIntegrityFailures++;
                            continue;
                        }
                        byte[] plaintext;
                        try
                        {
                            plaintext = EventArchiveCrypto.DecompressBounded(compressed, options.MaxSnapshotBytes);
                        }
                        catch (Exception exception) when (exception is InvalidDataException or
                            EventArchiveIntegrityException)
                        {
                            _ = exception;
                            counters.PlaintextIntegrityFailures++;
                            continue;
                        }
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
                                counters.PlaintextIntegrityFailures++;
                                continue;
                            }
                            EventArchiveEnvelope envelope;
                            try
                            {
                                envelope = JsonSerializer.Deserialize<EventArchiveEnvelope>(
                                    plaintext,
                                    EventArchiveJson.CreatePersistenceOptions())
                                    ?? throw new JsonException("Archive record deserialized to null.");
                            }
                            catch (JsonException)
                            {
                                counters.MalformedRecords++;
                                continue;
                            }
                            if (!ValidateEnvelope(manifest, segment, envelope, seenJobIds, counters)) continue;

                            jobs++;
                            events += envelope.Snapshot.Events.LongCount();
                            plaintextBytes += plaintext.LongLength;
                            compressedBytes += compressed.LongLength;
                            ciphertextBytes += segment.CiphertextBytes;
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
                            sourceEntries.Add(new EventArchiveSourceSnapshotEntry(
                                envelope.Snapshot.Job.JobId,
                                envelope.EligibilityTimestampUtc,
                                Convert.ToHexString(SHA256.HashData(plaintext))));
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
            catch (EventArchiveReadWriteException)
            {
                counters.MissingSegments++;
            }
        }
        counters.AggregateMismatch = jobs != manifest.Content.Jobs ||
                                     events != manifest.Content.Events ||
                                     succeededJobs != manifest.Content.SucceededJobs ||
                                     failedJobs != manifest.Content.FailedJobs ||
                                     cancelledJobs != manifest.Content.CancelledJobs ||
                                     plaintextBytes != manifest.Content.PlaintextBytes ||
                                     compressedBytes != manifest.Content.CompressedBytes ||
                                     ciphertextBytes != manifest.Content.CiphertextBytes;
        counters.SourceSnapshotFingerprintMismatch =
            !EventArchiveCrypto.FixedTimeEqualsHex(
                manifest.Content.SourceSnapshotHmacSha256,
                EventArchiveCrypto.ComputeSourceSnapshotHmac(masterKey, sourceEntries));
        var isClean = counters.ManifestErrors == 0 &&
                      counters.MissingSegments == 0 &&
                      counters.UnexpectedEntries == 0 &&
                      counters.SegmentMetadataMismatches == 0 &&
                      counters.CiphertextHashMismatches == 0 &&
                      counters.AuthenticationFailures == 0 &&
                      counters.PlaintextIntegrityFailures == 0 &&
                      counters.MalformedRecords == 0 &&
                      counters.DuplicateJobIds == 0 &&
                      counters.MissingSequences == 0 &&
                      counters.DuplicateOrOutOfOrderEvents == 0 &&
                      counters.EventJobIdMismatches == 0 &&
                      counters.TimestampRegressions == 0 &&
                      counters.EventCountMismatches == 0 &&
                      counters.LastSequenceMismatches == 0 &&
                      counters.IneligibleJobs == 0 &&
                      !counters.AggregateMismatch &&
                      !counters.SourceSnapshotFingerprintMismatch;

        var report = new EventArchiveVerificationReport(
            EventArchiveCreator.VerificationSchemaVersion,
            manifest.ArchiveId,
            ReadOnly: true,
            RestoreMutationEnabled: false,
            checked((int)Math.Min(jobs, int.MaxValue)),
            events,
            plaintextBytes,
            compressedBytes,
            ciphertextBytes,
            new EventArchiveVerificationIntegrity(
                counters.ManifestErrors,
                counters.MissingSegments,
                counters.UnexpectedEntries,
                counters.SegmentMetadataMismatches,
                counters.CiphertextHashMismatches,
                counters.AuthenticationFailures,
                counters.PlaintextIntegrityFailures,
                counters.MalformedRecords,
                counters.DuplicateJobIds,
                counters.MissingSequences,
                counters.DuplicateOrOutOfOrderEvents,
                counters.EventJobIdMismatches,
                counters.TimestampRegressions,
                counters.EventCountMismatches,
                counters.LastSequenceMismatches,
                counters.IneligibleJobs,
                counters.AggregateMismatch,
                counters.SourceSnapshotFingerprintMismatch,
                isClean));
        var hasCompleteContentTree = contentTreeEntries.Count == manifest.Segments.Count + 1;
        return new EventArchiveVerificationResult(
            report,
            DateTimeOffset.UtcNow,
            manifest.SchemaVersion,
            manifestSha256,
            hasCompleteContentTree ? EventArchiveContentTree.Compute(contentTreeEntries) : string.Empty,
            hasCompleteContentTree ? contentTreeEntries.Count : 0,
            manifest.Encryption.KeyId);
    }

    private static void ValidateAuthenticatedManifest(
        EventArchiveManifest manifest,
        EventArchiveOptions options,
        byte[] masterKey)
    {
        if (manifest.Window is null || manifest.PlanEvidence is null || manifest.Encryption is null ||
            manifest.Content is null || manifest.Segments is null || manifest.Limitations is null)
        {
            throw new EventArchiveIntegrityException("The archive manifest is missing required sections.");
        }
        if (!string.Equals(manifest.SchemaVersion, EventArchiveCreator.ManifestSchemaVersion, StringComparison.Ordinal) ||
            manifest.ArchiveId == Guid.Empty ||
            manifest.SourceMutationEnabled ||
            manifest.RestoreMutationEnabled ||
            !manifest.PlanEvidence.IntegrityClean)
        {
            throw new EventArchiveIntegrityException("The archive manifest has an invalid schema or mutation policy.");
        }
        var providerIsValid =
            string.Equals(manifest.Provider, "File", StringComparison.Ordinal) &&
            string.Equals(manifest.EligibilityTimestampSource, "AgentRunJob.CompletedAt", StringComparison.Ordinal) ||
            string.Equals(manifest.Provider, "SqlServer", StringComparison.Ordinal) &&
            string.Equals(manifest.EligibilityTimestampSource, "agent.AgentJobs.UpdatedAt", StringComparison.Ordinal);
        if (!providerIsValid)
            throw new EventArchiveIntegrityException("The archive manifest contains an unsupported provider or eligibility clock.");
        if (!string.Equals(manifest.Encryption.Algorithm, EventArchiveCrypto.EncryptionAlgorithm, StringComparison.Ordinal) ||
            !string.Equals(manifest.Encryption.KeyDerivation, EventArchiveCrypto.KeyDerivation, StringComparison.Ordinal) ||
            !string.Equals(manifest.Encryption.Compression, EventArchiveCrypto.Compression, StringComparison.Ordinal) ||
            !IsUpperHex(manifest.Encryption.KeyId, 16))
        {
            throw new EventArchiveIntegrityException("The archive manifest requests an unsupported cryptographic format.");
        }
        if (!EventArchiveCrypto.FixedTimeEqualsHex(
                manifest.Encryption.KeyId,
                EventArchiveCrypto.ComputeKeyId(masterKey)))
        {
            throw new EventArchiveIntegrityException("The archive key does not match the manifest key identifier.");
        }

        var now = DateTimeOffset.UtcNow;
        if (manifest.CreatedAtUtc == default ||
            manifest.CreatedAtUtc > now.AddMinutes(5) ||
            (!string.Equals(
                 manifest.PlanEvidence.SchemaVersion,
                 EventArchiveCreator.RetentionPlanSchemaVersionV1,
                 StringComparison.Ordinal) &&
             !string.Equals(
                 manifest.PlanEvidence.SchemaVersion,
                 EventArchiveCreator.RetentionPlanSchemaVersionV2,
                 StringComparison.Ordinal)) ||
            !IsUpperHex(manifest.PlanEvidence.ArtifactSha256, 32) ||
            manifest.PlanEvidence.CutoffUtc != manifest.Window.CutoffUtc ||
            manifest.PlanEvidence.GeneratedAtUtc < manifest.PlanEvidence.CutoffUtc ||
            manifest.PlanEvidence.GeneratedAtUtc > manifest.CreatedAtUtc)
        {
            throw new EventArchiveIntegrityException("The archive manifest contains invalid reviewed-plan evidence.");
        }
        if (manifest.Segments.Count <= 0 ||
            manifest.Segments.Count > options.MaxJobs ||
            manifest.Content.Jobs != manifest.Segments.Count ||
            manifest.Window.MaxJobs < manifest.Segments.Count ||
            manifest.Window.MaxJobs > options.MaxJobs ||
            manifest.Window.PageSize <= 0 ||
            manifest.Window.PageSize > options.PageSize ||
            manifest.Window.MaxEventsPerJob <= 0 ||
            manifest.Window.MaxEventsPerJob > options.MaxEventsPerJob ||
            manifest.Window.MaxSnapshotBytes <= 0 ||
            manifest.Window.MaxSnapshotBytes > options.MaxSnapshotBytes ||
            manifest.Window.FromUtc is { } fromUtc && fromUtc >= manifest.Window.CutoffUtc)
        {
            throw new EventArchiveIntegrityException("The archive manifest exceeds verifier limits or has invalid batch bounds.");
        }
        if (manifest.Content.Jobs <= 0 ||
            manifest.Content.Events < 0 ||
            manifest.Content.SucceededJobs < 0 ||
            manifest.Content.FailedJobs < 0 ||
            manifest.Content.CancelledJobs < 0 ||
            (long)manifest.Content.SucceededJobs + manifest.Content.FailedJobs + manifest.Content.CancelledJobs !=
            manifest.Content.Jobs ||
            manifest.Content.PlaintextBytes <= 0 ||
            manifest.Content.CompressedBytes <= 0 ||
            manifest.Content.CiphertextBytes <= 0 ||
            manifest.Content.CiphertextBytes != manifest.Content.CompressedBytes ||
            !IsUpperHex(manifest.Content.SourceSnapshotHmacSha256, 32) ||
            !IsUpperHex(manifest.ManifestAuthenticationHmacSha256, 32))
        {
            throw new EventArchiveIntegrityException("The archive manifest contains invalid aggregate content metadata.");
        }
        if (manifest.Limitations.Count is <= 0 or > 100 ||
            manifest.Limitations.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 2048))
        {
            throw new EventArchiveIntegrityException("The archive manifest contains invalid limitation metadata.");
        }

        var orderedSegments = manifest.Segments.OrderBy(item => item.Index).ToArray();
        var fileNames = new HashSet<string>(StringComparer.Ordinal);
        long expectedEvents = 0;
        long expectedPlaintextBytes = 0;
        long expectedCompressedBytes = 0;
        long expectedCiphertextBytes = 0;
        for (var position = 0; position < orderedSegments.Length; position++)
        {
            var segment = orderedSegments[position];
            var expectedIndex = checked(position + 1);
            var expectedName = $"segments/{expectedIndex:D8}.cae";
            if (segment.Index != expectedIndex ||
                !string.Equals(segment.FileName, expectedName, StringComparison.Ordinal) ||
                !fileNames.Add(segment.FileName) ||
                segment.EventCount < 0 ||
                segment.EventCount > manifest.Window.MaxEventsPerJob ||
                segment.LastEventSequence != segment.EventCount ||
                segment.PlaintextBytes <= 0 ||
                segment.PlaintextBytes > manifest.Window.MaxSnapshotBytes ||
                segment.CompressedBytes <= 0 ||
                segment.CompressedBytes > manifest.Window.MaxSnapshotBytes ||
                segment.CiphertextBytes != segment.CompressedBytes ||
                !IsUpperHex(segment.PlaintextHmacSha256, 32) ||
                !IsUpperHex(segment.CompressedHmacSha256, 32) ||
                !IsUpperHex(segment.CiphertextSha256, 32) ||
                !IsBase64WithDecodedLength(segment.NonceBase64, EventArchiveCrypto.NonceBytes) ||
                !IsBase64WithDecodedLength(segment.TagBase64, EventArchiveCrypto.TagBytes))
            {
                throw new EventArchiveIntegrityException("The archive manifest contains invalid or non-contiguous segment metadata.");
            }
            expectedEvents += segment.EventCount;
            expectedPlaintextBytes += segment.PlaintextBytes;
            expectedCompressedBytes += segment.CompressedBytes;
            expectedCiphertextBytes += segment.CiphertextBytes;
        }
        if (expectedEvents != manifest.Content.Events ||
            expectedPlaintextBytes != manifest.Content.PlaintextBytes ||
            expectedCompressedBytes != manifest.Content.CompressedBytes ||
            expectedCiphertextBytes != manifest.Content.CiphertextBytes)
        {
            throw new EventArchiveIntegrityException("The archive manifest segment totals do not match its aggregate content metadata.");
        }

        var expectedAuthentication = EventArchiveCrypto.ComputeManifestAuthentication(
            masterKey,
            EventArchiveCreator.ToUnsignedManifest(manifest));
        if (!EventArchiveCrypto.FixedTimeEqualsHex(
                manifest.ManifestAuthenticationHmacSha256,
                expectedAuthentication))
        {
            throw new EventArchiveAuthenticationException(
                "Archive manifest authentication failed.",
                new CryptographicException("HMAC mismatch."));
        }
    }
    private static bool ValidateSegmentMetadata(
        EventArchiveManifest manifest,
        EventArchiveSegment segment,
        EventArchiveOptions options,
        EventArchiveValidationCounters counters)
    {
        var expectedName = $"segments/{segment.Index:D8}.cae";
        var valid = segment.Index > 0 &&
                    segment.Index <= manifest.Segments.Count &&
                    string.Equals(segment.FileName, expectedName, StringComparison.Ordinal) &&
                    segment.EventCount >= 0 &&
                    segment.EventCount <= options.MaxEventsPerJob &&
                    segment.LastEventSequence == segment.EventCount &&
                    segment.PlaintextBytes > 0 &&
                    segment.PlaintextBytes <= options.MaxSnapshotBytes &&
                    segment.CompressedBytes > 0 &&
                    segment.CompressedBytes <= options.MaxSnapshotBytes &&
                    segment.CiphertextBytes == segment.CompressedBytes &&
                    segment.CiphertextBytes <= options.MaxSnapshotBytes;
        if (!valid) counters.SegmentMetadataMismatches++;
        return valid;
    }

    private static void CountUnexpectedEntries(
        string archivePath,
        EventArchiveManifest manifest,
        EventArchiveValidationCounters counters)
    {
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            EventArchiveCreator.ManifestFileName,
            "segments"
        };
        foreach (var segment in manifest.Segments)
            expected.Add(segment.FileName.Replace('/', Path.DirectorySeparatorChar));

        var pending = new Stack<string>();
        pending.Push(archivePath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _ = exception;
                counters.UnexpectedEntries++;
                continue;
            }

            foreach (var entry in entries)
            {
                var relative = Path.GetRelativePath(archivePath, entry);
                if (!expected.Contains(relative)) counters.UnexpectedEntries++;
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _ = exception;
                    counters.UnexpectedEntries++;
                    continue;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    counters.UnexpectedEntries++;
                    continue;
                }
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry);
            }
        }
    }
    private static bool ValidateEnvelope(
        EventArchiveManifest manifest,
        EventArchiveSegment segment,
        EventArchiveEnvelope envelope,
        HashSet<Guid> seenJobIds,
        EventArchiveValidationCounters counters)
    {
        if (!string.Equals(envelope.SchemaVersion, EventArchiveCreator.RecordSchemaVersion, StringComparison.Ordinal) ||
            envelope.Snapshot?.Job is null || envelope.Snapshot.Events is null)
        {
            counters.MalformedRecords++;
            return false;
        }

        var valid = true;
        var job = envelope.Snapshot.Job;
        var events = envelope.Snapshot.Events;
        if (job.JobId == Guid.Empty || !seenJobIds.Add(job.JobId))
        {
            counters.DuplicateJobIds++;
            valid = false;
        }
        if (!EventArchiveSourceValidation.IsTerminal(job.Status) ||
            envelope.EligibilityTimestampUtc >= manifest.Window.CutoffUtc ||
            manifest.Window.FromUtc is { } fromUtc && envelope.EligibilityTimestampUtc < fromUtc ||
            string.Equals(manifest.Provider, "File", StringComparison.Ordinal) &&
            job.CompletedAt != envelope.EligibilityTimestampUtc)
        {
            counters.IneligibleJobs++;
            valid = false;
        }
        if (events.LongCount() != segment.EventCount)
        {
            counters.EventCountMismatches++;
            valid = false;
        }
        if (job.LastEventSequence != segment.LastEventSequence)
        {
            counters.LastSequenceMismatches++;
            valid = false;
        }
        long expectedSequence = 1;
        DateTimeOffset? previousTimestamp = null;
        foreach (var jobEvent in events)
        {
            if (jobEvent.Sequence < expectedSequence)
            {
                counters.DuplicateOrOutOfOrderEvents++;
                valid = false;
            }
            else if (jobEvent.Sequence > expectedSequence)
            {
                counters.MissingSequences += jobEvent.Sequence - expectedSequence;
                valid = false;
            }
            if (jobEvent.JobId != job.JobId)
            {
                counters.EventJobIdMismatches++;
                valid = false;
            }
            if (previousTimestamp.HasValue && jobEvent.Progress.Timestamp < previousTimestamp.Value)
            {
                counters.TimestampRegressions++;
                valid = false;
            }
            previousTimestamp = jobEvent.Progress.Timestamp;
            expectedSequence = jobEvent.Sequence + 1;
        }
        var maximumSequence = events.Count == 0 ? 0 : events.Max(item => item.Sequence);
        if (maximumSequence != segment.LastEventSequence || maximumSequence != job.LastEventSequence)
        {
            counters.LastSequenceMismatches++;
            valid = false;
        }
        if (envelope.Snapshot.Idempotency is { } idempotency &&
            (!IsLowerSha256Hex(idempotency.KeyHash) || !IsLowerSha256Hex(idempotency.RequestHash)))
        {
            counters.MalformedRecords++;
            valid = false;
        }
        return valid;
    }

    private static bool IsUpperHex(string? value, int byteLength) =>
        value is not null && value.Length == checked(byteLength * 2) &&
        value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static bool IsBase64WithDecodedLength(string? value, int expectedLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return false;
        }
        try
        {
            return decoded.Length == expectedLength;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
        }
    }
    private static bool IsLowerSha256Hex(string value) =>
        value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}




