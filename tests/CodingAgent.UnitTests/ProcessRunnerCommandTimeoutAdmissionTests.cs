using System.Diagnostics;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class ProcessRunnerCommandTimeoutAdmissionTests(ITestOutputHelper output) : IDisposable
{
    private const string Rejection = "Command timeout must be within (0, 24h].";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private readonly List<string> fixtureRoots = [];
    private bool testCompleted;
    private static readonly TimeSpan[] Invalid =
    [
        TimeSpan.MinValue, TimeSpan.FromMilliseconds(-2), System.Threading.Timeout.InfiniteTimeSpan,
        TimeSpan.FromTicks(-1), TimeSpan.Zero, TimeSpan.FromDays(1) + TimeSpan.FromTicks(1),
        TimeSpan.FromHours(25), TimeSpan.FromMilliseconds(uint.MaxValue - 1d),
        TimeSpan.FromMilliseconds(uint.MaxValue), TimeSpan.MaxValue
    ];

    public static IEnumerable<object[]> InvalidCases() =>
        from id in Enumerable.Range(0, Invalid.Length)
        from cleanupMode in Enumerable.Range(0, 3)
        from cancelled in new[] { false, true }
        select new object[] { id, cleanupMode, cancelled };

    public static IEnumerable<object[]> DispatchCases() =>
        from id in new[] { 0, 1, 2, 5, 6, 9 }
        from throughHost in new[] { false, true }
        select new object[] { id, throughHost };

    public static IEnumerable<object[]> HealthyCases() =>
        from id in Enumerable.Range(0, 4)
        from throughHost in new[] { false, true }
        select new object[] { id, throughHost };

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public async Task InvalidTimeout_RejectsBeforeStartCancellationAndCleanup(int id, int cleanupMode, bool cancelled)
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        using var occupied = cleanupMode == 2 ? gate.TryAcquire() : null;
        var runner = CreateRunner(gate);
        var invocation = new ProcessInvocation("nonexistent-timeout-admission-child", [], Path.GetTempPath());
        var command = new ShellCommand("git", [], Path.GetTempPath(), Invalid[id]);
        var cleanupCalls = 0;
        Func<CancellationToken, Task>? cleanup = cleanupMode == 0 ? null : _ =>
        {
            Interlocked.Increment(ref cleanupCalls);
            return Task.CompletedTask;
        };
        using var cancellation = new CancellationTokenSource();
        if (cancelled) cancellation.Cancel();
        var result = await runner.RunAsync(invocation, command, cleanup, cancellation.Token).WaitAsync(Bound);
        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Equal(Rejection, result.StandardError);
        Assert.Null(result.ExitCode);
        Assert.Equal(string.Empty, result.StandardOutput);
        Assert.Equal(0, cleanupCalls);
        Assert.Equal(cleanupMode == 2 ? 0 : 1, gate.AvailableSlots);
        testCompleted = true;
    }

    [Theory]
    [MemberData(nameof(DispatchCases))]
    public async Task InvalidTimeout_NeverDispatchesFiniteCanary(int id, bool throughHost)
    {
        var directory = CreateOwnedCanaryDirectory();
        var marker = Path.Combine(directory, "started.txt");
        var (executable, arguments) = CanaryCommand();
        var command = new ShellCommand("git", arguments, directory, Invalid[id]);
        var runner = CreateRunner(new ProcessCleanupAdmissionGate(1));
        CommandResult? result = null;
        Exception? error = null;
        try
        {
            result = await Execute(runner, executable, command, throughHost).WaitAsync(Bound);
        }
        catch (Exception exception)
        {
            error = exception;
        }

        // Old timer validation may throw after dispatch; let only that finite canary publish its marker.
        // Never start a long-running process or kill a process by an unverified PID to demonstrate the gap.
        if (error is ArgumentOutOfRangeException)
        {
            var started = Stopwatch.GetTimestamp();
            while (!File.Exists(marker) && Stopwatch.GetElapsedTime(started) < Bound)
                await Task.Delay(10);
        }
        var dispatched = File.Exists(marker);
        var receipt = Path.Combine(directory, "receipt.json");
        await File.WriteAllTextAsync(receipt, JsonSerializer.Serialize(new
        {
            id,
            throughHost,
            timeoutTicks = Invalid[id].Ticks,
            exceptionType = error?.GetType().Name,
            resultStatus = result?.Status.ToString(),
            dispatched,
            marker,
            finiteChildOnly = true
        }));
        output.WriteLine("Owned canary receipt: " + receipt);
        Assert.True(error is null && result?.Status == CommandExecutionStatus.Rejected && !dispatched,
            $"invalid timeout dispatched={dispatched}; result={result?.Status.ToString() ?? "none"}; exception={error?.GetType().Name ?? "none"}");
        Assert.Equal(Rejection, result!.StandardError);
        Assert.Null(result.ExitCode);
        testCompleted = true;
    }

    [Theory]
    [MemberData(nameof(HealthyCases))]
    public async Task ValidTimeout_PreservesDefaultAndUpperBoundaryDispatch(int id, bool throughHost)
    {
        TimeSpan? timeout = id switch
        {
            0 => null,
            1 => TimeSpan.FromSeconds(5),
            2 => TimeSpan.FromDays(1) - TimeSpan.FromTicks(1),
            3 => TimeSpan.FromDays(1),
            _ => throw new ArgumentOutOfRangeException(nameof(id))
        };
        var directory = CreateOwnedCanaryDirectory();
        var (executable, arguments) = CanaryCommand();
        var command = new ShellCommand("git", arguments, directory, timeout);
        var result = await Execute(CreateRunner(new ProcessCleanupAdmissionGate(1)), executable, command, throughHost)
            .WaitAsync(Bound);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("git", result.FileName);
        Assert.Equal("started", (await File.ReadAllTextAsync(Path.Combine(directory, "started.txt"))).Trim());
        testCompleted = true;
    }

    [Theory]
    [InlineData(1L, false)]
    [InlineData(1L, true)]
    [InlineData(9999L, false)]
    [InlineData(9999L, true)]
    [InlineData(10000L, false)]
    [InlineData(10000L, true)]
    public async Task PositiveSubmillisecondTimeout_IsNotMistakenForInvalid(long ticks, bool cleanupEnabled)
    {
        var invocation = new ProcessInvocation("nonexistent-timeout-admission-child", [], Path.GetTempPath());
        var command = new ShellCommand("git", [], Path.GetTempPath(), TimeSpan.FromTicks(ticks));
        var cleanupCalls = 0;
        Func<CancellationToken, Task>? cleanup = cleanupEnabled ? _ =>
        {
            cleanupCalls++;
            return Task.CompletedTask;
        }
        : null;
        var result = await CreateRunner(new ProcessCleanupAdmissionGate(1))
            .RunAsync(invocation, command, cleanup, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.NotEqual(Rejection, result.StandardError);
        Assert.Equal(0, cleanupCalls);
        testCompleted = true;
    }

    public void Dispose()
    {
        if (!testCompleted) return;
        foreach (var fixtureRoot in fixtureRoots)
        {
            if (Directory.Exists(fixtureRoot)) Directory.Delete(fixtureRoot, recursive: true);
        }
    }

    private static ProcessRunner CreateRunner(ProcessCleanupAdmissionGate gate) =>
        new(new AgentOptions(), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(2), cleanupAdmission: gate);

    private static Task<CommandResult> Execute(ProcessRunner runner, string executable, ShellCommand command, bool throughHost) =>
        throughHost
            ? new HostCommandExecutionBackend(runner, new FixtureIdentity(executable)).ExecuteAsync(command, CancellationToken.None)
            : runner.RunAsync(new ProcessInvocation(executable, command.Arguments, command.WorkingDirectory),
                command, cleanup: null, CancellationToken.None);

    private static (string Executable, string[] Arguments) CanaryCommand() => OperatingSystem.IsWindows()
        ? (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
            ["/d", "/s", "/c", "echo started>started.txt"])
        : ("/bin/sh", ["-c", "printf 'started\n' > started.txt"]);

    private string CreateOwnedCanaryDirectory()
    {
        var root = Path.GetFullPath(Path.GetTempPath());
        var path = Path.GetFullPath(Path.Combine(root, "coding-agent-command-timeout-" + Guid.NewGuid().ToString("N")));
        Assert.Equal(Path.TrimEndingDirectorySeparator(root), Path.GetDirectoryName(path));
        Assert.False(Directory.Exists(path));
        fixtureRoots.Add(path);
        Directory.CreateDirectory(path);
        // Retain owned evidence; never delete/move any caller or preexisting directory.
        return path;
    }

    // This tests actual Host dispatch wiring, not executable supply-chain authentication.
    private sealed class FixtureIdentity(string executable) : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string logicalName) =>
            new(logicalName, executable, new string('a', 64), new string('b', 64), 1);
    }
}
