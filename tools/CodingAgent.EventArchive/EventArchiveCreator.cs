using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.Domain.Models;
using CodingAgent.EventRetention;

namespace CodingAgent.EventArchive;

internal static class EventArchiveCreator
{
    public const string ManifestSchemaVersion = "coding-agent-event-archive-manifest/v1";
    public const string RecordSchemaVersion = "coding-agent-event-archive-record/v1";
    public const string VerificationSchemaVersion = "coding-agent-event-archive-verification/v1";
    public const string ManifestFileName = "manifest.json";
    private const int MaximumPlanBytes = 4 * 1024 * 1024;
    internal const string RetentionPlanSchemaVersionV1 = "coding-agent-event-retention-plan/v1";
    internal const string RetentionPlanSchemaVersionV2 = "coding-agent-event-retention-plan/v2";

    public static Task<EventArchiveCreateResult> CreateAsync(
        IEventArchiveSource source,
        EventArchiveOptions options,
        byte[] masterKey,
        CancellationToken cancellationToken) =>
        CreateAsync(source, options, masterKey, membershipBindingKey: null, cancellationToken);

    public static async Task<EventArchiveCreateResult> CreateAsync(
        IEventArchiveSource source,
        EventArchiveOptions options,
        byte[] masterKey,
        byte[]? membershipBindingKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(masterKey);
        if (options.Operation != EventArchiveOperation.Create ||
            options.PlanPath is null ||
            !options.CutoffUtc.HasValue)
        {
            throw new ArgumentException("Archive create options are incomplete.", nameof(options));
        }

        var plan = await LoadPlanAsync(options, membershipBindingKey, cancellationToken);
        if (!string.Equals(plan.Provider, source.ProviderName, StringComparison.OrdinalIgnoreCase))
            throw new EventArchiveIntegrityException("The retention plan provider does not match the archive source.");
        if (!EligibilityTimestampSourcesMatch(
                source.ProviderName,
                plan.EligibilityTimestampSource,
                source.EligibilityTimestampSource))
        {
            throw new EventArchiveIntegrityException(
                "The retention plan eligibility timestamp source does not match the archive source.");
        }
        if (plan.CutoffUtc != options.CutoffUtc.Value)
            throw new EventArchiveIntegrityException("The archive cutoff must exactly match the reviewed retention plan cutoff.");

        await source.InitializeAsync(cancellationToken);
        var candidates = await source.DiscoverAsync(
            options.FromUtc,
            options.CutoffUtc.Value,
            options.MaxJobs,
            cancellationToken);
        if (candidates.Count == 0)
            throw new EventArchiveIntegrityException("The archive window contains no eligible terminal Jobs.");
        ValidatePlanCoverage(plan, candidates, options.FromUtc.HasValue);
        ValidatePlanMembership(plan, candidates, source.ProviderName, membershipBindingKey);

        var archiveId = Guid.NewGuid();
        var stagingPath = string.Empty;
        var segments = new List<EventArchiveSegment>(candidates.Count);
        var sourceEntries = new List<EventArchiveSourceSnapshotEntry>(candidates.Count);
        var plaintextDigests = new Dictionary<Guid, string>();
        long totalEvents = 0;
        long plaintextBytes = 0;
        long compressedBytes = 0;
        long ciphertextBytes = 0;
        var succeededJobs = 0;
        var failedJobs = 0;
        var cancelledJobs = 0;

        try
        {
            stagingPath = EventArchivePathSafety.CreateStagingDirectory(options.ArchivePath);
            var segmentDirectory = Path.Combine(stagingPath, "segments");
            Directory.CreateDirectory(segmentDirectory);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    segmentDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            for (var index = 0; index < candidates.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = candidates[index];
                var plaintext = await LoadValidatedEnvelopeBytesAsync(source, candidate, options, cancellationToken);
                try
                {
                    var plaintextSha256 = Convert.ToHexString(SHA256.HashData(plaintext));
                    plaintextDigests.Add(candidate.JobId, plaintextSha256);
                    sourceEntries.Add(new EventArchiveSourceSnapshotEntry(
                        candidate.JobId,
                        candidate.EligibilityTimestampUtc,
                        plaintextSha256));

                    var compressed = EventArchiveCrypto.Compress(plaintext);
                    try
                    {
                        if (compressed.LongLength > options.MaxSnapshotBytes)
                            throw new EventArchiveIntegrityException(
                                "A compressed archive record exceeds the configured snapshot byte limit.");
                        var segmentIndex = checked(index + 1);
                        var encrypted = EventArchiveCrypto.Encrypt(
                            masterKey,
                            archiveId,
                            segmentIndex,
                            compressed,
                            plaintext.LongLength);
                        try
                        {
                            var fileName = $"segments/{segmentIndex:D8}.cae";
                            if (!EventArchivePathSafety.IsSafeSegmentPath(stagingPath, fileName, out var segmentPath))
                                throw new EventArchiveIntegrityException("A generated archive segment path is unsafe.");
                            await EventArchivePathSafety.WriteNewFileAsync(
                                segmentPath,
                                encrypted.Ciphertext,
                                cancellationToken);

                            segments.Add(new EventArchiveSegment(
                                segmentIndex,
                                fileName,
                                candidate.EventCount,
                                candidate.LastEventSequence,
                                plaintext.LongLength,
                                compressed.LongLength,
                                encrypted.Ciphertext.LongLength,
                                EventArchiveCrypto.ComputeSegmentPlaintextHmac(
                                    masterKey,
                                    archiveId,
                                    segmentIndex,
                                    plaintext),
                                EventArchiveCrypto.ComputeSegmentCompressedHmac(
                                    masterKey,
                                    archiveId,
                                    segmentIndex,
                                    compressed),
                                Convert.ToHexString(SHA256.HashData(encrypted.Ciphertext)),
                                Convert.ToBase64String(encrypted.Nonce),
                                Convert.ToBase64String(encrypted.Tag)));
                            totalEvents += candidate.EventCount;
                            plaintextBytes += plaintext.LongLength;
                            compressedBytes += compressed.LongLength;
                            ciphertextBytes += encrypted.Ciphertext.LongLength;
                            switch (candidate.Status)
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
                                default:
                                    throw new EventArchiveIntegrityException("A non-terminal Job entered an archive batch.");
                            }
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(encrypted.Ciphertext);
                            CryptographicOperations.ZeroMemory(encrypted.Nonce);
                            CryptographicOperations.ZeroMemory(encrypted.Tag);
                        }
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(compressed);
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plaintext);
                }
            }

            await EnsureSourceUnchangedAsync(
                source,
                candidates,
                plaintextDigests,
                options,
                cancellationToken);

            var content = new EventArchiveContent(
                candidates.Count,
                totalEvents,
                succeededJobs,
                failedJobs,
                cancelledJobs,
                plaintextBytes,
                compressedBytes,
                ciphertextBytes,
                EventArchiveCrypto.ComputeSourceSnapshotHmac(masterKey, sourceEntries));
            var encryption = new EventArchiveEncryption(
                EventArchiveCrypto.EncryptionAlgorithm,
                EventArchiveCrypto.KeyDerivation,
                EventArchiveCrypto.Compression,
                EventArchiveCrypto.ComputeKeyId(masterKey));
            var window = new EventArchiveWindow(
                options.FromUtc,
                options.CutoffUtc.Value,
                options.MaxJobs,
                options.PageSize,
                options.MaxEventsPerJob,
                options.MaxSnapshotBytes);
            var planBindingLimitation = plan.MembershipBinding is null
                ? "The reviewed v1 retention plan is aggregate-only evidence and does not bind plan-time candidate identifiers."
                : "The reviewed v2 retention plan candidate-set HMAC was verified with a separately supplied binding key; it binds membership and eligibility/Event sequence aggregates, not payload bytes.";
            var limitations = source.Limitations.Concat(
            [
                "Archive creation has no source delete, update, truncate, or restore code path.",
                planBindingLimitation,
                "Each v1 archive segment contains one complete Job snapshot; oversized Jobs fail closed instead of being split or truncated.",
                "A successful verifier proves archive confidentiality/integrity and semantic replayability, not that a restore was written into a production store."
            ]).ToArray();
            var unsigned = new EventArchiveManifestUnsigned(
                ManifestSchemaVersion,
                archiveId,
                DateTimeOffset.UtcNow,
                source.ProviderName,
                source.EligibilityTimestampSource,
                SourceMutationEnabled: false,
                RestoreMutationEnabled: false,
                window,
                plan.Evidence,
                encryption,
                content,
                segments,
                limitations);
            var authentication = EventArchiveCrypto.ComputeManifestAuthentication(masterKey, unsigned);
            var manifest = ToSignedManifest(unsigned, authentication);
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(
                manifest,
                EventArchiveJson.CreatePersistenceOptions(indented: true));
            await EventArchivePathSafety.WriteNewFileAsync(
                Path.Combine(stagingPath, ManifestFileName),
                manifestBytes,
                cancellationToken);
            var manifestSha256 = Convert.ToHexString(SHA256.HashData(manifestBytes));
            EventArchivePathSafety.Publish(stagingPath, options.ArchivePath);
            stagingPath = string.Empty;
            return new EventArchiveCreateResult(
                manifest,
                manifestSha256,
                plan.EligibleJobs,
                plan.EligibleEvents);
        }
        finally
        {
            if (!string.IsNullOrEmpty(stagingPath))
                EventArchivePathSafety.DeleteOwnedStaging(stagingPath, options.ArchivePath);
        }
    }

    private static async Task<EventArchivePlan> LoadPlanAsync(
        EventArchiveOptions options,
        byte[]? membershipBindingKey,
        CancellationToken cancellationToken)
    {
        var planPath = EventArchivePathSafety.NormalizePath(options.PlanPath!);
        if (!File.Exists(planPath))
            throw new EventArchiveReadWriteException("The reviewed retention plan does not exist.");
        var bytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            planPath,
            MaximumPlanBytes,
            "The reviewed retention plan",
            cancellationToken);
        try
        {
            EventRetentionReport report;
            try
            {
                report = JsonSerializer.Deserialize<EventRetentionReport>(
                    bytes,
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException("The reviewed retention plan is empty.");
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException("The reviewed retention plan contains invalid JSON.", exception);
            }

            var isV1 = string.Equals(report.SchemaVersion, RetentionPlanSchemaVersionV1, StringComparison.Ordinal);
            var isV2 = string.Equals(report.SchemaVersion, RetentionPlanSchemaVersionV2, StringComparison.Ordinal);
            if ((!isV1 && !isV2) || !report.ReadOnly || report.DestructiveActionsEnabled || !report.Integrity.IsClean)
                throw new EventArchiveIntegrityException("The reviewed retention plan is not a supported clean read-only v1/v2 plan.");
            if (isV1 && report.MembershipBinding is not null)
                throw new EventArchiveIntegrityException("A v1 retention plan must not contain a membership binding.");
            if (isV1 && membershipBindingKey is not null)
                throw new EventArchiveIntegrityException("A membership binding key was supplied for an aggregate-only v1 retention plan.");
            if (isV2)
            {
                if (options.FromUtc.HasValue)
                    throw new EventArchiveIntegrityException("A v2 retention plan currently requires an unbounded archive window.");
                ValidatePlanBindingMetadata(report, membershipBindingKey);
            }
            var now = DateTimeOffset.UtcNow;
            if (report.GeneratedAtUtc > now.AddMinutes(5) ||
                report.GeneratedAtUtc < now.AddHours(-options.MaxPlanAgeHours))
            {
                throw new EventArchiveIntegrityException("The reviewed retention plan is stale or has an invalid future timestamp.");
            }
            if (report.Policy.MinimumTerminalAgeHours < 24 ||
                report.Policy.CutoffUtc > now.AddHours(-report.Policy.MinimumTerminalAgeHours))
            {
                throw new EventArchiveIntegrityException("The reviewed retention plan violates its minimum terminal age policy.");
            }
            if (report.Candidates.EligibleJobs <= 0)
                throw new EventArchiveIntegrityException("The reviewed retention plan contains no eligible Jobs.");
            var expectedStatuses = new[]
            {
                AgentJobStatus.Succeeded,
                AgentJobStatus.Failed,
                AgentJobStatus.Cancelled
            };
            if (report.Policy.EligibleStatuses.Count != expectedStatuses.Length ||
                !report.Policy.EligibleStatuses.Order().SequenceEqual(expectedStatuses.Order()))
            {
                throw new EventArchiveIntegrityException("The reviewed retention plan has an unsupported eligible status policy.");
            }

            return new EventArchivePlan(
                new EventArchivePlanEvidence(
                    report.SchemaVersion,
                    Convert.ToHexString(SHA256.HashData(bytes)),
                    report.GeneratedAtUtc,
                    report.Policy.CutoffUtc,
                    report.Integrity.IsClean),
                report.Provider,
                report.Policy.EligibilityTimestampSource,
                report.Policy.CutoffUtc,
                report.Candidates.EligibleJobs,
                report.Candidates.EligibleEvents,
                report.MembershipBinding);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
    private static bool EligibilityTimestampSourcesMatch(
        string provider,
        string planSource,
        string archiveSource) =>
        string.Equals(provider, "File", StringComparison.OrdinalIgnoreCase)
            ? string.Equals(planSource, "job.completedAt", StringComparison.Ordinal) &&
              string.Equals(archiveSource, "AgentRunJob.CompletedAt", StringComparison.Ordinal)
            : string.Equals(planSource, "agent.AgentJobs.UpdatedAt", StringComparison.Ordinal) &&
              string.Equals(archiveSource, "agent.AgentJobs.UpdatedAt", StringComparison.Ordinal);

    private static void ValidatePlanBindingMetadata(
        EventRetentionReport report,
        byte[]? membershipBindingKey)
    {
        var binding = report.MembershipBinding
            ?? throw new EventArchiveIntegrityException("A v2 retention plan is missing its membership binding.");
        if (!string.Equals(binding.Scheme, EventRetentionMembership.Scheme, StringComparison.Ordinal) ||
            !EventRetentionMembership.IsKeyId(binding.KeyId) ||
            !EventRetentionMembership.IsSha256Hex(binding.CandidateSetHmacSha256) ||
            binding.CandidateCount != report.Candidates.EligibleJobs ||
            binding.CandidateCount <= 0)
        {
            throw new EventArchiveIntegrityException("The v2 retention plan membership binding metadata is invalid.");
        }
        if (membershipBindingKey is null)
            throw new EventArchiveIntegrityException("A v2 retention plan requires --binding-key-env.");
        var keyId = EventRetentionMembership.ComputeKeyId(membershipBindingKey);
        if (!string.Equals(binding.KeyId, keyId, StringComparison.OrdinalIgnoreCase))
            throw new EventArchiveIntegrityException("The membership binding key identifier does not match the reviewed v2 plan.");
    }

    private static void ValidatePlanMembership(
        EventArchivePlan plan,
        IReadOnlyList<EventArchiveCandidate> candidates,
        string provider,
        byte[]? membershipBindingKey)
    {
        if (plan.MembershipBinding is not { } binding) return;
        if (membershipBindingKey is null)
            throw new EventArchiveIntegrityException("A v2 retention plan requires a membership binding key.");
        var membershipCandidates = candidates.Select(candidate => new EventRetentionMembershipCandidate(
            candidate.JobId,
            candidate.Status,
            candidate.EligibilityTimestampUtc,
            candidate.EventCount,
            candidate.MinimumSequence,
            candidate.MaximumSequence,
            candidate.LastEventSequence));
        var actual = EventRetentionMembership.ComputeCommitment(
            membershipBindingKey,
            provider,
            plan.CutoffUtc,
            membershipCandidates);
        if (!EventRetentionMembership.FixedTimeEqualsHex(binding.CandidateSetHmacSha256, actual))
            throw new EventArchiveIntegrityException("The archive candidate set does not match the reviewed v2 retention plan.");
    }

    private static void ValidatePlanCoverage(
        EventArchivePlan plan,
        IReadOnlyList<EventArchiveCandidate> candidates,
        bool hasLowerBound)
    {
        var events = candidates.Sum(item => item.EventCount);
        if (plan.EligibleJobs < candidates.Count || plan.EligibleEvents < events)
            throw new EventArchiveIntegrityException("The archive source exceeds the reviewed retention plan aggregates.");
        if (!hasLowerBound && (plan.EligibleJobs != candidates.Count || plan.EligibleEvents != events))
            throw new EventArchiveIntegrityException(
                "An unbounded archive window must exactly match the reviewed retention plan aggregates.");
    }

    private static async Task<byte[]> LoadValidatedEnvelopeBytesAsync(
        IEventArchiveSource source,
        EventArchiveCandidate candidate,
        EventArchiveOptions options,
        CancellationToken cancellationToken)
    {
        var observation = await source.LoadCompleteJobAsync(
            candidate,
            options.PageSize,
            options.MaxEventsPerJob,
            cancellationToken)
            ?? throw new EventArchiveIntegrityException("An archive candidate disappeared during creation.");
        if (observation.EligibilityTimestampUtc != candidate.EligibilityTimestampUtc)
            throw new EventArchiveIntegrityException("An archive candidate eligibility timestamp changed.");
        ValidateSnapshot(candidate, observation.Snapshot, options.FromUtc, options.CutoffUtc!.Value);
        var envelope = new EventArchiveEnvelope(
            RecordSchemaVersion,
            observation.EligibilityTimestampUtc,
            observation.Snapshot);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            envelope,
            EventArchiveJson.CreatePersistenceOptions());
        if (bytes.Length <= 0 || bytes.Length > options.MaxSnapshotBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new EventArchiveIntegrityException(
                $"An archive record is empty or exceeds the configured {options.MaxSnapshotBytes} byte limit.");
        }
        return bytes;
    }

    private static void ValidateSnapshot(
        EventArchiveCandidate candidate,
        AgentJobSnapshot snapshot,
        DateTimeOffset? fromUtc,
        DateTimeOffset cutoffUtc)
    {
        if (snapshot.Job.JobId != candidate.JobId ||
            snapshot.Job.Status != candidate.Status ||
            !EventArchiveSourceValidation.IsTerminal(snapshot.Job.Status))
        {
            throw new EventArchiveIntegrityException("An archive Job snapshot has inconsistent identity or status.");
        }
        if (candidate.EligibilityTimestampUtc >= cutoffUtc ||
            (fromUtc.HasValue && candidate.EligibilityTimestampUtc < fromUtc.Value))
        {
            throw new EventArchiveIntegrityException("An archive Job snapshot is outside the approved time window.");
        }
        var events = snapshot.Events ?? [];
        if (events.LongCount() != candidate.EventCount)
            throw new EventArchiveIntegrityException("An archive Job Event count changed.");
        if (snapshot.Job.LastEventSequence != candidate.LastEventSequence)
            throw new EventArchiveIntegrityException("An archive Job LastEventSequence changed.");
        long expectedSequence = 1;
        DateTimeOffset? previousTimestamp = null;
        foreach (var jobEvent in events)
        {
            if (jobEvent.Sequence != expectedSequence)
                throw new EventArchiveIntegrityException("An archive Job contains a missing, duplicate, or out-of-order Event sequence.");
            if (jobEvent.JobId != candidate.JobId)
                throw new EventArchiveIntegrityException("An archive Event contains the wrong Job identifier.");
            if (previousTimestamp.HasValue && jobEvent.Progress.Timestamp < previousTimestamp.Value)
                throw new EventArchiveIntegrityException("An archive Job Event timeline regressed.");
            previousTimestamp = jobEvent.Progress.Timestamp;
            expectedSequence++;
        }
        var maximumSequence = events.Count == 0 ? 0 : events[^1].Sequence;
        if (maximumSequence != candidate.MaximumSequence ||
            maximumSequence != candidate.LastEventSequence ||
            (events.Count == 0 ? candidate.MinimumSequence != 0 : candidate.MinimumSequence != 1))
        {
            throw new EventArchiveIntegrityException("An archive Job Event sequence summary is inconsistent.");
        }
        if (snapshot.Idempotency is { } idempotency &&
            (!IsLowerSha256Hex(idempotency.KeyHash) || !IsLowerSha256Hex(idempotency.RequestHash)))
        {
            throw new EventArchiveIntegrityException("An archive Job contains malformed idempotency metadata.");
        }
    }

    private static async Task EnsureSourceUnchangedAsync(
        IEventArchiveSource source,
        IReadOnlyList<EventArchiveCandidate> before,
        IReadOnlyDictionary<Guid, string> plaintextDigests,
        EventArchiveOptions options,
        CancellationToken cancellationToken)
    {
        var after = await source.DiscoverAsync(
            options.FromUtc,
            options.CutoffUtc!.Value,
            options.MaxJobs,
            cancellationToken);
        if (before.Count != after.Count || !before.SequenceEqual(after))
            throw new EventArchiveIntegrityException("The archive source candidate set changed during creation.");
        foreach (var candidate in after)
        {
            var bytes = await LoadValidatedEnvelopeBytesAsync(source, candidate, options, cancellationToken);
            try
            {
                var digest = Convert.ToHexString(SHA256.HashData(bytes));
                if (!plaintextDigests.TryGetValue(candidate.JobId, out var expected) ||
                    !EventArchiveCrypto.FixedTimeEqualsHex(expected, digest))
                {
                    throw new EventArchiveIntegrityException("The archive source content changed during creation.");
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }

    internal static EventArchiveManifestUnsigned ToUnsignedManifest(EventArchiveManifest manifest) =>
        new(
            manifest.SchemaVersion,
            manifest.ArchiveId,
            manifest.CreatedAtUtc,
            manifest.Provider,
            manifest.EligibilityTimestampSource,
            manifest.SourceMutationEnabled,
            manifest.RestoreMutationEnabled,
            manifest.Window,
            manifest.PlanEvidence,
            manifest.Encryption,
            manifest.Content,
            manifest.Segments,
            manifest.Limitations);

    private static EventArchiveManifest ToSignedManifest(
        EventArchiveManifestUnsigned manifest,
        string authentication) =>
        new(
            manifest.SchemaVersion,
            manifest.ArchiveId,
            manifest.CreatedAtUtc,
            manifest.Provider,
            manifest.EligibilityTimestampSource,
            manifest.SourceMutationEnabled,
            manifest.RestoreMutationEnabled,
            manifest.Window,
            manifest.PlanEvidence,
            manifest.Encryption,
            manifest.Content,
            manifest.Segments,
            manifest.Limitations,
            authentication);

    private static bool IsLowerSha256Hex(string value) =>
        value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}


