using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Workspaces;

/// <summary>Git repositories use an isolated worktree; non-Git projects use a bounded restricted copy.</summary>
public sealed class WorkspaceManager : IWorkspaceManager
{
    internal const string WorkspaceTreeEntryLimitExceededMessage =
        "工作区文件树条目数量超过允许上限，已拒绝继续物化。";
    internal const string WorkspaceFileByteLimitExceededMessage =
        SafeFileAccess.WorkspaceFileByteLimitExceededMessage;
    internal const string WorkspaceTotalByteLimitExceededMessage =
        SafeFileAccess.WorkspaceTotalByteLimitExceededMessage;
    private const string WorkspaceFileCountLimitExceededMessagePrefix =
        "项目文件数超过隔离工作区上限：";
    private const string WorkspaceReparsePointRejectedMessage =
        "工作区物化遇到符号链接、连接点或 reparse point，已拒绝继续。";
    private const string WorkspaceSourceContainmentRejectedMessage =
        "工作区物化枚举产生了源目录之外的路径，已拒绝继续。";
    private const string WorkspaceSourceDirectoryDriftRejectedMessage =
        "工作区源目录在枚举期间被替换为链接，已拒绝继续。";
    private const string WorkspaceEnumerationFailedMessage =
        "无法安全枚举工作区源目录，已拒绝继续物化。";

    private readonly string _workspaceBaseRoot;
    private readonly int _maxWorkspaceFiles;
    private readonly int _maxWorkspaceTreeEntries;
    private readonly long _maxWorkspaceBytes;
    private readonly long _maxWorkspaceFileBytes;
    private readonly IGitTool? _git;
    private readonly IExecutionSandboxLifecycle? _sandboxLifecycle;
    private readonly IWorkspaceCheckpointStore _checkpoints;
    private readonly IAgentExecutionLeaseAccessor? _leaseAccessor;
    private readonly Func<string, CancellationToken, Task> _deleteWorkspaceTree;
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".vs", "bin", "obj", "node_modules", "TestResults", ".agent-workspaces" };

    public WorkspaceManager(AgentOptions options) : this(options, null, null) { }
    public WorkspaceManager(AgentOptions options, IGitTool? git) : this(options, git, null) { }
    public WorkspaceManager(AgentOptions options, IGitTool? git, IExecutionSandboxLifecycle? sandboxLifecycle)
        : this(options, git, sandboxLifecycle, DisabledWorkspaceCheckpointStore.Instance, null) { }

    public WorkspaceManager(AgentOptions options, IWorkspaceCheckpointStore checkpoints)
        : this(options, null, null, checkpoints, null) { }

    public WorkspaceManager(
        AgentOptions options,
        IGitTool? git,
        IExecutionSandboxLifecycle? sandboxLifecycle,
        IWorkspaceCheckpointStore checkpoints,
        IAgentExecutionLeaseAccessor? leaseAccessor = null)
        : this(
            options,
            git,
            sandboxLifecycle,
            checkpoints,
            leaseAccessor,
            WorkspaceTreeDeletion.DeleteAsync)
    {
    }

    internal WorkspaceManager(
        AgentOptions options,
        IGitTool? git,
        IExecutionSandboxLifecycle? sandboxLifecycle,
        IWorkspaceCheckpointStore checkpoints,
        IAgentExecutionLeaseAccessor? leaseAccessor,
        Func<string, CancellationToken, Task> deleteWorkspaceTree)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Resolve once: mutable caller configuration must not redirect later creation, recovery or cleanup.
        _workspaceBaseRoot = Path.IsPathRooted(options.WorkspaceRoot)
            ? NormalizeCanonicalPath(options.WorkspaceRoot)
            : NormalizeCanonicalPath(Path.Combine(Path.GetTempPath(), "CodingAgent", options.WorkspaceRoot));
        _maxWorkspaceFiles = options.MaxWorkspaceFiles;
        _maxWorkspaceTreeEntries = options.MaxWorkspaceTreeEntries;
        _maxWorkspaceBytes = options.MaxWorkspaceBytes;
        _maxWorkspaceFileBytes = options.MaxWorkspaceFileBytes;
        _git = git;
        _sandboxLifecycle = sandboxLifecycle;
        _checkpoints = checkpoints ?? throw new ArgumentNullException(nameof(checkpoints));
        _leaseAccessor = leaseAccessor;
        _deleteWorkspaceTree = deleteWorkspaceTree ?? throw new ArgumentNullException(nameof(deleteWorkspaceTree));
    }

    /// <summary>Legacy, non-durable workspace creation retained for local and existing callers.</summary>
    public async Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
        Guid runId,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        if (runId == Guid.Empty) throw new ArgumentException("Run ID cannot be empty.", nameof(runId));
        sourcePath = Path.GetFullPath(sourcePath);
        var target = GetTargetRoot(runId, createBaseRoot: true);
        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException($"隔离工作区已存在，拒绝复用可能包含陈旧状态的目录：{target}");

        var gitDefinition = await TryCreateGitMetadataAsync(runId, sourcePath, target, cancellationToken);
        if (gitDefinition is not null)
        {
            var create = await _git!.CreateWorktreeAsync(
                gitDefinition.RepositoryRoot!,
                target,
                gitDefinition.TemporaryBranch!,
                cancellationToken);
            if (!create.IsSuccess) throw new InvalidOperationException("创建 Git worktree 失败：" + create.StandardError);
            try
            {
                var projectRoot = ResolveProjectRoot(target, gitDefinition.ProjectRelativePath, mustExist: true);
                return CreateLegacyHandle(projectRoot, sourcePath, gitDefinition);
            }
            catch
            {
                await _git.RemoveWorktreeAsync(
                    gitDefinition.RepositoryRoot!,
                    target,
                    gitDefinition.TemporaryBranch!,
                    CancellationToken.None);
                throw;
            }
        }

        Directory.CreateDirectory(target);
        try
        {
            await CopyDirectoryAsync(sourcePath, target, "legacy", cancellationToken);
            return new WorkspaceHandle(target, sourcePath, true)
            {
                Kind = WorkspaceIsolationKind.RestrictedCopy,
                MarkerRoot = target
            };
        }
        catch
        {
            await _deleteWorkspaceTree(target, CancellationToken.None);
            throw;
        }
    }

    public Task<WorkspaceHandle> AcquireIsolatedWorkspaceAsync(
        AgentRunExecutionContext executionContext,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        var lease = _leaseAccessor?.Current ??
            throw new WorkspaceCheckpointException("A durable workspace acquisition requires the current execution lease.");
        return AcquireIsolatedWorkspaceAsync(executionContext, lease, sourcePath, cancellationToken);
    }

    public async Task<WorkspaceHandle> AcquireIsolatedWorkspaceAsync(
        AgentRunExecutionContext executionContext,
        AgentJournalExecutionLease lease,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executionContext);
        ArgumentNullException.ThrowIfNull(lease);
        if (!_checkpoints.IsDurabilityEnabled)
            throw new WorkspaceCheckpointException("Durable workspace acquisition requires an enabled checkpoint store.");
        ValidateExecutionIdentity(executionContext, lease);

        var canonicalSource = SafePathGuard.ValidateExistingDirectory(sourcePath);
        var target = GetTargetRoot(executionContext.RunId, createBaseRoot: true);
        var proposed = await CreateCheckpointDefinitionAsync(
            executionContext,
            lease,
            canonicalSource,
            target,
            cancellationToken);

        var checkpoint = await _checkpoints.GetOrCreateAsync(lease, proposed, cancellationToken);
        checkpoint = await _checkpoints.AcquireAsync(lease, executionContext.RunAttemptId, cancellationToken);
        try
        {
            ValidateCheckpointIdentity(checkpoint, proposed, target);
        }
        catch (WorkspaceIntegrityException)
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-checkpoint-identity-invalid");
            throw;
        }

        if (checkpoint.State is WorkspaceCheckpointState.CleanupPending or
            WorkspaceCheckpointState.Cleaned or WorkspaceCheckpointState.ManualRecovery or
            WorkspaceCheckpointState.GitWorktreeRemovalDispatched or
            WorkspaceCheckpointState.GitWorktreeRemoved or
            WorkspaceCheckpointState.GitBranchDeletionDispatched)
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-state-not-acquirable");
            throw new WorkspaceIntegrityException($"Workspace checkpoint state {checkpoint.State} cannot be acquired.");
        }

        var markerRoot = checkpoint.Definition.CanonicalRoot;
        if (File.Exists(markerRoot) && !Directory.Exists(markerRoot))
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-root-is-file");
            throw new WorkspaceIntegrityException("Workspace root is a file, not a directory.");
        }

        if (!Directory.Exists(markerRoot))
        {
            if (checkpoint.State == WorkspaceCheckpointState.Creating)
                return await CreateCheckpointManagedWorkspaceAsync(checkpoint, lease, cancellationToken);
            if (checkpoint.State == WorkspaceCheckpointState.GitWorktreeCreateDispatched)
            {
                await TryMarkManualRecoveryAsync(
                    lease,
                    checkpoint,
                    "git-worktree-creation-outcome-unverified");
                throw new WorkspaceIntegrityException(
                    "Git worktree creation was dispatched, but no exact physical result can be proven. Automatic retry is forbidden.");
            }

            await TryMarkManualRecoveryAsync(lease, checkpoint, "active-workspace-missing");
            throw new WorkspaceIntegrityException("Active workspace directory is missing.");
        }

        if ((checkpoint.State is WorkspaceCheckpointState.Creating or
                WorkspaceCheckpointState.GitWorktreeCreateDispatched) &&
            checkpoint.Definition.Kind == WorkspaceIsolationKind.GitWorktree &&
            !File.Exists(Path.Combine(markerRoot, WorkspaceMarkerStore.FileName)))
        {
            return await RecoverCreatedGitWorktreeAsync(checkpoint, lease, cancellationToken);
        }

        WorkspaceMarkerReadResult marker;
        try
        {
            marker = await WorkspaceMarkerStore.ReadAsync(markerRoot, cancellationToken);
            WorkspaceMarkerStore.EnsureMatches(marker, checkpoint);
        }
        catch (Exception exception) when (exception is WorkspaceIntegrityException or UnauthorizedAccessException or IOException)
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-marker-invalid");
            throw new WorkspaceIntegrityException("Existing workspace cannot be attached because its marker is missing or invalid.", exception);
        }

        if (checkpoint.State is WorkspaceCheckpointState.Creating or
            WorkspaceCheckpointState.GitWorktreeCreateDispatched)
            checkpoint = await _checkpoints.ActivateAsync(
                lease,
                checkpoint.Definition.WorkspaceId,
                checkpoint.Definition.Generation,
                marker.Hash,
                cancellationToken);

        return CreateManagedHandle(checkpoint, lease, marker.Hash);
    }

    public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken) =>
        ReleaseWorkspaceAsync(workspace, lease: null, preserveGitBranch: false, cancellationToken);

    public Task ArchiveWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken) =>
        ReleaseWorkspaceAsync(workspace, lease: null, preserveGitBranch: true, cancellationToken);

    public Task DeleteWorkspaceAsync(
        WorkspaceHandle workspace,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken) =>
        ReleaseWorkspaceAsync(workspace, lease, preserveGitBranch: false, cancellationToken);

    public Task ArchiveWorkspaceAsync(
        WorkspaceHandle workspace,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken) =>
        ReleaseWorkspaceAsync(workspace, lease, preserveGitBranch: true, cancellationToken);

    public async Task<WorkspaceRunFinalizationResult> FinalizeRunWorkspaceAsync(
        AgentRunExecutionContext executionContext,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executionContext);
        ArgumentNullException.ThrowIfNull(lease);
        ValidateExecutionIdentity(executionContext, lease);
        if (!_checkpoints.IsDurabilityEnabled)
            throw new WorkspaceCheckpointException("Durable workspace finalization requires an enabled checkpoint store.");

        var checkpoint = await _checkpoints.TryAcquireAsync(
            lease,
            executionContext.RunAttemptId,
            cancellationToken);
        if (checkpoint is null) return WorkspaceRunFinalizationResult.NoWorkspace;
        ValidateCheckpointExecutionIdentity(checkpoint, executionContext, lease);

        if (checkpoint.State == WorkspaceCheckpointState.ManualRecovery)
            return WorkspaceRunFinalizationResult.ManualRecovery;
        if (checkpoint.State is WorkspaceCheckpointState.Creating or
            WorkspaceCheckpointState.GitWorktreeCreateDispatched)
        {
            await _checkpoints.MarkManualRecoveryAsync(
                lease,
                checkpoint.Definition.WorkspaceId,
                checkpoint.Definition.Generation,
                "workspace-finalization-incomplete-creation",
                cancellationToken);
            return WorkspaceRunFinalizationResult.ManualRecovery;
        }
        if (checkpoint.State is not (WorkspaceCheckpointState.Active or
            WorkspaceCheckpointState.CleanupPending or WorkspaceCheckpointState.Cleaned or
            WorkspaceCheckpointState.GitWorktreeRemovalDispatched or
            WorkspaceCheckpointState.GitWorktreeRemoved or
            WorkspaceCheckpointState.GitBranchDeletionDispatched))
            throw new WorkspaceIntegrityException(
                $"Workspace checkpoint state {checkpoint.State} cannot be finalized.");
        if (checkpoint.MarkerHash is null)
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-finalization-marker-missing");
            return WorkspaceRunFinalizationResult.ManualRecovery;
        }

        var handle = CreateFinalizationHandle(checkpoint, lease);
        await ReleaseWorkspaceAsync(handle, lease, preserveGitBranch: false, cancellationToken);
        return WorkspaceRunFinalizationResult.Cleaned;
    }

    public async Task<WorkspaceRunFinalizationResult> QuarantineRunWorkspaceAsync(
        AgentRunExecutionContext executionContext,
        AgentJournalExecutionLease lease,
        string reasonCode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executionContext);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        ValidateExecutionIdentity(executionContext, lease);
        if (!_checkpoints.IsDurabilityEnabled)
            throw new WorkspaceCheckpointException("Durable workspace quarantine requires an enabled checkpoint store.");

        var checkpoint = await _checkpoints.TryAcquireAsync(
            lease,
            executionContext.RunAttemptId,
            cancellationToken);
        if (checkpoint is null) return WorkspaceRunFinalizationResult.NoWorkspace;
        ValidateCheckpointExecutionIdentity(checkpoint, executionContext, lease);
        if (checkpoint.State == WorkspaceCheckpointState.Cleaned)
            return WorkspaceRunFinalizationResult.Cleaned;
        if (checkpoint.State == WorkspaceCheckpointState.ManualRecovery)
            return WorkspaceRunFinalizationResult.ManualRecovery;

        await _checkpoints.MarkManualRecoveryAsync(
            lease,
            checkpoint.Definition.WorkspaceId,
            checkpoint.Definition.Generation,
            reasonCode.Trim(),
            cancellationToken);
        return WorkspaceRunFinalizationResult.ManualRecovery;
    }

    private async Task ReleaseWorkspaceAsync(
        WorkspaceHandle workspace,
        AgentJournalExecutionLease? lease,
        bool preserveGitBranch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (!workspace.CheckpointManaged)
        {
            await ReleaseLegacyWorkspaceAsync(workspace, preserveGitBranch, cancellationToken);
            return;
        }
        lease ??= workspace.CheckpointLease ??
            throw new WorkspaceCheckpointException("Checkpoint-managed workspace release requires an execution lease.");
        if (workspace.Preserve) return;
        if (!_checkpoints.IsDurabilityEnabled)
            throw new WorkspaceCheckpointException("Checkpoint-managed workspace cleanup requires an enabled checkpoint store.");
        if (workspace.RunAttemptId is not Guid runAttemptId || workspace.WorkspaceId is not Guid workspaceId ||
            workspace.Generation is not Guid generation)
            throw new WorkspaceIntegrityException("Checkpoint-managed workspace handle is missing durable identity.");

        var checkpoint = await _checkpoints.AcquireAsync(lease, runAttemptId, cancellationToken);
        EnsureHandleMatchesCheckpoint(workspace, checkpoint);
        if (checkpoint.State == WorkspaceCheckpointState.ManualRecovery)
            throw new WorkspaceIntegrityException("A workspace in manual recovery cannot be cleaned automatically.");
        if (checkpoint.State is not (WorkspaceCheckpointState.Active or
            WorkspaceCheckpointState.CleanupPending or WorkspaceCheckpointState.Cleaned or
            WorkspaceCheckpointState.GitWorktreeRemovalDispatched or
            WorkspaceCheckpointState.GitWorktreeRemoved or
            WorkspaceCheckpointState.GitBranchDeletionDispatched))
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-state-not-releasable");
            throw new WorkspaceIntegrityException($"Workspace checkpoint state {checkpoint.State} cannot be released.");
        }

        var desiredMode = checkpoint.Definition.Kind == WorkspaceIsolationKind.GitWorktree && preserveGitBranch
            ? WorkspaceCleanupMode.PreserveGitBranch
            : WorkspaceCleanupMode.Delete;
        if (checkpoint.State == WorkspaceCheckpointState.Active)
        {
            WorkspaceCleanupIntent intent;
            try
            {
                await ValidateCleanupMarkerAsync(checkpoint, cancellationToken);
                intent = await CaptureCleanupIntentAsync(checkpoint, desiredMode, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                var reason = checkpoint.Definition.Kind == WorkspaceIsolationKind.GitWorktree
                    ? "git-worktree-cleanup-unverified"
                    : "cleanup-marker-invalid";
                await TryMarkManualRecoveryAsync(lease, checkpoint, reason);
                throw new WorkspaceIntegrityException(
                    "Workspace cleanup could not freeze a verified physical cleanup intent.",
                    exception);
            }

            checkpoint = await _checkpoints.BeginCleanupAsync(
                lease,
                workspaceId,
                generation,
                intent,
                cancellationToken);
        }

        var cleanupIntent = checkpoint.CleanupIntent;
        if (cleanupIntent is null || cleanupIntent.Mode != desiredMode)
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-cleanup-intent-mismatch");
            throw new WorkspaceIntegrityException(
                "The requested workspace cleanup mode does not match the frozen durable cleanup intent.");
        }

        if (checkpoint.State == WorkspaceCheckpointState.Cleaned)
        {
            await EnsureCleanedPhysicalStateAsync(checkpoint, lease, cancellationToken);
            return;
        }

        if (checkpoint.Definition.Kind == WorkspaceIsolationKind.GitWorktree)
            await ContinueGitCleanupAsync(checkpoint, lease, cancellationToken);
        else
            await ContinueRestrictedCopyCleanupAsync(checkpoint, lease, cancellationToken);

        checkpoint = await _checkpoints.CompleteCleanupAsync(lease, workspaceId, generation, cancellationToken);
        await EnsureCleanedPhysicalStateAsync(checkpoint, lease, cancellationToken);
    }

    private async Task<WorkspaceCleanupIntent> CaptureCleanupIntentAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        WorkspaceCleanupMode mode,
        CancellationToken cancellationToken)
    {
        if (checkpoint.Definition.Kind == WorkspaceIsolationKind.RestrictedCopy)
            return new WorkspaceCleanupIntent { Mode = WorkspaceCleanupMode.Delete };

        var definition = checkpoint.Definition;
        var repositoryRoot = definition.RepositoryRoot ??
            throw new WorkspaceIntegrityException("Git workspace checkpoint is missing its repository root.");
        var temporaryBranch = definition.TemporaryBranch ??
            throw new WorkspaceIntegrityException("Git workspace checkpoint is missing its temporary branch.");
        var expectedReference = $"refs/heads/{temporaryBranch}";
        var reference = await _git!.InspectReferenceAsync(repositoryRoot, expectedReference, cancellationToken);
        if (reference.Status != GitInspectionStatus.Found || reference.ObjectId is null)
            throw new WorkspaceIntegrityException("The temporary Git branch could not be read before cleanup.");

        await EnsureLiveGitWorkspaceMatchesAsync(checkpoint, reference.ObjectId, cancellationToken);
        return new WorkspaceCleanupIntent
        {
            Mode = mode,
            GitBranchHeadObjectId = reference.ObjectId
        };
    }

    private async Task ContinueRestrictedCopyCleanupAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken)
    {
        var markerRoot = checkpoint.Definition.CanonicalRoot;
        if (File.Exists(markerRoot) && !Directory.Exists(markerRoot))
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-cleanup-physical-state-invalid");
            throw new WorkspaceIntegrityException("Restricted-copy cleanup root is a file.");
        }
        if (!Directory.Exists(markerRoot)) return;

        string projectRoot;
        try
        {
            await ValidateCleanupMarkerAsync(checkpoint, cancellationToken);
            EnsureSafeWorkspaceRoot(markerRoot, requireExisting: true);
            projectRoot = ResolveProjectRoot(
                markerRoot,
                checkpoint.Definition.ProjectRelativePath,
                mustExist: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is WorkspaceIntegrityException or UnauthorizedAccessException)
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "cleanup-marker-invalid");
            throw new WorkspaceIntegrityException(
                "Workspace cleanup refused to delete a restricted copy that could not be verified.",
                exception);
        }

        if (_sandboxLifecycle is not null)
            await _sandboxLifecycle.CleanupWorkspaceAsync(projectRoot, cancellationToken);
        await _deleteWorkspaceTree(markerRoot, cancellationToken);
    }

    private async Task ContinueGitCleanupAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken)
    {
        var definition = checkpoint.Definition;
        var markerRoot = definition.CanonicalRoot;
        var repositoryRoot = definition.RepositoryRoot ??
            throw new WorkspaceIntegrityException("Git workspace checkpoint is missing its repository root.");
        var temporaryBranch = definition.TemporaryBranch ??
            throw new WorkspaceIntegrityException("Git workspace checkpoint is missing its temporary branch.");
        var intent = checkpoint.CleanupIntent ??
            throw new WorkspaceIntegrityException("Git workspace checkpoint is missing its cleanup intent.");
        var expectedObjectId = intent.GitBranchHeadObjectId;
        if (expectedObjectId is null || !IsFullGitObjectId(expectedObjectId))
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-cleanup-intent-mismatch");
            throw new WorkspaceIntegrityException("Git cleanup intent has an invalid branch object ID.");
        }

        if (checkpoint.State == WorkspaceCheckpointState.CleanupPending)
        {
            if (File.Exists(markerRoot) && !Directory.Exists(markerRoot))
            {
                throw await CreateGitCleanupVerificationExceptionAsync(
                    checkpoint,
                    lease,
                    "The Git worktree path is a file.");
            }

            if (Directory.Exists(markerRoot))
            {
                string projectRoot;
                try
                {
                    await ValidateCleanupMarkerAsync(checkpoint, cancellationToken);
                    EnsureSafeWorkspaceRoot(markerRoot, requireExisting: true);
                    await EnsureLiveGitWorkspaceMatchesAsync(checkpoint, expectedObjectId, cancellationToken);
                    projectRoot = ResolveProjectRoot(
                        markerRoot,
                        definition.ProjectRelativePath,
                        mustExist: true);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
                {
                    throw await CreateGitCleanupVerificationExceptionAsync(
                        checkpoint,
                        lease,
                        "The live Git worktree no longer matches the frozen cleanup intent.",
                        exception);
                }

                if (_sandboxLifecycle is not null)
                    await _sandboxLifecycle.CleanupWorkspaceAsync(projectRoot, cancellationToken);

                checkpoint = await _checkpoints.DispatchGitWorktreeRemovalAsync(
                    lease,
                    definition.WorkspaceId,
                    definition.Generation,
                    cancellationToken);
                CommandResult removal;
                try
                {
                    removal = await _git!.RemoveWorktreePreserveBranchAsync(
                        repositoryRoot,
                        markerRoot,
                        temporaryBranch,
                        cancellationToken);
                }
                catch (CommandProcessOutcomeIndeterminateException)
                {
                    await TryMarkManualRecoveryAsync(
                        lease,
                        checkpoint,
                        "git-worktree-removal-outcome-unverified");
                    throw;
                }
                catch (OperationCanceledException)
                {
                    await TryMarkManualRecoveryAsync(
                        lease,
                        checkpoint,
                        "git-worktree-removal-command-failed");
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
                {
                    await TryMarkManualRecoveryAsync(
                        lease,
                        checkpoint,
                        "git-worktree-removal-command-failed");
                    throw;
                }

                if (!removal.IsSuccess)
                {
                    await TryMarkManualRecoveryAsync(
                        lease,
                        checkpoint,
                        "git-worktree-removal-command-failed");
                    throw new IOException("Git worktree removal failed: " + removal.StandardError);
                }
            }

            try
            {
                await EnsureWorktreeRemovedAsync(checkpoint, cancellationToken);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                throw await CreateGitCleanupFailureAsync(
                    checkpoint,
                    lease,
                    "git-worktree-removal-outcome-unverified",
                    "The Git worktree removal result could not be proven.",
                    exception);
            }
            checkpoint = await _checkpoints.ConfirmGitWorktreeRemovedAsync(
                lease,
                definition.WorkspaceId,
                definition.Generation,
                cancellationToken);
        }
        else if (checkpoint.State == WorkspaceCheckpointState.GitWorktreeRemovalDispatched)
        {
            try
            {
                await EnsureWorktreeRemovedAsync(checkpoint, cancellationToken);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                throw await CreateGitCleanupFailureAsync(
                    checkpoint,
                    lease,
                    "git-worktree-removal-outcome-unverified",
                    "A dispatched Git worktree removal has no conclusive completion evidence. Automatic retry is forbidden.",
                    exception);
            }
            checkpoint = await _checkpoints.ConfirmGitWorktreeRemovedAsync(
                lease,
                definition.WorkspaceId,
                definition.Generation,
                cancellationToken);
        }
        else if (checkpoint.State is not (WorkspaceCheckpointState.GitWorktreeRemoved or
            WorkspaceCheckpointState.GitBranchDeletionDispatched))
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-state-not-releasable");
            throw new WorkspaceIntegrityException(
                $"Git workspace checkpoint state {checkpoint.State} cannot continue cleanup.");
        }

        var expectedReference = $"refs/heads/{temporaryBranch}";
        if (intent.Mode == WorkspaceCleanupMode.PreserveGitBranch)
        {
            if (checkpoint.State != WorkspaceCheckpointState.GitWorktreeRemoved)
            {
                await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-cleanup-intent-mismatch");
                throw new WorkspaceIntegrityException(
                    "A preserve-branch cleanup cannot contain a branch-deletion dispatch.");
            }
            var preserved = await _git!.InspectReferenceAsync(
                repositoryRoot,
                expectedReference,
                cancellationToken);
            if (preserved.Status != GitInspectionStatus.Found ||
                !string.Equals(preserved.ObjectId, expectedObjectId, StringComparison.Ordinal))
            {
                throw await CreateGitCleanupVerificationExceptionAsync(
                    checkpoint,
                    lease,
                    "The preserved Git branch is missing or changed after worktree removal.");
            }
            return;
        }

        if (intent.Mode != WorkspaceCleanupMode.Delete)
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-cleanup-intent-mismatch");
            throw new WorkspaceIntegrityException("Git cleanup mode is invalid.");
        }

        if (checkpoint.State == WorkspaceCheckpointState.GitWorktreeRemoved)
        {
            checkpoint = await _checkpoints.DispatchGitBranchDeletionAsync(
                lease,
                definition.WorkspaceId,
                definition.Generation,
                cancellationToken);
            GitReferenceUpdateResult deletion;
            try
            {
                deletion = await _git!.DeleteReferenceIfMatchesAsync(
                    repositoryRoot,
                    expectedReference,
                    expectedObjectId,
                    cancellationToken);
            }
            catch (CommandProcessOutcomeIndeterminateException)
            {
                await TryMarkManualRecoveryAsync(
                    lease,
                    checkpoint,
                    "git-branch-deletion-outcome-unverified");
                throw;
            }
            catch (OperationCanceledException)
            {
                await TryMarkManualRecoveryAsync(
                    lease,
                    checkpoint,
                    "git-branch-deletion-command-failed");
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                await TryMarkManualRecoveryAsync(
                    lease,
                    checkpoint,
                    "git-branch-deletion-command-failed");
                throw;
            }

            if (!deletion.IsSuccess)
            {
                await TryMarkManualRecoveryAsync(
                    lease,
                    checkpoint,
                    "git-branch-deletion-command-failed");
                throw new WorkspaceIntegrityException(
                    "The temporary Git branch could not be compare-and-deleted safely.");
            }
        }

        var deleted = await _git!.InspectReferenceAsync(
            repositoryRoot,
            expectedReference,
            CancellationToken.None);
        if (deleted.Status != GitInspectionStatus.Missing)
        {
            throw await CreateGitCleanupFailureAsync(
                checkpoint,
                lease,
                "git-branch-deletion-outcome-unverified",
                "A dispatched Git branch deletion has no conclusive completion evidence. Automatic retry is forbidden.");
        }
    }

    private async Task EnsureLiveGitWorkspaceMatchesAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        string expectedObjectId,
        CancellationToken cancellationToken)
    {
        if (_git is null)
            throw new WorkspaceIntegrityException("Git workspace cleanup requires a Git tool.");
        var definition = checkpoint.Definition;
        var repositoryRoot = definition.RepositoryRoot ??
            throw new WorkspaceIntegrityException("Git workspace checkpoint is missing its repository root.");
        var temporaryBranch = definition.TemporaryBranch ??
            throw new WorkspaceIntegrityException("Git workspace checkpoint is missing its temporary branch.");
        var markerRoot = definition.CanonicalRoot;
        var expectedReference = $"refs/heads/{temporaryBranch}";

        var registration = await _git.InspectWorktreeRegistrationAsync(
            repositoryRoot,
            markerRoot,
            cancellationToken);
        if (registration.Status != GitInspectionStatus.Found || registration.Registration is null)
            throw new WorkspaceIntegrityException("The expected Git worktree registration was not found.");
        var registered = registration.Registration;
        if (registered.IsBare || registered.IsDetached || registered.IsPrunable ||
            !PathEquals(registered.WorktreePath, markerRoot) ||
            !string.Equals(registered.BranchReference, expectedReference, StringComparison.Ordinal) ||
            !string.Equals(registered.HeadObjectId, expectedObjectId, StringComparison.OrdinalIgnoreCase))
            throw new WorkspaceIntegrityException("The Git worktree registration does not match the cleanup intent.");

        var reference = await _git.InspectReferenceAsync(repositoryRoot, expectedReference, cancellationToken);
        var worktreeRepositoryRoot = await _git.GetRepositoryRootAsync(markerRoot, cancellationToken);
        var worktreeReference = await _git.GetCurrentReferenceAsync(markerRoot, cancellationToken);
        var worktreeHead = await _git.GetHeadShaAsync(markerRoot, cancellationToken);
        if (reference.Status != GitInspectionStatus.Found ||
            !string.Equals(reference.ObjectId, expectedObjectId, StringComparison.OrdinalIgnoreCase) ||
            !PathEquals(worktreeRepositoryRoot, markerRoot) ||
            !string.Equals(worktreeReference, expectedReference, StringComparison.Ordinal) ||
            !string.Equals(worktreeHead, expectedObjectId, StringComparison.OrdinalIgnoreCase))
            throw new WorkspaceIntegrityException("The Git worktree HEAD or branch changed after cleanup intent was frozen.");
    }

    private async Task EnsureWorktreeRemovedAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        CancellationToken cancellationToken)
    {
        var definition = checkpoint.Definition;
        var markerRoot = definition.CanonicalRoot;
        var repositoryRoot = definition.RepositoryRoot!;
        var registration = await _git!.InspectWorktreeRegistrationAsync(
            repositoryRoot,
            markerRoot,
            cancellationToken);
        if (Directory.Exists(markerRoot) || File.Exists(markerRoot) ||
            registration.Status != GitInspectionStatus.Missing)
        {
            throw new WorkspaceIntegrityException(
                "The Git worktree path or registration still exists after cleanup.");
        }
    }

    private async Task EnsureCleanedPhysicalStateAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken)
    {
        var definition = checkpoint.Definition;
        var markerRoot = definition.CanonicalRoot;
        if (Directory.Exists(markerRoot) || File.Exists(markerRoot))
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "cleaned-workspace-physical-state-invalid");
            throw new WorkspaceIntegrityException("A cleaned checkpoint still has a physical workspace path.");
        }
        if (definition.Kind != WorkspaceIsolationKind.GitWorktree) return;
        if (_git is null || definition.RepositoryRoot is null || definition.TemporaryBranch is null ||
            checkpoint.CleanupIntent?.GitBranchHeadObjectId is not string expectedObjectId)
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "cleaned-workspace-physical-state-invalid");
            throw new WorkspaceIntegrityException("A cleaned Git checkpoint is missing frozen cleanup metadata.");
        }

        var registration = await _git.InspectWorktreeRegistrationAsync(
            definition.RepositoryRoot,
            markerRoot,
            cancellationToken);
        var referenceName = $"refs/heads/{definition.TemporaryBranch}";
        var reference = await _git.InspectReferenceAsync(
            definition.RepositoryRoot,
            referenceName,
            cancellationToken);
        var branchStateValid = checkpoint.CleanupIntent.Mode switch
        {
            WorkspaceCleanupMode.Delete => reference.Status == GitInspectionStatus.Missing,
            WorkspaceCleanupMode.PreserveGitBranch => reference.Status == GitInspectionStatus.Found &&
                string.Equals(reference.ObjectId, expectedObjectId, StringComparison.Ordinal),
            _ => false
        };
        if (registration.Status != GitInspectionStatus.Missing || !branchStateValid)
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "cleaned-workspace-physical-state-invalid");
            throw new WorkspaceIntegrityException(
                "The cleaned Git workspace registration or branch does not match its durable cleanup intent.");
        }
    }

    private async Task ValidateCleanupMarkerAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        CancellationToken cancellationToken)
    {
        var markerRoot = checkpoint.Definition.CanonicalRoot;
        if (!Directory.Exists(markerRoot))
            throw new WorkspaceIntegrityException("The active workspace directory is missing before cleanup intent was frozen.");
        var marker = await WorkspaceMarkerStore.ReadAsync(markerRoot, cancellationToken);
        WorkspaceMarkerStore.EnsureMatches(marker, checkpoint);
    }

    private Task<WorkspaceIntegrityException> CreateGitCleanupVerificationExceptionAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        AgentJournalExecutionLease lease,
        string message,
        Exception? innerException = null) =>
        CreateGitCleanupFailureAsync(
            checkpoint,
            lease,
            "git-worktree-cleanup-unverified",
            message,
            innerException);

    private async Task<WorkspaceIntegrityException> CreateGitCleanupFailureAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        AgentJournalExecutionLease lease,
        string reasonCode,
        string message,
        Exception? innerException = null)
    {
        await TryMarkManualRecoveryAsync(lease, checkpoint, reasonCode);
        return new WorkspaceIntegrityException(message, innerException);
    }

    private static bool IsFullGitObjectId(string objectId) =>
        objectId.Length is 40 or 64 && objectId.All(character =>
            (character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'));

    private async Task<WorkspaceHandle> CreateCheckpointManagedWorkspaceAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken)
    {
        var definition = checkpoint.Definition;
        var markerRoot = definition.CanonicalRoot;
        var dispatchFailureRecorded = false;
        try
        {
            if (definition.Kind == WorkspaceIsolationKind.GitWorktree)
            {
                if (_git is null || definition.RepositoryRoot is null || definition.TemporaryBranch is null)
                    throw new WorkspaceIntegrityException("Git workspace checkpoint cannot be created without a Git tool and repository metadata.");
                var currentHead = await _git.GetHeadShaAsync(definition.RepositoryRoot, cancellationToken);
                if (!string.Equals(currentHead, definition.BaseHeadSha, StringComparison.OrdinalIgnoreCase))
                    throw new WorkspaceIntegrityException("Repository HEAD changed before the durable worktree was created.");

                checkpoint = await _checkpoints.DispatchGitWorktreeCreationAsync(
                    lease,
                    definition.WorkspaceId,
                    definition.Generation,
                    cancellationToken);
                CommandResult create;
                try
                {
                    create = await _git.CreateWorktreeAsync(
                        definition.RepositoryRoot,
                        markerRoot,
                        definition.TemporaryBranch,
                        cancellationToken);
                }
                catch (CommandProcessOutcomeIndeterminateException)
                {
                    dispatchFailureRecorded = true;
                    await TryMarkManualRecoveryAsync(
                        lease,
                        checkpoint,
                        "git-worktree-creation-outcome-unverified");
                    throw;
                }
                catch (OperationCanceledException)
                {
                    dispatchFailureRecorded = true;
                    await TryMarkManualRecoveryAsync(
                        lease,
                        checkpoint,
                        "git-worktree-creation-command-failed");
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
                {
                    dispatchFailureRecorded = true;
                    await TryMarkManualRecoveryAsync(
                        lease,
                        checkpoint,
                        "git-worktree-creation-command-failed");
                    throw;
                }

                if (!create.IsSuccess)
                {
                    dispatchFailureRecorded = true;
                    await TryMarkManualRecoveryAsync(
                        lease,
                        checkpoint,
                        "git-worktree-creation-command-failed");
                    throw new InvalidOperationException("创建 Git worktree 失败：" + create.StandardError);
                }
                ResolveProjectRoot(markerRoot, definition.ProjectRelativePath, mustExist: true);
            }
            else
            {
                Directory.CreateDirectory(markerRoot);
                EnsureSafeWorkspaceRoot(markerRoot, requireExisting: true);
                await CopyDirectoryAsync(definition.CanonicalSourcePath, markerRoot, "durable", cancellationToken);
            }

            var marker = await WorkspaceMarkerStore.WriteAtomicAsync(
                markerRoot,
                WorkspaceMarkerStore.Create(definition),
                cancellationToken);
            checkpoint = await _checkpoints.ActivateAsync(
                lease,
                definition.WorkspaceId,
                definition.Generation,
                marker.Hash,
                cancellationToken);
            return CreateManagedHandle(checkpoint, lease, marker.Hash);
        }
        catch
        {
            if (!dispatchFailureRecorded && definition.Kind != WorkspaceIsolationKind.GitWorktree &&
                Directory.Exists(markerRoot) &&
                !File.Exists(Path.Combine(markerRoot, WorkspaceMarkerStore.FileName)))
            {
                await TryMarkManualRecoveryAsync(lease, checkpoint, "workspace-creation-incomplete");
            }
            throw;
        }
    }

    private async Task<WorkspaceHandle> RecoverCreatedGitWorktreeAsync(
        WorkspaceCheckpointSnapshot checkpoint,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken)
    {
        var definition = checkpoint.Definition;
        var markerRoot = definition.CanonicalRoot;
        try
        {
            EnsureSafeWorkspaceRoot(markerRoot, requireExisting: true);
            if (_git is null || definition.RepositoryRoot is null || definition.TemporaryBranch is null ||
                definition.BaseHeadSha is null)
            {
                throw new WorkspaceIntegrityException(
                    "Git workspace checkpoint is missing the immutable metadata required for recovery.");
            }

            var expectedReference = $"refs/heads/{definition.TemporaryBranch}";
            var registration = await _git.GetWorktreeRegistrationAsync(
                definition.RepositoryRoot,
                markerRoot,
                cancellationToken);
            if (registration is null || registration.IsBare || registration.IsDetached || registration.IsPrunable ||
                !PathEquals(registration.WorktreePath, markerRoot) ||
                !string.Equals(registration.BranchReference, expectedReference, StringComparison.Ordinal) ||
                !string.Equals(registration.HeadObjectId, definition.BaseHeadSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceIntegrityException(
                    "Existing workspace is not the exact clean Git worktree registered by the durable checkpoint.");
            }

            var worktreeRepositoryRoot = await _git.GetRepositoryRootAsync(markerRoot, cancellationToken);
            var worktreeReference = await _git.GetCurrentReferenceAsync(markerRoot, cancellationToken);
            var worktreeHead = await _git.GetHeadShaAsync(markerRoot, cancellationToken);
            var registeredBranchHead = await _git.GetReferenceObjectIdAsync(
                definition.RepositoryRoot,
                expectedReference,
                cancellationToken);
            if (!PathEquals(worktreeRepositoryRoot, markerRoot) ||
                !string.Equals(worktreeReference, expectedReference, StringComparison.Ordinal) ||
                !string.Equals(worktreeHead, definition.BaseHeadSha, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(registeredBranchHead, definition.BaseHeadSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceIntegrityException(
                    "Existing Git worktree HEAD, branch, or repository identity does not match the durable checkpoint.");
            }

            var status = await _git.StatusAsync(markerRoot, cancellationToken);
            if (!status.IsSuccess || !string.IsNullOrWhiteSpace(status.StandardOutput))
            {
                throw new WorkspaceIntegrityException(
                    "Existing Git worktree is not clean and cannot be adopted after an interrupted creation.");
            }
            ResolveProjectRoot(markerRoot, definition.ProjectRelativePath, mustExist: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            await TryMarkManualRecoveryAsync(lease, checkpoint, "git-worktree-creation-unverified");
            throw new WorkspaceIntegrityException(
                "Existing markerless Git worktree could not be proven to be the completed durable creation side effect.",
                exception);
        }

        var marker = await WorkspaceMarkerStore.WriteAtomicAsync(
            markerRoot,
            WorkspaceMarkerStore.Create(definition),
            cancellationToken);
        checkpoint = await _checkpoints.ActivateAsync(
            lease,
            definition.WorkspaceId,
            definition.Generation,
            marker.Hash,
            cancellationToken);
        return CreateManagedHandle(checkpoint, lease, marker.Hash);
    }

    private async Task<WorkspaceCheckpointDefinition> CreateCheckpointDefinitionAsync(
        AgentRunExecutionContext executionContext,
        AgentJournalExecutionLease lease,
        string canonicalSource,
        string target,
        CancellationToken cancellationToken)
    {
        var workspaceId = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var gitMetadata = await TryCreateGitMetadataAsync(
            executionContext.RunId,
            canonicalSource,
            target,
            cancellationToken);
        if (gitMetadata is not null)
        {
            return gitMetadata with
            {
                JobId = lease.JobId,
                RunId = executionContext.RunId,
                RunAttemptId = executionContext.RunAttemptId,
                AttemptNo = executionContext.AttemptNo,
                WorkspaceId = workspaceId,
                Generation = generation
            };
        }

        return new WorkspaceCheckpointDefinition
        {
            JobId = lease.JobId,
            RunId = executionContext.RunId,
            RunAttemptId = executionContext.RunAttemptId,
            AttemptNo = executionContext.AttemptNo,
            WorkspaceId = workspaceId,
            Generation = generation,
            CanonicalRoot = target,
            CanonicalSourcePath = canonicalSource,
            SourceIdentity = RepositoryPathIdentity.Compute(canonicalSource),
            Kind = WorkspaceIsolationKind.RestrictedCopy,
            ProjectRelativePath = "."
        };
    }

    private async Task<WorkspaceCheckpointDefinition?> TryCreateGitMetadataAsync(
        Guid runId,
        string sourcePath,
        string target,
        CancellationToken cancellationToken)
    {
        if (_git is null || !await _git.IsRepositoryAsync(sourcePath, cancellationToken)) return null;
        var repositoryRoot = await _git.GetRepositoryRootAsync(sourcePath, cancellationToken)
            ?? throw new InvalidOperationException("无法确定 Git 仓库根目录。");
        repositoryRoot = SafePathGuard.ValidateExistingDirectory(repositoryRoot);
        var safety = await _git.ValidateRepositorySafetyAsync(repositoryRoot, cancellationToken);
        if (!safety.IsSuccess)
            throw new InvalidOperationException("Git 仓库未通过 checkout 安全检查：" + safety.StandardError);
        var baseHead = await _git.GetHeadShaAsync(repositoryRoot, cancellationToken)
            ?? throw new InvalidOperationException("无法读取 Git HEAD。");
        var branch = await _git.GetCurrentBranchAsync(repositoryRoot, cancellationToken) ?? string.Empty;
        var status = await _git.StatusAsync(repositoryRoot, cancellationToken);
        if (!status.IsSuccess) throw new InvalidOperationException("无法记录原始工作区状态：" + status.StandardError);
        var relativeProject = NormalizeRelativeProjectPath(repositoryRoot, sourcePath);

        return new WorkspaceCheckpointDefinition
        {
            JobId = Guid.NewGuid(),
            RunId = runId,
            RunAttemptId = Guid.NewGuid(),
            AttemptNo = 1,
            WorkspaceId = Guid.NewGuid(),
            Generation = Guid.NewGuid(),
            CanonicalRoot = target,
            CanonicalSourcePath = sourcePath,
            SourceIdentity = RepositoryPathIdentity.Compute(sourcePath),
            Kind = WorkspaceIsolationKind.GitWorktree,
            ProjectRelativePath = relativeProject,
            RepositoryRoot = repositoryRoot,
            RepositoryIdentity = RepositoryPathIdentity.Compute(repositoryRoot),
            WorktreeRoot = target,
            TemporaryBranch = $"coding-agent/{runId:N}",
            BaseHeadSha = baseHead.Trim(),
            SourceBranch = branch,
            SourceStatus = status.StandardOutput
        };
    }

    private static WorkspaceHandle CreateLegacyHandle(
        string projectRoot,
        string sourcePath,
        WorkspaceCheckpointDefinition definition) => new(projectRoot, sourcePath, true)
        {
            Kind = WorkspaceIsolationKind.GitWorktree,
            RepositoryRoot = definition.RepositoryRoot,
            WorktreeRoot = definition.CanonicalRoot,
            MarkerRoot = definition.CanonicalRoot,
            TemporaryBranch = definition.TemporaryBranch,
            BaseHeadSha = definition.BaseHeadSha,
            SourceBranch = definition.SourceBranch,
            SourceStatus = definition.SourceStatus,
            SourceIdentity = definition.SourceIdentity,
            ProjectRelativePath = definition.ProjectRelativePath,
            RepositoryIdentity = definition.RepositoryIdentity
        };

    private static WorkspaceHandle CreateFinalizationHandle(
        WorkspaceCheckpointSnapshot checkpoint,
        AgentJournalExecutionLease lease)
    {
        var definition = checkpoint.Definition;
        return new WorkspaceHandle(
            ResolveProjectRoot(definition.CanonicalRoot, definition.ProjectRelativePath, mustExist: false),
            definition.CanonicalSourcePath,
            true)
        {
            Kind = definition.Kind,
            RepositoryRoot = definition.RepositoryRoot,
            WorktreeRoot = definition.Kind == WorkspaceIsolationKind.GitWorktree ? definition.CanonicalRoot : null,
            TemporaryBranch = definition.TemporaryBranch,
            BaseHeadSha = definition.BaseHeadSha,
            SourceBranch = definition.SourceBranch,
            SourceStatus = definition.SourceStatus,
            JobId = definition.JobId,
            RunId = definition.RunId,
            RunAttemptId = definition.RunAttemptId,
            AttemptNo = definition.AttemptNo,
            WorkspaceId = definition.WorkspaceId,
            Generation = definition.Generation,
            CheckpointManaged = true,
            MarkerRoot = definition.CanonicalRoot,
            MarkerHash = checkpoint.MarkerHash,
            SourceIdentity = definition.SourceIdentity,
            ProjectRelativePath = definition.ProjectRelativePath,
            RepositoryIdentity = definition.RepositoryIdentity,
            LastLeaseOwner = checkpoint.LastLeaseOwner,
            LastFencingToken = checkpoint.LastFencingToken,
            CheckpointLease = lease
        };
    }

    private static WorkspaceHandle CreateManagedHandle(
        WorkspaceCheckpointSnapshot checkpoint,
        AgentJournalExecutionLease lease,
        string markerHash)
    {
        var definition = checkpoint.Definition;
        var projectRoot = ResolveProjectRoot(definition.CanonicalRoot, definition.ProjectRelativePath, mustExist: true);
        return new WorkspaceHandle(projectRoot, definition.CanonicalSourcePath, true)
        {
            Kind = definition.Kind,
            RepositoryRoot = definition.RepositoryRoot,
            WorktreeRoot = definition.Kind == WorkspaceIsolationKind.GitWorktree ? definition.CanonicalRoot : null,
            TemporaryBranch = definition.TemporaryBranch,
            BaseHeadSha = definition.BaseHeadSha,
            SourceBranch = definition.SourceBranch,
            SourceStatus = definition.SourceStatus,
            JobId = definition.JobId,
            RunId = definition.RunId,
            RunAttemptId = definition.RunAttemptId,
            AttemptNo = definition.AttemptNo,
            WorkspaceId = definition.WorkspaceId,
            Generation = definition.Generation,
            CheckpointManaged = true,
            MarkerRoot = definition.CanonicalRoot,
            MarkerHash = markerHash,
            SourceIdentity = definition.SourceIdentity,
            ProjectRelativePath = definition.ProjectRelativePath,
            RepositoryIdentity = definition.RepositoryIdentity,
            LastLeaseOwner = checkpoint.LastLeaseOwner,
            LastFencingToken = checkpoint.LastFencingToken,
            CheckpointLease = lease
        };
    }

    private async Task ReleaseLegacyWorkspaceAsync(
        WorkspaceHandle workspace,
        bool preserveGitBranch,
        CancellationToken cancellationToken)
    {
        if (!workspace.IsTemporary || workspace.Preserve) return;
        cancellationToken.ThrowIfCancellationRequested();
        var deletionRoot = workspace.Kind == WorkspaceIsolationKind.GitWorktree
            ? workspace.WorktreeRoot ?? throw new WorkspaceIntegrityException("Git workspace handle is missing its worktree root.")
            : workspace.MarkerRoot ?? workspace.RootPath;
        EnsureSafeWorkspaceRoot(deletionRoot, requireExisting: Directory.Exists(deletionRoot));

        if (_sandboxLifecycle is not null)
            await _sandboxLifecycle.CleanupWorkspaceAsync(workspace.RootPath, cancellationToken);
        if (workspace.Kind == WorkspaceIsolationKind.GitWorktree && _git is not null &&
            workspace.RepositoryRoot is not null && workspace.TemporaryBranch is not null)
        {
            var result = preserveGitBranch
                ? await _git.RemoveWorktreePreserveBranchAsync(
                    workspace.RepositoryRoot,
                    deletionRoot,
                    workspace.TemporaryBranch,
                    cancellationToken)
                : await _git.RemoveWorktreeAsync(
                    workspace.RepositoryRoot,
                    deletionRoot,
                    workspace.TemporaryBranch,
                    cancellationToken);
            if (!result.IsSuccess && Directory.Exists(deletionRoot))
                throw new IOException((preserveGitBranch ? "归档" : "清理") + " Git worktree 失败：" + result.StandardError);
            return;
        }
        await _deleteWorkspaceTree(deletionRoot, cancellationToken);
    }

    private async Task CopyDirectoryAsync(
        string source,
        string destination,
        string telemetryMode,
        CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var observedEntries = 0;
        var observedFiles = 0;
        long completedBytes = 0;
        try
        {
            source = SafePathGuard.ValidateExistingDirectory(source);
            var pending = new Stack<(string Source, string Destination)>();
            pending.Push((source, destination));
            while (pending.TryPop(out var item))
            {
                cancellationToken.ThrowIfCancellationRequested();
                SafePathGuard.EnsureContainedPath(source, item.Source, targetMustExist: true);
                if (SafePathGuard.IsReparsePoint(item.Source))
                    throw new UnauthorizedAccessException(WorkspaceReparsePointRejectedMessage);

                Directory.CreateDirectory(item.Destination);
                EnsureSafeWorkspaceRoot(destination, requireExisting: true);
                var entries = EnumerateWorkspaceEntries(
                    source,
                    item.Source,
                    ref observedEntries,
                    cancellationToken);

                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var normalizedEntry = Path.GetFullPath(entry);
                    if (!SafePathGuard.IsContained(normalizedEntry, source))
                        throw new UnauthorizedAccessException(WorkspaceSourceContainmentRejectedMessage);

                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(normalizedEntry);
                    }
                    catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
                    {
                        throw CreateWorkspaceEnumerationException(exception);
                    }

                    // Count links and ignored entries against the global budget, but never follow them.
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    SafePathGuard.EnsureContainedPath(source, normalizedEntry, targetMustExist: true);
                    var name = Path.GetFileName(normalizedEntry);
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!Ignored.Contains(name))
                            pending.Push((normalizedEntry, Path.Combine(item.Destination, name)));
                        continue;
                    }

                    if (string.Equals(name, WorkspaceMarkerStore.FileName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (++observedFiles > _maxWorkspaceFiles)
                    {
                        throw new IOException(
                            $"{WorkspaceFileCountLimitExceededMessagePrefix}{_maxWorkspaceFiles}。");
                    }

                    await using var output = new FileStream(
                        Path.Combine(item.Destination, name),
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        81920,
                        FileOptions.Asynchronous);
                    var copiedFileBytes = await SafeFileAccess.CopyFileWithinLimitsAsync(
                        source,
                        normalizedEntry,
                        output,
                        _maxWorkspaceFileBytes,
                        _maxWorkspaceBytes - completedBytes,
                        cancellationToken);
                    completedBytes += copiedFileBytes;
                }
            }
        }
        catch (OperationCanceledException)
        {
            RecordRestrictedWorkspaceMaterialization(
                telemetryMode,
                "cancelled",
                "cancelled",
                startedAt,
                observedEntries,
                observedFiles,
                completedBytes);
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            var classification = ClassifyRestrictedWorkspaceMaterializationFailure(exception);
            RecordRestrictedWorkspaceMaterialization(
                telemetryMode,
                classification.Outcome,
                classification.Reason,
                startedAt,
                observedEntries,
                observedFiles,
                completedBytes);
            throw;
        }

        RecordRestrictedWorkspaceMaterialization(
            telemetryMode,
            "completed",
            "none",
            startedAt,
            observedEntries,
            observedFiles,
            completedBytes);
    }

    private static void RecordRestrictedWorkspaceMaterialization(
        string mode,
        string outcome,
        string reason,
        long startedAt,
        int entriesObserved,
        int filesObserved,
        long bytesCompleted) =>
        AgentDiagnostics.TryRecordRestrictedWorkspaceMaterialization(
            mode,
            outcome,
            reason,
            Stopwatch.GetElapsedTime(startedAt).TotalSeconds,
            entriesObserved,
            filesObserved,
            bytesCompleted);

    internal static (string Outcome, string Reason) ClassifyRestrictedWorkspaceMaterializationFailure(
        Exception exception)
    {
        if (exception is IOException ioException)
        {
            if (string.Equals(ioException.Message, WorkspaceTreeEntryLimitExceededMessage, StringComparison.Ordinal))
                return ("rejected", "tree-entry-limit");
            if (ioException.Message.StartsWith(
                WorkspaceFileCountLimitExceededMessagePrefix,
                StringComparison.Ordinal))
            {
                return ("rejected", "file-count-limit");
            }
            if (string.Equals(ioException.Message, WorkspaceFileByteLimitExceededMessage, StringComparison.Ordinal))
                return ("rejected", "file-byte-limit");
            if (string.Equals(ioException.Message, WorkspaceTotalByteLimitExceededMessage, StringComparison.Ordinal))
                return ("rejected", "total-byte-limit");
            if (string.Equals(ioException.Message, WorkspaceEnumerationFailedMessage, StringComparison.Ordinal))
                return ("failed", "enumeration-failure");
            return ("failed", "io-failure");
        }

        if (exception is UnauthorizedAccessException unauthorizedAccessException)
        {
            if (string.Equals(
                unauthorizedAccessException.Message,
                WorkspaceReparsePointRejectedMessage,
                StringComparison.Ordinal))
            {
                return ("rejected", "reparse-point");
            }
            if (string.Equals(
                    unauthorizedAccessException.Message,
                    WorkspaceSourceContainmentRejectedMessage,
                    StringComparison.Ordinal) ||
                string.Equals(
                    unauthorizedAccessException.Message,
                    WorkspaceSourceDirectoryDriftRejectedMessage,
                    StringComparison.Ordinal))
            {
                return ("rejected", "source-containment");
            }
            if (string.Equals(
                unauthorizedAccessException.Message,
                WorkspaceEnumerationFailedMessage,
                StringComparison.Ordinal))
            {
                return ("failed", "enumeration-failure");
            }
            return ("rejected", "security-boundary");
        }

        return ("failed", "unexpected");
    }

    private List<string> EnumerateWorkspaceEntries(
        string sourceRoot,
        string currentDirectory,
        ref int observedEntries,
        CancellationToken cancellationToken)
    {
        IEnumerator<string> enumerator;
        try
        {
            enumerator = Directory.EnumerateFileSystemEntries(currentDirectory, "*", new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = false,
                ReturnSpecialDirectories = false,
                AttributesToSkip = 0
            }).GetEnumerator();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw CreateWorkspaceEnumerationException(exception);
        }

        var entries = new List<string>(Math.Min(4_096, _maxWorkspaceTreeEntries - observedEntries));
        using (enumerator)
        {
            while (MoveNextWorkspaceEntry(enumerator))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (observedEntries >= _maxWorkspaceTreeEntries)
                    throw new IOException(WorkspaceTreeEntryLimitExceededMessage);
                observedEntries++;
                entries.Add(enumerator.Current);
            }
        }

        // The enumerated directory may have been swapped while its entries were read.
        SafePathGuard.EnsureContainedPath(sourceRoot, currentDirectory, targetMustExist: true);
        if (SafePathGuard.IsReparsePoint(currentDirectory))
            throw new UnauthorizedAccessException(WorkspaceSourceDirectoryDriftRejectedMessage);
        return entries;
    }

    private static bool MoveNextWorkspaceEntry(IEnumerator<string> enumerator)
    {
        try
        {
            return enumerator.MoveNext();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw CreateWorkspaceEnumerationException(exception);
        }
    }

    private static Exception CreateWorkspaceEnumerationException(Exception inner) => inner switch
    {
        UnauthorizedAccessException => new UnauthorizedAccessException(WorkspaceEnumerationFailedMessage, inner),
        _ => new IOException(WorkspaceEnumerationFailedMessage, inner)
    };

    private string GetTargetRoot(Guid runId, bool createBaseRoot)
    {
        var baseRoot = GetWorkspaceBaseRoot(createBaseRoot);
        var target = NormalizeCanonicalPath(Path.Combine(baseRoot, runId.ToString("N")));
        EnsureDirectChild(baseRoot, target);
        return target;
    }

    private string GetWorkspaceBaseRoot(bool create)
    {
        var baseRoot = _workspaceBaseRoot;
        if (create) Directory.CreateDirectory(baseRoot);
        if (Directory.Exists(baseRoot)) SafePathGuard.ValidateExistingDirectory(baseRoot);
        return baseRoot;
    }

    private void EnsureSafeWorkspaceRoot(string path, bool requireExisting)
    {
        var baseRoot = GetWorkspaceBaseRoot(create: false);
        var canonical = NormalizeCanonicalPath(path);
        EnsureDirectChild(baseRoot, canonical);
        if (requireExisting)
            SafePathGuard.ValidateExistingDirectory(canonical);
        else if (File.Exists(canonical))
            throw new WorkspaceIntegrityException("Workspace cleanup target is a file.");
    }

    private static void EnsureDirectChild(string baseRoot, string target)
    {
        var relative = Path.GetRelativePath(baseRoot, target);
        if (relative == "." || Path.IsPathRooted(relative) ||
            relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.Contains(Path.DirectorySeparatorChar) || relative.Contains(Path.AltDirectorySeparatorChar))
            throw new WorkspaceIntegrityException("Workspace path is outside the configured root or is not a direct run directory.");
    }

    private static string ResolveProjectRoot(string markerRoot, string relativeProject, bool mustExist)
    {
        var root = NormalizeCanonicalPath(markerRoot);
        var projectRoot = relativeProject == "."
            ? root
            : NormalizeCanonicalPath(Path.Combine(root, relativeProject));
        if (!SafePathGuard.IsContained(projectRoot, root))
            throw new WorkspaceIntegrityException("Workspace project path escapes the marker root.");
        if (mustExist) SafePathGuard.ValidateExistingDirectory(projectRoot);
        return projectRoot;
    }

    private static string NormalizeRelativeProjectPath(string repositoryRoot, string sourcePath)
    {
        var relative = Path.GetRelativePath(repositoryRoot, sourcePath);
        if (relative == ".") return ".";
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("项目路径不在 Git 仓库根目录内。");
        return relative;
    }

    private static void ValidateExecutionIdentity(
        AgentRunExecutionContext executionContext,
        AgentJournalExecutionLease lease)
    {
        if (executionContext.RunId != lease.RunId || executionContext.RunAttemptId != lease.RunAttemptId ||
            executionContext.AttemptNo != lease.AttemptNo)
            throw new WorkspaceCheckpointException("Run execution context does not match the current journal lease.");
    }

    private static void ValidateCheckpointExecutionIdentity(
        WorkspaceCheckpointSnapshot checkpoint,
        AgentRunExecutionContext executionContext,
        AgentJournalExecutionLease lease)
    {
        var definition = checkpoint.Definition;
        if (definition.JobId != lease.JobId || definition.RunId != executionContext.RunId ||
            definition.RunAttemptId != executionContext.RunAttemptId ||
            definition.AttemptNo != executionContext.AttemptNo ||
            definition.WorkspaceId == Guid.Empty || definition.Generation == Guid.Empty)
            throw new WorkspaceIntegrityException(
                "Durable workspace checkpoint identity does not match the finalizing run attempt.");
    }

    private static void ValidateCheckpointIdentity(
        WorkspaceCheckpointSnapshot checkpoint,
        WorkspaceCheckpointDefinition proposed,
        string expectedRoot)
    {
        var definition = checkpoint.Definition;
        if (definition.JobId != proposed.JobId || definition.RunId != proposed.RunId ||
            definition.RunAttemptId != proposed.RunAttemptId || definition.AttemptNo != proposed.AttemptNo ||
            definition.WorkspaceId == Guid.Empty || definition.Generation == Guid.Empty ||
            definition.Kind != proposed.Kind || !PathEquals(definition.CanonicalRoot, expectedRoot) ||
            !string.Equals(definition.SourceIdentity, proposed.SourceIdentity, StringComparison.Ordinal) ||
            !string.Equals(definition.ProjectRelativePath, proposed.ProjectRelativePath, StringComparison.Ordinal) ||
            !string.Equals(definition.RepositoryIdentity, proposed.RepositoryIdentity, StringComparison.Ordinal))
            throw new WorkspaceIntegrityException("Durable workspace checkpoint identity does not match this run and source.");
    }

    private static void EnsureHandleMatchesCheckpoint(
        WorkspaceHandle workspace,
        WorkspaceCheckpointSnapshot checkpoint)
    {
        var definition = checkpoint.Definition;
        if (workspace.JobId != definition.JobId || workspace.RunId != definition.RunId ||
            workspace.RunAttemptId != definition.RunAttemptId || workspace.AttemptNo != definition.AttemptNo ||
            workspace.WorkspaceId != definition.WorkspaceId || workspace.Generation != definition.Generation ||
            workspace.Kind != definition.Kind || !PathEquals(workspace.MarkerRoot, definition.CanonicalRoot) ||
            !string.Equals(workspace.SourceIdentity, definition.SourceIdentity, StringComparison.Ordinal))
            throw new WorkspaceIntegrityException("Workspace handle identity does not match its durable checkpoint.");
    }

    private async Task TryMarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        WorkspaceCheckpointSnapshot checkpoint,
        string reasonCode)
    {
        try
        {
            await _checkpoints.MarkManualRecoveryAsync(
                lease,
                checkpoint.Definition.WorkspaceId,
                checkpoint.Definition.Generation,
                reasonCode,
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            // Best effort only: the original integrity or fencing failure remains the caller-visible cause.
        }
    }

    private static string NormalizeCanonicalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return root is not null && string.Equals(full, root, comparison)
            ? full
            : Path.TrimEndingDirectorySeparator(full);
    }

    private static bool PathEquals(string? left, string? right) => left is not null && right is not null &&
        string.Equals(
            NormalizeCanonicalPath(left),
            NormalizeCanonicalPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

}



