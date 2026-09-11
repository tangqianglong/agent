using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitReferenceEvidenceAdmissionTests
{
    private const string Reference = "refs/heads/coding-agent/evidence";
    private static readonly string Repository = RepositoryTestPaths.FindRepositoryRoot();
    private static readonly string Identity = new('a', 40);

    public static IEnumerable<object[]> QuietDefects()
    {
        foreach (var stage in new[] { "initial", "reprobe" })
        foreach (var defect in new[] { "missing-warning", "missing-space", "missing-stdout", "missing-null-stderr",
            "missing-null-stdout", "success-warning", "success-space", "success-stdout", "success-null-stderr",
            "success-null-stdout", "success-exit1", "success-exit128", "success-null-exit", "failed-exit0",
            "cancelled-exit1", "timedout-exit1", "rejected-exit1", "skipped-exit1", "unknown-exit1", "null-result" })
            yield return [stage, defect];
    }

    [Theory]
    [MemberData(nameof(QuietDefects))]
    public async Task QuietProbe_UntrustedEvidenceIsNeitherFoundNorMissing(string stage, string defect)
    {
        var shell = stage == "initial"
            ? new ScriptedShell(QuietDefect(defect), Success(Identity))
            : new ScriptedShell(Success(), Result(CommandExecutionStatus.Failed, 128, stderr: "hash read failed"), QuietDefect(defect));

        var result = await new GitTool(shell).InspectReferenceAsync(Repository, Reference, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Failed, result.Status);
        Assert.Null(result.ObjectId);
        Assert.Equal(Reference, result.ReferenceName);
        Assert.Equal(stage == "initial" ? 1 : 3, shell.Commands.Count);
        AssertReadOnlyQueries(shell);
    }

    public static IEnumerable<object[]> IdentityDefects()
    {
        foreach (var defect in new[] { "null-result", "null-output", "empty", "short", "length41", "length63", "length65",
            "nonhex", "zero40", "zero64", "unicode", "leading-space", "trailing-space", "tab", "bare-CR",
            "extra-LF", "extra-CRLF", "leading-LF", "two-rows", "NUL", "BOM", "oversized", "truncation-marker",
            "stderr-warning", "stderr-space", "stderr-null", "exit1", "exit128", "exit-null", "failed",
            "cancelled", "timedout", "rejected", "skipped", "unknown-status" })
            yield return [defect];
    }

    [Theory]
    [MemberData(nameof(IdentityDefects))]
    public async Task HashRead_UntrustedOrMalformedIdentityFailsClosed(string defect)
    {
        var shell = new ScriptedShell(Success(), IdentityDefect(defect), Success());

        var result = await new GitTool(shell).InspectReferenceAsync(Repository, Reference, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Failed, result.Status);
        Assert.Null(result.ObjectId);
        AssertReadOnlyQueries(shell);
    }

    public static IEnumerable<object[]> ValidIdentities()
    {
        foreach (var length in new[] { 40, 64 })
        foreach (var upper in new[] { false, true })
        foreach (var terminator in new[] { "none", "LF", "CRLF" })
            yield return [length, upper, terminator];
    }

    [Theory]
    [MemberData(nameof(ValidIdentities))]
    public async Task HashRead_OneCanonicalIdentityRemainsFound(int length, bool upper, string terminator)
    {
        var identity = new string(upper ? 'A' : 'a', length);
        var suffix = terminator switch { "LF" => "\n", "CRLF" => "\r\n", _ => string.Empty };
        var shell = new ScriptedShell(Success(), Success(identity + suffix));

        var result = await new GitTool(shell).InspectReferenceAsync(Repository, Reference, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Found, result.Status);
        Assert.Equal(identity.ToLowerInvariant(), result.ObjectId);
        Assert.Equal(Reference, result.ReferenceName);
        Assert.Equal(2, shell.Commands.Count);
        AssertReadOnlyQueries(shell);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuietProbe_OnlyCleanExitOneProvesAbsence(bool afterFailedHashRead)
    {
        var missing = Result(CommandExecutionStatus.Failed, 1);
        var shell = afterFailedHashRead
            ? new ScriptedShell(Success(), Result(CommandExecutionStatus.Failed, 128, stderr: "hash read failed"), missing)
            : new ScriptedShell(missing);

        var result = await new GitTool(shell).InspectReferenceAsync(Repository, Reference, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Missing, result.Status);
        Assert.Null(result.ObjectId);
        Assert.Equal(afterFailedHashRead ? 3 : 1, shell.Commands.Count);
        AssertReadOnlyQueries(shell);
    }

    [Theory]
    [InlineData(CommandExecutionStatus.Cancelled)]
    [InlineData(CommandExecutionStatus.TimedOut)]
    [InlineData(CommandExecutionStatus.Rejected)]
    [InlineData(CommandExecutionStatus.Skipped)]
    public async Task HashRead_NonFailureTerminationDoesNotStartAbsenceRecovery(CommandExecutionStatus status)
    {
        var shell = new ScriptedShell(Success(), Result(status, 1), Result(CommandExecutionStatus.Failed, 1));

        var result = await new GitTool(shell).InspectReferenceAsync(Repository, Reference, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Failed, result.Status);
        Assert.Null(result.ObjectId);
        Assert.Equal(2, shell.Commands.Count);
    }

    [Theory]
    [InlineData("initial-missing-noise")]
    [InlineData("initial-found-noise")]
    [InlineData("hash-noise")]
    [InlineData("hash-whitespace")]
    [InlineData("reprobe-noise")]
    public async Task CompareDelete_UntrustedPreflightNeverDispatchesMutationOrReportsCompletion(string defect)
    {
        var shell = defect switch
        {
            "initial-missing-noise" => new ScriptedShell(QuietDefect("missing-warning")),
            "initial-found-noise" => new ScriptedShell(QuietDefect("success-warning"), Success(Identity), Success(), Result(CommandExecutionStatus.Failed, 1)),
            "hash-noise" => new ScriptedShell(Success(), IdentityDefect("stderr-warning"), Success(), Result(CommandExecutionStatus.Failed, 1)),
            "hash-whitespace" => new ScriptedShell(Success(), IdentityDefect("leading-space"), Success(), Result(CommandExecutionStatus.Failed, 1)),
            _ => new ScriptedShell(Success(), Result(CommandExecutionStatus.Failed, 128), QuietDefect("missing-warning"))
        };

        var result = await new GitTool(shell).DeleteReferenceIfMatchesAsync(Repository, Reference, Identity, CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.Indeterminate, result.Status);
        Assert.DoesNotContain(shell.Commands, command => command.Arguments[0] == "update-ref");
    }

    [Theory]
    [InlineData("missing-warning")]
    [InlineData("missing-space")]
    [InlineData("missing-stdout")]
    [InlineData("cancelled-exit1")]
    [InlineData("timedout-exit1")]
    public async Task CompareDelete_UntrustedPostflightDoesNotReportUpdated(string defect)
    {
        // Every command is intercepted; this fixture never starts Git or deletes a reference.
        var shell = new ScriptedShell(Success(), Success(Identity), Success(), QuietDefect(defect));

        var result = await new GitTool(shell).DeleteReferenceIfMatchesAsync(Repository, Reference, Identity, CancellationToken.None);

        Assert.Equal(GitReferenceUpdateStatus.Indeterminate, result.Status);
        Assert.Single(shell.Commands, command => command.Arguments[0] == "update-ref");
        Assert.Equal(4, shell.Commands.Count);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("refs/heads/../escape")]
    public async Task InvalidReferenceStillFailsBeforeDispatch(string reference)
    {
        var shell = new ScriptedShell();
        var result = await new GitTool(shell).InspectReferenceAsync(Repository, reference, CancellationToken.None);
        Assert.Equal(GitInspectionStatus.Failed, result.Status);
        Assert.Empty(shell.Commands);
    }

    private static CommandResult QuietDefect(string defect) => defect switch
    {
        "missing-warning" => Result(CommandExecutionStatus.Failed, 1, stderr: "repository read failed"),
        "missing-space" => Result(CommandExecutionStatus.Failed, 1, stderr: " "),
        "missing-stdout" => Result(CommandExecutionStatus.Failed, 1, stdout: "unexpected"),
        "missing-null-stderr" => Result(CommandExecutionStatus.Failed, 1, stderr: null!),
        "missing-null-stdout" => Result(CommandExecutionStatus.Failed, 1, stdout: null!),
        "success-warning" => Result(CommandExecutionStatus.Succeeded, 0, stderr: "warning"),
        "success-space" => Result(CommandExecutionStatus.Succeeded, 0, stderr: " "),
        "success-stdout" => Success("unexpected"),
        "success-null-stderr" => Result(CommandExecutionStatus.Succeeded, 0, stderr: null!),
        "success-null-stdout" => Success(null!),
        "success-exit1" => Result(CommandExecutionStatus.Succeeded, 1),
        "success-exit128" => Result(CommandExecutionStatus.Succeeded, 128),
        "success-null-exit" => Result(CommandExecutionStatus.Succeeded, null),
        "failed-exit0" => Result(CommandExecutionStatus.Failed, 0),
        "cancelled-exit1" => Result(CommandExecutionStatus.Cancelled, 1),
        "timedout-exit1" => Result(CommandExecutionStatus.TimedOut, 1),
        "rejected-exit1" => Result(CommandExecutionStatus.Rejected, 1),
        "skipped-exit1" => Result(CommandExecutionStatus.Skipped, 1),
        "unknown-exit1" => Result((CommandExecutionStatus)999, 1),
        "null-result" => null!,
        _ => throw new ArgumentOutOfRangeException(nameof(defect))
    };

    private static CommandResult IdentityDefect(string defect)
    {
        if (defect == "null-result") return null!;
        var status = defect switch
        {
            "failed" => CommandExecutionStatus.Failed, "cancelled" => CommandExecutionStatus.Cancelled,
            "timedout" => CommandExecutionStatus.TimedOut, "rejected" => CommandExecutionStatus.Rejected,
            "skipped" => CommandExecutionStatus.Skipped, "unknown-status" => (CommandExecutionStatus)999,
            _ => CommandExecutionStatus.Succeeded
        };
        var exit = defect switch { "exit1" => 1, "exit128" => 128, "exit-null" => (int?)null, _ => 0 };
        var stderr = defect switch { "stderr-warning" => "warning", "stderr-space" => " ", "stderr-null" => null!, _ => string.Empty };
        var stdout = defect switch
        {
            "null-output" => null!, "empty" => string.Empty, "short" => new string('a', 7),
            "length41" => new string('a', 41), "length63" => new string('a', 63), "length65" => new string('a', 65),
            "nonhex" => new string('g', 40), "zero40" => new string('0', 40), "zero64" => new string('0', 64),
            "unicode" => new string('\uff41', 40), "leading-space" => " " + Identity, "trailing-space" => Identity + " ",
            "tab" => Identity + "\t", "bare-CR" => Identity + "\r", "extra-LF" => Identity + "\n\n",
            "extra-CRLF" => Identity + "\r\n\r\n", "leading-LF" => "\n" + Identity, "two-rows" => Identity + "\n" + Identity,
            "NUL" => Identity + "\0", "BOM" => "\ufeff" + Identity, "oversized" => new string('a', 8192),
            "truncation-marker" => Identity + "\n[output truncated]", _ => Identity
        };
        return Result(status, exit, stdout, stderr);
    }

    private static CommandResult Success(string stdout = "") => Result(CommandExecutionStatus.Succeeded, 0, stdout);
    private static CommandResult Result(CommandExecutionStatus status, int? exit, string stdout = "", string stderr = "") => new()
    {
        Status = status, ExitCode = exit, FileName = "git", StandardOutput = stdout, StandardError = stderr
    };

    private static void AssertReadOnlyQueries(ScriptedShell shell)
    {
        Assert.All(shell.Commands, command =>
        {
            Assert.Equal("git", command.FileName);
            Assert.Equal(Repository, command.WorkingDirectory);
            Assert.Equal("show-ref", command.Arguments[0]);
            Assert.Equal("--verify", command.Arguments[1]);
            Assert.Contains(command.Arguments[2], new[] { "--quiet", "--hash" });
            Assert.Equal(Reference, command.Arguments[3]);
            Assert.Equal(4, command.Arguments.Count);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
        });
    }

    private sealed class ScriptedShell(params CommandResult[] results) : IShellTool
    {
        private readonly Queue<CommandResult> _results = new(results);
        public List<ShellCommand> Commands { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            Assert.NotEmpty(_results);
            return Task.FromResult(_results.Dequeue());
        }
    }
}
