using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;
using CodingAgent.Infrastructure.Workspaces;

namespace CodingAgent.UnitTests;

public sealed class GitWorktreeWorkspaceManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-worktree-tests", Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _project;
    private readonly string _workspaces;

    public GitWorktreeWorkspaceManagerTests()
    {
        _repo = Path.Combine(_root, "repo");
        _project = Path.Combine(_repo, "Project");
        _workspaces = Path.Combine(_root, "worktrees");
        Directory.CreateDirectory(_project);
        RunGit(_repo, "init");
        RunGit(_repo, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(_project, "A.cs"), "committed A\n");
        File.WriteAllText(Path.Combine(_project, "B.cs"), "committed B\n");
        RunGit(_repo, "add", ".");
        RunGit(_repo, "-c", "user.name=Coding Agent Tests", "-c", "user.email=tests@example.invalid", "commit", "-m", "initial");
    }

    [Fact]
    public async Task Worktree_IsolatesChangesAndPreservesDirtyStagedAndUntrackedSourceState()
    {
        File.WriteAllText(Path.Combine(_project, "A.cs"), "dirty unstaged A\n");
        File.WriteAllText(Path.Combine(_project, "B.cs"), "dirty staged B\n");
        RunGit(_repo, "add", "Project/B.cs");
        File.WriteAllText(Path.Combine(_repo, "untracked.txt"), "keep me\n");
        var statusBefore = RunGit(_repo, "status", "--porcelain=v1", "--untracked-files=all");
        var headBefore = RunGit(_repo, "rev-parse", "HEAD").Trim();

        var options = new AgentOptions { WorkspaceRoot = _workspaces };
        var shell = new ShellTool(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root], AllowedExecutables = ["git"] }, options);
        var git = new GitTool(shell);
        var sut = new WorkspaceManager(options, git);
        var handle = await sut.CreateIsolatedWorkspaceAsync(Guid.NewGuid(), _project, CancellationToken.None);
        try
        {
            Assert.Equal(WorkspaceIsolationKind.GitWorktree, handle.Kind);
            Assert.Equal(_repo, handle.RepositoryRoot, ignoreCase: true);
            Assert.Equal(headBefore, handle.BaseHeadSha);
            Assert.Equal(statusBefore, handle.SourceStatus);
            Assert.Equal("committed A\n", await File.ReadAllTextAsync(Path.Combine(handle.RootPath, "A.cs")));
            Assert.Equal("committed B\n", await File.ReadAllTextAsync(Path.Combine(handle.RootPath, "B.cs")));

            await File.WriteAllTextAsync(Path.Combine(handle.RootPath, "A.cs"), "agent A\n");
            await File.WriteAllTextAsync(Path.Combine(handle.RootPath, "New.cs"), "agent new\n");
            Assert.Equal("dirty unstaged A\n", await File.ReadAllTextAsync(Path.Combine(_project, "A.cs")));
            Assert.False(File.Exists(Path.Combine(_project, "New.cs")));
            Assert.Equal(statusBefore, RunGit(_repo, "status", "--porcelain=v1", "--untracked-files=all"));
            Assert.Equal(headBefore, RunGit(_repo, "rev-parse", "HEAD").Trim());

        }
        finally
        {
            await sut.DeleteWorkspaceAsync(handle, CancellationToken.None);
        }

        Assert.False(Directory.Exists(handle.WorktreeRoot!));
        Assert.DoesNotContain(handle.TemporaryBranch!, RunGit(_repo, "branch", "--list", handle.TemporaryBranch!), StringComparison.Ordinal);
        Assert.Equal(statusBefore, RunGit(_repo, "status", "--porcelain=v1", "--untracked-files=all"));
        Assert.Equal("dirty staged B\n", await File.ReadAllTextAsync(Path.Combine(_project, "B.cs")));
    }

    [Fact]
    public async Task Worktree_RejectsUnsafeAttributesBeforeCheckout()
    {
        File.WriteAllText(Path.Combine(_repo, ".gitattributes"), "*.cs filter=evil\n");
        var runId = Guid.NewGuid();
        var options = new AgentOptions { WorkspaceRoot = _workspaces };
        var shell = new ShellTool(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root], AllowedExecutables = ["git"] }, options);
        var sut = new WorkspaceManager(options, new GitTool(shell, options));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CreateIsolatedWorkspaceAsync(runId, _project, CancellationToken.None));

        Assert.Contains("安全检查", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_workspaces, runId.ToString("N"))));
        Assert.DoesNotContain($"coding-agent/{runId:N}", RunGit(_repo, "branch", "--list"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DurableAcquire_RecoversRegisteredCleanWorktreeCreatedBeforeMarkerWrite()
    {
        var identity = CreateExecutionIdentity();
        var target = Path.Combine(_workspaces, identity.Context.RunId.ToString("N"));
        var branch = $"coding-agent/{identity.Context.RunId:N}";
        var baseHead = RunGit(_repo, "rev-parse", "HEAD").Trim();
        var definition = CreateGitDefinition(identity, target, branch, baseHead);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, definition);
        RunGit(_repo, "worktree", "add", "-b", branch, target, "HEAD");
        var git = CreateGitTool();
        var manager = CreateDurableManager(store, git);

        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _project,
            CancellationToken.None);

        var snapshot = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.Active, snapshot.State);
        Assert.Equal(definition.WorkspaceId, handle.WorkspaceId);
        Assert.Equal(definition.Generation, handle.Generation);
        Assert.Equal(target, handle.WorktreeRoot, ignoreCase: true);
        Assert.Equal(Path.Combine(target, "Project"), handle.RootPath, ignoreCase: true);
        Assert.True(File.Exists(Path.Combine(target, ".coding-agent-workspace.json")));
        Assert.Equal(branch, RunGit(target, "branch", "--show-current").Trim());
        Assert.Equal(baseHead, RunGit(target, "rev-parse", "HEAD").Trim());
        var cleanStatus = await git.StatusAsync(target, CancellationToken.None);
        Assert.True(cleanStatus.IsSuccess, cleanStatus.StandardError);
        Assert.Equal(string.Empty, cleanStatus.StandardOutput);
        Assert.Empty(await git.GetChangedFilesAsync(target, CancellationToken.None));

        File.WriteAllText(Path.Combine(target, "Project", "A.cs"), "agent change\n");
        var changedStatus = await git.StatusAsync(target, CancellationToken.None);
        var changedFiles = await git.GetChangedFilesAsync(target, CancellationToken.None);
        Assert.DoesNotContain(".coding-agent-workspace.json", changedStatus.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(["Project/A.cs"], changedFiles);

        await manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None);
        Assert.False(Directory.Exists(target));
        Assert.DoesNotContain(branch, RunGit(_repo, "branch", "--list", branch), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DurableAcquire_CancellationAfterRealWorktreeCreateRecoversWithoutRedispatch()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        using var cancellation = new CancellationTokenSource();
        var inner = CreateGitTool();
        var interrupting = new CancelAfterSuccessfulCreateGitTool(inner, cancellation);
        var manager = CreateDurableManager(store, interrupting);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.AcquireIsolatedWorkspaceAsync(
                identity.Context,
                identity.Lease,
                _project,
                cancellation.Token));

        var dispatched = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.GitWorktreeCreateDispatched, dispatched.State);
        Assert.Null(dispatched.ManualRecoveryReason);
        Assert.Equal(1, interrupting.CreateCount);
        Assert.True(Directory.Exists(dispatched.Definition.CanonicalRoot));
        Assert.False(File.Exists(Path.Combine(
            dispatched.Definition.CanonicalRoot,
            ".coding-agent-workspace.json")));
        Assert.Empty(Directory.EnumerateFiles(
            dispatched.Definition.CanonicalRoot,
            ".coding-agent-workspace.json.*.tmp",
            SearchOption.TopDirectoryOnly));
        Assert.Equal(
            dispatched.Definition.TemporaryBranch,
            RunGit(dispatched.Definition.CanonicalRoot, "branch", "--show-current").Trim());

        var recovered = await CreateDurableManager(store, interrupting).AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _project,
            CancellationToken.None);

        Assert.Equal(1, interrupting.CreateCount);
        Assert.True(File.Exists(Path.Combine(
            dispatched.Definition.CanonicalRoot,
            ".coding-agent-workspace.json")));
        Assert.Equal(
            WorkspaceCheckpointState.Active,
            (await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId)).State);

        await CreateDurableManager(store, inner).DeleteWorkspaceAsync(
            recovered,
            identity.Lease,
            CancellationToken.None);
    }

    [Fact]
    public async Task DurableAcquire_RejectsIndependentCloneThatMimicsCheckpointBranchAndHead()
    {
        var identity = CreateExecutionIdentity();
        var target = Path.Combine(_workspaces, identity.Context.RunId.ToString("N"));
        var branch = $"coding-agent/{identity.Context.RunId:N}";
        var baseHead = RunGit(_repo, "rev-parse", "HEAD").Trim();
        var definition = CreateGitDefinition(identity, target, branch, baseHead);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, definition);
        Directory.CreateDirectory(_workspaces);
        RunGit(_workspaces, "clone", _repo, target);
        RunGit(target, "checkout", "-b", branch);
        var manager = CreateDurableManager(store);

        var exception = await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            manager.AcquireIsolatedWorkspaceAsync(
                identity.Context,
                identity.Lease,
                _project,
                CancellationToken.None));

        var snapshot = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Contains("could not be proven", exception.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(target));
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, snapshot.State);
        Assert.Equal("git-worktree-creation-unverified", snapshot.ManualRecoveryReason);
        Assert.Equal(branch, RunGit(target, "branch", "--show-current").Trim());
        Assert.Equal(baseHead, RunGit(target, "rev-parse", "HEAD").Trim());
    }

    [Fact]
    public async Task DurableAcquire_RejectsDirtyRegisteredWorktreeAfterInterruptedCreation()
    {
        var identity = CreateExecutionIdentity();
        var target = Path.Combine(_workspaces, identity.Context.RunId.ToString("N"));
        var branch = $"coding-agent/{identity.Context.RunId:N}";
        var baseHead = RunGit(_repo, "rev-parse", "HEAD").Trim();
        var definition = CreateGitDefinition(identity, target, branch, baseHead);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, definition);
        RunGit(_repo, "worktree", "add", "-b", branch, target, "HEAD");
        File.WriteAllText(Path.Combine(target, "Project", "A.cs"), "unverified dirty state\n");
        var manager = CreateDurableManager(store);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            manager.AcquireIsolatedWorkspaceAsync(
                identity.Context,
                identity.Lease,
                _project,
                CancellationToken.None));

        var snapshot = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.True(Directory.Exists(target));
        Assert.Equal("unverified dirty state\n", File.ReadAllText(Path.Combine(target, "Project", "A.cs")));
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, snapshot.State);
        Assert.Equal("git-worktree-creation-unverified", snapshot.ManualRecoveryReason);
    }
    [Fact]
    public async Task DurableCleanup_TakeoverAfterWorktreeRemovalDeletesFrozenBranchAndCompletes()
    {
        var interrupted = await InterruptAfterWorktreeRemovalAsync(WorkspaceCleanupMode.Delete);
        var takeoverLease = CreateTakeoverLease(interrupted.Identity.Lease);

        await CreateDurableManager(interrupted.Store, interrupted.Git).DeleteWorkspaceAsync(
            interrupted.Handle,
            takeoverLease,
            CancellationToken.None);

        var snapshot = await interrupted.Store.AcquireAsync(
            takeoverLease,
            interrupted.Identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.Cleaned, snapshot.State);
        Assert.Equal(interrupted.Intent, snapshot.CleanupIntent);
        Assert.False(Directory.Exists(interrupted.Handle.WorktreeRoot));
        Assert.DoesNotContain(
            interrupted.Handle.TemporaryBranch!,
            RunGit(_repo, "branch", "--list", interrupted.Handle.TemporaryBranch!),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DurableCleanup_TakeoverAfterBranchDeletionCompletesCheckpoint()
    {
        var interrupted = await InterruptAfterWorktreeRemovalAsync(WorkspaceCleanupMode.Delete);
        var referenceName = $"refs/heads/{interrupted.Handle.TemporaryBranch}";
        var deletion = await interrupted.Git.DeleteReferenceIfMatchesAsync(
            _repo,
            referenceName,
            interrupted.Intent.GitBranchHeadObjectId!,
            CancellationToken.None);
        Assert.True(deletion.IsSuccess);
        var takeoverLease = CreateTakeoverLease(interrupted.Identity.Lease);

        await CreateDurableManager(interrupted.Store, interrupted.Git).DeleteWorkspaceAsync(
            interrupted.Handle,
            takeoverLease,
            CancellationToken.None);

        var snapshot = await interrupted.Store.AcquireAsync(
            takeoverLease,
            interrupted.Identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.Cleaned, snapshot.State);
        Assert.Equal(interrupted.Intent, snapshot.CleanupIntent);
    }

    [Fact]
    public async Task DurableArchive_TakeoverAfterWorktreeRemovalPreservesFrozenBranch()
    {
        var interrupted = await InterruptAfterWorktreeRemovalAsync(WorkspaceCleanupMode.PreserveGitBranch);
        var takeoverLease = CreateTakeoverLease(interrupted.Identity.Lease);

        await CreateDurableManager(interrupted.Store, interrupted.Git).ArchiveWorkspaceAsync(
            interrupted.Handle,
            takeoverLease,
            CancellationToken.None);

        var snapshot = await interrupted.Store.AcquireAsync(
            takeoverLease,
            interrupted.Identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.Cleaned, snapshot.State);
        Assert.Equal(interrupted.Intent, snapshot.CleanupIntent);
        Assert.Equal(
            interrupted.Intent.GitBranchHeadObjectId,
            RunGit(_repo, "rev-parse", $"refs/heads/{interrupted.Handle.TemporaryBranch}").Trim().ToLowerInvariant());
    }

    [Fact]
    public async Task DurableCleanup_TakeoverRejectsBranchDriftAfterWorktreeRemoval()
    {
        var interrupted = await InterruptAfterWorktreeRemovalAsync(WorkspaceCleanupMode.Delete);
        var driftedHead = CreateNewMainCommit("cleanup branch drift");
        RunGit(_repo, "update-ref", $"refs/heads/{interrupted.Handle.TemporaryBranch}", driftedHead);
        var takeoverLease = CreateTakeoverLease(interrupted.Identity.Lease);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            CreateDurableManager(interrupted.Store, interrupted.Git).DeleteWorkspaceAsync(
                interrupted.Handle,
                takeoverLease,
                CancellationToken.None));

        var snapshot = await interrupted.Store.AcquireAsync(
            takeoverLease,
            interrupted.Identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, snapshot.State);
        Assert.Equal("git-branch-deletion-command-failed", snapshot.ManualRecoveryReason);
        Assert.Equal(
            driftedHead,
            RunGit(_repo, "rev-parse", $"refs/heads/{interrupted.Handle.TemporaryBranch}").Trim().ToLowerInvariant());
    }

    [Fact]
    public async Task DurableCleanup_TakeoverFailsClosedWhenWorktreeRegistrationCannotBeInspected()
    {
        var interrupted = await InterruptAfterWorktreeRemovalAsync(WorkspaceCleanupMode.Delete);
        var takeoverLease = CreateTakeoverLease(interrupted.Identity.Lease);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            CreateDurableManager(interrupted.Store, new FailingWorktreeInspectionGitTool()).DeleteWorkspaceAsync(
                interrupted.Handle,
                takeoverLease,
                CancellationToken.None));

        var snapshot = await interrupted.Store.AcquireAsync(
            takeoverLease,
            interrupted.Identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, snapshot.State);
        Assert.Equal("git-worktree-removal-outcome-unverified", snapshot.ManualRecoveryReason);
        Assert.Contains(
            interrupted.Handle.TemporaryBranch!,
            RunGit(_repo, "branch", "--list", interrupted.Handle.TemporaryBranch!),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DurableCleanup_CleanedCheckpointRejectsRecreatedTemporaryBranch()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = CreateGitTool();
        var manager = CreateDurableManager(store, git);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _project,
            CancellationToken.None);
        var expectedHead = RunGit(_repo, "rev-parse", $"refs/heads/{handle.TemporaryBranch}").Trim().ToLowerInvariant();
        await manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None);
        RunGit(_repo, "update-ref", $"refs/heads/{handle.TemporaryBranch}", expectedHead);
        var takeoverLease = CreateTakeoverLease(identity.Lease);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            CreateDurableManager(store, git).DeleteWorkspaceAsync(handle, takeoverLease, CancellationToken.None));

        var snapshot = await store.AcquireAsync(takeoverLease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, snapshot.State);
        Assert.Equal("cleaned-workspace-physical-state-invalid", snapshot.ManualRecoveryReason);
    }

    [Fact]
    public async Task DurableArchive_CleanedCheckpointRejectsPreservedBranchDrift()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = CreateGitTool();
        var manager = CreateDurableManager(store, git);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _project,
            CancellationToken.None);
        await manager.ArchiveWorkspaceAsync(handle, identity.Lease, CancellationToken.None);
        var driftedHead = CreateNewMainCommit("preserved branch drift");
        RunGit(_repo, "update-ref", $"refs/heads/{handle.TemporaryBranch}", driftedHead);
        var takeoverLease = CreateTakeoverLease(identity.Lease);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            CreateDurableManager(store, git).ArchiveWorkspaceAsync(handle, takeoverLease, CancellationToken.None));

        var snapshot = await store.AcquireAsync(takeoverLease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, snapshot.State);
        Assert.Equal("cleaned-workspace-physical-state-invalid", snapshot.ManualRecoveryReason);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
        }
        try { Directory.Delete(_root, true); } catch (UnauthorizedAccessException) { }
    }

    private WorkspaceManager CreateDurableManager(IWorkspaceCheckpointStore store, IGitTool? git = null)
    {
        var options = CreateOptions();
        return new WorkspaceManager(options, git ?? CreateGitTool(options), null, store);
    }

    private async Task<InterruptedCleanup> InterruptAfterWorktreeRemovalAsync(WorkspaceCleanupMode mode)
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = CreateGitTool();
        var manager = CreateDurableManager(store, git);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _project,
            CancellationToken.None);
        var branchHead = RunGit(_repo, "rev-parse", $"refs/heads/{handle.TemporaryBranch}").Trim().ToLowerInvariant();
        var intent = new WorkspaceCleanupIntent
        {
            Mode = mode,
            GitBranchHeadObjectId = branchHead
        };
        var pending = await store.BeginCleanupAsync(
            identity.Lease,
            handle.WorkspaceId!.Value,
            handle.Generation!.Value,
            intent);
        Assert.Equal(WorkspaceCheckpointState.CleanupPending, pending.State);
        var removal = await git.RemoveWorktreePreserveBranchAsync(
            _repo,
            handle.WorktreeRoot!,
            handle.TemporaryBranch!,
            CancellationToken.None);
        Assert.True(removal.IsSuccess, removal.StandardError);
        Assert.False(Directory.Exists(handle.WorktreeRoot));
        return new InterruptedCleanup(identity, store, git, handle, intent);
    }

    private string CreateNewMainCommit(string message)
    {
        RunGit(
            _repo,
            "-c",
            "user.name=Coding Agent Tests",
            "-c",
            "user.email=tests@example.invalid",
            "commit",
            "--allow-empty",
            "-m",
            message);
        return RunGit(_repo, "rev-parse", "HEAD").Trim().ToLowerInvariant();
    }

    private static AgentJournalExecutionLease CreateTakeoverLease(AgentJournalExecutionLease lease) =>
        lease with
        {
            LeaseOwner = "worker-2",
            FencingToken = lease.FencingToken + 1
        };

    private GitTool CreateGitTool(AgentOptions? options = null)
    {
        options ??= CreateOptions();
        var shell = new ShellTool(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root], AllowedExecutables = ["git"] }, options);
        return new GitTool(shell, options);
    }

    private AgentOptions CreateOptions() => new()
    {
        WorkspaceRoot = _workspaces,
        MaxWorkspaceFiles = 100,
        MaxWorkspaceBytes = 1_000_000,
        MaxWorkspaceFileBytes = 1_000_000
    };

    private WorkspaceCheckpointDefinition CreateGitDefinition(
        ExecutionIdentity identity,
        string target,
        string branch,
        string baseHead) => new()
        {
            JobId = identity.Lease.JobId,
            RunId = identity.Context.RunId,
            RunAttemptId = identity.Context.RunAttemptId,
            AttemptNo = identity.Context.AttemptNo,
            WorkspaceId = Guid.NewGuid(),
            Generation = Guid.NewGuid(),
            CanonicalRoot = Path.GetFullPath(target),
            CanonicalSourcePath = Path.GetFullPath(_project),
            SourceIdentity = CreatePathIdentity(_project),
            Kind = WorkspaceIsolationKind.GitWorktree,
            ProjectRelativePath = "Project",
            RepositoryRoot = Path.GetFullPath(_repo),
            RepositoryIdentity = CreatePathIdentity(_repo),
            WorktreeRoot = Path.GetFullPath(target),
            TemporaryBranch = branch,
            BaseHeadSha = baseHead,
            SourceBranch = RunGit(_repo, "branch", "--show-current").Trim(),
            SourceStatus = RunGit(_repo, "status", "--porcelain=v1", "--untracked-files=all")
        };

    private static ExecutionIdentity CreateExecutionIdentity(long fencingToken = 7)
    {
        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        const int attemptNo = 1;
        return new ExecutionIdentity(
            new AgentRunExecutionContext(runId, runAttemptId, attemptNo),
            new AgentJournalExecutionLease(
                jobId,
                runId,
                runAttemptId,
                attemptNo,
                "worker-1",
                fencingToken,
                "unit-worker/v1",
                "unit-orchestrator/v1",
                8));
    }

    private static string CreatePathIdentity(string path)
    {
        var canonical = Path.GetFullPath(path);
        var root = Path.GetPathRoot(canonical);
        if (root is null || !string.Equals(canonical, root,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            canonical = Path.TrimEndingDirectorySeparator(canonical);
        }
        if (OperatingSystem.IsWindows()) canonical = canonical.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private sealed record ExecutionIdentity(AgentRunExecutionContext Context, AgentJournalExecutionLease Lease);

    private sealed record InterruptedCleanup(
        ExecutionIdentity Identity,
        LocalWorkspaceCheckpointStore Store,
        GitTool Git,
        WorkspaceHandle Handle,
        WorkspaceCleanupIntent Intent);

    private sealed class CancelAfterSuccessfulCreateGitTool(
        IGitTool inner,
        CancellationTokenSource cancellation) : IGitTool
    {
        public int CreateCount { get; private set; }

        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.IsRepositoryAsync(projectPath, cancellationToken);

        public Task<CommandResult> ValidateRepositorySafetyAsync(
            string projectPath,
            CancellationToken cancellationToken) =>
            inner.ValidateRepositorySafetyAsync(projectPath, cancellationToken);

        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.GetHeadShaAsync(projectPath, cancellationToken);

        public Task<string?> GetRepositoryRootAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.GetRepositoryRootAsync(projectPath, cancellationToken);

        public Task<string?> GetCurrentReferenceAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.GetCurrentReferenceAsync(projectPath, cancellationToken);

        public Task<string?> GetCurrentBranchAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.GetCurrentBranchAsync(projectPath, cancellationToken);

        public Task<string?> GetReferenceObjectIdAsync(
            string projectPath,
            string referenceName,
            CancellationToken cancellationToken) =>
            inner.GetReferenceObjectIdAsync(projectPath, referenceName, cancellationToken);

        public Task<GitWorktreeRegistration?> GetWorktreeRegistrationAsync(
            string repositoryRoot,
            string worktreePath,
            CancellationToken cancellationToken) =>
            inner.GetWorktreeRegistrationAsync(repositoryRoot, worktreePath, cancellationToken);

        public Task<CommandResult> StatusAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.StatusAsync(projectPath, cancellationToken);

        public async Task<CommandResult> CreateWorktreeAsync(
            string repositoryRoot,
            string worktreePath,
            string branchName,
            CancellationToken cancellationToken)
        {
            CreateCount++;
            var result = await inner.CreateWorktreeAsync(
                repositoryRoot,
                worktreePath,
                branchName,
                cancellationToken);
            if (result.IsSuccess) cancellation.Cancel();
            return result;
        }

        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.DiffAsync(projectPath, cancellationToken);

        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            inner.CommitAsync(projectPath, message, relativePaths, cancellationToken);
    }

    private sealed class FailingWorktreeInspectionGitTool : IGitTool
    {
        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<GitWorktreeInspectionResult> InspectWorktreeRegistrationAsync(
            string repositoryRoot,
            string worktreePath,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GitWorktreeInspectionResult
            {
                Status = GitInspectionStatus.Failed,
                StandardError = "Injected malformed or unavailable worktree registration output."
            });
    }

    private static string RunGit(string workingDirectory, params string[] arguments)
    {
        Directory.CreateDirectory(workingDirectory);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {error}");
        return output;
    }
}
