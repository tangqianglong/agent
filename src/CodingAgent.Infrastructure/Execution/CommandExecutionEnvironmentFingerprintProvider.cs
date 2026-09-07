using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;

namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// Freezes the effective host or Docker execution boundary without exposing raw host environment
/// values. Sensitive values and physical paths are represented only by SHA-256 digests.
/// </summary>
public sealed class CommandExecutionEnvironmentFingerprintProvider : ICommandExecutionEnvironmentFingerprintProvider
{
    private static readonly Regex SafeDockerMode = new(
        "^[A-Za-z0-9_.-]{1,128}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex SafeContainerUser = new(
        "^[1-9][0-9]{0,9}(:[1-9][0-9]{0,9})?$",
        RegexOptions.CultureInvariant);

    private static readonly IReadOnlyList<string> HostEnvironmentVariableNames =
        CommandTargetEnvironmentContractProtocol.RelevantHostEnvironmentVariableNames;
    private readonly AgentExecutionOptions _execution;
    private readonly int _defaultCommandTimeoutSeconds;
    private readonly int _maxCommandOutputLength;
    private readonly HostRuntimeIdentity _runtime;
    private readonly Func<IEnumerable<KeyValuePair<string, string?>>> _hostEnvironmentSource;
    private readonly IHostExecutableIdentityProvider _hostExecutableIdentityProvider;
    private readonly IDockerExecutableIdentityProvider _dockerExecutableIdentityProvider;
    private readonly IDockerClientTlsMaterialIdentityProvider _dockerClientTlsMaterialIdentityProvider;

    public CommandExecutionEnvironmentFingerprintProvider(AgentExecutionOptions execution)
        : this(execution, new AgentOptions()) { }

    public CommandExecutionEnvironmentFingerprintProvider(
        AgentExecutionOptions execution,
        AgentOptions agentOptions)
        : this(
            execution,
            agentOptions,
            HostRuntimeIdentity.Capture(),
            ReadHostEnvironment,
            new HostExecutableIdentityProvider(execution),
            new DockerExecutableIdentityProvider(execution))
    { }

    internal CommandExecutionEnvironmentFingerprintProvider(
        AgentExecutionOptions execution,
        AgentOptions agentOptions,
        IHostExecutableIdentityProvider hostExecutableIdentityProvider)
        : this(
            execution,
            agentOptions,
            HostRuntimeIdentity.Capture(),
            ReadHostEnvironment,
            hostExecutableIdentityProvider,
            new DockerExecutableIdentityProvider(execution))
    { }

    internal CommandExecutionEnvironmentFingerprintProvider(
        AgentExecutionOptions execution,
        AgentOptions agentOptions,
        IHostExecutableIdentityProvider hostExecutableIdentityProvider,
        IDockerExecutableIdentityProvider dockerExecutableIdentityProvider,
        IDockerClientTlsMaterialIdentityProvider? dockerClientTlsMaterialIdentityProvider = null)
        : this(
            execution,
            agentOptions,
            HostRuntimeIdentity.Capture(),
            ReadHostEnvironment,
            hostExecutableIdentityProvider,
            dockerExecutableIdentityProvider,
            dockerClientTlsMaterialIdentityProvider)
    { }

    internal CommandExecutionEnvironmentFingerprintProvider(
        AgentExecutionOptions execution,
        HostRuntimeIdentity runtime,
        Func<IEnumerable<KeyValuePair<string, string?>>> hostEnvironmentSource)
        : this(
            execution,
            new AgentOptions(),
            runtime,
            hostEnvironmentSource,
            new HostExecutableIdentityProvider(execution),
            new DockerExecutableIdentityProvider(execution))
    { }

    internal CommandExecutionEnvironmentFingerprintProvider(
        AgentExecutionOptions execution,
        AgentOptions agentOptions,
        HostRuntimeIdentity runtime,
        Func<IEnumerable<KeyValuePair<string, string?>>> hostEnvironmentSource)
        : this(
            execution,
            agentOptions,
            runtime,
            hostEnvironmentSource,
            new HostExecutableIdentityProvider(execution),
            new DockerExecutableIdentityProvider(execution))
    { }

    internal CommandExecutionEnvironmentFingerprintProvider(
        AgentExecutionOptions execution,
        AgentOptions agentOptions,
        HostRuntimeIdentity runtime,
        Func<IEnumerable<KeyValuePair<string, string?>>> hostEnvironmentSource,
        IHostExecutableIdentityProvider hostExecutableIdentityProvider)
        : this(
            execution,
            agentOptions,
            runtime,
            hostEnvironmentSource,
            hostExecutableIdentityProvider,
            new DockerExecutableIdentityProvider(execution))
    { }

    internal CommandExecutionEnvironmentFingerprintProvider(
        AgentExecutionOptions execution,
        AgentOptions agentOptions,
        HostRuntimeIdentity runtime,
        Func<IEnumerable<KeyValuePair<string, string?>>> hostEnvironmentSource,
        IHostExecutableIdentityProvider hostExecutableIdentityProvider,
        IDockerExecutableIdentityProvider dockerExecutableIdentityProvider,
        IDockerClientTlsMaterialIdentityProvider? dockerClientTlsMaterialIdentityProvider = null)
    {
        _execution = execution ?? throw new ArgumentNullException(nameof(execution));
        ArgumentNullException.ThrowIfNull(agentOptions);
        agentOptions.ValidateCommandExecutionPolicy();
        _defaultCommandTimeoutSeconds = agentOptions.CommandTimeoutSeconds;
        _maxCommandOutputLength = agentOptions.MaxCommandOutputLength;
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _hostEnvironmentSource = hostEnvironmentSource ?? throw new ArgumentNullException(nameof(hostEnvironmentSource));
        _hostExecutableIdentityProvider = hostExecutableIdentityProvider ??
                                          throw new ArgumentNullException(nameof(hostExecutableIdentityProvider));
        _dockerExecutableIdentityProvider = dockerExecutableIdentityProvider ??
                                            throw new ArgumentNullException(nameof(dockerExecutableIdentityProvider));
        _dockerClientTlsMaterialIdentityProvider = dockerClientTlsMaterialIdentityProvider ??
                                                   new DockerClientTlsMaterialIdentityProvider(execution);
    }
    public CommandExecutionEnvironmentFingerprint Compute(
        ShellCommand command,
        string workingDirectoryIdentity)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.FileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.WorkingDirectory);
        var logicalWorkingDirectory = NormalizeConfigurationValue(
            workingDirectoryIdentity,
            nameof(workingDirectoryIdentity));

        var configuredBackend = NormalizeConfigurationValue(
            _execution.Backend,
            nameof(AgentExecutionOptions.Backend));
        var executable = Path.GetFileNameWithoutExtension(command.FileName);
        var useDocker = configuredBackend.Equals("Docker", StringComparison.OrdinalIgnoreCase) &&
                        executable.Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        if (!useDocker && !configuredBackend.Equals("Host", StringComparison.OrdinalIgnoreCase) &&
            !configuredBackend.Equals("Docker", StringComparison.OrdinalIgnoreCase))
        {
            throw new DurableOperationIntegrityException(
                "Command execution environment contains an unsupported backend configuration.");
        }

        return useDocker
            ? ComputeDocker(command, logicalWorkingDirectory)
            : ComputeHost(command, logicalWorkingDirectory);
    }

    public CommandTargetEnvironmentFingerprint ComputeTarget() =>
        CommandTargetEnvironmentContractProtocol.Create(CreateTargetDescriptor());

    internal CommandTargetEnvironmentDescriptor CreateTargetDescriptor()
    {
        var configuredBackend = NormalizeConfigurationValue(
            _execution.Backend,
            nameof(AgentExecutionOptions.Backend));
        var normalizedBackend = configuredBackend.ToLowerInvariant();

        CommandTargetHostEnvironmentDescriptor? host = null;
        CommandTargetDockerEnvironmentDescriptor? docker = null;
        switch (normalizedBackend)
        {
            case DurableCommandExecutionContractProtocol.HostBackend:
                host = CreateTargetHostDescriptor(
                    CommandTargetEnvironmentContractProtocol.HostBackendExecutableNames);
                break;
            case DurableCommandExecutionContractProtocol.DockerBackend:
                host = CreateTargetHostDescriptor(
                    CommandTargetEnvironmentContractProtocol.DockerBackendHostExecutableNames);
                docker = CreateTargetDockerDescriptor();
                break;
            default:
                throw new DurableOperationIntegrityException(
                    "Command target environment contains an unsupported backend configuration.");
        }

        return new CommandTargetEnvironmentDescriptor(
            CommandTargetEnvironmentContractProtocol.DescriptorContractId,
            normalizedBackend,
            DurableCommandExecutionContractProtocol.RoutingContractId,
            _defaultCommandTimeoutSeconds,
            _maxCommandOutputLength,
            host,
            docker);
    }

    private CommandTargetHostEnvironmentDescriptor CreateTargetHostDescriptor(
        IReadOnlyList<string> executableNames)
    {
        var runtime = new CommandTargetHostRuntimeDescriptor(
            NormalizeConfigurationValue(_runtime.OsDescription, nameof(_runtime.OsDescription)),
            NormalizeConfigurationValue(_runtime.OsArchitecture, nameof(_runtime.OsArchitecture)),
            NormalizeConfigurationValue(_runtime.ProcessArchitecture, nameof(_runtime.ProcessArchitecture)),
            NormalizeConfigurationValue(_runtime.FrameworkDescription, nameof(_runtime.FrameworkDescription)),
            NormalizeConfigurationValue(_runtime.RuntimeIdentifier, nameof(_runtime.RuntimeIdentifier)),
            NormalizeConfigurationValue(_runtime.RuntimeVersion, nameof(_runtime.RuntimeVersion)),
            _runtime.Is64BitProcess);
        return new CommandTargetHostEnvironmentDescriptor(
            DurableCommandExecutionContractProtocol.HostEnvironmentDescriptorContractId,
            DurableCommandExecutionContractProtocol.HostBackendContractId,
            DurableCommandExecutionContractProtocol.HostLifecycleContractId,
            DurableCommandExecutionContractProtocol.HostCaptureContractId,
            runtime,
            ReadRelevantHostEnvironment(),
            CreateTargetHostExecutableDescriptors(executableNames));
    }

    private IReadOnlyList<CommandTargetHostExecutableDescriptor> CreateTargetHostExecutableDescriptors(
        IReadOnlyList<string> executableNames)
    {
        ArgumentNullException.ThrowIfNull(executableNames);
        var descriptors = new CommandTargetHostExecutableDescriptor[executableNames.Count];
        for (var index = 0; index < executableNames.Count; index++)
        {
            var executableName = executableNames[index];
            HostExecutableIdentity identity;
            try
            {
                identity = _hostExecutableIdentityProvider.ResolveAndVerify(executableName);
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidOperationException or IOException or
                UnauthorizedAccessException or NotSupportedException)
            {
                throw new DurableOperationIntegrityException(
                    $"Command target host executable identity verification failed for '{executableName}'.");
            }

            descriptors[index] = new CommandTargetHostExecutableDescriptor(
                identity.ExecutableName,
                identity.PathSha256,
                identity.ContentSha256,
                identity.Length);
        }
        return descriptors;
    }

    private CommandTargetDockerEnvironmentDescriptor CreateTargetDockerDescriptor()
    {
        var dockerExecutable = ResolveDockerExecutableIdentity();
        var dockerClientProfile = CreateDockerClientProfileIdentity();
        var image = NormalizeConfigurationValue(
            _execution.DockerImage,
            nameof(AgentExecutionOptions.DockerImage));
        var instanceId = NormalizeConfigurationValue(
            _execution.DockerInstanceId,
            nameof(AgentExecutionOptions.DockerInstanceId));
        var expectedDaemonIdSha256 = HashOptionalDockerDaemonId(_execution.DockerExpectedDaemonId);
        var workspacePath = NormalizeConfigurationValue(
            _execution.ContainerWorkspacePath,
            nameof(AgentExecutionOptions.ContainerWorkspacePath));
        var cachePath = NormalizeConfigurationValue(
            _execution.ContainerCachePath,
            nameof(AgentExecutionOptions.ContainerCachePath));
        var containerUser = NormalizeConfigurationValue(
            _execution.ContainerUser,
            nameof(AgentExecutionOptions.ContainerUser));
        var networkMode = NormalizeConfigurationValue(
            _execution.NetworkMode,
            nameof(AgentExecutionOptions.NetworkMode));
        var restoreNetworkMode = NormalizeConfigurationValue(
            _execution.RestoreNetworkMode,
            nameof(AgentExecutionOptions.RestoreNetworkMode));
        var pullPolicy = NormalizeConfigurationValue(
            _execution.PullPolicy,
            nameof(AgentExecutionOptions.PullPolicy));
        var dockerLogDriver = NormalizeConfigurationValue(
            _execution.DockerLogDriver,
            nameof(AgentExecutionOptions.DockerLogDriver));

        if (!AgentExecutionOptions.IsValidDockerImageReference(image))
            throw InvalidConfiguration(nameof(AgentExecutionOptions.DockerImage));
        if (!AgentExecutionOptions.IsValidDockerInstanceId(instanceId))
            throw InvalidConfiguration(nameof(AgentExecutionOptions.DockerInstanceId));
        if (!SafeContainerUser.IsMatch(containerUser))
            throw InvalidConfiguration(nameof(AgentExecutionOptions.ContainerUser));
        if (!SafeDockerMode.IsMatch(networkMode) ||
            networkMode.Equals("host", StringComparison.OrdinalIgnoreCase))
        {
            throw InvalidConfiguration(nameof(AgentExecutionOptions.NetworkMode));
        }
        if (!SafeDockerMode.IsMatch(restoreNetworkMode) ||
            restoreNetworkMode.Equals("host", StringComparison.OrdinalIgnoreCase))
        {
            throw InvalidConfiguration(nameof(AgentExecutionOptions.RestoreNetworkMode));
        }
        if (!AgentExecutionOptions.IsValidPullPolicy(pullPolicy))
            throw InvalidConfiguration(nameof(AgentExecutionOptions.PullPolicy));
        if (!AgentExecutionOptions.IsValidDockerLogPolicy(
                dockerLogDriver,
                _execution.DockerLogMaxSizeMegabytes,
                _execution.DockerLogMaxFiles))
        {
            throw InvalidConfiguration(nameof(AgentExecutionOptions.DockerLogDriver));
        }
        if (!IsSafeContainerPath(workspacePath) || !IsSafeContainerPath(cachePath) ||
            workspacePath.Equals(cachePath, StringComparison.Ordinal))
        {
            throw new DurableOperationIntegrityException(
                "Command target environment contains invalid container paths.");
        }
        if (_execution.CpuLimit is <= 0 or > 64 ||
            _execution.MemoryLimitBytes < 134_217_728 ||
            _execution.PidsLimit is < 16 or > 4096 ||
            _execution.TempFileSystemBytes < 16_777_216)
        {
            throw new DurableOperationIntegrityException(
                "Command target environment contains invalid container resource limits.");
        }

        return new CommandTargetDockerEnvironmentDescriptor(
            DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
            DurableCommandExecutionContractProtocol.DockerBackendContractId,
            DurableCommandExecutionContractProtocol.DockerLifecycleContractId,
            DurableCommandExecutionContractProtocol.DockerCaptureContractId,
            dockerClientProfile.Mode,
            dockerExecutable.ExecutableName,
            dockerExecutable.PathSha256,
            dockerExecutable.ContentSha256,
            dockerExecutable.Length,
            dockerClientProfile.DockerHostSha256,
            dockerClientProfile.DockerTlsCaCertificatePathSha256,
            dockerClientProfile.DockerTlsClientCertificatePathSha256,
            dockerClientProfile.DockerTlsClientKeyPathSha256,
            dockerClientProfile.DockerTlsCaCertificateBundleSha256,
            dockerClientProfile.DockerTlsCaCertificateCount,
            dockerClientProfile.DockerTlsClientCertificateBundleSha256,
            dockerClientProfile.DockerTlsClientCertificateCount,
            dockerClientProfile.DockerTlsClientLeafCertificateSha256,
            dockerClientProfile.DockerTlsClientPublicKeySpkiSha256,
            dockerClientProfile.DockerExpectedServerLeafCertificateSha256,
            dockerClientProfile.DockerExpectedServerPublicKeySpkiSha256,
            dockerClientProfile.DockerCliConfigDirectorySha256,
            dockerClientProfile.DockerTlsVerify,
            dockerClientProfile.ClearInheritedEnvironment,
            image,
            instanceId,
            expectedDaemonIdSha256,
            workspacePath,
            cachePath,
            containerUser,
            networkMode,
            restoreNetworkMode,
            pullPolicy,
            dockerLogDriver,
            _execution.DockerLogMaxSizeMegabytes,
            _execution.DockerLogMaxFiles,
            _execution.CpuLimit,
            _execution.MemoryLimitBytes,
            _execution.PidsLimit,
            _execution.TempFileSystemBytes,
            _execution.ReadOnlyRootFileSystem,
            CommandCaptureContract.Schema,
            CommandCaptureContract.ArtifactDirectory);
    }
    private CommandExecutionEnvironmentFingerprint ComputeDocker(
        ShellCommand command,
        string workingDirectoryIdentity)
    {
        var dockerExecutable = ResolveDockerExecutableIdentity();
        var dockerClientProfile = CreateDockerClientProfileIdentity();
        var image = NormalizeConfigurationValue(
            _execution.DockerImage,
            nameof(AgentExecutionOptions.DockerImage));
        var instanceId = NormalizeConfigurationValue(
            _execution.DockerInstanceId,
            nameof(AgentExecutionOptions.DockerInstanceId));
        var expectedDaemonIdSha256 = HashOptionalDockerDaemonId(_execution.DockerExpectedDaemonId);
        var workspacePath = NormalizeConfigurationValue(
            _execution.ContainerWorkspacePath,
            nameof(AgentExecutionOptions.ContainerWorkspacePath));
        var cachePath = NormalizeConfigurationValue(
            _execution.ContainerCachePath,
            nameof(AgentExecutionOptions.ContainerCachePath));
        var containerUser = NormalizeConfigurationValue(
            _execution.ContainerUser,
            nameof(AgentExecutionOptions.ContainerUser));
        var pullPolicy = NormalizeConfigurationValue(
            _execution.PullPolicy,
            nameof(AgentExecutionOptions.PullPolicy));
        var networkMode = NormalizeConfigurationValue(
            IsRestore(command) ? _execution.RestoreNetworkMode : _execution.NetworkMode,
            IsRestore(command)
                ? nameof(AgentExecutionOptions.RestoreNetworkMode)
                : nameof(AgentExecutionOptions.NetworkMode));
        var dockerLogDriver = NormalizeConfigurationValue(
            _execution.DockerLogDriver,
            nameof(AgentExecutionOptions.DockerLogDriver));

        if (!AgentExecutionOptions.IsValidDockerImageReference(image))
            throw InvalidConfiguration(nameof(AgentExecutionOptions.DockerImage));
        if (!AgentExecutionOptions.IsValidDockerInstanceId(instanceId))
            throw InvalidConfiguration(nameof(AgentExecutionOptions.DockerInstanceId));
        if (!SafeContainerUser.IsMatch(containerUser))
            throw InvalidConfiguration(nameof(AgentExecutionOptions.ContainerUser));
        if (!SafeDockerMode.IsMatch(networkMode) || networkMode.Equals("host", StringComparison.OrdinalIgnoreCase))
            throw InvalidConfiguration(IsRestore(command)
                ? nameof(AgentExecutionOptions.RestoreNetworkMode)
                : nameof(AgentExecutionOptions.NetworkMode));
        if (!AgentExecutionOptions.IsValidPullPolicy(pullPolicy))
            throw InvalidConfiguration(nameof(AgentExecutionOptions.PullPolicy));
        if (!AgentExecutionOptions.IsValidDockerLogPolicy(
                dockerLogDriver,
                _execution.DockerLogMaxSizeMegabytes,
                _execution.DockerLogMaxFiles))
            throw InvalidConfiguration(nameof(AgentExecutionOptions.DockerLogDriver));
        if (!IsSafeContainerPath(workspacePath) || !IsSafeContainerPath(cachePath) ||
            workspacePath.Equals(cachePath, StringComparison.Ordinal))
        {
            throw new DurableOperationIntegrityException(
                "Command execution environment contains invalid container paths.");
        }
        if (_execution.CpuLimit is <= 0 or > 64 ||
            _execution.MemoryLimitBytes < 134_217_728 ||
            _execution.PidsLimit is < 16 or > 4096 ||
            _execution.TempFileSystemBytes < 16_777_216)
        {
            throw new DurableOperationIntegrityException(
                "Command execution environment contains invalid container resource limits.");
        }

        // The complete image reference is deliberately retained here, including every digest byte.
        // Only the final descriptor hash leaves this provider.
        var descriptor = new DockerEnvironmentDescriptor(
            DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
            dockerClientProfile.Mode,
            dockerExecutable.ExecutableName,
            dockerExecutable.PathSha256,
            dockerExecutable.ContentSha256,
            dockerExecutable.Length,
            dockerClientProfile.DockerHostSha256,
            dockerClientProfile.DockerTlsCaCertificatePathSha256,
            dockerClientProfile.DockerTlsClientCertificatePathSha256,
            dockerClientProfile.DockerTlsClientKeyPathSha256,
            dockerClientProfile.DockerTlsCaCertificateBundleSha256,
            dockerClientProfile.DockerTlsCaCertificateCount,
            dockerClientProfile.DockerTlsClientCertificateBundleSha256,
            dockerClientProfile.DockerTlsClientCertificateCount,
            dockerClientProfile.DockerTlsClientLeafCertificateSha256,
            dockerClientProfile.DockerTlsClientPublicKeySpkiSha256,
            dockerClientProfile.DockerExpectedServerLeafCertificateSha256,
            dockerClientProfile.DockerExpectedServerPublicKeySpkiSha256,
            dockerClientProfile.DockerCliConfigDirectorySha256,
            dockerClientProfile.DockerTlsVerify,
            dockerClientProfile.ClearInheritedEnvironment,
            image,
            instanceId,
            expectedDaemonIdSha256,
            workspacePath,
            cachePath,
            containerUser,
            networkMode,
            pullPolicy,
            dockerLogDriver,
            _execution.DockerLogMaxSizeMegabytes,
            _execution.DockerLogMaxFiles,
            _execution.CpuLimit,
            _execution.MemoryLimitBytes,
            _execution.PidsLimit,
            _execution.TempFileSystemBytes,
            _execution.ReadOnlyRootFileSystem,
            CommandCaptureContract.Schema,
            CommandCaptureContract.ArtifactDirectory,
            CreateCommandSettlementPolicy(command),
            HashSensitiveValue(workingDirectoryIdentity, nameof(workingDirectoryIdentity)));

        return CreateFingerprint("docker", descriptor);
    }

    private CommandExecutionEnvironmentFingerprint ComputeHost(
        ShellCommand command,
        string workingDirectoryIdentity)
    {
        var runtime = new HostRuntimeDescriptor(
            NormalizeConfigurationValue(_runtime.OsDescription, nameof(_runtime.OsDescription)),
            NormalizeConfigurationValue(_runtime.OsArchitecture, nameof(_runtime.OsArchitecture)),
            NormalizeConfigurationValue(_runtime.ProcessArchitecture, nameof(_runtime.ProcessArchitecture)),
            NormalizeConfigurationValue(_runtime.FrameworkDescription, nameof(_runtime.FrameworkDescription)),
            NormalizeConfigurationValue(_runtime.RuntimeIdentifier, nameof(_runtime.RuntimeIdentifier)),
            NormalizeConfigurationValue(_runtime.RuntimeVersion, nameof(_runtime.RuntimeVersion)),
            _runtime.Is64BitProcess);

        var environment = ReadRelevantHostEnvironment();
        HostExecutableIdentity executableIdentity;
        try
        {
            executableIdentity = _hostExecutableIdentityProvider.ResolveAndVerify(command.FileName);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw new DurableOperationIntegrityException(
                "Host executable identity could not be verified for the command execution environment.");
        }

        var descriptor = new HostEnvironmentDescriptor(
            DurableCommandExecutionContractProtocol.HostEnvironmentDescriptorContractId,
            runtime,
            environment,
            command.ClearInheritedEnvironment,
            new HostExecutableDescriptor(
                executableIdentity.ExecutableName,
                executableIdentity.PathSha256,
                executableIdentity.ContentSha256,
                executableIdentity.Length),
            CreateCommandSettlementPolicy(command),
            HashSensitiveValue(workingDirectoryIdentity, nameof(workingDirectoryIdentity)));
        return CreateFingerprint("host", descriptor);
    }

    private CommandSettlementPolicyDescriptor CreateCommandSettlementPolicy(ShellCommand command)
    {
        TimeSpan effectiveTimeout;
        try
        {
            effectiveTimeout = command.Timeout ?? TimeSpan.FromSeconds(_defaultCommandTimeoutSeconds);
        }
        catch (OverflowException ex)
        {
            throw new DurableOperationIntegrityException(
                "Command execution timeout could not be represented safely.", ex);
        }

        if (effectiveTimeout <= TimeSpan.Zero ||
            effectiveTimeout > TimeSpan.FromSeconds(AgentOptions.MaximumCommandTimeoutSeconds))
        {
            throw new DurableOperationIntegrityException(
                "Command execution timeout is outside the supported production range.");
        }

        return new CommandSettlementPolicyDescriptor(
            effectiveTimeout.Ticks,
            _maxCommandOutputLength);
    }

    private IReadOnlyList<CommandTargetHashedEnvironmentEntry> ReadRelevantHostEnvironment()
    {
        var comparer = _runtime.EnvironmentVariableNamesCaseInsensitive
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var relevantNames = new HashSet<string>(HostEnvironmentVariableNames, comparer);
        var values = new Dictionary<string, string?>(comparer);
        var sourceCount = 0;

        try
        {
            var source = _hostEnvironmentSource() ??
                         throw new DurableOperationIntegrityException(
                             "Command execution environment source returned no environment collection.");
            foreach (var pair in source)
            {
                sourceCount++;
                if (sourceCount > CommandExecutionEnvironmentFingerprintLimits.MaximumSourceEnvironmentVariables)
                    throw new DurableOperationIntegrityException(
                        "Command execution environment source exceeds its maximum entry count.");
                if (pair.Key is null || !relevantNames.Contains(pair.Key))
                    continue;
                if (pair.Key.Length > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentNameCharacters ||
                    pair.Key.Contains('\0') || pair.Key.Contains('\r') || pair.Key.Contains('\n'))
                {
                    throw new DurableOperationIntegrityException(
                        "Command execution environment contains an invalid environment variable name.");
                }
                if (values.TryGetValue(pair.Key, out var previous))
                {
                    if (!string.Equals(previous, pair.Value, StringComparison.Ordinal))
                        throw new DurableOperationIntegrityException(
                            $"Command execution environment contains conflicting values for {pair.Key}.");
                    continue;
                }
                values.Add(pair.Key, pair.Value);
            }
        }
        catch (DurableOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new DurableOperationIntegrityException(
                "Command execution environment could not be read safely.", ex);
        }

        if (values.Count > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentVariables)
            throw new DurableOperationIntegrityException(
                "Command execution environment contains too many relevant environment variables.");

        return HostEnvironmentVariableNames
            .OrderBy(name => name, StringComparer.Ordinal)
            .Select(name => values.TryGetValue(name, out var value)
                ? new CommandTargetHashedEnvironmentEntry(name, true, HashEnvironmentValue(value, name))
                : new CommandTargetHashedEnvironmentEntry(name, false, null))
            .ToArray();
    }

    private static CommandExecutionEnvironmentFingerprint CreateFingerprint(string backend, object descriptor)
    {
        byte[] canonical;
        try
        {
            canonical = CanonicalJsonV1.SerializeToUtf8Bytes(descriptor);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new DurableOperationIntegrityException(
                "Command execution environment could not be canonicalized.", ex);
        }

        if (canonical.Length > CommandExecutionEnvironmentFingerprintLimits.MaximumCanonicalBytes)
            throw new DurableOperationIntegrityException(
                "Command execution environment fingerprint input exceeds its maximum canonical size.");

        return new CommandExecutionEnvironmentFingerprint(
            CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
            backend,
            Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant());
    }

    private DockerExecutableIdentity ResolveDockerExecutableIdentity()
    {
        try
        {
            return _dockerExecutableIdentityProvider.ResolveAndVerify();
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or IOException or
            UnauthorizedAccessException or NotSupportedException)
        {
            throw new DurableOperationIntegrityException(
                "Docker executable identity could not be verified for the command execution environment.");
        }
    }

    private DockerClientProfileIdentity CreateDockerClientProfileIdentity()
    {
        if (!_execution.HasValidDockerClientProfileConfiguration())
            throw InvalidConfiguration(nameof(AgentExecutionOptions.DockerHost));

        if (!_execution.HasAnyDockerClientProfileSetting())
        {
            return new DockerClientProfileIdentity(
                Mode: AgentExecutionOptions.InheritedDockerClientProfile,
                DockerHostSha256: null,
                DockerTlsCaCertificatePathSha256: null,
                DockerTlsClientCertificatePathSha256: null,
                DockerTlsClientKeyPathSha256: null,
                DockerTlsCaCertificateBundleSha256: null,
                DockerTlsCaCertificateCount: null,
                DockerTlsClientCertificateBundleSha256: null,
                DockerTlsClientCertificateCount: null,
                DockerTlsClientLeafCertificateSha256: null,
                DockerTlsClientPublicKeySpkiSha256: null,
                DockerExpectedServerLeafCertificateSha256: null,
                DockerExpectedServerPublicKeySpkiSha256: null,
                DockerCliConfigDirectorySha256: null,
                DockerTlsVerify: false,
                ClearInheritedEnvironment: false);
        }

        DockerClientTlsMaterialIdentity tlsMaterial;
        try
        {
            tlsMaterial = _dockerClientTlsMaterialIdentityProvider.ResolveAndVerify();
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or IOException or
            UnauthorizedAccessException or NotSupportedException)
        {
            throw new DurableOperationIntegrityException(
                "Docker mutual-TLS material identity could not be verified.");
        }

        return new DockerClientProfileIdentity(
            Mode: AgentExecutionOptions.ExplicitDockerClientProfile,
            DockerHostSha256: HashSensitiveValue(
                NormalizeConfigurationValue(
                    _execution.DockerHost,
                    nameof(AgentExecutionOptions.DockerHost)),
                nameof(AgentExecutionOptions.DockerHost)),
            DockerTlsCaCertificatePathSha256: HashSensitiveValue(
                NormalizeConfigurationValue(
                    _execution.DockerTlsCaCertificatePath,
                    nameof(AgentExecutionOptions.DockerTlsCaCertificatePath)),
                nameof(AgentExecutionOptions.DockerTlsCaCertificatePath)),
            DockerTlsClientCertificatePathSha256: HashSensitiveValue(
                NormalizeConfigurationValue(
                    _execution.DockerTlsClientCertificatePath,
                    nameof(AgentExecutionOptions.DockerTlsClientCertificatePath)),
                nameof(AgentExecutionOptions.DockerTlsClientCertificatePath)),
            DockerTlsClientKeyPathSha256: HashSensitiveValue(
                NormalizeConfigurationValue(
                    _execution.DockerTlsClientKeyPath,
                    nameof(AgentExecutionOptions.DockerTlsClientKeyPath)),
                nameof(AgentExecutionOptions.DockerTlsClientKeyPath)),
            DockerTlsCaCertificateBundleSha256: tlsMaterial.CaCertificateBundleSha256,
            DockerTlsCaCertificateCount: tlsMaterial.CaCertificateCount,
            DockerTlsClientCertificateBundleSha256: tlsMaterial.ClientCertificateBundleSha256,
            DockerTlsClientCertificateCount: tlsMaterial.ClientCertificateCount,
            DockerTlsClientLeafCertificateSha256: tlsMaterial.ClientLeafCertificateSha256,
            DockerTlsClientPublicKeySpkiSha256: tlsMaterial.ClientPublicKeySpkiSha256,
            DockerExpectedServerLeafCertificateSha256:
                _execution.DockerExpectedServerLeafCertificateSha256,
            DockerExpectedServerPublicKeySpkiSha256:
                _execution.DockerExpectedServerPublicKeySpkiSha256,
            DockerCliConfigDirectorySha256: HashSensitiveValue(
                NormalizeConfigurationValue(
                    _execution.DockerCliConfigDirectory,
                    nameof(AgentExecutionOptions.DockerCliConfigDirectory)),
                nameof(AgentExecutionOptions.DockerCliConfigDirectory)),
            DockerTlsVerify: true,
            ClearInheritedEnvironment: true);
    }

    private static string HashOptionalDockerDaemonId(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (!AgentExecutionOptions.IsValidDockerDaemonId(value))
            throw InvalidConfiguration(nameof(AgentExecutionOptions.DockerExpectedDaemonId));
        return HashSensitiveValue(value, nameof(AgentExecutionOptions.DockerExpectedDaemonId));
    }

    private static string? HashEnvironmentValue(string? value, string name)
    {
        if (value is null) return null;
        if (value.Length > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentValueCharacters)
            throw new DurableOperationIntegrityException(
                $"Command execution environment variable {name} exceeds the allowed length.");
        return HashSensitiveValue(value, name);
    }

    private static string HashSensitiveValue(string value, string name)
    {
        if (value.Contains('\0') || value.Contains('\r') || value.Contains('\n'))
            throw new DurableOperationIntegrityException(
                $"Command execution environment value {name} contains forbidden control characters.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private static string NormalizeConfigurationValue(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw InvalidConfiguration(name);
        if (value.Length > CommandExecutionEnvironmentFingerprintLimits.MaximumConfigurationValueCharacters)
            throw new DurableOperationIntegrityException(
                $"Command execution environment configuration {name} exceeds the allowed length.");

        if (value.Length == 0 || value.Contains('\0') || value.Contains('\r') || value.Contains('\n') ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw InvalidConfiguration(name);
        }
        return value;
    }

    private static DurableOperationIntegrityException InvalidConfiguration(string name) =>
        new($"Command execution environment configuration {name} is invalid.");

    private static bool IsRestore(ShellCommand command) =>
        command.Arguments.Count > 0 &&
        command.Arguments[0].Equals("restore", StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeContainerPath(string path) =>
        path.StartsWith("/", StringComparison.Ordinal) &&
        path.IndexOfAny([':', ',', '\r', '\n', '\0']) < 0 &&
        !path.Contains("..", StringComparison.Ordinal);

    private static IEnumerable<KeyValuePair<string, string?>> ReadHostEnvironment()
    {
        foreach (var name in HostEnvironmentVariableNames)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (value is not null)
                yield return new KeyValuePair<string, string?>(name, value);
        }
    }

    private sealed record DockerEnvironmentDescriptor(
        string Schema,
        string DockerClientProfile,
        string DockerExecutableName,
        string DockerExecutablePathSha256,
        string DockerExecutableContentSha256,
        long DockerExecutableLength,
        string? DockerHostSha256,
        string? DockerTlsCaCertificatePathSha256,
        string? DockerTlsClientCertificatePathSha256,
        string? DockerTlsClientKeyPathSha256,
        string? DockerTlsCaCertificateBundleSha256,
        int? DockerTlsCaCertificateCount,
        string? DockerTlsClientCertificateBundleSha256,
        int? DockerTlsClientCertificateCount,
        string? DockerTlsClientLeafCertificateSha256,
        string? DockerTlsClientPublicKeySpkiSha256,
        string? DockerExpectedServerLeafCertificateSha256,
        string? DockerExpectedServerPublicKeySpkiSha256,
        string? DockerCliConfigDirectorySha256,
        bool DockerTlsVerify,
        bool ClearInheritedEnvironment,
        string DockerImage,
        string DockerInstanceId,
        string DockerExpectedDaemonIdSha256,
        string ContainerWorkspacePath,
        string ContainerCachePath,
        string ContainerUser,
        string NetworkMode,
        string PullPolicy,
        string DockerLogDriver,
        int DockerLogMaxSizeMegabytes,
        int DockerLogMaxFiles,
        decimal CpuLimit,
        long MemoryLimitBytes,
        int PidsLimit,
        long TempFileSystemBytes,
        bool ReadOnlyRootFileSystem,
        string CommandCaptureSchema,
        string CommandCaptureArtifactDirectory,
        CommandSettlementPolicyDescriptor CommandSettlementPolicy,
        string WorkingDirectoryIdentitySha256);

    private sealed record DockerClientProfileIdentity(
        string Mode,
        string? DockerHostSha256,
        string? DockerTlsCaCertificatePathSha256,
        string? DockerTlsClientCertificatePathSha256,
        string? DockerTlsClientKeyPathSha256,
        string? DockerTlsCaCertificateBundleSha256,
        int? DockerTlsCaCertificateCount,
        string? DockerTlsClientCertificateBundleSha256,
        int? DockerTlsClientCertificateCount,
        string? DockerTlsClientLeafCertificateSha256,
        string? DockerTlsClientPublicKeySpkiSha256,
        string? DockerExpectedServerLeafCertificateSha256,
        string? DockerExpectedServerPublicKeySpkiSha256,
        string? DockerCliConfigDirectorySha256,
        bool DockerTlsVerify,
        bool ClearInheritedEnvironment);

    private sealed record HostEnvironmentDescriptor(
        string Schema,
        HostRuntimeDescriptor Runtime,
        IReadOnlyList<CommandTargetHashedEnvironmentEntry> Environment,
        bool ClearInheritedEnvironment,
        HostExecutableDescriptor Executable,
        CommandSettlementPolicyDescriptor CommandSettlementPolicy,
        string WorkingDirectoryIdentitySha256);

    private sealed record HostExecutableDescriptor(
        string Name,
        string PathSha256,
        string ContentSha256,
        long Length);

    private sealed record CommandSettlementPolicyDescriptor(
        long EffectiveTimeoutTicks,
        int MaxOutputCharactersPerStream);

    private sealed record HostRuntimeDescriptor(
        string OsDescription,
        string OsArchitecture,
        string ProcessArchitecture,
        string FrameworkDescription,
        string RuntimeIdentifier,
        string RuntimeVersion,
        bool Is64BitProcess);

    private sealed record HashedEnvironmentEntry(
        string Name,
        bool IsDefined,
        string? ValueSha256);
}

internal sealed record HostRuntimeIdentity(
    string OsDescription,
    string OsArchitecture,
    string ProcessArchitecture,
    string FrameworkDescription,
    string RuntimeIdentifier,
    string RuntimeVersion,
    bool Is64BitProcess,
    bool EnvironmentVariableNamesCaseInsensitive)
{
    public static HostRuntimeIdentity Capture() => new(
        RuntimeInformation.OSDescription,
        RuntimeInformation.OSArchitecture.ToString(),
        RuntimeInformation.ProcessArchitecture.ToString(),
        RuntimeInformation.FrameworkDescription,
        RuntimeInformation.RuntimeIdentifier,
        Environment.Version.ToString(),
        Environment.Is64BitProcess,
        OperatingSystem.IsWindows());
}








