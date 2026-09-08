using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed partial class ExecutionBackendTests : IDisposable
{
    private const string DockerInstanceId = "unit-test-primary";
    private const string DockerContract = "command-execution/docker/v5";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-execution-tests", Guid.NewGuid().ToString("N"));

    public ExecutionBackendTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostBackend_RealStartFailureDoesNotPersistDispatchOnlyPath(bool missingWorkingDirectory)
    {
        var marker = "dispatch-only-host-" + Guid.NewGuid().ToString("N");
        var directory = Path.Combine(_root, marker);
        Directory.CreateDirectory(directory);
        var physicalPath = Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        await File.WriteAllTextAsync(physicalPath, "not a valid executable image");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(physicalPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var executionOptions = new AgentExecutionOptions
        {
            HostExecutablePaths = new Dictionary<string, string> { ["dotnet"] = physicalPath }
        };
        var backend = new HostCommandExecutionBackend(new AgentOptions(), executionOptions);
        var command = new ShellCommand("dotnet", ["--info"],
            missingWorkingDirectory ? Path.Combine(directory, "missing") : _root);

        var result = await backend.ExecuteAsync(command, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.Null(result.ExitCode);
        Assert.Equal("dotnet", result.FileName);
        Assert.Equal("--info", result.Arguments);
        Assert.Empty(result.StandardOutput);
        Assert.DoesNotContain(marker, result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.InRange(result.StandardError.Length, 1, 96);
        Assert.DoesNotContain('\r', result.StandardError);
        Assert.DoesNotContain('\n', result.StandardError);
    }

    [Fact]
    public async Task HostBackend_MapsExplicitInheritedEnvironmentResetToProcessInvocation()
    {
        var runner = new RecordingProcessRunner();
        var backend = CreateHostBackend(runner);
        var command = new ShellCommand(
            "git",
            ["status"],
            _root,
            EnvironmentVariables: new Dictionary<string, string?> { ["REVIEWED"] = "value" },
            ClearInheritedEnvironment: true);

        await backend.ExecuteAsync(command, CancellationToken.None);

        var invocation = Assert.IsType<ProcessInvocation>(runner.Invocation);
        Assert.Equal(VerifiedGitPath, invocation.FileName);
        Assert.True(invocation.ClearEnvironment);
        Assert.Equal("value", invocation.EnvironmentVariables!["REVIEWED"]);
    }

    [Fact]
    public async Task HostBackend_IdentityVerificationFailureDoesNotInvokeProcessRunner()
    {
        var runner = new RecordingProcessRunner();
        var backend = CreateHostBackend(
            runner,
            new ThrowingHostExecutableIdentityProvider(
                new InvalidOperationException("Host executable identity verification failed for 'git'.")));
        var command = new ShellCommand("git", ["status"], _root);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.ExecuteAsync(command, CancellationToken.None));

        Assert.Contains("identity verification failed", error.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task DockerBackend_ExecutableIdentityDriftBeforeSecondDispatchDoesNotInvokeRunnerAgain()
    {
        var runner = new RecordingProcessRunner();
        var options = DockerOptions();
        var identity = DockerExecutableIdentityTestFixture.Create(options.DockerExecutable);
        var provider = new CallbackDockerExecutableIdentityProvider(call =>
            call == 1
                ? identity
                : throw new InvalidOperationException("Docker executable identity verification failed."));
        var backend = CreateDockerBackend(options, runner, dockerExecutableIdentityProvider: provider);
        var command = new ShellCommand("dotnet", ["build", "--no-restore"], _root);

        var first = await backend.ExecuteAsync(command, CancellationToken.None);
        var second = await backend.ExecuteAsync(command, CancellationToken.None);

        Assert.True(first.IsSuccess);
        Assert.Equal(CommandExecutionStatus.Rejected, second.Status);
        Assert.Single(runner.Invocations);
        Assert.Equal(2, provider.ResolveCalls);
    }

    [Fact]
    public async Task DockerBackend_ReconcileFailsClosedBeforeDockerCliWhenExecutableIdentityCannotBeVerified()
    {
        const string operationId = "01010101010101010101010101010101";
        var runner = new RecordingProcessRunner();
        var options = DockerOptions();
        var provider = new FixedDockerExecutableIdentityProvider(
            failure: new InvalidOperationException("Docker executable identity verification failed."));
        var backend = CreateDockerBackend(options, runner, dockerExecutableIdentityProvider: provider);

        await Assert.ThrowsAsync<InvalidOperationException>(() => backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None));

        Assert.Empty(runner.Invocations);
        Assert.Equal(1, provider.ResolveCalls);
    }

    [Fact]
    public async Task DockerBackend_WorkspaceCleanupFailsClosedBeforeDockerCliWhenExecutableIdentityCannotBeVerified()
    {
        var runner = new RecordingProcessRunner();
        var options = DockerOptions();
        var provider = new FixedDockerExecutableIdentityProvider(
            failure: new InvalidOperationException("Docker executable identity verification failed."));
        var backend = CreateDockerBackend(options, runner, dockerExecutableIdentityProvider: provider);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.CleanupWorkspaceAsync(_root, CancellationToken.None));

        Assert.Empty(runner.Invocations);
        Assert.Equal(1, provider.ResolveCalls);
    }
    [Fact]
    public async Task DockerBackend_RestoreUsesHardenedContainerAndDedicatedRestoreNetwork()
    {
        var runner = new RecordingProcessRunner();
        var options = DockerOptions(restoreNetworkMode: "nuget-egress");
        var backend = CreateDockerBackend(options, runner);

        var result = await backend.ExecuteAsync(
            new ShellCommand("dotnet", ["restore", "--nologo"], _root), CancellationToken.None);

        Assert.True(result.IsSuccess);
        var invocation = Assert.IsType<ProcessInvocation>(runner.Invocation);
        AssertExplicitDockerClientInvocation(invocation, options);
        var arguments = DockerOperationArguments(invocation);
        Assert.Equal("run", arguments[0]);
        AssertOption(arguments, "--user", "1654:1654");
        AssertOption(arguments, "--cap-drop", "ALL");
        AssertOption(arguments, "--security-opt", "no-new-privileges:true");
        AssertOption(arguments, "--network", "nuget-egress");
        AssertOption(arguments, "--pull", "never");
        AssertOption(arguments, "--log-driver", "local");
        Assert.Equal(2, arguments.Count(value => value == "--log-opt"));
        Assert.Contains("max-size=2m", arguments);
        Assert.Contains("max-file=1", arguments);
        Assert.Contains("--read-only", arguments);
        Assert.Contains("type=volume", arguments.Single(value => value.StartsWith("type=volume", StringComparison.Ordinal)));
        Assert.Contains("dst=/home/app", arguments.Single(value => value.StartsWith("type=volume", StringComparison.Ordinal)));
        Assert.Equal([options.DockerImage, "dotnet", "restore", "--nologo"], arguments.TakeLast(4));
    }

    [Fact]
    public async Task DockerBackend_BuildHasNoNetworkAndDoesNotForwardEnvironment()
    {
        var runner = new RecordingProcessRunner();
        var backend = CreateDockerBackend(DockerOptions(), runner);

        var rejected = await backend.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], _root, EnvironmentVariables: new Dictionary<string, string?> { ["TOKEN"] = "secret" }),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, rejected.Status);
        Assert.Null(runner.Invocation);

        var result = await backend.ExecuteAsync(
            new ShellCommand("dotnet", ["build", "--no-restore"], _root), CancellationToken.None);
        Assert.True(result.IsSuccess);
        AssertOption(runner.Invocation!.Arguments, "--network", "none");
    }

    [Fact]
    public async Task DockerBackend_DurableDispatchUsesVerifiedArtifactAndDeterministicRecoveryIdentity()
    {
        const string operationId = "0123456789abcdef0123456789abcdef";
        var options = DockerOptions();
        var command = new ShellCommand(
            "dotnet",
            ["test", "Agent.Tests.csproj"],
            _root,
            ExternalExecutionIdentity: $"command://{operationId}");
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var runner = new RecordingProcessRunner(
            Success(evidence.ResultVolume),
            Success(evidence.ResultVolume),
            Success(evidence.ResultVolumeInspectJson),
            Success(),
            Success(evidence.ListOutput),
            Success(evidence.InspectJson),
            Success(evidence.ImageEnvironmentJson),
            Success(evidence.ResultVolume),
            Success(evidence.ResultVolumeInspectJson),
            Success(evidence.ManifestJson),
            Success(evidence.StandardOutput),
            Success(evidence.StandardError));
        var backend = CreateDockerBackend(options, runner);

        var result = await backend.ExecuteAsync(command, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(evidence.StandardOutput, result.StandardOutput);
        var invocation = Assert.Single(runner.Invocations, item => item.Arguments.Contains("--name"));
        var arguments = invocation.Arguments;
        AssertOption(arguments, "--name", GetContainerName(operationId));
        AssertOption(arguments, "--user", "0:0");
        Assert.Contains("SETUID", arguments);
        Assert.Contains("SETGID", arguments);
        Assert.DoesNotContain("--rm", arguments);
        Assert.Contains($"codingagent.instance={DockerInstanceId}", arguments);
        Assert.Contains($"codingagent.contract={DockerContract}", arguments);
        Assert.Contains($"codingagent.operation={operationId}", arguments);
        Assert.Contains($"codingagent.result-volume={evidence.ResultVolume}", arguments);
        Assert.Contains($"codingagent.capture-contract={CommandCaptureContract.Schema}", arguments);
        Assert.Contains(arguments, value => value.StartsWith(
            "codingagent.deadline-unix-ms=",
            StringComparison.Ordinal));
        Assert.Contains(arguments, value => value.Contains(
            $"src={evidence.ResultVolume},dst={DockerCommandCapturePolicy.ResultMountPath}",
            StringComparison.Ordinal));
        Assert.All(runner.Cleanups, cleanup => Assert.Null(cleanup));
        Assert.DoesNotContain(runner.Invocations, item => DockerOperationArguments(item).FirstOrDefault() == "logs");
    }

    [Fact]
    public async Task DockerBackend_NonDurableDispatchStillUsesAutoRemoveAndFailureCleanup()
    {
        var runner = new RecordingProcessRunner();
        var backend = CreateDockerBackend(DockerOptions(), runner);

        var result = await backend.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], _root),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Contains("--rm", runner.Invocation!.Arguments);
        Assert.Single(runner.Cleanups);
        Assert.NotNull(runner.Cleanups[0]);
    }

    [Fact]
    public async Task DockerBackend_EphemeralCleanupThrowsWhenDockerRemoveFails()
    {
        var runner = new RecordingProcessRunner(
            Success(),
            Failure("Docker remove failed."));
        var backend = CreateDockerBackend(DockerOptions(), runner);

        var result = await backend.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], _root),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        var cleanup = Assert.Single(runner.Cleanups);
        Assert.NotNull(cleanup);
        await Assert.ThrowsAsync<IOException>(() => cleanup(CancellationToken.None));

        Assert.Equal(2, runner.Invocations.Count);
        var dispatchArguments = runner.Invocations[0].Arguments;
        var containerName = dispatchArguments[dispatchArguments.IndexOf("--name") + 1];
        Assert.Equal(["rm", "--force", containerName], DockerOperationArguments(runner.Invocations[1]));
    }

    [Fact]
    public async Task DockerBackend_EphemeralCleanupThrowsWhenFreshAdmissionIsDenied()
    {
        var runner = new RecordingProcessRunner(Success());
        var gate = new RecordingAdmissionGate(
            DockerRuntimeOperationAdmissionDecision.Accepted("docker-daemon-verified"),
            DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-identity-mismatch"));
        var backend = CreateDockerBackend(DockerOptions(), runner, gate);

        var result = await backend.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], _root),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        var cleanup = Assert.Single(runner.Cleanups);
        Assert.NotNull(cleanup);
        await Assert.ThrowsAsync<IOException>(() => cleanup(CancellationToken.None));

        Assert.Single(runner.Invocations);
        Assert.Equal("run", DockerOperationArguments(runner.Invocations[0])[0]);
        Assert.Collection(
            gate.Requests,
            request =>
            {
                Assert.Equal(DockerRuntimeOperationKind.CommandDispatch, request.Operation);
                Assert.Equal(DockerRuntimeAdmissionFreshness.Fresh, request.Freshness);
            },
            request =>
            {
                Assert.Equal(DockerRuntimeOperationKind.EphemeralCleanup, request.Operation);
                Assert.Equal(DockerRuntimeAdmissionFreshness.Fresh, request.Freshness);
            });
    }

    [Fact]
    public async Task DockerBackend_DurableDispatchRejectsMalformedExternalIdentityBeforeSideEffects()
    {
        var runner = new RecordingProcessRunner();
        var backend = CreateDockerBackend(DockerOptions(), runner);

        var result = await backend.ExecuteAsync(
            new ShellCommand(
                "dotnet",
                ["build"],
                _root,
                ExternalExecutionIdentity: "command://NOT-A-GUID"),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Empty(runner.Invocations);
    }

    [Theory]
    [InlineData("")]
    [InlineData("UPPERCASE")]
    [InlineData(" leading")]
    [InlineData("trailing-")]
    public async Task DockerBackend_InvalidInstanceIdRejectsBeforeSideEffects(string instanceId)
    {
        var options = DockerOptions(dockerInstanceId: instanceId);
        var runner = new RecordingProcessRunner();
        var backend = CreateDockerBackend(options, runner);

        var result = await backend.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], _root),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("DockerInstanceId", result.StandardError, StringComparison.Ordinal);
        Assert.Empty(runner.Invocations);
    }

    [Theory]
    [InlineData("NEVER")]
    [InlineData("Never")]
    public async Task DockerBackend_NonCanonicalPullPolicyRejectsBeforeSideEffects(string pullPolicy)
    {
        var runner = new RecordingProcessRunner();
        var backend = CreateDockerBackend(DockerOptions(pullPolicy: pullPolicy), runner);

        var result = await backend.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], _root),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("PullPolicy", result.StandardError, StringComparison.Ordinal);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task DockerBackend_MalformedDigestBearingImageRejectsBeforeSideEffects()
    {
        var runner = new RecordingProcessRunner();
        var backend = CreateDockerBackend(
            DockerOptions(dockerImage: "mcr.microsoft.com/dotnet/sdk:10.0@sha256:x"),
            runner);

        var result = await backend.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], _root),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("DockerImage", result.StandardError, StringComparison.Ordinal);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task DockerBackend_CommandDispatchAdmissionDenialRejectsBeforeDockerInvocation()
    {
        var runner = new RecordingProcessRunner();
        var gate = new RecordingAdmissionGate(
            DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-identity-mismatch"));
        var backend = CreateDockerBackend(DockerOptions(), runner, gate);

        var result = await backend.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], _root),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Empty(runner.Invocations);
        var request = Assert.Single(gate.Requests);
        Assert.Equal(DockerRuntimeOperationKind.CommandDispatch, request.Operation);
        Assert.Equal(DockerRuntimeAdmissionFreshness.Fresh, request.Freshness);
    }

    [Fact]
    public async Task DockerBackend_CommandDispatchAdmissionCancellationPropagatesBeforeDockerInvocation()
    {
        var runner = new RecordingProcessRunner();
        var gate = new ThrowingAdmissionGate(new OperationCanceledException("runtime admission cancelled"));
        var backend = CreateDockerBackend(DockerOptions(), runner, gate);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.ExecuteAsync(
            new ShellCommand("dotnet", ["build"], _root),
            CancellationToken.None));

        Assert.Empty(runner.Invocations);
        var request = Assert.Single(gate.Requests);
        Assert.Equal(DockerRuntimeOperationKind.CommandDispatch, request.Operation);
        Assert.Equal(DockerRuntimeAdmissionFreshness.Fresh, request.Freshness);
    }

    [Fact]
    public async Task DockerBackend_ReconciliationAdmissionDenialReturnsUnavailableWithoutDockerInvocation()
    {
        const string operationId = "abababababababababababababababab";
        var runner = new RecordingProcessRunner();
        var gate = new RecordingAdmissionGate(
            DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-unavailable"));
        var backend = CreateDockerBackend(DockerOptions(), runner, gate);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Unavailable, reconciliation.Status);
        Assert.Equal("container-list-unavailable", reconciliation.ErrorCode);
        Assert.Empty(runner.Invocations);
        var request = Assert.Single(gate.Requests);
        Assert.Equal(DockerRuntimeOperationKind.Reconciliation, request.Operation);
        Assert.Equal(DockerRuntimeAdmissionFreshness.Cached, request.Freshness);
    }

    [Fact]
    public async Task DockerBackend_WorkspaceCleanupUsesFreshAdmissionBeforeDestructiveRemove()
    {
        var containerId = new string('c', 64);
        var runner = new RecordingProcessRunner(
            Success(containerId + Environment.NewLine),
            Success(containerId + Environment.NewLine));
        var gate = new RecordingAdmissionGate(
            DockerRuntimeOperationAdmissionDecision.Accepted("docker-daemon-verified"),
            DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-identity-mismatch"),
            DockerRuntimeOperationAdmissionDecision.Accepted("docker-daemon-verified"));
        var backend = CreateDockerBackend(DockerOptions(), runner, gate);

        await Assert.ThrowsAsync<IOException>(() =>
            backend.CleanupWorkspaceAsync(_root, CancellationToken.None));

        Assert.Equal(2, runner.Invocations.Count);
        Assert.All(runner.Invocations, invocation =>
            Assert.Equal("ps", DockerOperationArguments(invocation)[0]));
        Assert.Collection(
            gate.Requests,
            request =>
            {
                Assert.Equal(DockerRuntimeOperationKind.WorkspaceCleanup, request.Operation);
                Assert.Equal(DockerRuntimeAdmissionFreshness.Cached, request.Freshness);
            },
            request =>
            {
                Assert.Equal(DockerRuntimeOperationKind.WorkspaceCleanup, request.Operation);
                Assert.Equal(DockerRuntimeAdmissionFreshness.Fresh, request.Freshness);
            },
            request =>
            {
                Assert.Equal(DockerRuntimeOperationKind.WorkspaceCleanup, request.Operation);
                Assert.Equal(DockerRuntimeAdmissionFreshness.Cached, request.Freshness);
            });
    }

    [Theory]
    [InlineData(125)]
    [InlineData(126)]
    [InlineData(127)]
    public async Task DockerBackend_DurableTransportExitRequiresExternalReconciliation(int exitCode)
    {
        const string operationId = "fedcba9876543210fedcba9876543210";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var runner = new RecordingProcessRunner(
            Success(evidence.ResultVolume),
            Success(evidence.ResultVolume),
            Success(evidence.ResultVolumeInspectJson),
            new CommandResult
            {
                Status = CommandExecutionStatus.Failed,
                ExitCode = exitCode,
                StandardError = "docker transport failure"
            },
            Success(),
            Success());
        var backend = CreateDockerBackend(options, runner);

        await Assert.ThrowsAsync<IOException>(() => backend.ExecuteAsync(
            DurableCommand(operationId),
            CancellationToken.None));

        Assert.Equal(6, runner.Invocations.Count);
        Assert.All(runner.Cleanups, cleanup => Assert.Null(cleanup));
        Assert.DoesNotContain(runner.Invocations, invocation => DockerOperationArguments(invocation).FirstOrDefault() == "logs");
    }

    [Fact]
    public async Task DockerBackend_ReconcileExitedContainer_FailsClosedWhenManifestCannotBeRead()
    {
        const string operationId = "11111111111111111111111111111111";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var runner = new RecordingProcessRunner(
            Success(evidence.ListOutput),
            Success(evidence.InspectJson),
            Success(evidence.ImageEnvironmentJson),
            Success(evidence.ResultVolume),
            Success(evidence.ResultVolumeInspectJson),
            Failure("manifest missing"));
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Unavailable, reconciliation.Status);
        Assert.Equal("capture-manifest-read-failed", reconciliation.ErrorCode);
        Assert.Null(reconciliation.Result);
        Assert.Contains($"label=codingagent.instance={DockerInstanceId}", runner.Invocations[0].Arguments);
        Assert.Contains($"label=codingagent.operation={operationId}", runner.Invocations[0].Arguments);
        Assert.Equal(6, runner.Invocations.Count);
        Assert.DoesNotContain(runner.Invocations, invocation => DockerOperationArguments(invocation).FirstOrDefault() == "logs");
    }

    [Fact]
    public async Task DockerBackend_ReconcileVerifiedExitedArtifact_ReturnsCompletedLogicalResult()
    {
        const string operationId = "66666666666666666666666666666666";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 23,
            standardOutput: "verified partial output",
            standardError: "verified failure output");
        var runner = CaptureReconciliationRunner(evidence);
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Completed, reconciliation.Status);
        var result = Assert.IsType<CommandResult>(reconciliation.Result);
        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.Equal(23, result.ExitCode);
        Assert.Equal(evidence.StandardOutput, result.StandardOutput);
        Assert.Equal(evidence.StandardError, result.StandardError);
        Assert.Equal(8, runner.Invocations.Count);
        AssertNoDockerLogs(runner);
    }

    [Fact]
    public async Task DockerBackend_ReconcileCaptureSupervisorFailure_RemainsUnavailableWithoutLogicalResult()
    {
        const string operationId = "77777777777777777777777777777777";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: CommandCaptureContract.CaptureFailureExitCode,
            standardOutput: "bounded diagnostic output",
            captureFailureCode: "child-capture-failed");
        var runner = CaptureReconciliationRunner(evidence);
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Unavailable, reconciliation.Status);
        Assert.Equal("capture-supervisor-child-capture-failed", reconciliation.ErrorCode);
        Assert.Null(reconciliation.Result);
        Assert.Equal(8, runner.Invocations.Count);
        AssertNoDockerLogs(runner);
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("command")]
    public async Task DockerBackend_ReconcileRejectsManifestIdentityMismatch(string identityField)
    {
        const string operationId = "88888888888888888888888888888888";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var manifest = JsonSerializer.Deserialize<CommandCaptureManifest>(
            evidence.ManifestJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        manifest = identityField == "operation"
            ? manifest with { OperationId = "99999999999999999999999999999999" }
            : manifest with { CommandSha256 = new string('f', 64) };
        var runner = CaptureReconciliationRunner(
            evidence,
            manifestRead: Success(JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("capture-manifest-identity-mismatch", reconciliation.ErrorCode);
        Assert.Null(reconciliation.Result);
        Assert.Equal(6, runner.Invocations.Count);
        AssertNoDockerLogs(runner);
    }

    [Fact]
    public async Task DockerBackend_ReconcileRejectsManifestStreamHashTamper()
    {
        const string operationId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var manifest = JsonSerializer.Deserialize<CommandCaptureManifest>(
            evidence.ManifestJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        manifest = manifest with
        {
            StandardOutput = manifest.StandardOutput with { RetainedSha256 = new string('0', 64) }
        };
        var runner = CaptureReconciliationRunner(
            evidence,
            manifestRead: Success(JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Unavailable, reconciliation.Status);
        Assert.Equal("capture-stream-evidence-invalid", reconciliation.ErrorCode);
        Assert.Null(reconciliation.Result);
        Assert.Equal(8, runner.Invocations.Count);
        AssertNoDockerLogs(runner);
    }

    [Theory]
    [InlineData("stdout")]
    [InlineData("stderr")]
    public async Task DockerBackend_ReconcileRejectsTamperedCapturedStream(string stream)
    {
        const string operationId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            standardOutput: "trusted stdout",
            standardError: "trusted stderr");
        var runner = CaptureReconciliationRunner(
            evidence,
            stdoutRead: Success(stream == "stdout" ? "tampered stdout" : evidence.StandardOutput),
            stderrRead: Success(stream == "stderr" ? "tampered stderr" : evidence.StandardError));
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Unavailable, reconciliation.Status);
        Assert.Equal("capture-stream-evidence-invalid", reconciliation.ErrorCode);
        Assert.Null(reconciliation.Result);
        Assert.Equal(8, runner.Invocations.Count);
        AssertNoDockerLogs(runner);
    }

    [Theory]
    [InlineData("/opt/coding-agent/tools")]
    [InlineData("/usr/bin/dotnet")]
    public async Task DockerBackend_ReconcileRejectsUnexpectedCaptureMount(string destination)
    {
        const string operationId = "cccccccccccccccccccccccccccccccc";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            unexpectedMountDestination: destination);
        var runner = CaptureReconciliationRunner(evidence);
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("container-inspect-mounts-mismatch", reconciliation.ErrorCode);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData("cache")]
    [InlineData("result")]
    public async Task DockerBackend_ReconcileRejectsCaptureMountIdentityMismatch(string mount)
    {
        const string operationId = "dddddddddddddddddddddddddddddddd";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            workspaceSource: mount == "workspace" ? Path.Combine(_root, "other-workspace") : null,
            cacheMountName: mount == "cache" ? "codingagent-cache-conflict" : null,
            resultMountName: mount == "result" ? "codingagent-result-conflict" : null);
        var runner = CaptureReconciliationRunner(evidence);
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("container-inspect-mounts-mismatch", reconciliation.ErrorCode);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task DockerBackend_ReconcileRejectsAdditionalNetworkAttachment()
    {
        const string operationId = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            additionalNetwork: "unexpected-egress");
        var runner = CaptureReconciliationRunner(evidence);
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("container-inspect-network-mismatch", reconciliation.ErrorCode);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Theory]
    [InlineData("DOTNET_STARTUP_HOOKS=/workspace/hook.dll")]
    [InlineData("CORECLR_ENABLE_PROFILING=1")]
    [InlineData("LD_PRELOAD=/workspace/lib.so")]
    [InlineData("UNEXPECTED_AGENT_SETTING=1")]
    public async Task DockerBackend_ReconcileRejectsUnexpectedOrDangerousEnvironment(string environment)
    {
        const string operationId = "ffffffffffffffffffffffffffffffff";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            additionalEnvironment: environment);
        var runner = CaptureReconciliationRunner(evidence);
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("container-inspect-environment-mismatch", reconciliation.ErrorCode);
        Assert.Equal(3, runner.Invocations.Count);
    }

    [Fact]
    public async Task DockerBackend_ReconcileImageEnvironmentInspectionFailureIsUnavailable()
    {
        const string operationId = "10101010101010101010101010101010";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var runner = CaptureReconciliationRunner(
            evidence,
            imageEnvironment: Failure("image environment inspect unavailable"));
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Unavailable, reconciliation.Status);
        Assert.Equal("capture-image-environment-unavailable", reconciliation.ErrorCode);
        Assert.Null(reconciliation.Result);
        Assert.Equal(3, runner.Invocations.Count);
    }

    [Theory]
    [InlineData("stdout", "capture-stdout-read-failed")]
    [InlineData("stderr", "capture-stderr-read-failed")]
    public async Task DockerBackend_ReconcileReaderFailureIsUnavailable(string reader, string expectedErrorCode)
    {
        const string operationId = "12121212121212121212121212121212";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var runner = CaptureReconciliationRunner(
            evidence,
            stdoutRead: reader == "stdout" ? Failure("stdout reader failed") : null,
            stderrRead: reader == "stderr" ? Failure("stderr reader failed") : null);
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Unavailable, reconciliation.Status);
        Assert.Equal(expectedErrorCode, reconciliation.ErrorCode);
        Assert.Null(reconciliation.Result);
        Assert.DoesNotContain(runner.Invocations, invocation => DockerOperationArguments(invocation).FirstOrDefault() == "logs");
    }

    [Fact]
    public async Task DockerBackend_ReconcileRunningContainer_ReturnsRunningWithoutReadingLogs()
    {
        const string operationId = "22222222222222222222222222222222";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "running", running: true, exitCode: 0);
        var runner = new RecordingProcessRunner(
            Success(evidence.ListOutput),
            Success(evidence.InspectJson),
            Success(evidence.ImageEnvironmentJson));
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Running, reconciliation.Status);
        Assert.Null(reconciliation.Result);
        Assert.Equal(3, runner.Invocations.Count);
    }

    [Fact]
    public async Task DockerBackend_ReconcileMissingContainer_ReturnsNotFound()
    {
        const string operationId = "33333333333333333333333333333333";
        var runner = new RecordingProcessRunner(Success());
        var backend = CreateDockerBackend(DockerOptions(), runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.NotFound, reconciliation.Status);
        Assert.Equal("container-not-found", reconciliation.ErrorCode);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task DockerBackend_ReconcileConflictingLabels_ReturnsIdentityConflict()
    {
        const string operationId = "44444444444444444444444444444444";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            workspaceLabel: "codingagent-cache-conflict");
        var runner = new RecordingProcessRunner(
            Success(evidence.ListOutput),
            Success(evidence.InspectJson));
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("container-inspect-labels-mismatch", reconciliation.ErrorCode);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task DockerBackend_ReconcileUnexpectedReservedContainerLabel_ReturnsIdentityConflict()
    {
        const string operationId = "46464646464646464646464646464646";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            additionalContainerLabelName: "codingagent.unexpected");
        var runner = new RecordingProcessRunner(
            Success(evidence.ListOutput),
            Success(evidence.InspectJson));
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("container-inspect-labels-mismatch", reconciliation.ErrorCode);
        Assert.Null(reconciliation.Result);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task DockerBackend_ReconcileNonReservedImageLabel_CompletesFromVerifiedArtifact()
    {
        const string operationId = "47474747474747474747474747474747";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            additionalContainerLabelName: "org.opencontainers.image.revision");
        var runner = CaptureReconciliationRunner(evidence);
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Completed, reconciliation.Status);
        Assert.Null(reconciliation.ErrorCode);
        Assert.NotNull(reconciliation.Result);
        Assert.True(reconciliation.Result.IsSuccess);
        Assert.Equal("verified output", reconciliation.Result.StandardOutput);
        AssertNoDockerLogs(runner);
    }

    [Fact]
    public async Task DockerBackend_ReconcileAdditionalResultVolumeLabel_ReturnsIdentityConflict()
    {
        const string operationId = "48484848484848484848484848484848";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            additionalResultVolumeLabelName: "owner");
        var runner = CaptureReconciliationRunner(evidence);
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("result-volume-inspect-identity-mismatch", reconciliation.ErrorCode);
        Assert.Null(reconciliation.Result);
        Assert.Equal(5, runner.Invocations.Count);
        AssertNoDockerLogs(runner);
    }

    [Fact]
    public async Task DockerBackend_ReconcileMismatchedLogPolicy_ReturnsIdentityConflictWithoutReadingLogs()
    {
        const string operationId = "abababababababababababababababab";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            logMaxFiles: "2");
        var runner = new RecordingProcessRunner(
            Success(evidence.ListOutput),
            Success(evidence.InspectJson));
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("container-inspect-log-policy-mismatch", reconciliation.ErrorCode);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Theory]
    [InlineData("other-instance", null)]
    [InlineData(null, "command-execution/docker/v2")]
    public async Task DockerBackend_ReconcileConflictingInstanceOrContract_ReturnsIdentityConflict(
        string? instanceLabel,
        string? contractLabel)
    {
        const string operationId = "45454545454545454545454545454545";
        var options = DockerOptions();
        var evidence = DockerEvidence(
            options,
            operationId,
            "exited",
            running: false,
            exitCode: 0,
            instanceLabel: instanceLabel,
            contractLabel: contractLabel);
        var runner = new RecordingProcessRunner(
            Success(evidence.ListOutput),
            Success(evidence.InspectJson));
        var backend = CreateDockerBackend(options, runner);

        var reconciliation = await backend.ReconcileAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
        Assert.Equal("container-inspect-labels-mismatch", reconciliation.ErrorCode);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Fact]
    public async Task DockerBackend_CleanupExternalExecution_RemovesOnlyVerifiedIdentityAndConfirmsAbsence()
    {
        const string operationId = "55555555555555555555555555555555";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var runner = new RecordingProcessRunner(
            Success(evidence.ListOutput),
            Success(evidence.InspectJson),
            Success(evidence.ImageEnvironmentJson),
            Success(),
            Success(),
            Success(),
            Success(evidence.ResultVolume),
            Success(evidence.ResultVolumeInspectJson),
            Success(),
            Success());
        var backend = CreateDockerBackend(options, runner);

        await backend.CleanupExternalExecutionAsync(
            DurableCommand(operationId),
            $"command://{operationId}",
            CancellationToken.None);

        Assert.Equal(10, runner.Invocations.Count);
        Assert.Equal(["rm", "--force", "--volumes", evidence.ContainerId], DockerOperationArguments(runner.Invocations[3]));
        Assert.Equal("ps", DockerOperationArguments(runner.Invocations[4])[0]);
        Assert.Equal(["volume", "rm", "--force", evidence.ResultVolume], DockerOperationArguments(runner.Invocations[8]));
        Assert.Equal("volume", DockerOperationArguments(runner.Invocations[9])[0]);
        AssertNoDockerLogs(runner);
    }

    [Fact]
    public async Task DockerBackend_RejectsRootUserAndWorkspaceOutsideAllowedRoots()
    {
        var runner = new RecordingProcessRunner();
        var rootUser = DockerOptions(containerUser: "0:0");
        var backend = CreateDockerBackend(rootUser, runner);
        var result = await backend.ExecuteAsync(new ShellCommand("dotnet", ["build"], _root), CancellationToken.None);
        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);

        var outside = Path.Combine(Path.GetTempPath(), "coding-agent-outside", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var outsideOptions = DockerOptions();
            backend = new DockerCommandExecutionBackend(
                outsideOptions,
                new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed") },
                new AgentSecurityOptions { AllowedWorkspaceRoots = [Path.Combine(_root, "allowed")] },
                runner,
                dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(
                    DockerExecutableIdentityTestFixture.Create(outsideOptions.DockerExecutable)),
                dockerClientTlsMaterialIdentityProvider:
                    new FixedDockerClientTlsMaterialIdentityProvider(outsideOptions));
            result = await backend.ExecuteAsync(new ShellCommand("dotnet", ["build"], outside), CancellationToken.None);
            Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
            Assert.Contains("允许", result.StandardError, StringComparison.Ordinal);
        }
        finally { Directory.Delete(outside, true); }
    }

    [Fact]
    public async Task RoutedBackend_OnlyRoutesDotnetToDocker()
    {
        var hostRunner = new RecordingProcessRunner();
        var dockerRunner = new RecordingProcessRunner();
        var execution = DockerOptions();
        var agent = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed") };
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] };
        var routed = new RoutedCommandExecutionBackend(
            execution,
            CreateHostBackend(hostRunner),
            new DockerCommandExecutionBackend(
                execution,
                agent,
                security,
                dockerRunner,
                dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(
                    DockerExecutableIdentityTestFixture.Create(execution.DockerExecutable)),
                dockerClientTlsMaterialIdentityProvider:
                    new FixedDockerClientTlsMaterialIdentityProvider(execution)));

        await routed.ExecuteAsync(new ShellCommand("git", ["status"], _root), CancellationToken.None);
        Assert.NotNull(hostRunner.Invocation);
        Assert.Null(dockerRunner.Invocation);

        await routed.ExecuteAsync(new ShellCommand("dotnet", ["build"], _root), CancellationToken.None);
        Assert.NotNull(dockerRunner.Invocation);
        Assert.True(routed.IsIsolated("dotnet"));
        Assert.False(routed.IsIsolated("git"));
    }

    [Fact]
    public async Task DockerBackend_CleanupRemovesManagedResourcesAndVerifiesTheirAbsence()
    {
        var cacheVolume = GetCacheVolume(_root);
        var containerId = new string('a', 64);
        var runner = new RecordingProcessRunner(
            Success(containerId + Environment.NewLine),
            Success(),
            Success(),
            Success(),
            Success(),
            Success(cacheVolume + Environment.NewLine),
            Success(),
            Success());
        var options = DockerOptions();
        var backend = CreateDockerBackend(options, runner);

        await backend.CleanupWorkspaceAsync(_root, CancellationToken.None);

        Assert.Equal(8, runner.Invocations.Count);
        Assert.Equal(
            ["rm", "--force", "--volumes", containerId],
            DockerOperationArguments(runner.Invocations[1]));
        Assert.Equal(
            ["volume", "rm", "--force", cacheVolume],
            DockerOperationArguments(runner.Invocations[6]));
        Assert.Contains($"label=codingagent.instance={DockerInstanceId}", runner.Invocations[0].Arguments);
        Assert.Contains($"label=codingagent.workspace={cacheVolume}", runner.Invocations[0].Arguments);
        Assert.All(runner.Invocations, invocation =>
        {
            Assert.Equal(options.DockerExecutable, invocation.FileName);
            AssertExplicitDockerClientInvocation(invocation, options);
        });
    }

    [Fact]
    public async Task DockerBackend_CleanupWorkspaceRemovesVerifiedOrphanResultVolume()
    {
        const string operationId = "13131313131313131313131313131313";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var commandSha256 = DockerCommandCapturePolicy.ComputeCommandSha256(DurableCommand(operationId));
        var runner = new RecordingProcessRunner(
            Success(),
            Success(),
            Success(evidence.ResultVolume),
            Success(commandSha256),
            Success(evidence.ResultVolume),
            Success(evidence.ResultVolumeInspectJson),
            Success(),
            Success(),
            Success(),
            Success(),
            Success());
        var backend = CreateDockerBackend(options, runner);

        await backend.CleanupWorkspaceAsync(_root, CancellationToken.None);

        Assert.Equal(11, runner.Invocations.Count);
        Assert.Equal(
            ["volume", "rm", "--force", evidence.ResultVolume],
            DockerOperationArguments(runner.Invocations[6]));
        Assert.DoesNotContain(
            runner.Invocations,
            invocation => DockerOperationArguments(invocation).FirstOrDefault() == "rm" &&
                          !invocation.Arguments.Contains(evidence.ResultVolume));
    }

    [Fact]
    public async Task DockerBackend_CleanupAcceptsFailedRemoveWhenPostInspectionShowsResourceGone()
    {
        var containerId = new string('b', 64);
        var runner = new RecordingProcessRunner(
            Success(containerId + Environment.NewLine),
            Failure("No such container."),
            Success(),
            Success(),
            Success(),
            Success(),
            Success(),
            Success());
        var options = DockerOptions();
        var backend = CreateDockerBackend(options, runner);

        await backend.CleanupWorkspaceAsync(_root, CancellationToken.None);

        Assert.Equal(8, runner.Invocations.Count);
        Assert.Equal(["rm", "--force", "--volumes", containerId], DockerOperationArguments(runner.Invocations[1]));
    }

    [Fact]
    public async Task DockerBackend_CleanupHonorsCallerCancellationBeforeSideEffects()
    {
        var runner = new RecordingProcessRunner();
        var backend = CreateDockerBackend(DockerOptions(), runner);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            backend.CleanupWorkspaceAsync(_root, cancellation.Token));

        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task DockerBackend_CleanupFailureIsNotSwallowed()
    {
        var runner = new RecordingProcessRunner(Failure("Docker daemon unavailable."));
        var backend = CreateDockerBackend(DockerOptions(), runner);

        var exception = await Assert.ThrowsAsync<IOException>(() =>
            backend.CleanupWorkspaceAsync(_root, CancellationToken.None));

        Assert.Contains("list managed Docker containers", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Invocations);
    }

    [Fact]
    public async Task DockerBackend_CleanupRejectsMalformedContainerIdsBeforeRemoval()
    {
        var runner = new RecordingProcessRunner(Success("--force" + Environment.NewLine));
        var backend = CreateDockerBackend(DockerOptions(), runner);

        await Assert.ThrowsAsync<IOException>(() =>
            backend.CleanupWorkspaceAsync(_root, CancellationToken.None));

        Assert.Single(runner.Invocations);
        Assert.Equal("ps", DockerOperationArguments(runner.Invocations[0])[0]);
    }

    [Fact]
    public async Task ShellTool_RejectsPathQualifiedExecutableAndAllowsDotnetFormat()
    {
        var backend = new RecordingBackend();
        var shell = new ShellTool(
            new AgentSecurityOptions
            {
                AllowedWorkspaceRoots = [_root],
                AllowedExecutables = ["dotnet"]
            },
            new AgentOptions(),
            backend);

        var rejected = await shell.ExecuteAsync(
            new ShellCommand(Path.Combine(_root, "dotnet.exe"), ["build"], _root), CancellationToken.None);
        Assert.Equal(CommandExecutionStatus.Rejected, rejected.Status);
        Assert.Null(backend.Command);

        var accepted = await shell.ExecuteAsync(
            new ShellCommand("dotnet", ["format", "--no-restore"], _root), CancellationToken.None);
        Assert.True(accepted.IsSuccess);
        Assert.Equal("format", backend.Command!.Arguments[0]);
    }

    private ShellCommand DurableCommand(string operationId) =>
        new(
            "dotnet",
            ["test", "Agent.Tests.csproj"],
            _root,
            TimeSpan.FromMinutes(5),
            ExternalExecutionIdentity: $"command://{operationId}");

    private static RecordingProcessRunner CaptureReconciliationRunner(
        DockerEvidenceSnapshot evidence,
        CommandResult? imageEnvironment = null,
        CommandResult? resultVolumeList = null,
        CommandResult? resultVolumeInspect = null,
        CommandResult? manifestRead = null,
        CommandResult? stdoutRead = null,
        CommandResult? stderrRead = null) =>
        new(
            Success(evidence.ListOutput),
            Success(evidence.InspectJson),
            imageEnvironment ?? Success(evidence.ImageEnvironmentJson),
            resultVolumeList ?? Success(evidence.ResultVolume),
            resultVolumeInspect ?? Success(evidence.ResultVolumeInspectJson),
            manifestRead ?? Success(evidence.ManifestJson),
            stdoutRead ?? Success(evidence.StandardOutput),
            stderrRead ?? Success(evidence.StandardError));

    private static void AssertNoDockerLogs(RecordingProcessRunner runner) =>
        Assert.DoesNotContain(runner.Invocations, invocation => DockerOperationArguments(invocation).FirstOrDefault() == "logs");

    private DockerEvidenceSnapshot DockerEvidence(
        AgentExecutionOptions options,
        string operationId,
        string status,
        bool running,
        int exitCode,
        string? workspaceLabel = null,
        string? instanceLabel = null,
        string? contractLabel = null,
        string? logDriver = null,
        string? logMaxSize = null,
        string? logMaxFiles = null,
        string? additionalEnvironment = null,
        string? unexpectedMountDestination = null,
        string? workspaceSource = null,
        string? cacheMountName = null,
        string? resultMountName = null,
        string? additionalNetwork = null,
        string? additionalContainerLabelName = null,
        string? additionalResultVolumeLabelName = null,
        string standardOutput = "verified output",
        string standardError = "",
        string? captureFailureCode = null)
    {
        var command = DurableCommand(operationId);
        var cacheVolume = GetCacheVolume(_root);
        var resultVolume = GetResultVolume(_root, operationId);
        var commandSha256 = CommandCaptureContract.ComputeLogicalCommandSha256("dotnet", command.Arguments);
        var containerId = new string(operationId[0], 64);
        var imageDigest = "sha256:" + new string('b', 64);
        var containerName = GetContainerName(operationId);
        var deadline = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds();
        var imageEnvironment = SandboxImageEnvironment();
        var containerEnvironment = MergeCaptureEnvironment(imageEnvironment, options.ContainerCachePath.TrimEnd('/'));
        if (additionalEnvironment is not null) containerEnvironment.Add(additionalEnvironment);
        var supervisor = DockerCommandCapturePolicy.BuildSupervisorCommand(
            command,
            operationId,
            commandSha256,
            new AgentOptions().MaxCommandOutputLength,
            checked((long)new AgentOptions().MaxCommandOutputLength * DockerCommandCapturePolicy.TransferMultiplier),
            options.ContainerUser);
        var labels = new Dictionary<string, string>
        {
            ["codingagent.managed"] = "true",
            ["codingagent.instance"] = instanceLabel ?? DockerInstanceId,
            ["codingagent.contract"] = contractLabel ?? DockerContract,
            ["codingagent.workspace"] = workspaceLabel ?? cacheVolume,
            ["codingagent.operation"] = operationId,
            ["codingagent.deadline-unix-ms"] = deadline.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["codingagent.command-sha256"] = commandSha256,
            ["codingagent.result-volume"] = resultVolume,
            ["codingagent.capture-contract"] = CommandCaptureContract.Schema
        };
        var volumeLabels = labels
            .Where(entry => entry.Key != "codingagent.deadline-unix-ms")
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        if (additionalContainerLabelName is not null)
            labels.Add(additionalContainerLabelName, "unexpected");
        if (additionalResultVolumeLabelName is not null)
            volumeLabels.Add(additionalResultVolumeLabelName, "unexpected");
        var mounts = new List<object>
        {
            new
            {
                Type = "bind",
                Source = workspaceSource ?? _root,
                Destination = options.ContainerWorkspacePath,
                RW = true
            },
            new
            {
                Type = "volume",
                Name = cacheMountName ?? cacheVolume,
                Source = $"/var/lib/docker/volumes/{cacheMountName ?? cacheVolume}/_data",
                Destination = options.ContainerCachePath.TrimEnd('/'),
                RW = true
            },
            new
            {
                Type = "volume",
                Name = resultMountName ?? resultVolume,
                Source = $"/var/lib/docker/volumes/{resultMountName ?? resultVolume}/_data",
                Destination = DockerCommandCapturePolicy.ResultMountPath,
                RW = true
            }
        };
        if (unexpectedMountDestination is not null)
        {
            mounts.Add(new
            {
                Type = "bind",
                Source = _root,
                Destination = unexpectedMountDestination,
                RW = true
            });
        }
        var networks = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [options.NetworkMode] = new { }
        };
        if (additionalNetwork is not null) networks[additionalNetwork] = new { };
        var inspectJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                Id = containerId,
                Name = "/" + containerName,
                Image = imageDigest,
                Config = new
                {
                    Image = options.DockerImage,
                    User = "0:0",
                    WorkingDir = options.ContainerWorkspacePath,
                    Cmd = supervisor,
                    Entrypoint = Array.Empty<string>(),
                    Env = containerEnvironment,
                    Labels = labels
                },
                HostConfig = new
                {
                    LogConfig = new
                    {
                        Type = logDriver ?? options.DockerLogDriver,
                        Config = new Dictionary<string, string>
                        {
                            ["max-size"] = logMaxSize ?? $"{options.DockerLogMaxSizeMegabytes}m",
                            ["max-file"] = logMaxFiles ?? options.DockerLogMaxFiles.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        }
                    },
                    Privileged = false,
                    AutoRemove = false,
                    ReadonlyRootfs = true,
                    PublishAllPorts = false,
                    OomKillDisable = (bool?)null,
                    Init = (bool?)null,
                    CapAdd = new[] { "SETUID", "SETGID" },
                    CapDrop = new[] { "ALL" },
                    SecurityOpt = new[] { "no-new-privileges:true" },
                    NetworkMode = options.NetworkMode,
                    PidMode = "",
                    IpcMode = "private",
                    UTSMode = "",
                    UsernsMode = "",
                    CgroupnsMode = "private",
                    PidsLimit = options.PidsLimit,
                    Memory = options.MemoryLimitBytes,
                    MemorySwap = options.MemoryLimitBytes,
                    NanoCpus = decimal.ToInt64(options.CpuLimit * 1_000_000_000m),
                    Devices = Array.Empty<object>(),
                    DeviceRequests = Array.Empty<object>(),
                    GroupAdd = Array.Empty<string>(),
                    Links = Array.Empty<string>(),
                    ExtraHosts = Array.Empty<string>(),
                    PortBindings = new Dictionary<string, object>(),
                    Tmpfs = new Dictionary<string, string>
                    {
                        ["/tmp"] = $"rw,nosuid,nodev,noexec,size={options.TempFileSystemBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                    },
                    RestartPolicy = new { Name = "no", MaximumRetryCount = 0 }
                },
                NetworkSettings = new { Networks = networks },
                Mounts = mounts,
                State = new
                {
                    Status = status,
                    Running = running,
                    ExitCode = exitCode,
                    Error = string.Empty,
                    StartedAt = "2026-08-18T01:00:00Z",
                    FinishedAt = "2026-08-18T01:00:02Z"
                }
            }
        });
        var resultVolumeInspectJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                Name = resultVolume,
                Driver = "local",
                Scope = "local",
                Labels = volumeLabels
            }
        });
        var manifestJson = CreateCaptureManifestJson(
            operationId,
            commandSha256,
            standardOutput,
            standardError,
            captureFailureCode is null ? exitCode : null,
            captureFailureCode);
        return new DockerEvidenceSnapshot(
            containerId,
            $"{containerId[..12]}\t{containerName}{Environment.NewLine}",
            inspectJson,
            imageDigest,
            JsonSerializer.Serialize(imageEnvironment),
            resultVolume,
            resultVolumeInspectJson,
            manifestJson,
            standardOutput,
            standardError);
    }

    private static List<string> SandboxImageEnvironment() =>
    [
        "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
        "DOTNET_RUNNING_IN_CONTAINER=true",
        "DOTNET_VERSION=10.0.0",
        "HOME=/home/app",
        "DOTNET_CLI_TELEMETRY_OPTOUT=1",
        "DOTNET_NOLOGO=1"
    ];

    private static List<string> MergeCaptureEnvironment(IReadOnlyList<string> imageEnvironment, string cache)
    {
        var values = imageEnvironment.ToDictionary(
            value => value[..value.IndexOf('=')],
            value => value[(value.IndexOf('=') + 1)..],
            StringComparer.Ordinal);
        values["HOME"] = cache;
        values["DOTNET_CLI_HOME"] = $"{cache}/.dotnet";
        values["NUGET_PACKAGES"] = $"{cache}/.nuget/packages";
        values["NUGET_HTTP_CACHE_PATH"] = $"{cache}/.local/share/NuGet/http-cache";
        values["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        values["DOTNET_NOLOGO"] = "1";
        return values.Select(entry => $"{entry.Key}={entry.Value}").ToList();
    }

    private static string CreateCaptureManifestJson(
        string operationId,
        string commandSha256,
        string standardOutput,
        string standardError,
        int? exitCode,
        string? captureFailureCode)
    {
        var manifest = new CommandCaptureManifest
        {
            Schema = CommandCaptureContract.Schema,
            OperationId = operationId,
            CommandSha256 = commandSha256,
            Completed = true,
            ExitCode = exitCode,
            StartedAtUtc = DateTimeOffset.Parse("2026-08-18T01:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            FinishedAtUtc = DateTimeOffset.Parse("2026-08-18T01:00:02Z", System.Globalization.CultureInfo.InvariantCulture),
            StandardOutput = CaptureStream(standardOutput),
            StandardError = CaptureStream(standardError),
            CaptureFailureCode = captureFailureCode
        };
        return JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static CommandCaptureStreamManifest CaptureStream(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return new CommandCaptureStreamManifest
        {
            TotalCharacters = value.Length,
            RetainedCharacters = value.Length,
            RetainedUtf8Bytes = bytes.Length,
            Truncated = false,
            RetainedSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
        };
    }

    private static string VerifiedGitPath => OperatingSystem.IsWindows()
        ? @"C:\Program Files\Git\cmd\git.exe"
        : "/usr/bin/git";

    private static HostCommandExecutionBackend CreateHostBackend(
        IProcessRunner runner,
        IHostExecutableIdentityProvider? identityProvider = null) =>
        new(runner, identityProvider ?? new FixedHostExecutableIdentityProvider(
            new HostExecutableIdentity(
                "git",
                VerifiedGitPath,
                new string('a', 64),
                new string('b', 64),
                1234)));

    private DockerCommandExecutionBackend CreateDockerBackend(
        AgentExecutionOptions execution,
        IProcessRunner runner,
        IDockerRuntimeOperationAdmissionGate? runtimeAdmissionGate = null,
        IDockerExecutableIdentityProvider? dockerExecutableIdentityProvider = null) =>
        new(execution,
            new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed") },
            new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] },
            runner,
            runtimeAdmissionGate,
            dockerExecutableIdentityProvider ?? new FixedDockerExecutableIdentityProvider(
                DockerExecutableIdentityTestFixture.Create(execution.DockerExecutable)),
            new FixedDockerClientTlsMaterialIdentityProvider(execution));

    private static IReadOnlyList<string> DockerOperationArguments(ProcessInvocation invocation) =>
        invocation.ClearEnvironment
            ? invocation.Arguments.Skip(DockerClientInvocationPolicy.ExplicitGlobalArgumentCount).ToArray()
            : invocation.Arguments;

    private static void AssertExplicitDockerClientInvocation(
        ProcessInvocation invocation,
        AgentExecutionOptions options)
    {
        Assert.True(invocation.ClearEnvironment);
        Assert.Null(invocation.EnvironmentVariables);
        Assert.Equal(options.DockerExecutable, invocation.FileName);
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
    }

    private static AgentExecutionOptions DockerOptions(
        string dockerInstanceId = DockerInstanceId,
        string restoreNetworkMode = "none",
        string containerUser = "1654:1654",
        string? dockerImage = null,
        string pullPolicy = "never") => new()
        {
            Backend = "Docker",
            DockerExecutable = "/usr/local/bin/docker",
            DockerHost = "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376",
            DockerTlsCaCertificatePath = "/var/run/secrets/coding-agent/docker-client/ca.pem",
            DockerTlsClientCertificatePath = "/var/run/secrets/coding-agent/docker-client/cert.pem",
            DockerTlsClientKeyPath = "/var/run/secrets/coding-agent/docker-client/key.pem",
            DockerCliConfigDirectory = "/opt/coding-agent/docker-cli-empty",
            DockerInstanceId = dockerInstanceId,
            DockerImage = dockerImage ?? "mcr.microsoft.com/dotnet/sdk:10.0@sha256:" + new string('a', 64),
            ContainerUser = containerUser,
            NetworkMode = "none",
            RestoreNetworkMode = restoreNetworkMode,
            PullPolicy = pullPolicy,
            ReadOnlyRootFileSystem = true
        };


    private static string GetContainerName(string operationId) =>
        $"codingagent-op-{GetInstanceResourceToken()}-{operationId}";

    private static string GetCacheVolume(string workspace) =>
        $"codingagent-cache-{GetInstanceResourceToken()}-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)))))
            .ToLowerInvariant()[..24];

    private static string GetInstanceResourceToken() =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DockerInstanceId)))
            .ToLowerInvariant()[..24];

    private static string GetResultVolume(string workspace, string operationId) =>
        $"codingagent-result-{GetInstanceResourceToken()}-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)))))
            .ToLowerInvariant()[..24] + $"-{operationId}";

    private static CommandResult Success(string output = "") => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        ExitCode = 0,
        StandardOutput = output
    };

    private static CommandResult Failure(string error) => new()
    {
        Status = CommandExecutionStatus.Failed,
        ExitCode = 1,
        StandardError = error
    };

    private static void AssertOption(IReadOnlyList<string> arguments, string option, string expected)
    {
        var index = arguments.IndexOf(option);
        Assert.True(index >= 0 && index + 1 < arguments.Count, $"Missing option {option}");
        Assert.Equal(expected, arguments[index + 1]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed record DockerEvidenceSnapshot(
        string ContainerId,
        string ListOutput,
        string InspectJson,
        string ImageDigest,
        string ImageEnvironmentJson,
        string ResultVolume,
        string ResultVolumeInspectJson,
        string ManifestJson,
        string StandardOutput,
        string StandardError);

    private sealed record AdmissionRequest(
        DockerRuntimeOperationKind Operation,
        DockerRuntimeAdmissionFreshness Freshness);

    private sealed class RecordingAdmissionGate(
        params DockerRuntimeOperationAdmissionDecision[] decisions) : IDockerRuntimeOperationAdmissionGate
    {
        private readonly Queue<DockerRuntimeOperationAdmissionDecision> _decisions = new(decisions);
        public List<AdmissionRequest> Requests { get; } = [];

        public Task<DockerRuntimeOperationAdmissionDecision> CheckAsync(
            DockerRuntimeOperationKind operation,
            DockerRuntimeAdmissionFreshness freshness,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(new AdmissionRequest(operation, freshness));
            var decision = _decisions.Count > 0
                ? _decisions.Dequeue()
                : DockerRuntimeOperationAdmissionDecision.Accepted("docker-daemon-verified");
            return Task.FromResult(decision);
        }
    }

    private sealed class ThrowingAdmissionGate(Exception exception) : IDockerRuntimeOperationAdmissionGate
    {
        public List<AdmissionRequest> Requests { get; } = [];

        public Task<DockerRuntimeOperationAdmissionDecision> CheckAsync(
            DockerRuntimeOperationKind operation,
            DockerRuntimeAdmissionFreshness freshness,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(new AdmissionRequest(operation, freshness));
            return Task.FromException<DockerRuntimeOperationAdmissionDecision>(exception);
        }
    }

    private sealed class FixedHostExecutableIdentityProvider(HostExecutableIdentity identity)
        : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string executable)
        {
            Assert.Equal(identity.ExecutableName, Path.GetFileNameWithoutExtension(executable));
            return identity;
        }
    }

    private sealed class ThrowingHostExecutableIdentityProvider(Exception exception)
        : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string executable) => throw exception;
    }

    private sealed class RecordingProcessRunner(params CommandResult[] results) : IProcessRunner
    {
        private readonly Queue<CommandResult> _results = new(results);
        public List<ProcessInvocation> Invocations { get; } = [];
        public List<Func<CancellationToken, Task>?> Cleanups { get; } = [];
        public ProcessInvocation? Invocation => Invocations.LastOrDefault();

        public Task<CommandResult> RunAsync(
            ProcessInvocation invocation,
            ShellCommand logicalCommand,
            Func<CancellationToken, Task>? cleanup,
            CancellationToken cancellationToken)
        {
            Invocations.Add(invocation);
            Cleanups.Add(cleanup);
            if (_results.Count > 0) return Task.FromResult(_results.Dequeue());
            return Task.FromResult(new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded,
                FileName = logicalCommand.FileName,
                Arguments = string.Join(' ', logicalCommand.Arguments),
                ExitCode = 0
            });
        }
    }

    private sealed class RecordingBackend : ICommandExecutionBackend
    {
        public ShellCommand? Command { get; private set; }
        public string Name => "recording";
        public bool IsIsolated(string executable) => true;
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Command = command;
            return Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded, FileName = command.FileName });
        }
    }
}

internal static class ExecutionBackendTestExtensions
{
    public static int IndexOf(this IReadOnlyList<string> values, string value)
    {
        for (var index = 0; index < values.Count; index++)
            if (values[index].Equals(value, StringComparison.Ordinal)) return index;
        return -1;
    }
}
