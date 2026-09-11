using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Execution;

public sealed partial class DockerCommandExecutionBackend
{
    private static readonly Regex SafeImageDigest = new("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex SafeResultVolumeName = new("^[a-z0-9][a-z0-9_.-]{0,254}$", RegexOptions.CultureInvariant);
    private const string CommandSha256Label = "codingagent.command-sha256";
    private const string ResultVolumeLabel = "codingagent.result-volume";
    private const string CaptureContractLabel = "codingagent.capture-contract";
    private const string CaptureLabelNamespace = "codingagent.";
    private static readonly HashSet<string> ContainerCaptureLabelNames = new(StringComparer.Ordinal)
    {
        ManagedLabel,
        InstanceLabel,
        ContractLabel,
        WorkspaceLabel,
        OperationLabel,
        DeadlineLabel,
        CommandSha256Label,
        ResultVolumeLabel,
        CaptureContractLabel
    };
    private const int ResultVolumeCaptureLabelCount = 8;
    private const int WorkspaceHashTokenLength = 24;
    private readonly int _maxCommandOutputLength;

    private long MaxCaptureTransferCharacters =>
        checked((long)_maxCommandOutputLength * DockerCommandCapturePolicy.TransferMultiplier);

    private IReadOnlyList<string> BuildDurableDockerArguments(
        ShellCommand command,
        string workspace,
        string containerName,
        string cacheVolume,
        string network,
        string operationId,
        long deadlineUnixMilliseconds)
    {
        var commandSha256 = DockerCommandCapturePolicy.ComputeCommandSha256(command);
        var resultVolume = GetResultVolume(workspace, operationId);
        var cache = _execution.ContainerCachePath.TrimEnd('/');
        var supervisor = DockerCommandCapturePolicy.BuildSupervisorCommand(
            command,
            operationId,
            commandSha256,
            _maxCommandOutputLength,
            MaxCaptureTransferCharacters,
            _execution.ContainerUser);
        var arguments = new List<string>(supervisor.Count + 70)
        {
            "run",
            "--name", containerName,
            "--label", $"{ManagedLabel}=true",
            "--label", $"{InstanceLabel}={_execution.DockerInstanceId}",
            "--label", $"{ContractLabel}={ContainerContract}",
            "--label", $"{WorkspaceLabel}={cacheVolume}",
            "--label", $"{OperationLabel}={operationId}",
            "--label", $"{DeadlineLabel}={deadlineUnixMilliseconds.ToString(CultureInfo.InvariantCulture)}",
            "--label", $"{CommandSha256Label}={commandSha256}",
            "--label", $"{ResultVolumeLabel}={resultVolume}",
            "--label", $"{CaptureContractLabel}={CommandCaptureContract.Schema}",
            "--log-driver", _execution.DockerLogDriver,
            "--log-opt", $"max-size={_execution.DockerLogMaxSizeMegabytes.ToString(CultureInfo.InvariantCulture)}m",
            "--log-opt", $"max-file={_execution.DockerLogMaxFiles.ToString(CultureInfo.InvariantCulture)}",
            "--pull", _execution.PullPolicy,
            "--workdir", _execution.ContainerWorkspacePath,
            "--user", "0:0",
            "--cap-drop", "ALL",
            "--cap-add", "SETUID",
            "--cap-add", "SETGID",
            "--security-opt", "no-new-privileges:true",
            "--pids-limit", _execution.PidsLimit.ToString(CultureInfo.InvariantCulture),
            "--memory", _execution.MemoryLimitBytes.ToString(CultureInfo.InvariantCulture),
            "--memory-swap", _execution.MemoryLimitBytes.ToString(CultureInfo.InvariantCulture),
            "--cpus", _execution.CpuLimit.ToString(CultureInfo.InvariantCulture),
            "--network", network,
            "--volume", $"{workspace}:{_execution.ContainerWorkspacePath}:rw",
            "--mount", $"type=volume,src={cacheVolume},dst={cache}",
            "--mount", $"type=volume,src={resultVolume},dst={DockerCommandCapturePolicy.ResultMountPath},volume-nocopy",
            "--tmpfs", $"/tmp:rw,nosuid,nodev,noexec,size={_execution.TempFileSystemBytes}"
        };
        foreach (var (name, value) in GetRequiredCaptureEnvironment(cache))
        {
            arguments.Add("--env");
            arguments.Add($"{name}={value}");
        }
        arguments.Add("--read-only");
        arguments.Add(_execution.DockerImage);
        arguments.AddRange(supervisor);
        return arguments;
    }

    private async Task EnsureResultVolumeAsync(
        string workspace,
        string operationId,
        string commandSha256,
        CancellationToken cancellationToken)
    {
        var cacheVolume = GetCacheVolume(workspace);
        var resultVolume = GetResultVolume(workspace, operationId);
        var create = await RunDockerMaintenanceAsync(
            workspace,
            [
                "volume", "create",
                "--driver", "local",
                "--label", $"{ManagedLabel}=true",
                "--label", $"{InstanceLabel}={_execution.DockerInstanceId}",
                "--label", $"{ContractLabel}={ContainerContract}",
                "--label", $"{WorkspaceLabel}={cacheVolume}",
                "--label", $"{OperationLabel}={operationId}",
                "--label", $"{CommandSha256Label}={commandSha256}",
                "--label", $"{ResultVolumeLabel}={resultVolume}",
                "--label", $"{CaptureContractLabel}={CommandCaptureContract.Schema}",
                resultVolume
            ],
            cancellationToken,
            DockerRuntimeOperationKind.CommandDispatch,
            DockerRuntimeAdmissionFreshness.Cached);
        if (!create.IsSuccess)
            throw new IOException("Docker durable result volume creation failed closed.");
        var values = SplitMaintenanceOutput(create.StandardOutput);
        if (values.Count != 1 || !string.Equals(values[0], resultVolume, StringComparison.Ordinal))
            throw new IOException("Docker returned an invalid durable result volume identity.");

        var lookup = await InspectResultVolumeAsync(
            workspace,
            resultVolume,
            cacheVolume,
            operationId,
            commandSha256,
            cancellationToken,
            DockerRuntimeOperationKind.CommandDispatch,
            DockerRuntimeAdmissionFreshness.Cached);
        if (lookup.Status == CaptureVolumeLookupStatus.Conflict)
            throw new DurableOperationIntegrityException("Docker durable result volume identity conflicts with the logical command.");
        if (lookup.Status != CaptureVolumeLookupStatus.Found)
            throw new IOException("Docker durable result volume could not be verified after creation.");
    }

    private async Task<CommandDispatchReconciliation> ReconcileDurableCaptureAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var validation = ValidateDurableCommand(command, externalExecutionIdentity);
        if (validation.ErrorCode is not null)
            return CaptureReconciliation(CommandDispatchReconciliationStatus.IdentityConflict, validation.ErrorCode);

        var commandSha256 = DockerCommandCapturePolicy.ComputeCommandSha256(command);
        var resultVolume = GetResultVolume(validation.Workspace!, validation.OperationId!);
        var network = GetCommandNetworkMode(command);
        if (network is null)
            return CaptureReconciliation(CommandDispatchReconciliationStatus.IdentityConflict, "command-network-mode-invalid");

        var lookup = await FindManagedCaptureContainerAsync(
            command,
            validation.Workspace!,
            validation.CacheVolume!,
            resultVolume,
            validation.OperationId!,
            validation.ContainerName!,
            commandSha256,
            network,
            cancellationToken);
        if (lookup.Status != CaptureContainerLookupStatus.Found)
            return MapCaptureLookup(lookup);

        var inspect = lookup.Inspect!;
        var state = inspect.State!;
        var status = state.Status?.Trim().ToLowerInvariant();
        var stillExecuting = state.Running || status is "created" or "running" or "restarting" or "paused" or "removing";
        if (stillExecuting)
        {
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < lookup.DeadlineUnixMilliseconds!.Value)
                return CaptureReconciliation(CommandDispatchReconciliationStatus.Running, "container-running");

            var remove = await RunDockerMaintenanceAsync(
                validation.Workspace!,
                ["rm", "--force", "--volumes", lookup.ContainerId!],
                cancellationToken,
                DockerRuntimeOperationKind.ReconciliationCleanup,
                DockerRuntimeAdmissionFreshness.Fresh);
            if (!remove.IsSuccess)
                return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, "container-timeout-cleanup-failed");

            var afterTimeout = await FindManagedCaptureContainerAsync(
                command,
                validation.Workspace!,
                validation.CacheVolume!,
                resultVolume,
                validation.OperationId!,
                validation.ContainerName!,
                commandSha256,
                network,
                cancellationToken,
                DockerRuntimeOperationKind.ReconciliationCleanup);
            if (afterTimeout.Status != CaptureContainerLookupStatus.NotFound)
                return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, "container-timeout-cleanup-unconfirmed");

            try
            {
                await RemoveResultVolumeVerifiedAsync(
                    validation.Workspace!,
                    resultVolume,
                    validation.CacheVolume!,
                    validation.OperationId!,
                    commandSha256,
                    cancellationToken,
                    DockerRuntimeOperationKind.ReconciliationCleanup);
            }
            catch (DurableOperationIntegrityException)
            {
                return CaptureReconciliation(CommandDispatchReconciliationStatus.IdentityConflict, "result-volume-timeout-cleanup-conflict");
            }
            catch (IOException)
            {
                return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, "result-volume-timeout-cleanup-unconfirmed");
            }

            return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, "container-deadline-expired-without-receipt");
        }

        if (state.Running || status is not ("exited" or "dead"))
            return CaptureReconciliation(CommandDispatchReconciliationStatus.IdentityConflict, "container-state-unsupported");
        if (!string.IsNullOrEmpty(state.Error))
            return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, "container-runtime-error");

        var volumeLookup = await InspectResultVolumeAsync(
            validation.Workspace!,
            resultVolume,
            validation.CacheVolume!,
            validation.OperationId!,
            commandSha256,
            cancellationToken,
            DockerRuntimeOperationKind.Reconciliation,
            DockerRuntimeAdmissionFreshness.Cached);
        if (volumeLookup.Status == CaptureVolumeLookupStatus.Conflict)
            return CaptureReconciliation(CommandDispatchReconciliationStatus.IdentityConflict, volumeLookup.ErrorCode!);
        if (volumeLookup.Status != CaptureVolumeLookupStatus.Found)
            return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, volumeLookup.ErrorCode!);

        return await ReadCaptureReceiptAsync(
            command,
            inspect,
            resultVolume,
            validation.OperationId!,
            commandSha256,
            validation.Workspace!,
            cancellationToken);
    }

    private async Task<CommandDispatchReconciliation> ReadCaptureReceiptAsync(
        ShellCommand command,
        DockerCaptureContainerInspect inspect,
        string resultVolume,
        string operationId,
        string commandSha256,
        string workspace,
        CancellationToken cancellationToken)
    {
        if (!TryParseDockerTimestamp(inspect.State!.StartedAt, out var containerStartedAt) ||
            !TryParseDockerTimestamp(inspect.State.FinishedAt, out var containerFinishedAt) ||
            containerFinishedAt < containerStartedAt)
            return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, "container-timestamps-invalid");

        var imageDigest = inspect.Image!;
        var manifestRead = await RunDockerReaderAsync(
            workspace,
            imageDigest,
            resultVolume,
            DockerCommandCapturePolicy.BuildReaderCommand("read-manifest"),
            cancellationToken);
        if (!IsValidReaderResult(manifestRead))
            return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, "capture-manifest-read-failed");

        var manifestValidation = DockerCommandCapturePolicy.ValidateManifest(
            manifestRead.StandardOutput,
            operationId,
            commandSha256,
            _maxCommandOutputLength,
            MaxCaptureTransferCharacters,
            containerStartedAt,
            containerFinishedAt,
            DateTimeOffset.UtcNow);
        if (manifestValidation.IsIdentityConflict)
            return CaptureReconciliation(CommandDispatchReconciliationStatus.IdentityConflict, manifestValidation.ErrorCode!);
        if (manifestValidation.Manifest is null)
            return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, manifestValidation.ErrorCode!);

        var stdoutRead = await RunDockerReaderAsync(
            workspace,
            imageDigest,
            resultVolume,
            DockerCommandCapturePolicy.BuildReaderCommand("stdout", _maxCommandOutputLength),
            cancellationToken);
        if (!IsValidReaderResult(stdoutRead))
            return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, "capture-stdout-read-failed");

        var stderrRead = await RunDockerReaderAsync(
            workspace,
            imageDigest,
            resultVolume,
            DockerCommandCapturePolicy.BuildReaderCommand("stderr", _maxCommandOutputLength),
            cancellationToken);
        if (!IsValidReaderResult(stderrRead))
            return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, "capture-stderr-read-failed");

        var manifest = manifestValidation.Manifest;
        var streamError = DockerCommandCapturePolicy.ValidateStreams(
            manifest,
            stdoutRead.StandardOutput,
            stderrRead.StandardOutput,
            _maxCommandOutputLength);
        if (streamError is not null)
            return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, streamError);

        var expectedContainerExitCode = manifest.CaptureFailureCode is null
            ? manifest.ExitCode
            : CommandCaptureContract.CaptureFailureExitCode;
        if (expectedContainerExitCode is null || inspect.State.ExitCode != expectedContainerExitCode.Value)
            return CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, "capture-container-exit-mismatch");

        if (manifest.CaptureFailureCode is not null)
        {
            return CaptureReconciliation(
                CommandDispatchReconciliationStatus.Unavailable,
                $"capture-supervisor-{manifest.CaptureFailureCode}");
        }

        var result = CreateLogicalResult(
            command,
            manifest.ExitCode == 0
                ? CommandExecutionStatus.Succeeded
                : CommandExecutionStatus.Failed,
            manifest.ExitCode,
            stdoutRead.StandardOutput,
            stderrRead.StandardOutput,
            manifest.FinishedAtUtc - manifest.StartedAtUtc);
        return new CommandDispatchReconciliation
        {
            Status = CommandDispatchReconciliationStatus.Completed,
            Result = result
        };
    }

    private async Task<CommandResult> RunDockerReaderAsync(
        string workspace,
        string imageDigest,
        string resultVolume,
        IReadOnlyList<string> readerCommand,
        CancellationToken cancellationToken)
    {
        var admission = await _runtimeAdmissionGate.CheckAsync(
            DockerRuntimeOperationKind.Reconciliation,
            DockerRuntimeAdmissionFreshness.Cached,
            cancellationToken);
        if (!admission.CanExecute)
        {
            return new CommandResult
            {
                Status = CommandExecutionStatus.Rejected,
                FileName = "docker",
                StandardError = "Docker runtime safety admission denied the artifact reader."
            };
        }

        var arguments = new List<string>(readerCommand.Count + 28)
        {
            "run", "--rm",
            "--log-driver", "none",
            "--pull", "never",
            "--user", "0:0",
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges:true",
            "--network", "none",
            "--read-only",
            "--pids-limit", "64",
            "--memory", "134217728",
            "--memory-swap", "134217728",
            "--cpus", "1",
            "--mount", $"type=volume,src={resultVolume},dst={DockerCommandCapturePolicy.ResultMountPath},readonly",
            "--env", "DOTNET_CLI_TELEMETRY_OPTOUT=1",
            "--env", "DOTNET_NOLOGO=1",
            imageDigest
        };
        arguments.AddRange(readerCommand);
        var workingDirectory = Directory.Exists(workspace) ? workspace : Path.GetTempPath();
        var logicalCommand = new ShellCommand(
            _execution.DockerExecutable,
            arguments,
            workingDirectory,
            TimeSpan.FromSeconds(Math.Clamp(_execution.CleanupTimeoutSeconds, 1, 120)));
        return await _runner.RunAsync(
            _clientInvocationPolicy.CreateInvocation(arguments, workingDirectory) with
            {
                RequireCompleteOutput = true,
                RequireUtf8Output = true
            },
            logicalCommand,
            cleanup: null,
            cancellationToken);
    }

    private static bool IsValidReaderResult(CommandResult result) =>
        result.Status == CommandExecutionStatus.Succeeded &&
        result.ExitCode == 0 &&
        result.StandardError.Length == 0;

    private async Task<CaptureContainerLookup> FindManagedCaptureContainerAsync(
        ShellCommand command,
        string workspace,
        string cacheVolume,
        string resultVolume,
        string operationId,
        string expectedContainerName,
        string commandSha256,
        string expectedNetwork,
        CancellationToken cancellationToken,
        DockerRuntimeOperationKind admissionOperation = DockerRuntimeOperationKind.Reconciliation)
    {
        var list = await RunDockerMaintenanceAsync(
            workspace,
            [
                "ps", "--all",
                "--filter", $"label={ManagedLabel}=true",
                "--filter", $"label={InstanceLabel}={_execution.DockerInstanceId}",
                "--filter", $"label={OperationLabel}={operationId}",
                "--filter", $"label={CaptureContractLabel}={CommandCaptureContract.Schema}",
                "--format", "{{.ID}}\t{{.Names}}"
            ],
            cancellationToken,
            admissionOperation,
            DockerRuntimeAdmissionFreshness.Cached);
        if (!list.IsSuccess)
            return CaptureContainerLookup.Unavailable("container-list-unavailable");

        var rows = SplitMaintenanceOutput(list.StandardOutput);
        if (rows.Count == 0)
        {
            var byName = await RunDockerMaintenanceAsync(
                workspace,
                [
                    "ps", "--all",
                    "--filter", $"name=^/{expectedContainerName}$",
                    "--format", "{{.ID}}\t{{.Names}}"
                ],
                cancellationToken,
                admissionOperation,
                DockerRuntimeAdmissionFreshness.Cached);
            if (!byName.IsSuccess)
                return CaptureContainerLookup.Unavailable("container-name-list-unavailable");
            var nameRows = SplitMaintenanceOutput(byName.StandardOutput);
            if (nameRows.Count != 0)
                return CaptureContainerLookup.Conflict("container-name-identity-conflict");
            return CaptureContainerLookup.NotFound();
        }
        if (rows.Count != 1) return CaptureContainerLookup.Conflict("container-identity-not-unique");
        var fields = rows[0].Split('\t');
        if (fields.Length != 2 || !SafeContainerId.IsMatch(fields[0]) ||
            !string.Equals(fields[1], expectedContainerName, StringComparison.Ordinal))
            return CaptureContainerLookup.Conflict("container-list-identity-mismatch");

        var inspectResult = await RunDockerMaintenanceAsync(
            workspace,
            ["inspect", fields[0]],
            cancellationToken,
            admissionOperation,
            DockerRuntimeAdmissionFreshness.Cached);
        if (!inspectResult.IsSuccess)
            return CaptureContainerLookup.Unavailable("container-inspect-unavailable");

        DockerCaptureContainerInspect[]? inspections;
        try
        {
            using var document = JsonDocument.Parse(inspectResult.StandardOutput, new JsonDocumentOptions { MaxDepth = 32 });
            if (HasDuplicateJsonProperties(document.RootElement))
                return CaptureContainerLookup.Conflict("container-inspect-invalid-json");
            inspections = JsonSerializer.Deserialize<DockerCaptureContainerInspect[]>(inspectResult.StandardOutput);
        }
        catch (JsonException)
        {
            return CaptureContainerLookup.Conflict("container-inspect-invalid-json");
        }
        if (inspections is not { Length: 1 } || inspections[0] is null)
            return CaptureContainerLookup.Conflict("container-inspect-cardinality-invalid");

        var inspect = inspections[0];
        var containerId = inspect.Id?.ToLowerInvariant();
        var containerName = inspect.Name?.TrimStart('/');
        var config = inspect.Config;
        var host = inspect.HostConfig;
        var labels = config?.Labels;
        var supervisor = DockerCommandCapturePolicy.BuildSupervisorCommand(
            command,
            operationId,
            commandSha256,
            _maxCommandOutputLength,
            MaxCaptureTransferCharacters,
            _execution.ContainerUser);
        if (containerId is null || !SafeContainerId.IsMatch(containerId) ||
            !containerId.StartsWith(fields[0], StringComparison.Ordinal) ||
            !string.Equals(containerName, expectedContainerName, StringComparison.Ordinal) ||
            inspect.State is null || config is null || host is null ||
            !string.Equals(config.Image, _execution.DockerImage, StringComparison.Ordinal) ||
            !string.Equals(config.User, "0:0", StringComparison.Ordinal) ||
            !string.Equals(config.WorkingDir, _execution.ContainerWorkspacePath, StringComparison.Ordinal) ||
            config.Entrypoint is { Count: > 0 } ||
            !SequenceEqual(config.Cmd, supervisor) ||
            inspect.Image is null || !SafeImageDigest.IsMatch(inspect.Image))
            return CaptureContainerLookup.Conflict("container-inspect-identity-mismatch");
        if (!HasExpectedLogPolicy(host.LogConfig))
            return CaptureContainerLookup.Conflict("container-inspect-log-policy-mismatch");
        if (!HasExpectedCaptureIsolation(host, expectedNetwork))
            return CaptureContainerLookup.Conflict("container-inspect-isolation-mismatch");
        if (!HasExpectedNetworkAttachments(inspect.NetworkSettings, expectedNetwork))
            return CaptureContainerLookup.Conflict("container-inspect-network-mismatch");
        if (!HasExpectedCaptureMounts(inspect.Mounts, workspace, cacheVolume, resultVolume) ||
            !HasExpectedCaptureTmpfs(host.Tmpfs))
            return CaptureContainerLookup.Conflict("container-inspect-mounts-mismatch");
        if (labels is null ||
            !HasExpectedCaptureLabels(labels, cacheVolume, resultVolume, operationId, commandSha256) ||
            HasUnexpectedReservedContainerLabel(labels) ||
            !labels.TryGetValue(DeadlineLabel, out var deadlineText) ||
            !long.TryParse(deadlineText, NumberStyles.None, CultureInfo.InvariantCulture, out var deadline) ||
            deadline <= 0)
            return CaptureContainerLookup.Conflict("container-inspect-labels-mismatch");

        var imageEnvironment = await InspectCaptureImageEnvironmentAsync(
            workspace,
            inspect.Image,
            cancellationToken,
            admissionOperation);
        if (imageEnvironment.Environment is null)
        {
            return imageEnvironment.IsConflict
                ? CaptureContainerLookup.Conflict(imageEnvironment.ErrorCode!)
                : CaptureContainerLookup.Unavailable(imageEnvironment.ErrorCode!);
        }
        if (!HasExpectedCaptureEnvironment(config.Env, imageEnvironment.Environment, _execution.ContainerCachePath.TrimEnd('/')))
            return CaptureContainerLookup.Conflict("container-inspect-environment-mismatch");

        return CaptureContainerLookup.Found(containerId, inspect, deadline);
    }

    private bool HasExpectedCaptureLabels(
        IReadOnlyDictionary<string, string> labels,
        string cacheVolume,
        string resultVolume,
        string operationId,
        string commandSha256) =>
        labels.TryGetValue(ManagedLabel, out var managed) && managed == "true" &&
        labels.TryGetValue(InstanceLabel, out var instance) &&
        string.Equals(instance, _execution.DockerInstanceId, StringComparison.Ordinal) &&
        labels.TryGetValue(ContractLabel, out var contract) && contract == ContainerContract &&
        labels.TryGetValue(WorkspaceLabel, out var workspace) && workspace == cacheVolume &&
        labels.TryGetValue(OperationLabel, out var operation) && operation == operationId &&
        labels.TryGetValue(CommandSha256Label, out var command) && command == commandSha256 &&
        labels.TryGetValue(ResultVolumeLabel, out var volume) && volume == resultVolume &&
        labels.TryGetValue(CaptureContractLabel, out var capture) && capture == CommandCaptureContract.Schema;

    private static bool HasUnexpectedReservedContainerLabel(IReadOnlyDictionary<string, string> labels) =>
        labels.Keys.Any(label =>
            label.StartsWith(CaptureLabelNamespace, StringComparison.Ordinal) &&
            !ContainerCaptureLabelNames.Contains(label));

    private bool HasExpectedCaptureIsolation(DockerCaptureHostConfig host, string expectedNetwork) =>
        !host.Privileged &&
        !host.AutoRemove &&
        host.ReadonlyRootfs &&
        !host.PublishAllPorts &&
        host.OomKillDisable is not true &&
        host.Init is not true &&
        ExactSet(host.CapDrop, ["ALL"]) &&
        ExactSet(host.CapAdd, ["SETUID", "SETGID"]) &&
        ExactSet(host.SecurityOpt, ["no-new-privileges:true"]) &&
        string.Equals(host.NetworkMode, expectedNetwork, StringComparison.Ordinal) &&
        string.IsNullOrEmpty(host.PidMode) &&
        host.IpcMode is null or "" or "private" &&
        string.IsNullOrEmpty(host.UTSMode) &&
        string.IsNullOrEmpty(host.UsernsMode) &&
        host.CgroupnsMode is null or "" or "private" &&
        host.PidsLimit == _execution.PidsLimit &&
        host.Memory == _execution.MemoryLimitBytes &&
        host.MemorySwap == _execution.MemoryLimitBytes &&
        host.NanoCpus == decimal.ToInt64(_execution.CpuLimit * 1_000_000_000m) &&
        IsNullOrEmpty(host.Devices) &&
        IsNullOrEmpty(host.DeviceRequests) &&
        IsNullOrEmpty(host.GroupAdd) &&
        IsNullOrEmpty(host.Links) &&
        IsNullOrEmpty(host.ExtraHosts) &&
        IsNullOrEmpty(host.PortBindings) &&
        (host.RestartPolicy is null ||
         ((string.IsNullOrEmpty(host.RestartPolicy.Name) || host.RestartPolicy.Name == "no") &&
          host.RestartPolicy.MaximumRetryCount == 0));

    private bool HasExpectedCaptureMounts(
        IReadOnlyList<DockerCaptureMount>? mounts,
        string workspace,
        string cacheVolume,
        string resultVolume)
    {
        if (mounts is null || mounts.Count is < 3 or > 4) return false;
        var byDestination = new Dictionary<string, DockerCaptureMount>(StringComparer.Ordinal);
        foreach (var mount in mounts)
        {
            if (mount is null || string.IsNullOrEmpty(mount.Destination) || !byDestination.TryAdd(mount.Destination, mount))
                return false;
        }
        if (byDestination.Keys.Any(destination =>
                destination != _execution.ContainerWorkspacePath &&
                destination != _execution.ContainerCachePath.TrimEnd('/') &&
                destination != DockerCommandCapturePolicy.ResultMountPath &&
                destination != "/tmp"))
            return false;

        if (!byDestination.TryGetValue(_execution.ContainerWorkspacePath, out var workspaceMount) ||
            !string.Equals(workspaceMount.Type, "bind", StringComparison.Ordinal) ||
            !workspaceMount.RW ||
            !SameBindSource(workspaceMount.Source, workspace))
            return false;

        var cachePath = _execution.ContainerCachePath.TrimEnd('/');
        if (!byDestination.TryGetValue(cachePath, out var cacheMount) ||
            !string.Equals(cacheMount.Type, "volume", StringComparison.Ordinal) ||
            !string.Equals(cacheMount.Name, cacheVolume, StringComparison.Ordinal) ||
            !cacheMount.RW)
            return false;

        if (!byDestination.TryGetValue(DockerCommandCapturePolicy.ResultMountPath, out var resultMount) ||
            !string.Equals(resultMount.Type, "volume", StringComparison.Ordinal) ||
            !string.Equals(resultMount.Name, resultVolume, StringComparison.Ordinal) ||
            !resultMount.RW)
            return false;

        return !byDestination.TryGetValue("/tmp", out var tempMount) ||
               string.Equals(tempMount.Type, "tmpfs", StringComparison.Ordinal) && tempMount.RW;
    }

    private bool HasExpectedCaptureTmpfs(IReadOnlyDictionary<string, string>? tmpfs)
    {
        if (tmpfs is null || tmpfs.Count != 1 || !tmpfs.TryGetValue("/tmp", out var options) ||
            string.IsNullOrEmpty(options))
            return false;
        var actual = options.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return ExactSet(
            actual,
            ["rw", "nosuid", "nodev", "noexec", $"size={_execution.TempFileSystemBytes.ToString(CultureInfo.InvariantCulture)}"]);
    }

    private static bool SameBindSource(string? actual, string expected)
    {
        if (string.IsNullOrEmpty(actual)) return false;
        try
        {
            var actualPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual));
            var expectedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected));
            return string.Equals(
                actualPath,
                expectedPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool HasExpectedNetworkAttachments(
        DockerCaptureNetworkSettings? settings,
        string expectedNetwork) =>
        settings?.Networks is { Count: 1 } networks &&
        networks.TryGetValue(expectedNetwork, out var endpoint) && endpoint.ValueKind == JsonValueKind.Object;

    private static bool IsNullOrEmpty<T>(IReadOnlyCollection<T>? values) => values is null || values.Count == 0;

    private static bool IsNullOrEmpty<TKey, TValue>(IReadOnlyDictionary<TKey, TValue>? values)
        where TKey : notnull => values is null || values.Count == 0;

    private static IReadOnlyList<(string Name, string Value)> GetRequiredCaptureEnvironment(string cache) =>
    [
        ("HOME", cache),
        ("DOTNET_CLI_HOME", $"{cache}/.dotnet"),
        ("NUGET_PACKAGES", $"{cache}/.nuget/packages"),
        ("NUGET_HTTP_CACHE_PATH", $"{cache}/.local/share/NuGet/http-cache"),
        ("DOTNET_CLI_TELEMETRY_OPTOUT", "1"),
        ("DOTNET_NOLOGO", "1")
    ];

    private static bool HasExpectedCaptureEnvironment(
        IReadOnlyList<string>? actualValues,
        IReadOnlyList<string> imageValues,
        string cache)
    {
        if (!TryParseEnvironment(imageValues, out var expected) ||
            !TryParseEnvironment(actualValues, out var actual) ||
            expected.Keys.Any(IsDangerousCaptureEnvironmentName) ||
            actual.Keys.Any(IsDangerousCaptureEnvironmentName))
            return false;

        foreach (var (name, value) in GetRequiredCaptureEnvironment(cache))
            expected[name] = value;
        return actual.Count == expected.Count &&
               expected.All(entry => actual.TryGetValue(entry.Key, out var value) &&
                                     string.Equals(value, entry.Value, StringComparison.Ordinal));
    }

    private static bool TryParseEnvironment(
        IReadOnlyList<string>? values,
        out Dictionary<string, string> environment)
    {
        environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (values is null || values.Count > 256) return false;
        foreach (var entry in values)
        {
            if (entry is null || entry.Length is <= 1 or > 8_192 || entry.IndexOfAny(['\0', '\r', '\n']) >= 0)
                return false;
            var separator = entry.IndexOf('=');
            if (separator is <= 0 or > 256) return false;
            if (!environment.TryAdd(entry[..separator], entry[(separator + 1)..])) return false;
        }
        return true;
    }

    private static bool IsDangerousCaptureEnvironmentName(string name) =>
        name.Equals("LD_PRELOAD", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("LD_AUDIT", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("LD_LIBRARY_PATH", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("DOTNET_STARTUP_HOOKS", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("DOTNET_ADDITIONAL_DEPS", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("DOTNET_SHARED_STORE", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("DOTNET_HOST_PATH", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("DOTNET_ROOT", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("DOTNET_ROOT_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("COR_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase);

    private async Task<CaptureImageEnvironmentLookup> InspectCaptureImageEnvironmentAsync(
        string workspace,
        string imageDigest,
        CancellationToken cancellationToken,
        DockerRuntimeOperationKind operation)
    {
        var result = await RunDockerMaintenanceAsync(
            workspace,
            ["image", "inspect", "--format", "{{json .Config.Env}}", imageDigest],
            cancellationToken,
            operation,
            DockerRuntimeAdmissionFreshness.Cached);
        if (!result.IsSuccess || result.StandardError.Length != 0)
            return CaptureImageEnvironmentLookup.Unavailable("capture-image-environment-unavailable");
        if (result.StandardOutput.Length is <= 0 or > CommandCaptureContract.MaximumManifestUtf8Bytes)
            return CaptureImageEnvironmentLookup.Conflict("capture-image-environment-invalid");

        List<string>? environment;
        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return CaptureImageEnvironmentLookup.Conflict("capture-image-environment-invalid");
            environment = JsonSerializer.Deserialize<List<string>>(result.StandardOutput);
        }
        catch (JsonException)
        {
            return CaptureImageEnvironmentLookup.Conflict("capture-image-environment-invalid");
        }
        if (!TryParseEnvironment(environment, out _))
            return CaptureImageEnvironmentLookup.Conflict("capture-image-environment-invalid");
        return CaptureImageEnvironmentLookup.Found(environment!);
    }

    private async Task<CaptureVolumeLookup> InspectResultVolumeAsync(
        string workspace,
        string resultVolume,
        string cacheVolume,
        string operationId,
        string commandSha256,
        CancellationToken cancellationToken,
        DockerRuntimeOperationKind operation,
        DockerRuntimeAdmissionFreshness freshness)
    {
        if (!SafeResultVolumeName.IsMatch(resultVolume))
            return CaptureVolumeLookup.Conflict("result-volume-name-invalid");
        var list = await RunDockerMaintenanceAsync(
            workspace,
            ["volume", "ls", "--quiet", "--filter", $"name=^{resultVolume}$"],
            cancellationToken,
            operation,
            freshness);
        if (!list.IsSuccess)
            return CaptureVolumeLookup.Unavailable("result-volume-list-unavailable");
        var names = SplitMaintenanceOutput(list.StandardOutput);
        if (names.Count == 0) return CaptureVolumeLookup.NotFound();
        if (names.Count != 1 || !string.Equals(names[0], resultVolume, StringComparison.Ordinal))
            return CaptureVolumeLookup.Conflict("result-volume-list-identity-mismatch");

        var result = await RunDockerMaintenanceAsync(
            workspace,
            ["volume", "inspect", resultVolume],
            cancellationToken,
            operation,
            freshness);
        if (!result.IsSuccess)
            return CaptureVolumeLookup.Unavailable("result-volume-inspect-unavailable");

        DockerCaptureVolumeInspect[]? inspections;
        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput, new JsonDocumentOptions { MaxDepth = 16 });
            if (HasDuplicateJsonProperties(document.RootElement))
                return CaptureVolumeLookup.Conflict("result-volume-inspect-invalid-json");
            inspections = JsonSerializer.Deserialize<DockerCaptureVolumeInspect[]>(result.StandardOutput);
        }
        catch (JsonException)
        {
            return CaptureVolumeLookup.Conflict("result-volume-inspect-invalid-json");
        }
        if (inspections is not { Length: 1 } || inspections[0] is null)
            return CaptureVolumeLookup.Conflict("result-volume-inspect-cardinality-invalid");
        var inspect = inspections[0];
        if (!string.Equals(inspect.Name, resultVolume, StringComparison.Ordinal) ||
            !string.Equals(inspect.Driver, "local", StringComparison.Ordinal) ||
            !string.Equals(inspect.Scope, "local", StringComparison.Ordinal) ||
            inspect.Labels is null ||
            inspect.Labels.Count != ResultVolumeCaptureLabelCount ||
            !HasExpectedCaptureLabels(inspect.Labels, cacheVolume, resultVolume, operationId, commandSha256))
            return CaptureVolumeLookup.Conflict("result-volume-inspect-identity-mismatch");
        return CaptureVolumeLookup.Found(inspect);
    }

    private async Task RemoveResultVolumeVerifiedAsync(
        string workspace,
        string resultVolume,
        string cacheVolume,
        string operationId,
        string commandSha256,
        CancellationToken cancellationToken,
        DockerRuntimeOperationKind operation)
    {
        var before = await InspectResultVolumeAsync(
            workspace,
            resultVolume,
            cacheVolume,
            operationId,
            commandSha256,
            cancellationToken,
            operation,
            DockerRuntimeAdmissionFreshness.Cached);
        if (before.Status == CaptureVolumeLookupStatus.NotFound) return;
        if (before.Status == CaptureVolumeLookupStatus.Conflict)
            throw new DurableOperationIntegrityException("Docker result volume cleanup found a conflicting identity.");
        if (before.Status != CaptureVolumeLookupStatus.Found)
            throw new IOException("Docker result volume lookup is unavailable during cleanup.");

        var remove = await RunDockerMaintenanceAsync(
            workspace,
            ["volume", "rm", "--force", resultVolume],
            cancellationToken,
            operation,
            DockerRuntimeAdmissionFreshness.Fresh);
        if (!remove.IsSuccess)
            throw new IOException("Docker result volume removal failed.");

        var after = await InspectResultVolumeAsync(
            workspace,
            resultVolume,
            cacheVolume,
            operationId,
            commandSha256,
            cancellationToken,
            operation,
            DockerRuntimeAdmissionFreshness.Cached);
        if (after.Status != CaptureVolumeLookupStatus.NotFound)
            throw new IOException("Docker result volume cleanup could not be verified.");
    }

    private async Task CleanupExternalCaptureAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var validation = ValidateDurableCommand(command, externalExecutionIdentity);
        if (validation.ErrorCode is not null)
            throw new DurableOperationIntegrityException("Durable Docker cleanup identity does not match the logical command.");
        var commandSha256 = DockerCommandCapturePolicy.ComputeCommandSha256(command);
        var resultVolume = GetResultVolume(validation.Workspace!, validation.OperationId!);
        var network = GetCommandNetworkMode(command) ??
            throw new DurableOperationIntegrityException("Durable Docker cleanup network identity is invalid.");
        var lookup = await FindManagedCaptureContainerAsync(
            command,
            validation.Workspace!,
            validation.CacheVolume!,
            resultVolume,
            validation.OperationId!,
            validation.ContainerName!,
            commandSha256,
            network,
            cancellationToken,
            DockerRuntimeOperationKind.ExternalCleanup);
        if (lookup.Status == CaptureContainerLookupStatus.Unavailable)
            throw new IOException("Durable Docker container lookup is unavailable during cleanup.");
        if (lookup.Status == CaptureContainerLookupStatus.Conflict)
            throw new DurableOperationIntegrityException("Durable Docker cleanup found a conflicting container identity.");
        if (lookup.Status == CaptureContainerLookupStatus.Found)
        {
            var remove = await RunDockerMaintenanceAsync(
                validation.Workspace!,
                ["rm", "--force", "--volumes", lookup.ContainerId!],
                cancellationToken,
                DockerRuntimeOperationKind.ExternalCleanup,
                DockerRuntimeAdmissionFreshness.Fresh);
            if (!remove.IsSuccess)
                throw new IOException("Durable Docker container removal failed.");
            var remaining = await FindManagedCaptureContainerAsync(
                command,
                validation.Workspace!,
                validation.CacheVolume!,
                resultVolume,
                validation.OperationId!,
                validation.ContainerName!,
                commandSha256,
                network,
                cancellationToken,
                DockerRuntimeOperationKind.ExternalCleanup);
            if (remaining.Status != CaptureContainerLookupStatus.NotFound)
                throw new IOException("Durable Docker container cleanup could not be verified.");
        }

        await RemoveResultVolumeVerifiedAsync(
            validation.Workspace!,
            resultVolume,
            validation.CacheVolume!,
            validation.OperationId!,
            commandSha256,
            cancellationToken,
            DockerRuntimeOperationKind.ExternalCleanup);
    }

    private async Task CleanupWorkspaceResultVolumesAsync(
        string workspace,
        string cacheVolume,
        CancellationToken maintenanceToken,
        CancellationToken callerToken)
    {
        var names = await ListWorkspaceResultVolumesAsync(workspace, cacheVolume, maintenanceToken, callerToken);
        foreach (var resultVolume in names)
        {
            var operationId = GetOperationIdFromResultVolume(resultVolume, workspace);
            var identity = await ReadResultVolumeLabelAsync(
                workspace,
                resultVolume,
                CommandSha256Label,
                maintenanceToken,
                callerToken);
            if (!CommandCaptureContract.IsLowerSha256(identity))
                throw new WorkspaceIntegrityException("A managed Docker result volume has an invalid command identity.");
            await RemoveResultVolumeVerifiedAsync(
                workspace,
                resultVolume,
                cacheVolume,
                operationId,
                identity,
                maintenanceToken,
                DockerRuntimeOperationKind.WorkspaceCleanup);
        }

        var remaining = await ListWorkspaceResultVolumesAsync(workspace, cacheVolume, maintenanceToken, callerToken);
        if (remaining.Count != 0)
            throw new IOException("Managed Docker result volumes still exist after workspace cleanup.");
    }

    private async Task<IReadOnlyList<string>> ListWorkspaceResultVolumesAsync(
        string workspace,
        string cacheVolume,
        CancellationToken maintenanceToken,
        CancellationToken callerToken)
    {
        var result = await RunDockerMaintenanceAsync(
            workspace,
            [
                "volume", "ls", "--quiet",
                "--filter", $"label={ManagedLabel}=true",
                "--filter", $"label={InstanceLabel}={_execution.DockerInstanceId}",
                "--filter", $"label={ContractLabel}={ContainerContract}",
                "--filter", $"label={WorkspaceLabel}={cacheVolume}",
                "--filter", $"label={CaptureContractLabel}={CommandCaptureContract.Schema}"
            ],
            maintenanceToken,
            DockerRuntimeOperationKind.WorkspaceCleanup,
            DockerRuntimeAdmissionFreshness.Cached);
        EnsureMaintenanceSucceeded(result, "list managed Docker result volumes", callerToken);
        var names = SplitMaintenanceOutput(result.StandardOutput);
        if (names.Any(name => !SafeResultVolumeName.IsMatch(name)))
            throw new IOException("Docker returned an invalid result volume name during workspace cleanup.");
        return names.Distinct(StringComparer.Ordinal).ToArray();
    }

    private async Task<string> ReadResultVolumeLabelAsync(
        string workspace,
        string resultVolume,
        string label,
        CancellationToken maintenanceToken,
        CancellationToken callerToken)
    {
        var result = await RunDockerMaintenanceAsync(
            workspace,
            ["volume", "inspect", "--format", $"{{{{ index .Labels \"{label}\" }}}}", resultVolume],
            maintenanceToken,
            DockerRuntimeOperationKind.WorkspaceCleanup,
            DockerRuntimeAdmissionFreshness.Cached);
        EnsureMaintenanceSucceeded(result, "inspect a managed Docker result volume label", callerToken);
        var values = SplitMaintenanceOutput(result.StandardOutput);
        if (values.Count != 1) throw new IOException("Docker returned an invalid result volume label.");
        return values[0];
    }

    private string GetOperationIdFromResultVolume(string resultVolume, string workspace)
    {
        var prefix = $"codingagent-result-{_instanceResourceToken}-{GetWorkspaceHashToken(workspace)}-";
        if (!resultVolume.StartsWith(prefix, StringComparison.Ordinal))
            throw new WorkspaceIntegrityException("A managed Docker result volume name does not match the workspace identity.");
        var operationId = resultVolume[prefix.Length..];
        if (!SafeOperationId.IsMatch(operationId) || !string.Equals(resultVolume, GetResultVolume(workspace, operationId), StringComparison.Ordinal))
            throw new WorkspaceIntegrityException("A managed Docker result volume operation identity is invalid.");
        return operationId;
    }

    private string? GetCommandNetworkMode(ShellCommand command)
    {
        var isRestore = command.Arguments.Count > 0 &&
                        command.Arguments[0].Equals("restore", StringComparison.OrdinalIgnoreCase);
        var network = isRestore ? _execution.RestoreNetworkMode : _execution.NetworkMode;
        return SafeMode.IsMatch(network) && !network.Equals("host", StringComparison.OrdinalIgnoreCase)
            ? network
            : null;
    }

    private string GetResultVolume(string workspace, string operationId) =>
        $"codingagent-result-{_instanceResourceToken}-{GetWorkspaceHashToken(workspace)}-{operationId}";

    private static string GetWorkspaceHashToken(string workspace) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspace))).ToLowerInvariant()[..WorkspaceHashTokenLength];

    private static CommandDispatchReconciliation CaptureReconciliation(
        CommandDispatchReconciliationStatus status,
        string errorCode) => new()
        {
            Status = status,
            ErrorCode = errorCode
        };

    private static CommandDispatchReconciliation MapCaptureLookup(CaptureContainerLookup lookup) =>
        lookup.Status switch
        {
            CaptureContainerLookupStatus.NotFound => CaptureReconciliation(CommandDispatchReconciliationStatus.NotFound, lookup.ErrorCode!),
            CaptureContainerLookupStatus.Conflict => CaptureReconciliation(CommandDispatchReconciliationStatus.IdentityConflict, lookup.ErrorCode!),
            CaptureContainerLookupStatus.Unavailable => CaptureReconciliation(CommandDispatchReconciliationStatus.Unavailable, lookup.ErrorCode!),
            _ => throw new InvalidOperationException("Found Docker capture lookup must be handled by the caller.")
        };

    private static bool TryParseDockerTimestamp(string? value, out DateTimeOffset timestamp)
    {
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp))
        {
            timestamp = timestamp.ToUniversalTime();
            return timestamp >= DateTimeOffset.UnixEpoch;
        }
        timestamp = default;
        return false;
    }

    private static bool SequenceEqual(IReadOnlyList<string>? actual, IReadOnlyList<string> expected) =>
        actual is not null && actual.SequenceEqual(expected, StringComparer.Ordinal);

    private static bool ExactSet(IReadOnlyList<string>? actual, IReadOnlyList<string> expected)
    {
        if (actual is null || actual.Count != expected.Count) return false;
        var values = new HashSet<string>(actual, StringComparer.Ordinal);
        return values.Count == expected.Count && values.SetEquals(expected);
    }

    private static bool HasDuplicateJsonProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name) || HasDuplicateJsonProperties(property.Value)) return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (HasDuplicateJsonProperties(item)) return true;
            }
        }
        return false;
    }

    private enum CaptureContainerLookupStatus : byte
    {
        Found = 0,
        NotFound = 1,
        Conflict = 2,
        Unavailable = 3
    }

    private sealed record CaptureContainerLookup(
        CaptureContainerLookupStatus Status,
        string? ContainerId,
        DockerCaptureContainerInspect? Inspect,
        long? DeadlineUnixMilliseconds,
        string? ErrorCode)
    {
        public static CaptureContainerLookup Found(string id, DockerCaptureContainerInspect inspect, long deadline) =>
            new(CaptureContainerLookupStatus.Found, id, inspect, deadline, null);
        public static CaptureContainerLookup NotFound() =>
            new(CaptureContainerLookupStatus.NotFound, null, null, null, "container-not-found");
        public static CaptureContainerLookup Conflict(string error) =>
            new(CaptureContainerLookupStatus.Conflict, null, null, null, error);
        public static CaptureContainerLookup Unavailable(string error) =>
            new(CaptureContainerLookupStatus.Unavailable, null, null, null, error);
    }

    private sealed record CaptureImageEnvironmentLookup(
        IReadOnlyList<string>? Environment,
        string? ErrorCode,
        bool IsConflict)
    {
        public static CaptureImageEnvironmentLookup Found(IReadOnlyList<string> environment) =>
            new(environment, null, false);
        public static CaptureImageEnvironmentLookup Conflict(string error) =>
            new(null, error, true);
        public static CaptureImageEnvironmentLookup Unavailable(string error) =>
            new(null, error, false);
    }

    private enum CaptureVolumeLookupStatus : byte
    {
        Found = 0,
        NotFound = 1,
        Conflict = 2,
        Unavailable = 3
    }

    private sealed record CaptureVolumeLookup(
        CaptureVolumeLookupStatus Status,
        DockerCaptureVolumeInspect? Inspect,
        string? ErrorCode)
    {
        public static CaptureVolumeLookup Found(DockerCaptureVolumeInspect inspect) =>
            new(CaptureVolumeLookupStatus.Found, inspect, null);
        public static CaptureVolumeLookup NotFound() =>
            new(CaptureVolumeLookupStatus.NotFound, null, "result-volume-not-found");
        public static CaptureVolumeLookup Conflict(string error) =>
            new(CaptureVolumeLookupStatus.Conflict, null, error);
        public static CaptureVolumeLookup Unavailable(string error) =>
            new(CaptureVolumeLookupStatus.Unavailable, null, error);
    }

    private sealed record DockerCaptureContainerInspect
    {
        public string? Id { get; init; }
        public string? Name { get; init; }
        public string? Image { get; init; }
        public DockerCaptureConfig? Config { get; init; }
        public DockerCaptureHostConfig? HostConfig { get; init; }
        public DockerCaptureState? State { get; init; }
        public DockerCaptureNetworkSettings? NetworkSettings { get; init; }
        public List<DockerCaptureMount>? Mounts { get; init; }
    }

    private sealed record DockerCaptureConfig
    {
        public string? Image { get; init; }
        public string? User { get; init; }
        public string? WorkingDir { get; init; }
        public List<string>? Cmd { get; init; }
        public List<string>? Entrypoint { get; init; }
        public List<string>? Env { get; init; }
        public Dictionary<string, string>? Labels { get; init; }
    }

    private sealed record DockerCaptureHostConfig
    {
        public DockerContainerLogConfig? LogConfig { get; init; }
        // Absence is not evidence of a safe false value; require the native inspect observation.
        [JsonRequired]
        public bool Privileged { get; init; }
        [JsonRequired]
        public bool AutoRemove { get; init; }
        [JsonRequired]
        public bool ReadonlyRootfs { get; init; }
        [JsonRequired]
        public bool PublishAllPorts { get; init; }
        public bool? OomKillDisable { get; init; }
        public bool? Init { get; init; }
        public List<string>? CapAdd { get; init; }
        public List<string>? CapDrop { get; init; }
        public List<string>? SecurityOpt { get; init; }
        public string? NetworkMode { get; init; }
        public string? PidMode { get; init; }
        public string? IpcMode { get; init; }
        public string? UTSMode { get; init; }
        public string? UsernsMode { get; init; }
        public string? CgroupnsMode { get; init; }
        public long PidsLimit { get; init; }
        public long Memory { get; init; }
        public long MemorySwap { get; init; }
        public long NanoCpus { get; init; }
        public List<JsonElement>? Devices { get; init; }
        public List<JsonElement>? DeviceRequests { get; init; }
        public List<string>? GroupAdd { get; init; }
        public List<string>? Links { get; init; }
        public List<string>? ExtraHosts { get; init; }
        public Dictionary<string, JsonElement>? PortBindings { get; init; }
        public Dictionary<string, string>? Tmpfs { get; init; }
        public DockerCaptureRestartPolicy? RestartPolicy { get; init; }
    }

    private sealed record DockerCaptureRestartPolicy
    {
        public string? Name { get; init; }
        public int MaximumRetryCount { get; init; }
    }

    private sealed record DockerCaptureNetworkSettings
    {
        public Dictionary<string, JsonElement>? Networks { get; init; }
    }

    private sealed record DockerCaptureState
    {
        public string? Status { get; init; }
        // Do not infer stopped/success from missing runtime observations.
        [JsonRequired]
        public bool Running { get; init; }
        [JsonRequired]
        public int ExitCode { get; init; }
        public string? Error { get; init; }
        public string? StartedAt { get; init; }
        public string? FinishedAt { get; init; }
    }

    private sealed record DockerCaptureMount
    {
        public string? Type { get; init; }
        public string? Name { get; init; }
        public string? Source { get; init; }
        public string? Destination { get; init; }
        public bool RW { get; init; }
    }

    private sealed record DockerCaptureVolumeInspect
    {
        public string? Name { get; init; }
        public string? Driver { get; init; }
        public string? Scope { get; init; }
        public Dictionary<string, string>? Labels { get; init; }
    }
}
