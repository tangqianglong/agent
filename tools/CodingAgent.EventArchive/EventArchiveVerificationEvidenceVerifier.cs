using System.Security.Cryptography;
using System.Text.Json;

namespace CodingAgent.EventArchive;

internal static class EventArchiveVerificationEvidenceVerifier
{
    public const string SchemaVersion = "coding-agent-event-archive-verification-evidence-check/v2";
    private const int MaximumEvidenceBytes = 8 * 1024 * 1024;
    private const int MaximumManifestBytes = 8 * 1024 * 1024;

    public static async Task<EventArchiveVerificationEvidenceCheckReport> VerifyAsync(
        EventArchiveOptions options,
        byte[]? evidenceKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.EvidencePath))
            throw new EventArchiveReadWriteException("A detached verification evidence file is required.");
        var archivePath = EventArchivePathSafety.NormalizePath(options.ArchivePath);
        var evidencePath = EventArchivePathSafety.NormalizePath(options.EvidencePath);
        if (!Directory.Exists(archivePath))
            throw new EventArchiveReadWriteException("The archive directory does not exist.");
        if (!File.Exists(evidencePath))
            throw new EventArchiveReadWriteException("The detached verification evidence file does not exist.");
        EventArchivePathSafety.EnsureDetachedFromArchive(archivePath, evidencePath);
        EventArchivePathSafety.EnsureNoReparsePoints(archivePath, includeLeaf: true);
        EventArchivePathSafety.EnsureNoReparsePoints(evidencePath, includeLeaf: true);

        var evidenceBytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            evidencePath,
            MaximumEvidenceBytes,
            "The detached verification evidence",
            cancellationToken);
        EventArchiveVerificationEvidence evidence;
        try
        {
            try
            {
                evidence = JsonSerializer.Deserialize<EventArchiveVerificationEvidence>(
                    evidenceBytes,
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException("The detached verification evidence is empty.");
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException(
                    "The detached verification evidence contains invalid JSON.",
                    exception);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(evidenceBytes);
        }

        ValidateEvidenceShape(evidence, options);
        var compatibility = await EventArchiveVerificationEvidenceCompatibilityPolicy.EvaluateAsync(
            options,
            evidence,
            cancellationToken);
        var authenticationValid = evidence.Authentication.IsAuthenticated &&
                                  evidenceKey is not null &&
                                  EventArchiveVerificationEvidenceWriter.VerifyAuthentication(evidence, evidenceKey);
        var current = await ReadCurrentArchiveSubjectAsync(
            archivePath,
            options,
            cancellationToken);
        var manifestSha256Matches = EventArchiveCrypto.FixedTimeEqualsHex(
            evidence.Subject.ManifestSha256,
            current.ManifestSha256);
        var contentTreeMatches = EventArchiveCrypto.FixedTimeEqualsHex(
            evidence.Subject.ArchiveContentTreeSha256,
            current.ContentTreeSha256);
        var entryCountMatches = evidence.Subject.ArchiveContentTreeEntries == current.EntryCount;
        var archiveIdMatches = evidence.Subject.ArchiveId == current.Manifest.ArchiveId;
        var archiveKeyIdMatches = string.Equals(
            evidence.Subject.ArchiveKeyId,
            current.Manifest.Encryption.KeyId,
            StringComparison.Ordinal);
        var isClean = authenticationValid &&
                      compatibility.IsSatisfied &&
                      manifestSha256Matches &&
                      contentTreeMatches &&
                      entryCountMatches &&
                      archiveIdMatches &&
                      archiveKeyIdMatches;
        return new EventArchiveVerificationEvidenceCheckReport(
            SchemaVersion,
            evidence.EvidenceId,
            evidence.Subject.ArchiveId,
            ReadOnly: true,
            evidence.Authentication.IsAuthenticated,
            compatibility,
            new EventArchiveVerificationEvidenceCheckIntegrity(
                authenticationValid,
                manifestSha256Matches,
                contentTreeMatches,
                entryCountMatches,
                archiveIdMatches,
                archiveKeyIdMatches,
                isClean));
    }

    private static void ValidateEvidenceShape(
        EventArchiveVerificationEvidence evidence,
        EventArchiveOptions options)
    {
        if (evidence.Subject is null || evidence.Verifier is null || evidence.Verification is null ||
            evidence.Verification.Integrity is null || evidence.Limitations is null ||
            evidence.Authentication is null)
        {
            throw new EventArchiveIntegrityException("The detached verification evidence is missing required sections.");
        }
        if (!string.Equals(
                evidence.SchemaVersion,
                EventArchiveVerificationEvidenceWriter.SchemaVersion,
                StringComparison.Ordinal) ||
            evidence.EvidenceId == Guid.Empty ||
            evidence.VerifiedAtUtc == default ||
            evidence.VerifiedAtUtc > DateTimeOffset.UtcNow.AddMinutes(5) ||
            evidence.Subject.ArchiveId == Guid.Empty ||
            !string.Equals(
                evidence.Subject.ManifestSchemaVersion,
                EventArchiveCreator.ManifestSchemaVersion,
                StringComparison.Ordinal) ||
            !IsUpperHex(evidence.Subject.ManifestSha256, 32) ||
            !IsUpperHex(evidence.Subject.ArchiveContentTreeSha256, 32) ||
            evidence.Subject.ArchiveContentTreeEntries < 2 ||
            evidence.Subject.ArchiveContentTreeEntries > options.MaxJobs + 1 ||
            !IsUpperHex(evidence.Subject.ArchiveKeyId, 16))
        {
            throw new EventArchiveIntegrityException("The detached verification evidence has an invalid subject or schema.");
        }
        if (!string.Equals(
                evidence.Verifier.VerificationSchemaVersion,
                EventArchiveCreator.VerificationSchemaVersion,
                StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(evidence.Verifier.AssemblyName) ||
            string.IsNullOrWhiteSpace(evidence.Verifier.InformationalVersion) ||
            string.IsNullOrWhiteSpace(evidence.Verifier.ArtifactName) ||
            !IsUpperHex(evidence.Verifier.ArtifactSha256, 32))
        {
            throw new EventArchiveIntegrityException("The detached verification evidence has an invalid verifier identity.");
        }
        if (!string.Equals(
                evidence.Verification.SchemaVersion,
                EventArchiveCreator.VerificationSchemaVersion,
                StringComparison.Ordinal) ||
            evidence.Verification.ArchiveId != evidence.Subject.ArchiveId ||
            !evidence.Verification.ReadOnly ||
            evidence.Verification.RestoreMutationEnabled ||
            evidence.Verification.Jobs != evidence.Subject.ArchiveContentTreeEntries - 1 ||
            evidence.Verification.Jobs <= 0 ||
            evidence.Verification.Events < 0 ||
            evidence.Verification.PlaintextBytes <= 0 ||
            evidence.Verification.CompressedBytes <= 0 ||
            evidence.Verification.CiphertextBytes <= 0 ||
            !IntegrityIsClean(evidence.Verification.Integrity))
        {
            throw new EventArchiveIntegrityException("The detached verification evidence does not contain a clean read-only verification report.");
        }
        if (evidence.Limitations.Count is < 1 or > 32 ||
            evidence.Limitations.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 1024))
        {
            throw new EventArchiveIntegrityException("The detached verification evidence has invalid limitations.");
        }
        var authenticationShapeValid = evidence.Authentication.IsAuthenticated
            ? string.Equals(
                  evidence.Authentication.Algorithm,
                  EventArchiveVerificationEvidenceWriter.AuthenticationAlgorithm,
                  StringComparison.Ordinal) &&
              evidence.Authentication.KeyId is not null &&
              IsUpperHex(evidence.Authentication.KeyId, 16) &&
              evidence.Authentication.EvidenceHmacSha256 is not null &&
              IsUpperHex(evidence.Authentication.EvidenceHmacSha256, 32)
            : string.Equals(evidence.Authentication.Algorithm, "none", StringComparison.Ordinal) &&
              evidence.Authentication.KeyId is null &&
              evidence.Authentication.EvidenceHmacSha256 is null;
        if (!authenticationShapeValid)
            throw new EventArchiveIntegrityException("The detached verification evidence has invalid authentication metadata.");
    }

    private static async Task<CurrentArchiveSubject> ReadCurrentArchiveSubjectAsync(
        string archivePath,
        EventArchiveOptions options,
        CancellationToken cancellationToken)
    {
        var first = await ReadCurrentArchiveSubjectOnceAsync(archivePath, options, cancellationToken);
        var second = await ReadCurrentArchiveSubjectOnceAsync(archivePath, options, cancellationToken);
        if (!EventArchiveCrypto.FixedTimeEqualsHex(first.ManifestSha256, second.ManifestSha256) ||
            !EventArchiveCrypto.FixedTimeEqualsHex(first.ContentTreeSha256, second.ContentTreeSha256) ||
            first.EntryCount != second.EntryCount ||
            first.Manifest.ArchiveId != second.Manifest.ArchiveId ||
            !string.Equals(
                first.Manifest.Encryption.KeyId,
                second.Manifest.Encryption.KeyId,
                StringComparison.Ordinal))
        {
            throw new EventArchiveIntegrityException(
                "The current archive changed while detached verification evidence was being checked.");
        }
        return second;
    }

    private static async Task<CurrentArchiveSubject> ReadCurrentArchiveSubjectOnceAsync(
        string archivePath,
        EventArchiveOptions options,
        CancellationToken cancellationToken)
    {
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
            manifestSha256 = Convert.ToHexString(SHA256.HashData(manifestBytes));
            try
            {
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

        ValidateCurrentManifestShape(manifest, options);
        EnsureExactArchiveTree(archivePath, manifest);
        var entries = new List<EventArchiveContentTreeEntry>(manifest.Segments.Count + 1)
        {
            new(EventArchiveCreator.ManifestFileName, manifestSha256)
        };
        foreach (var segment in manifest.Segments.OrderBy(item => item.Index))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!EventArchivePathSafety.IsSafeSegmentPath(archivePath, segment.FileName, out var segmentPath))
                throw new EventArchiveIntegrityException("The archive manifest contains an unsafe segment path.");
            var bytes = await EventArchivePathSafety.ReadBoundedFileAsync(
                segmentPath,
                options.MaxSnapshotBytes,
                "An archive segment",
                cancellationToken);
            try
            {
                entries.Add(new EventArchiveContentTreeEntry(
                    segment.FileName,
                    Convert.ToHexString(SHA256.HashData(bytes))));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        return new CurrentArchiveSubject(
            manifest,
            manifestSha256,
            EventArchiveContentTree.Compute(entries),
            entries.Count);
    }

    private static void ValidateCurrentManifestShape(EventArchiveManifest manifest, EventArchiveOptions options)
    {
        if (manifest.Encryption is null || manifest.Segments is null ||
            !string.Equals(manifest.SchemaVersion, EventArchiveCreator.ManifestSchemaVersion, StringComparison.Ordinal) ||
            manifest.ArchiveId == Guid.Empty ||
            !IsUpperHex(manifest.Encryption.KeyId, 16) ||
            manifest.Segments.Count <= 0 ||
            manifest.Segments.Count > options.MaxJobs)
        {
            throw new EventArchiveIntegrityException("The current archive manifest has an invalid evidence-check shape.");
        }
        for (var index = 0; index < manifest.Segments.Count; index++)
        {
            var segment = manifest.Segments[index];
            var expectedIndex = index + 1;
            if (segment.Index != expectedIndex ||
                !string.Equals(segment.FileName, $"segments/{expectedIndex:D8}.cae", StringComparison.Ordinal))
            {
                throw new EventArchiveIntegrityException("The current archive manifest has non-contiguous segment metadata.");
            }
        }
    }

    private static void EnsureExactArchiveTree(string archivePath, EventArchiveManifest manifest)
    {
        var manifestPath = Path.Combine(archivePath, EventArchiveCreator.ManifestFileName);
        var segmentsPath = Path.Combine(archivePath, "segments");
        var rootEntries = Directory.GetFileSystemEntries(archivePath);
        if (rootEntries.Length != 2 ||
            !rootEntries.Any(path => string.Equals(path, manifestPath, StringComparison.Ordinal)) ||
            !rootEntries.Any(path => string.Equals(path, segmentsPath, StringComparison.Ordinal)))
        {
            throw new EventArchiveIntegrityException(
                "The current archive root does not contain exactly the evidence-bound manifest and segments directory.");
        }
        EnsureExpectedEntryType(manifestPath, mustBeDirectory: false);
        EnsureExpectedEntryType(segmentsPath, mustBeDirectory: true);

        var expectedSegments = manifest.Segments
            .Select(item => Path.GetFileName(item.FileName))
            .ToHashSet(StringComparer.Ordinal);
        if (expectedSegments.Count != manifest.Segments.Count)
            throw new EventArchiveIntegrityException("The current archive manifest contains duplicate segment paths.");
        var actualSegments = Directory.GetFileSystemEntries(segmentsPath);
        if (actualSegments.Length != expectedSegments.Count)
            throw new EventArchiveIntegrityException("The current archive segment set does not match the evidence-bound manifest.");
        foreach (var segmentPath in actualSegments)
        {
            EnsureExpectedEntryType(segmentPath, mustBeDirectory: false);
            if (!expectedSegments.Contains(Path.GetFileName(segmentPath)))
            {
                throw new EventArchiveIntegrityException(
                    "The current archive segment set does not match the evidence-bound manifest.");
            }
        }
    }

    private static void EnsureExpectedEntryType(string path, bool mustBeDirectory)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new EventArchiveIntegrityException("The current archive tree contains a reparse point.");
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        if (isDirectory != mustBeDirectory)
            throw new EventArchiveIntegrityException("The current archive tree contains an unexpected entry type.");
    }

    private static bool IntegrityIsClean(EventArchiveVerificationIntegrity integrity) =>
        integrity.ManifestErrors == 0 &&
        integrity.MissingSegments == 0 &&
        integrity.UnexpectedEntries == 0 &&
        integrity.SegmentMetadataMismatches == 0 &&
        integrity.CiphertextHashMismatches == 0 &&
        integrity.AuthenticationFailures == 0 &&
        integrity.PlaintextIntegrityFailures == 0 &&
        integrity.MalformedRecords == 0 &&
        integrity.DuplicateJobIds == 0 &&
        integrity.MissingSequences == 0 &&
        integrity.DuplicateOrOutOfOrderEvents == 0 &&
        integrity.EventJobIdMismatches == 0 &&
        integrity.TimestampRegressions == 0 &&
        integrity.EventCountMismatches == 0 &&
        integrity.LastSequenceMismatches == 0 &&
        integrity.IneligibleJobs == 0 &&
        !integrity.AggregateMismatch &&
        !integrity.SourceSnapshotFingerprintMismatch &&
        integrity.IsClean;

    private static bool IsUpperHex(string value, int bytes)
    {
        if (value.Length != bytes * 2) return false;
        foreach (var character in value)
        {
            if (character is >= '0' and <= '9' or >= 'A' and <= 'F') continue;
            return false;
        }
        return true;
    }

    private sealed record CurrentArchiveSubject(
        EventArchiveManifest Manifest,
        string ManifestSha256,
        string ContentTreeSha256,
        int EntryCount);
}
