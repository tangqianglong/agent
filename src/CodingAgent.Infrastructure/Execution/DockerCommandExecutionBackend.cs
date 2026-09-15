using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// 在一次性 Docker 容器中执行 dotnet。工作区是唯一宿主 bind mount；根文件系统只读，
/// 默认禁网、非 root、丢弃 capabilities，并限制 CPU、内存和 PID。
/// </summary>
public sealed partial class DockerCommandExecutionBackend : ICommandExecutionBackend, IExecutionSandboxLifecycle
{
    private static readonly Regex SafeMode = new("^[A-Za-z0-9_.-]{1,128}$", RegexOptions.CultureInvariant);
    private static readonly Regex NumericUser = new("^[1-9][0-9]{0,9}(:[1-9][0-9]{0,9})?$", RegexOptions.CultureInvariant);
    private static readonly Regex SafeContainerId = new("^[0-9a-f]{12,64}$", RegexOptions.CultureInvariant);
    private static readonly Regex SafeOperationId = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);
    private const string ExternalIdentityPrefix = "command://";
    private const string ManagedLabel = "codingagent.managed";
    private const string InstanceLabel = "codingagent.instance";
    private const string ContractLabel = "codingagent.contract";
    private const string WorkspaceLabel = "codingagent.workspace";
    private const string OperationLabel = "codingagent.operation";
    private const string DeadlineLabel = "codingagent.deadline-unix-ms";
    private const string ContainerContract = DurableCommandExecutionContractProtocol.DockerBackendContractId;
    private const int InstanceResourceTokenLength = 24;
    private readonly AgentExecutionOptions _execution;
    private readonly DockerClientInvocationPolicy _clientInvocationPolicy;
    private readonly string _instanceResourceToken;
    private readonly IProcessRunner _runner;
    private readonly IDockerRuntimeOperationAdmissionGate _runtimeAdmissionGate;
    private readonly string[] _allowedRoots;
    private readonly int _defaultCommandTimeoutSeconds;

    public DockerCommandExecutionBackend(
        AgentExecutionOptions execution,
        AgentOptions options,
        AgentSecurityOptions security,
        IDockerRuntimeOperationAdmissionGate runtimeAdmissionGate,
        IDockerExecutableIdentityProvider dockerExecutableIdentityProvider)
        : this(
            execution,
            options,
            security,
            new ProcessRunner(options),
            runtimeAdmissionGate,
            dockerExecutableIdentityProvider)
    { }

    internal DockerCommandExecutionBackend(
        AgentExecutionOptions execution,
        AgentOptions options,
        AgentSecurityOptions security,
        IProcessRunner runner,
        IDockerRuntimeOperationAdmissionGate? runtimeAdmissionGate = null,
        IDockerExecutableIdentityProvider? dockerExecutableIdentityProvider = null,
        IDockerClientTlsMaterialIdentityProvider? dockerClientTlsMaterialIdentityProvider = null)
    {
        _execution = execution;
        _clientInvocationPolicy = new DockerClientInvocationPolicy(
            execution,
            dockerExecutableIdentityProvider ?? new DockerExecutableIdentityProvider(execution),
            dockerClientTlsMaterialIdentityProvider);
        _instanceResourceToken = GetResourceToken(execution.DockerInstanceId ?? string.Empty);
        _runner = runner;
        _runtimeAdmissionGate = runtimeAdmissionGate ?? AllowAllDockerRuntimeOperationAdmissionGate.Instance;
        _defaultCommandTimeoutSeconds = options.CommandTimeoutSeconds;
        _maxCommandOutputLength = options.MaxCommandOutputLength;
        var managedRoot = Path.IsPathRooted(options.WorkspaceRoot)
            ? Path.GetFullPath(options.WorkspaceRoot)
            : Path.Combine(Path.GetTempPath(), "CodingAgent", options.WorkspaceRoot);
        _allowedRoots = security.AllowedWorkspaceRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(Path.GetFullPath)
            .Append(Path.GetFullPath(managedRoot))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public string Name => "Docker";
    public bool IsIsolated(string executable) => executable.Equals("dotnet", StringComparison.OrdinalIgnoreCase);

    public async Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
    {
        var executable = Path.GetFileNameWithoutExtension(command.FileName);
        if (!executable.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return Rejected(command, "Docker 沙箱仅允许执行 dotnet。");
        if (command.EnvironmentVariables is { Count: > 0 })
            return Rejected(command, "Docker 沙箱不接受命令级环境变量，避免凭据透传。");

        var validationError = ValidateConfiguration();
        if (validationError is not null)
            return Rejected(command, validationError);

        var workspace = NormalizeWorkspacePath(command.WorkingDirectory);
        validationError = ValidateWorkspace(workspace);
        if (validationError is not null)
            return Rejected(command, validationError);

        string? operationId = null;
        if (command.ExternalExecutionIdentity is not null &&
            !TryParseExternalExecutionIdentity(command.ExternalExecutionIdentity, out operationId))
        {
            return Rejected(command, "Durable command external execution identity is invalid.");
        }

        var durableExecution = operationId is not null;
        var containerName = durableExecution
            ? GetDurableContainerName(operationId!)
            : $"codingagent-{_instanceResourceToken}-{Guid.NewGuid():N}";
        var cacheVolume = GetCacheVolume(workspace);
        var isRestore = command.Arguments.Count > 0 &&
                        command.Arguments[0].Equals("restore", StringComparison.OrdinalIgnoreCase);
        var network = isRestore ? _execution.RestoreNetworkMode : _execution.NetworkMode;
        if (!SafeMode.IsMatch(network) || network.Equals("host", StringComparison.OrdinalIgnoreCase))
            return Rejected(command, "Docker network mode 配置非法或不安全。");

        var timeout = command.Timeout ?? TimeSpan.FromSeconds(_defaultCommandTimeoutSeconds);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromDays(1))
            return Rejected(command, "Docker command timeout must be within (0, 24h].");

        var admission = await _runtimeAdmissionGate.CheckAsync(
            DockerRuntimeOperationKind.CommandDispatch,
            DockerRuntimeAdmissionFreshness.Fresh,
            cancellationToken);
        if (!admission.CanExecute)
            return Rejected(command, "Docker runtime safety admission denied; no container was dispatched.");

        var deadlineUnixMilliseconds = durableExecution
            ? DateTimeOffset.UtcNow.Add(timeout).ToUnixTimeMilliseconds()
            : (long?)null;
        if (durableExecution)
        {
            await EnsureResultVolumeAsync(
                workspace,
                operationId!,
                DockerCommandCapturePolicy.ComputeCommandSha256(command),
                cancellationToken);
        }
        var arguments = BuildDockerArguments(
            command,
            workspace,
            containerName,
            cacheVolume,
            network,
            autoRemove: !durableExecution,
            operationId,
            deadlineUnixMilliseconds);
        ProcessInvocation invocation;
        try
        {
            invocation = _clientInvocationPolicy.CreateInvocation(arguments, workspace);
        }
        catch (InvalidOperationException)
        {
            return Rejected(command, "Docker executable identity verification failed; no container was dispatched.");
        }
        return await RunCommandAsync(
            invocation,
            command,
            containerName,
            workspace,
            durableExecution,
            cancellationToken);
    }

    private async Task<CommandResult> RunCommandAsync(
        ProcessInvocation invocation,
        ShellCommand command,
        string containerName,
        string workspace,
        bool durableExecution,
        CancellationToken cancellationToken)
    {
        var result = await _runner.RunAsync(
            invocation,
            command,
            durableExecution ? null : token => RemoveContainerAsync(containerName, workspace, token),
            cancellationToken);
        if (!durableExecution) return result;

        cancellationToken.ThrowIfCancellationRequested();

        var reconciliation = await ReconcileDurableCaptureAsync(
            command,
            command.ExternalExecutionIdentity!,
            cancellationToken);
        if (reconciliation.Status == CommandDispatchReconciliationStatus.Completed && reconciliation.Result is not null)
            return reconciliation.Result;
        if (reconciliation.Status == CommandDispatchReconciliationStatus.IdentityConflict)
            throw new DurableOperationIntegrityException(
                $"Durable Docker artifact reconciliation found an identity conflict ({reconciliation.ErrorCode}).");
        throw new IOException(
            $"Durable Docker artifact reconciliation did not produce a verified result ({reconciliation.ErrorCode ?? reconciliation.Status.ToString()}).");
    }

    public async Task<CommandDispatchReconciliation> ReconcileAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken)
    {
        return await ReconcileDurableCaptureAsync(command, externalExecutionIdentity, cancellationToken);
    }

    public async Task CleanupExternalExecutionAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken)
    {
        await CleanupExternalCaptureAsync(command, externalExecutionIdentity, cancellationToken);
    }

    public async Task CleanupWorkspaceAsync(string workspacePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        cancellationToken.ThrowIfCancellationRequested();

        string workspace;
        try
        {
            workspace = NormalizeWorkspacePath(workspacePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("Docker cleanup workspace path is invalid.", nameof(workspacePath), exception);
        }

        if (string.IsNullOrWhiteSpace(_execution.DockerExecutable) ||
            _execution.DockerExecutable.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidOperationException("AgentExecution:DockerExecutable configuration is invalid for cleanup.");
        var validationError = ValidateWorkspace(workspace);
        if (validationError is not null)
            throw new WorkspaceIntegrityException(validationError);

        var cacheVolume = GetCacheVolume(workspace);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_execution.CleanupTimeoutSeconds, 1, 120)));

        var containerIds = await ListManagedContainerIdsAsync(workspace, cacheVolume, timeout.Token, cancellationToken);
        if (containerIds.Count > 0)
        {
            var removeArguments = new List<string> { "rm", "--force", "--volumes" };
            removeArguments.AddRange(containerIds);
            var remove = await RunDockerMaintenanceAsync(
                workspace,
                removeArguments,
                timeout.Token,
                DockerRuntimeOperationKind.WorkspaceCleanup,
                DockerRuntimeAdmissionFreshness.Fresh);
            if (!remove.IsSuccess)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = await ListManagedContainerIdsAsync(
                    workspace,
                    cacheVolume,
                    timeout.Token,
                    cancellationToken);
                if (remaining.Count > 0)
                    ThrowMaintenanceFailure(remove, "remove managed Docker containers", cancellationToken);
            }
        }

        var finalContainers = await ListManagedContainerIdsAsync(
            workspace,
            cacheVolume,
            timeout.Token,
            cancellationToken);
        if (finalContainers.Count > 0)
            throw new IOException("Managed Docker containers still exist after workspace sandbox cleanup.");

        await CleanupWorkspaceResultVolumesAsync(workspace, cacheVolume, timeout.Token, cancellationToken);

        var volumeExists = await ManagedVolumeExistsAsync(
            workspace,
            cacheVolume,
            timeout.Token,
            cancellationToken);
        if (volumeExists)
        {
            var removeVolume = await RunDockerMaintenanceAsync(
                workspace,
                ["volume", "rm", "--force", cacheVolume],
                timeout.Token,
                DockerRuntimeOperationKind.WorkspaceCleanup,
                DockerRuntimeAdmissionFreshness.Fresh);
            if (!removeVolume.IsSuccess)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await ManagedVolumeExistsAsync(
                        workspace,
                        cacheVolume,
                        timeout.Token,
                        cancellationToken))
                    ThrowMaintenanceFailure(removeVolume, "remove the managed Docker volume", cancellationToken);
            }
        }

        if (await ManagedVolumeExistsAsync(workspace, cacheVolume, timeout.Token, cancellationToken))
            throw new IOException("The managed Docker volume still exists after workspace sandbox cleanup.");
    }

    internal IReadOnlyList<string> BuildDockerArguments(
        ShellCommand command,
        string workspace,
        string containerName,
        string cacheVolume,
        string network,
        bool autoRemove,
        string? operationId,
        long? deadlineUnixMilliseconds)
    {
        if ((operationId is null) != (deadlineUnixMilliseconds is null))
            throw new ArgumentException("Operation identity and deadline must be supplied together.");
        if (operationId is not null && !SafeOperationId.IsMatch(operationId))
            throw new ArgumentException("Durable operation identity is invalid.", nameof(operationId));
        if (deadlineUnixMilliseconds is <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(deadlineUnixMilliseconds),
                "Durable command deadline must be a positive Unix timestamp.");
        if (operationId is not null)
        {
            return BuildDurableDockerArguments(
                command,
                workspace,
                containerName,
                cacheVolume,
                network,
                operationId,
                deadlineUnixMilliseconds!.Value);
        }

        var workspaceMount = $"{workspace}:{_execution.ContainerWorkspacePath}:rw";
        var cache = _execution.ContainerCachePath.TrimEnd('/');
        var arguments = new List<string>
        {
            "run"
        };
        if (autoRemove) arguments.Add("--rm");
        arguments.AddRange(
        [
            "--name", containerName,
            "--label", $"{ManagedLabel}=true",
            "--label", $"{InstanceLabel}={_execution.DockerInstanceId}",
            "--label", $"{ContractLabel}={ContainerContract}",
            "--label", $"{WorkspaceLabel}={cacheVolume}"
        ]);
        if (operationId is not null)
        {
            arguments.AddRange(
            [
                "--label", $"{OperationLabel}={operationId}",
                "--label", $"{DeadlineLabel}={deadlineUnixMilliseconds!.Value.ToString(CultureInfo.InvariantCulture)}"
            ]);
        }
        arguments.AddRange(
        [
            "--log-driver", _execution.DockerLogDriver,
            "--log-opt", $"max-size={_execution.DockerLogMaxSizeMegabytes.ToString(CultureInfo.InvariantCulture)}m",
            "--log-opt", $"max-file={_execution.DockerLogMaxFiles.ToString(CultureInfo.InvariantCulture)}",
            "--pull", _execution.PullPolicy,
            "--workdir", _execution.ContainerWorkspacePath,
            "--user", _execution.ContainerUser,
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges:true",
            "--pids-limit", _execution.PidsLimit.ToString(CultureInfo.InvariantCulture),
            "--memory", _execution.MemoryLimitBytes.ToString(CultureInfo.InvariantCulture),
            "--memory-swap", _execution.MemoryLimitBytes.ToString(CultureInfo.InvariantCulture),
            "--cpus", _execution.CpuLimit.ToString(CultureInfo.InvariantCulture),
            "--network", network,
            "--volume", workspaceMount,
            "--mount", $"type=volume,src={cacheVolume},dst={cache}",
            "--tmpfs", $"/tmp:rw,nosuid,nodev,noexec,size={_execution.TempFileSystemBytes}",
            "--env", $"HOME={cache}",
            "--env", $"DOTNET_CLI_HOME={cache}/.dotnet",
            "--env", $"NUGET_PACKAGES={cache}/.nuget/packages",
            "--env", $"NUGET_HTTP_CACHE_PATH={cache}/.local/share/NuGet/http-cache",
            "--env", "DOTNET_CLI_TELEMETRY_OPTOUT=1",
            "--env", "DOTNET_NOLOGO=1"
        ]);
        if (_execution.ReadOnlyRootFileSystem) arguments.Add("--read-only");
        arguments.Add(_execution.DockerImage);
        arguments.Add("dotnet");
        arguments.AddRange(command.Arguments);
        return arguments;
    }

    private DurableCommandValidation ValidateDurableCommand(
        ShellCommand command,
        string externalExecutionIdentity)
    {
        if (!Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return DurableCommandValidation.Invalid("command-executable-mismatch");
        if (command.EnvironmentVariables is { Count: > 0 })
            return DurableCommandValidation.Invalid("command-environment-mismatch");
        if (!TryParseExternalExecutionIdentity(externalExecutionIdentity, out var operationId))
            return DurableCommandValidation.Invalid("external-identity-invalid");
        var configurationError = ValidateConfiguration();
        if (configurationError is not null)
            return DurableCommandValidation.Invalid("docker-configuration-invalid");

        string workspace;
        try
        {
            workspace = NormalizeWorkspacePath(command.WorkingDirectory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return DurableCommandValidation.Invalid("workspace-path-invalid");
        }
        if (ValidateWorkspace(workspace) is not null)
            return DurableCommandValidation.Invalid("workspace-identity-invalid");

        var cacheVolume = GetCacheVolume(workspace);
        return new DurableCommandValidation(
            workspace,
            cacheVolume,
            operationId,
            GetDurableContainerName(operationId!),
            ErrorCode: null);
    }

    private async Task<ManagedContainerLookup> FindManagedContainerAsync(
        string workspace,
        string cacheVolume,
        string operationId,
        string expectedContainerName,
        CancellationToken cancellationToken,
        DockerRuntimeOperationKind admissionOperation = DockerRuntimeOperationKind.Reconciliation)
    {
        var list = await RunDockerMaintenanceAsync(
            workspace,
            [
                "ps", "--all",
                "--filter", $"label={InstanceLabel}={_execution.DockerInstanceId}",
                "--filter", $"label={OperationLabel}={operationId}",
                "--format", "{{.ID}}\t{{.Names}}"
            ],
            cancellationToken,
            admissionOperation,
            DockerRuntimeAdmissionFreshness.Cached);
        if (!list.IsSuccess)
            return ManagedContainerLookup.Unavailable("container-list-unavailable");

        var rows = SplitMaintenanceOutput(list.StandardOutput);
        if (rows.Count == 0) return ManagedContainerLookup.NotFound();
        if (rows.Count != 1) return ManagedContainerLookup.Conflict("container-identity-not-unique");
        var fields = rows[0].Split('\t');
        if (fields.Length != 2 ||
            !SafeContainerId.IsMatch(fields[0]) ||
            !string.Equals(fields[1], expectedContainerName, StringComparison.Ordinal))
            return ManagedContainerLookup.Conflict("container-list-identity-mismatch");

        var inspectResult = await RunDockerMaintenanceAsync(
            workspace,
            ["inspect", fields[0]],
            cancellationToken,
            admissionOperation,
            DockerRuntimeAdmissionFreshness.Cached);
        if (!inspectResult.IsSuccess)
            return ManagedContainerLookup.Unavailable("container-inspect-unavailable");

        DockerContainerInspect[]? inspections;
        try
        {
            inspections = JsonSerializer.Deserialize<DockerContainerInspect[]>(inspectResult.StandardOutput);
        }
        catch (JsonException)
        {
            return ManagedContainerLookup.Conflict("container-inspect-invalid-json");
        }
        if (inspections is not { Length: 1 })
            return ManagedContainerLookup.Conflict("container-inspect-cardinality-invalid");
        var inspect = inspections[0];
        var containerId = inspect.Id?.ToLowerInvariant();
        var containerName = inspect.Name?.TrimStart('/');
        var config = inspect.Config;
        var labels = config?.Labels;
        if (containerId is null || !SafeContainerId.IsMatch(containerId) ||
            !containerId.StartsWith(fields[0], StringComparison.Ordinal) ||
            !string.Equals(containerName, expectedContainerName, StringComparison.Ordinal) ||
            inspect.State is null ||
            !HasExpectedLogPolicy(inspect.HostConfig?.LogConfig) ||
            labels is null ||
            !labels.TryGetValue(ManagedLabel, out var managed) || managed != "true" ||
            !labels.TryGetValue(InstanceLabel, out var observedInstance) ||
            !string.Equals(observedInstance, _execution.DockerInstanceId, StringComparison.Ordinal) ||
            !labels.TryGetValue(ContractLabel, out var observedContract) || observedContract != ContainerContract ||
            !labels.TryGetValue(WorkspaceLabel, out var observedWorkspace) || observedWorkspace != cacheVolume ||
            !labels.TryGetValue(OperationLabel, out var observedOperation) || observedOperation != operationId ||
            !labels.TryGetValue(DeadlineLabel, out var deadlineText) ||
            !long.TryParse(deadlineText, NumberStyles.None, CultureInfo.InvariantCulture, out var deadline) ||
            deadline <= 0 ||
            !string.Equals(config!.Image, _execution.DockerImage, StringComparison.Ordinal))
        {
            return ManagedContainerLookup.Conflict("container-inspect-identity-mismatch");
        }

        return ManagedContainerLookup.Found(containerId, inspect, deadline);
    }

    private bool HasExpectedLogPolicy(DockerContainerLogConfig? logConfig)
    {
        if (logConfig?.Config is not { Count: 2 } config ||
            !string.Equals(logConfig.Type, _execution.DockerLogDriver, StringComparison.Ordinal))
            return false;

        return config.TryGetValue("max-size", out var maxSize) &&
               string.Equals(
                   maxSize,
                   $"{_execution.DockerLogMaxSizeMegabytes.ToString(CultureInfo.InvariantCulture)}m",
                   StringComparison.Ordinal) &&
               config.TryGetValue("max-file", out var maxFiles) &&
               string.Equals(
                   maxFiles,
                   _execution.DockerLogMaxFiles.ToString(CultureInfo.InvariantCulture),
                   StringComparison.Ordinal);
    }

    private static CommandDispatchReconciliation MapLookup(ManagedContainerLookup lookup) =>
        lookup.Status switch
        {
            ManagedContainerLookupStatus.NotFound => new CommandDispatchReconciliation
            {
                Status = CommandDispatchReconciliationStatus.NotFound,
                ErrorCode = lookup.ErrorCode
            },
            ManagedContainerLookupStatus.Conflict => new CommandDispatchReconciliation
            {
                Status = CommandDispatchReconciliationStatus.IdentityConflict,
                ErrorCode = lookup.ErrorCode
            },
            ManagedContainerLookupStatus.Unavailable => new CommandDispatchReconciliation
            {
                Status = CommandDispatchReconciliationStatus.Unavailable,
                ErrorCode = lookup.ErrorCode
            },
            _ => throw new InvalidOperationException("Found Docker lookup must be handled by the caller.")
        };

    private static CommandResult CreateLogicalResult(
        ShellCommand command,
        CommandExecutionStatus status,
        int? exitCode,
        string standardOutput,
        string standardError,
        TimeSpan duration) => new()
        {
            Status = status,
            FileName = Path.GetFileNameWithoutExtension(command.FileName),
            Arguments = CommandDisplay.FormatArguments(command.Arguments),
            ExitCode = exitCode,
            StandardOutput = standardOutput,
            StandardError = standardError,
            Duration = duration
        };

    private static TimeSpan GetDuration(DockerContainerState state)
    {
        if (!DateTimeOffset.TryParse(
                state.StartedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var started) ||
            !DateTimeOffset.TryParse(
                state.FinishedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var finished) ||
            finished < started)
            return TimeSpan.Zero;
        return finished - started;
    }

    private static bool TryParseExternalExecutionIdentity(string value, out string? operationId)
    {
        operationId = null;
        if (string.IsNullOrWhiteSpace(value) ||
            !value.StartsWith(ExternalIdentityPrefix, StringComparison.Ordinal))
            return false;
        var candidate = value[ExternalIdentityPrefix.Length..];
        if (!SafeOperationId.IsMatch(candidate)) return false;
        operationId = candidate;
        return true;
    }

    private string GetDurableContainerName(string operationId) =>
        $"codingagent-op-{_instanceResourceToken}-{operationId}";

    private string? ValidateConfiguration()
    {
        if (string.IsNullOrWhiteSpace(_execution.DockerExecutable) ||
            _execution.DockerExecutable.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return "AgentExecution:DockerExecutable 配置非法。";
        if (!_clientInvocationPolicy.IsValidConfiguration)
            return "AgentExecution Docker client profile must be either fully absent or one complete canonical explicit mTLS profile.";
        if (!AgentExecutionOptions.IsValidDockerImageReference(_execution.DockerImage))
            return "AgentExecution:DockerImage 配置非法。";
        if (_maxCommandOutputLength < DockerCommandCapturePolicy.MinimumCommandOutputLength)
            return $"Agent:MaxCommandOutputLength must be at least {DockerCommandCapturePolicy.MinimumCommandOutputLength} for the Docker backend.";
        if (!DockerCommandCapturePolicy.HasExpectedArtifactLayout)
            return "Command capture artifact layout does not match the fixed Docker result mount.";
        if (!AgentExecutionOptions.IsValidDockerInstanceId(_execution.DockerInstanceId))
            return "AgentExecution:DockerInstanceId must be a stable lower-case deployment identity.";
        if (!IsSafeContainerPath(_execution.ContainerWorkspacePath) || !IsSafeContainerPath(_execution.ContainerCachePath) ||
            _execution.ContainerWorkspacePath.Equals(_execution.ContainerCachePath, StringComparison.Ordinal))
            return "AgentExecution 容器路径必须是不同的安全绝对 Linux 路径。";
        if (!NumericUser.IsMatch(_execution.ContainerUser))
            return "AgentExecution:ContainerUser 必须是非 root 数字 UID 或 UID:GID。";
        try
        {
            _ = DockerCommandCapturePolicy.ParseContainerUser(_execution.ContainerUser);
        }
        catch (ArgumentException)
        {
            return "AgentExecution:ContainerUser exceeds the supported numeric UID/GID range.";
        }
        if (!AgentExecutionOptions.IsValidPullPolicy(_execution.PullPolicy))
            return "AgentExecution:PullPolicy 仅支持 never、missing 或 always。";
        if (!AgentExecutionOptions.IsValidDockerLogPolicy(
                _execution.DockerLogDriver,
                _execution.DockerLogMaxSizeMegabytes,
                _execution.DockerLogMaxFiles))
            return "Docker logging policy must use bounded local logs with approved size and file-count limits.";
        if (_execution.CpuLimit is <= 0 or > 64 || _execution.MemoryLimitBytes < 134_217_728 ||
            _execution.PidsLimit is < 16 or > 4096 || _execution.TempFileSystemBytes < 16_777_216)
            return "Docker 沙箱资源限制配置非法。";
        return null;
    }

    private string? ValidateWorkspace(string workspace)
    {
        if (workspace.IndexOfAny([',', '\r', '\n', '\0']) >= 0)
            return "工作区路径包含 Docker bind mount 不支持的字符。";
        var root = _allowedRoots
            .Where(candidate => IsWithin(candidate, workspace))
            .OrderByDescending(candidate => candidate.Length)
            .FirstOrDefault();
        if (root is null)
            return "工作区不在允许的源码根目录或 Agent 管理工作区内。";
        if (ContainsReparsePoint(root, workspace))
            return "Docker 工作区路径不能经过符号链接或目录连接点。";
        return null;
    }

    private async Task RemoveContainerAsync(string containerName, string workspace, CancellationToken cancellationToken)
    {
        var result = await RunDockerMaintenanceAsync(
            workspace,
            ["rm", "--force", containerName],
            cancellationToken,
            DockerRuntimeOperationKind.EphemeralCleanup,
            DockerRuntimeAdmissionFreshness.Fresh);
        EnsureMaintenanceSucceeded(result, "remove ephemeral Docker container", cancellationToken);
    }

    private async Task<IReadOnlyList<string>> ListManagedContainerIdsAsync(
        string workspace,
        string cacheVolume,
        CancellationToken maintenanceToken,
        CancellationToken callerToken)
    {
        var result = await RunDockerMaintenanceAsync(
            workspace,
            [
                "ps", "--all", "--quiet",
                "--filter", $"label={ManagedLabel}=true",
                "--filter", $"label={InstanceLabel}={_execution.DockerInstanceId}",
                "--filter", $"label={WorkspaceLabel}={cacheVolume}"
            ],
            maintenanceToken,
            DockerRuntimeOperationKind.WorkspaceCleanup,
            DockerRuntimeAdmissionFreshness.Cached);
        EnsureMaintenanceSucceeded(result, "list managed Docker containers", callerToken);
        var values = SplitMaintenanceOutput(result.StandardOutput);
        if (values.Any(value => !SafeContainerId.IsMatch(value)))
            throw new IOException("Docker returned an invalid container ID during workspace cleanup.");
        return values;
    }

    private async Task<bool> ManagedVolumeExistsAsync(
        string workspace,
        string cacheVolume,
        CancellationToken maintenanceToken,
        CancellationToken callerToken)
    {
        var result = await RunDockerMaintenanceAsync(
            workspace,
            ["volume", "ls", "--quiet", "--filter", $"name=^{cacheVolume}$"],
            maintenanceToken,
            DockerRuntimeOperationKind.WorkspaceCleanup,
            DockerRuntimeAdmissionFreshness.Cached);
        EnsureMaintenanceSucceeded(result, "inspect the managed Docker volume", callerToken);
        var values = SplitMaintenanceOutput(result.StandardOutput);
        if (values.Any(value => !string.Equals(value, cacheVolume, StringComparison.Ordinal)))
            throw new IOException("Docker returned an unexpected volume name during workspace cleanup.");
        return values.Count > 0;
    }

    private async Task<CommandResult> RunDockerMaintenanceAsync(
        string workspace,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        DockerRuntimeOperationKind operation = DockerRuntimeOperationKind.Reconciliation,
        DockerRuntimeAdmissionFreshness freshness = DockerRuntimeAdmissionFreshness.Cached)
    {
        var admission = await _runtimeAdmissionGate.CheckAsync(operation, freshness, cancellationToken);
        if (!admission.CanExecute)
        {
            return new CommandResult
            {
                Status = CommandExecutionStatus.Rejected,
                FileName = "docker",
                StandardError = "Docker runtime safety admission denied; no Docker maintenance operation was dispatched."
            };
        }

        var workingDirectory = Directory.Exists(workspace) ? workspace : Path.GetTempPath();
        var logicalCommand = new ShellCommand("docker", arguments, workingDirectory);
        var result = await _runner.RunAsync(
            _clientInvocationPolicy.CreateInvocation(arguments, workingDirectory) with
            {
                RequireCompleteOutput = true,
                RequireUtf8Output = true
            },
            logicalCommand,
            cleanup: null,
            cancellationToken);
        if (!result.IsSuccess || (result.ExitCode == 0 && result.StandardError.Length == 0))
            return result;

        // Even empty output can authorize absence, resumption, or deletion. A nominal success
        // with diagnostics or a contradictory exit code is not authoritative evidence. Keep
        // non-success statuses intact so cancellation, deadlines, and independent absence
        // verification after a failed mutation retain their existing recovery semantics.
        return new CommandResult
        {
            Status = CommandExecutionStatus.Failed,
            FileName = result.FileName,
            Arguments = result.Arguments,
            ExitCode = result.ExitCode,
            Duration = result.Duration,
            StandardError = "Docker maintenance did not return clean successful evidence."
        };
    }

    private static IReadOnlyList<string> SplitMaintenanceOutput(string output) =>
        output.Split(
            ['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void EnsureMaintenanceSucceeded(
        CommandResult result,
        string operation,
        CancellationToken callerToken)
    {
        if (result.IsSuccess) return;
        ThrowMaintenanceFailure(result, operation, callerToken);
    }

    private static void ThrowMaintenanceFailure(
        CommandResult result,
        string operation,
        CancellationToken callerToken)
    {
        callerToken.ThrowIfCancellationRequested();
        if (result.Status is CommandExecutionStatus.Cancelled or CommandExecutionStatus.TimedOut)
            throw new TimeoutException($"Docker workspace cleanup could not {operation} before its deadline.");
        var detail = string.IsNullOrWhiteSpace(result.StandardError)
            ? $"status {result.Status}, exit code {result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}"
            : result.StandardError.Trim();
        throw new IOException($"Docker workspace cleanup failed to {operation}: {detail}");
    }

    private static string NormalizeWorkspacePath(string workspacePath)
    {
        var workspace = Path.GetFullPath(workspacePath);
        var root = Path.GetPathRoot(workspace);
        return root is not null && string.Equals(
            workspace,
            root,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? workspace
            : Path.TrimEndingDirectorySeparator(workspace);
    }

    private string GetCacheVolume(string workspace) =>
        $"codingagent-cache-{_instanceResourceToken}-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(workspace))).ToLowerInvariant()[..24];

    private static string GetResourceToken(string instanceId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instanceId))).ToLowerInvariant()[..InstanceResourceTokenLength];

    private static bool IsSafeContainerPath(string path) =>
        !string.IsNullOrWhiteSpace(path) && path.StartsWith("/", StringComparison.Ordinal) &&
        path.IndexOfAny([':', ',', '\r', '\n', '\0']) < 0 && !path.Contains("..", StringComparison.Ordinal);

    private static bool IsWithin(string root, string candidate)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !Path.IsPathRooted(relative);
    }

    private static bool ContainsReparsePoint(string root, string candidate)
    {
        var current = root;
        if (ExistsAndIsReparsePoint(current)) return true;
        var relative = Path.GetRelativePath(root, candidate);
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment is "" or ".") continue;
            current = Path.Combine(current, segment);
            if (ExistsAndIsReparsePoint(current)) return true;
        }
        return false;
    }

    private static bool ExistsAndIsReparsePoint(string path) =>
        (File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private enum ManagedContainerLookupStatus : byte
    {
        Found = 0,
        NotFound = 1,
        Conflict = 2,
        Unavailable = 3
    }

    private sealed record ManagedContainerLookup(
        ManagedContainerLookupStatus Status,
        string? ContainerId,
        DockerContainerInspect? Inspect,
        long? DeadlineUnixMilliseconds,
        string? ErrorCode)
    {
        public static ManagedContainerLookup Found(
            string containerId,
            DockerContainerInspect inspect,
            long deadlineUnixMilliseconds) =>
            new(ManagedContainerLookupStatus.Found, containerId, inspect, deadlineUnixMilliseconds, null);

        public static ManagedContainerLookup NotFound() =>
            new(ManagedContainerLookupStatus.NotFound, null, null, null, "container-not-found");

        public static ManagedContainerLookup Conflict(string errorCode) =>
            new(ManagedContainerLookupStatus.Conflict, null, null, null, errorCode);

        public static ManagedContainerLookup Unavailable(string errorCode) =>
            new(ManagedContainerLookupStatus.Unavailable, null, null, null, errorCode);
    }

    private sealed record DurableCommandValidation(
        string? Workspace,
        string? CacheVolume,
        string? OperationId,
        string? ContainerName,
        string? ErrorCode)
    {
        public static DurableCommandValidation Invalid(string errorCode) =>
            new(null, null, null, null, errorCode);
    }

    private sealed record DockerContainerInspect
    {
        public string? Id { get; init; }
        public string? Name { get; init; }
        public DockerContainerConfig? Config { get; init; }
        public DockerContainerHostConfig? HostConfig { get; init; }
        public DockerContainerState? State { get; init; }
    }

    private sealed record DockerContainerHostConfig
    {
        public DockerContainerLogConfig? LogConfig { get; init; }
    }

    private sealed record DockerContainerLogConfig
    {
        public string? Type { get; init; }
        public Dictionary<string, string>? Config { get; init; }
    }

    private sealed record DockerContainerConfig
    {
        public string? Image { get; init; }
        public Dictionary<string, string>? Labels { get; init; }
    }

    private sealed record DockerContainerState
    {
        public string? Status { get; init; }
        public bool Running { get; init; }
        public int ExitCode { get; init; }
        public string? Error { get; init; }
        public string? StartedAt { get; init; }
        public string? FinishedAt { get; init; }
    }

    private static CommandResult Rejected(ShellCommand command, string error) => new()
    {
        Status = CommandExecutionStatus.Rejected,
        FileName = Path.GetFileNameWithoutExtension(command.FileName),
        Arguments = CommandDisplay.FormatRejectedArguments(command.Arguments),
        StandardError = error
    };
}

