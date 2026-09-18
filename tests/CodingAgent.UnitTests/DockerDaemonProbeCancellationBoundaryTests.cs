using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DockerDaemonProbeCancellationBoundaryTests(ITestOutputHelper output)
{
    private const string DaemonId = "synthetic-daemon-602";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    public static IEnumerable<object[]> TlsCompletions()
    {
        foreach (var status in Enum.GetValues<DockerDaemonTlsPeerIdentityProbeStatus>())
        foreach (var suspended in new[] { false, true })
        foreach (var cancelled in new[] { false, true })
            yield return [(int)status, suspended, cancelled];
    }

    [Theory]
    [MemberData(nameof(TlsCompletions))]
    public async Task TlsCompletion_RechecksCallerBeforeStatusOrCli(int statusValue, bool suspended, bool cancelled)
    {
        using var cancellation = new CancellationTokenSource();
        var status = (DockerDaemonTlsPeerIdentityProbeStatus)statusValue;
        var phase = new Phase<DockerDaemonTlsPeerIdentityProbeResult>(suspended, () =>
        {
            if (cancelled)
                cancellation.Cancel();
            return new(status);
        });
        var runner = new RecordingRunner(_ => Task.FromResult(Success()));
        var probe = CreateProbe(Options(pinned: true), runner, new RecordingPeer(phase.Invoke));

        var operation = probe.ProbeAsync(cancellation.Token);
        await phase.ReleaseAsync();
        await AssertOutcome(operation, cancelled, cancellation.Token, Map(status), "tls", runner);

        Assert.Equal(cancellation.Token, phase.Token);
        Assert.Equal(1, phase.Calls);
        Assert.Equal(!cancelled && status == DockerDaemonTlsPeerIdentityProbeStatus.Verified ? 1 : 0, runner.Calls);
    }

    public static IEnumerable<object[]> CommandCompletions()
    {
        foreach (var status in Enum.GetValues<CommandExecutionStatus>())
        foreach (var suspended in new[] { false, true })
        foreach (var cancelled in new[] { false, true })
            yield return [(int)status, suspended, cancelled];
    }

    [Theory]
    [MemberData(nameof(CommandCompletions))]
    public async Task CommandCompletion_RechecksCallerBeforePublishingStatus(int statusValue, bool suspended, bool cancelled)
    {
        using var cancellation = new CancellationTokenSource();
        var status = (CommandExecutionStatus)statusValue;
        var phase = new Phase<CommandResult>(suspended, () =>
        {
            if (cancelled)
                cancellation.Cancel();
            var result = Success();
            result.Status = status;
            return result;
        });
        var runner = new RecordingRunner(phase.Invoke);
        var probe = CreateProbe(Options(), runner);

        var operation = probe.ProbeAsync(cancellation.Token);
        await phase.ReleaseAsync();
        await AssertOutcome(operation, cancelled, cancellation.Token, Map(status), "command", runner);

        Assert.Equal(cancellation.Token, phase.Token);
        Assert.Equal(1, phase.Calls);
        Assert.Equal(1, runner.Calls);
    }

    public static IEnumerable<object[]> InvocationCompletions()
    {
        foreach (var material in new[] { false, true })
        foreach (var invalid in new[] { false, true })
        foreach (var cancelled in new[] { false, true })
            yield return [material, invalid, cancelled];
    }

    [Theory]
    [MemberData(nameof(InvocationCompletions))]
    public async Task InvocationCompletion_RechecksBeforeCliOrHandledFailure(bool material, bool invalid, bool cancelled)
    {
        using var cancellation = new CancellationTokenSource();
        var options = Options();
        var resolutions = 0;
        void Resolve()
        {
            resolutions++;
            if (cancelled)
                cancellation.Cancel();
            if (invalid)
                throw new InvalidOperationException("synthetic invalid invocation");
        }
        var identity = DockerExecutableIdentityTestFixture.Create(options.DockerExecutable);
        IDockerExecutableIdentityProvider executable = material
            ? new FixedDockerExecutableIdentityProvider(identity)
            : new CallbackDockerExecutableIdentityProvider(_ => { Resolve(); return identity; });
        IDockerClientTlsMaterialIdentityProvider tls = new FixedDockerClientTlsMaterialIdentityProvider(options);
        if (material)
            tls = new CallbackMaterialProvider(tls, Resolve);
        var runner = new RecordingRunner(_ => Task.FromResult(Success()));
        var probe = CreateProbe(options, runner, executable: executable, material: tls);

        await AssertOutcome(probe.ProbeAsync(cancellation.Token), cancelled, cancellation.Token,
            invalid ? DockerDaemonProbeStatus.InvalidConfiguration : DockerDaemonProbeStatus.Verified,
            material ? "material" : "executable", runner);

        Assert.Equal(1, resolutions);
        Assert.Equal(cancelled || invalid ? 0 : 1, runner.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreCancelledCaller_StartsNoDependency(bool pinned)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var options = Options(pinned);
        var executable = new FixedDockerExecutableIdentityProvider();
        var material = new FixedDockerClientTlsMaterialIdentityProvider(options);
        var peer = new RecordingPeer(_ => Task.FromResult(new DockerDaemonTlsPeerIdentityProbeResult(
            DockerDaemonTlsPeerIdentityProbeStatus.Verified)));
        var runner = new RecordingRunner(_ => Task.FromResult(Success()));
        var probe = CreateProbe(options, runner, peer, executable, material);

        await AssertOutcome(probe.ProbeAsync(cancellation.Token), true, cancellation.Token,
            DockerDaemonProbeStatus.Verified, "entry", runner);

        Assert.Equal(0, peer.Calls);
        Assert.Equal(0, executable.ResolveCalls);
        Assert.Equal(0, material.ResolveSnapshotCalls);
        Assert.Equal(0, runner.Calls);
    }

    public static IEnumerable<object[]> DependencyFaults()
    {
        foreach (var peer in new[] { false, true })
        foreach (var suspended in new[] { false, true })
        foreach (var cancelled in new[] { false, true })
            yield return [peer, suspended, cancelled];
    }

    [Theory]
    [MemberData(nameof(DependencyFaults))]
    public async Task DependencyFault_PreservesOriginalException(bool peer, bool suspended, bool cancelled)
    {
        using var cancellation = new CancellationTokenSource();
        var failure = new IOException("synthetic dependency fault");
        var phase = new Phase<bool>(suspended, () =>
        {
            if (cancelled)
                cancellation.Cancel();
            throw failure;
        });
        var runner = new RecordingRunner(async token =>
        {
            if (!peer)
                await phase.Invoke(token);
            return Success();
        });
        var tls = new RecordingPeer(async token =>
        {
            if (peer)
                await phase.Invoke(token);
            return new(DockerDaemonTlsPeerIdentityProbeStatus.Verified);
        });
        var probe = CreateProbe(Options(pinned: peer), runner, tls);

        var operation = probe.ProbeAsync(cancellation.Token);
        await phase.ReleaseAsync();
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => operation.WaitAsync(Deadline)));
        Assert.Equal(cancellation.Token, phase.Token);
        Assert.Equal(1, phase.Calls);
        Assert.Equal(peer ? 0 : 1, runner.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignCancellation_IsNotRewrittenAsCallerCancellation(bool peer)
    {
        using var caller = new CancellationTokenSource();
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        var failure = new OperationCanceledException("synthetic foreign cancellation", foreign.Token);
        var runner = new RecordingRunner(_ => Task.FromException<CommandResult>(failure));
        var tls = new RecordingPeer(_ => Task.FromException<DockerDaemonTlsPeerIdentityProbeResult>(failure));
        var probe = CreateProbe(Options(pinned: peer), runner, tls);

        var observed = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.ProbeAsync(caller.Token));
        Assert.Same(failure, observed);
        Assert.Equal(foreign.Token, observed.CancellationToken);
        Assert.False(caller.IsCancellationRequested);
        Assert.Equal(peer ? 0 : 1, runner.Calls);
    }

    private async Task AssertOutcome(Task<DockerDaemonProbeResult> operation, bool cancelled,
        CancellationToken token, DockerDaemonProbeStatus expected, string boundary, RecordingRunner runner)
    {
        DockerDaemonProbeResult? result = null;
        var failure = await Record.ExceptionAsync(async () => result = await operation.WaitAsync(Deadline));
        output.WriteLine($"BOUNDARY={boundary}; cancelled={cancelled}; cliCalls={runner.Calls}; result={result?.Status}; exception={failure?.GetType().Name}");
        if (cancelled)
        {
            var cancellation = Assert.IsAssignableFrom<OperationCanceledException>(failure);
            Assert.Equal(token, cancellation.CancellationToken);
            Assert.Null(result);
        }
        else
        {
            Assert.Null(failure);
            Assert.Equal(expected, Assert.IsType<DockerDaemonProbeResult>(result).Status);
        }
    }

    private static DockerDaemonProbe CreateProbe(AgentExecutionOptions options, RecordingRunner runner,
        RecordingPeer? peer = null, IDockerExecutableIdentityProvider? executable = null,
        IDockerClientTlsMaterialIdentityProvider? material = null) => new(options, runner,
            executable ?? new FixedDockerExecutableIdentityProvider(DockerExecutableIdentityTestFixture.Create(options.DockerExecutable)),
            material ?? new FixedDockerClientTlsMaterialIdentityProvider(options), peer);

    private static AgentExecutionOptions Options(bool pinned = false) => new()
    {
        Backend = "Docker",
        DockerExecutable = "/usr/local/bin/docker",
        DockerHost = "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376",
        DockerTlsCaCertificatePath = "/var/run/secrets/coding-agent/docker-client/ca.pem",
        DockerTlsClientCertificatePath = "/var/run/secrets/coding-agent/docker-client/cert.pem",
        DockerTlsClientKeyPath = "/var/run/secrets/coding-agent/docker-client/key.pem",
        DockerCliConfigDirectory = "/opt/coding-agent/docker-cli-empty",
        DockerExpectedDaemonId = DaemonId,
        DockerExpectedServerLeafCertificateSha256 = pinned ? new string('e', 64) : string.Empty,
        DockerExpectedServerPublicKeySpkiSha256 = pinned ? new string('f', 64) : string.Empty,
        DockerProbeTimeoutSeconds = 3
    };

    private static CommandResult Success() => new()
    {
        Status = CommandExecutionStatus.Succeeded, ExitCode = 0,
        StandardOutput = JsonSerializer.Serialize(new
        {
            ID = DaemonId, MemoryLimit = true, SwapLimit = true,
            CpuCfsPeriod = true, CpuCfsQuota = true, PidsLimit = true
        })
    };

    private static DockerDaemonProbeStatus Map(DockerDaemonTlsPeerIdentityProbeStatus status) => status switch
    {
        DockerDaemonTlsPeerIdentityProbeStatus.Verified => DockerDaemonProbeStatus.Verified,
        DockerDaemonTlsPeerIdentityProbeStatus.VerificationFailed => DockerDaemonProbeStatus.TlsPeerVerificationFailed,
        DockerDaemonTlsPeerIdentityProbeStatus.TimedOut => DockerDaemonProbeStatus.TimedOut,
        DockerDaemonTlsPeerIdentityProbeStatus.InvalidConfiguration => DockerDaemonProbeStatus.InvalidConfiguration,
        _ => DockerDaemonProbeStatus.Unavailable
    };

    private static DockerDaemonProbeStatus Map(CommandExecutionStatus status) => status switch
    {
        CommandExecutionStatus.Succeeded => DockerDaemonProbeStatus.Verified,
        CommandExecutionStatus.TimedOut => DockerDaemonProbeStatus.TimedOut,
        _ => DockerDaemonProbeStatus.Unavailable
    };

    private sealed class Phase<T>(bool suspended, Func<T> completion)
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public CancellationToken Token { get; private set; }

        public async Task<T> Invoke(CancellationToken token)
        {
            Calls++;
            Token = token;
            _started.TrySetResult();
            if (suspended)
                await _release.Task.ConfigureAwait(false);
            return completion();
        }

        public async Task ReleaseAsync()
        {
            await _started.Task.WaitAsync(Deadline);
            _release.TrySetResult();
        }
    }

    private sealed class RecordingRunner(Func<CancellationToken, Task<CommandResult>> run) : IProcessRunner
    {
        public int Calls { get; private set; }
        public Task<CommandResult> RunAsync(ProcessInvocation invocation, ShellCommand logicalCommand,
            Func<CancellationToken, Task>? cleanup, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Null(cleanup);
            return run(cancellationToken);
        }
    }

    private sealed class RecordingPeer(Func<CancellationToken, Task<DockerDaemonTlsPeerIdentityProbeResult>> run)
        : IDockerDaemonTlsPeerIdentityProbe
    {
        public int Calls { get; private set; }
        public Task<DockerDaemonTlsPeerIdentityProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return run(cancellationToken);
        }
    }

    private sealed class CallbackMaterialProvider(IDockerClientTlsMaterialIdentityProvider inner, Action callback)
        : IDockerClientTlsMaterialIdentityProvider
    {
        public DockerClientTlsMaterialIdentity ResolveAndVerify() { callback(); return inner.ResolveAndVerify(); }
        public DockerClientTlsMaterialSnapshot ResolveSnapshotAndVerify() { callback(); return inner.ResolveSnapshotAndVerify(); }
    }
}
