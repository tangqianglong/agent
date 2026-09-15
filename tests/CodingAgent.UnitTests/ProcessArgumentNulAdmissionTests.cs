using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class ProcessArgumentNulAdmissionTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    // Integer identities preserve NUL test data without relying on TRX/data serialization.
    private static string Unsafe(int id) => id switch
    {
        0 => "\0private-suffix",
        1 => "private-prefix\0private-suffix",
        2 => "private-prefix\0",
        3 => "\0",
        4 => "private-prefix\0middle\0private-suffix",
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Vector_RejectsNulWithoutEchoOrMutation(int id)
    {
        var value = Unsafe(id);
        var arguments = new[] { "build", value };
        var error = Assert.Throws<ArgumentException>(() =>
            CommandArgumentPolicy.EnsureProcessTransportValid(arguments, "probe"));
        Assert.Equal("probe", error.ParamName);
        Assert.StartsWith("Process argument at index 1 must not contain NUL characters.", error.Message);
        Assert.DoesNotContain("private-", error.Message, StringComparison.Ordinal);
        Assert.Same(value, arguments[1]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Formatted_RejectsNulWithoutEcho(int id)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            CommandArgumentPolicy.EnsureFormattedProcessTransportValid("build " + Unsafe(id), "probe"));
        Assert.Equal("probe", error.ParamName);
        Assert.StartsWith("Formatted process arguments must not contain NUL characters.", error.Message);
        Assert.DoesNotContain("private-", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task Runner_RejectsBeforeRealChildDispatch(int id, bool unsafeInvocation)
    {
        var (executable, safeArguments) = Canary("NUL-CANARY");
        var (_, unsafeArguments) = Canary(Unsafe(id));
        var logical = new ShellCommand("git", unsafeInvocation ? safeArguments : unsafeArguments,
            Directory.GetCurrentDirectory(), TimeSpan.FromSeconds(3));
        var invocation = new ProcessInvocation(executable, unsafeInvocation ? unsafeArguments : safeArguments,
            logical.WorkingDirectory);
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await Runner()
            .RunAsync(invocation, logical, null, CancellationToken.None).WaitAsync(Bound));
        WriteObservation(error, result);
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal(unsafeInvocation ? "invocation.Arguments" : "logicalCommand.Arguments", rejected.ParamName);
        Assert.DoesNotContain("private-", rejected.Message, StringComparison.Ordinal);
        Assert.Null(result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task HostBackend_CannotBypassNulAdmission(int id)
    {
        var (executable, arguments) = Canary(Unsafe(id));
        var command = new ShellCommand("git", arguments, Directory.GetCurrentDirectory(), TimeSpan.FromSeconds(3));
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await new HostCommandExecutionBackend(
                Runner(), new FixtureIdentity(executable))
            .ExecuteAsync(command, CancellationToken.None).WaitAsync(Bound));
        WriteObservation(error, result);
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal("logicalCommand.Arguments", rejected.ParamName);
        Assert.DoesNotContain("private-", rejected.Message, StringComparison.Ordinal);
        Assert.Null(result);
    }

    [Fact]
    public async Task NativeArgumentNul_RejectsRatherThanLaunchingTruncatedCanary()
    {
        var (executable, arguments) = Canary("NUL-CANARY\0ignored-suffix");
        var (_, safeArguments) = Canary("NUL-CANARY");
        var logical = new ShellCommand("git", safeArguments, Directory.GetCurrentDirectory(), TimeSpan.FromSeconds(3));
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await Runner().RunAsync(
            new ProcessInvocation(executable, arguments, logical.WorkingDirectory), logical, null,
            CancellationToken.None).WaitAsync(Bound));
        WriteObservation(error, result);
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal("invocation.Arguments", rejected.ParamName);
        Assert.Null(result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("cafe\u0301")]
    [InlineData("\u212B")]
    [InlineData("\uD83D\uDE80")]
    [InlineData("中文 参数")]
    [InlineData("line\r\nbreak\ttab")]
    [InlineData("quote\"slash\\")]
    [InlineData("\uFFFD")]
    public void RawTransport_PreservesExistingLegalTextWithoutNormalization(string value)
    {
        var arguments = new[] { value };
        CommandArgumentPolicy.EnsureProcessTransportValid(arguments, "probe");
        CommandArgumentPolicy.EnsureFormattedProcessTransportValid(value, "probe");
        Assert.Same(value, arguments[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidCanary_StillDispatchesAndPreservesOutput(bool throughHost)
    {
        var (executable, arguments) = Canary("NUL-CANARY");
        var command = new ShellCommand("git", arguments, Directory.GetCurrentDirectory(), TimeSpan.FromSeconds(3));
        var runner = Runner();
        var result = await (throughHost
            ? new HostCommandExecutionBackend(runner, new FixtureIdentity(executable)).ExecuteAsync(command, CancellationToken.None)
            : runner.RunAsync(new ProcessInvocation(executable, arguments, command.WorkingDirectory), command, null,
                CancellationToken.None)).WaitAsync(Bound);
        WriteObservation(null, result);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("NUL-CANARY", result.StandardOutput.TrimEnd('\r', '\n'));
    }

    [Fact]
    public void ExistingValidationPrecedence_AndCanonicalIdentityAdmissionRemainUnchanged()
    {
        var nul = Unsafe(1);
        Assert.True(CommandArgumentPolicy.TryValidate([nul], out _));
        Assert.True(CommandArgumentPolicy.TryValidateFormatted(nul, out _));
        var malformed = Assert.Throws<ArgumentException>(() =>
            CommandArgumentPolicy.EnsureProcessTransportValid(["\uD800\0"], "probe"));
        Assert.StartsWith("Command argument at index 0 must be well-formed Unicode.", malformed.Message);
        var oversized = Assert.Throws<ArgumentException>(() => CommandArgumentPolicy.EnsureProcessTransportValid(
            [new string('a', CommandArgumentPolicy.MaximumArgumentCharacters) + "\0"], "probe"));
        Assert.Contains("exceeds the production maximum", oversized.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => CommandArgumentPolicy.EnsureProcessTransportValid(null, "probe"));
        Assert.Throws<ArgumentException>(() => CommandArgumentPolicy.EnsureFormattedProcessTransportValid(null, "probe"));
    }

    private void WriteObservation(Exception? error, CommandResult? result) => output.WriteLine(JsonSerializer.Serialize(new
    {
        exception = error?.GetType().FullName,
        status = result?.Status.ToString(),
        exitCode = result?.ExitCode,
        stdout = result?.StandardOutput,
        stderr = result?.StandardError,
        writesFiles = false
    }));

    private static ProcessRunner Runner() => new(new AgentOptions(), TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), cleanupAdmission: new ProcessCleanupAdmissionGate(1));

    private static (string Executable, string[] Arguments) Canary(string value) => OperatingSystem.IsWindows()
        ? (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
            ["/d", "/c", "echo", value])
        : ("/bin/sh", ["-c", "printf '%s' \"$1\"", "canary", value]);

    // Exercise real dispatch, not executable supply-chain attestation.
    private sealed class FixtureIdentity(string executable) : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string logicalName) =>
            new(logicalName, executable, new string('a', 64), new string('b', 64), 1);
    }
}
