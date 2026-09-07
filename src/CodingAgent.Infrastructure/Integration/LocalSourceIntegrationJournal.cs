using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Infrastructure.Integration;

/// <summary>
/// Process-local implementation of the durable source-integration contract. It is intended for
/// deterministic tests and single-process development: it enforces production-compatible identity,
/// payload, state-machine, and fencing rules but does not survive process restart.
/// </summary>
public sealed class LocalSourceIntegrationJournal : ISourceIntegrationJournal
{
    private readonly object _gate = new();
    private readonly Dictionary<(Guid RunAttemptId, Guid SourceId), SourceIntegrationSnapshot> _byIdentity = [];

    public bool IsDurable => false;

    public Task<SourceIntegrationSnapshot> GetOrCreateAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationDefinition definition,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateDefinition(definition);
        ValidateLease(lease, definition);

        lock (_gate)
        {
            var identity = CreateIdentity(definition);
            if (_byIdentity.TryGetValue(identity, out var existing))
            {
                ValidateStableDefinition(existing.Definition, definition);
                var acquired = AcquireCore(existing, lease);
                _byIdentity[identity] = acquired;
                return Task.FromResult(acquired);
            }

            var now = DateTimeOffset.UtcNow;
            var created = new SourceIntegrationSnapshot
            {
                Definition = definition,
                State = SourceIntegrationState.Prepared,
                LastLease = lease,
                Revision = 1,
                CreatedAt = now,
                UpdatedAt = now
            };
            _byIdentity.Add(identity, created);
            return Task.FromResult(created);
        }
    }

    public Task<SourceIntegrationSnapshot> AcquireAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationDefinition definition,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateDefinition(definition);
        ValidateLease(lease, definition);

        lock (_gate)
        {
            var existing = GetRequired(definition);
            ValidateStableDefinition(existing.Definition, definition);
            var acquired = AcquireCore(existing, lease);
            _byIdentity[CreateIdentity(definition)] = acquired;
            return Task.FromResult(acquired);
        }
    }

    public Task<SourceIntegrationSnapshot> TransitionAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationTransition transition,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateTransitionPayload(lease, transition);

        lock (_gate)
        {
            var snapshot = GetRequired(transition.Definition);
            ValidateStableDefinition(snapshot.Definition, transition.Definition);
            ValidateCurrentLease(snapshot, lease);

            if (snapshot.State == transition.TargetState)
            {
                if (snapshot.LastTransition == transition)
                    return Task.FromResult(snapshot);

                throw new SourceIntegrationDeterminismException(
                    "Source integration transition retry changed its durable payload.");
            }

            if (IsTerminal(snapshot.State) && transition.TargetState != SourceIntegrationState.ManualRecovery)
                throw InvalidTransition(snapshot.State, transition.TargetState, "Terminal states cannot transition.");
            if (snapshot.State != transition.ExpectedState)
            {
                throw InvalidTransition(
                    snapshot.State,
                    transition.TargetState,
                    $"Expected state {transition.ExpectedState} does not match the durable state.");
            }
            if (!IsAllowedTransition(snapshot.State, transition.TargetState, snapshot.Definition))
                throw InvalidTransition(snapshot.State, transition.TargetState, "The state-machine edge is not allowed.");

            var now = DateTimeOffset.UtcNow;
            var updated = snapshot with
            {
                State = transition.TargetState,
                LastLease = lease,
                LastTransition = transition,
                PatchAppliedTreeHash = transition.TargetState == SourceIntegrationState.PatchApplied
                    ? transition.ObservedTreeHash
                    : snapshot.PatchAppliedTreeHash,
                ValidationHash = transition.TargetState == SourceIntegrationState.Validated
                    ? transition.ValidationHash
                    : snapshot.ValidationHash,
                CommitSha = transition.TargetState is
                    SourceIntegrationState.RefUpdatePending or SourceIntegrationState.Committed
                    ? transition.CommitSha
                    : snapshot.CommitSha,
                RollbackTreeHash = transition.TargetState == SourceIntegrationState.RolledBack
                    ? transition.ObservedTreeHash
                    : snapshot.RollbackTreeHash,
                CompletionTreeHash = transition.TargetState == SourceIntegrationState.Completed
                    ? transition.ObservedTreeHash
                    : snapshot.CompletionTreeHash,
                ManualRecoveryReason = transition.TargetState == SourceIntegrationState.ManualRecovery
                    ? transition.ReasonCode
                    : snapshot.ManualRecoveryReason,
                ManualRecoveryObservedTreeHash = transition.TargetState == SourceIntegrationState.ManualRecovery
                    ? transition.ObservedTreeHash
                    : snapshot.ManualRecoveryObservedTreeHash,
                Revision = checked(snapshot.Revision + 1),
                UpdatedAt = now
            };
            _byIdentity[CreateIdentity(transition.Definition)] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<SourceIntegrationSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationTransition transition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transition);
        if (transition.TargetState != SourceIntegrationState.ManualRecovery)
        {
            throw new ArgumentException(
                "Manual-recovery transition must target ManualRecovery.",
                nameof(transition));
        }

        return TransitionAsync(lease, transition, cancellationToken);
    }

    private static (Guid RunAttemptId, Guid SourceId) CreateIdentity(SourceIntegrationDefinition definition) =>
        (definition.RunAttemptId, definition.SourceId);

    private SourceIntegrationSnapshot GetRequired(SourceIntegrationDefinition definition) =>
        _byIdentity.TryGetValue(CreateIdentity(definition), out var snapshot)
            ? snapshot
            : throw new SourceIntegrationJournalException(
                $"Source integration checkpoint for run attempt {definition.RunAttemptId:N} " +
                $"and source {definition.SourceId:N} was not found.");

    private static SourceIntegrationSnapshot AcquireCore(
        SourceIntegrationSnapshot snapshot,
        AgentJournalExecutionLease lease)
    {
        if (lease.FencingToken < snapshot.LastFencingToken)
            throw new SourceIntegrationConcurrencyException("Source integration rejected a stale fencing token.");

        if (lease.FencingToken == snapshot.LastFencingToken)
        {
            if (lease != snapshot.LastLease)
            {
                throw new SourceIntegrationConcurrencyException(
                    "Source integration rejected same-fence lease owner, identity, or protocol drift.");
            }

            return snapshot;
        }

        return snapshot with
        {
            LastLease = lease,
            Revision = checked(snapshot.Revision + 1),
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private static void ValidateCurrentLease(
        SourceIntegrationSnapshot snapshot,
        AgentJournalExecutionLease lease)
    {
        if (lease != snapshot.LastLease)
        {
            throw new SourceIntegrationConcurrencyException(
                "Source integration mutation rejected a stale, non-owner, or drifted lease.");
        }
    }

    private static void ValidateTransitionPayload(
        AgentJournalExecutionLease lease,
        SourceIntegrationTransition transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ArgumentNullException.ThrowIfNull(transition.Definition);
        ArgumentNullException.ThrowIfNull(transition.Lease);
        ValidateDefinition(transition.Definition);
        ValidateLease(lease, transition.Definition);
        ValidateLease(transition.Lease, transition.Definition);

        if (lease != transition.Lease)
        {
            throw new SourceIntegrationConcurrencyException(
                "Transition payload lease does not exactly match the executing lease.");
        }
        if (!Enum.IsDefined(transition.ExpectedState) || !Enum.IsDefined(transition.TargetState))
            throw new ArgumentOutOfRangeException(nameof(transition), "Transition contains an unknown state value.");
        if (transition.ExpectedState == transition.TargetState)
            throw new ArgumentException("Transition must change state.", nameof(transition));

        ValidateTransitionEvidence(transition);
    }

    private static void ValidateTransitionEvidence(SourceIntegrationTransition transition)
    {
        switch (transition.TargetState)
        {
            case SourceIntegrationState.PatchApplied:
                RequireObservedTreeHash(transition, transition.Definition.PostTreeHash, "PatchApplied");
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.Validated:
                RequireObservedTreeHash(transition, transition.Definition.PostTreeHash, "Validated");
                ValidateHash(transition.ValidationHash, nameof(transition.ValidationHash));
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.RefUpdatePending:
                if (!transition.Definition.CommitRequested || transition.Definition.TargetReferenceName is null)
                {
                    throw new SourceIntegrationTransitionException(
                        "RefUpdatePending requires a commit request with a frozen target reference.");
                }
                EnsureNull(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash), transition.TargetState);
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                ValidateCommitSha(transition.CommitSha);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.Committed:
                if (!transition.Definition.CommitRequested)
                    throw new SourceIntegrationTransitionException("Committed is invalid when source commit was not requested.");
                RequireObservedTreeHash(transition, transition.Definition.PostTreeHash, "Committed");
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                ValidateCommitSha(transition.CommitSha);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.Completed:
                if (transition.Definition.CommitRequested)
                    throw new SourceIntegrationTransitionException("Completed is invalid when a source commit was requested.");
                RequireObservedTreeHash(transition, transition.Definition.PostTreeHash, "Completed");
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.RolledBack:
                RequireObservedTreeHash(transition, transition.Definition.PreTreeHash, "RolledBack");
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.ManualRecovery:
                ValidateReasonCode(transition.ReasonCode);
                if (transition.ObservedTreeHash is not null)
                    ValidateHash(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash));
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                return;
            case SourceIntegrationState.Committing:
                if (!transition.Definition.CommitRequested)
                    throw new SourceIntegrationTransitionException("Committing is invalid when source commit was not requested.");
                EnsureNull(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash), transition.TargetState);
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.CommitObjectCreating:
                if (!transition.Definition.CommitRequested || transition.Definition.TargetReferenceName is null)
                {
                    throw new SourceIntegrationTransitionException(
                        "CommitObjectCreating requires a commit request with a frozen target reference.");
                }
                EnsureNull(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash), transition.TargetState);
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            default:
                EnsureNull(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash), transition.TargetState);
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
        }
    }

    private static void RequireObservedTreeHash(
        SourceIntegrationTransition transition,
        string expectedHash,
        string phase)
    {
        ValidateHash(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash));
        if (!string.Equals(transition.ObservedTreeHash, expectedHash, StringComparison.Ordinal))
        {
            throw new SourceIntegrationDeterminismException(
                $"{phase} observed tree hash does not match the immutable source integration definition.");
        }
    }

    private static void EnsureNull(string? value, string parameterName, SourceIntegrationState targetState)
    {
        if (value is not null)
        {
            throw new ArgumentException(
                $"{parameterName} is not valid for a transition to {targetState}.",
                parameterName);
        }
    }

    private static string ValidateCommitSha(string? commitSha)
    {
        if (commitSha is null || commitSha.Length is not (40 or 64) ||
            commitSha.Any(character => !Uri.IsHexDigit(character)) ||
            !string.Equals(commitSha, commitSha.ToLowerInvariant(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Commit SHA must be a lowercase 40- or 64-character hexadecimal Git object ID.",
                nameof(commitSha));
        }

        return commitSha;
    }

    private static void ValidateDefinition(SourceIntegrationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.JobId == Guid.Empty || definition.RunId == Guid.Empty ||
            definition.RunAttemptId == Guid.Empty || definition.SourceId == Guid.Empty ||
            definition.SourceGeneration == Guid.Empty)
        {
            throw new ArgumentException(
                "Source integration identities cannot be empty.",
                nameof(definition));
        }
        if (definition.AttemptNo <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(definition),
                "Source integration attempt number must be positive.");
        }

        ValidateHash(definition.PreTreeHash, nameof(definition.PreTreeHash));
        ValidateHash(definition.PostTreeHash, nameof(definition.PostTreeHash));
        ValidateHash(definition.PatchSetHash, nameof(definition.PatchSetHash));
        if (definition.CommitRequested)
        {
            try { ValidateCommitSha(definition.BaseCommitSha); }
            catch (ArgumentException exception)
            {
                throw new ArgumentException("CommitRequested requires a canonical base Git object ID.", nameof(definition), exception);
            }

            if (definition.TargetReferenceName is not null)
                ValidateTargetReferenceName(definition.TargetReferenceName);
        }
        else
        {
            if (definition.BaseCommitSha is not null)
            {
                throw new ArgumentException(
                    "BaseCommitSha must be null when source commit is not requested.",
                    nameof(definition));
            }
            if (definition.TargetReferenceName is not null)
            {
                throw new ArgumentException(
                    "TargetReferenceName must be null when source commit is not requested.",
                    nameof(definition));
            }
        }
    }

    private static void ValidateStableDefinition(
        SourceIntegrationDefinition existing,
        SourceIntegrationDefinition proposed)
    {
        if (existing == proposed)
            return;

        // Existing rows created before target-reference fencing remain on the legacy recovery path.
        // A new caller may supply the now-required target reference, but the persisted null definition
        // stays authoritative so a replay cannot silently switch publication protocols.
        if (existing.TargetReferenceName is null &&
            proposed.TargetReferenceName is not null &&
            existing == proposed with { TargetReferenceName = null })
        {
            return;
        }

        throw new SourceIntegrationDeterminismException(
            "Proposed source integration definition conflicts with the durable checkpoint.");
    }

    private static void ValidateLease(
        AgentJournalExecutionLease lease,
        SourceIntegrationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty || lease.RunId == Guid.Empty || lease.RunAttemptId == Guid.Empty)
            throw new ArgumentException("Execution lease identities cannot be empty.", nameof(lease));
        if (lease.AttemptNo <= 0 || lease.FencingToken <= 0 || lease.MaxLlmDispatches <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lease),
                "Execution lease attempt, fence, and dispatch budget must be positive.");
        }

        ValidateCanonicalText(lease.LeaseOwner, nameof(lease.LeaseOwner));
        ValidateCanonicalText(lease.WorkerVersion, nameof(lease.WorkerVersion));
        ValidateCanonicalText(lease.OrchestratorVersion, nameof(lease.OrchestratorVersion));

        if (lease.JobId != definition.JobId || lease.RunId != definition.RunId ||
            lease.RunAttemptId != definition.RunAttemptId || lease.AttemptNo != definition.AttemptNo)
        {
            throw new SourceIntegrationConcurrencyException(
                "Execution lease identity does not match the source integration definition.");
        }
    }

    private static bool IsAllowedTransition(
        SourceIntegrationState current,
        SourceIntegrationState target,
        SourceIntegrationDefinition definition) =>
        current switch
        {
            SourceIntegrationState.Prepared => target == SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplying => target is
                SourceIntegrationState.PatchApplied or SourceIntegrationState.RollingBack,
            SourceIntegrationState.PatchApplied => target is
                SourceIntegrationState.Validating or SourceIntegrationState.RollingBack,
            SourceIntegrationState.Validating => target is
                SourceIntegrationState.Validated or SourceIntegrationState.RollingBack,
            SourceIntegrationState.Validated => target == SourceIntegrationState.RollingBack ||
                definition.CommitRequested && definition.TargetReferenceName is null &&
                    target == SourceIntegrationState.Committing ||
                definition.CommitRequested && definition.TargetReferenceName is not null &&
                    target == SourceIntegrationState.CommitObjectCreating ||
                !definition.CommitRequested && target == SourceIntegrationState.Completed,
            SourceIntegrationState.Committing => target == SourceIntegrationState.Committed,
            SourceIntegrationState.CommitObjectCreating => target == SourceIntegrationState.RefUpdatePending,
            SourceIntegrationState.RefUpdatePending => target == SourceIntegrationState.Committed,
            SourceIntegrationState.RollingBack => target == SourceIntegrationState.RolledBack,
            _ => false
        } || target == SourceIntegrationState.ManualRecovery && current != SourceIntegrationState.ManualRecovery;

    private static bool IsTerminal(SourceIntegrationState state) =>
        state is SourceIntegrationState.Committed or
            SourceIntegrationState.Completed or
            SourceIntegrationState.RolledBack or
            SourceIntegrationState.ManualRecovery;

    private static string ValidateHash(string? hash, string parameterName)
    {
        if (hash is null || hash.Length != 64 || hash.Any(character => !Uri.IsHexDigit(character)) ||
            !string.Equals(hash, hash.ToLowerInvariant(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Hash must be a lowercase 64-character hexadecimal SHA-256 value.",
                parameterName);
        }

        return hash;
    }

    private static string ValidateTargetReferenceName(string referenceName)
    {
        if (string.Equals(referenceName, "HEAD", StringComparison.Ordinal))
            return referenceName;
        if (string.IsNullOrWhiteSpace(referenceName) ||
            !referenceName.StartsWith("refs/heads/", StringComparison.Ordinal) ||
            referenceName.Length > 1024 ||
            referenceName.Contains("..", StringComparison.Ordinal) ||
            referenceName.Contains("@{", StringComparison.Ordinal) ||
            referenceName.EndsWith(".", StringComparison.Ordinal) ||
            referenceName.EndsWith("/", StringComparison.Ordinal) ||
            referenceName.Any(character =>
                char.IsControl(character) || char.IsWhiteSpace(character) ||
                character is '~' or '^' or ':' or '?' or '*' or '[' or '\\') ||
            !referenceName.Split('/').All(segment =>
                segment.Length > 0 &&
                !segment.StartsWith(".", StringComparison.Ordinal) &&
                !segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                "Target reference must be HEAD or a canonical refs/heads/* name.",
                nameof(referenceName));
        }

        return referenceName;
    }

    private static string ValidateReasonCode(string? reasonCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        if (!string.Equals(reasonCode, reasonCode.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Reason code must not contain surrounding whitespace.", nameof(reasonCode));
        if (reasonCode.Length > 128)
            throw new ArgumentOutOfRangeException(nameof(reasonCode), "Reason code is too long.");
        return reasonCode;
    }

    private static string ValidateCanonicalText(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Value must not contain surrounding whitespace.", parameterName);
        return value;
    }

    private static SourceIntegrationTransitionException InvalidTransition(
        SourceIntegrationState current,
        SourceIntegrationState target,
        string detail) =>
        new($"Source integration cannot transition from {current} to {target}. {detail}");
}


