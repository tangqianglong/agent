using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitRepositoryProbeAdmissionTests(ITestOutputHelper output)
{
    public static TheoryData<string?> InvalidOutput => new()
    {
        null, "", "false", "false\n", "false\r\n", "True", "TRUE", "true\r",
        " true", "true ", "\ttrue\n", "\ntrue\n", "\uFEFFtrue\n", "true\0",
        "true\ntrue\n", "true\nfalse\n", "true\n\n", "true\nwarning: incomplete",
        "true\n...[truncated]...\n", "1", "set", "--is-inside-work-tree\n"
    };

    [Theory]
    [MemberData(nameof(InvalidOutput))]
    public async Task GitRepositoryProbe_InvalidBooleanEvidenceIsNotAWorktree(string? stdout)
    {
        var shell = new RecordingShell(Success(stdout));

        Assert.False(await ProbeAsync(shell));

        Assert.Single(shell.Commands);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("true\n")]
    [InlineData("true\r\n")]
    public async Task GitRepositoryProbe_ExactTrueEvidenceIsAWorktree(string stdout)
    {
        var shell = new RecordingShell(Success(stdout));

        Assert.True(await ProbeAsync(shell));

        Assert.Single(shell.Commands);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(128)]
    public async Task GitRepositoryProbe_InvalidExitCannotAuthorizeWorktree(int? exitCode)
    {
        var shell = new RecordingShell(new CommandResult
        {
            Status = CommandExecutionStatus.Succeeded, ExitCode = exitCode, StandardOutput = "true\n"
        });

        Assert.False(await ProbeAsync(shell));
        Assert.Single(shell.Commands);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("\n")]
    [InlineData("warning: incomplete repository discovery\n")]
    [InlineData("fatal: probe unavailable\n")]
    [InlineData("\n...[truncated]...\n")]
    public async Task GitRepositoryProbe_DiagnosticsCannotAuthorizeWorktree(string? stderr)
    {
        var shell = new RecordingShell(new CommandResult
        {
            Status = CommandExecutionStatus.Succeeded, ExitCode = 0,
            StandardOutput = "true\n", StandardError = stderr!
        });

        Assert.False(await ProbeAsync(shell));
        Assert.Single(shell.Commands);
    }

    [Theory]
    [InlineData((int)CommandExecutionStatus.Failed)]
    [InlineData((int)CommandExecutionStatus.Rejected)]
    [InlineData((int)CommandExecutionStatus.TimedOut)]
    [InlineData((int)CommandExecutionStatus.Cancelled)]
    [InlineData(-1)]
    [InlineData(99)]
    public async Task GitRepositoryProbe_UnsuccessfulStatusCannotAuthorizeWorktree(int status)
    {
        var shell = new RecordingShell(new CommandResult
        {
            Status = (CommandExecutionStatus)status, ExitCode = 0, StandardOutput = "true\n"
        });

        Assert.False(await ProbeAsync(shell));
        Assert.Single(shell.Commands);
    }

    [Theory]
    [InlineData("root", true)]
    [InlineData("nested", true)]
    [InlineData("metadata", false)]
    [InlineData("bare", false)]
    public async Task GitRepositoryProbe_NativeBooleanDeterminesWorktree(string context, bool expected)
    {
        var repository = RepositoryTestPaths.FindRepositoryRoot();
        var directory = context == "nested" ? Path.Combine(repository, "src") : repository;
        if (context is "metadata" or "bare")
        {
            // Discover the existing metadata path. Never create a repository, object or checkout.
            var discovery = await NativeShell.ReadAsync(repository, ["rev-parse", "--absolute-git-dir"],
                CancellationToken.None);
            Assert.Equal(CommandExecutionStatus.Succeeded, discovery.Status);
            Assert.Equal(0, discovery.ExitCode);
            Assert.Equal(string.Empty, discovery.StandardError);
            directory = discovery.StandardOutput.TrimEnd('\r', '\n');
            Assert.True(Path.IsPathFullyQualified(directory));
        }
        Assert.True(Directory.Exists(directory));
        var shell = new NativeShell(directory, context == "bare");

        var observed = await ProbeAsync(shell, directory);

        var result = Assert.IsType<CommandResult>(shell.NativeResult);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
        Assert.Equal(expected ? "true" : "false", result.StandardOutput.TrimEnd('\r', '\n'));
        Assert.Single(shell.Commands);
        output.WriteLine($"Native boolean preconditions passed: {context}; exit=0; value={expected}; mutation dispatch=0.");
        Assert.Equal(expected, observed);
    }

    [Fact]
    public async Task GitRepositoryProbe_CancellationDoesNotBecomeAWorktree()
    {
        var shell = new RecordingShell(Success("true\n"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GitTool(shell).IsRepositoryAsync(
            RepositoryTestPaths.FindRepositoryRoot(), cancelled.Token));

        Assert.Empty(shell.Commands);
    }

    private static CommandResult Success(string? stdout) => new()
    {
        Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = stdout!
    };

    private static Task<bool> ProbeAsync(RecordingShell shell, string? directory = null) =>
        new GitTool(shell).IsRepositoryAsync(directory ?? RepositoryTestPaths.FindRepositoryRoot(), CancellationToken.None);

    private class RecordingShell(CommandResult result) : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("git", command.FileName);
            Assert.Equal(new[] { "rev-parse", "--is-inside-work-tree" }, command.Arguments);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            Commands.Add(command);
            // There is no native dispatch route for mutations or any other command.
            return ReadProbeAsync(command, cancellationToken);
        }
        protected virtual Task<CommandResult> ReadProbeAsync(ShellCommand command, CancellationToken token) =>
            Task.FromResult(result);
    }

    private sealed class NativeShell(string directory, bool bare) : RecordingShell(Success(string.Empty))
    {
        public CommandResult? NativeResult { get; private set; }
        protected override async Task<CommandResult> ReadProbeAsync(ShellCommand command, CancellationToken token)
        {
            Assert.Equal(directory, command.WorkingDirectory);
            // The bare control changes this read-only process only; no config file is written.
            string[] arguments = bare ? ["-c", "core.bare=true", .. command.Arguments] : [.. command.Arguments];
            NativeResult = await ReadAsync(directory, arguments, token);
            return NativeResult;
        }

        internal static Task<CommandResult> ReadAsync(string directory, string[] arguments, CancellationToken token)
        {
            var policy = GitCommandEnvironmentPolicy.CreateEnvironment();
            var environment = new Dictionary<string, string?>();
            foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" })
                environment[key] = Environment.GetEnvironmentVariable(key);
            foreach (var pair in policy) environment[pair.Key] = pair.Value;
            var command = new ShellCommand("git", arguments, directory, Timeout: TimeSpan.FromSeconds(15),
                EnvironmentVariables: policy, ClearInheritedEnvironment: true);
            return new ProcessRunner(new AgentOptions { MaxCommandOutputLength = 8192 }).RunAsync(
                new ProcessInvocation("git", arguments, directory, environment, true), command, null, token);
        }
    }
}
