using System.Diagnostics;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class GitRepositorySafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-git-safety-tests", Guid.NewGuid().ToString("N"));
    private readonly string _repository;

    public GitRepositorySafetyTests()
    {
        _repository = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repository);
        RunGit("init");
        RunGit("config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(_repository, "A.cs"), "class A {}\n");
        RunGit("add", ".");
        RunGit("-c", "user.name=Coding Agent Tests", "-c", "user.email=tests@example.invalid", "commit", "-m", "initial");
    }

    [Fact]
    public async Task ValidateRepositorySafety_AllowsSafeHeadWhenGitGrepHasNoMatches()
    {
        var result = await CreateSut().ValidateRepositorySafetyAsync(_repository, CancellationToken.None);

        Assert.True(result.IsSuccess, result.StandardError);
        Assert.Equal("repository-safety-check", result.Arguments);
    }

    [Fact]
    public async Task ValidateRepositorySafety_RejectsReservedWorkspaceMarkerInWorkingTree()
    {
        File.WriteAllText(Path.Combine(_repository, ".coding-agent-workspace.json"), "not an agent marker\n");

        var result = await CreateSut().ValidateRepositorySafetyAsync(_repository, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("保留", result.StandardError, StringComparison.Ordinal);
        Assert.Contains(".coding-agent-workspace.json", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateRepositorySafety_RejectsReservedWorkspaceMarkerCommittedInHeadButDeletedLocally()
    {
        var marker = Path.Combine(_repository, ".coding-agent-workspace.json");
        File.WriteAllText(marker, "repository-owned marker\n");
        RunGit("add", ".coding-agent-workspace.json");
        RunGit("-c", "user.name=Coding Agent Tests", "-c", "user.email=tests@example.invalid", "commit", "-m", "reserved marker");
        File.Delete(marker);

        var result = await CreateSut().ValidateRepositorySafetyAsync(_repository, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("HEAD", result.StandardError, StringComparison.Ordinal);
        Assert.Contains(".coding-agent-workspace.json", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateRepositorySafety_RejectsUnsafeWorkingTreeAttributes()
    {
        File.WriteAllText(Path.Combine(_repository, ".gitattributes"), "*.cs filter=evil\n");

        var result = await CreateSut().ValidateRepositorySafetyAsync(_repository, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("filter", result.StandardError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateRepositorySafety_RejectsUnsafeInfoAttributes()
    {
        var info = Path.Combine(_repository, ".git", "info");
        Directory.CreateDirectory(info);
        File.WriteAllText(Path.Combine(info, "attributes"), "*.cs merge=evil\n");

        var result = await CreateSut().ValidateRepositorySafetyAsync(_repository, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("merge", result.StandardError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateRepositorySafety_RejectsUnsafeNestedAttributesCommittedInHead()
    {
        var nested = Path.Combine(_repository, "src", "nested");
        Directory.CreateDirectory(nested);
        var attributes = Path.Combine(nested, ".gitattributes");
        File.WriteAllText(attributes, "*.cs filter=evil\n");
        RunGit("add", "src/nested/.gitattributes");
        RunGit("-c", "user.name=Coding Agent Tests", "-c", "user.email=tests@example.invalid", "commit", "-m", "unsafe attributes");
        File.Delete(attributes); // 仅保留 HEAD blob，强制覆盖 git grep 的 pathspec 回归。

        var result = await CreateSut().ValidateRepositorySafetyAsync(_repository, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("仓库提交", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateCommitObject_UsesTemporaryIndexWithoutMovingHeadOrPollutingRealIndex()
    {
        var baseCommit = RunGit("rev-parse", "HEAD").Trim();
        File.WriteAllText(Path.Combine(_repository, "B.txt"), "pre-staged but unrelated\n");
        RunGit("add", "B.txt");
        File.WriteAllText(Path.Combine(_repository, "A.cs"), "sealed class A {}\n");
        await using var lease = new AlwaysActiveProjectLockLease();

        var result = await CreateSut().CreateCommitObjectAsync(
            _repository,
            "candidate",
            ["A.cs"],
            baseCommit,
            lease,
            CancellationToken.None);

        Assert.True(result.IsSuccess, result.StandardError);
        Assert.Equal(baseCommit, RunGit("rev-parse", "HEAD").Trim());
        Assert.Equal("B.txt", RunGit("diff", "--cached", "--name-only").Trim());
        Assert.Equal(baseCommit, RunGit("rev-parse", $"{result.CommitObjectId}^").Trim());
        Assert.Equal("sealed class A {}", RunGit("show", $"{result.CommitObjectId}:A.cs").Trim());
        Assert.DoesNotContain("B.txt", RunGit("ls-tree", "-r", "--name-only", result.CommitObjectId!).Split('\n'));
    }

    [Fact]
    public async Task CreateCommitObject_RejectsReservedWorkspaceMarkerPath()
    {
        await using var lease = new AlwaysActiveProjectLockLease();

        var result = await CreateSut().CreateCommitObjectAsync(
            _repository,
            "candidate",
            [".coding-agent-workspace.json"],
            RunGit("rev-parse", "HEAD").Trim(),
            lease,
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("保留", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompareExchangeReference_UpdatesOnceAndReconcilesExactRetry()
    {
        var sut = CreateSut();
        var baseCommit = RunGit("rev-parse", "HEAD").Trim();
        var referenceName = await sut.GetCurrentReferenceAsync(_repository, CancellationToken.None);
        Assert.NotNull(referenceName);
        File.WriteAllText(Path.Combine(_repository, "A.cs"), "sealed class A {}\n");
        await using var lease = new AlwaysActiveProjectLockLease();
        var candidate = await sut.CreateCommitObjectAsync(
            _repository,
            "candidate",
            ["A.cs"],
            baseCommit,
            lease,
            CancellationToken.None);
        Assert.True(candidate.IsSuccess, candidate.StandardError);

        var first = await sut.CompareExchangeReferenceAsync(
            _repository,
            referenceName!,
            candidate.CommitObjectId!,
            baseCommit,
            lease,
            CancellationToken.None);
        var retry = await sut.CompareExchangeReferenceAsync(
            _repository,
            referenceName!,
            candidate.CommitObjectId!,
            baseCommit,
            lease,
            CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.Updated, first.Status);
        Assert.Equal(GitReferenceUpdateStatus.AlreadyUpdated, retry.Status);
        Assert.Equal(candidate.CommitObjectId, RunGit("rev-parse", referenceName!).Trim());
    }

    [Fact]
    public async Task CompareExchangeReference_RejectsDetachedHeadWithoutChangingHeadOrBranch()
    {
        var sut = CreateSut();
        RunGit("branch", "-M", "main");
        var baseCommit = RunGit("rev-parse", "HEAD").Trim();
        var mainBefore = RunGit("rev-parse", "refs/heads/main").Trim();
        RunGit("checkout", "--detach", baseCommit);
        File.WriteAllText(Path.Combine(_repository, "A.cs"), "sealed class A {}\n");
        await using var lease = new AlwaysActiveProjectLockLease();
        var candidate = await sut.CreateCommitObjectAsync(
            _repository,
            "detached candidate",
            ["A.cs"],
            baseCommit,
            lease,
            CancellationToken.None);
        Assert.True(candidate.IsSuccess, candidate.StandardError);

        var result = await sut.CompareExchangeReferenceAsync(
            _repository,
            "HEAD",
            candidate.CommitObjectId!,
            baseCommit,
            lease,
            CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.Failed, result.Status);
        Assert.Contains("detached HEAD", result.StandardError, StringComparison.Ordinal);
        Assert.Equal(baseCommit, RunGit("rev-parse", "HEAD").Trim());
        Assert.Throws<InvalidOperationException>(() => RunGit("symbolic-ref", "-q", "HEAD"));
        Assert.Equal(mainBefore, RunGit("rev-parse", "refs/heads/main").Trim());
    }

    [Fact]
    public async Task SourceIntegration_RejectsCheckoutDriftWhenFrozenTargetStillHasBaseObjectId()
    {
        RunGit("branch", "-M", "main");
        var baseCommit = RunGit("rev-parse", "refs/heads/main").Trim();
        RunGit("branch", "feature", baseCommit);
        RunGit("checkout", "feature");
        Assert.Equal(baseCommit, RunGit("rev-parse", "refs/heads/feature").Trim());

        var options = new AgentOptions();
        var pathValidator = new ProjectPathValidator(
            new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
        var fingerprintProvider = new SourceIntegrationFingerprintProvider(pathValidator, options);
        var patch = new CodePatch
        {
            WorkItemId = "worktree-reference-drift",
            AuthorRole = "developer",
            Summary = "Update A",
            BaseCommitSha = baseCommit,
            Changes =
            [
                new FilePatch
                {
                    FilePath = "A.cs",
                    Operation = PatchOperation.Update,
                    OriginalContent = "class A {}\n",
                    OriginalContentHash = "F119FC42A923D52CBD5420B0C5841969BEF8DEA5E8B78BA392FFB58312380247",
                    NewContent = "sealed class A {}\n",
                    Reason = "real Git branch drift regression"
                }
            ]
        };
        var fingerprint = fingerprintProvider.Create([patch]);
        var patchApplier = new RejectingPatchApplier();
        var git = new MutationCountingGitTool(CreateSut());
        var journal = new LocalSourceIntegrationJournal();
        var coordinator = new SourceIntegrationCoordinator(
            journal,
            fingerprintProvider,
            patchApplier,
            git,
            NullLogger<SourceIntegrationCoordinator>.Instance);
        var lease = new AgentJournalExecutionLease(
            JobId: Guid.NewGuid(),
            RunId: Guid.NewGuid(),
            RunAttemptId: Guid.NewGuid(),
            AttemptNo: 1,
            LeaseOwner: "real-git-worker",
            FencingToken: 1,
            WorkerVersion: "worker-v1",
            OrchestratorVersion: "orchestrator-v1",
            MaxLlmDispatches: 1);
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var execution = new SourceIntegrationExecution
        {
            Lease = lease,
            SourceMutationLease = mutationLease,
            SourceId = Guid.NewGuid(),
            SourceGeneration = Guid.NewGuid(),
            ProjectPath = _repository,
            Patches = [patch],
            CommitRequested = true,
            BaseCommitSha = baseCommit,
            TargetReferenceName = "refs/heads/main",
            CommitMessage = "Integrate real Git drift test"
        };

        await Assert.ThrowsAsync<SourceIntegrationManualRecoveryException>(() =>
            coordinator.ExecuteAsync(
                execution,
                _ => throw new InvalidOperationException("Validation must not run after checkout drift."),
                CancellationToken.None));

        var snapshot = await journal.GetOrCreateAsync(
            lease,
            new SourceIntegrationDefinition
            {
                JobId = lease.JobId,
                RunId = lease.RunId,
                RunAttemptId = lease.RunAttemptId,
                AttemptNo = lease.AttemptNo,
                SourceId = execution.SourceId,
                SourceGeneration = execution.SourceGeneration,
                PreTreeHash = fingerprint.PreTreeHash,
                PostTreeHash = fingerprint.PostTreeHash,
                PatchSetHash = fingerprint.PatchSetHash,
                CommitRequested = true,
                BaseCommitSha = baseCommit.ToLowerInvariant(),
                TargetReferenceName = "refs/heads/main"
            });

        Assert.Equal(SourceIntegrationState.ManualRecovery, snapshot.State);
        Assert.Equal("target-worktree-reference-drift", snapshot.ManualRecoveryReason);
        Assert.Equal("refs/heads/feature", await git.GetCurrentReferenceAsync(_repository, CancellationToken.None));
        Assert.Equal(baseCommit, RunGit("rev-parse", "refs/heads/main").Trim());
        Assert.Equal(baseCommit, RunGit("rev-parse", "refs/heads/feature").Trim());
        Assert.Equal("class A {}\n", File.ReadAllText(Path.Combine(_repository, "A.cs")));
        Assert.Equal(0, patchApplier.ApplyCalls);
        Assert.Equal(0, git.CreateCommitObjectCalls);
        Assert.Equal(0, git.CompareExchangeCalls);
    }

    [Fact]
    public async Task CompareExchangeReference_RejectsStaleExpectedObjectId()
    {
        var sut = CreateSut();
        var baseCommit = RunGit("rev-parse", "HEAD").Trim();
        var referenceName = await sut.GetCurrentReferenceAsync(_repository, CancellationToken.None);
        Assert.NotNull(referenceName);
        File.WriteAllText(Path.Combine(_repository, "A.cs"), "sealed class A {}\n");
        await using var lease = new AlwaysActiveProjectLockLease();
        var intended = await sut.CreateCommitObjectAsync(
            _repository,
            "intended",
            ["A.cs"],
            baseCommit,
            lease,
            CancellationToken.None);
        var competing = await sut.CreateCommitObjectAsync(
            _repository,
            "competing",
            ["A.cs"],
            baseCommit,
            lease,
            CancellationToken.None);
        Assert.True(intended.IsSuccess, intended.StandardError);
        Assert.True(competing.IsSuccess, competing.StandardError);
        RunGit("update-ref", "--no-deref", referenceName!, competing.CommitObjectId!, baseCommit);

        var result = await sut.CompareExchangeReferenceAsync(
            _repository,
            referenceName!,
            intended.CommitObjectId!,
            baseCommit,
            lease,
            CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.Conflict, result.Status);
        Assert.Equal(competing.CommitObjectId, result.ObservedObjectId);
        Assert.Equal(competing.CommitObjectId, RunGit("rev-parse", referenceName!).Trim());
    }

    [Fact]
    public async Task WorktreeCustody_BlocksOrdinaryGitMutationsAndAllowsGuardedReferencePublication()
    {
        RunGit("branch", "-M", "main");
        var sut = CreateSut();
        var referenceName = "refs/heads/main";
        var baseCommit = RunGit("rev-parse", referenceName).Trim();
        RunGit("branch", "feature", baseCommit);
        File.WriteAllText(Path.Combine(_repository, "A.cs"), "sealed class A {}\n");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var candidate = await sut.CreateCommitObjectAsync(
            _repository,
            "custody candidate",
            ["A.cs"],
            baseCommit,
            mutationLease,
            CancellationToken.None);
        Assert.True(candidate.IsSuccess, candidate.StandardError);

        var gitDirectory = RunGit("rev-parse", "--absolute-git-dir").Trim();
        var indexLock = Path.Combine(gitDirectory, "index.lock");
        var headLock = Path.Combine(gitDirectory, "HEAD.lock");
        var custody = await sut.AcquireWorktreeCustodyAsync(
            _repository,
            referenceName,
            mutationLease,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        try
        {
            Assert.True(File.Exists(indexLock));
            Assert.True(File.Exists(headLock));
            Assert.NotEqual(0, RunGitResult("checkout", "feature").ExitCode);
            Assert.NotEqual(0, RunGitResult("reset", "--hard", "HEAD").ExitCode);
            Assert.NotEqual(0, RunGitResult("symbolic-ref", "HEAD", "refs/heads/feature").ExitCode);

            await custody.ReleaseHeadReferenceGuardAsync(CancellationToken.None);
            Assert.True(File.Exists(indexLock));
            Assert.False(File.Exists(headLock));

            var publication = await sut.CompareExchangeReferenceAsync(
                _repository,
                referenceName,
                candidate.CommitObjectId!,
                baseCommit,
                mutationLease,
                CancellationToken.None);
            Assert.Equal(GitReferenceUpdateStatus.Updated, publication.Status);

            await custody.ReacquireHeadReferenceGuardAsync(referenceName, CancellationToken.None);
            await custody.EnsureActiveAsync(CancellationToken.None);
            Assert.True(File.Exists(indexLock));
            Assert.True(File.Exists(headLock));
            Assert.Equal(candidate.CommitObjectId, RunGit("rev-parse", referenceName).Trim());
        }
        finally
        {
            await custody.DisposeAsync();
        }

        Assert.False(File.Exists(indexLock));
        Assert.False(File.Exists(headLock));
    }

    [Theory]
    [InlineData("_headProcess", "HEAD.lock", "index.lock")]
    [InlineData("_indexProcess", "index.lock", "HEAD.lock")]
    public async Task WorktreeCustody_KilledGuardWithStaleLockFailsDisposeButStillStopsOtherGuard(
        string guardField, string staleName, string otherName)
    {
        RunGit("branch", "-M", "main");
        var gitDirectory = RunGit("rev-parse", "--absolute-git-dir").Trim();
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository, "refs/heads/main", mutationLease, TimeSpan.FromSeconds(5), CancellationToken.None);
        try
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var guard = custody.GetType().GetField(guardField, flags)!.GetValue(custody)!;
            var process = (Process)guard.GetType().GetField("_process", flags)!.GetValue(guard)!;
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var staleLock = Path.Combine(gitDirectory, staleName);
            Assert.True(File.Exists(staleLock));
            // Git for Windows may still be draining a child after its launcher exits.
            // Observe metadata now; DisposeAsync owns termination/output-drain confirmation.
            var staleLength = new FileInfo(staleLock).Length;
            var staleCreatedAt = File.GetCreationTimeUtc(staleLock);

            var disposal = custody.DisposeAsync().AsTask();
            var failure = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() => disposal);
            Assert.Contains("lock", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
            Assert.False(File.Exists(Path.Combine(gitDirectory, otherName)));
            Assert.True(File.Exists(staleLock));
            Assert.Equal(staleLength, new FileInfo(staleLock).Length);
            Assert.Equal(staleCreatedAt, File.GetCreationTimeUtc(staleLock));
            Assert.Same(disposal, custody.DisposeAsync().AsTask());
            Assert.Same(failure, await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() => custody.DisposeAsync().AsTask()));
        }
        finally
        {
            // The injected stale lock belongs only to this isolated fixture. Production never deletes it.
            try { await custody.DisposeAsync(); }
            catch (GitWorktreeCustodyLostException) { }
        }
    }

    [Theory]
    [InlineData("_indexProcess", "_errorTask")]
    [InlineData("_indexProcess", "_outputTask")]
    [InlineData("_headProcess", "_errorTask")]
    public async Task WorktreeCustody_OutputReadFailureFailsDisposeButStillCleansBothLocks(
        string guardFieldName,
        string readerFieldName)
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository, "refs/heads/main", mutationLease, TimeSpan.FromSeconds(5), CancellationToken.None);
        Task<string>? originalReader = null;
        try
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var guard = custody.GetType().GetField(guardFieldName, flags)!.GetValue(custody)!;
            var readerField = guard.GetType().GetField(readerFieldName, flags)!;
            originalReader = (Task<string>)readerField.GetValue(guard)!;
            var injected = new IOException("custody output read fault injection");
            readerField.SetValue(guard, Task.FromException<string>(injected));

            var disposal = custody.DisposeAsync().AsTask();
            var failure = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(
                () => disposal.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Contains(injected.Message, failure.ToString(), StringComparison.Ordinal);
            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
            Assert.False(File.Exists(Path.Combine(_repository, ".git", "index.lock")));
            Assert.False(File.Exists(Path.Combine(_repository, ".git", "HEAD.lock")));
            Assert.Same(disposal, custody.DisposeAsync().AsTask());
            Assert.Same(failure, await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(
                () => custody.DisposeAsync().AsTask()));
        }
        finally
        {
            // The injected failure is expected; every path still joins actual process cleanup.
            await Record.ExceptionAsync(() => custody.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
            if (originalReader is not null)
                await originalReader.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task WorktreeCustody_HeadReleaseOutputFailureMarksLostBeforePublication()
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository, "refs/heads/main", mutationLease, TimeSpan.FromSeconds(5), CancellationToken.None);
        Task<string>? originalReader = null;
        try
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var head = custody.GetType().GetField("_headProcess", flags)!.GetValue(custody)!;
            var field = head.GetType().GetField("_errorTask", flags)!;
            originalReader = (Task<string>)field.GetValue(head)!;
            var injected = new IOException("HEAD release output failed");
            field.SetValue(head, Task.FromException<string>(injected));

            var failure = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
                custody.ReleaseHeadReferenceGuardAsync(CancellationToken.None));
            Assert.Contains(injected.Message, failure.ToString(), StringComparison.Ordinal);
            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
            await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
                custody.EnsureActiveAsync(CancellationToken.None).AsTask());
            // Active-reader health is checked before detaching/stopping HEAD.
            Assert.True(File.Exists(Path.Combine(_repository, ".git", "HEAD.lock")));
            Assert.True(File.Exists(Path.Combine(_repository, ".git", "index.lock")));
        }
        finally
        {
            await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
                custody.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
            if (originalReader is not null)
                await originalReader.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.False(File.Exists(Path.Combine(_repository, ".git", "index.lock")));
        Assert.False(File.Exists(Path.Combine(_repository, ".git", "HEAD.lock")));
    }

    [Theory]
    [InlineData("_indexProcess", "_errorTask", false, true)]
    [InlineData("_indexProcess", "_outputTask", false, true)]
    [InlineData("_headProcess", "_errorTask", false, true)]
    [InlineData("_headProcess", "_outputTask", false, true)]
    [InlineData("_indexProcess", "_errorTask", true, true)]
    [InlineData("_indexProcess", "_outputTask", true, true)]
    [InlineData("_headProcess", "_errorTask", true, true)]
    [InlineData("_headProcess", "_outputTask", true, true)]
    [InlineData("_indexProcess", "_errorTask", false, false)]
    [InlineData("_indexProcess", "_outputTask", false, false)]
    [InlineData("_headProcess", "_errorTask", false, false)]
    [InlineData("_headProcess", "_outputTask", false, false)]
    public async Task WorktreeCustody_ActiveReaderFailureBlocksHeadReleaseAndPreservesCleanupFailure(
        string guardFieldName, string readerFieldName, bool cancelled, bool pollMonitor)
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository, "refs/heads/main", mutationLease, TimeSpan.FromSeconds(5), CancellationToken.None);
        Task<string>? originalReader = null;
        try
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var guard = custody.GetType().GetField(guardFieldName, flags)!.GetValue(custody)!;
            var process = (Process)guard.GetType().GetField("_process", flags)!.GetValue(guard)!;
            var readerField = guard.GetType().GetField(readerFieldName, flags)!;
            originalReader = Assert.IsAssignableFrom<Task<string>>(readerField.GetValue(guard));
            if (!pollMonitor)
            {
                // Stop only this fixture's poller so operation-boundary checks are
                // verified independently of observer scheduling and monitor ticks.
                var monitorStop = (CancellationTokenSource)custody.GetType().GetField("_monitorStop", flags)!.GetValue(custody)!;
                monitorStop.Cancel();
                await ((Task)custody.GetType().GetField("_monitor", flags)!.GetValue(custody)!).WaitAsync(TimeSpan.FromSeconds(5));
            }
            var injected = new IOException("active reader fault injection");
            var failed = cancelled ? Task.FromCanceled<string>(new CancellationToken(true)) : Task.FromException<string>(injected);
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = custody.CustodyLostToken.Register(() => lost.TrySetResult());
            readerField.SetValue(guard, failed);

            if (pollMonitor)
                await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var failure = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
                custody.EnsureActiveAsync(CancellationToken.None).AsTask());
            if (cancelled)
                Assert.True(HasCancellationEvidence(failure), failure.ToString());
            else
                Assert.Contains(injected.Message, failure.ToString(), StringComparison.Ordinal);
            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
            Assert.False(process.HasExited);
            await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() => custody.ReleaseHeadReferenceGuardAsync(CancellationToken.None));
            Assert.True(File.Exists(Path.Combine(_repository, ".git", "HEAD.lock")));
            Assert.True(File.Exists(Path.Combine(_repository, ".git", "index.lock")));

            var disposal = custody.DisposeAsync().AsTask();
            var cleanup = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() => disposal.WaitAsync(TimeSpan.FromSeconds(20)));
            if (cancelled)
                Assert.True(HasCancellationEvidence(cleanup), cleanup.ToString());
            else
                Assert.Contains(injected.Message, cleanup.ToString(), StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(_repository, ".git", "HEAD.lock")));
            Assert.False(File.Exists(Path.Combine(_repository, ".git", "index.lock")));
            Assert.Same(disposal, custody.DisposeAsync().AsTask());
        }
        finally
        {
            await Record.ExceptionAsync(() => custody.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
            if (originalReader is not null)
                await originalReader.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData("_indexProcess", "_errorTask")]
    [InlineData("_indexProcess", "_outputTask")]
    [InlineData("_headProcess", "_errorTask")]
    [InlineData("_headProcess", "_outputTask")]
    public async Task WorktreeCustody_ReaderObserverInvalidatesEvenWhileOperationGateIsHeld(
        string guardFieldName, string readerFieldName)
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository, "refs/heads/main", mutationLease, TimeSpan.FromSeconds(5), CancellationToken.None);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var gate = (SemaphoreSlim)custody.GetType().GetField("_gate", flags)!.GetValue(custody)!;
        var reader = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string>? originalReader = null;
        Task[] originalObservers = [];
        var gateHeld = false;
        try
        {
            Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(5)));
            gateHeld = true;
            var guard = custody.GetType().GetField(guardFieldName, flags)!.GetValue(custody)!;
            var process = (Process)guard.GetType().GetField("_process", flags)!.GetValue(guard)!;
            var readerField = guard.GetType().GetField(readerFieldName, flags)!;
            originalReader = Assert.IsAssignableFrom<Task<string>>(readerField.GetValue(guard));
            var observerField = guard.GetType().GetField("_failureObservers", flags)!;
            originalObservers = (Task[])observerField.GetValue(guard)!;
            // Rewire this fixture's reader/observers using the production arming
            // path. Retain and join original real-pipe readers/observers below.
            readerField.SetValue(guard, reader.Task);
            observerField.SetValue(guard, Array.Empty<Task>());
            custody.GetType().GetMethod("WatchGuardOutput", flags)!.Invoke(custody, [guard]);
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = custody.CustodyLostToken.Register(() => lost.TrySetResult());
            var injected = new IOException("observer failure with gate held");
            reader.SetException(injected);
            await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
            Assert.False(process.HasExited);
            Assert.Equal(0, gate.CurrentCount);
            gate.Release();
            gateHeld = false;
            var failure = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
                custody.EnsureActiveAsync(CancellationToken.None).AsTask());
            Assert.Contains(injected.Message, failure.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            if (gateHeld) gate.Release();
            reader.TrySetResult("");
            await Record.ExceptionAsync(() => custody.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
            if (originalReader is not null)
                await originalReader.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(originalObservers).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.False(File.Exists(Path.Combine(_repository, ".git", "HEAD.lock")));
        Assert.False(File.Exists(Path.Combine(_repository, ".git", "index.lock")));
    }

    [Fact]
    public async Task WorktreeCustody_AllFourReaderFailuresRemainVisibleAtBoundaryAndDisposal()
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository, "refs/heads/main", mutationLease, TimeSpan.FromSeconds(5), CancellationToken.None);
        var originals = new List<Task<string>>();
        var failures = new List<Exception>();
        try
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var monitorStop = (CancellationTokenSource)custody.GetType().GetField("_monitorStop", flags)!.GetValue(custody)!;
            monitorStop.Cancel();
            await ((Task)custody.GetType().GetField("_monitor", flags)!.GetValue(custody)!).WaitAsync(TimeSpan.FromSeconds(5));
            foreach (var guardName in new[] { "_indexProcess", "_headProcess" })
            {
                var guard = custody.GetType().GetField(guardName, flags)!.GetValue(custody)!;
                foreach (var readerName in new[] { "_errorTask", "_outputTask" })
                {
                    var field = guard.GetType().GetField(readerName, flags)!;
                    originals.Add(Assert.IsAssignableFrom<Task<string>>(field.GetValue(guard)));
                    var injected = new IOException(guardName + readerName + " failed");
                    failures.Add(injected);
                    field.SetValue(guard, Task.FromException<string>(injected));
                }
            }
            var boundary = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
                custody.EnsureActiveAsync(CancellationToken.None).AsTask());
            Assert.All(failures, failure => Assert.Contains(failure.Message, boundary.ToString(), StringComparison.Ordinal));
            var cleanup = await Assert.ThrowsAsync<AggregateException>(() => custody.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.All(failures, failure => Assert.Contains(failure.Message, cleanup.ToString(), StringComparison.Ordinal));
            Assert.False(File.Exists(Path.Combine(_repository, ".git", "HEAD.lock")));
            Assert.False(File.Exists(Path.Combine(_repository, ".git", "index.lock")));
        }
        finally
        {
            await Record.ExceptionAsync(() => custody.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
            await Task.WhenAll(originals).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task WorktreeCustody_ReleasedGuardFailureCannotInvalidateReplacementGeneration()
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        await using var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository, "refs/heads/main", mutationLease, TimeSpan.FromSeconds(5), CancellationToken.None);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var oldHead = custody.GetType().GetField("_headProcess", flags)!.GetValue(custody)!;
        await custody.ReleaseHeadReferenceGuardAsync(CancellationToken.None);
        await custody.ReacquireHeadReferenceGuardAsync("refs/heads/main", CancellationToken.None);
        Assert.NotSame(oldHead, custody.GetType().GetField("_headProcess", flags)!.GetValue(custody));
        custody.GetType().GetMethod("OnGuardOutputFailure", flags)!.Invoke(custody, [oldHead, new IOException("retired guard late notification")]);
        await custody.EnsureActiveAsync(CancellationToken.None);
        Assert.False(custody.CustodyLostToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData("write")]
    [InlineData("flush")]
    [InlineData("close")]
    public async Task WorktreeCustody_BlockedStdinPhaseUsesStopDeadlineAndStillStopsOtherGuard(string phase)
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository, "refs/heads/main", mutationLease, TimeSpan.FromSeconds(5), CancellationToken.None);
        using var unblock = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var guard = custody.GetType().GetField("_headProcess", flags)!.GetValue(custody)!;
            var process = (Process)guard.GetType().GetField("_process", flags)!.GetValue(guard)!;
            var input = guard.GetType().GetField("_input", flags)!.GetValue(guard)!;
            var writerField = input.GetType().GetField("_writer", flags)!;
            var writer = (TextWriter)writerField.GetValue(input)!;
            writerField.SetValue(input, new HeldCustodyInputWriter(writer, phase, entered, unblock));
            var errorReader = (Task<string>)guard.GetType().GetField("_errorTask", flags)!.GetValue(guard)!;
            var processExit = process.WaitForExitAsync();
            var stopMethod = guard.GetType().GetMethod("StopAsync", flags | System.Reflection.BindingFlags.Public)!;
            var stop = (Task)stopMethod.Invoke(guard, [true, TimeSpan.FromSeconds(1)])!;

            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await processExit.WaitAsync(TimeSpan.FromSeconds(15));
            // The child was terminated while stdin was still blocked; no caller-side
            // synchronous Close is allowed to prevent force-kill from being reached.
            Assert.False(unblock.IsSet);
            unblock.Set();
            var failure = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(
                () => stop.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.True(HasCancellationEvidence(failure), failure.ToString());
            Assert.Same(stop, stopMethod.Invoke(guard, [true, TimeSpan.FromSeconds(1)]));
            await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(
                () => custody.EnsureActiveAsync(CancellationToken.None).AsTask());

            // A launcher exit alone does not settle Git's lock cleanup. Join the
            // actual stdin owner and stderr EOF before sampling any residual lock.
            var inputClose = (Task)input.GetType().GetField("_closeTask", flags)!.GetValue(input)!;
            Assert.True(inputClose.IsCompleted);
            await errorReader.WaitAsync(TimeSpan.FromSeconds(10));
            var headLock = Path.Combine(_repository, ".git", "HEAD.lock");
            var residualLockExists = File.Exists(headLock);
            var residualLockBytes = residualLockExists ? await File.ReadAllBytesAsync(headLock) : null;
            var residualLockCreatedAt = File.GetCreationTimeUtc(headLock);

            var disposal = custody.DisposeAsync().AsTask();
            var disposalFailure = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(
                () => disposal.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.True(HasCancellationEvidence(disposalFailure), disposalFailure.ToString());
            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
            Assert.False(File.Exists(Path.Combine(_repository, ".git", "index.lock")));
            Assert.Equal(residualLockExists, File.Exists(headLock));
            if (residualLockExists)
            {
                Assert.Equal(residualLockBytes, await File.ReadAllBytesAsync(headLock));
                Assert.Equal(residualLockCreatedAt, File.GetCreationTimeUtc(headLock));
            }
            Assert.Same(disposal, custody.DisposeAsync().AsTask());
            Assert.Same(disposalFailure, await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(
                () => custody.DisposeAsync().AsTask()));
        }
        finally
        {
            unblock.Set();
            await Record.ExceptionAsync(() => custody.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
        }
    }

    [Fact]
    public async Task WorktreeCustody_HeadAcquireFailureCleansAlreadyAcquiredIndex()
    {
        RunGit("branch", "-M", "main");
        var gitDirectory = RunGit("rev-parse", "--absolute-git-dir").Trim();
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        await Assert.ThrowsAsync<GitWorktreeCustodyUnavailableException>(() => CreateSut().AcquireWorktreeCustodyAsync(
            _repository, "refs/heads/not-the-current-ref", mutationLease, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(gitDirectory, "HEAD.lock")));
        Assert.False(File.Exists(Path.Combine(gitDirectory, "index.lock")));
        RunGit("update-index", "--refresh");
    }

    [Theory]
    [InlineData("HEAD.lock")]
    [InlineData("index.lock")]
    public async Task WorktreeCustody_DirectoryAtLockPathIsRejectedWithoutModification(string name)
    {
        RunGit("branch", "-M", "main");
        var gitDirectory = RunGit("rev-parse", "--absolute-git-dir").Trim();
        var directory = Path.Combine(gitDirectory, name);
        Directory.CreateDirectory(directory);
        var marker = Path.Combine(directory, "owned-by-someone-else");
        await File.WriteAllTextAsync(marker, "do not touch");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        await Assert.ThrowsAsync<GitWorktreeCustodyUnavailableException>(() => CreateSut().AcquireWorktreeCustodyAsync(
            _repository, "refs/heads/main", mutationLease, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal("do not touch", await File.ReadAllTextAsync(marker));
    }

    [Fact]
    public async Task WorktreeCustody_ExistingUnknownLockFailsClosedWithoutDeletingIt()
    {
        RunGit("branch", "-M", "main");
        var gitDirectory = RunGit("rev-parse", "--absolute-git-dir").Trim();
        var indexLock = Path.Combine(gitDirectory, "index.lock");
        const string marker = "owned by another git process";
        await File.WriteAllTextAsync(indexLock, marker);
        await using var mutationLease = new AlwaysActiveProjectLockLease();

        var exception = await Assert.ThrowsAsync<GitWorktreeCustodyUnavailableException>(() =>
            CreateSut().AcquireWorktreeCustodyAsync(
                _repository,
                "refs/heads/main",
                mutationLease,
                TimeSpan.FromMilliseconds(500),
                CancellationToken.None));

        Assert.Contains("lock", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(indexLock));
        Assert.Equal(marker, await File.ReadAllTextAsync(indexLock));
        File.Delete(indexLock);
    }

    [Fact]
    public async Task WorktreeCustody_ReacquireFailsClosedWhenHeadDriftsDuringPublicationWindow()
    {
        RunGit("branch", "-M", "main");
        var baseCommit = RunGit("rev-parse", "HEAD").Trim();
        RunGit("branch", "feature", baseCommit);
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository,
            "refs/heads/main",
            mutationLease,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        try
        {
            await custody.ReleaseHeadReferenceGuardAsync(CancellationToken.None);
            RunGit("symbolic-ref", "HEAD", "refs/heads/feature");

            await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
                custody.ReacquireHeadReferenceGuardAsync("refs/heads/main", CancellationToken.None));
            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
            await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(async () =>
                await custody.EnsureActiveAsync(CancellationToken.None));
        }
        finally
        {
            await custody.DisposeAsync();
        }
    }

    [Fact]
    public async Task WorktreeCustody_CancelledReacquireMarksLostAndTokenRemainsInspectableAfterDispose()
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository,
            "refs/heads/main",
            mutationLease,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        try
        {
            await custody.ReleaseHeadReferenceGuardAsync(CancellationToken.None);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                custody.ReacquireHeadReferenceGuardAsync("refs/heads/main", cancellation.Token));
            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
        }
        finally
        {
            await custody.DisposeAsync();
        }

        Assert.True(custody.CustodyLostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task WorktreeCustody_SourceLeaseLossDuringReacquirePreservesLeaseLossPriority()
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new ControllableProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository,
            "refs/heads/main",
            mutationLease,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        try
        {
            await custody.ReleaseHeadReferenceGuardAsync(CancellationToken.None);
            mutationLease.Lose();

            await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
                custody.ReacquireHeadReferenceGuardAsync("refs/heads/main", CancellationToken.None));
            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
        }
        finally
        {
            await custody.DisposeAsync();
        }
    }

    [Fact]
    public async Task WorktreeCustody_GuardProcessExitSignalsCustodyLoss()
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository,
            "refs/heads/main",
            mutationLease,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        try
        {
            var indexGuard = custody.GetType()
                .GetField("_indexProcess", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(custody)!;
            var process = (Process)indexGuard.GetType()
                .GetField("_process", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(indexGuard)!;
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, custody.CustodyLostToken)
                    .WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
            }

            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
            await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(async () =>
                await custody.EnsureActiveAsync(CancellationToken.None));
        }
        finally
        {
            await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() => custody.DisposeAsync().AsTask());
            var gitDirectory = RunGit("rev-parse", "--absolute-git-dir").Trim();
            Assert.True(File.Exists(Path.Combine(gitDirectory, "index.lock")));
            Assert.False(File.Exists(Path.Combine(gitDirectory, "HEAD.lock")));
        }
    }

    [Fact]
    public async Task WorktreeCustody_ConcurrentDisposeCallsJoinCleanupAndCancelLifetimeToken()
    {
        RunGit("branch", "-M", "main");
        var gitDirectory = RunGit("rev-parse", "--absolute-git-dir").Trim();
        var indexLock = Path.Combine(gitDirectory, "index.lock");
        var headLock = Path.Combine(gitDirectory, "HEAD.lock");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository,
            "refs/heads/main",
            mutationLease,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        var gate = (SemaphoreSlim)custody.GetType()
            .GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(custody)!;

        await gate.WaitAsync();
        Task[] disposals;
        try
        {
            disposals = Enumerable.Range(0, 32)
                .Select(_ => custody.DisposeAsync().AsTask())
                .ToArray();

            await Task.Delay(100);
            Assert.True(custody.CustodyLostToken.IsCancellationRequested);
            Assert.All(disposals, disposal => Assert.False(disposal.IsCompleted));
            Assert.All(disposals, disposal => Assert.Same(disposals[0], disposal));
            Assert.True(File.Exists(indexLock));
            Assert.True(File.Exists(headLock));
        }
        finally
        {
            gate.Release();
        }

        await Task.WhenAll(disposals).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(File.Exists(indexLock));
        Assert.False(File.Exists(headLock));
    }

    [Fact]
    public async Task WorktreeCustody_PublicOperationsQueuedDuringDisposeFailDeterministically()
    {
        RunGit("branch", "-M", "main");
        await using var mutationLease = new AlwaysActiveProjectLockLease();
        var custody = await CreateSut().AcquireWorktreeCustodyAsync(
            _repository,
            "refs/heads/main",
            mutationLease,
            TimeSpan.FromSeconds(5),
            CancellationToken.None);
        var gate = (SemaphoreSlim)custody.GetType()
            .GetField("_gate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(custody)!;

        await gate.WaitAsync();
        var queuedEnsure = custody.EnsureActiveAsync(CancellationToken.None).AsTask();
        var disposal = custody.DisposeAsync().AsTask();
        try
        {
            await Task.Delay(100);
            Assert.False(queuedEnsure.IsCompleted);
            Assert.False(disposal.IsCompleted);
        }
        finally
        {
            gate.Release();
        }

        await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() => queuedEnsure);
        await disposal.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(custody.CustodyLostToken.IsCancellationRequested);

        await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(async () =>
            await custody.EnsureActiveAsync(CancellationToken.None));
        await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
            custody.ReleaseHeadReferenceGuardAsync(CancellationToken.None));
        await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
            custody.ReacquireHeadReferenceGuardAsync("refs/heads/main", CancellationToken.None));
    }
    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
        }
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private GitTool CreateSut()
    {
        var options = new AgentOptions();
        var shell = new ShellTool(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root], AllowedExecutables = ["git"] }, options);
        return new GitTool(shell, options);
    }

    private sealed class RejectingPatchApplier : IPatchApplier
    {
        public int ApplyCalls { get; private set; }

        public Task<PatchRollbackToken> ApplyAsync(
            string projectPath,
            CodePatch patch,
            IReadOnlyCollection<string> allowedPaths,
            CancellationToken cancellationToken)
        {
            ApplyCalls++;
            throw new InvalidOperationException("Patch dispatch was not expected after worktree branch drift.");
        }

        public Task RollbackAsync(PatchRollbackToken token, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Rollback was not expected after pre-mutation worktree branch drift.");
    }

    private sealed class MutationCountingGitTool(IGitTool inner) : IGitTool
    {
        public bool SupportsAtomicReferenceUpdates => inner.SupportsAtomicReferenceUpdates;
        public int CreateCommitObjectCalls { get; private set; }
        public int CompareExchangeCalls { get; private set; }

        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.IsRepositoryAsync(projectPath, cancellationToken);

        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.GetHeadShaAsync(projectPath, cancellationToken);

        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.DiffAsync(projectPath, cancellationToken);

        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            inner.CommitAsync(projectPath, message, relativePaths, cancellationToken);

        public Task<string?> GetCurrentReferenceAsync(string projectPath, CancellationToken cancellationToken) =>
            inner.GetCurrentReferenceAsync(projectPath, cancellationToken);

        public Task<string?> GetReferenceObjectIdAsync(
            string projectPath,
            string referenceName,
            CancellationToken cancellationToken) =>
            inner.GetReferenceObjectIdAsync(projectPath, referenceName, cancellationToken);

        public Task<GitCommitObjectResult> CreateCommitObjectAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            string parentObjectId,
            IProjectLockLease mutationLease,
            CancellationToken cancellationToken)
        {
            CreateCommitObjectCalls++;
            return inner.CreateCommitObjectAsync(
                projectPath,
                message,
                relativePaths,
                parentObjectId,
                mutationLease,
                cancellationToken);
        }

        public Task<GitReferenceUpdateResult> CompareExchangeReferenceAsync(
            string projectPath,
            string referenceName,
            string newObjectId,
            string expectedOldObjectId,
            IProjectLockLease mutationLease,
            CancellationToken cancellationToken)
        {
            CompareExchangeCalls++;
            return inner.CompareExchangeReferenceAsync(
                projectPath,
                referenceName,
                newObjectId,
                expectedOldObjectId,
                mutationLease,
                cancellationToken);
        }
    }

    private sealed class ControllableProjectLockLease : IProjectLockLease
    {
        private readonly CancellationTokenSource _lost = new();
        private readonly CancellationToken _lostToken;

        public ControllableProjectLockLease()
        {
            _lostToken = _lost.Token;
        }

        public CancellationToken LeaseLostToken => _lostToken;

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_lost.IsCancellationRequested)
                throw new ProjectLockLeaseLostException("Injected source mutation lease loss.");
            return ValueTask.CompletedTask;
        }

        public void Lose() => _lost.Cancel();

        public ValueTask DisposeAsync()
        {
            _lost.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AlwaysActiveProjectLockLease : IProjectLockLease
    {
        public CancellationToken LeaseLostToken => CancellationToken.None;

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private string RunGit(params string[] arguments)
    {
        var result = RunGitResult(arguments);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {result.StandardError}");
        return result.StandardOutput;
    }

    private (int ExitCode, string StandardOutput, string StandardError) RunGitResult(params string[] arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = _repository,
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
        return (process.ExitCode, output, error);
    }
    private static bool HasCancellationEvidence(Exception failure) =>
        failure is OperationCanceledException ||
        (failure is AggregateException aggregate && aggregate.InnerExceptions.Any(HasCancellationEvidence)) ||
        (failure.InnerException is not null && HasCancellationEvidence(failure.InnerException));

    private sealed class HeldCustodyInputWriter(
        TextWriter inner, string blockedPhase, TaskCompletionSource entered, ManualResetEventSlim unblock) : TextWriter
    {
        public override System.Text.Encoding Encoding => inner.Encoding;

        // Intentionally suppress abort/flush so the real Git transaction stays live
        // until force-kill. Existing normal-disposal tests cover successful abort/EOF.
        public override void WriteLine(string? value) => Hold("write");
        public override void Flush() => Hold("flush");
        public override void Close()
        {
            try { Hold("close"); }
            finally { inner.Close(); }
        }
        private void Hold(string phase)
        {
            if (phase != blockedPhase) return;
            entered.TrySetResult();
            if (!unblock.Wait(TimeSpan.FromSeconds(20)))
                throw new TimeoutException("Test did not release the held Git stdin phase.");
        }
    }

}
