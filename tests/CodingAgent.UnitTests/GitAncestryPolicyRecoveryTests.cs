using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class GitAncestryPolicyRecoveryTests(ITestOutputHelper output)
{
    private static readonly string Repository = RepositoryTestPaths.FindRepositoryRoot();
    private static readonly string Ancestor = new('a', 40);
    private static readonly string Descendant = new('b', 40);

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task GitAncestryPolicy_CanonicalPolicyReachesBoundedRead(bool production, bool reachable)
    {
        var backend = new ReadBackend(Success(reachable ? string.Empty : Ancestor + "\n"));

        Assert.Equal(reachable, await Tool(backend, production).IsAncestorAsync(Repository, Ancestor, Descendant, CancellationToken.None));

        AssertQuery(Assert.Single(backend.Commands), Ancestor, Descendant);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(40)]
    [InlineData(64)]
    public async Task GitAncestryPolicy_SafeHexBoundsRetainCommitTyping(int length)
    {
        var revision = new string(length == 64 ? 'A' : 'a', length);
        var backend = new ReadBackend(Success(string.Empty));

        Assert.True(await Tool(backend, true).IsAncestorAsync(Repository, revision, revision, CancellationToken.None));

        AssertQuery(Assert.Single(backend.Commands), revision, revision);
    }

    public static IEnumerable<object?[]> InvalidRevisions()
    {
        foreach (var revision in new string?[] { null, "", "HEAD", "--all", "aaaaaaa..bbbbbbb", "aaaaaaa\n", new('a', 6), new('a', 65) })
        {
            yield return [revision, true];
            yield return [revision, false];
        }
    }

    [Theory]
    [MemberData(nameof(InvalidRevisions))]
    public async Task GitAncestryPolicy_InvalidEitherRevisionNeverDispatches(string? revision, bool first)
    {
        var backend = new ReadBackend(Success(string.Empty));

        Assert.False(await Tool(backend, true).IsAncestorAsync(Repository, first ? revision! : Ancestor,
            first ? Descendant : revision!, CancellationToken.None));

        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GitAncestryPolicy_MergeBaseRemainsDenied(bool production)
    {
        var backend = new ReadBackend(Success(string.Empty));
        var command = new ShellCommand("git", ["merge-base", "--is-ancestor", Ancestor, Descendant], Repository,
            EnvironmentVariables: GitCommandEnvironmentPolicy.CreateEnvironment(), ClearInheritedEnvironment: true);

        var result = await new ShellTool(Security(production), new AgentOptions(), backend).ExecuteAsync(command, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData("kill-switch")]
    [InlineData("narrowed-capability")]
    [InlineData("outside-workspace")]
    public async Task GitAncestryPolicy_DenialCannotAuthorizeCleanupOrFallback(string denial)
    {
        var security = Security(false);
        if (denial == "kill-switch") security.AllowedExecutables = ["dotnet"];
        if (denial == "narrowed-capability") security.CommandCapabilities["git"].AllowedVerbs = "status";
        var directory = denial == "outside-workspace" ? Directory.GetParent(Repository)!.FullName : Repository;
        var backend = new ReadBackend(Success(string.Empty));

        Assert.False(await new GitTool(new ShellTool(security, new AgentOptions(), backend))
            .IsAncestorAsync(directory, Ancestor, Descendant, CancellationToken.None));

        Assert.Empty(backend.Commands);
    }

    public static IEnumerable<object?[]> InvalidResultEvidence()
    {
        foreach (var status in new[] { CommandExecutionStatus.Failed, CommandExecutionStatus.TimedOut,
            CommandExecutionStatus.Cancelled, CommandExecutionStatus.Rejected, CommandExecutionStatus.Skipped,
            (CommandExecutionStatus)(-1), (CommandExecutionStatus)99 })
            yield return [status.ToString(), (int)status, 0, string.Empty, string.Empty];
        foreach (var exit in new int?[] { null, -1, 1, 128 })
            yield return ["exit-" + (exit?.ToString() ?? "null"), (int)CommandExecutionStatus.Succeeded, exit, string.Empty, string.Empty];
        foreach (var stdout in new string?[] { null, Ancestor + "\n", " ", "\n", "...[truncated]...", "true" })
            yield return ["stdout-" + (stdout ?? "null"), (int)CommandExecutionStatus.Succeeded, 0, stdout, string.Empty];
        foreach (var stderr in new string?[] { null, "warning", "\n", " " })
            yield return ["stderr-" + (stderr ?? "null"), (int)CommandExecutionStatus.Succeeded, 0, string.Empty, stderr];
    }

    [Theory]
    [MemberData(nameof(InvalidResultEvidence))]
    public async Task GitAncestryPolicy_IncompleteResultCannotProveReachability(string name, int status, int? exit, string? stdout, string? stderr)
    {
        output.WriteLine(name);
        var shell = new ResultShell(new CommandResult { Status = (CommandExecutionStatus)status, ExitCode = exit, StandardOutput = stdout!, StandardError = stderr! });

        Assert.False(await new GitTool(shell).IsAncestorAsync(Repository, Ancestor, Descendant, CancellationToken.None));

        Assert.Single(shell.Commands);
    }

    [Fact]
    public async Task GitAncestryPolicy_CompleteEmptySetProvesReachability()
    {
        var shell = new ResultShell(Success(string.Empty));

        Assert.True(await new GitTool(shell).IsAncestorAsync(Repository, Ancestor, Descendant, CancellationToken.None));

        Assert.Single(shell.Commands);
    }

    [Fact]
    public async Task GitAncestryPolicy_CancellationPropagatesWithoutFallback()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var backend = new ReadBackend(Success(string.Empty));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Tool(backend, true)
            .IsAncestorAsync(Repository, Ancestor, Descendant, cancelled.Token));

        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData(false, "head", "head", true)]
    [InlineData(true, "head", "head", true)]
    [InlineData(true, "parent", "head", true)]
    [InlineData(true, "grandparent", "head", true)]
    [InlineData(true, "head", "parent", false)]
    public async Task GitAncestryPolicy_NativeExistingGraphMatchesMergeBase(bool production, string first, string second, bool expected)
    {
        // Relations follow an actual two-edge path, not an assumed first-parent chain.
        var history = await NativeGitHistoryFixture.ReadAsync(NativeReadAsync);
        var ancestor = history.Resolve(first);
        var descendant = history.Resolve(second);
        var oracle = await NativeReadAsync(["merge-base", "--is-ancestor", ancestor, descendant]);
        Assert.Equal(expected ? CommandExecutionStatus.Succeeded : CommandExecutionStatus.Failed, oracle.Status);
        Assert.Equal(expected ? 0 : 1, oracle.ExitCode);
        Assert.Equal(string.Empty, oracle.StandardOutput);
        Assert.Equal(string.Empty, oracle.StandardError);
        var bounded = await NativeReadAsync(Query(ancestor, descendant));
        Assert.Equal(CommandExecutionStatus.Succeeded, bounded.Status);
        Assert.Equal(0, bounded.ExitCode);
        Assert.Equal(string.Empty, bounded.StandardError);
        Assert.Equal(expected ? string.Empty : ancestor + "\n", bounded.StandardOutput);
        output.WriteLine($"Native graph preconditions passed: {first} -> {second}; reachable={expected}; mutation dispatch=0.");
        var backend = new NativeReadBackend(ancestor, descendant);

        Assert.Equal(expected, await Tool(backend, production).IsAncestorAsync(Repository, ancestor, descendant, CancellationToken.None));

        AssertQuery(Assert.Single(backend.Commands), ancestor, descendant);
    }

    [Theory]
    [InlineData("tree-first")]
    [InlineData("tree-second")]
    [InlineData("missing")]
    public async Task GitAncestryPolicy_NativeNonCommitOrMissingObjectCannotLookLikeEmptyReachableSet(string mode)
    {
        var head = await ObjectIdAsync("HEAD");
        var tree = await ObjectIdAsync("HEAD^{tree}");
        var ancestor = mode == "tree-first" ? tree : head;
        var descendant = mode == "tree-second" ? tree : mode == "missing" ? new string('0', 40) : head;
        var oracle = await NativeReadAsync(["merge-base", "--is-ancestor", ancestor, descendant]);
        var bounded = await NativeReadAsync(Query(ancestor, descendant));
        Assert.Equal(CommandExecutionStatus.Failed, oracle.Status);
        Assert.NotEqual(0, oracle.ExitCode);
        Assert.Equal(CommandExecutionStatus.Failed, bounded.Status);
        Assert.NotEqual(0, bounded.ExitCode);
        Assert.NotEmpty(bounded.StandardError);
        output.WriteLine($"Native type-error preconditions passed: {mode}; both commands reject; mutation dispatch=0.");
        var backend = new NativeReadBackend(ancestor, descendant);

        Assert.False(await Tool(backend, true).IsAncestorAsync(Repository, ancestor, descendant, CancellationToken.None));

        AssertQuery(Assert.Single(backend.Commands), ancestor, descendant);
    }

    private static string[] Query(string ancestor, string descendant) =>
        ["log", "--no-patch", "--no-show-signature", "-1", "--format=%H", $"{ancestor}^{{commit}}", $"^{descendant}^{{commit}}", "--"];

    private static void AssertQuery(ShellCommand command, string ancestor, string descendant)
    {
        Assert.Equal("git", command.FileName);
        Assert.Equal(Query(ancestor, descendant), command.Arguments);
        Assert.Equal(Path.GetFullPath(Repository), command.WorkingDirectory);
        Assert.True(command.ClearInheritedEnvironment);
        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
    }

    private static AgentSecurityOptions Security(bool production)
    {
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [Repository], AllowedExecutables = ["dotnet", "git"] };
        security.CommandCapabilities["dotnet"].RequireIsolation = production;
        Assert.True(AgentCommandCapabilityPolicyContract.IsValid(security));
        if (production) Assert.True(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(security));
        return security;
    }

    private static GitTool Tool(ReadBackend backend, bool production) => new(new ShellTool(Security(production), new AgentOptions(), backend));
    private static CommandResult Success(string stdout) => new() { Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = stdout };

    private sealed class ResultShell(CommandResult result) : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Commands.Add(command);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            return Task.FromResult(result);
        }
    }

    private class ReadBackend(CommandResult result) : ICommandExecutionBackend
    {
        public string Name => "readonly-ancestry-probe";
        public bool IsIsolated(string executable) => false;
        public List<ShellCommand> Commands { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Commands.Add(command);
            return ReadAsync(command, cancellationToken);
        }
        protected virtual Task<CommandResult> ReadAsync(ShellCommand command, CancellationToken token) => Task.FromResult(result);
    }

    private sealed class NativeReadBackend(string ancestor, string descendant) : ReadBackend(Success(string.Empty))
    {
        protected override Task<CommandResult> ReadAsync(ShellCommand command, CancellationToken token)
        {
            // Production-policy test backend has no mutation or alternate-query dispatch route.
            AssertQuery(command, ancestor, descendant);
            return NativeReadAsync([.. command.Arguments], token);
        }
    }

    private static async Task<string> ObjectIdAsync(string reference)
    {
        var result = await NativeReadAsync(["rev-parse", "--verify", reference]);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
        var revision = result.StandardOutput.TrimEnd('\r', '\n');
        Assert.Equal(40, revision.Length);
        Assert.All(revision, ch => Assert.True(Uri.IsHexDigit(ch)));
        return revision;
    }

    private static Task<CommandResult> NativeReadAsync(string[] arguments, CancellationToken token = default)
    {
        var policy = GitCommandEnvironmentPolicy.CreateEnvironment();
        var environment = new Dictionary<string, string?>();
        foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" }) environment[key] = Environment.GetEnvironmentVariable(key);
        foreach (var pair in policy) environment[pair.Key] = pair.Value;
        var command = new ShellCommand("git", arguments, Repository, Timeout: TimeSpan.FromSeconds(15),
            EnvironmentVariables: policy, ClearInheritedEnvironment: true);
        return new ProcessRunner(new AgentOptions { MaxCommandOutputLength = 8192 }).RunAsync(
            new ProcessInvocation("git", arguments, Repository, environment, true), command, null, token);
    }
}
