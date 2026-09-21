using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// Process-local implementation used by local development and deterministic tests. It enforces the
/// same immutable baseline and monotonic fencing rules as the SQL store, but does not survive restart.
/// </summary>
public sealed class LocalDeveloperSessionCheckpointStore : IDeveloperSessionCheckpointStore, IDeveloperSessionStepStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DeveloperSessionCheckpointSnapshot> _sessions = [];
    private readonly Dictionary<Guid, SortedDictionary<int, DeveloperSessionStepSnapshot>> _steps = [];

    public bool IsDurabilityEnabled => true;

    public Task<DeveloperSessionCheckpointSnapshot?> GetExistingAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateIdentity(sessionId, sessionGeneration);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var existing))
                return Task.FromResult<DeveloperSessionCheckpointSnapshot?>(null);
            if (existing.Definition.SessionGeneration != sessionGeneration)
                throw new DeveloperSessionCheckpointException(
                    "Developer session generation conflicts with the durable checkpoint.");
            ValidateLeaseIdentity(lease, existing.Definition);
            var acquired = Acquire(existing, lease);
            ValidateCompletionCoupling(acquired);
            _sessions[sessionId] = acquired;
            return Task.FromResult<DeveloperSessionCheckpointSnapshot?>(acquired);
        }
    }

    public Task<DeveloperSessionCheckpointSnapshot> GetOrCreateAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionCheckpointDefinition definition,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateDefinition(definition);
        ValidateLeaseIdentity(lease, definition);

        lock (_gate)
        {
            if (_sessions.TryGetValue(definition.SessionId, out var existing))
            {
                ValidateStableDefinition(existing.Definition, definition);
                if (!IsTerminal(existing.State) &&
                    !string.Equals(
                        existing.Definition.ParentBaselineFingerprint,
                        definition.ParentBaselineFingerprint,
                        StringComparison.Ordinal))
                    throw new DeveloperSessionBaselineDriftException(
                        existing.Definition.ParentBaselineFingerprint,
                        definition.ParentBaselineFingerprint);

                var acquired = Acquire(existing, lease);
                ValidateCompletionCoupling(acquired);
                _sessions[definition.SessionId] = acquired;
                return Task.FromResult(acquired);
            }

            var now = DateTimeOffset.UtcNow;
            var created = new DeveloperSessionCheckpointSnapshot
            {
                Definition = definition,
                State = DeveloperSessionCheckpointState.Prepared,
                LastLeaseOwner = NormalizeOwner(lease.LeaseOwner),
                LastFencingToken = ValidateFence(lease.FencingToken),
                CreatedAt = now,
                UpdatedAt = now
            };
            _sessions.Add(definition.SessionId, created);
            return Task.FromResult(created);
        }
    }

    public Task<DeveloperSessionCheckpointSnapshot> MarkMaterializedAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, sessionId, sessionGeneration, cancellationToken, snapshot =>
        {
            if (snapshot.State == DeveloperSessionCheckpointState.ManualRecovery)
                throw InvalidTransition(snapshot.State, DeveloperSessionCheckpointState.Materialized);
            if (snapshot.State == DeveloperSessionCheckpointState.Completed)
                return snapshot;
            if (snapshot.State is not (DeveloperSessionCheckpointState.Prepared or
                DeveloperSessionCheckpointState.Materialized))
                throw InvalidTransition(snapshot.State, DeveloperSessionCheckpointState.Materialized);
            return snapshot with { State = DeveloperSessionCheckpointState.Materialized };
        });

    public Task<DeveloperSessionCheckpointSnapshot> MarkCompletedAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        DeveloperSessionCompletionArtifact artifact,
        CancellationToken cancellationToken = default)
    {
        DeveloperSessionCompletionArtifactProtocol.Validate(artifact);
        return MutateAsync(lease, sessionId, sessionGeneration, cancellationToken, snapshot =>
        {
            if (snapshot.State == DeveloperSessionCheckpointState.Completed)
            {
                EnsureSameArtifact(snapshot.CompletionArtifact, artifact);
                return snapshot;
            }
            if (snapshot.State != DeveloperSessionCheckpointState.Materialized)
                throw InvalidTransition(snapshot.State, DeveloperSessionCheckpointState.Completed);
            if (snapshot.CompletionArtifact is not null)
                throw new DeveloperSessionCompletionArtifactIntegrityException(
                    "A non-completed Developer session already contains a completion artifact.");
            return snapshot with
            {
                State = DeveloperSessionCheckpointState.Completed,
                CompletionArtifact = artifact
            };
        });
    }

    public Task<DeveloperSessionCheckpointSnapshot> MarkAbortedAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        string reasonCode,
        CancellationToken cancellationToken = default)
    {
        reasonCode = ValidateReason(reasonCode);
        return MutateAsync(lease, sessionId, sessionGeneration, cancellationToken, snapshot =>
        {
            if (snapshot.State == DeveloperSessionCheckpointState.Aborted) return snapshot;
            if (snapshot.State != DeveloperSessionCheckpointState.Materialized)
                throw InvalidTransition(snapshot.State, DeveloperSessionCheckpointState.Aborted);
            return snapshot with
            {
                State = DeveloperSessionCheckpointState.Aborted,
                TerminationReason = reasonCode
            };
        });
    }

    public Task<DeveloperSessionCheckpointSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        string reasonCode,
        CancellationToken cancellationToken = default)
    {
        reasonCode = ValidateReason(reasonCode);
        return MutateAsync(lease, sessionId, sessionGeneration, cancellationToken, snapshot =>
        {
            if (snapshot.State is DeveloperSessionCheckpointState.Completed or
                DeveloperSessionCheckpointState.Aborted)
                throw InvalidTransition(snapshot.State, DeveloperSessionCheckpointState.ManualRecovery);
            return snapshot.State == DeveloperSessionCheckpointState.ManualRecovery
                ? snapshot
                : snapshot with
                {
                    State = DeveloperSessionCheckpointState.ManualRecovery,
                    ManualRecoveryReason = reasonCode
                };
        });
    }

    public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> GetStepsAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateIdentity(sessionId, sessionGeneration);
        lock (_gate)
        {
            AcquireStepSession(lease, sessionId, sessionGeneration);
            if (!_steps.TryGetValue(sessionId, out var steps))
                return Task.FromResult<IReadOnlyList<DeveloperSessionStepSnapshot>>([]);

            ValidateStepSequence(steps.Values);
            return Task.FromResult<IReadOnlyList<DeveloperSessionStepSnapshot>>(steps.Values.ToArray());
        }
    }

    public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionStepDefinition definition,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateStepDefinition(definition);
        lock (_gate)
        {
            AcquireStepSession(lease, definition.SessionId, definition.SessionGeneration);
            if (!_steps.TryGetValue(definition.SessionId, out var steps))
            {
                steps = [];
                _steps.Add(definition.SessionId, steps);
            }

            if (steps.TryGetValue(definition.RoundNo, out var existing))
            {
                if (existing.Definition != definition)
                    throw new DeveloperSessionStepIntegrityException(
                        $"Developer session step {definition.RoundNo} was prepared with conflicting input.");
                return Task.FromResult(Acquire(existing, lease, steps));
            }

            var expectedRound = steps.Count + 1;
            if (definition.RoundNo != expectedRound ||
                (steps.Count > 0 && steps.Values.Last().State != DeveloperSessionStepState.Completed))
                throw new DeveloperSessionStepIntegrityException(
                    $"Developer session step {definition.RoundNo} is not the next contiguous round {expectedRound}.");

            var now = DateTimeOffset.UtcNow;
            var prepared = new DeveloperSessionStepSnapshot
            {
                Definition = definition,
                State = DeveloperSessionStepState.Prepared,
                LastLeaseOwner = NormalizeOwner(lease.LeaseOwner),
                LastFencingToken = ValidateFence(lease.FencingToken),
                CreatedAt = now,
                UpdatedAt = now
            };
            steps.Add(definition.RoundNo, prepared);
            return Task.FromResult(prepared);
        }
    }

    public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionStepCompletion completion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateStepCompletion(completion);
        lock (_gate)
        {
            AcquireStepSession(lease, completion.SessionId, completion.SessionGeneration);
            if (!_steps.TryGetValue(completion.SessionId, out var steps) ||
                !steps.TryGetValue(completion.RoundNo, out var existing))
                throw new DeveloperSessionStepIntegrityException(
                    $"Developer session step {completion.RoundNo} was not prepared before completion.");
            if (existing.Definition.SchemaVersion != completion.SchemaVersion)
                throw new DeveloperSessionStepIntegrityException(
                    $"Developer session step {completion.RoundNo} schema changed between prepare and complete.");

            if (existing.State == DeveloperSessionStepState.Completed)
            {
                if (existing.Completion != completion)
                    throw new DeveloperSessionStepIntegrityException(
                        $"Developer session step {completion.RoundNo} was completed with conflicting output.");
                return Task.FromResult(Acquire(existing, lease, steps));
            }

            var previous = completion.RoundNo == 1
                ? null
                : steps.GetValueOrDefault(completion.RoundNo - 1)?.Completion;
            if (completion.RoundNo > 1 && previous is null)
                throw new DeveloperSessionStepIntegrityException(
                    $"Developer session step {completion.RoundNo - 1} is not completed.");
            ValidateCompletionProgress(previous, completion);

            var now = DateTimeOffset.UtcNow;
            var completed = existing with
            {
                State = DeveloperSessionStepState.Completed,
                Completion = completion,
                LastLeaseOwner = NormalizeOwner(lease.LeaseOwner),
                LastFencingToken = ValidateFence(lease.FencingToken),
                UpdatedAt = now,
                CompletedAt = now
            };
            steps[completion.RoundNo] = completed;
            return Task.FromResult(completed);
        }
    }

    private DeveloperSessionCheckpointSnapshot AcquireStepSession(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration)
    {
        if (!_sessions.TryGetValue(sessionId, out var checkpoint))
            throw new DeveloperSessionStepException(
                $"Developer session checkpoint {sessionId:D} does not exist.");
        if (checkpoint.Definition.SessionGeneration != sessionGeneration)
            throw new DeveloperSessionStepIntegrityException(
                "Developer session generation conflicts with the step journal.");
        ValidateLeaseIdentity(lease, checkpoint.Definition);
        var acquired = Acquire(checkpoint, lease);
        if (acquired.State != DeveloperSessionCheckpointState.Materialized)
            throw new DeveloperSessionStepException(
                $"Developer session steps cannot be accessed while checkpoint state is {acquired.State}.");
        _sessions[sessionId] = acquired;
        return acquired;
    }

    private static DeveloperSessionStepSnapshot Acquire(
        DeveloperSessionStepSnapshot snapshot,
        AgentJournalExecutionLease lease,
        IDictionary<int, DeveloperSessionStepSnapshot> steps)
    {
        var owner = NormalizeOwner(lease.LeaseOwner);
        var fence = ValidateFence(lease.FencingToken);
        if (fence < snapshot.LastFencingToken ||
            (fence == snapshot.LastFencingToken &&
             !string.Equals(owner, snapshot.LastLeaseOwner, StringComparison.Ordinal)))
            throw new DeveloperSessionStepConcurrencyException(
                $"Developer session step rejected stale lease fence {fence}; " +
                $"current fence is {snapshot.LastFencingToken}.");
        var acquired = snapshot with
        {
            LastLeaseOwner = owner,
            LastFencingToken = fence,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        steps[snapshot.Definition.RoundNo] = acquired;
        return acquired;
    }

    private static void ValidateStepSequence(IEnumerable<DeveloperSessionStepSnapshot> snapshots)
    {
        var expectedRound = 1;
        var preparedSeen = false;
        foreach (var snapshot in snapshots)
        {
            if (snapshot.Definition.RoundNo != expectedRound++)
                throw new DeveloperSessionStepIntegrityException(
                    "Developer session step journal contains a non-contiguous round sequence.");
            if (snapshot.State is not DeveloperSessionStepState.Prepared and not DeveloperSessionStepState.Completed)
                throw new DeveloperSessionStepIntegrityException(
                    $"Unsupported Developer session step state value {(byte)snapshot.State}.");
            if (preparedSeen ||
                (snapshot.State == DeveloperSessionStepState.Prepared &&
                 snapshot.Definition.RoundNo != expectedRound - 1))
                throw new DeveloperSessionStepIntegrityException(
                    "Developer session step journal contains an invalid prepared-step position.");
            preparedSeen = snapshot.State == DeveloperSessionStepState.Prepared;
            if ((snapshot.State == DeveloperSessionStepState.Completed) != (snapshot.Completion is not null))
                throw new DeveloperSessionStepIntegrityException(
                    "Developer session step state and completion payload disagree.");
        }
    }

    private static void ValidateStepDefinition(DeveloperSessionStepDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ValidateIdentity(definition.SessionId, definition.SessionGeneration);
        if (definition.RoundNo <= 0)
            throw new ArgumentOutOfRangeException(nameof(definition), "Round number must be positive.");
        if (definition.SchemaVersion != DeveloperSessionStepPayloadLimits.CurrentSchemaVersion)
            throw new DeveloperSessionStepIntegrityException("Unsupported Developer session step schema version.");
        ValidatePayload(
            definition.PromptPayload,
            definition.PromptHash,
            DeveloperSessionStepPayloadLimits.MaximumPromptCharacters,
            nameof(definition.PromptPayload));
    }

    private static void ValidateStepCompletion(DeveloperSessionStepCompletion completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        ValidateIdentity(completion.SessionId, completion.SessionGeneration);
        if (completion.RoundNo <= 0)
            throw new ArgumentOutOfRangeException(nameof(completion), "Round number must be positive.");
        if (completion.SchemaVersion != DeveloperSessionStepPayloadLimits.CurrentSchemaVersion)
            throw new DeveloperSessionStepIntegrityException("Unsupported Developer session step schema version.");
        ArgumentException.ThrowIfNullOrWhiteSpace(completion.ActionType);
        if (completion.ActionType.Length > DeveloperSessionStepPayloadLimits.MaximumActionTypeCharacters)
            throw new DeveloperSessionStepIntegrityException("Developer action type exceeds the durable limit.");
        DeveloperSessionStepPayloadLimits.ValidateWellFormedUtf16(
            completion.ActionType,
            nameof(completion.ActionType));
        ValidatePayload(
            completion.ActionPayload,
            completion.ActionHash,
            DeveloperSessionStepPayloadLimits.MaximumActionCharacters,
            nameof(completion.ActionPayload));
        ValidatePayload(
            completion.ObservationPayload,
            completion.ObservationHash,
            DeveloperSessionStepPayloadLimits.MaximumObservationCharacters,
            nameof(completion.ObservationPayload));
        if (completion.LlmCalls < 0 || completion.ReadFiles < 0 || completion.Searches < 0 ||
            completion.Writes < 0 || completion.Builds < 0 || completion.Tests < 0 ||
            completion.TeamMessages < 0 || completion.RepeatedActionCount < 0 ||
            completion.NoProgressCount < 0)
            throw new DeveloperSessionStepIntegrityException("Developer session step counters cannot be negative.");
    }

    private static void ValidateCompletionProgress(
        DeveloperSessionStepCompletion? previous,
        DeveloperSessionStepCompletion current)
    {
        var priorLlmCalls = previous?.LlmCalls ?? 0;
        if (current.LlmCalls != priorLlmCalls + 1 || current.LlmCalls != current.RoundNo)
            throw new DeveloperSessionStepIntegrityException(
                "Developer LLM-call cursor is not contiguous with the round sequence.");

        var priorCounters = new[]
        {
            previous?.ReadFiles ?? 0,
            previous?.Searches ?? 0,
            previous?.Writes ?? 0,
            previous?.Builds ?? 0,
            previous?.Tests ?? 0,
            previous?.TeamMessages ?? 0
        };
        var currentCounters = new[]
        {
            current.ReadFiles,
            current.Searches,
            current.Writes,
            current.Builds,
            current.Tests,
            current.TeamMessages
        };
        var expectedDeltaIndex = current.ActionCounted ? CounterIndex(current.ActionType) : -1;
        for (var index = 0; index < currentCounters.Length; index++)
        {
            var expected = priorCounters[index] + (index == expectedDeltaIndex ? 1 : 0);
            if (currentCounters[index] != expected)
                throw new DeveloperSessionStepIntegrityException(
                    "Developer budget counters do not match the accepted action.");
        }

        var expectedRepeated = previous is not null &&
            string.Equals(previous.ActionHash, current.ActionHash, StringComparison.Ordinal)
                ? previous.RepeatedActionCount + 1
                : 0;
        if (current.RepeatedActionCount != expectedRepeated)
            throw new DeveloperSessionStepIntegrityException(
                "Developer repeated-action cursor does not match the action hash sequence.");
        var previousNoProgress = previous?.NoProgressCount ?? 0;
        if (current.NoProgressCount != 0 && current.NoProgressCount != previousNoProgress + 1)
            throw new DeveloperSessionStepIntegrityException(
                "Developer no-progress cursor is not monotonic.");
        if (previous?.HasChanges == true && !current.HasChanges)
            throw new DeveloperSessionStepIntegrityException(
                "Developer HasChanges cursor cannot move backwards.");
    }

    private static int CounterIndex(string actionType) => actionType switch
    {
        nameof(CodingAgent.Domain.Models.ReadFileAction) or
            nameof(CodingAgent.Domain.Models.ReadFileRangeAction) => 0,
        nameof(CodingAgent.Domain.Models.SearchTextAction) or
            nameof(CodingAgent.Domain.Models.ListFilesAction) or
            nameof(CodingAgent.Domain.Models.FindSymbolAction) or
            nameof(CodingAgent.Domain.Models.FindReferencesAction) or
            nameof(CodingAgent.Domain.Models.InspectProjectAction) => 1,
        nameof(CodingAgent.Domain.Models.ApplyTextEditsAction) => 2,
        nameof(CodingAgent.Domain.Models.BuildAction) => 3,
        nameof(CodingAgent.Domain.Models.TestAction) => 4,
        nameof(CodingAgent.Domain.Models.ReadTeamMessagesAction) or
            nameof(CodingAgent.Domain.Models.SendTeamMessageAction) => 5,
        _ => throw new DeveloperSessionStepIntegrityException(
            "A counted Developer action does not map to a durable budget counter.")
    };

    private static void ValidatePayload(string payload, string expectedHash, int maximumCharacters, string name)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length > maximumCharacters)
            throw new DeveloperSessionStepIntegrityException(
                $"{name} exceeds the durable payload limit of {maximumCharacters} characters.");
        DeveloperSessionStepPayloadLimits.ValidateWellFormedUtf16(payload, name);
        ValidateHash(expectedHash, name + "Hash");
        var actualHash = DeveloperSessionStepPayloadLimits.ComputeSha256(payload);
        if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
            throw new DeveloperSessionStepIntegrityException($"{name} hash does not match its payload.");
    }
    private Task<DeveloperSessionCheckpointSnapshot> MutateAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken,
        Func<DeveloperSessionCheckpointSnapshot, DeveloperSessionCheckpointSnapshot> mutation)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateIdentity(sessionId, sessionGeneration);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var existing))
                throw new DeveloperSessionCheckpointException(
                    $"Developer session checkpoint {sessionId:D} does not exist.");
            if (existing.Definition.SessionGeneration != sessionGeneration)
                throw new DeveloperSessionCheckpointException(
                    "Developer session generation conflicts with the durable checkpoint.");
            ValidateLeaseIdentity(lease, existing.Definition);
            var acquired = Acquire(existing, lease);
            var updated = mutation(acquired) with
            {
                LastLeaseOwner = NormalizeOwner(lease.LeaseOwner),
                LastFencingToken = ValidateFence(lease.FencingToken),
                UpdatedAt = DateTimeOffset.UtcNow
            };
            ValidateCompletionCoupling(updated);
            _sessions[sessionId] = updated;
            return Task.FromResult(updated);
        }
    }

    private static void ValidateCompletionCoupling(DeveloperSessionCheckpointSnapshot snapshot)
    {
        if (snapshot.State == DeveloperSessionCheckpointState.Completed)
        {
            if (snapshot.CompletionArtifact is null)
                throw new DeveloperSessionCompletionArtifactIntegrityException(
                    "Completed Developer session is missing its immutable patch artifact.");
            DeveloperSessionCompletionArtifactProtocol.Validate(snapshot.CompletionArtifact);
        }
        else if (snapshot.CompletionArtifact is not null)
        {
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Non-completed Developer session contains an unexpected patch artifact.");
        }
    }

    private static void EnsureSameArtifact(
        DeveloperSessionCompletionArtifact? existing,
        DeveloperSessionCompletionArtifact proposed)
    {
        if (existing is null)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Completed Developer session is missing its immutable patch artifact.");
        DeveloperSessionCompletionArtifactProtocol.Validate(existing);
        if (existing.SchemaVersion != proposed.SchemaVersion ||
            !string.Equals(existing.PatchHash, proposed.PatchHash, StringComparison.Ordinal) ||
            !string.Equals(existing.PatchPayload, proposed.PatchPayload, StringComparison.Ordinal))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer session completion conflicts with the first committed patch artifact.");
    }

    private static DeveloperSessionCheckpointSnapshot Acquire(
        DeveloperSessionCheckpointSnapshot snapshot,
        AgentJournalExecutionLease lease)
    {
        var owner = NormalizeOwner(lease.LeaseOwner);
        var fence = ValidateFence(lease.FencingToken);
        if (fence < snapshot.LastFencingToken ||
            (fence == snapshot.LastFencingToken &&
             !string.Equals(owner, snapshot.LastLeaseOwner, StringComparison.Ordinal)))
            throw new DeveloperSessionCheckpointConcurrencyException(
                $"Developer session checkpoint rejected stale lease fence {fence}; " +
                $"current fence is {snapshot.LastFencingToken}.");
        return snapshot with
        {
            LastLeaseOwner = owner,
            LastFencingToken = fence,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private static void ValidateStableDefinition(
        DeveloperSessionCheckpointDefinition existing,
        DeveloperSessionCheckpointDefinition proposed)
    {
        if (existing.JobId != proposed.JobId || existing.RunId != proposed.RunId ||
            existing.RunAttemptId != proposed.RunAttemptId || existing.AttemptNo != proposed.AttemptNo ||
            existing.SessionGeneration != proposed.SessionGeneration ||
            existing.ParentWorkspaceId != proposed.ParentWorkspaceId ||
            existing.ParentWorkspaceGeneration != proposed.ParentWorkspaceGeneration ||
            existing.FingerprintSchemaVersion != proposed.FingerprintSchemaVersion ||
            !string.Equals(existing.NodeKeyHash, proposed.NodeKeyHash, StringComparison.Ordinal))
            throw new DeveloperSessionCheckpointException(
                "Proposed Developer session definition conflicts with the durable checkpoint.");
        DeveloperToolSessionContractProtocol.EnsureExactMatch(
            existing.ToolSessionContract,
            proposed.ToolSessionContract ?? DeveloperToolSessionContractProtocol.Current);
    }

    private static void ValidateLeaseIdentity(
        AgentJournalExecutionLease lease,
        DeveloperSessionCheckpointDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId != definition.JobId || lease.RunId != definition.RunId ||
            lease.RunAttemptId != definition.RunAttemptId || lease.AttemptNo != definition.AttemptNo)
            throw new DeveloperSessionCheckpointConcurrencyException(
                "Developer session checkpoint lease identity does not match the run attempt.");
        NormalizeOwner(lease.LeaseOwner);
        ValidateFence(lease.FencingToken);
    }

    private static void ValidateDefinition(DeveloperSessionCheckpointDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.JobId == Guid.Empty || definition.RunId == Guid.Empty ||
            definition.RunAttemptId == Guid.Empty || definition.SessionId == Guid.Empty ||
            definition.SessionGeneration == Guid.Empty || definition.ParentWorkspaceId == Guid.Empty ||
            definition.ParentWorkspaceGeneration == Guid.Empty)
            throw new ArgumentException(
                "Developer session checkpoint identities cannot be empty.",
                nameof(definition));
        if (definition.AttemptNo <= 0)
            throw new ArgumentOutOfRangeException(nameof(definition), "Attempt number must be positive.");
        if (definition.FingerprintSchemaVersion <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(definition),
                "Fingerprint schema version must be positive.");
        ValidateHash(definition.NodeKeyHash, nameof(definition.NodeKeyHash));
        ValidateHash(
            definition.ParentBaselineFingerprint,
            nameof(definition.ParentBaselineFingerprint));
        DeveloperToolSessionContractProtocol.EnsureExactMatch(
            definition.ToolSessionContract,
            DeveloperToolSessionContractProtocol.Current);
    }

    private static void ValidateIdentity(Guid sessionId, Guid generation)
    {
        if (sessionId == Guid.Empty || generation == Guid.Empty)
            throw new ArgumentException("Developer session identity cannot be empty.");
    }

    private static string ValidateHash(string? value, string parameterName)
    {
        if (value is null || value.Length != 64 || value.Any(character => !char.IsAsciiHexDigit(character)) ||
            !string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal))
            throw new ArgumentException(
                "Hash must be a lowercase 64-character hexadecimal SHA-256 value.",
                parameterName);
        return value;
    }

    private static string ValidateReason(string reasonCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        var normalized = reasonCode.Trim();
        if (normalized.Length > 128)
            throw new ArgumentOutOfRangeException(nameof(reasonCode), "Reason code is too long.");
        return normalized;
    }

    private static string NormalizeOwner(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var normalized = owner.Trim();
        if (normalized.Length > 200)
            throw new ArgumentOutOfRangeException(nameof(owner), "Lease owner is too long.");
        return normalized;
    }

    private static long ValidateFence(long fencingToken) => fencingToken > 0
        ? fencingToken
        : throw new ArgumentOutOfRangeException(
            nameof(fencingToken),
            "Fencing token must be positive.");

    private static bool IsTerminal(DeveloperSessionCheckpointState state) =>
        state is DeveloperSessionCheckpointState.Completed or DeveloperSessionCheckpointState.Aborted;

    private static DeveloperSessionCheckpointException InvalidTransition(
        DeveloperSessionCheckpointState current,
        DeveloperSessionCheckpointState target) =>
        new($"Developer session checkpoint cannot transition from {current} to {target}.");
}


