using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DockerDaemonProbeTests
{
    [Fact]
    public async Task ProbeAsync_ExactIdentityMatchIsVerifiedAndUsesBoundedInfoCommand()
    {
        const string daemonId = "01234567-89ab-cdef-0123-456789abcdef";
        var runner = new RecordingProcessRunner(Success(SupportedInfo(daemonId)));
        var options = ValidOptions(daemonId);
        var probe = CreateProbe(options, runner);

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.Verified, result.Status);
        var invocation = Assert.IsType<ProcessInvocation>(runner.Invocation);
        Assert.Equal(options.DockerExecutable, invocation.FileName);
        Assert.True(invocation.ClearEnvironment);
        Assert.Null(invocation.EnvironmentVariables);
        Assert.Equal(
            [
                "--config", options.DockerCliConfigDirectory,
                "--host", options.DockerHost,
                "--tlsverify",
                "--tlscacert", options.DockerTlsCaCertificatePath,
                "--tlscert", options.DockerTlsClientCertificatePath,
                "--tlskey", options.DockerTlsClientKeyPath
            ],
            invocation.Arguments.Take(DockerClientInvocationPolicy.ExplicitGlobalArgumentCount));
        Assert.Equal(
            DockerDaemonProbe.ProbeArguments,
            invocation.Arguments.Skip(DockerClientInvocationPolicy.ExplicitGlobalArgumentCount));
        Assert.Equal(TimeSpan.FromSeconds(options.DockerProbeTimeoutSeconds), runner.LogicalCommand?.Timeout);
        Assert.Null(runner.Cleanup);
    }

    [Fact]
    public async Task ProbeAsync_VerifiedTlsPeerRunsBeforeDockerCli()
    {
        const string daemonId = "01234567-89ab-cdef-0123-456789abcdef";
        var peerProbe = new RecordingTlsPeerProbe(DockerDaemonTlsPeerIdentityProbeStatus.Verified);
        var runner = new RecordingProcessRunner(
            Success(SupportedInfo(daemonId)),
            () => Assert.Equal(1, peerProbe.CallCount));
        var probe = CreateProbe(
            ValidOptions(daemonId, pinnedPeerIdentity: true),
            runner,
            tlsPeerIdentityProbe: peerProbe);

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.Verified, result.Status);
        Assert.Equal(1, peerProbe.CallCount);
        Assert.NotNull(runner.Invocation);
    }

    [Theory]
    [InlineData(1, DockerDaemonProbeStatus.TlsPeerVerificationFailed)]
    [InlineData(2, DockerDaemonProbeStatus.Unavailable)]
    [InlineData(3, DockerDaemonProbeStatus.TimedOut)]
    [InlineData(4, DockerDaemonProbeStatus.InvalidConfiguration)]
    public async Task ProbeAsync_TlsPeerFailureMapsStatusAndNeverInvokesDockerCli(
        int peerStatusValue,
        DockerDaemonProbeStatus expectedStatus)
    {
        var runner = new RecordingProcessRunner(Success(SupportedInfo("expected-daemon")));
        var peerProbe = new RecordingTlsPeerProbe(
            (DockerDaemonTlsPeerIdentityProbeStatus)peerStatusValue);
        var probe = CreateProbe(
            ValidOptions("expected-daemon", pinnedPeerIdentity: true),
            runner,
            tlsPeerIdentityProbe: peerProbe);

        var result = await probe.ProbeAsync();

        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(1, peerProbe.CallCount);
        Assert.Null(runner.Invocation);
    }

    [Fact]
    public async Task ProbeAsync_CallerCancellationDuringTlsPeerVerificationPropagatesWithoutDockerCli()
    {
        var runner = new RecordingProcessRunner(Success(SupportedInfo("expected-daemon")));
        var peerProbe = new CancellationAwareTlsPeerProbe();
        var probe = CreateProbe(
            ValidOptions("expected-daemon", pinnedPeerIdentity: true),
            runner,
            tlsPeerIdentityProbe: peerProbe);
        using var cancellation = new CancellationTokenSource();
        var probeTask = probe.ProbeAsync(cancellation.Token);
        await peerProbe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probeTask);
        Assert.Null(runner.Invocation);
    }

    [Fact]
    public async Task ProbeAsync_ExecutableIdentityVerificationFailureDoesNotInvokeDockerCli()
    {
        var runner = new RecordingProcessRunner(Success(SupportedInfo("expected-daemon")));
        var provider = new FixedDockerExecutableIdentityProvider(
            failure: new InvalidOperationException("Docker executable identity verification failed."));
        var probe = CreateProbe(ValidOptions("expected-daemon"), runner, provider);

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.InvalidConfiguration, result.Status);
        Assert.Null(runner.Invocation);
        Assert.Equal(1, provider.ResolveCalls);
    }
    [Fact]
    public async Task ProbeAsync_DifferentIdentityFailsClosedWithoutReturningEitherIdentity()
    {
        var runner = new RecordingProcessRunner(Success(SupportedInfo("actual-daemon")));
        var probe = CreateProbe(ValidOptions("expected-daemon"), runner);

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.IdentityMismatch, result.Status);
        Assert.DoesNotContain("actual", result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("expected", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeAsync_ReachableDaemonWithoutPinnedIdentityIsUnverified()
    {
        var runner = new RecordingProcessRunner(Success(SupportedInfo("daemon-a")));
        var options = ValidOptions(string.Empty);
        var probe = CreateProbe(options, runner);

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.Unverified, result.Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData("null")]
    [InlineData("\"line\\nbreak\"")]
    public async Task ProbeAsync_MalformedOrUnsafeIdentityResponseFailsClosed(string output)
    {
        var runner = new RecordingProcessRunner(Success(output));
        var probe = CreateProbe(ValidOptions("expected-daemon"), runner);

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.InvalidResponse, result.Status);
    }

    [Fact]
    public async Task ProbeAsync_ExitZeroWithStderrFailsClosed()
    {
        var commandResult = Success(SupportedInfo("expected-daemon"));
        commandResult.StandardError = "daemon API warning";
        var runner = new RecordingProcessRunner(commandResult);
        var probe = CreateProbe(ValidOptions("expected-daemon"), runner);

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.Unavailable, result.Status);
    }

    [Fact]
    public async Task ProbeAsync_OversizedStdoutFailsBeforeJsonParsing()
    {
        var runner = new RecordingProcessRunner(Success(new string('x', DockerDaemonProbe.MaximumProbeOutputLength + 1)));
        var probe = CreateProbe(ValidOptions("expected-daemon"), runner);

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.InvalidResponse, result.Status);
    }

    [Theory]
    [InlineData(CommandExecutionStatus.Failed, DockerDaemonProbeStatus.Unavailable)]
    [InlineData(CommandExecutionStatus.Rejected, DockerDaemonProbeStatus.Unavailable)]
    [InlineData(CommandExecutionStatus.TimedOut, DockerDaemonProbeStatus.TimedOut)]
    [InlineData(CommandExecutionStatus.Cancelled, DockerDaemonProbeStatus.Unavailable)]
    public async Task ProbeAsync_CommandFailureIsMappedToBoundedStatus(
        CommandExecutionStatus commandStatus,
        DockerDaemonProbeStatus expectedStatus)
    {
        var runner = new RecordingProcessRunner(new CommandResult
        {
            Status = commandStatus,
            StandardError = "secret transport diagnostic"
        });
        var probe = CreateProbe(ValidOptions("expected-daemon"), runner);

        var result = await probe.ProbeAsync();

        Assert.Equal(expectedStatus, result.Status);
        Assert.DoesNotContain("secret", result.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "expected-daemon")]
    [InlineData(61, "expected-daemon")]
    [InlineData(3, "contains\tcontrol")]
    public async Task ProbeAsync_InvalidConfigurationFailsBeforeDockerCli(
        int timeoutSeconds,
        string expectedDaemonId)
    {
        var runner = new RecordingProcessRunner(Success(SupportedInfo("expected-daemon")));
        var probe = CreateProbe(ValidOptions(expectedDaemonId, timeoutSeconds), runner);

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.InvalidConfiguration, result.Status);
        Assert.Null(runner.Invocation);
    }

    [Fact]
    public async Task ProbeAsync_PartialExplicitClientProfileFailsBeforeDockerCli()
    {
        var runner = new RecordingProcessRunner(Success(SupportedInfo("expected-daemon")));
        var options = new AgentExecutionOptions
        {
            Backend = "Docker",
            DockerExecutable = "/usr/local/bin/docker",
            DockerHost = "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376",
            DockerTlsCaCertificatePath = "/var/run/secrets/coding-agent/docker-client/ca.pem",
            DockerTlsClientCertificatePath = "/var/run/secrets/coding-agent/docker-client/cert.pem",
            DockerTlsClientKeyPath = string.Empty,
            DockerCliConfigDirectory = "/opt/coding-agent/docker-cli-empty",
            DockerExpectedDaemonId = "expected-daemon",
            DockerProbeTimeoutSeconds = 3
        };
        var probe = CreateProbe(options, runner);

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.InvalidConfiguration, result.Status);
        Assert.Null(runner.Invocation);
    }

    [Fact]
    public async Task ProbeAsync_PropagatesCallerCancellation()
    {
        var runner = new RecordingProcessRunner(new CommandResult
        {
            Status = CommandExecutionStatus.Cancelled
        });
        var probe = CreateProbe(ValidOptions("expected-daemon"), runner);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => probe.ProbeAsync(cancellation.Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("line\nbreak")]
    [InlineData("identity\0suffix")]
    public async Task ProbeAsync_UnsafeIdentityInsideCapabilityResponseFailsClosed(string daemonId)
    {
        var runner = new RecordingProcessRunner(Success(SupportedInfo(daemonId)));
        var result = await CreateProbe(ValidOptions("expected-daemon"), runner).ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.InvalidResponse, result.Status);
    }

    [Fact]
    public async Task ProbeAsync_OverlongIdentityInsideCapabilityResponseFailsClosed()
    {
        var daemonId = new string('a', AgentExecutionOptions.MaximumDockerDaemonIdLength + 1);
        var runner = new RecordingProcessRunner(Success(SupportedInfo(daemonId)));
        var result = await CreateProbe(ValidOptions("expected-daemon"), runner).ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.InvalidResponse, result.Status);
    }

    [Fact]
    public async Task ProbeAsync_UnpinnedIdentityDoesNotBypassResourceRequirements()
    {
        var response = SupportedInfo("daemon-a").Replace("\"MemoryLimit\":true", "\"MemoryLimit\":false", StringComparison.Ordinal);
        var runner = new RecordingProcessRunner(Success(response));
        var result = await CreateProbe(ValidOptions(string.Empty), runner).ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.UnsupportedResourceLimits, result.Status);
    }

    public static IEnumerable<object[]> UnsupportedResourceResponses()
    {
        foreach (var field in new[] { "MemoryLimit", "SwapLimit", "CpuCfsPeriod", "CpuCfsQuota", "PidsLimit" })
        foreach (var mutation in new[] { "false", "missing", "null", "string", "number", "duplicate" })
            yield return [field, mutation];
    }

    [Theory]
    [MemberData(nameof(UnsupportedResourceResponses))]
    public async Task ProbeAsync_RejectsUnsupportedOrAmbiguousResourceEvidence(string field, string mutation)
    {
        const string daemonId = "resource-admission-daemon";
        var values = new Dictionary<string, object?>
        {
            ["ID"] = daemonId,
            ["MemoryLimit"] = true,
            ["SwapLimit"] = true,
            ["CpuCfsPeriod"] = true,
            ["CpuCfsQuota"] = true,
            ["PidsLimit"] = true
        };
        if (mutation == "missing")
            values.Remove(field);
        else
            values[field] = mutation switch
            {
                "false" => false,
                "null" => null,
                "string" => "true",
                "number" => 1,
                _ => true
            };
        var response = JsonSerializer.Serialize(values);
        if (mutation == "duplicate")
            response = response.Insert(1, $"\"{field}\":false,");
        var runner = new ResourceInfoRunner(daemonId, response);
        var result = await CreateProbe(ValidOptions(daemonId), runner).ProbeAsync();

        Assert.Equal(mutation == "false" ? "UnsupportedResourceLimits" : "InvalidResponse", result.Status.ToString());
        Assert.Equal(1, runner.Calls);
        Assert.DoesNotContain(daemonId, result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeAsync_RequiresResourceEvidenceInsteadOfLegacyIdentityOnlyResponse()
    {
        const string daemonId = "resource-admission-daemon";
        var runner = new ResourceInfoRunner(daemonId, JsonSerializer.Serialize(daemonId));
        var result = await CreateProbe(ValidOptions(daemonId), runner).ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.InvalidResponse, result.Status);
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task ProbeAsync_QueriesIdentityAndAllResourceCapabilitiesInOneBoundedInvocation()
    {
        const string daemonId = "resource-admission-daemon";
        var response = JsonSerializer.Serialize(new
        {
            ID = daemonId, MemoryLimit = true, SwapLimit = true,
            CpuCfsPeriod = true, CpuCfsQuota = true, PidsLimit = true
        });
        var runner = new ResourceInfoRunner(daemonId, response);
        var result = await CreateProbe(ValidOptions(daemonId), runner).ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.Verified, result.Status);
        Assert.Equal(1, runner.Calls);
        Assert.Equal(ResourceInfoRunner.RequiredFormat, runner.Format);
    }

    // The substitute models both the old ID-only CLI projection and the new capability projection.
    // Thus a daemon with missing controllers is reachable and correctly pinned in the RED case.
    private sealed class ResourceInfoRunner(string daemonId, string resourceResponse) : IProcessRunner
    {
        public const string RequiredFormat = """{"ID":{{json .ID}},"MemoryLimit":{{json .MemoryLimit}},"SwapLimit":{{json .SwapLimit}},"CpuCfsPeriod":{{json .CPUCfsPeriod}},"CpuCfsQuota":{{json .CPUCfsQuota}},"PidsLimit":{{json .PidsLimit}}}""";
        public int Calls { get; private set; }
        public string? Format { get; private set; }

        public Task<CommandResult> RunAsync(
            ProcessInvocation invocation,
            ShellCommand logicalCommand,
            Func<CancellationToken, Task>? cleanup,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Format = invocation.Arguments.Last();
            Assert.Equal(new[] { "info", "--format" }, invocation.Arguments.Skip(DockerClientInvocationPolicy.ExplicitGlobalArgumentCount).Take(2));
            Assert.True(invocation.RequireCompleteOutput);
            Assert.True(invocation.RequireUtf8Output);
            Assert.True(invocation.ClearEnvironment);
            Assert.Equal(TimeSpan.FromSeconds(3), logicalCommand.Timeout);
            Assert.Null(cleanup);
            Assert.Contains(Format, new[] { "{{json .ID}}", RequiredFormat });
            return Task.FromResult(Success(Format == "{{json .ID}}"
                ? JsonSerializer.Serialize(daemonId)
                : resourceResponse));
        }
    }

    private static DockerDaemonProbe CreateProbe(
        AgentExecutionOptions options,
        IProcessRunner runner,
        IDockerExecutableIdentityProvider? identityProvider = null,
        IDockerDaemonTlsPeerIdentityProbe? tlsPeerIdentityProbe = null) =>
        new(
            options,
            runner,
            identityProvider ?? new FixedDockerExecutableIdentityProvider(
                DockerExecutableIdentityTestFixture.Create(options.DockerExecutable)),
            new FixedDockerClientTlsMaterialIdentityProvider(options),
            tlsPeerIdentityProbe);

    private static AgentExecutionOptions ValidOptions(
        string expectedDaemonId,
        int timeoutSeconds = 3,
        bool pinnedPeerIdentity = false) => new()
        {
            Backend = "Docker",
            DockerExecutable = "/usr/local/bin/docker",
            DockerHost = "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376",
            DockerTlsCaCertificatePath = "/var/run/secrets/coding-agent/docker-client/ca.pem",
            DockerTlsClientCertificatePath = "/var/run/secrets/coding-agent/docker-client/cert.pem",
            DockerTlsClientKeyPath = "/var/run/secrets/coding-agent/docker-client/key.pem",
            DockerCliConfigDirectory = "/opt/coding-agent/docker-cli-empty",
            DockerExpectedDaemonId = expectedDaemonId,
            DockerExpectedServerLeafCertificateSha256 = pinnedPeerIdentity ? new string('e', 64) : string.Empty,
            DockerExpectedServerPublicKeySpkiSha256 = pinnedPeerIdentity ? new string('f', 64) : string.Empty,
            DockerProbeTimeoutSeconds = timeoutSeconds
        };

    private static string SupportedInfo(string daemonId) => JsonSerializer.Serialize(new
    {
        ID = daemonId, MemoryLimit = true, SwapLimit = true,
        CpuCfsPeriod = true, CpuCfsQuota = true, PidsLimit = true
    });

    private static CommandResult Success(string output) => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        ExitCode = 0,
        StandardOutput = output
    };

    private sealed class RecordingProcessRunner(CommandResult result, Action? onRun = null) : IProcessRunner
    {
        public ProcessInvocation? Invocation { get; private set; }
        public ShellCommand? LogicalCommand { get; private set; }
        public Func<CancellationToken, Task>? Cleanup { get; private set; }

        public Task<CommandResult> RunAsync(
            ProcessInvocation invocation,
            ShellCommand logicalCommand,
            Func<CancellationToken, Task>? cleanup,
            CancellationToken cancellationToken)
        {
            onRun?.Invoke();
            Invocation = invocation;
            LogicalCommand = logicalCommand;
            Cleanup = cleanup;
            return Task.FromResult(result);
        }
    }

    private sealed class RecordingTlsPeerProbe(DockerDaemonTlsPeerIdentityProbeStatus status)
        : IDockerDaemonTlsPeerIdentityProbe
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<DockerDaemonTlsPeerIdentityProbeResult> ProbeAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(new DockerDaemonTlsPeerIdentityProbeResult(status));
        }
    }

    private sealed class CancellationAwareTlsPeerProbe : IDockerDaemonTlsPeerIdentityProbe
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<DockerDaemonTlsPeerIdentityProbeResult> ProbeAsync(
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new DockerDaemonTlsPeerIdentityProbeResult(
                DockerDaemonTlsPeerIdentityProbeStatus.Verified);
        }
    }
}
