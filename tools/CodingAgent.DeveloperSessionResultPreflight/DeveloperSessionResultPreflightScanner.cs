using CodingAgent.Application.Abstractions;

namespace CodingAgent.DeveloperSessionResultPreflight;

public static class DeveloperSessionResultPreflightScanner
{
    public static async Task<DeveloperSessionResultPreflightReport> ScanAsync(
        IDeveloperSessionResultRecordSource source,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var accumulator = new ScanAccumulator();
        DeveloperSessionResultScanFailureCode? failureCode = null;
        try
        {
            await foreach (var record in source.ReadAsync(cancellationToken).WithCancellation(cancellationToken))
                accumulator.Inspect(record);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DeveloperSessionResultScanException exception)
        {
            failureCode = exception.FailureCode;
        }

        return accumulator.CreateReport(timeProvider.GetUtcNow(), failureCode);
    }

    private sealed class ScanAccumulator
    {
        private readonly Dictionary<DeveloperSessionResultPreflightIssueCode, long> _issues = [];
        private readonly Dictionary<short, long> _schemaDistribution = [];
        private long _missingSchemaVersionResults;
        private long _recordsScanned;
        private long _checkpointsScanned;
        private long _completionResultsScanned;
        private long _completedCheckpoints;
        private long _compatibleCompletedResults;

        public void Inspect(DeveloperSessionResultRecord? record)
        {
            _recordsScanned++;
            var rowIssues = new HashSet<DeveloperSessionResultPreflightIssueCode>();
            if (record is null)
            {
                Add(rowIssues, DeveloperSessionResultPreflightIssueCode.InvalidScanRecord);
                Commit(rowIssues);
                return;
            }

            var hasCheckpoint = record.CheckpointSessionId.HasValue;
            var hasResult = record.ResultSessionId.HasValue;
            if (!hasCheckpoint && !hasResult)
                Add(rowIssues, DeveloperSessionResultPreflightIssueCode.InvalidScanRecord);

            var checkpointIdentityValid = false;
            var checkpointStateValid = false;
            var checkpointCompleted = false;
            if (hasCheckpoint)
            {
                _checkpointsScanned++;
                checkpointIdentityValid = record.CheckpointSessionId != Guid.Empty &&
                    record.CheckpointSessionGeneration.HasValue &&
                    record.CheckpointSessionGeneration != Guid.Empty;
                if (!checkpointIdentityValid)
                    Add(rowIssues, DeveloperSessionResultPreflightIssueCode.InvalidCheckpointIdentity);

                checkpointStateValid = record.CheckpointState.HasValue &&
                    Enum.IsDefined((DeveloperSessionCheckpointState)record.CheckpointState.Value);
                if (!checkpointStateValid)
                {
                    Add(rowIssues, DeveloperSessionResultPreflightIssueCode.InvalidCheckpointState);
                }
                else
                {
                    checkpointCompleted =
                        (DeveloperSessionCheckpointState)record.CheckpointState!.Value ==
                        DeveloperSessionCheckpointState.Completed;
                    if (checkpointCompleted)
                        _completedCheckpoints++;
                }
            }

            var resultEnvelopePresent = false;
            var artifactValid = false;
            var schemaSupported = false;
            if (hasResult)
            {
                _completionResultsScanned++;
                if (record.SchemaVersion.HasValue)
                    Increment(_schemaDistribution, record.SchemaVersion.Value);
                else
                    _missingSchemaVersionResults++;

                var durableEnvelopeFieldsPresent = record.ResultSessionId != Guid.Empty &&
                    record.ResultSessionGeneration.HasValue &&
                    record.ResultSessionGeneration != Guid.Empty &&
                    record.SchemaVersion.HasValue &&
                    record.PatchPayloadByteLength.HasValue &&
                    record.PatchPayloadByteLength >= 0 &&
                    record.PatchHash is not null;
                var payloadOversized = record.PatchPayloadByteLength >
                    DeveloperSessionResultPreflightLimits.MaximumPatchPayloadBytes;
                if (payloadOversized)
                    Add(rowIssues, DeveloperSessionResultPreflightIssueCode.OversizedResultPayload);
                if (!durableEnvelopeFieldsPresent || (!payloadOversized && record.PatchPayload is null))
                    Add(rowIssues, DeveloperSessionResultPreflightIssueCode.InvalidResultEnvelope);
                resultEnvelopePresent = durableEnvelopeFieldsPresent &&
                    !payloadOversized &&
                    record.PatchPayload is not null;

                if (!hasCheckpoint)
                {
                    Add(rowIssues, DeveloperSessionResultPreflightIssueCode.MissingCheckpoint);
                }
                else
                {
                    if (record.CheckpointSessionId != record.ResultSessionId)
                        Add(rowIssues, DeveloperSessionResultPreflightIssueCode.SessionIdentityMismatch);
                    if (record.CheckpointSessionGeneration != record.ResultSessionGeneration)
                        Add(rowIssues, DeveloperSessionResultPreflightIssueCode.SessionGenerationMismatch);
                    if (checkpointStateValid && !checkpointCompleted)
                        Add(rowIssues, DeveloperSessionResultPreflightIssueCode.UnexpectedCompletionResult);
                }

                schemaSupported = record.SchemaVersion is
                    DeveloperSessionCompletionArtifactProtocol.LegacyNormalizedSchemaVersion or
                    DeveloperSessionCompletionArtifactProtocol.CurrentSchemaVersion;
                if (record.SchemaVersion.HasValue && !schemaSupported)
                    Add(rowIssues, DeveloperSessionResultPreflightIssueCode.UnsupportedArtifactSchema);

                if (resultEnvelopePresent && schemaSupported)
                {
                    try
                    {
                        DeveloperSessionCompletionArtifactProtocol.Validate(
                            new DeveloperSessionCompletionArtifact
                            {
                                SchemaVersion = record.SchemaVersion!.Value,
                                PatchPayload = record.PatchPayload!,
                                PatchHash = record.PatchHash!
                            });
                        artifactValid = true;
                    }
                    catch (DeveloperSessionCompletionArtifactIntegrityException)
                    {
                        Add(rowIssues, DeveloperSessionResultPreflightIssueCode.InvalidCompletionArtifact);
                    }
                }
            }
            else if (checkpointCompleted)
            {
                Add(rowIssues, DeveloperSessionResultPreflightIssueCode.MissingCompletionResult);
            }

            if (hasCheckpoint && hasResult &&
                checkpointIdentityValid && checkpointStateValid && checkpointCompleted &&
                resultEnvelopePresent && schemaSupported && artifactValid &&
                record.CheckpointSessionId == record.ResultSessionId &&
                record.CheckpointSessionGeneration == record.ResultSessionGeneration &&
                rowIssues.Count == 0)
            {
                _compatibleCompletedResults++;
            }

            Commit(rowIssues);
        }

        public DeveloperSessionResultPreflightReport CreateReport(
            DateTimeOffset generatedAtUtc,
            DeveloperSessionResultScanFailureCode? failureCode)
        {
            var schemaDistribution = _schemaDistribution
                .OrderBy(pair => pair.Key)
                .Select(pair => new DeveloperSessionResultSchemaCount(pair.Key, pair.Value))
                .ToList();
            if (_missingSchemaVersionResults > 0)
                schemaDistribution.Add(new DeveloperSessionResultSchemaCount(null, _missingSchemaVersionResults));

            var issues = _issues
                .OrderBy(pair => pair.Key)
                .Select(pair => Describe(pair.Key, pair.Value))
                .ToArray();
            return new DeveloperSessionResultPreflightReport(
                DeveloperSessionResultPreflightReportProtocol.CurrentSchemaVersion,
                generatedAtUtc,
                failureCode is null,
                failureCode?.ToString(),
                _recordsScanned,
                _checkpointsScanned,
                _completionResultsScanned,
                _completedCheckpoints,
                _compatibleCompletedResults,
                schemaDistribution,
                issues);
        }

        private void Commit(IEnumerable<DeveloperSessionResultPreflightIssueCode> rowIssues)
        {
            foreach (var issue in rowIssues)
                Increment(_issues, issue);
        }

        private static void Add(
            ISet<DeveloperSessionResultPreflightIssueCode> issues,
            DeveloperSessionResultPreflightIssueCode issue) =>
            issues.Add(issue);

        private static void Increment<TKey>(IDictionary<TKey, long> counts, TKey key)
            where TKey : notnull
        {
            counts.TryGetValue(key, out var count);
            counts[key] = count + 1;
        }

        private static DeveloperSessionResultPreflightIssue Describe(
            DeveloperSessionResultPreflightIssueCode code,
            long count) =>
            code switch
            {
                DeveloperSessionResultPreflightIssueCode.InvalidScanRecord => new(
                    code,
                    count,
                    "The SQL projection produced a row with neither a checkpoint nor a completion result.",
                    "Stop rollout and verify the preflight query, schema, and database consistency."),
                DeveloperSessionResultPreflightIssueCode.MissingCheckpoint => new(
                    code,
                    count,
                    "A completion result has no matching logical Developer session checkpoint.",
                    "Quarantine the affected session evidence and investigate schema or foreign-key drift."),
                DeveloperSessionResultPreflightIssueCode.MissingCompletionResult => new(
                    code,
                    count,
                    "A Completed checkpoint has no immutable completion result.",
                    "Block takeover for the affected session and use the documented manual-recovery process."),
                DeveloperSessionResultPreflightIssueCode.UnexpectedCompletionResult => new(
                    code,
                    count,
                    "A non-Completed checkpoint has an immutable completion result.",
                    "Treat the checkpoint/result pair as corrupt and investigate transaction or schema drift."),
                DeveloperSessionResultPreflightIssueCode.InvalidCheckpointIdentity => new(
                    code,
                    count,
                    "A checkpoint has an empty or missing durable session identity.",
                    "Stop rollout and repair the source of schema or persistence corruption without rewriting result evidence."),
                DeveloperSessionResultPreflightIssueCode.InvalidCheckpointState => new(
                    code,
                    count,
                    "A checkpoint state is outside the reader-supported state machine.",
                    "Deploy a compatible reader or isolate the affected session before rollout."),
                DeveloperSessionResultPreflightIssueCode.InvalidResultEnvelope => new(
                    code,
                    count,
                    "A completion result has missing durable identity, schema, payload, or hash state.",
                    "Quarantine the affected result and recover from trusted evidence; do not synthesize replacement hashes."),
                DeveloperSessionResultPreflightIssueCode.OversizedResultPayload => new(
                    code,
                    count,
                    "A completion result exceeds the bounded durable payload size and was not loaded into process memory.",
                    "Block rollout and isolate the immutable row; investigate schema enforcement without rewriting the result."),
                DeveloperSessionResultPreflightIssueCode.SessionIdentityMismatch => new(
                    code,
                    count,
                    "The projected checkpoint and result session identities do not match.",
                    "Stop rollout and investigate database schema or query drift."),
                DeveloperSessionResultPreflightIssueCode.SessionGenerationMismatch => new(
                    code,
                    count,
                    "The checkpoint and result generations are not coupled.",
                    "Block replay and isolate the affected session for manual recovery."),
                DeveloperSessionResultPreflightIssueCode.UnsupportedArtifactSchema => new(
                    code,
                    count,
                    "A completion result uses a schema version unsupported by this reader.",
                    "Use a compatible reader or complete an explicitly reviewed migration before rollout."),
                DeveloperSessionResultPreflightIssueCode.InvalidCompletionArtifact => new(
                    code,
                    count,
                    "A supported-schema result failed canonical JSON, envelope hash, semantic patch, original-content hash, or portable-path validation.",
                    "Block rollout and isolate the immutable result; never rewrite or re-hash it in place."),
                _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown preflight issue code.")
            };
    }
}
