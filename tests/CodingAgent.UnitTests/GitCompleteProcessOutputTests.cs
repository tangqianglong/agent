using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitCompleteProcessOutputTests
{
    private static readonly string Repository = RepositoryTestPaths.FindRepositoryRoot();
    private static readonly string Revision = new('a', 40);

    public static IEnumerable<object[]> RetentionBoundaries()
    {
        foreach (var executable in new[] { "git", "GIT", "git.exe", "GIT.EXE", "dotnet" })
        foreach (var stream in new[] { "stdout", "stderr" })
        foreach (var limit in new[] { 1, 32, 4096 })
            yield return [executable, stream, limit];
    }

    [Theory]
    [MemberData(nameof(RetentionBoundaries))]
    public async Task Host_OneCharacterOverflowRejectsGitButPreservesNonGitExcerpts(string executable, string stream, int limit)
    {
        var payload = new string('x', limit + 1);
        Assert.True(payload.Length < limit * ProcessRunner.MaximumOutputReadMultiplier);
        var pool = new ErasurePool();
        var options = Options(limit);
        var forward = new ForwardingRunner(Runner(options, pool), new Producer(
            stream == "stdout" ? payload : "", stream == "stderr" ? payload : ""));
        var host = new HostCommandExecutionBackend(forward, new ControlledIdentity());

        var result = await host.ExecuteAsync(Command(executable), CancellationToken.None);

        if (executable == "dotnet")
        {
            Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(BoundedText.TruncateMiddle(payload, limit), stream == "stdout" ? result.StandardOutput : result.StandardError);
        }
        else AssertIncomplete(result);
        Assert.Equal(1, forward.Calls);
        AssertErased(pool);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("spaces")]
    [InlineData("unicode")]
    [InlineData("literal-marker")]
    [InlineData("both-exact")]
    public async Task Host_CompleteStreamsAtIndependentExactLimitsRemainUnchanged(string kind)
    {
        var text = Content(kind);
        var pool = new ErasurePool();
        var forward = new ForwardingRunner(Runner(Options(Math.Max(1, text.Length)), pool), new Producer(text, text));
        var result = await new HostCommandExecutionBackend(forward, new ControlledIdentity()).ExecuteAsync(Command(), CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(text, result.StandardOutput);
        Assert.Equal(text, result.StandardError);
        AssertErased(pool);
    }

    public static IEnumerable<object[]> MessageCases()
    {
        foreach (var reader in new[] { "head", "revision" })
        foreach (var backend in new[] { "Host", "Docker" })
        foreach (var kind in new[] { "tiny-overflow", "trailer-overflow", "plain-overflow", "empty", "unicode", "literal-marker" })
            yield return [reader, backend, kind];
    }

    [Theory]
    [MemberData(nameof(MessageCases))]
    public async Task MessageReader_RealPolicyAndRoutedHostNeverAdmitSuccessfulExcerpt(string reader, string backend, string kind)
    {
        var overflow = kind.EndsWith("overflow", StringComparison.Ordinal);
        var payload = kind switch
        {
            "tiny-overflow" => "ab",
            "plain-overflow" => new string('x', 33),
            "trailer-overflow" => "subject\n" + new string('x', 160) + "\nCoding-Agent-Run-Attempt: 12345678123412341234123456789abc\n",
            _ => Content(kind)
        };
        var limit = kind switch { "tiny-overflow" => 1, "plain-overflow" => 32, "trailer-overflow" => 160, _ => Math.Max(1, payload.Length) };
        Assert.True(payload.Length <= limit * ProcessRunner.MaximumOutputReadMultiplier);
        var forward = new ForwardingRunner(new ProcessRunner(Options(limit)), new Producer(payload, ""));
        var tool = Tool(forward, new ControlledIdentity(), limit, backend);

        var message = await ReadMessage(tool, reader, Revision);

        if (overflow)
        {
            Assert.Null(message);
            AssertIncomplete(Assert.IsType<CommandResult>(forward.Result));
        }
        else Assert.Equal(Normalize(payload), message);
        AssertQuery(forward, reader, Revision);
    }

    [Theory]
    [InlineData("stdout")]
    [InlineData("stderr")]
    public async Task Host_OverflowBeforeEofTerminatesDrainsAndCleansUp(string stream)
    {
        var pool = new ErasurePool();
        var forward = new ForwardingRunner(Runner(Options(32), pool), new Producer(
            stream == "stdout" ? new string('x', 33) : "", stream == "stderr" ? new string('x', 33) : "", Sleep: true), addCleanup: true);
        var result = await new HostCommandExecutionBackend(forward, new ControlledIdentity()).ExecuteAsync(
            Command() with { Timeout = TimeSpan.FromSeconds(4) }, CancellationToken.None);

        // The producer flushes then sleeps for30s. Failed (not TimedOut) proves read failure
        // triggered the real termination/drain path before process completion.
        AssertIncomplete(result);
        Assert.Equal(1, forward.CleanupCalls);
        AssertErased(pool);
    }

    [Fact]
    public async Task Host_OverflowDoesNotExposePayloadInFailureDiagnostic()
    {
        const string secret = "synthetic-output-secret-not-a-real-credential";
        var forward = new ForwardingRunner(new ProcessRunner(Options(8)), new Producer(secret, secret));
        var result = await new HostCommandExecutionBackend(forward, new ControlledIdentity()).ExecuteAsync(Command(), CancellationToken.None);
        AssertIncomplete(result);
        Assert.DoesNotContain(secret, result.StandardError, StringComparison.Ordinal);
        Assert.True(result.StandardError.Length < 256);
    }

    [Fact]
    public async Task Host_CommandCannotOptOutAndRunnerLimitRemainsFrozen()
    {
        var options = Options(32);
        var forward = new ForwardingRunner(new ProcessRunner(options), new Producer(new string('x', 33), ""));
        options.MaxCommandOutputLength = 1024;
        var result = await new HostCommandExecutionBackend(forward, new ControlledIdentity()).ExecuteAsync(
            Command() with { EnvironmentVariables = new Dictionary<string, string?> { ["RequireCompleteOutput"] = "false" } }, CancellationToken.None);
        AssertIncomplete(result);
    }

    [Fact]
    public async Task Host_PreCancelledCommandDoesNotRentOrStartProducer()
    {
        var pool = new ErasurePool();
        var forward = new ForwardingRunner(Runner(Options(32), pool), new Producer("ab", ""));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var result = await new HostCommandExecutionBackend(forward, new ControlledIdentity()).ExecuteAsync(Command(), cancelled.Token);
        Assert.Equal(CommandExecutionStatus.Cancelled, result.Status);
        Assert.Empty(pool.Returned);
        Assert.Equal(0, pool.Rents);
    }

    [Theory]
    [InlineData("head", "Host", false)]
    [InlineData("head", "Host", true)]
    [InlineData("head", "Docker", false)]
    [InlineData("head", "Docker", true)]
    [InlineData("revision", "Host", false)]
    [InlineData("revision", "Host", true)]
    [InlineData("revision", "Docker", false)]
    [InlineData("revision", "Docker", true)]
    public async Task MessageReader_NativeExistingRepositoryCompleteOrOversized(string reader, string backend, bool overflow)
    {
        // Readonly controls use the actual verified executable and existing checkout.
        // No source snapshot, Git object/ref/config/index write, or new repository fixture.
        var identity = new HostExecutableIdentityProvider(new AgentExecutionOptions());
        var control = new HostCommandExecutionBackend(new ProcessRunner(Options(65536)), identity);
        var objectId = await control.ExecuteAsync(Command() with { Arguments = ["rev-parse", "HEAD"] }, CancellationToken.None);
        AssertNativeSuccess(objectId);
        var revision = objectId.StandardOutput.TrimEnd('\r', '\n');
        Assert.Matches("^[0-9a-f]{40}([0-9a-f]{24})?$", revision);
        var independent = await control.ExecuteAsync(Command() with { Arguments = ["show", "-s", "--format=%B", revision, "--"] }, CancellationToken.None);
        AssertNativeSuccess(independent);
        var length = independent.StandardOutput.Length;
        Assert.True(length > 2, "Native fixture message must exercise a nonempty retention boundary.");
        var limit = overflow ? (length + 1) / 2 : length;
        Assert.True(length <= limit * ProcessRunner.MaximumOutputReadMultiplier);
        if (overflow) Assert.True(length > limit);
        var forward = new ForwardingRunner(new ProcessRunner(Options(limit)));

        var message = await ReadMessage(Tool(forward, identity, limit, backend), reader, revision);

        if (overflow)
        {
            Assert.Null(message);
            AssertIncomplete(Assert.IsType<CommandResult>(forward.Result));
        }
        else
        {
            Assert.Equal(Normalize(independent.StandardOutput), message);
            AssertNativeSuccess(Assert.IsType<CommandResult>(forward.Result));
        }
        AssertQuery(forward, reader, revision);
    }

    private static string Content(string kind) => kind switch
    {
        "empty" => "", "spaces" => " \t ", "unicode" => Console.OutputEncoding.GetString(Console.OutputEncoding.GetBytes("提交 café 🚀\n\nbody\n")),
        "literal-marker" => "subject\n...[truncated]...\nbody\n", "both-exact" => new string('x', 32),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');
    private static AgentOptions Options(int limit) => new() { MaxCommandOutputLength = limit, CommandTimeoutSeconds = 15 };
    private static ProcessRunner Runner(AgentOptions options, ErasurePool pool) => new(options,
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), outputBufferPool: pool);
    private static ShellCommand Command(string executable = "git") => new(executable, ["log", "-1", "--format=%B"], Repository,
        EnvironmentVariables: GitCommandEnvironmentPolicy.CreateEnvironment(), ClearInheritedEnvironment: true);

    private static GitTool Tool(IProcessRunner runner, IHostExecutableIdentityProvider identity, int limit, string backend)
    {
        var options = Options(limit);
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [Repository], AllowedExecutables = ["git", "dotnet"] };
        security.CommandCapabilities["dotnet"].RequireIsolation = backend == "Docker";
        Assert.True(AgentCommandCapabilityPolicyContract.IsValid(security));
        if (backend == "Docker") Assert.True(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(security));
        var execution = new AgentExecutionOptions { Backend = backend };
        var routed = new RoutedCommandExecutionBackend(execution, new HostCommandExecutionBackend(runner, identity),
            new DockerCommandExecutionBackend(execution, options, security, new NeverDockerRunner()));
        return new GitTool(new ShellTool(security, options, routed));
    }

    private static Task<string?> ReadMessage(GitTool tool, string reader, string revision) => reader == "head"
        ? tool.GetHeadCommitMessageAsync(Repository, CancellationToken.None)
        : tool.GetCommitMessageAsync(Repository, revision, CancellationToken.None);

    private static void AssertQuery(ForwardingRunner runner, string reader, string revision)
    {
        Assert.Equal(1, runner.Calls);
        var command = Assert.IsType<ShellCommand>(runner.Command);
        Assert.Equal("git", command.FileName);
        Assert.Equal(reader == "head" ? new[] { "log", "-1", "--format=%B" } : new[] { "log", "-1", "--format=%B", revision, "--" }, command.Arguments);
        Assert.Equal(Path.GetFullPath(Repository), command.WorkingDirectory);
        Assert.True(command.ClearInheritedEnvironment);
        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
    }

    private static void AssertIncomplete(CommandResult result)
    {
        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.False(result.IsSuccess);
        Assert.Null(result.ExitCode);
        Assert.Equal(string.Empty, result.StandardOutput);
        Assert.Contains("输出读取失败", result.StandardError, StringComparison.Ordinal);
    }

    private static void AssertNativeSuccess(CommandResult result)
    {
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
    }

    private static void AssertErased(ErasurePool pool)
    {
        Assert.Equal(2, pool.Rents);
        Assert.Equal(2, pool.Returned.Count);
        Assert.All(pool.Returned, buffer => Assert.All(buffer, ch => Assert.Equal('\0', ch)));
    }

    private sealed class ErasurePool : ArrayPool<char>
    {
        private int _rents;
        public int Rents => _rents;
        public ConcurrentBag<char[]> Returned { get; } = [];
        public override char[] Rent(int minimumLength)
        {
            Interlocked.Increment(ref _rents);
            return Enumerable.Repeat('s', minimumLength + 17).ToArray();
        }
        public override void Return(char[] array, bool clearArray = false) => Returned.Add(array);
    }

    private sealed class ControlledIdentity : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string executable) => new(
            Path.GetFileNameWithoutExtension(executable).ToLowerInvariant(), "controlled-test-dispatch",
            new string('a', 64), new string('b', 64), 1);
    }

    private sealed class NeverDockerRunner : IProcessRunner
    {
        public Task<CommandResult> RunAsync(ProcessInvocation invocation, ShellCommand logicalCommand,
            Func<CancellationToken, Task>? cleanup, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Git must stay on Host even when Docker is configured.");
    }

    // This test-only adapter substitutes a harmless output producer, not the evidence or result.
    // A with-expression preserves every invocation contract field from the real Host backend.
    private sealed class ForwardingRunner(IProcessRunner inner, Producer? producer = null, bool addCleanup = false) : IProcessRunner
    {
        public int Calls { get; private set; }
        public int CleanupCalls { get; private set; }
        public ShellCommand? Command { get; private set; }
        public CommandResult? Result { get; private set; }
        public async Task<CommandResult> RunAsync(ProcessInvocation invocation, ShellCommand logicalCommand,
            Func<CancellationToken, Task>? cleanup, CancellationToken cancellationToken)
        {
            Calls++;
            Command = logicalCommand;
            if (producer is not null) invocation = producer.Apply(invocation);
            Result = await inner.RunAsync(invocation, logicalCommand, addCleanup ? _ =>
            {
                CleanupCalls++;
                return Task.CompletedTask;
            } : cleanup, cancellationToken);
            return Result;
        }
    }

    private sealed record Producer(string Stdout, string Stderr, bool Sleep = false)
    {
        public ProcessInvocation Apply(ProcessInvocation invocation)
        {
            // Only synthetic test data is interpolated; Windows encodes it as Base64.
            if (OperatingSystem.IsWindows())
            {
                static string Expression(string s) => s.Length > 64 && s.All(ch => ch == 'x')
                    ? $"[string]::new('x', {s.Length})"
                    : $"[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{Convert.ToBase64String(Encoding.UTF8.GetBytes(s))}'))";
                var script = $"[Console]::OutputEncoding = [Text.Encoding]::GetEncoding({Console.OutputEncoding.CodePage});" +
                    $"[Console]::Out.Write({Expression(Stdout)});" +
                    $"[Console]::Error.Write({Expression(Stderr)});" +
                    "[Console]::Out.Flush();[Console]::Error.Flush();" + (Sleep ? "Start-Sleep -Seconds 30;" : "") + "exit 0";
                return invocation with { FileName = "powershell.exe", Arguments = ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script], ClearEnvironment = false, EnvironmentVariables = null };
            }
            static string Quoted(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
            static string Print(string s) => s.Length > 64 && s.All(ch => ch == 'x')
                ? $"printf '%{s.Length}s' '' | tr ' ' x"
                : $"printf '%s' {Quoted(s)}";
            var shell = $"{Print(Stdout)}; ( {Print(Stderr)} ) >&2; " + (Sleep ? "sleep 30; " : "") + "exit 0";
            return invocation with { FileName = "/bin/sh", Arguments = ["-c", shell], ClearEnvironment = false, EnvironmentVariables = null };
        }
    }
}
