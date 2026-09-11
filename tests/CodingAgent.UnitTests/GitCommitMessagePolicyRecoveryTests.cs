using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class GitCommitMessagePolicyRecoveryTests(ITestOutputHelper output)
{
    private static readonly string Repository = RepositoryTestPaths.FindRepositoryRoot();
    private static readonly string Revision = new('a', 40);

    [Theory]
    [InlineData(false, 7)]
    [InlineData(false, 40)]
    [InlineData(false, 64)]
    [InlineData(true, 7)]
    [InlineData(true, 40)]
    [InlineData(true, 64)]
    public async Task CommitMessagePolicy_SafeRevisionReachesBackendUnderCanonicalPolicy(bool production, int length)
    {
        var revision = new string(length == 64 ? 'A' : 'a', length);
        var backend = new MessageBackend(Success("candidate identity\n\noperation: frozen\n\n"));
        var tool = CreateTool(backend, production);

        var message = await tool.GetCommitMessageAsync(Repository, revision, CancellationToken.None);

        Assert.Equal("candidate identity\n\noperation: frozen", message);
        AssertQuery(Assert.Single(backend.Commands), revision);
    }

    [Theory]
    [InlineData("title\nbody\n\n", "title\nbody")]
    [InlineData("title\r\nbody\r\n", "title\nbody")]
    [InlineData("title\rbody\r", "title\nbody")]
    [InlineData("title  \n\n正文: identity  \n", "title  \n\n正文: identity  ")]
    public async Task CommitMessagePolicy_PreservesExistingMessageNormalization(string raw, string expected)
    {
        var backend = new MessageBackend(Success(raw));

        var message = await CreateTool(backend, true).GetCommitMessageAsync(Repository, Revision, CancellationToken.None);

        Assert.Equal(expected, message);
        AssertQuery(Assert.Single(backend.Commands), Revision);
    }

    public static IEnumerable<object?[]> UnsafeRevisions()
    {
        foreach (var revision in new string?[] { null, "", " ", "HEAD", "HEAD~1", "--all", "--format=%H",
            "aaaaaaa..bbbbbbb", "aaaaaaa:path", "aaaaaaa\n", "aaaaaaa\0", "ggggggg", new('a', 6), new('a', 65) })
            yield return [revision];
    }

    [Theory]
    [MemberData(nameof(UnsafeRevisions))]
    public async Task CommitMessagePolicy_MalformedRevisionDoesNotDispatch(string? revision)
    {
        var backend = new MessageBackend(Success("must not read"));

        Assert.Null(await CreateTool(backend, true).GetCommitMessageAsync(Repository, revision!, CancellationToken.None));

        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitMessagePolicy_LegacyShowRemainsDeniedWithoutDispatch(bool production)
    {
        var backend = new MessageBackend(Success("must not read"));
        var shell = new ShellTool(Security(production), new AgentOptions(), backend);
        var command = new ShellCommand("git", ["show", "-s", "--format=%B", Revision], Repository,
            EnvironmentVariables: GitCommandEnvironmentPolicy.CreateEnvironment(), ClearInheritedEnvironment: true);

        var result = await shell.ExecuteAsync(command, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData("kill-switch")]
    [InlineData("narrowed-capability")]
    [InlineData("outside-workspace")]
    public async Task CommitMessagePolicy_DeniedPolicyNeverDispatchesOrFallsBack(string denial)
    {
        var backend = new MessageBackend(Success("must not read"));
        var security = Security(false);
        if (denial == "kill-switch") security.AllowedExecutables = ["dotnet"];
        if (denial == "narrowed-capability") security.CommandCapabilities["git"].AllowedVerbs = "status";
        var directory = denial == "outside-workspace" ? Directory.GetParent(Repository)!.FullName : Repository;
        var tool = new GitTool(new ShellTool(security, new AgentOptions(), backend));

        Assert.Null(await tool.GetCommitMessageAsync(directory, Revision, CancellationToken.None));

        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData(CommandExecutionStatus.Failed)]
    [InlineData(CommandExecutionStatus.TimedOut)]
    [InlineData(CommandExecutionStatus.Cancelled)]
    [InlineData(CommandExecutionStatus.Rejected)]
    [InlineData(CommandExecutionStatus.Skipped)]
    [InlineData((CommandExecutionStatus)(-1))]
    public async Task CommitMessagePolicy_UnsuccessfulExecutionDoesNotInventEvidenceOrRetry(CommandExecutionStatus status)
    {
        var backend = new MessageBackend(new CommandResult { Status = status, StandardOutput = "untrusted identity" });

        Assert.Null(await CreateTool(backend, true).GetCommitMessageAsync(Repository, Revision, CancellationToken.None));

        AssertQuery(Assert.Single(backend.Commands), Revision);
    }

    [Fact]
    public async Task CommitMessagePolicy_CancellationFlowsToBackendWithoutFallback()
    {
        var backend = new MessageBackend(Success("must not read"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateTool(backend, true)
            .GetCommitMessageAsync(Repository, Revision, cancelled.Token));

        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData(false, "HEAD")]
    [InlineData(false, "HEAD~1")]
    [InlineData(true, "HEAD")]
    [InlineData(true, "HEAD~1")]
    public async Task CommitMessagePolicy_NativeExistingCommitMatchesOriginalMessage(bool production, string reference)
    {
        // Only read existing commits: no fixture repositories, commits, refs, config or index writes.
        var discovery = await NativeReadAsync(["rev-parse", "--verify", reference]);
        AssertNativeSuccess(discovery);
        var revision = discovery.StandardOutput.TrimEnd('\r', '\n');
        Assert.Equal(40, revision.Length);
        Assert.All(revision, ch => Assert.True(Uri.IsHexDigit(ch)));
        var original = await NativeReadAsync(["show", "-s", "--format=%B", revision]);
        var bounded = await NativeReadAsync(["log", "-1", "--format=%B", revision, "--"]);
        AssertNativeSuccess(original);
        AssertNativeSuccess(bounded);
        Assert.NotEmpty(original.StandardOutput);
        Assert.Equal(original.StandardOutput, bounded.StandardOutput);
        output.WriteLine($"Native preconditions passed: {reference}; same raw message; exit0; empty stderr; mutation dispatch=0.");
        var backend = new NativeMessageBackend();

        var observed = await CreateTool(backend, production).GetCommitMessageAsync(Repository, revision, CancellationToken.None);

        var expected = original.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');
        Assert.Equal(expected, observed);
        AssertQuery(Assert.Single(backend.Commands), revision);
        AssertNativeSuccess(Assert.IsType<CommandResult>(backend.NativeResult));
    }

    private static AgentSecurityOptions Security(bool production)
    {
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [Repository], AllowedExecutables = ["dotnet", "git"] };
        security.CommandCapabilities["dotnet"].RequireIsolation = production;
        Assert.True(AgentCommandCapabilityPolicyContract.IsValid(security));
        if (production) Assert.True(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(security));
        return security;
    }

    private static GitTool CreateTool(MessageBackend backend, bool production) =>
        new(new ShellTool(Security(production), new AgentOptions(), backend));

    private static void AssertQuery(ShellCommand command, string revision)
    {
        Assert.Equal("git", command.FileName);
        Assert.Equal(new[] { "log", "-1", "--format=%B", revision, "--" }, command.Arguments);
        Assert.Equal(Path.GetFullPath(Repository), command.WorkingDirectory);
        Assert.True(command.ClearInheritedEnvironment);
        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
    }

    private static CommandResult Success(string stdout) => new()
    {
        Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = stdout
    };

    private static void AssertNativeSuccess(CommandResult result)
    {
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
    }

    private class MessageBackend(CommandResult result) : ICommandExecutionBackend
    {
        public string Name => "readonly-message-probe";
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

    private sealed class NativeMessageBackend() : MessageBackend(Success(string.Empty))
    {
        public CommandResult? NativeResult { get; private set; }
        protected override async Task<CommandResult> ReadAsync(ShellCommand command, CancellationToken token)
        {
            // Native backend refuses every command except the exact revision-bounded read.
            Assert.Equal(5, command.Arguments.Count);
            AssertQuery(command, command.Arguments[3]);
            NativeResult = await NativeReadAsync([.. command.Arguments], token);
            return NativeResult;
        }
    }

    private static Task<CommandResult> NativeReadAsync(string[] arguments, CancellationToken token = default)
    {
        var policy = GitCommandEnvironmentPolicy.CreateEnvironment();
        var environment = new Dictionary<string, string?>();
        foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" })
            environment[key] = Environment.GetEnvironmentVariable(key);
        foreach (var pair in policy) environment[pair.Key] = pair.Value;
        var command = new ShellCommand("git", arguments, Repository, Timeout: TimeSpan.FromSeconds(15),
            EnvironmentVariables: policy, ClearInheritedEnvironment: true);
        return new ProcessRunner(new AgentOptions { MaxCommandOutputLength = 65536 }).RunAsync(
            new ProcessInvocation("git", arguments, Repository, environment, true), command, null, token);
    }
}
