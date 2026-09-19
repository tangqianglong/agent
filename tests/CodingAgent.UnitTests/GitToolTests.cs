using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitToolTests
{
    [Fact]
    public async Task CommitAsync_StagesAndCommitsOnlyExplicitLiteralPaths()
    {
        var shell = new RecordingShellTool();
        var sut = new GitTool(shell);

        var result = await sut.CommitAsync(
            "C:/repo",
            "agent change",
            ["src/A.cs", "tests\\A.Tests.cs", "src/A.cs"],
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Collection(shell.Commands,
            checkAttributes => Assert.Equal(
                ["check-attr", "-z", "filter", "merge", "--", "src/A.cs", "tests/A.Tests.cs"],
                checkAttributes.Arguments),
            add => Assert.Equal(
                ["add", "--", ":(literal)src/A.cs", ":(literal)tests/A.Tests.cs"],
                add.Arguments),
            commit => Assert.Equal(
                ["commit", "-m", "agent change", "--", ":(literal)src/A.cs", ":(literal)tests/A.Tests.cs"],
                commit.Arguments));

        Assert.All(shell.Commands, AssertSafeGitEnvironment);
        AssertNoCommitIdentity(shell.Commands[0]);
        AssertNoCommitIdentity(shell.Commands[1]);
        AssertCommitIdentity(shell.Commands[2]);
    }

    [Fact]
    public async Task CommitAsync_RejectsConfiguredGitFilterBeforeStaging()
    {
        var shell = new RecordingShellTool(command =>
            command.Arguments[0] == "check-attr"
                ? Succeeded(command, "src/A.cs\0filter\0evil\0src/A.cs\0merge\0unspecified\0")
                : Succeeded(command));
        var sut = new GitTool(shell);

        var result = await sut.CommitAsync("C:/repo", "message", ["src/A.cs"], CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("Git filter", result.StandardError, StringComparison.Ordinal);
        Assert.Single(shell.Commands);
        Assert.Equal("check-attr", shell.Commands[0].Arguments[0]);
    }

    [Fact]
    public async Task CommitAsync_WhenLeaseIsLostAfterAdd_DoesNotStartCommit()
    {
        await using var lease = new ControllableProjectLockLease();
        var shell = new RecordingShellTool(command =>
        {
            if (command.Arguments[0] == "add")
                lease.Lose();
            return command.Arguments[0] == "check-attr"
                ? Succeeded(command, "src/A.cs\0filter\0unspecified\0src/A.cs\0merge\0unspecified\0")
                : Succeeded(command);
        });
        var sut = new GitTool(shell);

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
            sut.CommitAsync("C:/repo", "message", ["src/A.cs"], lease, CancellationToken.None));

        Assert.Contains(shell.Commands, command => command.Arguments[0] == "add");
        Assert.DoesNotContain(shell.Commands, command => command.Arguments[0] == "commit");
    }

    [Fact]
    public async Task CommitAsync_AllowsUnspecifiedGitFilter()
    {
        var shell = new RecordingShellTool(command =>
            command.Arguments[0] == "check-attr"
                ? Succeeded(command, "src/A.cs\0filter\0unspecified\0src/A.cs\0merge\0unspecified\0")
                : Succeeded(command));
        var sut = new GitTool(shell);

        var result = await sut.CommitAsync("C:/repo", "message", ["src/A.cs"], CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, shell.Commands.Count);
    }

    [Fact]
    public async Task RemoveWorktreePreserveBranch_RemovesOnlyWorktree()
    {
        var shell = new RecordingShellTool();
        var sut = new GitTool(shell);
        var worktree = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-archive-test"));

        var result = await sut.RemoveWorktreePreserveBranchAsync(
            Path.GetFullPath(Path.GetTempPath()),
            worktree,
            "coding-agent/approval",
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        var command = Assert.Single(shell.Commands);
        Assert.Equal(["worktree", "remove", "--force", worktree], command.Arguments);
        Assert.DoesNotContain(command.Arguments, argument =>
            string.Equals(argument, "branch", StringComparison.Ordinal));
        AssertSafeGitEnvironment(command);
    }

    [Fact]
    public async Task CompareExchangeReference_RejectsDetachedHeadBeforeShellDispatch()
    {
        var shell = new RecordingShellTool();
        var sut = new GitTool(shell);
        await using var lease = new CountingProjectLockLease();

        var result = await sut.CompareExchangeReferenceAsync(
            "C:/repo",
            "HEAD",
            new string('b', 40),
            new string('a', 40),
            lease,
            CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.Failed, result.Status);
        Assert.Contains("detached HEAD", result.StandardError, StringComparison.Ordinal);
        Assert.Empty(shell.Commands);
        Assert.Equal(0, lease.EnsureActiveCalls);
    }

    [Fact]
    public async Task InspectReference_FoundReturnsLowercaseFullObjectId()
    {
        var objectId = new string('A', 40);
        var shell = new RecordingShellTool(command => command.Arguments.Contains("--hash", StringComparer.Ordinal)
            ? Succeeded(command, objectId + Environment.NewLine)
            : Succeeded(command));
        var sut = new GitTool(shell);

        var result = await sut.InspectReferenceAsync(
            "C:/repo",
            "refs/heads/coding-agent/recovery",
            CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Found, result.Status);
        Assert.Equal(objectId.ToLowerInvariant(), result.ObjectId);
        Assert.Collection(
            shell.Commands,
            command => Assert.Equal(
                ["show-ref", "--verify", "--quiet", "refs/heads/coding-agent/recovery"],
                command.Arguments),
            command => Assert.Equal(
                ["show-ref", "--verify", "--hash", "refs/heads/coding-agent/recovery"],
                command.Arguments));
        Assert.All(shell.Commands, AssertSafeGitEnvironment);
    }

    [Fact]
    public async Task InspectReference_QuietExitOneReturnsMissing()
    {
        var shell = new RecordingShellTool(command => Failed(command, 1, string.Empty));
        var sut = new GitTool(shell);

        var result = await sut.InspectReferenceAsync(
            "C:/repo",
            "refs/heads/coding-agent/missing",
            CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Missing, result.Status);
        Assert.Null(result.ObjectId);
        Assert.Single(shell.Commands);
    }

    [Fact]
    public async Task InspectReference_QuietFailureReturnsFailed()
    {
        var shell = new RecordingShellTool(command => Failed(command, 128, "repository unavailable"));
        var sut = new GitTool(shell);

        var result = await sut.InspectReferenceAsync(
            "C:/repo",
            "refs/heads/coding-agent/recovery",
            CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Failed, result.Status);
        Assert.Contains("repository unavailable", result.StandardError, StringComparison.Ordinal);
        Assert.Single(shell.Commands);
    }

    [Fact]
    public async Task InspectReference_HashReadFailureWithExistingReferenceReturnsFailed()
    {
        var invocation = 0;
        var shell = new RecordingShellTool(command => ++invocation switch
        {
            1 => Succeeded(command),
            2 => Failed(command, 128, "hash read failed"),
            3 => Succeeded(command),
            _ => throw new InvalidOperationException("Unexpected Git invocation.")
        });
        var sut = new GitTool(shell);

        var result = await sut.InspectReferenceAsync(
            "C:/repo",
            "refs/heads/coding-agent/recovery",
            CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Failed, result.Status);
        Assert.Contains("hash read failed", result.StandardError, StringComparison.Ordinal);
        Assert.Equal(3, shell.Commands.Count);
    }

    [Fact]
    public async Task DeleteReferenceIfMatches_CompareDeletesExpectedReference()
    {
        var expected = new string('a', 40);
        var invocation = 0;
        var shell = new RecordingShellTool(command => ++invocation switch
        {
            1 => Succeeded(command),
            2 => Succeeded(command, expected),
            3 => Succeeded(command),
            4 => Failed(command, 1, string.Empty),
            _ => throw new InvalidOperationException("Unexpected Git invocation.")
        });
        var sut = new GitTool(shell);

        var result = await sut.DeleteReferenceIfMatchesAsync(
            "C:/repo",
            "refs/heads/coding-agent/recovery",
            expected,
            CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.Updated, result.Status);
        Assert.Equal(
            ["update-ref", "-d", "refs/heads/coding-agent/recovery", expected],
            shell.Commands[2].Arguments);
        Assert.All(shell.Commands, AssertSafeGitEnvironment);
    }

    [Fact]
    public async Task DeleteReferenceIfMatches_MissingReferenceIsIdempotent()
    {
        var shell = new RecordingShellTool(command => Failed(command, 1, string.Empty));
        var sut = new GitTool(shell);

        var result = await sut.DeleteReferenceIfMatchesAsync(
            "C:/repo",
            "refs/heads/coding-agent/missing",
            new string('a', 40),
            CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.AlreadyUpdated, result.Status);
        Assert.DoesNotContain(shell.Commands, command => command.Arguments[0] == "update-ref");
    }

    [Fact]
    public async Task DeleteReferenceIfMatches_RejectsObservedObjectIdMismatch()
    {
        var observed = new string('b', 40);
        var invocation = 0;
        var shell = new RecordingShellTool(command => ++invocation switch
        {
            1 => Succeeded(command),
            2 => Succeeded(command, observed),
            _ => throw new InvalidOperationException("Unexpected Git invocation.")
        });
        var sut = new GitTool(shell);

        var result = await sut.DeleteReferenceIfMatchesAsync(
            "C:/repo",
            "refs/heads/coding-agent/recovery",
            new string('a', 40),
            CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.Conflict, result.Status);
        Assert.Equal(observed, result.ObservedObjectId);
        Assert.DoesNotContain(shell.Commands, command => command.Arguments[0] == "update-ref");
    }

    [Fact]
    public async Task DeleteReferenceIfMatches_PostCommandReferenceDriftReturnsConflict()
    {
        var expected = new string('a', 40);
        var drifted = new string('b', 40);
        var invocation = 0;
        var shell = new RecordingShellTool(command => ++invocation switch
        {
            1 => Succeeded(command),
            2 => Succeeded(command, expected),
            3 => Failed(command, 1, "compare-delete lost race"),
            4 => Succeeded(command),
            5 => Succeeded(command, drifted),
            _ => throw new InvalidOperationException("Unexpected Git invocation.")
        });
        var sut = new GitTool(shell);

        var result = await sut.DeleteReferenceIfMatchesAsync(
            "C:/repo",
            "refs/heads/coding-agent/recovery",
            expected,
            CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.Conflict, result.Status);
        Assert.Equal(drifted, result.ObservedObjectId);
    }

    [Fact]
    public async Task DeleteReferenceIfMatches_PostCommandInspectionFailureIsIndeterminate()
    {
        var expected = new string('a', 40);
        var invocation = 0;
        var shell = new RecordingShellTool(command => ++invocation switch
        {
            1 => Succeeded(command),
            2 => Succeeded(command, expected),
            3 => Succeeded(command),
            4 => Failed(command, 128, "post-delete inspection failed"),
            _ => throw new InvalidOperationException("Unexpected Git invocation.")
        });
        var sut = new GitTool(shell);

        var result = await sut.DeleteReferenceIfMatchesAsync(
            "C:/repo",
            "refs/heads/coding-agent/recovery",
            expected,
            CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.Indeterminate, result.Status);
        Assert.Contains("post-delete inspection failed", result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("./file.txt")]
    [InlineData("")]
    public async Task CommitAsync_RejectsUnsafeOrEmptyPaths(string path)
    {
        var shell = new RecordingShellTool();
        var sut = new GitTool(shell);

        var result = await sut.CommitAsync("C:/repo", "message", [path], CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Empty(shell.Commands);
    }

    [Fact]
    public async Task GetWorktreeRegistration_ParsesExactNulDelimitedRegistration()
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-git-registration-repo"));
        var worktreePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-git-registration-worktree"));
        var head = new string('a', 40);
        var porcelain = string.Join('\0',
        [
            $"worktree {repositoryRoot}",
            $"HEAD {head}",
            "branch refs/heads/main",
            string.Empty,
            $"worktree {worktreePath}",
            $"HEAD {head}",
            "branch refs/heads/coding-agent/recovery",
            "locked recovery-test",
            string.Empty,
            string.Empty
        ]);
        var shell = new RecordingShellTool(command => Succeeded(command, porcelain));
        var sut = new GitTool(shell);

        var registration = await sut.GetWorktreeRegistrationAsync(
            repositoryRoot,
            worktreePath,
            CancellationToken.None);

        Assert.NotNull(registration);
        Assert.Equal(worktreePath, registration.WorktreePath, ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal(head, registration.HeadObjectId);
        Assert.Equal("refs/heads/coding-agent/recovery", registration.BranchReference);
        Assert.True(registration.IsLocked);
        Assert.False(registration.IsBare);
        Assert.False(registration.IsDetached);
        Assert.False(registration.IsPrunable);
        var command = Assert.Single(shell.Commands);
        Assert.Equal(["worktree", "list", "--porcelain", "-z"], command.Arguments);
        AssertSafeGitEnvironment(command);
    }

    [Theory]
    [InlineData("unknown-field")]
    [InlineData("branch refs/heads/duplicate")]
    public async Task GetWorktreeRegistration_MalformedPorcelainFailsClosed(string malformedField)
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-git-malformed-repo"));
        var worktreePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-git-malformed-worktree"));
        var head = new string('b', 40);
        var porcelain = string.Join('\0',
        [
            $"worktree {worktreePath}",
            $"HEAD {head}",
            "branch refs/heads/coding-agent/recovery",
            malformedField,
            string.Empty,
            string.Empty
        ]);
        var shell = new RecordingShellTool(command => Succeeded(command, porcelain));
        var sut = new GitTool(shell);

        var inspection = await sut.InspectWorktreeRegistrationAsync(
            repositoryRoot,
            worktreePath,
            CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Failed, inspection.Status);
        Assert.Null(inspection.Registration);
        Assert.Contains("malformed", inspection.StandardError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CherryPickAsync_UsesSourceTrailerOption()
    {
        var shell = new RecordingShellTool();
        var sut = new GitTool(shell);
        var commitSha = new string('a', 40);

        var result = await sut.CherryPickAsync("C:/repo", commitSha, CancellationToken.None);

        Assert.True(result.IsSuccess);
        var command = Assert.Single(shell.Commands);
        Assert.Equal(["cherry-pick", "-x", commitSha], command.Arguments);
        AssertSafeGitEnvironment(command);
        AssertCommitIdentity(command);
    }

    [Fact]
    public async Task GetCommitParentShaAsync_ReturnsNormalizedFullObjectId()
    {
        var parent = new string('A', 40);
        var revision = new string('b', 40);
        var shell = new RecordingShellTool(command => Succeeded(command, parent + "\r\n"));
        var sut = new GitTool(shell);

        var result = await sut.GetCommitParentShaAsync("C:/repo", revision, CancellationToken.None);

        Assert.Equal(parent.ToLowerInvariant(), result);
        var command = Assert.Single(shell.Commands);
        Assert.Equal(["rev-parse", revision + "^"], command.Arguments);
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("../main")]
    [InlineData("abc")]
    public async Task GetCommitParentShaAsync_RejectsUnsafeRevisionWithoutShell(string revision)
    {
        var shell = new RecordingShellTool();
        var sut = new GitTool(shell);

        var result = await sut.GetCommitParentShaAsync("C:/repo", revision, CancellationToken.None);

        Assert.Null(result);
        Assert.Empty(shell.Commands);
    }

    [Fact]
    public async Task GetChangedFilesBetweenAsync_ParsesStrictNulDelimitedPaths()
    {
        var baseSha = new string('a', 40);
        var targetSha = new string('b', 40);
        var shell = new RecordingShellTool(command => Succeeded(command, "src/A.cs\0tests/A.Tests.cs\0"));
        var sut = new GitTool(shell);

        var result = await sut.GetChangedFilesBetweenAsync(
            "C:/repo",
            baseSha,
            targetSha,
            CancellationToken.None);

        Assert.Equal(["src/A.cs", "tests/A.Tests.cs"], result);
        var command = Assert.Single(shell.Commands);
        Assert.Equal(
            ["diff", "--name-only", "-z", "--no-renames", baseSha, targetSha, "--", ":(top,literal,exclude).coding-agent-workspace.json"],
            command.Arguments);
    }

    [Theory]
    [InlineData("src/A.cs")]
    [InlineData("src/A.cs\0src/A.cs\0")]
    [InlineData("../secret.cs\0")]
    [InlineData("src/evil\nname.cs\0")]
    public async Task GetChangedFilesBetweenAsync_MalformedPathsFailClosed(string output)
    {
        var shell = new RecordingShellTool(command => Succeeded(command, output));
        var sut = new GitTool(shell);

        var result = await sut.GetChangedFilesBetweenAsync(
            "C:/repo",
            new string('a', 40),
            new string('b', 40),
            CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task RevisionDiff_UsesNoRenameAndSafeRevisionArguments()
    {
        var baseSha = new string('a', 40);
        var targetSha = new string('b', 40);
        var shell = new RecordingShellTool();
        var sut = new GitTool(shell);

        var result = await sut.DiffAsync("C:/repo", baseSha, targetSha, CancellationToken.None);

        Assert.True(result.IsSuccess);
        var command = Assert.Single(shell.Commands);
        Assert.Equal(
            ["diff", "--no-ext-diff", "--no-textconv", "--no-renames", baseSha, targetSha, "--", ":(top,literal,exclude).coding-agent-workspace.json"],
            command.Arguments);
    }

    [Fact]
    public async Task GetChangedFilesAsync_RejectsDuplicateOrRenamedPorcelain()
    {
        var shell = new RecordingShellTool(command => Succeeded(command, " M src/A.cs\0 M src/A.cs\0"));
        var sut = new GitTool(shell);

        var result = await sut.GetChangedFilesAsync("C:/repo", CancellationToken.None);

        Assert.Empty(result);
        var command = Assert.Single(shell.Commands);
        Assert.Contains("--no-renames", command.Arguments);
    }

    private static void AssertCommitIdentity(ShellCommand command)
    {
        var environment = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string?>>(command.EnvironmentVariables);
        Assert.Equal("Coding Agent", environment["GIT_AUTHOR_NAME"]);
        Assert.Equal("coding-agent@localhost.invalid", environment["GIT_AUTHOR_EMAIL"]);
        Assert.Equal("Coding Agent", environment["GIT_COMMITTER_NAME"]);
        Assert.Equal("coding-agent@localhost.invalid", environment["GIT_COMMITTER_EMAIL"]);
        Assert.Null(environment["GIT_INDEX_FILE"]);
    }

    private static void AssertNoCommitIdentity(ShellCommand command)
    {
        var environment = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string?>>(command.EnvironmentVariables);
        Assert.DoesNotContain("GIT_AUTHOR_NAME", environment.Keys);
        Assert.DoesNotContain("GIT_AUTHOR_EMAIL", environment.Keys);
        Assert.DoesNotContain("GIT_COMMITTER_NAME", environment.Keys);
        Assert.DoesNotContain("GIT_COMMITTER_EMAIL", environment.Keys);
    }

    private static void AssertSafeGitEnvironment(ShellCommand command)
    {
        Assert.True(command.ClearInheritedEnvironment);
        var environment = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string?>>(command.EnvironmentVariables);
        Assert.Equal("7", environment["GIT_CONFIG_COUNT"]);
        Assert.Equal("core.hooksPath", environment["GIT_CONFIG_KEY_0"]);
        Assert.False(string.IsNullOrWhiteSpace(environment["GIT_CONFIG_VALUE_0"]));
        Assert.Equal("core.fsmonitor", environment["GIT_CONFIG_KEY_1"]);
        Assert.Equal("false", environment["GIT_CONFIG_VALUE_1"]);
        Assert.Equal("commit.gpgSign", environment["GIT_CONFIG_KEY_2"]);
        Assert.Equal("false", environment["GIT_CONFIG_VALUE_2"]);
        Assert.Equal("core.attributesFile", environment["GIT_CONFIG_KEY_3"]);
        Assert.False(string.IsNullOrWhiteSpace(environment["GIT_CONFIG_VALUE_3"]));
        Assert.Equal("credential.helper", environment["GIT_CONFIG_KEY_4"]);
        Assert.Equal(string.Empty, environment["GIT_CONFIG_VALUE_4"]);
        Assert.Equal("protocol.file.allow", environment["GIT_CONFIG_KEY_5"]);
        Assert.Equal("never", environment["GIT_CONFIG_VALUE_5"]);
        Assert.Equal("protocol.ext.allow", environment["GIT_CONFIG_KEY_6"]);
        Assert.Equal("never", environment["GIT_CONFIG_VALUE_6"]);
        Assert.Equal("1", environment["GIT_CONFIG_NOSYSTEM"]);
        Assert.Equal("1", environment["GIT_ATTR_NOSYSTEM"]);
        Assert.Equal("0", environment["GIT_TERMINAL_PROMPT"]);
        Assert.Equal("Never", environment["GCM_INTERACTIVE"]);
        Assert.Equal("cat", environment["GIT_PAGER"]);
        Assert.Equal("true", environment["GIT_EDITOR"]);
    }

    private static CommandResult Succeeded(ShellCommand command, string? standardOutput = null) => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        FileName = command.FileName,
        Arguments = string.Join(' ', command.Arguments),
        StandardOutput = standardOutput ?? (command.Arguments[0] == "check-attr"
            ? string.Concat(command.Arguments.Skip(5).SelectMany(path => new[]
            { $"{path}\0filter\0unspecified\0", $"{path}\0merge\0unspecified\0" }))
            : string.Empty),
        ExitCode = 0
    };

    private static CommandResult Failed(ShellCommand command, int exitCode, string standardError) => new()
    {
        Status = CommandExecutionStatus.Failed,
        FileName = command.FileName,
        Arguments = string.Join(' ', command.Arguments),
        StandardError = standardError,
        ExitCode = exitCode
    };

    private sealed class CountingProjectLockLease : IProjectLockLease
    {
        public int EnsureActiveCalls { get; private set; }
        public CancellationToken LeaseLostToken => CancellationToken.None;

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActiveCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ControllableProjectLockLease : IProjectLockLease
    {
        private readonly CancellationTokenSource _lost = new();

        public CancellationToken LeaseLostToken => _lost.Token;

        public void Lose() => _lost.Cancel();

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_lost.IsCancellationRequested)
                throw new ProjectLockLeaseLostException("Injected lease loss after git add.");
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _lost.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingShellTool(
        Func<ShellCommand, CommandResult>? execute = null) : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];

        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            return Task.FromResult(execute?.Invoke(command) ?? Succeeded(command));
        }
    }
}

