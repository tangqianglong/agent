using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitSafetyNegativeEvidenceAdmissionTests : IDisposable
{
    private const string MarkerName = ".coding-agent-workspace.json";
    private const string AttributePattern = "(^|[[:space:]])[-!]?(filter|merge)(=|[[:space:]]|$)";
    private readonly string _root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "git-safety-negative-" + Guid.NewGuid().ToString("N")));
    private readonly List<string> _directories = [];

    public GitSafetyNegativeEvidenceAdmissionTests()
    {
        Assert.Equal(Path.GetFileName(_root), Path.GetRelativePath(Path.GetFullPath(Path.GetTempPath()), _root));
        Assert.False(Directory.Exists(_root));
        Assert.False(File.Exists(_root));
        CreateOwnedDirectory(_root);
        CreateOwnedDirectory(Path.Combine(_root, "metadata"));
    }

    [Theory]
    [InlineData("null-result")]
    [InlineData("null-stdout")]
    [InlineData("exit-null")]
    [InlineData("exit-negative")]
    [InlineData("exit-one")]
    [InlineData("exit128")]
    [InlineData("stderr-null")]
    [InlineData("stderr-space")]
    [InlineData("stderr-newline")]
    [InlineData("stderr-warning")]
    public async Task UntrustedEmptyMarkerListingCannotAuthorizeRepository(string defect)
    {
        var shell = Shell(Marker(defect), Grep("no-match"));

        var result = await new GitTool(shell).ValidateRepositorySafetyAsync(_root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.False(result.IsSuccess);
        AssertQueries(shell, 2, CancellationToken.None);
    }

    public static IEnumerable<object[]> MarkerFailures()
    {
        foreach (var status in new[] { CommandExecutionStatus.Failed, CommandExecutionStatus.Cancelled,
            CommandExecutionStatus.TimedOut, CommandExecutionStatus.Rejected, CommandExecutionStatus.Skipped,
            (CommandExecutionStatus)(-1), (CommandExecutionStatus)99 })
        foreach (int? exit in new int?[] { null, -1, 128 }) yield return [(int)status, exit!];
    }

    [Theory]
    [MemberData(nameof(MarkerFailures))]
    public async Task OriginalMarkerFailureIsPreservedWithoutContinuing(int status, int? exit)
    {
        var failure = new CommandResult
        {
            Status = (CommandExecutionStatus)status, ExitCode = exit, StandardOutput = "partial\0",
            StandardError = "original marker discovery failure", FileName = "git", Arguments = "original ls-tree",
            Duration = TimeSpan.FromMilliseconds(42)
        };
        var shell = Shell(failure, Grep("no-match"));

        var result = await new GitTool(shell).ValidateRepositorySafetyAsync(_root, CancellationToken.None);

        Assert.Same(failure, result);
        Assert.False(result.IsSuccess);
        AssertQueries(shell, 2, CancellationToken.None);
    }

    [Theory]
    [InlineData(MarkerName + "\0")]
    [InlineData(MarkerName)]
    [InlineData("\0")]
    [InlineData("\n")]
    [InlineData(" ")]
    [InlineData("other\0")]
    [InlineData(MarkerName + "\0other\0")]
    [InlineData("\uFEFF")]
    public async Task NonemptyMarkerListingNeverMeansAbsence(string stdout)
    {
        var shell = Shell(Success(stdout), Grep("no-match"));

        var result = await new GitTool(shell).ValidateRepositorySafetyAsync(_root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        AssertQueries(shell, 2, CancellationToken.None);
    }

    [Theory]
    [InlineData("no-match", (int)CommandExecutionStatus.Succeeded)]
    [InlineData("match", (int)CommandExecutionStatus.Rejected)]
    [InlineData("diagnostic-no-match", (int)CommandExecutionStatus.Failed)]
    [InlineData("success-exit-one", (int)CommandExecutionStatus.Rejected)]
    [InlineData("null-stdout-no-match", (int)CommandExecutionStatus.Failed)]
    [InlineData("null-stderr-no-match", (int)CommandExecutionStatus.Failed)]
    [InlineData("failure-exit-two", (int)CommandExecutionStatus.Failed)]
    [InlineData("null-result", (int)CommandExecutionStatus.Rejected)]
    public async Task CleanMarkerAbsenceStillRequiresUsableFinalAttributeEvidence(string variant, int expectedStatus)
    {
        var shell = Shell(Success(""), Grep(variant));

        var result = await new GitTool(shell).ValidateRepositorySafetyAsync(_root, CancellationToken.None);

        Assert.Equal((CommandExecutionStatus)expectedStatus, result.Status);
        Assert.Equal(variant == "no-match", result.IsSuccess);
        AssertQueries(shell, 4, CancellationToken.None);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("present")]
    [InlineData("failed")]
    [InlineData("null-result")]
    [InlineData("exit-one")]
    [InlineData("null-stdout")]
    public async Task CancellationAfterMarkerObservationWinsBeforeResultInterpretation(string variant)
    {
        using var cancellation = new CancellationTokenSource();
        var shell = Shell(Marker(variant), Grep("no-match"), afterMarker: cancellation.Cancel);

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GitTool(shell).ValidateRepositorySafetyAsync(_root, cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        AssertQueries(shell, 2, cancellation.Token);
    }

    [Theory]
    [InlineData("no-match")]
    [InlineData("match")]
    [InlineData("diagnostic-no-match")]
    [InlineData("success-exit-one")]
    [InlineData("null-result")]
    [InlineData("cancelled")]
    [InlineData("timedout")]
    public async Task CancellationAfterFinalObservationCannotReturnSafetyAdmission(string variant)
    {
        using var cancellation = new CancellationTokenSource();
        var shell = Shell(Success(""), Grep(variant), afterGrep: cancellation.Cancel);

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GitTool(shell).ValidateRepositorySafetyAsync(_root, cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        AssertQueries(shell, 4, cancellation.Token);
    }

    private ScriptedShell Shell(CommandResult marker, CommandResult grep, Action? afterMarker = null, Action? afterGrep = null) =>
        new((command, _) =>
        {
            if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--show-toplevel" })) return Success(_root + "\n");
            if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--git-common-dir" })) return Success("metadata\n");
            if (command.Arguments.SequenceEqual(new[] { "ls-tree", "-z", "--name-only", "HEAD", "--", ":(top,literal)" + MarkerName }))
            {
                afterMarker?.Invoke();
                return marker;
            }
            Assert.Equal(new[] { "grep", "-a", "-n", "-E", AttributePattern, "HEAD", "--", ":(icase).gitattributes",
                ":(glob,icase)**/.gitattributes" }, command.Arguments);
            afterGrep?.Invoke();
            return grep;
        });

    private static CommandResult Marker(string variant)
    {
        if (variant == "null-result") return null!;
        return new CommandResult
        {
            Status = variant == "failed" ? CommandExecutionStatus.Failed : CommandExecutionStatus.Succeeded,
            ExitCode = variant switch { "exit-null" => null, "exit-negative" => -1, "exit-one" => 1, "exit128" => 128, _ => 0 },
            StandardOutput = variant switch { "null-stdout" => null!, "present" => MarkerName + "\0", _ => "" },
            StandardError = variant switch { "stderr-null" => null!, "stderr-space" => " ", "stderr-newline" => "\n",
                "stderr-warning" => "warning: incomplete tree listing", _ => "" }
        };
    }

    private static CommandResult Grep(string variant)
    {
        if (variant == "null-result") return null!;
        return new CommandResult
        {
            Status = variant switch { "match" or "success-exit-one" => CommandExecutionStatus.Succeeded,
                "cancelled" => CommandExecutionStatus.Cancelled, "timedout" => CommandExecutionStatus.TimedOut,
                _ => CommandExecutionStatus.Failed },
            ExitCode = variant switch { "match" => 0, "failure-exit-two" => 2, _ => 1 },
            StandardOutput = variant switch { "match" => "HEAD:.gitattributes:1:*.cs filter=unsafe\n",
                "null-stdout-no-match" => null!, _ => "" },
            StandardError = variant switch { "diagnostic-no-match" => "error: unreadable attribute blob\n",
                "null-stderr-no-match" => null!, _ => "" }
        };
    }

    private static CommandResult Success(string stdout) => new()
    {
        Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = stdout, StandardError = ""
    };

    private void AssertQueries(ScriptedShell shell, int expected, CancellationToken token)
    {
        Assert.Equal(expected, shell.Commands.Count);
        Assert.Equal(expected, shell.Tokens.Count);
        Assert.Equal(new[] { "rev-parse", "--show-toplevel" }, shell.Commands[0].Arguments);
        Assert.Equal("ls-tree", shell.Commands[1].Arguments[0]);
        if (expected == 4)
        {
            Assert.Equal(new[] { "rev-parse", "--git-common-dir" }, shell.Commands[2].Arguments);
            Assert.Equal("grep", shell.Commands[3].Arguments[0]);
        }
        Assert.All(shell.Commands, command =>
        {
            Assert.Equal("git", command.FileName);
            Assert.Equal(_root, command.WorkingDirectory);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
        });
        Assert.All(shell.Tokens, observed => Assert.Equal(token, observed));
    }

    private void AssertOwned(string path)
    {
        var full = Path.GetFullPath(path);
        Assert.True(full == _root || full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private void CreateOwnedDirectory(string path)
    {
        AssertOwned(path);
        Directory.CreateDirectory(path);
        _directories.Add(path);
    }

    public void Dispose()
    {
        foreach (var directory in _directories.AsEnumerable().Reverse())
        {
            AssertOwned(directory);
            Directory.Delete(directory, recursive: false); // Only exact newly-owned empty non-Git fixture directories.
        }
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
