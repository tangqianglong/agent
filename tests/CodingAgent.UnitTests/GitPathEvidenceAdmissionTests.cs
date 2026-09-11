using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitPathEvidenceAdmissionTests : IDisposable
{
    private static readonly string[] Stages = ["root", "safety-root", "common", "custody"];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "git-path-evidence-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _directories = [];
    private readonly List<string> _files = [];
    private readonly string _metadata;

    public GitPathEvidenceAdmissionTests()
    {
        Assert.False(Directory.Exists(_root));
        CreateOwnedDirectory(_root);
        _metadata = Path.Combine(_root, "metadata");
        CreateOwnedDirectory(_metadata);
    }

    public static IEnumerable<object[]> ExecutionDefects()
    {
        foreach (var stage in Stages)
        foreach (var defect in new[] { "failed", "cancelled", "timedout", "rejected", "skipped", "unknown-status",
            "exit1", "exit128", "exit-negative", "exit-null", "stderr-warning", "stderr-space", "stderr-newline",
            "stderr-null", "null-result", "null-output" })
            yield return [stage, defect];
    }

    [Theory]
    [MemberData(nameof(ExecutionDefects))]
    public async Task IncoherentPathEvidenceCannotAdvanceTheOperation(string stage, string defect)
    {
        using var cancellation = new CancellationTokenSource();
        var shell = Shell(stage, Defect(stage, defect));
        var lease = new StopBeforeCustodyLease();

        await AssertRejectedAsync(stage, shell, lease, cancellation.Token);

        AssertQueries(shell, stage == "common" ? 3 : 1, cancellation.Token);
        Assert.Equal(stage == "custody" ? 1 : 0, lease.Checks);
    }

    public static IEnumerable<object[]> InvalidPaths()
    {
        foreach (var stage in Stages)
        foreach (var defect in new[] { "empty", "LF-only", "CRLF-only", "blank", "NUL", "partially-rooted" })
            yield return [stage, defect];
        foreach (var stage in Stages.Where(s => s != "common"))
        foreach (var defect in new[] { "relative", "dot", "leading-space", "quoted" })
            yield return [stage, defect];
    }

    [Theory]
    [MemberData(nameof(InvalidPaths))]
    public async Task InvalidOrUnexpectedlyRelativePathsFailClosed(string stage, string defect)
    {
        var path = stage == "custody" ? _metadata : _root;
        var stdout = defect switch
        {
            "empty" => "", "LF-only" => "\n", "CRLF-only" => "\r\n", "blank" => " \t\n",
            "NUL" => path + "\0\n", "relative" => "relative\n", "dot" => ".\n",
            "leading-space" => " " + path + "\n", "quoted" => "\"" + path + "\"\n",
            // POSIX has no drive-relative form; NUL remains invalid there.
            "partially-rooted" => OperatingSystem.IsWindows() ? "C:relative\n" : path + "\0\n",
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        var shell = Shell(stage, Success(stdout));
        var lease = new StopBeforeCustodyLease();

        await AssertRejectedAsync(stage, shell, lease, CancellationToken.None);

        AssertQueries(shell, stage == "common" ? 3 : 1, CancellationToken.None);
        Assert.Equal(stage == "custody" ? 1 : 0, lease.Checks);
    }

    public static IEnumerable<object[]> CleanPaths()
    {
        foreach (var shape in new[] { "plain", "unicode", "leading-component-space", "trailing-space", "parent-segment" })
        foreach (var ending in new[] { "", "LF", "native" })
            yield return [shape, ending];
    }

    [Theory]
    [MemberData(nameof(CleanPaths))]
    public async Task PublicRootReaderPreservesPathDataBeforeCanonicalization(string shape, string ending)
    {
        var path = shape switch
        {
            "plain" => _root, "unicode" => Path.Combine(_root, "发布"),
            "leading-component-space" => Path.Combine(_root, " leading"), "trailing-space" => _root + " ",
            "parent-segment" => Path.Combine(_root, "child", "..", "other"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        var suffix = ending switch { "LF" => "\n", "native" => Environment.NewLine, _ => "" };
        var shell = Shell("root", Success(path + suffix));

        Assert.Equal(Path.GetFullPath(path), await new GitTool(shell).GetRepositoryRootAsync(_root, CancellationToken.None));

        AssertQueries(shell, 1, CancellationToken.None);
    }

    [Theory]
    [InlineData("LF")]
    [InlineData("CR")]
    [InlineData("embedded-LF")]
    public async Task PlatformPathCharactersAreNotConfusedWithBranchLineFraming(string shape)
    {
        var path = shape switch { "LF" => _root + "\n", "CR" => _root + "\r", _ => Path.Combine(_root, "line\nname") };
        var shell = Shell("root", Success(path + "\n"));
        var result = await new GitTool(shell).GetRepositoryRootAsync(_root, CancellationToken.None);

        if (OperatingSystem.IsWindows())
        {
            // CRLF is a Windows record delimiter; other CR/LF characters are invalid path data.
            if (shape == "CR") Assert.Equal(_root, result);
            else Assert.Null(result);
        }
        else Assert.Equal(Path.GetFullPath(path), result);
        AssertQueries(shell, 1, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanCommonDirectoryIsResolvedAgainstObservedRoot(bool absolute)
    {
        var shell = Shell("common", Success((absolute ? _metadata : "metadata") + "\n"));

        var result = await new GitTool(shell).ValidateRepositorySafetyAsync(_root, CancellationToken.None);

        Assert.True(result.IsSuccess, result.StandardError);
        AssertQueries(shell, 4, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeadingWhitespaceCommonDirectoryCannotHideUnsafeInfoAttributes(bool absolute)
    {
        var common = Path.Combine(_root, " metadata");
        CreateOwnedDirectory(common);
        var info = Path.Combine(common, "info");
        CreateOwnedDirectory(info);
        var attributes = Path.Combine(info, "attributes");
        using (var stream = new FileStream(attributes, FileMode.CreateNew, FileAccess.Write))
        using (var writer = new StreamWriter(stream)) writer.Write("*.cs filter=unsafe\n");
        _files.Add(attributes);
        var shell = Shell("common", Success((absolute ? common : " metadata") + "\n"));

        var result = await new GitTool(shell).ValidateRepositorySafetyAsync(_root, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.DoesNotContain(shell.Commands, c => c.Arguments[0] == "grep");
        AssertQueries(shell, 3, CancellationToken.None);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task CleanCustodyPathReachesAuthorityGateButNeverStartsCustodyBackend(string ending)
    {
        var shell = Shell("custody", Success(_metadata + ending));
        var lease = new StopBeforeCustodyLease();

        if (!OperatingSystem.IsWindows() && ending == "\r\n")
            await Assert.ThrowsAsync<GitWorktreeCustodyUnavailableException>(() => AcquireAsync(shell, lease, CancellationToken.None));
        else
            await Assert.ThrowsAsync<AuthorityProbeReachedException>(() => AcquireAsync(shell, lease, CancellationToken.None));

        Assert.Equal(!OperatingSystem.IsWindows() && ending == "\r\n" ? 1 : 2, lease.Checks);
        AssertQueries(shell, 1, CancellationToken.None);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("safety-root")]
    [InlineData("common")]
    [InlineData("custody")]
    public async Task CancellationBeforeObservationDispatchesNothing(string stage)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var shell = Shell(stage, Success(stage == "custody" ? _metadata : _root));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeAsync(stage, shell, new StopBeforeCustodyLease(), cancellation.Token));

        Assert.Empty(shell.Commands);
    }

    public static IEnumerable<object[]> CancellationDuringPaths()
    {
        foreach (var stage in Stages)
        foreach (var nullResult in new[] { false, true }) yield return [stage, nullResult];
    }

    [Theory]
    [MemberData(nameof(CancellationDuringPaths))]
    public async Task CancellationDuringObservationWinsOverReturnedPath(string stage, bool nullResult)
    {
        using var cancellation = new CancellationTokenSource();
        var shell = Shell(stage, nullResult ? null! : Success(stage == "custody" ? _metadata : _root), cancellation.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeAsync(stage, shell, new StopBeforeCustodyLease(), cancellation.Token));

        AssertQueries(shell, stage == "common" ? 3 : 1, cancellation.Token);
    }

    private async Task AssertRejectedAsync(string stage, ScriptedShell shell, StopBeforeCustodyLease lease, CancellationToken token)
    {
        var git = new GitTool(shell);
        if (stage == "root") Assert.Null(await git.GetRepositoryRootAsync(_root, token));
        else if (stage == "custody")
            await Assert.ThrowsAsync<GitWorktreeCustodyUnavailableException>(() => AcquireAsync(shell, lease, token));
        else
        {
            var result = await git.ValidateRepositorySafetyAsync(_root, token);
            Assert.NotNull(result);
            Assert.False(result.IsSuccess);
        }
    }

    private async Task InvokeAsync(string stage, ScriptedShell shell, StopBeforeCustodyLease lease, CancellationToken token)
    {
        var git = new GitTool(shell);
        if (stage == "root") await git.GetRepositoryRootAsync(_root, token);
        else if (stage == "custody") await AcquireAsync(shell, lease, token);
        else await git.ValidateRepositorySafetyAsync(_root, token);
    }

    private Task<IGitWorktreeCustodyLease> AcquireAsync(ScriptedShell shell, StopBeforeCustodyLease lease, CancellationToken token) =>
        new GitTool(shell).AcquireWorktreeCustodyAsync(_root, "refs/heads/topic", lease, TimeSpan.FromSeconds(1), token);

    private ScriptedShell Shell(string stage, CommandResult result, Action? beforeReturn = null) => new((command, _) =>
    {
        var target = stage switch { "common" => "--git-common-dir", "custody" => "--absolute-git-dir", _ => "--show-toplevel" };
        if (command.Arguments[0] == "rev-parse" && command.Arguments[1] == target)
        {
            beforeReturn?.Invoke();
            return result;
        }
        if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--show-toplevel" })) return Success(_root + "\n");
        if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--git-common-dir" })) return Success("metadata\n");
        if (command.Arguments[0] == "ls-tree") return Success("");
        Assert.Equal("grep", command.Arguments[0]);
        return new CommandResult { Status = CommandExecutionStatus.Failed, ExitCode = 1, StandardOutput = "", StandardError = "" };
    });

    private CommandResult Defect(string stage, string defect)
    {
        if (defect == "null-result") return null!;
        var status = defect switch
        {
            "failed" => CommandExecutionStatus.Failed, "cancelled" => CommandExecutionStatus.Cancelled,
            "timedout" => CommandExecutionStatus.TimedOut, "rejected" => CommandExecutionStatus.Rejected,
            "skipped" => CommandExecutionStatus.Skipped, "unknown-status" => (CommandExecutionStatus)999,
            _ => CommandExecutionStatus.Succeeded
        };
        return new CommandResult
        {
            Status = status,
            ExitCode = defect switch { "exit1" => 1, "exit128" => 128, "exit-negative" => -1, "exit-null" => null, _ => 0 },
            StandardOutput = defect == "null-output" ? null! : (stage == "custody" ? _metadata : stage == "common" ? "metadata" : _root) + "\n",
            StandardError = defect switch { "stderr-warning" => "warning", "stderr-space" => " ", "stderr-newline" => "\n", "stderr-null" => null!, _ => "" }
        };
    }

    private static CommandResult Success(string stdout) => new()
    {
        Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = stdout, StandardError = ""
    };

    private void AssertQueries(ScriptedShell shell, int count, CancellationToken token)
    {
        Assert.Equal(count, shell.Commands.Count);
        Assert.Equal(count, shell.Tokens.Count);
        Assert.All(shell.Commands, command =>
        {
            Assert.Equal("git", command.FileName);
            Assert.Equal(_root, command.WorkingDirectory);
            Assert.Contains(command.Arguments[0], new[] { "rev-parse", "ls-tree", "grep" });
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
        });
        Assert.All(shell.Tokens, observed => Assert.Equal(token, observed));
    }

    private void AssertOwned(string path)
    {
        var full = Path.GetFullPath(path);
        Assert.True(full == Path.GetFullPath(_root) || full.StartsWith(Path.GetFullPath(_root) + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private void CreateOwnedDirectory(string path)
    {
        AssertOwned(path);
        Directory.CreateDirectory(path);
        _directories.Add(path);
    }

    public void Dispose()
    {
        foreach (var file in _files) { AssertOwned(file); File.Delete(file); }
        foreach (var directory in _directories.AsEnumerable().Reverse())
        {
            AssertOwned(directory);
            Directory.Delete(directory, recursive: false); // Exact newly-owned empty fixture only; never recurse or delete Git metadata.
        }
    }

    private sealed class AuthorityProbeReachedException : Exception { }
    private sealed class StopBeforeCustodyLease : IProjectLockLease
    {
        public int Checks { get; private set; }
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++Checks == 2) throw new AuthorityProbeReachedException();
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ScriptedShell(Func<ShellCommand, CancellationToken, CommandResult> response) : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            Tokens.Add(cancellationToken);
            return Task.FromResult(response(command, cancellationToken));
        }
    }
}
