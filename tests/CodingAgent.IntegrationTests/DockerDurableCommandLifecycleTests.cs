using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.IntegrationTests;

public sealed class DockerDurableCommandLifecycleTests
{
    private const string DockerContract = "command-execution/docker/v5";
    private const string SandboxRuntimeProbeSchema = "coding-agent-sandbox-runtime-probe/v1";
    private const string SandboxRuntimeEvidenceSchema = "coding-agent-docker-sandbox-runtime-evidence/v1";
    private const string ContainerWorkspacePath = "/workspace";
    private const string ContainerCachePath = "/home/app";
    private const string ResultMountPath = "/run/codingagent-result";
    private const string CommandCaptureExecutablePath =
        "/opt/coding-agent/tools/command-capture/CodingAgent.CommandCapture.dll";
    private const uint SandboxUid = 1654;
    private const uint SandboxGid = 1654;
    private const long SandboxMemoryLimitBytes = 1_073_741_824;
    private const int SandboxPidsLimit = 128;
    private const long SandboxCpuMilliCores = 1_000;
    private const long SandboxTempFileSystemBytes = 134_217_728;
    private const int MaximumRuntimeProbeUtf8Bytes = 32 * 1024;
    private static readonly JsonSerializerOptions EvidenceJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    [DockerConfiguredFact]
    public async Task ExecuteReconcileAndCleanup_RoundTripsAgainstRealDaemon()
    {
        var configuration = DockerTestEnvironment.GetRequiredConfiguration();
        var workspace = CreateWorkspace(configuration);
        var operationId = Guid.NewGuid().ToString("N");
        var containerName = GetContainerName(configuration, operationId);
        var resultVolume = GetResultVolume(configuration, workspace, operationId);
        var externalIdentity = GetExternalIdentity(operationId);
        var backend = CreateBackend(configuration);
        var command = CreateCommand(workspace, externalIdentity, ["--info"]);

        try
        {
            var docker = await RequireDockerReadyAsync(configuration, workspace);
            var dispatch = await backend.ExecuteAsync(command, CancellationToken.None);

            Assert.Equal(CommandExecutionStatus.Succeeded, dispatch.Status);
            Assert.Equal(0, dispatch.ExitCode);
            Assert.Contains(".NET", dispatch.StandardOutput, StringComparison.OrdinalIgnoreCase);

            var inspect = await RunDockerRequiredAsync(
                configuration,
                workspace,
                ["inspect", containerName],
                CancellationToken.None);
            AssertManagedIdentity(
                inspect.StandardOutput,
                configuration.Image,
                docker.ImageId,
                docker.ImageEnvironment,
                configuration.InstanceId,
                workspace,
                operationId,
                containerName,
                command);
            await AssertManagedResultVolumeAsync(
                configuration,
                workspace,
                operationId,
                command,
                CancellationToken.None);

            var reconciliation = await backend.ReconcileAsync(command, externalIdentity, CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.Completed, reconciliation.Status);
            Assert.Null(reconciliation.ErrorCode);
            AssertEquivalentResult(dispatch, reconciliation.Result);

            await backend.CleanupExternalExecutionAsync(command, externalIdentity, CancellationToken.None);
            await AssertDockerResourceMissingAsync(
                configuration, workspace, ["inspect", containerName], "container", CancellationToken.None);
            await AssertDockerResourceMissingAsync(
                configuration, workspace, ["volume", "inspect", resultVolume], "result volume", CancellationToken.None);

            var afterCleanup = await backend.ReconcileAsync(command, externalIdentity, CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.NotFound, afterCleanup.Status);
            Assert.Equal("container-not-found", afterCleanup.ErrorCode);
            Assert.Null(afterCleanup.Result);

            await backend.CleanupWorkspaceAsync(workspace, CancellationToken.None);
            await AssertDockerResourceMissingAsync(
                configuration,
                workspace,
                ["volume", "inspect", GetCacheVolume(configuration, workspace)],
                "cache volume",
                CancellationToken.None);
        }
        finally
        {
            await BestEffortCleanupAsync(configuration, workspace, containerName, operationId);
        }
    }

    [DockerConfiguredFact]
    public async Task Reconcile_ReportsRunningContainerAndCleanupRemovesIt()
    {
        var configuration = DockerTestEnvironment.GetRequiredConfiguration();
        var workspace = CreateWorkspace(configuration);
        var operationId = Guid.NewGuid().ToString("N");
        var containerName = GetContainerName(configuration, operationId);
        var resultVolume = GetResultVolume(configuration, workspace, operationId);
        var externalIdentity = GetExternalIdentity(operationId);
        var backend = CreateBackend(configuration);
        Task<CommandResult>? dispatchTask = null;

        try
        {
            await RequireDockerReadyAsync(configuration, workspace);
            var workload = await PublishAcceptanceWorkloadAsync(workspace, CancellationToken.None);
            var command = CreateCommand(
                workspace,
                externalIdentity,
                [workload, "sleep", "300"],
                TimeSpan.FromMinutes(5));

            dispatchTask = backend.ExecuteAsync(command, CancellationToken.None);
            await WaitForRunningContainerAsync(
                configuration, workspace, containerName, dispatchTask, CancellationToken.None);

            var reconciliation = await backend.ReconcileAsync(command, externalIdentity, CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.Running, reconciliation.Status);
            Assert.Null(reconciliation.Result);
            Assert.Equal("container-running", reconciliation.ErrorCode);
            _ = await RunDockerRequiredAsync(
                configuration, workspace, ["volume", "inspect", resultVolume], CancellationToken.None);

            await backend.CleanupExternalExecutionAsync(command, externalIdentity, CancellationToken.None);
            var dispatchError = await Assert.ThrowsAsync<IOException>(
                async () => await dispatchTask.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Contains("did not produce a verified result", dispatchError.Message, StringComparison.Ordinal);

            var afterCleanup = await backend.ReconcileAsync(command, externalIdentity, CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.NotFound, afterCleanup.Status);
            Assert.Equal("container-not-found", afterCleanup.ErrorCode);
            await AssertDockerResourceMissingAsync(
                configuration, workspace, ["inspect", containerName], "container", CancellationToken.None);
            await AssertDockerResourceMissingAsync(
                configuration, workspace, ["volume", "inspect", resultVolume], "result volume", CancellationToken.None);
        }
        finally
        {
            await BestEffortCleanupAsync(configuration, workspace, containerName, operationId);
            await ObserveDispatchTaskAsync(dispatchTask);
        }
    }

    [DockerConfiguredFact]
    public async Task Reconcile_FailsClosedWhenExpectedNameIsOccupiedByConflictingContainer()
    {
        var configuration = DockerTestEnvironment.GetRequiredConfiguration();
        var workspace = CreateWorkspace(configuration);
        var operationId = Guid.NewGuid().ToString("N");
        var containerName = GetContainerName(configuration, operationId);
        var externalIdentity = GetExternalIdentity(operationId);
        var backend = CreateBackend(configuration);
        var command = CreateCommand(workspace, externalIdentity, ["--info"]);

        try
        {
            await RequireDockerReadyAsync(configuration, workspace);
            _ = await RunDockerRequiredAsync(
                configuration,
                workspace,
                [
                    "create",
                    "--name", containerName,
                    "--pull", "never",
                    "--network", "none",
                    configuration.Image,
                    "/bin/sh", "-c", "exit 0"
                ],
                CancellationToken.None);

            var reconciliation = await backend.ReconcileAsync(command, externalIdentity, CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, reconciliation.Status);
            Assert.Equal("container-name-identity-conflict", reconciliation.ErrorCode);
            Assert.Null(reconciliation.Result);
            await Assert.ThrowsAsync<DurableOperationIntegrityException>(
                () => backend.CleanupExternalExecutionAsync(command, externalIdentity, CancellationToken.None));

            _ = await RunDockerRequiredAsync(
                configuration, workspace, ["inspect", containerName], CancellationToken.None);
        }
        finally
        {
            await BestEffortCleanupAsync(configuration, workspace, containerName, operationId);
        }
    }

    [DockerConfiguredFact]
    public async Task Reconcile_DoesNotObserveOrCleanupAnotherInstanceContainer()
    {
        var configuration = DockerTestEnvironment.GetRequiredConfiguration();
        var workspace = CreateWorkspace(configuration);
        var operationId = Guid.NewGuid().ToString("N");
        var externalIdentity = GetExternalIdentity(operationId);
        var backend = CreateBackend(configuration);
        var command = CreateCommand(workspace, externalIdentity, ["--info"]);
        var otherInstanceId = configuration.InstanceId + "-other";
        var otherContainerName = GetContainerName(otherInstanceId, operationId);

        try
        {
            await RequireDockerReadyAsync(configuration, workspace);
            _ = await RunDockerRequiredAsync(
                configuration,
                workspace,
                [
                    "run", "--detach",
                    "--name", otherContainerName,
                    "--label", "codingagent.managed=true",
                    "--label", $"codingagent.instance={otherInstanceId}",
                    "--label", $"codingagent.contract={DockerContract}",
                    "--label", $"codingagent.operation={operationId}",
                    "--label", $"codingagent.capture-contract={CommandCaptureContract.Schema}",
                    "--pull", "never",
                    "--network", "none",
                    configuration.Image,
                    "/bin/sh", "-c", "sleep 300"
                ],
                CancellationToken.None);

            var reconciliation = await backend.ReconcileAsync(command, externalIdentity, CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.NotFound, reconciliation.Status);
            Assert.Equal("container-not-found", reconciliation.ErrorCode);
            Assert.Null(reconciliation.Result);

            await backend.CleanupExternalExecutionAsync(command, externalIdentity, CancellationToken.None);
            _ = await RunDockerRequiredAsync(
                configuration, workspace, ["inspect", otherContainerName], CancellationToken.None);
        }
        finally
        {
            await BestEffortCleanupAsync(
                configuration, workspace, otherContainerName, operationId, otherInstanceId);
        }
    }

    [DockerConfiguredFact]
    public async Task Reconcile_PostDispatchEvidenceLossReturnsNotFoundWithoutRedispatch()
    {
        var configuration = DockerTestEnvironment.GetRequiredConfiguration();
        var workspace = CreateWorkspace(configuration);
        var operationId = Guid.NewGuid().ToString("N");
        var containerName = GetContainerName(configuration, operationId);
        var resultVolume = GetResultVolume(configuration, workspace, operationId);
        var externalIdentity = GetExternalIdentity(operationId);
        var backend = CreateBackend(configuration);
        var command = CreateCommand(workspace, externalIdentity, ["--info"]);

        try
        {
            await RequireDockerReadyAsync(configuration, workspace);
            var dispatch = await backend.ExecuteAsync(command, CancellationToken.None);
            Assert.Equal(CommandExecutionStatus.Succeeded, dispatch.Status);

            _ = await RunDockerRequiredAsync(
                configuration, workspace, ["rm", "--force", "--volumes", containerName], CancellationToken.None);

            var reconciliation = await backend.ReconcileAsync(command, externalIdentity, CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.NotFound, reconciliation.Status);
            Assert.Null(reconciliation.Result);
            Assert.Equal("container-not-found", reconciliation.ErrorCode);
            _ = await RunDockerRequiredAsync(
                configuration, workspace, ["volume", "inspect", resultVolume], CancellationToken.None);

            var matching = await RunDockerRequiredAsync(
                configuration,
                workspace,
                [
                    "ps", "--all", "--quiet",
                    "--filter", $"label=codingagent.instance={configuration.InstanceId}",
                    "--filter", $"label=codingagent.operation={operationId}"
                ],
                CancellationToken.None);
            Assert.True(string.IsNullOrWhiteSpace(matching.StandardOutput));

            await backend.CleanupExternalExecutionAsync(command, externalIdentity, CancellationToken.None);
            await AssertDockerResourceMissingAsync(
                configuration,
                workspace,
                ["volume", "inspect", resultVolume],
                "orphan result volume",
                CancellationToken.None);
        }
        finally
        {
            await BestEffortCleanupAsync(configuration, workspace, containerName, operationId);
        }
    }

    [DockerConfiguredFact]
    public async Task Reconcile_ExitedNonZeroUsesVerifiedArtifactRatherThanDaemonLogs()
    {
        var configuration = DockerTestEnvironment.GetRequiredConfiguration();
        var workspace = CreateWorkspace(configuration);
        var operationId = Guid.NewGuid().ToString("N");
        var containerName = GetContainerName(configuration, operationId);
        var externalIdentity = GetExternalIdentity(operationId);
        var backend = CreateBackend(configuration);

        try
        {
            await RequireDockerReadyAsync(configuration, workspace);
            var workload = await PublishAcceptanceWorkloadAsync(workspace, CancellationToken.None);
            var command = CreateCommand(workspace, externalIdentity, [workload, "emit-and-exit"]);

            var dispatch = await backend.ExecuteAsync(command, CancellationToken.None);
            Assert.Equal(CommandExecutionStatus.Failed, dispatch.Status);
            Assert.Equal(23, dispatch.ExitCode);
            Assert.Equal("capture-stdout-marker", dispatch.StandardOutput);
            Assert.Equal("capture-stderr-marker", dispatch.StandardError);

            var reconciliation = await backend.ReconcileAsync(command, externalIdentity, CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.Completed, reconciliation.Status);
            Assert.Null(reconciliation.ErrorCode);
            AssertEquivalentResult(dispatch, reconciliation.Result);

            await backend.CleanupExternalExecutionAsync(command, externalIdentity, CancellationToken.None);
        }
        finally
        {
            await BestEffortCleanupAsync(configuration, workspace, containerName, operationId);
        }
    }

    [DockerConfiguredFact]
    public async Task SandboxRuntimeProbe_EnforcesEffectiveChildBoundary()
    {
        var configuration = DockerTestEnvironment.GetRequiredConfiguration();
        var workspace = CreateWorkspace(configuration);
        var operationId = Guid.NewGuid().ToString("N");
        var containerName = GetContainerName(configuration, operationId);
        var resultVolume = GetResultVolume(configuration, workspace, operationId);
        var externalIdentity = GetExternalIdentity(operationId);
        var backend = CreateBackend(configuration);
        var command = CreateCommand(
            workspace,
            externalIdentity,
            [
                CommandCaptureExecutablePath,
                "sandbox-probe",
                SandboxUid.ToString(CultureInfo.InvariantCulture),
                SandboxGid.ToString(CultureInfo.InvariantCulture),
                SandboxMemoryLimitBytes.ToString(CultureInfo.InvariantCulture),
                SandboxPidsLimit.ToString(CultureInfo.InvariantCulture),
                SandboxCpuMilliCores.ToString(CultureInfo.InvariantCulture),
                SandboxTempFileSystemBytes.ToString(CultureInfo.InvariantCulture),
                ContainerWorkspacePath
            ]);

        try
        {
            var docker = await RequireDockerReadyAsync(configuration, workspace);
            var dispatch = await backend.ExecuteAsync(command, CancellationToken.None);

            Assert.Equal(CommandExecutionStatus.Succeeded, dispatch.Status);
            Assert.Equal(0, dispatch.ExitCode);
            Assert.Equal(string.Empty, dispatch.StandardError);
            using var probe = ParseAndAssertSandboxRuntimeProbe(dispatch.StandardOutput);

            var reconciliation = await backend.ReconcileAsync(command, externalIdentity, CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.Completed, reconciliation.Status);
            Assert.Null(reconciliation.ErrorCode);
            AssertEquivalentResult(dispatch, reconciliation.Result);

            if (configuration.RuntimeProbeOutput is not null)
            {
                await WriteRuntimeProbeEvidenceAsync(
                    configuration.RuntimeProbeOutput,
                    configuration,
                    docker,
                    probe.RootElement,
                    CancellationToken.None);
            }

            await backend.CleanupExternalExecutionAsync(command, externalIdentity, CancellationToken.None);
            await AssertDockerResourceMissingAsync(
                configuration, workspace, ["inspect", containerName], "container", CancellationToken.None);
            await AssertDockerResourceMissingAsync(
                configuration, workspace, ["volume", "inspect", resultVolume], "result volume", CancellationToken.None);
            await backend.CleanupWorkspaceAsync(workspace, CancellationToken.None);
            await AssertDockerResourceMissingAsync(
                configuration,
                workspace,
                ["volume", "inspect", GetCacheVolume(configuration, workspace)],
                "cache volume",
                CancellationToken.None);
        }
        finally
        {
            await BestEffortCleanupAsync(configuration, workspace, containerName, operationId);
        }
    }

    private static JsonDocument ParseAndAssertSandboxRuntimeProbe(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Assert.InRange(bytes.Length, 1, MaximumRuntimeProbeUtf8Bytes);
        Assert.DoesNotContain((byte)0, bytes);
        Assert.False(
            bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf,
            "Sandbox runtime probe must not contain a UTF-8 BOM.");
        var document = JsonDocument.Parse(
            bytes,
            new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
        var root = document.RootElement;
        AssertExactJsonProperties(root, "schema", "passed", "expected", "observed", "failedChecks");
        Assert.Equal(SandboxRuntimeProbeSchema, root.GetProperty("schema").GetString());
        Assert.True(root.GetProperty("passed").GetBoolean());

        var expected = root.GetProperty("expected");
        AssertExactJsonProperties(
            expected,
            "uid",
            "gid",
            "memoryLimitBytes",
            "pidsLimit",
            "cpuMilliCores",
            "tempFileSystemBytes",
            "workspace");
        Assert.Equal(SandboxUid, expected.GetProperty("uid").GetUInt32());
        Assert.Equal(SandboxGid, expected.GetProperty("gid").GetUInt32());
        Assert.Equal(SandboxMemoryLimitBytes, expected.GetProperty("memoryLimitBytes").GetInt64());
        Assert.Equal(SandboxPidsLimit, expected.GetProperty("pidsLimit").GetInt64());
        Assert.Equal(SandboxCpuMilliCores, expected.GetProperty("cpuMilliCores").GetInt64());
        Assert.Equal(
            SandboxTempFileSystemBytes,
            expected.GetProperty("tempFileSystemBytes").GetInt64());
        Assert.Equal(ContainerWorkspacePath, expected.GetProperty("workspace").GetString());

        var observed = root.GetProperty("observed");
        AssertExactJsonProperties(
            observed,
            "uid",
            "effectiveUid",
            "gid",
            "effectiveGid",
            "noNewPrivileges",
            "seccompMode",
            "capabilitySetsZero",
            "rootMountReadOnly",
            "tempMountValid",
            "tempFileSystemBytes",
            "memoryLimitBytes",
            "swapLimitBytes",
            "pidsLimit",
            "cpuQuotaMicroseconds",
            "cpuPeriodMicroseconds",
            "networkInterfaceCount",
            "loopbackOnly",
            "workspaceWriteSucceeded",
            "tempWriteSucceeded",
            "captureArtifactDenied",
            "resultRootWriteDenied");
        Assert.Equal(SandboxUid, observed.GetProperty("uid").GetUInt32());
        Assert.Equal(SandboxUid, observed.GetProperty("effectiveUid").GetUInt32());
        Assert.Equal(SandboxGid, observed.GetProperty("gid").GetUInt32());
        Assert.Equal(SandboxGid, observed.GetProperty("effectiveGid").GetUInt32());
        Assert.True(observed.GetProperty("noNewPrivileges").GetBoolean());
        Assert.Equal(2, observed.GetProperty("seccompMode").GetInt32());
        Assert.True(observed.GetProperty("capabilitySetsZero").GetBoolean());
        Assert.True(observed.GetProperty("rootMountReadOnly").GetBoolean());
        Assert.True(observed.GetProperty("tempMountValid").GetBoolean());
        Assert.Equal(
            SandboxTempFileSystemBytes,
            observed.GetProperty("tempFileSystemBytes").GetInt64());
        Assert.Equal(SandboxMemoryLimitBytes, observed.GetProperty("memoryLimitBytes").GetInt64());
        Assert.Equal(0, observed.GetProperty("swapLimitBytes").GetInt64());
        Assert.Equal(SandboxPidsLimit, observed.GetProperty("pidsLimit").GetInt64());
        var cpuQuota = observed.GetProperty("cpuQuotaMicroseconds").GetInt64();
        var cpuPeriod = observed.GetProperty("cpuPeriodMicroseconds").GetInt64();
        Assert.True(cpuQuota > 0);
        Assert.True(cpuPeriod > 0);
        Assert.Equal(
            checked(cpuPeriod * SandboxCpuMilliCores),
            checked(cpuQuota * 1_000));
        Assert.Equal(1, observed.GetProperty("networkInterfaceCount").GetInt32());
        Assert.True(observed.GetProperty("loopbackOnly").GetBoolean());
        Assert.True(observed.GetProperty("workspaceWriteSucceeded").GetBoolean());
        Assert.True(observed.GetProperty("tempWriteSucceeded").GetBoolean());
        Assert.True(observed.GetProperty("captureArtifactDenied").GetBoolean());
        Assert.True(observed.GetProperty("resultRootWriteDenied").GetBoolean());

        var failedChecks = root.GetProperty("failedChecks");
        Assert.Equal(JsonValueKind.Array, failedChecks.ValueKind);
        Assert.Empty(failedChecks.EnumerateArray());
        return document;
    }

    private static void AssertExactJsonProperties(JsonElement value, params string[] expected)
    {
        Assert.Equal(JsonValueKind.Object, value.ValueKind);
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            Assert.True(actual.Add(property.Name), $"Duplicate JSON property: {property.Name}");
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }

    private static async Task WriteRuntimeProbeEvidenceAsync(
        string outputPath,
        DockerTestConfiguration configuration,
        DockerReadyState docker,
        JsonElement probe,
        CancellationToken cancellationToken)
    {
        var parent = Path.GetDirectoryName(outputPath)
            ?? throw new IOException("Docker runtime probe evidence parent is invalid.");
        if (!Directory.Exists(parent) ||
            (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Docker runtime probe evidence parent must be an existing regular directory.");

        var evidence = new DockerSandboxRuntimeEvidence(
            SandboxRuntimeEvidenceSchema,
            configuration.InstanceId,
            GetInstanceResourceToken(configuration.InstanceId),
            configuration.DaemonId,
            configuration.Image,
            docker.ImageId,
            DockerContract,
            CommandCaptureContract.Schema,
            probe.Clone(),
            ValidationPassed: true);
        var payload = JsonSerializer.SerializeToUtf8Bytes(evidence, EvidenceJsonOptions);
        if (payload.Length is <= 0 or > MaximumRuntimeProbeUtf8Bytes)
            throw new IOException("Docker runtime probe evidence exceeds its byte limit.");

        await using var stream = new FileStream(
            outputPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static DockerCommandExecutionBackend CreateBackend(DockerTestConfiguration configuration)
    {
        var execution = new AgentExecutionOptions
        {
            Backend = "Docker",
            DockerExecutable = configuration.Executable,
            DockerImage = configuration.Image,
            DockerInstanceId = configuration.InstanceId,
            DockerExpectedDaemonId = configuration.DaemonId,
            PullPolicy = "never",
            NetworkMode = "none",
            RestoreNetworkMode = "none",
            ContainerUser = $"{SandboxUid}:{SandboxGid}",
            CpuLimit = SandboxCpuMilliCores / 1_000m,
            MemoryLimitBytes = SandboxMemoryLimitBytes,
            PidsLimit = SandboxPidsLimit,
            TempFileSystemBytes = SandboxTempFileSystemBytes,
            CleanupTimeoutSeconds = 30,
            ReadOnlyRootFileSystem = true
        };
        var agent = new AgentOptions
        {
            WorkspaceRoot = configuration.WorkspaceRoot,
            CommandTimeoutSeconds = 90,
            MaxCommandOutputLength = AgentOptions.MaximumCommandOutputLength
        };
        var security = new AgentSecurityOptions
        {
            AllowedWorkspaceRoots = [configuration.WorkspaceRoot],
            AllowedExecutables = ["dotnet"]
        };
        var dockerExecutableIdentityProvider = new DockerExecutableIdentityProvider(execution);
        var probe = new DockerDaemonProbe(execution, agent, dockerExecutableIdentityProvider);
        var admissionGate = new DockerDaemonRuntimeOperationAdmissionGate(
            probe,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DockerDaemonRuntimeOperationAdmissionGate>.Instance);
        return new DockerCommandExecutionBackend(
            execution,
            agent,
            security,
            admissionGate,
            dockerExecutableIdentityProvider);
    }

    private static ShellCommand CreateCommand(
        string workspace,
        string externalIdentity,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null) =>
        new(
            "dotnet",
            arguments,
            workspace,
            timeout ?? TimeSpan.FromSeconds(60),
            ExternalExecutionIdentity: externalIdentity);

    private static string CreateWorkspace(DockerTestConfiguration configuration)
    {
        Directory.CreateDirectory(configuration.WorkspaceRoot);
        var workspace = Path.Combine(configuration.WorkspaceRoot, $"durable-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        return Path.GetFullPath(workspace);
    }

    private static async Task<DockerReadyState> RequireDockerReadyAsync(
        DockerTestConfiguration configuration,
        string workspace)
    {
        _ = await RunDockerRequiredAsync(
            configuration, workspace, ["version", "--format", "{{.Server.Version}}"], CancellationToken.None);
        var daemon = await RunDockerRequiredAsync(
            configuration, workspace, ["info", "--format", "{{.ID}}"], CancellationToken.None);
        Assert.Equal(configuration.DaemonId, daemon.StandardOutput.Trim());

        var image = await RunDockerRequiredAsync(
            configuration, workspace, ["image", "inspect", configuration.Image], CancellationToken.None);
        using var document = JsonDocument.Parse(image.StandardOutput);
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
        Assert.Equal(1, document.RootElement.GetArrayLength());
        var inspect = document.RootElement[0];
        var imageId = inspect.GetProperty("Id").GetString();
        Assert.NotNull(imageId);
        Assert.Matches("^sha256:[0-9a-f]{64}$", imageId);
        var environment = ParseEnvironment(inspect.GetProperty("Config").GetProperty("Env"));
        return new DockerReadyState(imageId, environment);
    }

    private static void AssertManagedIdentity(
        string inspectJson,
        string expectedImage,
        string expectedImageId,
        IReadOnlyDictionary<string, string> imageEnvironment,
        string expectedInstanceId,
        string workspace,
        string operationId,
        string containerName,
        ShellCommand command)
    {
        using var document = JsonDocument.Parse(inspectJson);
        var entries = document.RootElement;
        Assert.Equal(JsonValueKind.Array, entries.ValueKind);
        Assert.Equal(1, entries.GetArrayLength());
        var inspect = entries[0];
        Assert.Equal($"/{containerName}", inspect.GetProperty("Name").GetString());
        Assert.Equal(expectedImageId, inspect.GetProperty("Image").GetString());

        var config = inspect.GetProperty("Config");
        Assert.Equal(expectedImage, config.GetProperty("Image").GetString());
        Assert.Equal("0:0", config.GetProperty("User").GetString());
        Assert.Equal(ContainerWorkspacePath, config.GetProperty("WorkingDir").GetString());
        var entrypoint = config.GetProperty("Entrypoint");
        Assert.True(entrypoint.ValueKind is JsonValueKind.Null or JsonValueKind.Array);
        if (entrypoint.ValueKind == JsonValueKind.Array) Assert.Equal(0, entrypoint.GetArrayLength());

        var commandSha256 = CommandCaptureContract.ComputeLogicalCommandSha256("dotnet", command.Arguments);
        var resultVolume = GetResultVolume(expectedInstanceId, workspace, operationId);
        var labels = config.GetProperty("Labels");
        Assert.Equal("true", labels.GetProperty("codingagent.managed").GetString());
        Assert.Equal(expectedInstanceId, labels.GetProperty("codingagent.instance").GetString());
        Assert.Equal(DockerContract, labels.GetProperty("codingagent.contract").GetString());
        Assert.Equal(GetCacheVolume(expectedInstanceId, workspace), labels.GetProperty("codingagent.workspace").GetString());
        Assert.Equal(operationId, labels.GetProperty("codingagent.operation").GetString());
        Assert.Equal(commandSha256, labels.GetProperty("codingagent.command-sha256").GetString());
        Assert.Equal(resultVolume, labels.GetProperty("codingagent.result-volume").GetString());
        Assert.Equal(CommandCaptureContract.Schema, labels.GetProperty("codingagent.capture-contract").GetString());
        Assert.True(long.Parse(
            labels.GetProperty("codingagent.deadline-unix-ms").GetString()!,
            CultureInfo.InvariantCulture) > 0);

        var commandLine = config.GetProperty("Cmd").EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.True(commandLine.Length >= command.Arguments.Count + 11);
        Assert.Equal("/usr/bin/dotnet", commandLine[0]);
        Assert.Equal("/opt/coding-agent/tools/command-capture/CodingAgent.CommandCapture.dll", commandLine[1]);
        Assert.Equal("capture", commandLine[2]);
        Assert.Contains(operationId, commandLine);
        Assert.Contains(commandSha256, commandLine);
        Assert.Equal("/usr/bin/dotnet", commandLine[10]);
        Assert.Equal(command.Arguments, commandLine.Skip(11).Select(value => value!).ToArray());

        AssertCaptureEnvironment(config.GetProperty("Env"), imageEnvironment);
        AssertCaptureHostIsolation(inspect.GetProperty("HostConfig"));
        AssertCaptureMounts(inspect.GetProperty("Mounts"), workspace, expectedInstanceId, operationId);

        var networks = inspect.GetProperty("NetworkSettings").GetProperty("Networks");
        Assert.Single(networks.EnumerateObject());
        Assert.True(networks.TryGetProperty("none", out _));
        Assert.Equal("exited", inspect.GetProperty("State").GetProperty("Status").GetString());
    }

    private static void AssertCaptureHostIsolation(JsonElement host)
    {
        Assert.False(host.GetProperty("Privileged").GetBoolean());
        Assert.False(host.GetProperty("AutoRemove").GetBoolean());
        Assert.True(host.GetProperty("ReadonlyRootfs").GetBoolean());
        Assert.False(host.GetProperty("PublishAllPorts").GetBoolean());
        Assert.Equal("none", host.GetProperty("NetworkMode").GetString());
        Assert.Equal(128, host.GetProperty("PidsLimit").GetInt64());
        Assert.Equal(1_073_741_824, host.GetProperty("Memory").GetInt64());
        Assert.Equal(1_073_741_824, host.GetProperty("MemorySwap").GetInt64());
        Assert.Equal(1_000_000_000, host.GetProperty("NanoCpus").GetInt64());
        AssertJsonStringSet(host.GetProperty("CapDrop"), ["ALL"]);
        AssertJsonStringSet(host.GetProperty("CapAdd"), ["SETUID", "SETGID"]);
        AssertJsonStringSet(host.GetProperty("SecurityOpt"), ["no-new-privileges:true"]);

        var logConfig = host.GetProperty("LogConfig");
        Assert.Equal("local", logConfig.GetProperty("Type").GetString());
        var logOptions = logConfig.GetProperty("Config");
        Assert.Equal("2m", logOptions.GetProperty("max-size").GetString());
        Assert.Equal("1", logOptions.GetProperty("max-file").GetString());

        var tmpfs = host.GetProperty("Tmpfs");
        var options = tmpfs.GetProperty("/tmp").GetString()!
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(
            new HashSet<string>(["rw", "nosuid", "nodev", "noexec", "size=134217728"], StringComparer.Ordinal),
            new HashSet<string>(options, StringComparer.Ordinal));
    }

    private static void AssertCaptureMounts(
        JsonElement mountsElement,
        string workspace,
        string instanceId,
        string operationId)
    {
        var mounts = mountsElement.EnumerateArray().ToArray();
        Assert.Equal(3, mounts.Length);
        var byDestination = mounts.ToDictionary(
            mount => mount.GetProperty("Destination").GetString()!,
            StringComparer.Ordinal);

        var workspaceMount = byDestination[ContainerWorkspacePath];
        Assert.Equal("bind", workspaceMount.GetProperty("Type").GetString());
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceMount.GetProperty("Source").GetString()!)));
        Assert.True(workspaceMount.GetProperty("RW").GetBoolean());

        var cacheMount = byDestination[ContainerCachePath];
        Assert.Equal("volume", cacheMount.GetProperty("Type").GetString());
        Assert.Equal(GetCacheVolume(instanceId, workspace), cacheMount.GetProperty("Name").GetString());
        Assert.True(cacheMount.GetProperty("RW").GetBoolean());

        var resultMount = byDestination[ResultMountPath];
        Assert.Equal("volume", resultMount.GetProperty("Type").GetString());
        Assert.Equal(GetResultVolume(instanceId, workspace, operationId), resultMount.GetProperty("Name").GetString());
        Assert.True(resultMount.GetProperty("RW").GetBoolean());
    }

    private static void AssertCaptureEnvironment(
        JsonElement environmentElement,
        IReadOnlyDictionary<string, string> imageEnvironment)
    {
        var expected = new Dictionary<string, string>(imageEnvironment, StringComparer.Ordinal)
        {
            ["HOME"] = ContainerCachePath,
            ["DOTNET_CLI_HOME"] = ContainerCachePath + "/.dotnet",
            ["NUGET_PACKAGES"] = ContainerCachePath + "/.nuget/packages",
            ["NUGET_HTTP_CACHE_PATH"] = ContainerCachePath + "/.local/share/NuGet/http-cache",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1"
        };
        var actual = ParseEnvironment(environmentElement);
        Assert.Equal(expected.Count, actual.Count);
        foreach (var entry in expected)
        {
            Assert.True(actual.TryGetValue(entry.Key, out var value),
                $"Missing expected environment variable {entry.Key}.");
            Assert.Equal(entry.Value, value);
        }

        Assert.DoesNotContain(actual.Keys, name =>
            name.Equals("LD_PRELOAD", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("LD_AUDIT", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("LD_LIBRARY_PATH", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("DOTNET_STARTUP_HOOKS", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("COR_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> ParseEnvironment(JsonElement values)
    {
        Assert.Equal(JsonValueKind.Array, values.ValueKind);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var value in values.EnumerateArray())
        {
            var entry = value.GetString();
            Assert.False(string.IsNullOrEmpty(entry));
            var separator = entry.IndexOf('=');
            Assert.True(separator > 0, $"Invalid environment entry: {entry}");
            Assert.True(environment.TryAdd(entry[..separator], entry[(separator + 1)..]),
                $"Duplicate environment entry: {entry[..separator]}");
        }
        return environment;
    }

    private static void AssertJsonStringSet(JsonElement actual, IReadOnlyList<string> expected)
    {
        Assert.Equal(JsonValueKind.Array, actual.ValueKind);
        var values = actual.EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(new HashSet<string>(expected, StringComparer.Ordinal), values);
    }

    private static async Task AssertManagedResultVolumeAsync(
        DockerTestConfiguration configuration,
        string workspace,
        string operationId,
        ShellCommand command,
        CancellationToken cancellationToken)
    {
        var resultVolume = GetResultVolume(configuration, workspace, operationId);
        var inspect = await RunDockerRequiredAsync(
            configuration, workspace, ["volume", "inspect", resultVolume], cancellationToken);
        using var document = JsonDocument.Parse(inspect.StandardOutput);
        Assert.Equal(1, document.RootElement.GetArrayLength());
        var volume = document.RootElement[0];
        Assert.Equal(resultVolume, volume.GetProperty("Name").GetString());
        Assert.Equal("local", volume.GetProperty("Driver").GetString());
        Assert.Equal("local", volume.GetProperty("Scope").GetString());
        var labels = volume.GetProperty("Labels");
        Assert.Equal("true", labels.GetProperty("codingagent.managed").GetString());
        Assert.Equal(configuration.InstanceId, labels.GetProperty("codingagent.instance").GetString());
        Assert.Equal(DockerContract, labels.GetProperty("codingagent.contract").GetString());
        Assert.Equal(GetCacheVolume(configuration, workspace), labels.GetProperty("codingagent.workspace").GetString());
        Assert.Equal(operationId, labels.GetProperty("codingagent.operation").GetString());
        Assert.Equal(
            CommandCaptureContract.ComputeLogicalCommandSha256("dotnet", command.Arguments),
            labels.GetProperty("codingagent.command-sha256").GetString());
        Assert.Equal(resultVolume, labels.GetProperty("codingagent.result-volume").GetString());
        Assert.Equal(CommandCaptureContract.Schema, labels.GetProperty("codingagent.capture-contract").GetString());
    }

    private static void AssertEquivalentResult(CommandResult expected, CommandResult? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.ExitCode, actual.ExitCode);
        Assert.Equal(expected.FileName, actual.FileName);
        Assert.Equal(expected.StandardOutput, actual.StandardOutput);
        Assert.Equal(expected.StandardError, actual.StandardError);
    }

    private static async Task<string> PublishAcceptanceWorkloadAsync(
        string workspace,
        CancellationToken cancellationToken)
    {
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """;
        const string program = """
            if (args.Length >= 1 && args[0] == "sleep")
            {
                var seconds = args.Length >= 2
                    ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture)
                    : 300;
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                return 0;
            }

            if (args.Length == 1 && args[0] == "emit-and-exit")
            {
                Console.Out.Write("capture-stdout-marker");
                Console.Error.Write("capture-stderr-marker");
                return 23;
            }

            Console.Error.Write("invalid-acceptance-workload-mode");
            return 64;
            """;

        var source = Path.Combine(workspace, "acceptance-source");
        var output = Path.Combine(workspace, "acceptance-app");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(
            Path.Combine(source, "DockerAcceptanceWorkload.csproj"),
            project,
            new UTF8Encoding(false),
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(source, "Program.cs"),
            program,
            new UTF8Encoding(false),
            cancellationToken);

        var result = await RunProcessAsync(
            "dotnet",
            [
                "publish",
                Path.Combine(source, "DockerAcceptanceWorkload.csproj"),
                "--configuration", "Release",
                "--output", output,
                "--nologo",
                "-p:NuGetAudit=false"
            ],
            workspace,
            TimeSpan.FromMinutes(2),
            cancellationToken);
        Assert.True(
            result.ExitCode == 0,
            $"Acceptance workload publish failed (exit {result.ExitCode}): " +
            $"{Bound(result.StandardError)}{Environment.NewLine}{Bound(result.StandardOutput)}");
        Assert.True(File.Exists(Path.Combine(output, "DockerAcceptanceWorkload.dll")));
        return "acceptance-app/DockerAcceptanceWorkload.dll";
    }

    private static async Task WaitForRunningContainerAsync(
        DockerTestConfiguration configuration,
        string workspace,
        string containerName,
        Task<CommandResult> dispatchTask,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (dispatchTask.IsCompleted)
            {
                var detail = dispatchTask.IsFaulted
                    ? dispatchTask.Exception?.GetBaseException().Message
                    : dispatchTask.Status.ToString();
                Assert.Fail($"Durable dispatch completed before the running state was observed: {detail}");
            }

            var inspect = await RunDockerAsync(
                configuration,
                workspace,
                ["inspect", "--format", "{{.State.Running}}|{{.State.Status}}", containerName],
                cancellationToken);
            if (inspect.ExitCode == 0 &&
                inspect.StandardOutput.Trim().Equals("true|running", StringComparison.OrdinalIgnoreCase))
                return;

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        Assert.Fail($"Container {containerName} did not reach running state before the acceptance timeout.");
    }

    private static async Task AssertDockerResourceMissingAsync(
        DockerTestConfiguration configuration,
        string workspace,
        IReadOnlyList<string> inspectArguments,
        string resourceDescription,
        CancellationToken cancellationToken)
    {
        var inspect = await RunDockerAsync(configuration, workspace, inspectArguments, cancellationToken);
        Assert.True(
            inspect.ExitCode != 0,
            $"Docker {resourceDescription} unexpectedly still exists: {Bound(inspect.StandardOutput)}");
    }

    private static async Task<DockerCliResult> RunDockerRequiredAsync(
        DockerTestConfiguration configuration,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var result = await RunDockerAsync(configuration, workingDirectory, arguments, cancellationToken);
        Assert.True(
            result.ExitCode == 0,
            $"Docker command failed closed (exit {result.ExitCode}): " +
            $"{Bound(result.StandardError)}{Environment.NewLine}{Bound(result.StandardOutput)}");
        return result;
    }

    private static Task<DockerCliResult> RunDockerAsync(
        DockerTestConfiguration configuration,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken) =>
        RunProcessAsync(
            configuration.Executable,
            arguments,
            Directory.Exists(workingDirectory) ? workingDirectory : configuration.WorkspaceRoot,
            TimeSpan.FromSeconds(45),
            cancellationToken);

    private static async Task<DockerCliResult> RunProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeoutValue,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return new DockerCliResult(-1, string.Empty, $"{executable} process did not start.");
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new DockerCliResult(-1, string.Empty, $"{executable} is unavailable: {exception.Message}");
        }

        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutValue);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            return new DockerCliResult(
                -1,
                await standardOutput,
                $"{executable} command exceeded the " +
                $"{timeoutValue.TotalSeconds.ToString(CultureInfo.InvariantCulture)} second test timeout.");
        }

        return new DockerCliResult(process.ExitCode, await standardOutput, await standardError);
    }

    private static async Task ObserveDispatchTaskAsync(Task<CommandResult>? dispatchTask)
    {
        if (dispatchTask is null) return;
        try
        {
            _ = await dispatchTask.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException)
        {
            // Cleanup intentionally interrupts an in-flight durable Docker dispatch.
        }
    }

    private static async Task BestEffortCleanupAsync(
        DockerTestConfiguration configuration,
        string workspace,
        string containerName,
        string operationId,
        string? resourceInstanceId = null)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var containerCleanup = await RunDockerAsync(
                configuration,
                workspace,
                ["rm", "--force", "--volumes", containerName],
                cleanup.Token);
            if (containerCleanup.ExitCode != 0 &&
                !containerCleanup.StandardError.Contains("No such container", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine(
                    $"Docker acceptance cleanup could not remove {containerName}: " +
                    Bound(containerCleanup.StandardError));
            }

            var instanceId = resourceInstanceId ?? configuration.InstanceId;
            await BestEffortRemoveVolumeAsync(
                configuration,
                workspace,
                GetResultVolume(instanceId, workspace, operationId),
                cleanup.Token);
            await BestEffortRemoveVolumeAsync(
                configuration,
                workspace,
                GetCacheVolume(instanceId, workspace),
                cleanup.Token);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"Docker acceptance cleanup raised {exception.GetType().Name}: {Bound(exception.Message)}");
        }

        try
        {
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
        catch (IOException)
        {
            // The uniquely named test workspace is under the configured disposable test root.
        }
        catch (UnauthorizedAccessException)
        {
            // Preserve the primary assertion; the CI runner workspace is discarded after the job.
        }
    }

    private static async Task BestEffortRemoveVolumeAsync(
        DockerTestConfiguration configuration,
        string workspace,
        string volumeName,
        CancellationToken cancellationToken)
    {
        var cleanup = await RunDockerAsync(
            configuration,
            workspace,
            ["volume", "rm", "--force", volumeName],
            cancellationToken);
        if (cleanup.ExitCode != 0 &&
            !cleanup.StandardError.Contains("no such volume", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(
                $"Docker acceptance cleanup could not remove {volumeName}: {Bound(cleanup.StandardError)}");
        }
    }

    private static string GetContainerName(DockerTestConfiguration configuration, string operationId) =>
        GetContainerName(configuration.InstanceId, operationId);

    private static string GetContainerName(string instanceId, string operationId) =>
        $"codingagent-op-{GetInstanceResourceToken(instanceId)}-{operationId}";

    private static string GetExternalIdentity(string operationId) => $"command://{operationId}";

    private static string GetCacheVolume(DockerTestConfiguration configuration, string workspace) =>
        GetCacheVolume(configuration.InstanceId, workspace);

    private static string GetCacheVolume(string instanceId, string workspace) =>
        $"codingagent-cache-{GetInstanceResourceToken(instanceId)}-{GetWorkspaceHashToken(workspace)}";

    private static string GetResultVolume(
        DockerTestConfiguration configuration,
        string workspace,
        string operationId) =>
        GetResultVolume(configuration.InstanceId, workspace, operationId);

    private static string GetResultVolume(string instanceId, string workspace, string operationId) =>
        $"codingagent-result-{GetInstanceResourceToken(instanceId)}-{GetWorkspaceHashToken(workspace)}-{operationId}";

    private static string GetWorkspaceHashToken(string workspace) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(workspace))))
            .ToLowerInvariant()[..24];

    private static string GetInstanceResourceToken(string instanceId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instanceId))).ToLowerInvariant()[..24];

    private static string Bound(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? "<empty>"
            : value.Length <= 4_000 ? value.Trim() : value[..4_000].Trim() + "...[truncated]";

    private sealed record DockerSandboxRuntimeEvidence(
        string Schema,
        string InstanceId,
        string ResourceToken,
        string DaemonId,
        string ImageReference,
        string LocalImageId,
        string DockerContract,
        string CaptureContract,
        JsonElement Probe,
        bool ValidationPassed);

    private sealed record DockerReadyState(
        string ImageId,
        IReadOnlyDictionary<string, string> ImageEnvironment);

    private sealed record DockerCliResult(int ExitCode, string StandardOutput, string StandardError);
}


