using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Abstractions;

public interface IFileTool
{
    Task<IReadOnlyList<string>> ListFilesAsync(string projectPath, CancellationToken cancellationToken);
    Task<string> ReadFileAsync(string projectPath, string relativePath, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectSearchResult>> SearchFilesAsync(string projectPath, string query, int limit, CancellationToken cancellationToken);
    Task<string> ComputeFileHashAsync(string projectPath, string relativePath, CancellationToken cancellationToken);
}

public sealed record ShellCommand(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    TimeSpan? Timeout = null,
    IReadOnlyDictionary<string, string?>? EnvironmentVariables = null,
    string? ExternalExecutionIdentity = null,
    bool ClearInheritedEnvironment = false);

/// <summary>
/// Signals that a host process was started but its terminal state could not be proven. Callers must
/// not synthesize a terminal command receipt, retry the side effect, or run cleanup that could race
/// the still-running process.
/// </summary>
public sealed class CommandProcessOutcomeIndeterminateException : Exception
{
    public CommandProcessOutcomeIndeterminateException(string message) : base(message)
    {
    }

    /// <summary>Retains an adapter's original exception when surfacing its nested uncertainty signal.</summary>
    public CommandProcessOutcomeIndeterminateException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public enum CommandDispatchReconciliationStatus : byte
{
    Unsupported = 0,
    NotFound = 1,
    Running = 2,
    Completed = 3,
    IdentityConflict = 4,
    Unavailable = 5
}

/// <summary>
/// Result of reconciling a command that was durably marked Dispatched but has no result receipt.
/// Completed must carry the exact logical command result. All other states must omit Result and use
/// only a bounded, non-sensitive error code.
/// </summary>
public sealed record CommandDispatchReconciliation
{
    public required CommandDispatchReconciliationStatus Status { get; init; }
    public CommandResult? Result { get; init; }
    public string? ErrorCode { get; init; }
}

public interface IShellTool
{
    Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken);

    Task<CommandDispatchReconciliation> ReconcileAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken) =>
        Task.FromResult(new CommandDispatchReconciliation
        {
            Status = CommandDispatchReconciliationStatus.Unsupported,
            ErrorCode = "backend-reconciliation-unsupported"
        });

    Task CleanupExternalExecutionAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken) => Task.CompletedTask;
}

public interface IDotnetTool
{
    Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken);
    Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken);
    Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken);

    Task<CommandResult> RestoreAsync(
        string projectPath,
        DurableOperationContext operation,
        CancellationToken cancellationToken) =>
        RestoreAsync(projectPath, cancellationToken);

    Task<CommandResult> BuildAsync(
        string projectPath,
        DurableOperationContext operation,
        CancellationToken cancellationToken) =>
        BuildAsync(projectPath, cancellationToken);

    Task<CommandResult> TestAsync(
        string projectPath,
        DurableOperationContext operation,
        CancellationToken cancellationToken) =>
        TestAsync(projectPath, cancellationToken);

    Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesAsync(
        string projectPath,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, CommandResult>>(
            new Dictionary<string, CommandResult>(StringComparer.OrdinalIgnoreCase));

    Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesAsync(
        string projectPath,
        DurableOperationContext operation,
        CancellationToken cancellationToken) =>
        RunConfiguredQualityGatesAsync(projectPath, cancellationToken);
}

public sealed record GitCommitObjectResult
{
    public required CommandExecutionStatus Status { get; init; }
    public string? CommitObjectId { get; init; }
    public string? StandardError { get; init; }

    public bool IsSuccess =>
        Status == CommandExecutionStatus.Succeeded && !string.IsNullOrWhiteSpace(CommitObjectId);
}

public enum GitReferenceUpdateStatus
{
    Updated = 0,
    AlreadyUpdated = 1,
    Conflict = 2,
    Failed = 3,
    Indeterminate = 4
}

public sealed record GitReferenceUpdateResult
{
    public required GitReferenceUpdateStatus Status { get; init; }
    public required string ReferenceName { get; init; }
    public string? ObservedObjectId { get; init; }
    public string? StandardError { get; init; }

    public bool IsSuccess => Status is GitReferenceUpdateStatus.Updated or GitReferenceUpdateStatus.AlreadyUpdated;
}

/// <summary>
/// Stable identity returned from <c>git worktree list --porcelain -z</c>. The record is deliberately
/// limited to fields needed to prove that a physical workspace is still registered to the expected
/// repository, branch, and commit before a durable workspace checkpoint adopts it.
/// </summary>
public sealed record GitWorktreeRegistration
{
    public required string WorktreePath { get; init; }
    public required string HeadObjectId { get; init; }
    public string? BranchReference { get; init; }
    public required bool IsBare { get; init; }
    public required bool IsDetached { get; init; }
    public required bool IsLocked { get; init; }
    public required bool IsPrunable { get; init; }
}

public enum GitInspectionStatus
{
    Found = 0,
    Missing = 1,
    Failed = 2
}

public sealed record GitWorktreeInspectionResult
{
    public required GitInspectionStatus Status { get; init; }
    public GitWorktreeRegistration? Registration { get; init; }
    public string? StandardError { get; init; }
}

public sealed record GitReferenceInspectionResult
{
    public required GitInspectionStatus Status { get; init; }
    public required string ReferenceName { get; init; }
    public string? ObjectId { get; init; }
    public string? StandardError { get; init; }
}

/// <summary>
/// Process-scoped custody over a checked-out Git worktree. Implementations keep Git's own HEAD and
/// index transactions open so ordinary checkout/reset/index mutations fail while source patches are
/// being validated. This is a defensive barrier, not a replacement for exclusive repository mounts.
/// </summary>
public interface IGitWorktreeCustodyLease : IAsyncDisposable
{
    CancellationToken CustodyLostToken { get; }

    ValueTask EnsureActiveAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Releases only the HEAD transaction immediately before the coordinator performs the atomic
    /// target-reference compare-and-swap. The index transaction remains active.
    /// </summary>
    Task ReleaseHeadReferenceGuardAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reacquires and verifies the HEAD transaction after the reference compare-and-swap and before
    /// the terminal journal checkpoint.
    /// </summary>
    Task ReacquireHeadReferenceGuardAsync(
        string expectedReferenceName,
        CancellationToken cancellationToken);
}

public sealed class GitWorktreeCustodyUnavailableException(string message, Exception? innerException = null)
    : DurableOperationException(message, innerException);

public sealed class GitWorktreeCustodyLostException(string message, Exception? innerException = null)
    : DurableOperationException(message, innerException);

public interface IGitTool
{
    Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken);
    Task<CommandResult> ValidateRepositorySafetyAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded, FileName = "git", Arguments = "safety-check", ExitCode = 0 });
    Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken);
    Task<string?> GetHeadCommitMessageAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    Task<string?> GetCommitMessageAsync(string projectPath, string revision, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    Task<string?> GetCommitParentShaAsync(string projectPath, string revision, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    Task<string?> GetTreeShaAsync(string projectPath, string revision, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    Task<bool> IsAncestorAsync(string projectPath, string ancestorRevision, string descendantRevision, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken);
    Task<CommandResult> DiffAsync(string projectPath, string baseRevision, string targetRevision, CancellationToken cancellationToken) =>
        Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Rejected, StandardError = "Revision diff is not supported." });
    Task<CommandResult> CommitAsync(string projectPath, string message, IReadOnlyCollection<string> relativePaths, CancellationToken cancellationToken);
    bool SupportsAtomicReferenceUpdates => false;
    bool SupportsWorktreeCustody => false;
    Task<IGitWorktreeCustodyLease> AcquireWorktreeCustodyAsync(
        string projectPath,
        string expectedReferenceName,
        IProjectLockLease mutationLease,
        TimeSpan acquisitionTimeout,
        CancellationToken cancellationToken) =>
        Task.FromException<IGitWorktreeCustodyLease>(new GitWorktreeCustodyUnavailableException(
            "Git worktree custody is not supported."));
    Task<string?> GetCurrentReferenceAsync(string projectPath, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);
    Task<string?> GetReferenceObjectIdAsync(
        string projectPath,
        string referenceName,
        CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);
    Task<GitCommitObjectResult> CreateCommitObjectAsync(
        string projectPath,
        string message,
        IReadOnlyCollection<string> relativePaths,
        string parentObjectId,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken) =>
        Task.FromResult(new GitCommitObjectResult
        {
            Status = CommandExecutionStatus.Rejected,
            StandardError = "Atomic Git commit-object creation is not supported."
        });
    Task<GitReferenceUpdateResult> CompareExchangeReferenceAsync(
        string projectPath,
        string referenceName,
        string newObjectId,
        string expectedOldObjectId,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken) =>
        Task.FromResult(new GitReferenceUpdateResult
        {
            Status = GitReferenceUpdateStatus.Failed,
            ReferenceName = referenceName,
            StandardError = "Atomic Git reference update is not supported."
        });
    Task<CommandResult> CommitAsync(
        string projectPath,
        string message,
        IReadOnlyCollection<string> relativePaths,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken) =>
        CommitAsync(projectPath, message, relativePaths, cancellationToken);
    Task<string?> GetRepositoryRootAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    Task<string?> GetCurrentBranchAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    Task<GitWorktreeRegistration?> GetWorktreeRegistrationAsync(
        string repositoryRoot,
        string worktreePath,
        CancellationToken cancellationToken) =>
        Task.FromResult<GitWorktreeRegistration?>(null);
    Task<GitWorktreeInspectionResult> InspectWorktreeRegistrationAsync(
        string repositoryRoot,
        string worktreePath,
        CancellationToken cancellationToken) =>
        Task.FromResult(new GitWorktreeInspectionResult
        {
            Status = GitInspectionStatus.Failed,
            StandardError = "Git worktree inspection is not supported."
        });
    Task<GitReferenceInspectionResult> InspectReferenceAsync(
        string repositoryRoot,
        string referenceName,
        CancellationToken cancellationToken) =>
        Task.FromResult(new GitReferenceInspectionResult
        {
            Status = GitInspectionStatus.Failed,
            ReferenceName = referenceName,
            StandardError = "Git reference inspection is not supported."
        });
    Task<GitReferenceUpdateResult> DeleteReferenceIfMatchesAsync(
        string repositoryRoot,
        string referenceName,
        string expectedObjectId,
        CancellationToken cancellationToken) =>
        Task.FromResult(new GitReferenceUpdateResult
        {
            Status = GitReferenceUpdateStatus.Failed,
            ReferenceName = referenceName,
            StandardError = "Atomic Git reference deletion is not supported."
        });
    Task<CommandResult> StatusAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Rejected, StandardError = "Git status is not supported." });
    Task<CommandResult> CreateWorktreeAsync(string repositoryRoot, string worktreePath, string branchName, CancellationToken cancellationToken) => Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Rejected, StandardError = "Git worktree is not supported." });
    Task<CommandResult> RemoveWorktreeAsync(string repositoryRoot, string worktreePath, string branchName, CancellationToken cancellationToken) => Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Rejected, StandardError = "Git worktree cleanup is not supported." });
    Task<CommandResult> RemoveWorktreePreserveBranchAsync(string repositoryRoot, string worktreePath, string branchName, CancellationToken cancellationToken) => Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Rejected, StandardError = "Git worktree archival is not supported." });
    Task<IReadOnlyList<string>> GetChangedFilesAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);
    Task<IReadOnlyList<string>?> GetChangedFilesBetweenAsync(
        string projectPath,
        string baseRevision,
        string targetRevision,
        CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>?>(null);
    Task<CommandResult> CherryPickAsync(string repositoryRoot, string commitSha, CancellationToken cancellationToken) => Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Rejected, StandardError = "Cherry-pick is not supported." });
    Task<CommandResult> AbortCherryPickAsync(string repositoryRoot, CancellationToken cancellationToken) => Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Rejected, StandardError = "Cherry-pick abort is not supported." });
}

public sealed record PatchSetMutationRequest(
    DurableOperationContext Context,
    string ProjectPath,
    IReadOnlyList<CodePatch> Patches,
    IReadOnlyCollection<string> AllowedPaths,
    SourceIntegrationMutationPhase Phase);

public sealed class PatchSetStateConflictException(string relativePathSha256)
    : Exception($"Patch-set file state conflicts with both durable before/after states. RelativePathSha256={relativePathSha256}")
{
    public string RelativePathSha256 { get; } = relativePathSha256;
}


public interface IPatchApplier
{
    Task<PatchRollbackToken> ApplyAsync(string projectPath, CodePatch patch, IReadOnlyCollection<string> allowedPaths, CancellationToken cancellationToken);

    Task<PatchRollbackToken> ApplyAsync(
        string projectPath,
        CodePatch patch,
        IReadOnlyCollection<string> allowedPaths,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken) =>
        ApplyAsync(projectPath, patch, allowedPaths, cancellationToken);

    Task RollbackAsync(PatchRollbackToken token, CancellationToken cancellationToken);

    Task RollbackAsync(
        PatchRollbackToken token,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken) =>
        RollbackAsync(token, cancellationToken);

    async Task ApplyPatchSetAsync(
        PatchSetMutationRequest request,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var patch in request.Patches)
        {
            await ApplyAsync(
                request.ProjectPath,
                patch,
                request.AllowedPaths,
                mutationLease,
                cancellationToken);
        }
    }
}







