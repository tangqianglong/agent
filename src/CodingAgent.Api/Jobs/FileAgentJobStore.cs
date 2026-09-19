using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Domain.Models;

namespace CodingAgent.Api.Jobs;

/// <summary>使用原子 JSON 文件保存任务快照，作为默认和离线持久化实现。</summary>
public sealed class FileAgentJobStore : IAgentJobStore
{
    private readonly ILogger<FileAgentJobStore> _logger;
    private readonly JsonSerializerOptions _jsonOptions = CreateJsonOptions();
    private static readonly JsonSerializerOptions RestoreJsonOptions = new(CreateJsonOptions())
    {
        AllowDuplicateProperties = false
    };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileAgentJobStore(string storagePath, ILogger<FileAgentJobStore> logger)
    {
        StoragePath = Path.GetFullPath(storagePath);
        _logger = logger;
    }

    public string StoragePath { get; }
    public bool SupportsDurableDecisionIdempotency => true;

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(StoragePath);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await LoadCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateSnapshotLineage(snapshot);
        ValidateIdempotency(snapshot.Idempotency);
        ValidateDecisionIdempotency(snapshot.DecisionIdempotency);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var snapshots = await LoadCoreAsync(cancellationToken);
            var existing = snapshots.SingleOrDefault(candidate => candidate.Job.JobId == snapshot.Job.JobId);
            if (existing is null && FindExistingSuccessor(snapshots, snapshot.Job.ParentJobId) is not null)
            {
                throw new InvalidOperationException(
                    "The parent job already has a direct retry successor.");
            }

            snapshot = PreserveImmutableMetadata(snapshot, existing);
            var proposedSnapshots = snapshots
                .Where(candidate => candidate.Job.JobId != snapshot.Job.JobId)
                .Append(snapshot)
                .ToArray();
            ValidatePersistedTopology(proposedSnapshots);
            await SaveCoreAsync(snapshot, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> TryCreateAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        CancellationToken cancellationToken) =>
        (await TryCreateIdempotentAsync(
            snapshot,
            maxActiveJobs,
            int.MaxValue,
            cancellationToken)).Disposition == AgentJobCreateDisposition.Created;

    public Task<AgentJobCreateResult> TryCreateIdempotentAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        CancellationToken cancellationToken) =>
        TryCreateIdempotentAsync(snapshot, maxActiveJobs, int.MaxValue, cancellationToken);

    public Task<AgentJobCreateResult> TryCreateIdempotentAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        int maxAttemptsPerLineage,
        CancellationToken cancellationToken) =>
        TryCreateIdempotentCoreAsync(
            snapshot,
            maxActiveJobs,
            maxAttemptsPerLineage,
            admission: null,
            cancellationToken);

    public Task<AgentJobCreateResult> TryCreateIdempotentWithAdmissionAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        int maxAttemptsPerLineage,
        AgentJobCreateAdmissionReservation admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        return TryCreateIdempotentCoreAsync(
            snapshot,
            maxActiveJobs,
            maxAttemptsPerLineage,
            admission,
            cancellationToken);
    }

    private async Task<AgentJobCreateResult> TryCreateIdempotentCoreAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        int maxAttemptsPerLineage,
        AgentJobCreateAdmissionReservation? admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (maxActiveJobs <= 0) throw new ArgumentOutOfRangeException(nameof(maxActiveJobs));
        if (maxAttemptsPerLineage <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxAttemptsPerLineage));
        ValidateSnapshotLineage(snapshot);
        ValidateIdempotency(snapshot.Idempotency);
        ValidateDecisionIdempotency(snapshot.DecisionIdempotency);
        if (snapshot.DecisionIdempotency is not null)
            throw new ArgumentException("A new job cannot already contain decision idempotency metadata.", nameof(snapshot));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var snapshots = await LoadCoreAsync(cancellationToken);
            if (snapshot.Idempotency is { } idempotency)
            {
                var matches = snapshots
                    .Where(candidate => string.Equals(
                        candidate.Idempotency?.KeyHash,
                        idempotency.KeyHash,
                        StringComparison.Ordinal))
                    .ToArray();
                if (matches.Length > 1)
                    throw new InvalidOperationException(
                        $"Idempotency digest {idempotency.KeyHash} is associated with multiple persisted jobs.");
                if (matches.Length == 1)
                {
                    return string.Equals(
                            matches[0].Idempotency!.RequestHash,
                            idempotency.RequestHash,
                            StringComparison.Ordinal)
                        ? AgentJobCreateResult.Replayed(matches[0])
                        : AgentJobCreateResult.Conflict();
                }
            }

            ValidateCandidateParentTopology(snapshots, snapshot);

            var existingSuccessor = FindExistingSuccessor(snapshots, snapshot.Job.ParentJobId);
            if (existingSuccessor is not null)
                return AgentJobCreateResult.SuccessorExists(existingSuccessor);

            if (snapshot.Job.ParentJobId is not null && snapshot.Job.Attempt > maxAttemptsPerLineage)
                return AgentJobCreateResult.RetryAttemptLimitExceeded();

            var activeJobs = snapshots.Count(candidate =>
                candidate.Job.Status is AgentJobStatus.Queued or AgentJobStatus.Running);
            if (activeJobs >= maxActiveJobs)
                return AgentJobCreateResult.CapacityExceeded();

            var path = GetSnapshotPath(snapshot.Job.JobId);
            if (File.Exists(path))
                throw new InvalidOperationException($"Agent job {snapshot.Job.JobId} already exists.");

            ValidatePersistedTopology(snapshots.Append(snapshot).ToArray());
            if (admission is not null && !admission.TryAcquire())
                return AgentJobCreateResult.LocalAdmissionUnavailable();

            try
            {
                await SaveCoreAsync(snapshot, cancellationToken);
            }
            catch
            {
                admission?.Release();
                throw;
            }
            return AgentJobCreateResult.Created(snapshot);
        }
        finally
        {
            _gate.Release();
        }
    }
    public async Task<AgentJobDecisionStoreResult> SubmitDecisionAsync(
        AgentJobDecisionSubmission submission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submission);
        ArgumentNullException.ThrowIfNull(submission.Owner);
        ArgumentNullException.ThrowIfNull(submission.Idempotency);
        if (submission.JobId == Guid.Empty)
            throw new ArgumentException("A decision submission requires a non-empty job identifier.", nameof(submission));
        ValidateDecisionIdempotency(submission.Idempotency);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var snapshots = await LoadCoreAsync(cancellationToken);
            var keyMatches = snapshots
                .SelectMany(snapshot => EnumerateDecisionIdempotency(snapshot)
                    .Where(entry => string.Equals(
                        entry.KeyHash,
                        submission.Idempotency.KeyHash,
                        StringComparison.Ordinal))
                    .Select(entry => (Snapshot: snapshot, Entry: entry)))
                .ToArray();
            if (keyMatches.Length > 1)
            {
                throw new InvalidOperationException(
                    $"Decision idempotency digest {submission.Idempotency.KeyHash} is associated with multiple persisted decisions.");
            }
            if (keyMatches.Length == 1)
            {
                var match = keyMatches[0];
                return match.Snapshot.Job.JobId == submission.JobId &&
                       match.Snapshot.Owner == submission.Owner &&
                       string.Equals(
                           match.Entry.RequestHash,
                           submission.Idempotency.RequestHash,
                           StringComparison.Ordinal)
                    ? AgentJobDecisionStoreResult.ExactReplay(match.Snapshot)
                    : AgentJobDecisionStoreResult.IdempotencyConflict();
            }

            var existing = snapshots.SingleOrDefault(candidate =>
                candidate.Job.JobId == submission.JobId && candidate.Owner == submission.Owner);
            if (existing is null)
                return AgentJobDecisionStoreResult.NotFound();
            if (existing.Job.Status != AgentJobStatus.AwaitingApproval ||
                existing.Job.CancellationRequested)
            {
                return AgentJobDecisionStoreResult.DecisionConflict(existing);
            }

            var candidate = submission.Candidate;
            if (candidate is null ||
                candidate.Job.JobId != submission.JobId ||
                candidate.Owner != submission.Owner ||
                candidate.Idempotency != existing.Idempotency ||
                candidate.DecisionIdempotency != submission.Idempotency ||
                candidate.Job.Status is not (AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting))
            {
                throw new ArgumentException(
                    "A decision submission must provide the matching prepared authoritative snapshot.",
                    nameof(submission));
            }

            var existingHistory = GetExplicitDecisionHistory(existing);
            var candidateCheckpoint = candidate.Job.Result?.Approval
                ?? throw new ArgumentException(
                    "A prepared decision snapshot requires an approval checkpoint.",
                    nameof(submission));
            if (!candidateCheckpoint.DecisionOperationId.HasValue ||
                candidateCheckpoint.DecisionOperationId == Guid.Empty)
            {
                throw new ArgumentException(
                    "A prepared decision snapshot requires a non-empty operation identifier.",
                    nameof(submission));
            }
            if (!candidateCheckpoint.DecisionIdempotencyHistory.SequenceEqual(existingHistory))
            {
                throw new ArgumentException(
                    "A prepared decision snapshot cannot rewrite durable decision idempotency history.",
                    nameof(submission));
            }

            if (existing.DecisionIdempotency is null)
            {
                if (existingHistory.Count != 0 || candidateCheckpoint.DecisionRetryGeneration != 0)
                {
                    return AgentJobDecisionStoreResult.DecisionConflict(existing);
                }
            }
            else
            {
                // Legacy rows that predate the append-only ledger remain replayable, but a new
                // decision is fail-closed because their retry generation cannot be proven.
                if (existingHistory.Count == 0)
                    return AgentJobDecisionStoreResult.DecisionConflict(existing);

                var latest = existingHistory[^1];
                var existingCheckpoint = existing.Job.Result?.Approval;
                if (!DecisionIdentityEquals(latest, existing.DecisionIdempotency) ||
                    existingCheckpoint is null ||
                    existingCheckpoint.DecisionRetryGeneration != latest.RetryGeneration + 1 ||
                    candidateCheckpoint.DecisionRetryGeneration != existingCheckpoint.DecisionRetryGeneration ||
                    latest.DecisionOperationId == candidateCheckpoint.DecisionOperationId)
                {
                    return AgentJobDecisionStoreResult.DecisionConflict(existing);
                }
            }

            candidateCheckpoint.DecisionIdempotencyHistory.Add(
                new ApprovalDecisionIdempotencyEntry(
                    candidateCheckpoint.DecisionRetryGeneration,
                    submission.Idempotency.KeyHash,
                    submission.Idempotency.RequestHash,
                    candidateCheckpoint.DecisionOperationId));

            ValidateSnapshotLineage(candidate);
            ValidateIdempotency(candidate.Idempotency);
            ValidateDecisionIdempotency(candidate.DecisionIdempotency);
            ValidateDecisionHistory(candidate);
            var proposedSnapshots = snapshots
                .Where(item => item.Job.JobId != submission.JobId)
                .Append(candidate)
                .ToArray();
            ValidatePersistedTopology(proposedSnapshots);
            await SaveCoreAsync(candidate, cancellationToken);
            return AgentJobDecisionStoreResult.Submitted(candidate);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static IReadOnlyList<ApprovalDecisionIdempotencyEntry> GetExplicitDecisionHistory(
        AgentJobSnapshot snapshot) =>
        snapshot.Job.Result?.Approval?.DecisionIdempotencyHistory ?? [];

    private static IEnumerable<ApprovalDecisionIdempotencyEntry> EnumerateDecisionIdempotency(
        AgentJobSnapshot snapshot)
    {
        var history = GetExplicitDecisionHistory(snapshot);
        if (history.Count != 0)
            return history;
        if (snapshot.DecisionIdempotency is null)
            return [];

        return
        [
            new ApprovalDecisionIdempotencyEntry(
                RetryGeneration: 0,
                snapshot.DecisionIdempotency.KeyHash,
                snapshot.DecisionIdempotency.RequestHash,
                DecisionOperationId: null)
        ];
    }

    private static bool DecisionIdentityEquals(
        ApprovalDecisionIdempotencyEntry entry,
        AgentJobDecisionIdempotency idempotency) =>
        string.Equals(entry.KeyHash, idempotency.KeyHash, StringComparison.Ordinal) &&
        string.Equals(entry.RequestHash, idempotency.RequestHash, StringComparison.Ordinal);

    private static AgentJobSnapshot PreserveImmutableMetadata(
        AgentJobSnapshot snapshot,
        AgentJobSnapshot? existing)
    {
        if (existing is null) return snapshot;

        if (existing.Job.ParentJobId != snapshot.Job.ParentJobId ||
            existing.Job.Attempt != snapshot.Job.Attempt)
        {
            throw new InvalidOperationException(
                "Retry lineage metadata is immutable after agent job creation.");
        }

        if (existing.Idempotency is null)
        {
            if (snapshot.Idempotency is not null)
                throw new InvalidOperationException("Idempotency metadata cannot be added after agent job creation.");
        }
        else if (snapshot.Idempotency is not null && snapshot.Idempotency != existing.Idempotency)
        {
            throw new InvalidOperationException("Idempotency metadata is immutable after agent job creation.");
        }

        if (existing.DecisionIdempotency is null)
        {
            if (snapshot.DecisionIdempotency is not null)
            {
                throw new InvalidOperationException(
                    "Decision idempotency metadata may only be added by the atomic decision submission boundary.");
            }
        }
        else if (snapshot.DecisionIdempotency is null ||
                 snapshot.DecisionIdempotency != existing.DecisionIdempotency)
        {
            throw new InvalidOperationException(
                "Decision idempotency metadata is immutable and cannot be removed after submission.");
        }

        var existingHistory = GetExplicitDecisionHistory(existing);
        var incomingHistory = GetExplicitDecisionHistory(snapshot);
        if (!incomingHistory.SequenceEqual(existingHistory))
        {
            throw new InvalidOperationException(
                "Decision idempotency history is append-only and may only change at the atomic decision submission boundary.");
        }
        ValidateDecisionRetryTransition(existing, snapshot, existingHistory);

        return snapshot with
        {
            Idempotency = existing.Idempotency,
            DecisionIdempotency = existing.DecisionIdempotency
        };
    }

    private async Task<IReadOnlyList<AgentJobSnapshot>> LoadCoreAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(StoragePath)) return [];

        var snapshots = new List<AgentJobSnapshot>();
        foreach (var file in Directory.EnumerateFiles(StoragePath, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(file);
            try
            {
                var json = await File.ReadAllTextAsync(file, cancellationToken);
                // Inspect ignored extension objects and array members as well as typed members.
                // Document names are decoded ordinally; restore options also reject mapped casing aliases.
                using var document = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    AllowDuplicateProperties = false,
                    MaxDepth = RestoreJsonOptions.MaxDepth
                });
                var snapshot = document.RootElement.Deserialize<AgentJobSnapshot>(RestoreJsonOptions)
                    ?? throw new JsonException("The persisted snapshot is empty.");
                if (snapshot.Job is null)
                    throw new JsonException("The persisted snapshot does not contain a job.");

                snapshot = snapshot with { Events = snapshot.Events ?? [] };
                var expectedFileName = $"{snapshot.Job.JobId:N}.json";
                if (!string.Equals(fileName, expectedFileName, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Persisted job file name '{fileName}' does not match its job identifier.");
                }

                ValidatePersistedSnapshot(snapshot);
                snapshots.Add(snapshot);
            }
            catch (JsonException)
            {
                // Parser diagnostics may contain persisted property names or payload fragments.
                _logger.LogError(
                    "Persisted agent job file {FileName} could not be loaded safely.",
                    fileName);
                throw new InvalidOperationException(
                    $"Invalid persisted job file '{fileName}' prevents safe startup.");
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _logger.LogError(
                    exception,
                    "Persisted agent job file {FileName} could not be loaded safely.",
                    fileName);
                throw new InvalidOperationException(
                    $"Invalid persisted job file '{fileName}' prevents safe startup.",
                    exception);
            }
        }

        ValidatePersistedTopology(snapshots);
        return snapshots;
    }

    private async Task SaveCoreAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(StoragePath);
        var path = GetSnapshotPath(snapshot.Job.JobId);
        var temporaryPath = path + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(snapshot, _jsonOptions);
            await File.WriteAllTextAsync(temporaryPath, json, cancellationToken);
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private string GetSnapshotPath(Guid jobId) => Path.Combine(StoragePath, $"{jobId:N}.json");

    private static AgentJobSnapshot? FindExistingSuccessor(
        IReadOnlyList<AgentJobSnapshot> snapshots,
        Guid? parentJobId)
    {
        if (parentJobId is null) return null;

        var matches = snapshots
            .Where(candidate => candidate.Job.ParentJobId == parentJobId)
            .ToArray();
        if (matches.Length > 1)
        {
            throw new InvalidOperationException(
                "Persisted retry lineage contains multiple direct successors and requires repair.");
        }

        return matches.Length == 1 ? matches[0] : null;
    }

    private static void ValidateCandidateParentTopology(
        IReadOnlyList<AgentJobSnapshot> snapshots,
        AgentJobSnapshot snapshot)
    {
        if (snapshot.Job.ParentJobId is not { } parentJobId) return;

        var parent = snapshots.SingleOrDefault(candidate => candidate.Job.JobId == parentJobId)
            ?? throw new InvalidOperationException(
                $"Retry parent {parentJobId} does not exist in durable storage.");
        if (!parent.Job.IsTerminal)
            throw new InvalidOperationException("A retry parent must be terminal before creating its successor.");

        var expectedAttempt = (long)parent.Job.Attempt + 1;
        if (snapshot.Job.Attempt != expectedAttempt)
        {
            throw new InvalidOperationException(
                $"Retry successor attempt must be exactly parent attempt plus one ({expectedAttempt}).");
        }
    }

    private static void ValidatePersistedTopology(IReadOnlyList<AgentJobSnapshot> snapshots)
    {
        var jobs = new Dictionary<Guid, AgentJobSnapshot>();
        var idempotencyOwners = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var decisionIdempotencyOwners = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
        {
            ValidatePersistedSnapshot(snapshot);
            if (!jobs.TryAdd(snapshot.Job.JobId, snapshot))
            {
                throw new InvalidOperationException(
                    $"Persisted agent jobs contain duplicate job identifier {snapshot.Job.JobId}.");
            }

            if (snapshot.Idempotency is { } idempotency &&
                !idempotencyOwners.TryAdd(idempotency.KeyHash, snapshot.Job.JobId))
            {
                throw new InvalidOperationException(
                    $"Idempotency digest {idempotency.KeyHash} is associated with multiple persisted jobs.");
            }

            if (snapshot.DecisionIdempotency is { } decisionIdempotency &&
                !decisionIdempotencyOwners.TryAdd(decisionIdempotency.KeyHash, snapshot.Job.JobId))
            {
                throw new InvalidOperationException(
                    $"Decision idempotency digest {decisionIdempotency.KeyHash} is associated with multiple persisted jobs.");
            }
        }

        var successors = new Dictionary<Guid, Guid>();
        foreach (var snapshot in snapshots)
        {
            if (snapshot.Job.ParentJobId is not { } parentJobId)
            {
                if (snapshot.Job.Attempt != 1)
                {
                    throw new InvalidOperationException(
                        $"Persisted root job {snapshot.Job.JobId} must have attempt one.");
                }
                continue;
            }

            if (!jobs.TryGetValue(parentJobId, out var parent))
            {
                throw new InvalidOperationException(
                    $"Persisted retry parent {parentJobId} for job {snapshot.Job.JobId} does not exist.");
            }
            if (!parent.Job.IsTerminal)
            {
                throw new InvalidOperationException(
                    $"Persisted retry parent {parentJobId} for job {snapshot.Job.JobId} must be terminal.");
            }

            var expectedAttempt = (long)parent.Job.Attempt + 1;
            if (snapshot.Job.Attempt != expectedAttempt)
            {
                throw new InvalidOperationException(
                    $"Persisted retry job {snapshot.Job.JobId} attempt must be exactly parent attempt plus one ({expectedAttempt}).");
            }

            if (!successors.TryAdd(parentJobId, snapshot.Job.JobId))
            {
                throw new InvalidOperationException(
                    $"Persisted retry parent {parentJobId} has multiple direct successors and requires repair.");
            }
        }
    }

    private static void ValidateSnapshotLineage(AgentJobSnapshot snapshot)
    {
        if (snapshot.Job is null)
            throw new ArgumentException("A job snapshot must contain a job.", nameof(snapshot));
        if (snapshot.Job.JobId == Guid.Empty)
            throw new ArgumentException("A job snapshot must have a non-empty job identifier.", nameof(snapshot));
        if (snapshot.Job.ParentJobId == Guid.Empty)
            throw new ArgumentException("A retry parent identifier cannot be empty.", nameof(snapshot));
        if (snapshot.Job.ParentJobId == snapshot.Job.JobId)
            throw new ArgumentException("A job cannot be its own retry parent.", nameof(snapshot));
        if (snapshot.Job.Attempt <= 0)
            throw new ArgumentException("A job attempt must be positive.", nameof(snapshot));
        if (snapshot.Job.ParentJobId is null && snapshot.Job.Attempt != 1)
            throw new ArgumentException("A root job attempt must be one.", nameof(snapshot));
        if (snapshot.Job.ParentJobId is not null && snapshot.Job.Attempt <= 1)
            throw new ArgumentException("A retry successor attempt must be greater than one.", nameof(snapshot));
    }

    private static void ValidatePersistedSnapshot(AgentJobSnapshot snapshot)
    {
        try
        {
            ValidateSnapshotLineage(snapshot);
            ValidateIdempotency(snapshot.Idempotency);
            ValidateDecisionIdempotency(snapshot.DecisionIdempotency);
            ValidateDecisionHistory(snapshot);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException(
                "Persisted agent job metadata is invalid and requires repair: " + exception.Message,
                exception);
        }
    }

    private static void ValidateIdempotency(AgentJobIdempotency? idempotency)
    {
        if (idempotency is null) return;
        if (!IsSha256Hex(idempotency.KeyHash) || !IsSha256Hex(idempotency.RequestHash))
            throw new ArgumentException("Idempotency metadata must contain lowercase SHA-256 hex digests.", nameof(idempotency));
    }

    private static void ValidateDecisionIdempotency(AgentJobDecisionIdempotency? idempotency)
    {
        if (idempotency is null) return;
        if (!IsSha256Hex(idempotency.KeyHash) || !IsSha256Hex(idempotency.RequestHash))
        {
            throw new ArgumentException(
                "Decision idempotency metadata must contain lowercase SHA-256 hex digests.",
                nameof(idempotency));
        }
    }

    private static void ValidateDecisionHistory(AgentJobSnapshot snapshot)
    {
        var checkpoint = snapshot.Job.Result?.Approval;
        var history = checkpoint?.DecisionIdempotencyHistory ?? [];
        if (checkpoint is not null && checkpoint.DecisionRetryGeneration < 0)
            throw new ArgumentException("Decision retry generation cannot be negative.", nameof(snapshot));
        if (history.Count == 0)
            return;
        if (snapshot.DecisionIdempotency is null)
            throw new ArgumentException("Decision history requires current idempotency metadata.", nameof(snapshot));

        for (var index = 0; index < history.Count; index++)
        {
            var entry = history[index];
            if (entry.RetryGeneration != index ||
                !IsSha256Hex(entry.KeyHash) ||
                !IsSha256Hex(entry.RequestHash) ||
                entry.DecisionOperationId == Guid.Empty)
            {
                throw new ArgumentException(
                    "Decision history must be contiguous and contain valid digests and operation identifiers.",
                    nameof(snapshot));
            }
        }

        var latest = history[^1];
        if (!DecisionIdentityEquals(latest, snapshot.DecisionIdempotency) ||
            checkpoint!.DecisionRetryGeneration < latest.RetryGeneration ||
            checkpoint.DecisionRetryGeneration > latest.RetryGeneration + 1 ||
            (checkpoint.DecisionRetryGeneration == latest.RetryGeneration + 1 &&
             snapshot.Job.Status != AgentJobStatus.AwaitingApproval))
        {
            throw new ArgumentException(
                "Decision history does not match the current retry generation and idempotency metadata.",
                nameof(snapshot));
        }
    }

    private static void ValidateDecisionRetryTransition(
        AgentJobSnapshot existing,
        AgentJobSnapshot incoming,
        IReadOnlyList<ApprovalDecisionIdempotencyEntry> history)
    {
        var before = existing.Job.Result?.Approval?.DecisionRetryGeneration ?? 0;
        var after = incoming.Job.Result?.Approval?.DecisionRetryGeneration ?? 0;
        if (after == before)
            return;
        if (history.Count == 0 ||
            before == int.MaxValue ||
            after != before + 1 ||
            existing.Job.Status is not (AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting) ||
            incoming.Job.Status != AgentJobStatus.AwaitingApproval ||
            incoming.Job.Result?.Approval?.DecisionOperationId is not null)
        {
            throw new InvalidOperationException(
                "Decision retry generation may advance only during a persisted safe-to-retry reset.");
        }
    }

    private static bool IsSha256Hex(string value) =>
        value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static JsonSerializerOptions CreateJsonOptions() => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
}

