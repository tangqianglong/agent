using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class ShellToolTests
{
    private static readonly string WorkingDirectory = Directory.GetCurrentDirectory();

    [Fact]
    public async Task ExecuteAsync_OversizedArgumentsAreRejectedWithoutBackendInvocationOrEcho()
    {
        var backend = new RecordingBackend();
        var sut = CreateSut(backend);
        var oversized = new string('x', CommandArgumentPolicy.MaximumArgumentCharacters + 1);

        var result = await sut.ExecuteAsync(
            new ShellCommand("dotnet", ["test", oversized], WorkingDirectory),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Equal(0, backend.InvocationCount);
        Assert.Empty(result.Arguments);
        Assert.DoesNotContain(oversized, result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_BoundsLargeOutputAndPreservesItsTail()
    {
        var sut = new ShellTool(
            CreateSecurity(),
            new AgentOptions { MaxCommandOutputLength = 1_000 });

        var result = await sut.ExecuteAsync(
            new ShellCommand("dotnet", ["--info"], WorkingDirectory),
            CancellationToken.None);

        Assert.NotEqual(CommandExecutionStatus.Rejected, result.Status);
        Assert.NotEqual(CommandExecutionStatus.TimedOut, result.Status);
        Assert.True(result.StandardOutput.Length <= 1_000);
        Assert.True(result.StandardError.Length <= 1_000);
        Assert.Contains("truncated", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RequiresConfiguredIsolationBeforeBackendDispatch()
    {
        var backend = new RecordingBackend(isolated: false);
        var security = CreateSecurity();
        security.CommandCapabilities["dotnet"].RequireIsolation = true;
        var sut = CreateSut(backend, security);

        var result = await sut.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], WorkingDirectory),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("隔离", result.StandardError, StringComparison.Ordinal);
        Assert.Equal(0, backend.InvocationCount);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsDeniedCapabilityArgumentBeforeBackendDispatch()
    {
        var backend = new RecordingBackend();
        var sut = CreateSut(backend);

        var result = await sut.ExecuteAsync(
            new ShellCommand("dotnet", ["restore", "--source=https://example.invalid/v3/index.json"], WorkingDirectory),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("capability", result.StandardError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, backend.InvocationCount);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsWorkingDirectoryOutsideConfiguredWorkspace()
    {
        var backend = new RecordingBackend();
        var sut = CreateSut(backend);
        var outside = Path.GetFullPath(Path.GetTempPath());
        if (outside.Equals(WorkingDirectory, StringComparison.OrdinalIgnoreCase) ||
            outside.StartsWith(WorkingDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            outside = Directory.GetParent(WorkingDirectory)?.FullName ?? Path.GetPathRoot(WorkingDirectory)!;

        var result = await sut.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], outside),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("工作区", result.StandardError, StringComparison.Ordinal);
        Assert.Equal(0, backend.InvocationCount);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsArgumentPathTraversalOutsideConfiguredWorkspace()
    {
        var backend = new RecordingBackend();
        var sut = CreateSut(backend);

        var result = await sut.ExecuteAsync(
            new ShellCommand(
                "dotnet",
                ["test", $"..{Path.DirectorySeparatorChar}outside.csproj"],
                WorkingDirectory),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("路径", result.StandardError, StringComparison.Ordinal);
        Assert.Equal(0, backend.InvocationCount);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsEnvironmentWhenCapabilityDoesNotAuthorizeIt()
    {
        var backend = new RecordingBackend();
        var sut = CreateSut(backend);

        var result = await sut.ExecuteAsync(
            new ShellCommand(
                "dotnet",
                ["build"],
                WorkingDirectory,
                EnvironmentVariables: new Dictionary<string, string?> { ["TOKEN"] = "secret" }),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("环境变量", result.StandardError, StringComparison.Ordinal);
        Assert.Equal(0, backend.InvocationCount);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsUnreviewedGitEnvironmentBeforeBackendDispatch()
    {
        var backend = new RecordingBackend();
        var security = new AgentSecurityOptions
        {
            AllowedWorkspaceRoots = [WorkingDirectory],
            AllowedExecutables = ["git"]
        };
        var sut = CreateSut(backend, security);

        var result = await sut.ExecuteAsync(
            new ShellCommand(
                "git",
                ["status"],
                WorkingDirectory,
                EnvironmentVariables: new Dictionary<string, string?>
                {
                    ["LD_PRELOAD"] = "/tmp/untrusted.so"
                }),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("环境变量", result.StandardError, StringComparison.Ordinal);
        Assert.Equal(0, backend.InvocationCount);
    }

    [Fact]
    public async Task ExecuteAsync_GitHardenedProfileRequiresInheritedEnvironmentReset()
    {
        var backend = new RecordingBackend();
        var security = new AgentSecurityOptions
        {
            AllowedWorkspaceRoots = [WorkingDirectory],
            AllowedExecutables = ["git"]
        };
        var sut = CreateSut(backend, security);
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();

        var rejected = await sut.ExecuteAsync(
            new ShellCommand(
                "git",
                ["status"],
                WorkingDirectory,
                EnvironmentVariables: environment),
            CancellationToken.None);
        var accepted = await sut.ExecuteAsync(
            new ShellCommand(
                "git",
                ["status"],
                WorkingDirectory,
                EnvironmentVariables: environment,
                ClearInheritedEnvironment: true),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, rejected.Status);
        Assert.Contains("环境", rejected.StandardError, StringComparison.Ordinal);
        Assert.Equal(CommandExecutionStatus.Succeeded, accepted.Status);
        Assert.Equal(1, backend.InvocationCount);
    }

    [Fact]
    public async Task ExecuteAsync_NoneEnvironmentPolicyRejectsInheritedEnvironmentReset()
    {
        var backend = new RecordingBackend();
        var sut = CreateSut(backend);

        var result = await sut.ExecuteAsync(
            new ShellCommand(
                "dotnet",
                ["build"],
                WorkingDirectory,
                ClearInheritedEnvironment: true),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("环境", result.StandardError, StringComparison.Ordinal);
        Assert.Equal(0, backend.InvocationCount);
    }

    [Fact]
    public async Task AllBackendEntryPoints_ReevaluateHardPolicyAndFailClosedOnDeny()
    {
        var backend = new RecordingBackend();
        var evaluator = new RecordingHardPolicyEvaluator(new CommandHardPolicyEvaluation(
            CommandHardPolicyDisposition.Deny,
            null,
            CommandHardPolicyContract.CurrentSchemaVersion,
            CommandHardPolicyReasonCodes.EnvironmentRejected,
            "环境变量或继承模式不符合命令 capability。"));
        var sut = new ShellTool(backend, evaluator);
        var command = new ShellCommand(
            "dotnet",
            ["build"],
            WorkingDirectory,
            EnvironmentVariables: new Dictionary<string, string?>
            {
                ["SECRET_TOKEN"] = "do-not-log"
            });

        var execution = await sut.ExecuteAsync(command, CancellationToken.None);
        var reconciliation = await sut.ReconcileAsync(command, "external-id", CancellationToken.None);
        var cleanupException = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CleanupExternalExecutionAsync(command, "external-id", CancellationToken.None));

        Assert.Equal(CommandExecutionStatus.Rejected, execution.Status);
        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("command-policy-rejected", reconciliation.ErrorCode);
        Assert.DoesNotContain("do-not-log", execution.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("do-not-log", cleanupException.Message, StringComparison.Ordinal);
        Assert.Equal(3, evaluator.InvocationCount);
        Assert.Equal(0, backend.InvocationCount);
        Assert.Equal(0, backend.ReconciliationCount);
        Assert.Equal(0, backend.CleanupCount);
    }

    [Fact]
    public async Task ExecuteAsync_MalformedPassEvaluationFailsClosedBeforeBackendDispatch()
    {
        var backend = new RecordingBackend();
        var evaluator = new RecordingHardPolicyEvaluator(new CommandHardPolicyEvaluation(
            CommandHardPolicyDisposition.Pass,
            null,
            CommandHardPolicyContract.CurrentSchemaVersion,
            CommandHardPolicyReasonCodes.Passed,
            null));
        var sut = new ShellTool(backend, evaluator);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.ExecuteAsync(
                new ShellCommand("dotnet", ["build"], WorkingDirectory),
                CancellationToken.None));

        Assert.Contains("invalid pass result", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, evaluator.InvocationCount);
        Assert.Equal(0, backend.InvocationCount);
    }

    [Fact]
    public void Constructor_RejectsMalformedDeclarativePolicy()
    {
        var security = CreateSecurity();
        security.CommandCapabilities["dotnet"].AllowedVerbs += ",BUILD";

        var exception = Assert.Throws<InvalidOperationException>(() =>
            CreateSut(new RecordingBackend(), security));

        Assert.Contains("capability policy", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static ShellTool CreateSut(
        RecordingBackend backend,
        AgentSecurityOptions? security = null) =>
        new(security ?? CreateSecurity(), new AgentOptions(), backend);

    private static AgentSecurityOptions CreateSecurity() => new()
    {
        AllowedWorkspaceRoots = [WorkingDirectory],
        AllowedExecutables = ["dotnet"]
    };

    private sealed class RecordingBackend(bool isolated = true) : ICommandExecutionBackend
    {
        public int InvocationCount { get; private set; }
        public int ReconciliationCount { get; private set; }
        public int CleanupCount { get; private set; }
        public string Name => "recording";
        public bool IsIsolated(string executable) => isolated;

        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            InvocationCount++;
            return Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded });
        }

        public Task<CommandDispatchReconciliation> ReconcileAsync(
            ShellCommand command,
            string externalExecutionIdentity,
            CancellationToken cancellationToken)
        {
            ReconciliationCount++;
            return Task.FromResult(new CommandDispatchReconciliation
            {
                Status = CommandDispatchReconciliationStatus.NotFound,
                ErrorCode = "recording-not-found"
            });
        }

        public Task CleanupExternalExecutionAsync(
            ShellCommand command,
            string externalExecutionIdentity,
            CancellationToken cancellationToken)
        {
            CleanupCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingHardPolicyEvaluator(CommandHardPolicyEvaluation result)
        : ICommandHardPolicyEvaluator
    {
        public int InvocationCount { get; private set; }

        public CommandHardPolicyEvaluation Evaluate(ShellCommand command)
        {
            InvocationCount++;
            return result;
        }
    }
}
