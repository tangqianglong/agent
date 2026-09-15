using System.Diagnostics;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class ProcessPathNulAdmissionTests(ITestOutputHelper output)
{
    private const string Token = "PATH-NUL-CANARY";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task NativeWorkingDirectoryNul_RejectsBeforeChildLaunch(bool throughHost, int variant)
    {
        var (executable, arguments) = Canary();
        var malformed = Malformed(Directory.GetCurrentDirectory(), variant);
        var command = Command("git", arguments, throughHost ? malformed : Directory.GetCurrentDirectory());
        var gate = new ProcessCleanupAdmissionGate(1);
        var runner = Runner(gate);
        var cleanupCalls = 0;
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await (throughHost
            ? new HostCommandExecutionBackend(runner, new FixtureIdentity(executable)).ExecuteAsync(command, CancellationToken.None)
            : runner.RunAsync(new ProcessInvocation(executable, arguments, malformed), command,
                _ => { cleanupCalls++; return Task.CompletedTask; }, CancellationToken.None)).WaitAsync(Bound));
        Observe("native-cwd", error, result, cleanupCalls, gate);
        Rejected(error, "invocation.WorkingDirectory");
        Assert.Null(result);
        Assert.Equal(0, cleanupCalls);
        Assert.Equal(1, gate.AvailableSlots);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task NativeFileNameNul_RejectsBeforeSaturatedCleanupAdmission(int variant)
    {
        var (executable, arguments) = Canary();
        var gate = new ProcessCleanupAdmissionGate(1);
        using var held = gate.TryAcquire();
        Assert.NotNull(held);
        var cleanupCalls = 0;
        CommandResult? result = null;
        var command = Command("git", arguments, Directory.GetCurrentDirectory());
        // The held gate prevents pristine production from launching a malformed filename.
        var error = await Record.ExceptionAsync(async () => result = await Runner(gate).RunAsync(
            new ProcessInvocation(Malformed(executable, variant), arguments, command.WorkingDirectory), command,
            _ => { cleanupCalls++; return Task.CompletedTask; }, CancellationToken.None).WaitAsync(Bound));
        Observe("filename-no-launch-gate", error, result, cleanupCalls, gate);
        Rejected(error, "invocation.FileName");
        Assert.Null(result);
        Assert.Equal(0, cleanupCalls);
        Assert.Equal(0, gate.AvailableSlots);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public void GitGuard_RejectsNulPathsWithoutStartingProcess(bool workingDirectory, int variant)
    {
        var (executable, arguments) = Canary();
        var cwd = Directory.GetCurrentDirectory();
        ProcessStartInfo? start = null;
        var error = Record.Exception(() => start = GitWorktreeCustodyLease.CreateGuardProcessStartInfo(
            Command(workingDirectory ? executable : Malformed(executable, variant), arguments,
                workingDirectory ? Malformed(cwd, variant) : cwd)));
        Observe("git-factory-no-launch", error, null);
        Rejected(error, workingDirectory ? "command.WorkingDirectory" : "command.FileName");
        Assert.Null(start);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothMalformedPaths_FileNameRejectionTakesPrecedence(bool gitFactory)
    {
        var (executable, arguments) = Canary();
        var malformedFile = Malformed(executable, 0);
        var malformedCwd = Malformed(Directory.GetCurrentDirectory(), 0);
        var gate = new ProcessCleanupAdmissionGate(1);
        using var held = gate.TryAcquire();
        Assert.NotNull(held);
        var cleanupCalls = 0;
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () =>
        {
            if (gitFactory)
                GitWorktreeCustodyLease.CreateGuardProcessStartInfo(Command(malformedFile, arguments, malformedCwd));
            else
                result = await Runner(gate).RunAsync(new ProcessInvocation(malformedFile, arguments, malformedCwd),
                    Command("git", arguments, Directory.GetCurrentDirectory()),
                    _ => { cleanupCalls++; return Task.CompletedTask; }, CancellationToken.None).WaitAsync(Bound);
        });
        Observe("both-no-launch", error, result, cleanupCalls, gate);
        Rejected(error, gitFactory ? "command.FileName" : "invocation.FileName");
        Assert.Null(result);
        Assert.Equal(0, cleanupCalls);
        Assert.Equal(0, gate.AvailableSlots);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task OrdinaryNativePaths_PreserveExplicitAndDefaultWorkingDirectory(bool throughHost, int variant)
    {
        var (executable, arguments) = Canary();
        string? cwd = variant switch { 0 => Directory.GetCurrentDirectory(), 1 => "", _ => null };
        var command = Command("git", arguments, cwd!);
        var gate = new ProcessCleanupAdmissionGate(1);
        var runner = Runner(gate);
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await (throughHost
            ? new HostCommandExecutionBackend(runner, new FixtureIdentity(executable)).ExecuteAsync(command, CancellationToken.None)
            : runner.RunAsync(new ProcessInvocation(executable, arguments, cwd!), command, null,
                CancellationToken.None)).WaitAsync(Bound));
        Observe("ordinary-native", error, result, gate: gate);
        Assert.Null(error);
        Assert.NotNull(result);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        var lines = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal(Token, lines[0].TrimEnd());
        Assert.Equal(Directory.GetCurrentDirectory(), lines[1],
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        Assert.Equal(1, gate.AvailableSlots);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(false, 4)]
    [InlineData(false, 5)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    [InlineData(true, 4)]
    [InlineData(true, 5)]
    public void GitGuard_PreservesOtherPathTextAndDefaults(bool workingDirectory, int variant)
    {
        var (executable, arguments) = Canary();
        string? value = variant switch
        {
            0 => "", 1 => null, 2 => "cafe\u0301", 3 => "\u4E2D\u6587\U0001F680", 4 => " \t ",
            _ => workingDirectory ? Directory.GetCurrentDirectory() : executable
        };
        var start = GitWorktreeCustodyLease.CreateGuardProcessStartInfo(Command(
            workingDirectory ? executable : value!, arguments,
            workingDirectory ? value! : Directory.GetCurrentDirectory()));
        Assert.Equal(value ?? "", workingDirectory ? start.WorkingDirectory : start.FileName);
        Assert.Equal(arguments, start.ArgumentList);
        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow);
        Assert.True(start.RedirectStandardInput);
        Assert.True(start.RedirectStandardOutput);
        Assert.True(start.RedirectStandardError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingInvalidArgumentAdmission_PrecedesMalformedPaths(bool gitFactory)
    {
        var (executable, _) = Canary();
        string[] arguments = ["private-arg\0suffix"];
        var malformedFile = Malformed(executable, 0);
        var malformedCwd = Malformed(Directory.GetCurrentDirectory(), 0);
        var gate = new ProcessCleanupAdmissionGate(1);
        using var held = gate.TryAcquire();
        Assert.NotNull(held);
        var cleanupCalls = 0;
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () =>
        {
            if (gitFactory)
                GitWorktreeCustodyLease.CreateGuardProcessStartInfo(Command(malformedFile, arguments, malformedCwd));
            else
                result = await Runner(gate).RunAsync(new ProcessInvocation(malformedFile, arguments, malformedCwd),
                    Command("git", arguments, Directory.GetCurrentDirectory()),
                    _ => { cleanupCalls++; return Task.CompletedTask; }, CancellationToken.None).WaitAsync(Bound);
        });
        Observe("argument-precedence-no-launch", error, result, cleanupCalls, gate);
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal(gitFactory ? "command.Arguments" : "logicalCommand.Arguments", rejected.ParamName);
        Assert.DoesNotContain("private-", rejected.Message, StringComparison.Ordinal);
        Assert.Null(result);
        Assert.Equal(0, cleanupCalls);
        Assert.Equal(0, gate.AvailableSlots);
    }

    [Fact]
    public async Task OrdinarySaturatedCleanupGate_StillRejectsWithoutLaunching()
    {
        var (executable, arguments) = Canary();
        var command = Command("git", arguments, Directory.GetCurrentDirectory());
        var gate = new ProcessCleanupAdmissionGate(1);
        using var held = gate.TryAcquire();
        Assert.NotNull(held);
        var cleanupCalls = 0;
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await Runner(gate).RunAsync(
            new ProcessInvocation(executable, arguments, command.WorkingDirectory), command,
            _ => { cleanupCalls++; return Task.CompletedTask; }, CancellationToken.None).WaitAsync(Bound));
        Observe("ordinary-gate-no-launch", error, result, cleanupCalls, gate);
        Assert.Null(error);
        Assert.NotNull(result);
        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("process-cleanup-capacity-exhausted", result.StandardError, StringComparison.Ordinal);
        Assert.Empty(result.StandardOutput);
        Assert.Equal(0, cleanupCalls);
        Assert.Equal(0, gate.AvailableSlots);
    }

    private void Observe(string boundary, Exception? error, CommandResult? result, int cleanupCalls = 0,
        ProcessCleanupAdmissionGate? gate = null) => output.WriteLine(JsonSerializer.Serialize(new
        {
            boundary, exception = error?.GetType().FullName, parameter = (error as ArgumentException)?.ParamName,
            status = result?.Status.ToString(), exitCode = result?.ExitCode,
            stdout = result?.StandardOutput, stderr = result?.StandardError,
            cleanupCalls, availableSlots = gate?.AvailableSlots, writesFiles = false
        }));

    private static void Rejected(Exception? error, string parameter)
    {
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal(parameter, rejected.ParamName);
        Assert.StartsWith("Process path must not contain NUL characters.", rejected.Message);
        Assert.DoesNotContain("private-", rejected.Message, StringComparison.Ordinal);
    }

    private static string Malformed(string safe, int variant) => variant switch
    {
        0 => safe + "\0private-suffix", 1 => "\0" + safe, _ => safe + "\0private-other"
    };

    private static ShellCommand Command(string file, IReadOnlyList<string> arguments, string cwd) =>
        new(file, arguments, cwd, TimeSpan.FromSeconds(3));

    private static ProcessRunner Runner(ProcessCleanupAdmissionGate gate) => new(new AgentOptions(),
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), cleanupAdmission: gate);

    private static (string Executable, string[] Arguments) Canary() => OperatingSystem.IsWindows()
        ? (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
            ["/d", "/c", "echo PATH-NUL-CANARY&cd"])
        : ("/bin/sh", ["-c", "printf 'PATH-NUL-CANARY\\n'; pwd"]);

    // Fixture dispatch identity only, not executable supply-chain attestation.
    private sealed class FixtureIdentity(string executable) : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string logicalName) =>
            new(logicalName, executable, new string('a', 64), new string('b', 64), 1);
    }
}
