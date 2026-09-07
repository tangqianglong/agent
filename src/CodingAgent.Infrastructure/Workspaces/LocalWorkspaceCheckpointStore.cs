using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Infrastructure.Workspaces;

/// <summary>
/// Process-local durable-state compatible store for development and deterministic tests. It enforces
/// the same run identity and monotonic fencing invariants expected from a future SQL implementation,
/// but does not survive process restart.
/// </summary>
public sealed class LocalWorkspaceCheckpointStore : IWorkspaceCheckpointStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, WorkspaceCheckpointSnapshot> _byRunAttempt = [];

    public bool IsDurabilityEnabled => true;

    public Task<WorkspaceCheckpointSnapshot> GetOrCreateAsync(
        AgentJournalExecutionLease lease,
        WorkspaceCheckpointDefinition definition,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateDefinition(definition);
        ValidateLeaseIdentity(lease, definition);

        lock (_gate)
        {
            if (_byRunAttempt.TryGetValue(definition.RunAttemptId, out var existing))
            {
                ValidateStableDefinition(existing.Definition, definition);
                var acquired = AcquireCore(existing, lease);
                _byRunAttempt[definition.RunAttemptId] = acquired;
                return Task.FromResult(acquired);
            }

            var now = DateTimeOffset.UtcNow;
            var created = new WorkspaceCheckpointSnapshot
            {
                Definition = definition,
                State = WorkspaceCheckpointState.Creating,
                LastLeaseOwner = NormalizeOwner(lease.LeaseOwner),
                LastFencingToken = ValidatePositiveFence(lease.FencingToken),
                CreatedAt = now,
                UpdatedAt = now
            };
            _byRunAttempt.Add(definition.RunAttemptId, created);
            return Task.FromResult(created);
        }
    }

    public Task<WorkspaceCheckpointSnapshot> AcquireAsync(
        AgentJournalExecutionLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (runAttemptId == Guid.Empty) throw new ArgumentException("Run attempt ID cannot be empty.", nameof(runAttemptId));

        lock (_gate)
        {
            var existing = GetRequired(runAttemptId);
            ValidateLeaseIdentity(lease, existing.Definition);
            var acquired = AcquireCore(existing, lease);
            _byRunAttempt[runAttemptId] = acquired;
            return Task.FromResult(acquired);
        }
    }

    public Task<WorkspaceCheckpointSnapshot?> TryAcquireAsync(
        AgentJournalExecutionLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (runAttemptId == Guid.Empty) throw new ArgumentException("Run attempt ID cannot be empty.", nameof(runAttemptId));

        lock (_gate)
        {
            if (!_byRunAttempt.TryGetValue(runAttemptId, out var existing))
                return Task.FromResult<WorkspaceCheckpointSnapshot?>(null);
            ValidateLeaseIdentity(lease, existing.Definition);
            var acquired = AcquireCore(existing, lease);
            _byRunAttempt[runAttemptId] = acquired;
            return Task.FromResult<WorkspaceCheckpointSnapshot?>(acquired);
        }
    }

    public Task<WorkspaceCheckpointSnapshot> DispatchGitWorktreeCreationAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, snapshot =>
        {
            if (snapshot.Definition.Kind != WorkspaceIsolationKind.GitWorktree)
                throw new WorkspaceCheckpointException(
                    "Only a Git worktree checkpoint can dispatch Git worktree creation.");
            return snapshot.State switch
            {
                WorkspaceCheckpointState.Creating => snapshot with
                {
                    State = WorkspaceCheckpointState.GitWorktreeCreateDispatched,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                WorkspaceCheckpointState.GitWorktreeCreateDispatched => snapshot,
                _ => throw InvalidTransition(
                    snapshot.State,
                    WorkspaceCheckpointState.GitWorktreeCreateDispatched)
            };
        });

    public Task<WorkspaceCheckpointSnapshot> ActivateAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        string markerHash,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, snapshot =>
        {
            if (snapshot.State is not (WorkspaceCheckpointState.Creating or
                WorkspaceCheckpointState.GitWorktreeCreateDispatched or WorkspaceCheckpointState.Active))
                throw InvalidTransition(snapshot.State, WorkspaceCheckpointState.Active);
            markerHash = ValidateHash(markerHash, nameof(markerHash));
            if (snapshot.State == WorkspaceCheckpointState.Active &&
                !string.Equals(snapshot.MarkerHash, markerHash, StringComparison.Ordinal))
                throw new WorkspaceCheckpointException("Active workspace marker hash changed.");
            return snapshot with
            {
                State = WorkspaceCheckpointState.Active,
                MarkerHash = markerHash,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        });

    public Task<WorkspaceCheckpointSnapshot> BeginCleanupAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        WorkspaceCleanupIntent intent,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, snapshot =>
        {
            var validatedIntent = ValidateCleanupIntent(snapshot.Definition.Kind, intent);
            return snapshot.State switch
            {
                WorkspaceCheckpointState.Active when snapshot.MarkerHash is not null => snapshot with
                {
                    State = WorkspaceCheckpointState.CleanupPending,
                    CleanupIntent = validatedIntent,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                WorkspaceCheckpointState.Active =>
                    throw new WorkspaceCheckpointException(
                        "An Active workspace checkpoint must have a frozen marker hash before cleanup."),
                WorkspaceCheckpointState.CleanupPending or
                    WorkspaceCheckpointState.GitWorktreeRemovalDispatched or
                    WorkspaceCheckpointState.GitWorktreeRemoved or
                    WorkspaceCheckpointState.GitBranchDeletionDispatched or
                    WorkspaceCheckpointState.Cleaned
                    when snapshot.CleanupIntent == validatedIntent => snapshot,
                WorkspaceCheckpointState.CleanupPending or
                    WorkspaceCheckpointState.GitWorktreeRemovalDispatched or
                    WorkspaceCheckpointState.GitWorktreeRemoved or
                    WorkspaceCheckpointState.GitBranchDeletionDispatched or
                    WorkspaceCheckpointState.Cleaned =>
                    throw new WorkspaceCheckpointException("Workspace cleanup intent conflicts with the durable checkpoint."),
                _ => throw InvalidTransition(snapshot.State, WorkspaceCheckpointState.CleanupPending)
            };
        });

    public Task<WorkspaceCheckpointSnapshot> DispatchGitWorktreeRemovalAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, snapshot =>
        {
            EnsureGitCleanupCheckpoint(snapshot);
            return snapshot.State switch
            {
                WorkspaceCheckpointState.CleanupPending => snapshot with
                {
                    State = WorkspaceCheckpointState.GitWorktreeRemovalDispatched,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                WorkspaceCheckpointState.GitWorktreeRemovalDispatched => snapshot,
                _ => throw InvalidTransition(
                    snapshot.State,
                    WorkspaceCheckpointState.GitWorktreeRemovalDispatched)
            };
        });

    public Task<WorkspaceCheckpointSnapshot> ConfirmGitWorktreeRemovedAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, snapshot =>
        {
            EnsureGitCleanupCheckpoint(snapshot);
            return snapshot.State switch
            {
                WorkspaceCheckpointState.CleanupPending or
                    WorkspaceCheckpointState.GitWorktreeRemovalDispatched => snapshot with
                    {
                        State = WorkspaceCheckpointState.GitWorktreeRemoved,
                        UpdatedAt = DateTimeOffset.UtcNow
                    },
                WorkspaceCheckpointState.GitWorktreeRemoved => snapshot,
                _ => throw InvalidTransition(
                    snapshot.State,
                    WorkspaceCheckpointState.GitWorktreeRemoved)
            };
        });

    public Task<WorkspaceCheckpointSnapshot> DispatchGitBranchDeletionAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, snapshot =>
        {
            EnsureGitCleanupCheckpoint(snapshot);
            if (snapshot.CleanupIntent?.Mode != WorkspaceCleanupMode.Delete)
                throw new WorkspaceCheckpointException(
                    "Git branch deletion requires a frozen delete cleanup intent.");
            return snapshot.State switch
            {
                WorkspaceCheckpointState.GitWorktreeRemoved => snapshot with
                {
                    State = WorkspaceCheckpointState.GitBranchDeletionDispatched,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                WorkspaceCheckpointState.GitBranchDeletionDispatched => snapshot,
                _ => throw InvalidTransition(
                    snapshot.State,
                    WorkspaceCheckpointState.GitBranchDeletionDispatched)
            };
        });

    public Task<WorkspaceCheckpointSnapshot> CompleteCleanupAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, snapshot =>
        {
            if (snapshot.CleanupIntent is null)
                throw new WorkspaceCheckpointException(
                    "Workspace cleanup intent was not frozen before completion.");

            var canComplete = snapshot.Definition.Kind switch
            {
                WorkspaceIsolationKind.RestrictedCopy =>
                    snapshot.State == WorkspaceCheckpointState.CleanupPending,
                WorkspaceIsolationKind.GitWorktree when
                    snapshot.CleanupIntent.Mode == WorkspaceCleanupMode.PreserveGitBranch =>
                    snapshot.State == WorkspaceCheckpointState.GitWorktreeRemoved,
                WorkspaceIsolationKind.GitWorktree when
                    snapshot.CleanupIntent.Mode == WorkspaceCleanupMode.Delete =>
                    snapshot.State == WorkspaceCheckpointState.GitBranchDeletionDispatched,
                _ => false
            };
            if (snapshot.State == WorkspaceCheckpointState.Cleaned) return snapshot;
            if (!canComplete)
                throw InvalidTransition(snapshot.State, WorkspaceCheckpointState.Cleaned);
            return snapshot with
            {
                State = WorkspaceCheckpointState.Cleaned,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        });

    public Task<WorkspaceCheckpointSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        string reasonCode,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, snapshot =>
        {
            var validatedReason = ValidateReason(reasonCode);
            return snapshot.State switch
            {
                WorkspaceCheckpointState.ManualRecovery
                    when string.Equals(snapshot.ManualRecoveryReason, validatedReason, StringComparison.Ordinal) =>
                    snapshot,
                WorkspaceCheckpointState.ManualRecovery =>
                    throw new WorkspaceCheckpointException(
                        "The workspace manual-recovery reason is frozen and cannot be changed."),
                WorkspaceCheckpointState.Creating or WorkspaceCheckpointState.Active or
                    WorkspaceCheckpointState.CleanupPending or WorkspaceCheckpointState.Cleaned or
                    WorkspaceCheckpointState.GitWorktreeCreateDispatched or
                    WorkspaceCheckpointState.GitWorktreeRemovalDispatched or
                    WorkspaceCheckpointState.GitWorktreeRemoved or
                    WorkspaceCheckpointState.GitBranchDeletionDispatched => snapshot with
                    {
                        State = WorkspaceCheckpointState.ManualRecovery,
                        ManualRecoveryReason = validatedReason,
                        UpdatedAt = DateTimeOffset.UtcNow
                    },
                _ => throw InvalidTransition(snapshot.State, WorkspaceCheckpointState.ManualRecovery)
            };
        });

    private Task<WorkspaceCheckpointSnapshot> MutateAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken,
        Func<WorkspaceCheckpointSnapshot, WorkspaceCheckpointSnapshot> mutation)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (workspaceId == Guid.Empty) throw new ArgumentException("Workspace ID cannot be empty.", nameof(workspaceId));
        if (generation == Guid.Empty) throw new ArgumentException("Workspace generation cannot be empty.", nameof(generation));

        lock (_gate)
        {
            var pair = _byRunAttempt.SingleOrDefault(item => item.Value.Definition.WorkspaceId == workspaceId);
            if (pair.Value is null) throw new WorkspaceCheckpointException($"Workspace checkpoint {workspaceId:N} was not found.");
            var snapshot = pair.Value;
            if (snapshot.Definition.Generation != generation)
                throw new WorkspaceCheckpointException("Workspace generation does not match the durable checkpoint.");
            ValidateLeaseIdentity(lease, snapshot.Definition);
            ValidateCurrentLease(snapshot, lease);
            var updated = mutation(snapshot);
            _byRunAttempt[pair.Key] = updated;
            return Task.FromResult(updated);
        }
    }

    private WorkspaceCheckpointSnapshot GetRequired(Guid runAttemptId) =>
        _byRunAttempt.TryGetValue(runAttemptId, out var snapshot)
            ? snapshot
            : throw new WorkspaceCheckpointException($"Workspace checkpoint for run attempt {runAttemptId:N} was not found.");

    private static WorkspaceCheckpointSnapshot AcquireCore(
        WorkspaceCheckpointSnapshot snapshot,
        AgentJournalExecutionLease lease)
    {
        var owner = NormalizeOwner(lease.LeaseOwner);
        var fence = ValidatePositiveFence(lease.FencingToken);
        if (fence < snapshot.LastFencingToken)
            throw new WorkspaceCheckpointConcurrencyException("Workspace checkpoint rejected a stale fencing token.");
        if (fence == snapshot.LastFencingToken &&
            !string.Equals(owner, snapshot.LastLeaseOwner, StringComparison.Ordinal))
            throw new WorkspaceCheckpointConcurrencyException("Workspace checkpoint fencing token is already owned by another worker.");

        return snapshot with
        {
            LastLeaseOwner = owner,
            LastFencingToken = fence,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private static void ValidateCurrentLease(
        WorkspaceCheckpointSnapshot snapshot,
        AgentJournalExecutionLease lease)
    {
        if (lease.FencingToken != snapshot.LastFencingToken ||
            !string.Equals(NormalizeOwner(lease.LeaseOwner), snapshot.LastLeaseOwner, StringComparison.Ordinal))
            throw new WorkspaceCheckpointConcurrencyException("Workspace checkpoint mutation rejected a stale or non-owner lease.");
    }

    private static void ValidateLeaseIdentity(
        AgentJournalExecutionLease lease,
        WorkspaceCheckpointDefinition definition)
    {
        if (lease.JobId != definition.JobId ||
            lease.RunId != definition.RunId ||
            lease.RunAttemptId != definition.RunAttemptId ||
            lease.AttemptNo != definition.AttemptNo)
            throw new WorkspaceCheckpointException("Execution lease identity does not match the workspace checkpoint.");
    }

    private static void ValidateDefinition(WorkspaceCheckpointDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.JobId == Guid.Empty || definition.RunId == Guid.Empty ||
            definition.RunAttemptId == Guid.Empty || definition.WorkspaceId == Guid.Empty ||
            definition.Generation == Guid.Empty)
            throw new ArgumentException("Workspace checkpoint identities cannot be empty.", nameof(definition));
        if (definition.AttemptNo <= 0) throw new ArgumentOutOfRangeException(nameof(definition), "Attempt number must be positive.");
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.CanonicalRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.CanonicalSourcePath);
        ValidateHash(definition.SourceIdentity, nameof(definition.SourceIdentity));
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.ProjectRelativePath);
        if (definition.Kind == WorkspaceIsolationKind.GitWorktree)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.RepositoryRoot);
            ValidateHash(definition.RepositoryIdentity, nameof(definition.RepositoryIdentity));
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.WorktreeRoot);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.TemporaryBranch);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.BaseHeadSha);
        }
    }

    private static void ValidateStableDefinition(
        WorkspaceCheckpointDefinition existing,
        WorkspaceCheckpointDefinition proposed)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (existing.JobId != proposed.JobId || existing.RunId != proposed.RunId ||
            existing.RunAttemptId != proposed.RunAttemptId || existing.AttemptNo != proposed.AttemptNo ||
            existing.Kind != proposed.Kind ||
            !comparer.Equals(existing.CanonicalRoot, proposed.CanonicalRoot) ||
            !string.Equals(existing.SourceIdentity, proposed.SourceIdentity, StringComparison.Ordinal) ||
            !comparer.Equals(existing.ProjectRelativePath, proposed.ProjectRelativePath) ||
            !string.Equals(existing.RepositoryIdentity, proposed.RepositoryIdentity, StringComparison.Ordinal))
            throw new WorkspaceCheckpointException("Proposed workspace definition conflicts with the durable checkpoint.");
    }

    private static void EnsureGitCleanupCheckpoint(WorkspaceCheckpointSnapshot snapshot)
    {
        if (snapshot.Definition.Kind != WorkspaceIsolationKind.GitWorktree)
            throw new WorkspaceCheckpointException(
                "Git cleanup dispatch states require a Git worktree checkpoint.");
        if (snapshot.MarkerHash is null || snapshot.CleanupIntent is null)
            throw new WorkspaceCheckpointException(
                "Git cleanup dispatch requires frozen marker and cleanup intent evidence.");
    }

    private static WorkspaceCleanupIntent ValidateCleanupIntent(
        WorkspaceIsolationKind kind,
        WorkspaceCleanupIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (!Enum.IsDefined(intent.Mode))
            throw new ArgumentOutOfRangeException(nameof(intent), "Workspace cleanup mode is invalid.");

        if (kind == WorkspaceIsolationKind.RestrictedCopy)
        {
            if (intent.Mode != WorkspaceCleanupMode.Delete || intent.GitBranchHeadObjectId is not null)
                throw new WorkspaceCheckpointException("Restricted-copy cleanup must delete without a Git branch object ID.");
            return intent;
        }

        if (kind != WorkspaceIsolationKind.GitWorktree)
            throw new WorkspaceCheckpointException("Workspace isolation kind is not supported for cleanup.");
        if (intent.GitBranchHeadObjectId is null ||
            (intent.GitBranchHeadObjectId.Length != 40 && intent.GitBranchHeadObjectId.Length != 64) ||
            intent.GitBranchHeadObjectId.Any(character => !Uri.IsHexDigit(character)) ||
            !string.Equals(intent.GitBranchHeadObjectId, intent.GitBranchHeadObjectId.ToLowerInvariant(), StringComparison.Ordinal))
            throw new WorkspaceCheckpointException("Git cleanup requires a lowercase full 40- or 64-character object ID.");
        return intent;
    }

    private static string NormalizeOwner(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        return owner.Trim();
    }

    private static long ValidatePositiveFence(long fencingToken) => fencingToken > 0
        ? fencingToken
        : throw new ArgumentOutOfRangeException(nameof(fencingToken), "Fencing token must be positive.");

    private static string ValidateHash(string? hash, string parameterName)
    {
        if (hash is null || hash.Length != 64 || hash.Any(character => !Uri.IsHexDigit(character)) ||
            !string.Equals(hash, hash.ToLowerInvariant(), StringComparison.Ordinal))
            throw new ArgumentException("Hash must be a lowercase 64-character hexadecimal SHA-256 value.", parameterName);
        return hash;
    }

    private static string ValidateReason(string reasonCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        var normalized = reasonCode.Trim();
        if (normalized.Length > 128) throw new ArgumentOutOfRangeException(nameof(reasonCode), "Reason code is too long.");
        return normalized;
    }

    private static WorkspaceCheckpointException InvalidTransition(
        WorkspaceCheckpointState current,
        WorkspaceCheckpointState target) =>
        new($"Workspace checkpoint cannot transition from {current} to {target}.");
}


