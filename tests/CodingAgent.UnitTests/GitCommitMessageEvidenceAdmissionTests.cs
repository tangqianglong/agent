using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class GitCommitMessageEvidenceAdmissionTests(ITestOutputHelper output)
{
    private static readonly string Repository = RepositoryTestPaths.FindRepositoryRoot();
    private static readonly string Revision = new('a', 40);
    private const string Message = "Integrate generated changes\n\nCoding-Agent-Run-Attempt: 12345678123412341234123456789abc";

    public static IEnumerable<object[]> ValidMessages()
    {
        foreach (var reader in new[] { "head", "revision" })
        foreach (var production in new[] { false, true })
        foreach (var content in new[] { "empty", "spaces", "plain", "unicode", "CRLF", "CR", "trailer", "blank-lines", "literal-marker" })
            yield return [reader, production, content];
    }

    [Theory]
    [MemberData(nameof(ValidMessages))]
    public async Task MessageAdmission_PreservesExistingMessageContentAndNormalization(string reader, bool production, string content)
    {
        var text = content switch
        {
            "empty" => string.Empty, "spaces" => "  \t  ", "plain" => "subject\n",
            "unicode" => "  提交 café 🚀\n\n  body  \n", "CRLF" => "subject\r\n\r\nbody\r\n",
            "CR" => "subject\r\rbody\r", "trailer" => Message + "\n", "blank-lines" => "\nsubject\n\nbody\n\n",
            "literal-marker" => "subject\n...[truncated]...\nbody\n", _ => throw new ArgumentOutOfRangeException(nameof(content))
        };
        var backend = new MessageBackend(Success(text));

        var observed = await ReadAsync(CreateTool(backend, production), reader);

        Assert.Equal(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n'), observed);
        AssertQuery(Assert.Single(backend.Commands), reader, Revision);
    }

    public static IEnumerable<object[]> UntrustedExecutions()
    {
        foreach (var reader in new[] { "head", "revision" })
        foreach (var production in new[] { false, true })
        foreach (var defect in new[] { "exit1", "exit128", "exit-negative", "exit-null", "stderr-warning", "stderr-space", "stderr-null",
            "failed", "cancelled", "timedout", "rejected", "skipped", "unknown-status", "null-result", "null-output" })
            yield return [reader, production, defect];
    }

    [Theory]
    [MemberData(nameof(UntrustedExecutions))]
    public async Task MessageAdmission_ValidLookingTrailerCannotOverrideExecutionFailure(string reader, bool production, string defect)
    {
        var result = Success(Message + "\n");
        switch (defect)
        {
            case "exit1": result.ExitCode = 1; break;
            case "exit128": result.ExitCode = 128; break;
            case "exit-negative": result.ExitCode = -1; break;
            case "exit-null": result.ExitCode = null; break;
            case "stderr-warning": result.StandardError = "warning: partial evidence"; break;
            case "stderr-space": result.StandardError = " "; break;
            case "stderr-null": result.StandardError = null!; break;
            case "failed": result.Status = CommandExecutionStatus.Failed; break;
            case "cancelled": result.Status = CommandExecutionStatus.Cancelled; break;
            case "timedout": result.Status = CommandExecutionStatus.TimedOut; break;
            case "rejected": result.Status = CommandExecutionStatus.Rejected; break;
            case "skipped": result.Status = CommandExecutionStatus.Skipped; break;
            case "unknown-status": result.Status = (CommandExecutionStatus)(-1); break;
            case "null-result": result = null!; break;
            case "null-output": result.StandardOutput = null!; break;
            default: throw new ArgumentOutOfRangeException(nameof(defect));
        }
        var backend = new MessageBackend(result);

        Assert.Null(await ReadAsync(CreateTool(backend, production), reader));

        AssertQuery(Assert.Single(backend.Commands), reader, Revision);
    }

    [Theory]
    [InlineData("head", false, false)]
    [InlineData("head", false, true)]
    [InlineData("head", true, false)]
    [InlineData("head", true, true)]
    [InlineData("revision", false, false)]
    [InlineData("revision", false, true)]
    [InlineData("revision", true, false)]
    [InlineData("revision", true, true)]
    public async Task MessageAdmission_CancellationIsCheckedBeforeAndAfterRead(string reader, bool production, bool duringRead)
    {
        using var cancellation = new CancellationTokenSource();
        var backend = new MessageBackend(Success(Message)) { OnRead = duringRead ? cancellation.Cancel : null };
        if (!duringRead) cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(CreateTool(backend, production), reader, token: cancellation.Token));

        Assert.Equal(duringRead ? 1 : 0, backend.Commands.Count);
        if (duringRead) Assert.Equal(cancellation.Token, backend.ObservedToken);
    }

    [Theory]
    [InlineData("head", false)]
    [InlineData("head", true)]
    [InlineData("revision", false)]
    [InlineData("revision", true)]
    public async Task MessageAdmission_BackendExceptionPropagatesWithoutRetryOrFallback(string reader, bool production)
    {
        var error = new IOException("message object unavailable");
        var backend = new MessageBackend(Success(Message)) { OnRead = () => throw error };

        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => ReadAsync(CreateTool(backend, production), reader)));
        Assert.Single(backend.Commands);
    }

    [Theory]
    [InlineData("head", false)]
    [InlineData("head", true)]
    [InlineData("revision", false)]
    [InlineData("revision", true)]
    public async Task MessageAdmission_PolicyDenialNeverDispatches(string reader, bool outsideRoot)
    {
        var backend = new MessageBackend(Success(Message));
        var security = Security(true);
        if (!outsideRoot) security.CommandCapabilities["git"].AllowedVerbs = "status";
        var tool = new GitTool(new ShellTool(security, new AgentOptions(), backend));

        Assert.Null(await ReadAsync(tool, reader, directory: outsideRoot ? Directory.GetParent(Repository)!.FullName : Repository));
        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("HEAD")]
    [InlineData("--help")]
    [InlineData("../main")]
    [InlineData("abc")]
    [InlineData("aaaaaaa^{}")]
    [InlineData("aaaaaaa --all")]
    public async Task MessageAdmission_UnsafeRevisionRemainsRejectedWithoutDispatch(string? revision)
    {
        var backend = new MessageBackend(Success(Message));
        Assert.Null(await CreateTool(backend, true).GetCommitMessageAsync(Repository, revision!, CancellationToken.None));
        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData("head", false)]
    [InlineData("head", true)]
    [InlineData("revision", false)]
    [InlineData("revision", true)]
    public async Task MessageAdmission_NativeExistingMessagesMatchIndependentRead(string reader, bool production)
    {
        var history = await NativeGitHistoryFixture.ReadAsync(NativeReadAsync);
        var revision = reader == "head" ? history.Head : history.Parent;
        var original = await NativeReadAsync(["show", "-s", "--format=%B", revision], CancellationToken.None);
        AssertNativeSuccess(original);
        var backend = new NativeMessageBackend(reader, revision);

        var observed = await ReadAsync(CreateTool(backend, production), reader, revision);

        Assert.Equal(original.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n'), observed);
        AssertNativeSuccess(Assert.IsType<CommandResult>(backend.NativeResult));
        AssertQuery(Assert.Single(backend.Commands), reader, revision);
        output.WriteLine("Existing native commit message matches independent show; exact readonly query; no repository creation or mutation. Not truncation or live acceptance proof.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessageAdmission_NativeMissingRevisionReturnsUnknown(bool production)
    {
        var missing = new string('0', 40);
        var backend = new NativeMessageBackend("revision", missing);
        Assert.Null(await ReadAsync(CreateTool(backend, production), "revision", missing));
        AssertQuery(Assert.Single(backend.Commands), "revision", missing);
        Assert.NotEqual(0, Assert.IsType<CommandResult>(backend.NativeResult).ExitCode);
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

    private static Task<string?> ReadAsync(GitTool tool, string reader, string? revision = null,
        CancellationToken token = default, string? directory = null) => reader == "head"
        ? tool.GetHeadCommitMessageAsync(directory ?? Repository, token)
        : tool.GetCommitMessageAsync(directory ?? Repository, revision ?? Revision, token);

    private static void AssertQuery(ShellCommand command, string reader, string revision)
    {
        Assert.Equal("git", command.FileName);
        Assert.Equal(reader == "head" ? new[] { "log", "-1", "--format=%B" } : new[] { "log", "-1", "--format=%B", revision, "--" }, command.Arguments);
        Assert.Equal(Path.GetFullPath(Repository), command.WorkingDirectory);
        Assert.True(command.ClearInheritedEnvironment);
        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
    }

    private static CommandResult Success(string text) => new() { Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = text };
    private static void AssertNativeSuccess(CommandResult result)
    {
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
    }

    private class MessageBackend(CommandResult result) : ICommandExecutionBackend
    {
        public string Name => "readonly-message-admission";
        public bool IsIsolated(string executable) => false;
        public List<ShellCommand> Commands { get; } = [];
        public Action? OnRead { get; init; }
        public CancellationToken ObservedToken { get; private set; }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            ObservedToken = cancellationToken;
            OnRead?.Invoke();
            // Intentionally no backend cancellation enforcement: the reader must own admission.
            return ReadAsync(command, cancellationToken);
        }
        protected virtual Task<CommandResult> ReadAsync(ShellCommand command, CancellationToken token) => Task.FromResult(result);
    }

    private sealed class NativeMessageBackend(string reader, string revision) : MessageBackend(Success(string.Empty))
    {
        public CommandResult? NativeResult { get; private set; }
        protected override async Task<CommandResult> ReadAsync(ShellCommand command, CancellationToken token)
        {
            AssertQuery(command, reader, revision);
            NativeResult = await NativeReadAsync([.. command.Arguments], token);
            return NativeResult;
        }
    }

    private static Task<CommandResult> NativeReadAsync(string[] arguments, CancellationToken token)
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
