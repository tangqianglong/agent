using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitWorktreeEvidenceAdmissionTests
{
    private static readonly string Repository = RepositoryTestPaths.FindRepositoryRoot();
    private static readonly string Target = Path.Combine(Repository, "worktree-evidence-target");
    private static readonly string Other = Path.Combine(Repository, "worktree-evidence-other");
    private static readonly string Head = new('a', 40);

    public static IEnumerable<object[]> CommandDefects()
    {
        string[] defects = ["null-result", "failed", "cancelled", "timedout", "rejected", "skipped",
            "unknown-status", "exit-null", "exit1", "exit128", "stderr-warning", "stderr-space",
            "stderr-newline", "stderr-null", "stdout-null"];
        foreach (var defect in defects)
            foreach (var includeMatch in new[] { false, true })
                yield return [defect, includeMatch];
    }

    [Theory]
    [MemberData(nameof(CommandDefects))]
    public async Task ContradictoryCommandCannotAuthorizeFoundOrMissing(string defect, bool includeMatch)
    {
        var shell = new ScriptedShell(CommandDefect(defect, Record(includeMatch ? Target : Other)));
        var inspection = await new GitTool(shell).InspectWorktreeRegistrationAsync(Repository, Target, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Failed, inspection.Status);
        Assert.Null(inspection.Registration);
        Assert.False(string.IsNullOrWhiteSpace(inspection.StandardError));
        AssertReadOnlyQuery(shell);
    }

    [Theory]
    [MemberData(nameof(CommandDefects))]
    public async Task ConvenienceGetterCannotExposeUntrustedRegistration(string defect, bool includeMatch)
    {
        var shell = new ScriptedShell(CommandDefect(defect, Record(includeMatch ? Target : Other)));
        var registration = await new GitTool(shell).GetWorktreeRegistrationAsync(Repository, Target, CancellationToken.None);

        Assert.Null(registration);
        AssertReadOnlyQuery(shell);
    }

    public static IEnumerable<object[]> MalformedListings()
    {
        string[] defects = ["empty", "one-nul", "two-nuls", "missing-final-record-delimiter",
            "missing-final-field-delimiter", "leading-empty-record", "extra-empty-record", "implicit-record-boundary",
            "newline-framing", "trailing-diagnostic", "truncated-final-record", "bom", "relative-path",
            "root-relative-path", "empty-path", "duplicate-other", "duplicate-canonical-other", "bare-with-head",
            "bare-with-detached", "bare-with-branch", "duplicate-bare", "duplicate-head", "duplicate-branch",
            "duplicate-detached", "duplicate-lock", "duplicate-prunable", "missing-head", "missing-disposition",
            "detached-with-branch", "invalid-head", "short-head", "head-with-space", "unsafe-reference",
            "unknown-field", "field-before-worktree", "empty-field-inside-record"];
        foreach (var defect in defects)
            foreach (var matchingPrefix in new[] { false, true })
                yield return [defect, matchingPrefix];
    }

    [Theory]
    [MemberData(nameof(MalformedListings))]
    public async Task MalformedUnrelatedRecordInvalidatesWholeListing(string defect, bool matchingPrefix)
    {
        // An empty suffix after a complete matching record is not malformed: use empty evidence instead.
        var porcelain = defect == "empty" ? string.Empty : (matchingPrefix ? Record(Target) : string.Empty) + Malformed(defect);
        var shell = new ScriptedShell(Success(porcelain));
        var inspection = await new GitTool(shell).InspectWorktreeRegistrationAsync(Repository, Target, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Failed, inspection.Status);
        Assert.Null(inspection.Registration);
        Assert.Contains("malformed", inspection.StandardError, StringComparison.OrdinalIgnoreCase);
        AssertReadOnlyQuery(shell);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateTargetCannotAuthorizeRegistration(bool canonicalAlias)
    {
        var alias = canonicalAlias ? Target + Path.DirectorySeparatorChar + "." : Target;
        var shell = new ScriptedShell(Success(Record(Target) + Record(alias)));
        var inspection = await new GitTool(shell).InspectWorktreeRegistrationAsync(Repository, Target, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Failed, inspection.Status);
        Assert.Null(inspection.Registration);
        AssertReadOnlyQuery(shell);
    }

    [Theory]
    [InlineData(40, false)]
    [InlineData(40, true)]
    [InlineData(64, false)]
    [InlineData(64, true)]
    public async Task FullyFramedObjectIdsIncludingUnbornZeroHeadRemainValid(int length, bool unborn)
    {
        var objectId = new string(unborn ? '0' : 'A', length);
        var shell = new ScriptedShell(Success(Fields($"worktree {Target}", $"HEAD {objectId}", "branch refs/heads/main")));
        var inspection = await new GitTool(shell).InspectWorktreeRegistrationAsync(Repository, Target, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Found, inspection.Status);
        var registration = Assert.IsType<GitWorktreeRegistration>(inspection.Registration);
        Assert.Equal(objectId.ToLowerInvariant(), registration.HeadObjectId);
        Assert.Equal("refs/heads/main", registration.BranchReference);
        Assert.False(registration.IsBare);
        Assert.False(registration.IsDetached);
        AssertReadOnlyQuery(shell);
    }

    [Theory]
    [InlineData("branch", false)]
    [InlineData("branch", true)]
    [InlineData("detached", false)]
    [InlineData("detached", true)]
    [InlineData("bare", false)]
    [InlineData("bare", true)]
    public async Task LegitimateDispositionsAndReasonsRemainValid(string disposition, bool reasons)
    {
        var fields = new List<string> { $"worktree {Target}" };
        if (disposition != "bare") fields.Add($"HEAD {Head}");
        fields.Add(disposition == "branch" ? "branch refs/heads/main" : disposition);
        fields.Add(reasons ? "locked operator reason\nwith Unicode 测试" : "locked");
        fields.Add(reasons ? "prunable repair reason\nwith spaces" : "prunable");
        var shell = new ScriptedShell(Success(Record(Other) + Fields([.. fields])));
        var inspection = await new GitTool(shell).InspectWorktreeRegistrationAsync(Repository, Target, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Found, inspection.Status);
        var registration = Assert.IsType<GitWorktreeRegistration>(inspection.Registration);
        Assert.Equal(disposition == "bare", registration.IsBare);
        Assert.Equal(disposition == "detached", registration.IsDetached);
        Assert.Equal(disposition == "branch" ? "refs/heads/main" : null, registration.BranchReference);
        Assert.Equal(disposition == "bare" ? string.Empty : Head, registration.HeadObjectId);
        Assert.True(registration.IsLocked);
        Assert.True(registration.IsPrunable);
        AssertReadOnlyQuery(shell);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullyValidatedNonmatchingListAloneProvesMissing(bool bare)
    {
        var shell = new ScriptedShell(Success(bare ? Fields($"worktree {Other}", "bare") : Record(Other)));
        var inspection = await new GitTool(shell).InspectWorktreeRegistrationAsync(Repository, Target, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Missing, inspection.Status);
        Assert.Null(inspection.Registration);
        Assert.True(string.IsNullOrEmpty(inspection.StandardError));
        AssertReadOnlyQuery(shell);
    }

    [Fact]
    public async Task CanonicalTargetAndPlatformCaseComparisonRemainValid()
    {
        var path = Target + Path.DirectorySeparatorChar + "." + Path.DirectorySeparatorChar;
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        var shell = new ScriptedShell(Success(Record(path)));
        var inspection = await new GitTool(shell).InspectWorktreeRegistrationAsync(Repository, Target, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Found, inspection.Status);
        Assert.NotNull(inspection.Registration);
        AssertReadOnlyQuery(shell);
    }

    [Fact]
    public async Task UnicodeAndSpacesInFullyQualifiedPathAreNotLineParsedOrTrimmed()
    {
        var path = Path.Combine(Repository, "worktree 测试 space");
        var shell = new ScriptedShell(Success(Record(path)));
        var inspection = await new GitTool(shell).InspectWorktreeRegistrationAsync(Repository, path, CancellationToken.None);

        Assert.Equal(GitInspectionStatus.Found, inspection.Status);
        Assert.Equal(path, inspection.Registration!.WorktreePath);
        AssertReadOnlyQuery(shell);
    }

    [Fact]
    public async Task CallerCancellationIsForwardedWithoutMutationOrRetry()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var shell = new ScriptedShell(new CommandResult { Status = CommandExecutionStatus.Cancelled, StandardError = "cancelled" });
        var inspection = await new GitTool(shell).InspectWorktreeRegistrationAsync(Repository, Target, source.Token);

        Assert.Equal(GitInspectionStatus.Failed, inspection.Status);
        Assert.Equal(source.Token, shell.Token);
        AssertReadOnlyQuery(shell);
    }

    private static string Fields(params string[] fields) => string.Join('\0', fields) + "\0\0";
    private static string Record(string path) => Fields($"worktree {path}", $"HEAD {Head}", "branch refs/heads/main");
    private static string Malformed(string defect)
    {
        var record = Record(Other);
        return defect switch
        {
            "empty" => string.Empty, "one-nul" => "\0", "two-nuls" => "\0\0",
            "missing-final-record-delimiter" => record[..^1], "missing-final-field-delimiter" => record[..^2],
            "leading-empty-record" => "\0" + record, "extra-empty-record" => record + "\0",
            "implicit-record-boundary" => record[..^1] + Record(Other + "-second"),
            "newline-framing" => record.Replace('\0', '\n'), "trailing-diagnostic" => record + "warning\0\0",
            "truncated-final-record" => record + $"worktree {Other}-second\0HEAD ", "bom" => "\ufeff" + record,
            "relative-path" => Record("relative-worktree"), "root-relative-path" => Record(OperatingSystem.IsWindows() ? @"\relative" : "./relative"),
            "empty-path" => Record(string.Empty), "duplicate-other" => record + record,
            "duplicate-canonical-other" => record + Record(Other + Path.DirectorySeparatorChar + "."),
            "bare-with-head" => Fields($"worktree {Other}", "bare", $"HEAD {Head}"),
            "bare-with-detached" => Fields($"worktree {Other}", "bare", "detached"),
            "bare-with-branch" => Fields($"worktree {Other}", "bare", "branch refs/heads/main"),
            "duplicate-bare" => Fields($"worktree {Other}", "bare", "bare"),
            "duplicate-head" => Fields($"worktree {Other}", $"HEAD {Head}", $"HEAD {Head}", "detached"),
            "duplicate-branch" => Fields($"worktree {Other}", $"HEAD {Head}", "branch refs/heads/main", "branch refs/heads/main"),
            "duplicate-detached" => Fields($"worktree {Other}", $"HEAD {Head}", "detached", "detached"),
            "duplicate-lock" => record[..^1] + "locked\0locked reason\0\0",
            "duplicate-prunable" => record[..^1] + "prunable\0prunable reason\0\0",
            "missing-head" => Fields($"worktree {Other}", "detached"),
            "missing-disposition" => Fields($"worktree {Other}", $"HEAD {Head}"),
            "detached-with-branch" => Fields($"worktree {Other}", $"HEAD {Head}", "detached", "branch refs/heads/main"),
            "invalid-head" => Fields($"worktree {Other}", $"HEAD {new string('g', 40)}", "detached"),
            "short-head" => Fields($"worktree {Other}", "HEAD abcdef0", "detached"),
            "head-with-space" => Fields($"worktree {Other}", $"HEAD {Head} ", "detached"),
            "unsafe-reference" => Fields($"worktree {Other}", $"HEAD {Head}", "branch refs/heads/../main"),
            "unknown-field" => record[..^1] + "unknown\0\0", "field-before-worktree" => $"HEAD {Head}\0" + record,
            "empty-field-inside-record" => Fields($"worktree {Other}", string.Empty, $"HEAD {Head}", "detached"),
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
    }

    private static CommandResult CommandDefect(string defect, string stdout)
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
            ExitCode = defect switch { "exit-null" => null, "exit1" => 1, "exit128" => 128, _ => 0 },
            StandardOutput = defect == "stdout-null" ? null! : stdout,
            StandardError = defect switch { "stderr-warning" => "warning", "stderr-space" => " ", "stderr-newline" => "\n", "stderr-null" => null!, _ => string.Empty }
        };
    }

    private static CommandResult Success(string stdout) => new()
    {
        Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = stdout, StandardError = string.Empty
    };

    private static void AssertReadOnlyQuery(ScriptedShell shell)
    {
        var command = Assert.Single(shell.Commands);
        Assert.Equal("git", command.FileName);
        Assert.Equal(Repository, command.WorkingDirectory);
        Assert.Equal(["worktree", "list", "--porcelain", "-z"], command.Arguments);
        Assert.True(command.ClearInheritedEnvironment);
        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
    }

    private sealed class ScriptedShell(CommandResult result) : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public CancellationToken Token { get; private set; }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            Token = cancellationToken;
            return Task.FromResult(result);
        }
    }
}
