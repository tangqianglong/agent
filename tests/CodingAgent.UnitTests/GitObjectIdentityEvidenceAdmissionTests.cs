using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class GitObjectIdentityEvidenceAdmissionTests(ITestOutputHelper output)
{
    private static readonly string Repository = RepositoryTestPaths.FindRepositoryRoot();
    private static readonly string Revision = new('a', 40);
    private static readonly string Identity = new('b', 40);
    private static readonly string[] Readers = ["head", "parent", "tree"];

    public static IEnumerable<object[]> ValidIdentities()
    {
        foreach (var reader in Readers)
        foreach (var length in new[] { 40, 64 })
        foreach (var terminator in new[] { "none", "LF", "CRLF" })
        foreach (var upper in new[] { false, true })
            yield return [reader, length, terminator, upper];
    }

    [Theory]
    [MemberData(nameof(ValidIdentities))]
    public async Task IdentityAdmission_OneFullIdentityIsNormalized(
        string reader, int length, string terminator, bool upper)
    {
        var id = string.Concat(Enumerable.Repeat(upper ? "aB12" : "ab12", length / 4));
        var suffix = terminator switch { "LF" => "\n", "CRLF" => "\r\n", _ => string.Empty };
        var backend = new IdentityBackend(Success(id + suffix));

        Assert.Equal(id.ToLowerInvariant(), await ReadAsync(CreateTool(backend), reader));

        AssertQuery(Assert.Single(backend.Commands), reader, Revision);
    }

    public static IEnumerable<object[]> InvalidEvidence()
    {
        foreach (var reader in Readers)
        foreach (var defect in new[] { "null-output", "empty", "short", "length41", "length63", "length65",
            "nonhex", "unicode-hex", "zero40", "zero64", "leading-space", "trailing-space", "tab",
            "bare-CR", "extra-LF", "extra-CRLF", "leading-LF", "two-rows", "NUL", "BOM",
            "truncation-marker", "oversized", "embedded-CR", "null-result" })
            yield return [reader, defect];
    }

    [Theory]
    [MemberData(nameof(InvalidEvidence))]
    public async Task IdentityAdmission_MalformedOrIncompleteEvidenceReturnsUnknown(string reader, string defect)
    {
        var text = defect switch
        {
            "null-output" => null!, "empty" => string.Empty, "short" => new string('a', 7),
            "length41" => new string('a', 41), "length63" => new string('a', 63), "length65" => new string('a', 65),
            "nonhex" => new string('g', 40), "unicode-hex" => new string('\uff41', 40),
            "zero40" => new string('0', 40), "zero64" => new string('0', 64),
            "leading-space" => " " + Identity, "trailing-space" => Identity + " ", "tab" => Identity + "\t",
            "bare-CR" => Identity + "\r", "extra-LF" => Identity + "\n\n", "extra-CRLF" => Identity + "\r\n\r\n",
            "leading-LF" => "\n" + Identity, "two-rows" => Identity + "\n" + Identity + "\n",
            "NUL" => Identity + "\0", "BOM" => "\ufeff" + Identity,
            "truncation-marker" => Identity + "\n[output truncated]", "oversized" => new string('a', 8192),
            "embedded-CR" => Identity[..20] + "\r" + Identity[21..], "null-result" => Identity,
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        var backend = new IdentityBackend(defect == "null-result" ? null! : Success(text));

        Assert.Null(await ReadAsync(CreateTool(backend), reader));

        AssertQuery(Assert.Single(backend.Commands), reader, Revision);
    }

    public static IEnumerable<object[]> UntrustedExecutions()
    {
        foreach (var reader in Readers)
        foreach (var defect in new[] { "exit1", "exit128", "exit-null", "stderr-warning", "stderr-space", "stderr-null",
            "failed", "cancelled", "timedout", "rejected", "skipped", "unknown-status" })
            yield return [reader, defect];
    }

    [Theory]
    [MemberData(nameof(UntrustedExecutions))]
    public async Task IdentityAdmission_LookingValidDoesNotOverrideExecutionEvidence(string reader, string defect)
    {
        var result = Success(Identity + "\n");
        switch (defect)
        {
            case "exit1": result.ExitCode = 1; break;
            case "exit128": result.ExitCode = 128; break;
            case "exit-null": result.ExitCode = null; break;
            case "stderr-warning": result.StandardError = "warning: incomplete object evidence"; break;
            case "stderr-space": result.StandardError = " "; break;
            case "stderr-null": result.StandardError = null!; break;
            case "failed": result.Status = CommandExecutionStatus.Failed; break;
            case "cancelled": result.Status = CommandExecutionStatus.Cancelled; break;
            case "timedout": result.Status = CommandExecutionStatus.TimedOut; break;
            case "rejected": result.Status = CommandExecutionStatus.Rejected; break;
            case "skipped": result.Status = CommandExecutionStatus.Skipped; break;
            case "unknown-status": result.Status = (CommandExecutionStatus)(-1); break;
            default: throw new ArgumentOutOfRangeException(nameof(defect));
        }
        var backend = new IdentityBackend(result);

        Assert.Null(await ReadAsync(CreateTool(backend), reader));

        AssertQuery(Assert.Single(backend.Commands), reader, Revision);
    }

    [Theory]
    [InlineData("head", false)]
    [InlineData("parent", false)]
    [InlineData("tree", false)]
    [InlineData("head", true)]
    [InlineData("parent", true)]
    [InlineData("tree", true)]
    public async Task IdentityAdmission_CancellationIsCheckedBeforeAndAfterTheRead(string reader, bool duringRead)
    {
        using var cancellation = new CancellationTokenSource();
        var backend = new IdentityBackend(Success(Identity)) { OnRead = duringRead ? cancellation.Cancel : null };
        if (!duringRead) cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(CreateTool(backend), reader, token: cancellation.Token));

        Assert.Equal(duringRead ? 1 : 0, backend.Commands.Count);
        if (duringRead) Assert.Equal(cancellation.Token, backend.ObservedToken);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("parent")]
    [InlineData("tree")]
    public async Task IdentityAdmission_BackendExceptionIsNotEvidenceOrRetried(string reader)
    {
        var error = new IOException("object store unavailable");
        var backend = new IdentityBackend(Success(Identity)) { OnRead = () => throw error };

        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => ReadAsync(CreateTool(backend), reader)));
        Assert.Single(backend.Commands);
    }

    [Theory]
    [InlineData("head", false)]
    [InlineData("parent", false)]
    [InlineData("tree", false)]
    [InlineData("head", true)]
    [InlineData("parent", true)]
    [InlineData("tree", true)]
    public async Task IdentityAdmission_PolicyDenialNeverDispatchesOrFallsBack(string reader, bool outsideRoot)
    {
        var backend = new IdentityBackend(Success(Identity));
        var security = Security();
        if (!outsideRoot) security.CommandCapabilities["git"].AllowedVerbs = "status";
        var tool = new GitTool(new ShellTool(security, new AgentOptions(), backend));

        Assert.Null(await ReadAsync(tool, reader, directory: outsideRoot ? Directory.GetParent(Repository)!.FullName : Repository));
        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData("parent", "HEAD")]
    [InlineData("tree", "HEAD")]
    [InlineData("parent", "--help")]
    [InlineData("tree", "--help")]
    [InlineData("parent", "../main")]
    [InlineData("tree", "../main")]
    [InlineData("parent", "abc")]
    [InlineData("tree", "abc")]
    public async Task IdentityAdmission_UnsafeRevisionRemainsRejectedWithoutDispatch(string reader, string revision)
    {
        var backend = new IdentityBackend(Success(Identity));
        Assert.Null(await ReadAsync(CreateTool(backend), reader, revision));
        Assert.Empty(backend.Commands);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("parent")]
    [InlineData("tree")]
    public async Task IdentityAdmission_NativeExistingRepositoryMatchesIndependentObjectEvidence(string reader)
    {
        var history = await NativeGitHistoryFixture.ReadAsync(NativeReadAsync);
        var revision = history.Parent;
        var expected = reader switch
        {
            "head" => history.Head,
            "parent" => history.Grandparent,
            _ => (await NativeReadAsync(["rev-parse", "--verify", revision + "^{tree}"], CancellationToken.None)).StandardOutput.TrimEnd('\r', '\n')
        };
        var type = await NativeReadAsync(["cat-file", "-t", expected], CancellationToken.None);
        AssertNativeSuccess(type);
        Assert.Equal(reader == "tree" ? "tree" : "commit", type.StandardOutput.TrimEnd('\r', '\n'));
        var backend = new NativeIdentityBackend(reader, revision);

        Assert.Equal(expected, await ReadAsync(CreateTool(backend), reader, revision));

        AssertQuery(Assert.Single(backend.Commands), reader, revision);
        AssertNativeSuccess(Assert.IsType<CommandResult>(backend.NativeResult));
        output.WriteLine($"Existing native {reader} identity/type confirmed; canonical production policy; read-only; no object/ref/index/config writes.");
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("tree")]
    public async Task IdentityAdmission_NativeMissingObjectIsUnknown(string reader)
    {
        var missing = new string('0', 40);
        var precondition = await NativeReadAsync(["cat-file", "-e", missing], CancellationToken.None);
        Assert.False(precondition.IsSuccess);
        Assert.NotEqual(0, precondition.ExitCode);
        var backend = new NativeIdentityBackend(reader, missing);

        Assert.Null(await ReadAsync(CreateTool(backend), reader, missing));

        AssertQuery(Assert.Single(backend.Commands), reader, missing);
        Assert.False(Assert.IsType<CommandResult>(backend.NativeResult).IsSuccess);
    }

    private static Task<string?> ReadAsync(GitTool tool, string reader, string? revision = null,
        string? directory = null, CancellationToken token = default) => reader switch
        {
            "head" => tool.GetHeadShaAsync(directory ?? Repository, token),
            "parent" => tool.GetCommitParentShaAsync(directory ?? Repository, revision ?? Revision, token),
            "tree" => tool.GetTreeShaAsync(directory ?? Repository, revision ?? Revision, token),
            _ => throw new ArgumentOutOfRangeException(nameof(reader))
        };

    private static AgentSecurityOptions Security()
    {
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [Repository], AllowedExecutables = ["dotnet", "git"] };
        security.CommandCapabilities["dotnet"].RequireIsolation = true;
        Assert.True(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(security));
        return security;
    }

    private static GitTool CreateTool(IdentityBackend backend) => new(new ShellTool(Security(), new AgentOptions(), backend));

    private static void AssertQuery(ShellCommand command, string reader, string revision)
    {
        Assert.Equal("git", command.FileName);
        var expression = reader switch { "head" => "HEAD", "parent" => revision + "^", _ => revision + "^{tree}" };
        Assert.Equal(new[] { "rev-parse", expression }, command.Arguments);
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

    private class IdentityBackend(CommandResult result) : ICommandExecutionBackend
    {
        public string Name => "readonly-identity-probe";
        public bool IsIsolated(string executable) => false;
        public List<ShellCommand> Commands { get; } = [];
        public Action? OnRead { get; init; }
        public CancellationToken ObservedToken { get; private set; }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            ObservedToken = cancellationToken;
            OnRead?.Invoke();
            // Deliberately does not enforce cancellation: the reader owns evidence admission.
            return ReadAsync(command, cancellationToken);
        }
        protected virtual Task<CommandResult> ReadAsync(ShellCommand command, CancellationToken token) => Task.FromResult(result);
    }

    private sealed class NativeIdentityBackend(string reader, string revision) : IdentityBackend(Success(string.Empty))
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
