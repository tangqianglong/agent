using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitStrictUtf8ProcessOutputTests
{
    private static readonly string Repository = RepositoryTestPaths.FindRepositoryRoot();
    private const string Text = "提交 café 🚀 e\u0301 \uFFFD\n\nbody\n";
    private const string Secret = "synthetic-byte-decoder-secret";

    public static IEnumerable<object[]> MalformedCases()
    {
        foreach (var hex in new[] { "80", "C0AF", "EDA080", "F4908080", "E282", "E228A1", "EFBBBF80", "FFFE6100", "FEFF0061", "FFFE000061000000", "0000FEFF00000061" })
        foreach (var stream in new[] { "stdout", "stderr" }) yield return [hex, stream];
    }

    [Theory]
    [MemberData(nameof(MalformedCases))]
    public async Task Host_MalformedUtf8AndEncodingSwitchBomsNeverBecomeSuccessfulEvidence(string hex, string stream)
    {
        var pool = new ErasurePool();
        var producer = new ByteProducer(Convert.FromHexString(hex), stream);
        var forward = new ForwardingRunner(Runner(pool), producer);
        var result = await Host(forward).ExecuteAsync(Command(), CancellationToken.None);
        AssertFailed(result);
        AssertErased(pool, 2);
        Assert.Equal(1, forward.Calls);
    }

    [Theory]
    [InlineData("git", "stdout")]
    [InlineData("git", "stderr")]
    [InlineData("GIT", "stdout")]
    [InlineData("GIT", "stderr")]
    [InlineData("git.exe", "stdout")]
    [InlineData("git.exe", "stderr")]
    [InlineData("GIT.EXE", "stdout")]
    [InlineData("GIT.EXE", "stderr")]
    public async Task Host_VerifiedGitAliasesCannotOptOutThroughCommandEnvironment(string executable, string stream)
    {
        var producer = new ByteProducer([.. Encoding.UTF8.GetBytes(Secret), 0x80], stream);
        var result = await Host(new ForwardingRunner(Runner(), producer)).ExecuteAsync(Command(executable) with
        {
            EnvironmentVariables = new Dictionary<string, string?> { ["RequireUtf8Output"] = "false" }
        }, CancellationToken.None);
        AssertFailed(result);
    }

    public static IEnumerable<object[]> ValidCases()
    {
        foreach (var text in new[] { "", "ascii\r\n", Text, "\uFEFF" + Text, "a\uFEFFb", "\0x\t", "...[truncated]...\n" })
        foreach (var stream in new[] { "stdout", "stderr" }) yield return [text, stream];
    }

    [Theory]
    [MemberData(nameof(ValidCases))]
    public async Task Host_ValidUtf8PreservesEveryScalarAndLiteralBomAtExactRetentionLimit(string text, string stream)
    {
        var pool = new ErasurePool();
        var forward = new ForwardingRunner(Runner(pool, Math.Max(1, text.Length)), new ByteProducer(Encoding.UTF8.GetBytes(text), stream));
        var result = await Host(forward).ExecuteAsync(Command(), CancellationToken.None);
        AssertSuccess(result, stream == "stdout" ? text : "", stream == "stderr" ? text : "");
        AssertErased(pool, 2);
    }

    public static IEnumerable<object[]> BufferCases()
    {
        foreach (var prefix in new[] { 1023, 4095, 8191 })
        foreach (var stream in new[] { "stdout", "stderr" })
        foreach (var invalid in new[] { false, true }) yield return [prefix, stream, invalid];
    }

    [Theory]
    [MemberData(nameof(BufferCases))]
    public async Task Host_MultibufferOutputValidatesFinalBytesWithoutLosingUnicode(int prefix, string stream, bool invalid)
    {
        var text = new string('a', prefix) + Text;
        var bytes = invalid ? new byte[] { 0xF0, 0x9F, 0x9A } : Encoding.UTF8.GetBytes(Text);
        var pool = new ErasurePool();
        var result = await Host(new ForwardingRunner(Runner(pool, text.Length), new ByteProducer(bytes, stream, prefix))).ExecuteAsync(Command(), CancellationToken.None);
        if (invalid) AssertFailed(result);
        else AssertSuccess(result, stream == "stdout" ? text : "", stream == "stderr" ? text : "");
        AssertErased(pool, 2);
    }

    [Theory]
    [InlineData("616263", "abc", "stdout")]
    [InlineData("616263", "abc", "stderr")]
    [InlineData("FFFE6100", "a", "stdout")]
    [InlineData("FFFE6100", "a", "stderr")]
    [InlineData("EFBBBF61", "a", "stdout")]
    [InlineData("EFBBBF61", "a", "stderr")]
    public async Task Host_NonGitKeepsExistingDecoderAndBomBehavior(string hex, string expected, string stream)
    {
        var result = await Host(new ForwardingRunner(Runner(), new ByteProducer(Convert.FromHexString(hex), stream))).ExecuteAsync(Command("dotnet"), CancellationToken.None);
        AssertSuccess(result, stream == "stdout" ? expected : "", stream == "stderr" ? expected : "");
    }

    [Theory]
    [InlineData("stdout", false)]
    [InlineData("stderr", false)]
    [InlineData("stdout", true)]
    [InlineData("stderr", true)]
    public async Task Host_DecodingFailureBeforeEofSettlesOrRemainsIndeterminate(string stream, bool unconfirmed)
    {
        var pool = new ErasurePool();
        var runner = new ProcessRunner(Options(), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5),
            terminationOverride: unconfirmed ? async (process, _) =>
            {
                // Dispose the harmless fixture process, but model absence of confirmation.
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                return false;
            } : null, outputBufferPool: pool);
        var forward = new ForwardingRunner(runner, new ByteProducer([0x80], stream, Sleep: true), addCleanup: true);
        var pending = Host(forward).ExecuteAsync(Command() with { Timeout = TimeSpan.FromSeconds(4) }, CancellationToken.None);
        if (unconfirmed)
        {
            await Assert.ThrowsAsync<CommandProcessOutcomeIndeterminateException>(() => pending);
            Assert.Equal(0, forward.CleanupCalls);
        }
        else
        {
            AssertFailed(await pending);
            Assert.Equal(1, forward.CleanupCalls);
        }
        for (var i = 0; pool.Returned.Count != 2 && i < 100; i++) await Task.Delay(10);
        AssertErased(pool, 2);
    }

    public static IEnumerable<object[]> MessageCases()
    {
        foreach (var reader in new[] { "head", "revision" })
        foreach (var backend in new[] { "Host", "Docker" })
        foreach (var kind in new[] { "unicode", "bad-stdout", "bad-stderr" }) yield return [reader, backend, kind];
    }

    [Theory]
    [MemberData(nameof(MessageCases))]
    public async Task MessageReader_RealPolicyAndHostRoutingRequireFaithfullyDecodedOutput(string reader, string backend, string kind)
    {
        var producer = kind == "unicode" ? new ByteProducer(Encoding.UTF8.GetBytes(Text), "stdout")
            : new ByteProducer([0x80], kind == "bad-stdout" ? "stdout" : "stderr");
        var forward = new ForwardingRunner(Runner(), producer);
        var options = Options();
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [Repository], AllowedExecutables = ["git", "dotnet"] };
        security.CommandCapabilities["dotnet"].RequireIsolation = backend == "Docker";
        Assert.True(AgentCommandCapabilityPolicyContract.IsValid(security));
        if (backend == "Docker") Assert.True(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(security));
        var execution = new AgentExecutionOptions { Backend = backend };
        var routed = new RoutedCommandExecutionBackend(execution, Host(forward), new DockerCommandExecutionBackend(execution, options, security, new NeverDockerRunner()));
        var tool = new GitTool(new ShellTool(security, options, routed));
        var revision = new string('a', 40);
        var message = reader == "head" ? await tool.GetHeadCommitMessageAsync(Repository, CancellationToken.None)
            : await tool.GetCommitMessageAsync(Repository, revision, CancellationToken.None);
        if (kind == "unicode") Assert.Equal(Text.TrimEnd('\n'), message);
        else { Assert.Null(message); AssertFailed(Assert.IsType<CommandResult>(forward.Result)); }
        Assert.Equal(1, forward.Calls);
        var command = Assert.IsType<ShellCommand>(forward.Command);
        Assert.Equal("git", command.FileName);
        Assert.Equal(reader == "head" ? new[] { "log", "-1", "--format=%B" } : new[] { "log", "-1", "--format=%B", revision, "--" }, command.Arguments);
        Assert.True(command.ClearInheritedEnvironment);
        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(7, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(7, true)]
    public async Task Reader_FragmentedUtf8UsesSanitizedIoFailureAndErasesRental(int fragment, bool invalid)
    {
        var pool = new ErasurePool();
        var bytes = invalid ? Encoding.UTF8.GetBytes(Secret).Concat(new byte[] { 0xF0, 0x9F }).ToArray() : Encoding.UTF8.GetBytes(Text);
        using var source = new FragmentedStream(bytes, fragment);
        using var reader = new StreamReader(source, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        if (invalid)
        {
            var error = await Assert.ThrowsAsync<IOException>(() => Runner(pool).ReadBoundedAsync(reader, "stdout", true));
            Assert.Null(error.InnerException);
            Assert.DoesNotContain(Secret, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("F0", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        else Assert.Equal(Text, await Runner(pool).ReadBoundedAsync(reader, "stdout", true));
        AssertErased(pool, 1);
    }

    private static AgentOptions Options(int limit = 65536) => new() { MaxCommandOutputLength = limit, CommandTimeoutSeconds = 15 };
    private static ProcessRunner Runner(ErasurePool? pool = null, int limit = 65536) => new(Options(limit), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), outputBufferPool: pool);
    private static HostCommandExecutionBackend Host(IProcessRunner runner) => new(runner, new ControlledIdentity());
    private static ShellCommand Command(string executable = "git") => new(executable, ["log", "-1", "--format=%B"], Repository, EnvironmentVariables: GitCommandEnvironmentPolicy.CreateEnvironment(), ClearInheritedEnvironment: true);
    private static void AssertSuccess(CommandResult result, string stdout, string stderr)
    {
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(stdout, result.StandardOutput);
        Assert.Equal(stderr, result.StandardError);
    }
    private static void AssertFailed(CommandResult result)
    {
        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.False(result.IsSuccess);
        Assert.Null(result.ExitCode);
        Assert.Equal(string.Empty, result.StandardOutput);
        Assert.Contains("输出读取失败", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, result.StandardError, StringComparison.Ordinal);
        Assert.True(result.StandardError.Length < 256);
    }
    private static void AssertErased(ErasurePool pool, int expected)
    {
        Assert.Equal(expected, pool.Rents);
        Assert.Equal(expected, pool.Returned.Count);
        Assert.All(pool.Returned, buffer => Assert.All(buffer, ch => Assert.Equal('\0', ch)));
    }
    private sealed class ErasurePool : ArrayPool<char>
    {
        private int _rents;
        public int Rents => _rents;
        public ConcurrentBag<char[]> Returned { get; } = [];
        public override char[] Rent(int minimumLength) { Interlocked.Increment(ref _rents); return Enumerable.Repeat('s', minimumLength + 17).ToArray(); }
        public override void Return(char[] array, bool clearArray = false) => Returned.Add(array);
    }
    private sealed class FragmentedStream(byte[] bytes, int fragment) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(buffer.Length, fragment)], cancellationToken);
    }
    private sealed class ControlledIdentity : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string executable) => new(Path.GetFileNameWithoutExtension(executable).ToLowerInvariant(), "controlled-test-dispatch", new string('a', 64), new string('b', 64), 1);
    }
    private sealed class NeverDockerRunner : IProcessRunner
    {
        public Task<CommandResult> RunAsync(ProcessInvocation invocation, ShellCommand logicalCommand, Func<CancellationToken, Task>? cleanup, CancellationToken cancellationToken) => throw new InvalidOperationException("Git must remain on Host.");
    }
    private sealed class ForwardingRunner(IProcessRunner inner, ByteProducer producer, bool addCleanup = false) : IProcessRunner
    {
        public int Calls { get; private set; }
        public int CleanupCalls { get; private set; }
        public CommandResult? Result { get; private set; }
        public ShellCommand? Command { get; private set; }
        public async Task<CommandResult> RunAsync(ProcessInvocation invocation, ShellCommand logicalCommand, Func<CancellationToken, Task>? cleanup, CancellationToken cancellationToken)
        {
            Calls++;
            Command = logicalCommand;
            Result = await inner.RunAsync(producer.Apply(invocation), logicalCommand, addCleanup ? _ => { CleanupCalls++; return Task.CompletedTask; } : cleanup, cancellationToken);
            return Result;
        }
    }
    // Only fixture launch parameters change. A with-expression preserves Host admission flags.
    // Raw bytes bypass Console/PowerShell text encoding so this tests the real pipe decoder.
    private sealed record ByteProducer(byte[] Bytes, string Stream, int Prefix = 0, bool Sleep = false)
    {
        public ProcessInvocation Apply(ProcessInvocation invocation)
        {
            if (OperatingSystem.IsWindows())
            {
                var script = "$s=[Console]::OpenStandard" + (Stream == "stdout" ? "Output" : "Error") + "();" +
                    (Prefix > 0 ? $"$p=[Text.Encoding]::ASCII.GetBytes([string]::new('a',{Prefix}));$s.Write($p,0,$p.Length);" : "") +
                    $"$b=[Convert]::FromBase64String('{Convert.ToBase64String(Bytes)}');$s.Write($b,0,$b.Length);$s.Flush();" +
                    (Sleep ? "Start-Sleep -Seconds 30;" : "") + "exit 0";
                return invocation with { FileName = "powershell.exe", Arguments = ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script], ClearEnvironment = false, EnvironmentVariables = null };
            }
            var octal = string.Concat(Bytes.Select(b => "\\" + Convert.ToString(b, 8).PadLeft(3, '0')));
            var write = (Prefix > 0 ? $"printf '%{Prefix}s' '' | tr ' ' a; " : "") + $"printf '{octal}';";
            var shell = "( " + write + " )" + (Stream == "stderr" ? " >&2" : "") + "; " + (Sleep ? "sleep 30; " : "") + "exit 0";
            return invocation with { FileName = "/bin/sh", Arguments = ["-c", shell], ClearEnvironment = false, EnvironmentVariables = null };
        }
    }
}
