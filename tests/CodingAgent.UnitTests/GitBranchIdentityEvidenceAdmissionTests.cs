using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitBranchIdentityEvidenceAdmissionTests
{
    private const string Prefix = "refs/heads/";
    private static readonly string Repository = RepositoryTestPaths.FindRepositoryRoot();

    public static IEnumerable<object[]> ExecutionDefects()
    {
        foreach (var mode in new[] { "reference", "branch", "detached" })
        foreach (var defect in new[] { "failed", "cancelled", "timedout", "rejected", "skipped", "unknown-status",
            "exit1", "exit128", "exit-negative", "exit-null", "stderr-warning", "stderr-space", "stderr-newline",
            "stderr-null", "null-result", "null-output" })
            yield return [mode, defect];
    }

    [Theory]
    [MemberData(nameof(ExecutionDefects))]
    public async Task ContradictoryOrIncompleteExecutionCannotSupplyAnIdentity(string mode, string defect)
    {
        using var cancellation = new CancellationTokenSource();
        var shell = new ScriptedShell(Defect(mode, defect));

        var identity = await ReadAsync(shell, mode == "reference", cancellation.Token);

        Assert.Null(identity);
        AssertSingleRead(shell, mode == "reference", cancellation.Token);
    }

    public static IEnumerable<object[]> InvalidRows()
    {
        foreach (var reference in new[] { true, false })
        foreach (var defect in new[] { "empty", "leading-space", "trailing-space", "leading-tab", "trailing-tab",
            "leading-LF", "bare-CR", "extra-LF", "extra-CRLF", "two-rows", "truncation-marker", "NUL", "DEL",
            "nbsp", "unicode-line-separator", "dotdot", "reflog-syntax", "trailing-dot", "trailing-slash",
            "empty-component", "hidden-component", "lock-suffix", "uppercase-lock-suffix", "tilde", "caret",
            "colon", "question", "star", "bracket", "backslash", "too-long" })
            yield return [reference, defect];
    }

    [Theory]
    [MemberData(nameof(InvalidRows))]
    public async Task InvalidFramingOrCanonicalNameIsNotTrimmedIntoAnIdentity(bool reference, string defect)
    {
        var name = reference ? Prefix + "topic" : "topic";
        var stdout = defect switch
        {
            "empty" => reference ? Prefix : "\n",
            "leading-space" => " " + name, "trailing-space" => name + " ",
            "leading-tab" => "\t" + name, "trailing-tab" => name + "\t",
            "leading-LF" => "\n" + name, "bare-CR" => name + "\r",
            "extra-LF" => name + "\n\n", "extra-CRLF" => name + "\r\n\r\n",
            "two-rows" => name + "\n" + name, "truncation-marker" => name + "\n[output truncated]",
            "NUL" => name + "\0", "DEL" => name + "\u007f", "nbsp" => name + "\u00a0",
            "unicode-line-separator" => name + "\u2028", "dotdot" => name + "..next",
            "reflog-syntax" => name + "@{1}", "trailing-dot" => name + ".", "trailing-slash" => name + "/",
            "empty-component" => name + "//next", "hidden-component" => name + "/.hidden",
            "lock-suffix" => name + ".lock", "uppercase-lock-suffix" => name + ".LOCK",
            "tilde" => name + "~1", "caret" => name + "^", "colon" => name + ":next",
            "question" => name + "?", "star" => name + "*", "bracket" => name + "[x]",
            "backslash" => name + "\\next",
            "too-long" => (reference ? Prefix : "") + new string('a', 1025 - Prefix.Length),
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        var shell = new ScriptedShell(Success(stdout));

        Assert.Null(await ReadAsync(shell, reference, CancellationToken.None));

        AssertSingleRead(shell, reference, CancellationToken.None);
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("topic")]
    [InlineData("refs/tags/topic")]
    [InlineData("refs/remotes/origin/topic")]
    [InlineData("Refs/heads/topic")]
    [InlineData("refs/HEADS/topic")]
    [InlineData("\ufeffrefs/heads/topic")]
    [InlineData("")]
    public async Task CurrentReferenceMustBeAnExactLocalBranchReference(string stdout)
    {
        var shell = new ScriptedShell(Success(stdout));

        Assert.Null(await ReadAsync(shell, true, CancellationToken.None));

        AssertSingleRead(shell, true, CancellationToken.None);
    }

    public static IEnumerable<object[]> LegitimateIdentities()
    {
        foreach (var reference in new[] { true, false })
        foreach (var name in new[] { "main", "feature/topic", "Feature/Release", "发布/分支", "cafe\u0301/topic",
            "@", "HEAD", "-topic", "refs/heads/topic", "maximum" })
        foreach (var ending in new[] { "", "\n", "\r\n" })
            yield return [reference, name, ending];
    }

    [Theory]
    [MemberData(nameof(LegitimateIdentities))]
    public async Task CleanIdentityPreservesCaseUnicodeAndCanonicalLengthBoundary(bool reference, string name, string ending)
    {
        if (name == "maximum") name = new string('a', 1024 - Prefix.Length);
        var expected = reference ? Prefix + name : name;
        using var cancellation = new CancellationTokenSource();
        var shell = new ScriptedShell(Success(expected + ending));

        Assert.Equal(expected, await ReadAsync(shell, reference, cancellation.Token));

        AssertSingleRead(shell, reference, cancellation.Token);
    }

    [Fact]
    public async Task OnlyExactlyEmptyCleanBranchOutputRepresentsDetachedHead()
    {
        var shell = new ScriptedShell(Success(""));

        Assert.Equal(string.Empty, await ReadAsync(shell, false, CancellationToken.None));

        AssertSingleRead(shell, false, CancellationToken.None);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData("\n\n")]
    [InlineData("\0")]
    public async Task NoiseCannotBeNormalizedIntoDetachedHead(string stdout)
    {
        var shell = new ScriptedShell(Success(stdout));

        Assert.Null(await ReadAsync(shell, false, CancellationToken.None));

        AssertSingleRead(shell, false, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationBeforeReadDoesNotDispatchACommand(bool reference)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var shell = new ScriptedShell(Success(reference ? Prefix + "topic" : "topic"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(shell, reference, cancellation.Token));

        Assert.Empty(shell.Commands);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task CancellationDuringReadCannotReturnStaleIdentity(bool reference, bool nullResult)
    {
        using var cancellation = new CancellationTokenSource();
        var shell = new ScriptedShell(nullResult ? null! : Success(reference ? Prefix + "topic" : "topic"), cancellation.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(shell, reference, cancellation.Token));

        AssertSingleRead(shell, reference, cancellation.Token);
    }

    private static Task<string?> ReadAsync(ScriptedShell shell, bool reference, CancellationToken cancellationToken)
    {
        var git = new GitTool(shell);
        return reference ? git.GetCurrentReferenceAsync(Repository, cancellationToken)
            : git.GetCurrentBranchAsync(Repository, cancellationToken);
    }

    private static CommandResult Defect(string mode, string defect)
    {
        if (defect == "null-result") return null!;
        var status = defect switch
        {
            "failed" => CommandExecutionStatus.Failed, "cancelled" => CommandExecutionStatus.Cancelled,
            "timedout" => CommandExecutionStatus.TimedOut, "rejected" => CommandExecutionStatus.Rejected,
            "skipped" => CommandExecutionStatus.Skipped, "unknown-status" => (CommandExecutionStatus)999,
            _ => CommandExecutionStatus.Succeeded
        };
        var exit = defect switch { "exit1" => 1, "exit128" => 128, "exit-negative" => -1, "exit-null" => (int?)null, _ => 0 };
        var stderr = defect switch { "stderr-warning" => "warning", "stderr-space" => " ", "stderr-newline" => "\n", "stderr-null" => null!, _ => "" };
        var stdout = defect == "null-output" ? null! : mode switch { "reference" => Prefix + "topic\n", "detached" => "", _ => "topic\n" };
        return new CommandResult { Status = status, ExitCode = exit, FileName = "git", StandardOutput = stdout, StandardError = stderr };
    }

    private static CommandResult Success(string stdout) => new()
    {
        Status = CommandExecutionStatus.Succeeded, ExitCode = 0, FileName = "git", StandardOutput = stdout, StandardError = ""
    };

    private static void AssertSingleRead(ScriptedShell shell, bool reference, CancellationToken token)
    {
        var command = Assert.Single(shell.Commands);
        Assert.Equal("git", command.FileName);
        Assert.Equal(Repository, command.WorkingDirectory);
        Assert.Equal(reference ? new[] { "symbolic-ref", "-q", "HEAD" } : new[] { "branch", "--show-current" }, command.Arguments);
        Assert.True(command.ClearInheritedEnvironment);
        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
        Assert.Equal(token, Assert.Single(shell.Tokens));
    }

    private sealed class ScriptedShell(CommandResult result, Action? beforeReturn = null) : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            Tokens.Add(cancellationToken);
            beforeReturn?.Invoke();
            return Task.FromResult(result);
        }
    }
}
