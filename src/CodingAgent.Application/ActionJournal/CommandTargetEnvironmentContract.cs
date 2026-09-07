using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;

namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Deployment-level, command-independent identity of the configured execution target. The digest
/// deliberately excludes per-command working-directory identity and timeout overrides; those remain
/// frozen by <see cref="CommandExecutionEnvironmentFingerprint"/> and the semantic input envelope.
/// </summary>
public sealed record CommandTargetEnvironmentFingerprint(
    short SchemaVersion,
    string DescriptorContractId,
    string Sha256);

public sealed record CommandTargetEnvironmentDescriptor(
    string Schema,
    string ConfiguredBackend,
    string RoutingContractId,
    int DefaultCommandTimeoutSeconds,
    int MaxOutputCharactersPerStream,
    CommandTargetHostEnvironmentDescriptor? Host,
    CommandTargetDockerEnvironmentDescriptor? Docker);

public sealed record CommandTargetHostEnvironmentDescriptor(
    string EnvironmentDescriptorContractId,
    string BackendContractId,
    string LifecycleContractId,
    string CaptureContractId,
    CommandTargetHostRuntimeDescriptor Runtime,
    IReadOnlyList<CommandTargetHashedEnvironmentEntry> Environment,
    IReadOnlyList<CommandTargetHostExecutableDescriptor> Executables);

public sealed record CommandTargetHostExecutableDescriptor(
    string Name,
    string PathSha256,
    string ContentSha256,
    long Length);

public sealed record CommandTargetDockerEnvironmentDescriptor(
    string EnvironmentDescriptorContractId,
    string BackendContractId,
    string LifecycleContractId,
    string CaptureContractId,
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
    string RestoreNetworkMode,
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
    string CommandCaptureArtifactDirectory);

public sealed record CommandTargetHostRuntimeDescriptor(
    string OsDescription,
    string OsArchitecture,
    string ProcessArchitecture,
    string FrameworkDescription,
    string RuntimeIdentifier,
    string RuntimeVersion,
    bool Is64BitProcess);

public sealed record CommandTargetHashedEnvironmentEntry(
    string Name,
    bool IsDefined,
    string? ValueSha256);

public static partial class CommandTargetEnvironmentContractProtocol
{
    public const short LegacySchemaVersion = 1;
    public const string LegacyDescriptorContractId = "command-target-environment/v1";
    public const short PreviousSchemaVersion = 2;
    public const string PreviousDescriptorContractId = "command-target-environment/v2";
    public const short PreviousCurrentSchemaVersion = 3;
    public const string PreviousCurrentDescriptorContractId = "command-target-environment/v3";
    public const short PreviousDockerExecutableIdentitySchemaVersion = 4;
    public const string PreviousDockerExecutableIdentityDescriptorContractId =
        "command-target-environment/v4";
    public const short PreviousDockerClientMaterialIdentitySchemaVersion = 5;
    public const string PreviousDockerClientMaterialIdentityDescriptorContractId =
        "command-target-environment/v5";
    public const short CurrentSchemaVersion = 6;
    public const string DescriptorContractId = "command-target-environment/v6";
    public const int MaximumCanonicalBytes = 131_072;
    public const long MaximumHostExecutableLengthBytes = 512L * 1024 * 1024;
    public const int MaximumDockerTlsCaCertificates = 16;
    public const int MaximumDockerTlsClientCertificates = 8;

    public static readonly IReadOnlyList<string> HostBackendExecutableNames =
    [
        "dotnet",
        "git"
    ];

    public static readonly IReadOnlyList<string> DockerBackendHostExecutableNames =
    [
        "git"
    ];

    public static readonly IReadOnlyList<string> RelevantHostEnvironmentVariableNames =
    [
        "DOTNET_CLI_HOME",
        "DOTNET_CLI_TELEMETRY_OPTOUT",
        "DOTNET_HOST_PATH",
        "DOTNET_MULTILEVEL_LOOKUP",
        "DOTNET_NOLOGO",
        "DOTNET_ROLL_FORWARD",
        "DOTNET_ROLL_FORWARD_TO_PRERELEASE",
        "DOTNET_ROOT",
        "DOTNET_ROOT(x86)",
        "DOTNET_ROOT_X64",
        "DOTNET_ROOT_X86",
        "MSBUILD_EXE_PATH",
        "MSBuildSDKsPath",
        "NUGET_CREDENTIALPROVIDERS_PATH",
        "NUGET_HTTP_CACHE_PATH",
        "NUGET_PACKAGES",
        "NUGET_PLUGINS_CACHE_PATH",
        "NUGET_SCRATCH",
        "PATH",
        "PATHEXT"
    ];

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeDockerModeRegex();

    [GeneratedRegex("^[1-9][0-9]{0,9}(:[1-9][0-9]{0,9})?$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeContainerUserRegex();

    public static CommandTargetEnvironmentFingerprint Create(
        CommandTargetEnvironmentDescriptor descriptor)
    {
        ValidateProductionDescriptor(descriptor);

        byte[] canonical;
        try
        {
            canonical = CanonicalJsonV1.SerializeToUtf8Bytes(descriptor);
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new DurableOperationIntegrityException(
                "Command target environment could not be canonicalized.",
                exception);
        }

        if (canonical.Length > MaximumCanonicalBytes)
            throw new DurableOperationIntegrityException(
                "Command target environment exceeds its maximum canonical size.");

        return new CommandTargetEnvironmentFingerprint(
            CurrentSchemaVersion,
            DescriptorContractId,
            Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant());
    }

    public static bool IsCurrent(CommandTargetEnvironmentFingerprint? fingerprint) =>
        fingerprint is not null &&
        fingerprint.SchemaVersion == CurrentSchemaVersion &&
        string.Equals(fingerprint.DescriptorContractId, DescriptorContractId, StringComparison.Ordinal) &&
        CommandCaptureContract.IsLowerSha256(fingerprint.Sha256);

    public static void ValidateProductionDescriptor(CommandTargetEnvironmentDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ValidateIdentifier(descriptor.Schema, DescriptorContractId, nameof(descriptor.Schema));
        ValidateIdentifier(
            descriptor.RoutingContractId,
            DurableCommandExecutionContractProtocol.RoutingContractId,
            nameof(descriptor.RoutingContractId));
        if (descriptor.DefaultCommandTimeoutSeconds is < AgentOptions.MinimumCommandTimeoutSeconds or
            > AgentOptions.MaximumCommandTimeoutSeconds)
        {
            throw Invalid(nameof(descriptor.DefaultCommandTimeoutSeconds));
        }
        if (descriptor.MaxOutputCharactersPerStream is < AgentOptions.MinimumCommandOutputLength or
            > AgentOptions.MaximumCommandOutputLength)
        {
            throw Invalid(nameof(descriptor.MaxOutputCharactersPerStream));
        }

        switch (descriptor.ConfiguredBackend)
        {
            case DurableCommandExecutionContractProtocol.HostBackend:
                if (descriptor.Host is null || descriptor.Docker is not null)
                    throw Invalid(nameof(descriptor.ConfiguredBackend));
                ValidateHost(descriptor.Host, HostBackendExecutableNames);
                break;
            case DurableCommandExecutionContractProtocol.DockerBackend:
                if (descriptor.Host is null || descriptor.Docker is null)
                    throw Invalid(nameof(descriptor.ConfiguredBackend));
                ValidateHost(descriptor.Host, DockerBackendHostExecutableNames);
                ValidateDocker(descriptor.Docker);
                break;
            default:
                throw Invalid(nameof(descriptor.ConfiguredBackend));
        }
    }

    private static void ValidateHost(
        CommandTargetHostEnvironmentDescriptor host,
        IReadOnlyList<string> expectedExecutableNames)
    {
        ValidateIdentifier(
            host.EnvironmentDescriptorContractId,
            DurableCommandExecutionContractProtocol.HostEnvironmentDescriptorContractId,
            nameof(host.EnvironmentDescriptorContractId));
        ValidateIdentifier(
            host.BackendContractId,
            DurableCommandExecutionContractProtocol.HostBackendContractId,
            nameof(host.BackendContractId));
        ValidateIdentifier(
            host.LifecycleContractId,
            DurableCommandExecutionContractProtocol.HostLifecycleContractId,
            nameof(host.LifecycleContractId));
        ValidateIdentifier(
            host.CaptureContractId,
            DurableCommandExecutionContractProtocol.HostCaptureContractId,
            nameof(host.CaptureContractId));
        ArgumentNullException.ThrowIfNull(host.Runtime);
        ValidateText(host.Runtime.OsDescription, nameof(host.Runtime.OsDescription));
        ValidateText(host.Runtime.OsArchitecture, nameof(host.Runtime.OsArchitecture));
        ValidateText(host.Runtime.ProcessArchitecture, nameof(host.Runtime.ProcessArchitecture));
        ValidateText(host.Runtime.FrameworkDescription, nameof(host.Runtime.FrameworkDescription));
        ValidateText(host.Runtime.RuntimeIdentifier, nameof(host.Runtime.RuntimeIdentifier));
        ValidateText(host.Runtime.RuntimeVersion, nameof(host.Runtime.RuntimeVersion));

        ArgumentNullException.ThrowIfNull(host.Environment);
        if (host.Environment.Count != RelevantHostEnvironmentVariableNames.Count)
            throw Invalid(nameof(host.Environment));
        for (var index = 0; index < RelevantHostEnvironmentVariableNames.Count; index++)
        {
            var entry = host.Environment[index] ?? throw Invalid(nameof(host.Environment));
            if (!string.Equals(
                    entry.Name,
                    RelevantHostEnvironmentVariableNames[index],
                    StringComparison.Ordinal))
            {
                throw Invalid(nameof(host.Environment));
            }
            if (!entry.IsDefined && entry.ValueSha256 is not null)
                throw Invalid(nameof(host.Environment));
            if (entry.ValueSha256 is not null && !CommandCaptureContract.IsLowerSha256(entry.ValueSha256))
                throw Invalid(nameof(host.Environment));
        }

        ArgumentNullException.ThrowIfNull(host.Executables);
        if (host.Executables.Count != expectedExecutableNames.Count)
            throw Invalid(nameof(host.Executables));
        for (var index = 0; index < expectedExecutableNames.Count; index++)
        {
            var executable = host.Executables[index] ?? throw Invalid(nameof(host.Executables));
            if (!string.Equals(executable.Name, expectedExecutableNames[index], StringComparison.Ordinal) ||
                !AgentExecutionOptions.IsValidHostExecutableName(executable.Name) ||
                !string.Equals(executable.Name, executable.Name.ToLowerInvariant(), StringComparison.Ordinal) ||
                !CommandCaptureContract.IsLowerSha256(executable.PathSha256) ||
                !CommandCaptureContract.IsLowerSha256(executable.ContentSha256) ||
                executable.Length is <= 0 or > MaximumHostExecutableLengthBytes)
            {
                throw Invalid(nameof(host.Executables));
            }
        }
    }

    private static void ValidateDocker(CommandTargetDockerEnvironmentDescriptor docker)
    {
        ValidateIdentifier(
            docker.EnvironmentDescriptorContractId,
            DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
            nameof(docker.EnvironmentDescriptorContractId));
        ValidateIdentifier(
            docker.BackendContractId,
            DurableCommandExecutionContractProtocol.DockerBackendContractId,
            nameof(docker.BackendContractId));
        ValidateIdentifier(
            docker.LifecycleContractId,
            DurableCommandExecutionContractProtocol.DockerLifecycleContractId,
            nameof(docker.LifecycleContractId));
        ValidateIdentifier(
            docker.CaptureContractId,
            DurableCommandExecutionContractProtocol.DockerCaptureContractId,
            nameof(docker.CaptureContractId));
        ValidateIdentifier(
            docker.CommandCaptureSchema,
            CommandCaptureContract.Schema,
            nameof(docker.CommandCaptureSchema));
        ValidateIdentifier(
            docker.CommandCaptureArtifactDirectory,
            CommandCaptureContract.ArtifactDirectory,
            nameof(docker.CommandCaptureArtifactDirectory));

        if (!string.Equals(docker.DockerExecutableName, "docker", StringComparison.Ordinal) ||
            !CommandCaptureContract.IsLowerSha256(docker.DockerExecutablePathSha256) ||
            !CommandCaptureContract.IsLowerSha256(docker.DockerExecutableContentSha256) ||
            docker.DockerExecutableLength is <= 0 or > MaximumHostExecutableLengthBytes ||
            !CommandCaptureContract.IsLowerSha256(docker.DockerExpectedDaemonIdSha256) ||
            !HasValidDockerClientProfile(docker))
        {
            throw Invalid(nameof(docker.DockerClientProfile));
        }
        if (!AgentExecutionOptions.IsDigestPinnedDockerImage(docker.DockerImage) ||
            !AgentExecutionOptions.IsValidDockerInstanceId(docker.DockerInstanceId) ||
            !SafeContainerUserRegex().IsMatch(docker.ContainerUser) ||
            !IsSafeNetworkMode(docker.NetworkMode) ||
            !IsSafeNetworkMode(docker.RestoreNetworkMode) ||
            !string.Equals(docker.PullPolicy, "never", StringComparison.Ordinal) ||
            !AgentExecutionOptions.IsValidDockerLogPolicy(
                docker.DockerLogDriver,
                docker.DockerLogMaxSizeMegabytes,
                docker.DockerLogMaxFiles) ||
            !string.Equals(docker.DockerLogDriver, "local", StringComparison.Ordinal) ||
            !IsSafeContainerPath(docker.ContainerWorkspacePath) ||
            !IsSafeContainerPath(docker.ContainerCachePath) ||
            string.Equals(docker.ContainerWorkspacePath, docker.ContainerCachePath, StringComparison.Ordinal) ||
            docker.CpuLimit is <= 0 or > 64 ||
            docker.MemoryLimitBytes < 134_217_728 ||
            docker.PidsLimit is < 16 or > 4096 ||
            docker.TempFileSystemBytes < 16_777_216 ||
            !docker.ReadOnlyRootFileSystem)
        {
            throw Invalid(nameof(CommandTargetDockerEnvironmentDescriptor));
        }
    }

    private static bool HasValidDockerClientProfile(CommandTargetDockerEnvironmentDescriptor docker)
    {
        if (string.Equals(
                docker.DockerClientProfile,
                AgentExecutionOptions.InheritedDockerClientProfile,
                StringComparison.Ordinal))
        {
            return docker.DockerHostSha256 is null &&
                   docker.DockerTlsCaCertificatePathSha256 is null &&
                   docker.DockerTlsClientCertificatePathSha256 is null &&
                   docker.DockerTlsClientKeyPathSha256 is null &&
                   docker.DockerTlsCaCertificateBundleSha256 is null &&
                   docker.DockerTlsCaCertificateCount is null &&
                   docker.DockerTlsClientCertificateBundleSha256 is null &&
                   docker.DockerTlsClientCertificateCount is null &&
                   docker.DockerTlsClientLeafCertificateSha256 is null &&
                   docker.DockerTlsClientPublicKeySpkiSha256 is null &&
                   docker.DockerExpectedServerLeafCertificateSha256 is null &&
                   docker.DockerExpectedServerPublicKeySpkiSha256 is null &&
                   docker.DockerCliConfigDirectorySha256 is null &&
                   !docker.DockerTlsVerify &&
                   !docker.ClearInheritedEnvironment;
        }

        return string.Equals(
                   docker.DockerClientProfile,
                   AgentExecutionOptions.ExplicitDockerClientProfile,
                   StringComparison.Ordinal) &&
               CommandCaptureContract.IsLowerSha256(docker.DockerHostSha256) &&
               CommandCaptureContract.IsLowerSha256(docker.DockerTlsCaCertificatePathSha256) &&
               CommandCaptureContract.IsLowerSha256(docker.DockerTlsClientCertificatePathSha256) &&
               CommandCaptureContract.IsLowerSha256(docker.DockerTlsClientKeyPathSha256) &&
               CommandCaptureContract.IsLowerSha256(docker.DockerTlsCaCertificateBundleSha256) &&
               docker.DockerTlsCaCertificateCount is >= 1 and <= MaximumDockerTlsCaCertificates &&
               CommandCaptureContract.IsLowerSha256(docker.DockerTlsClientCertificateBundleSha256) &&
               docker.DockerTlsClientCertificateCount is >= 1 and <= MaximumDockerTlsClientCertificates &&
               CommandCaptureContract.IsLowerSha256(docker.DockerTlsClientLeafCertificateSha256) &&
               CommandCaptureContract.IsLowerSha256(docker.DockerTlsClientPublicKeySpkiSha256) &&
               CommandCaptureContract.IsLowerSha256(docker.DockerExpectedServerLeafCertificateSha256) &&
               CommandCaptureContract.IsLowerSha256(docker.DockerExpectedServerPublicKeySpkiSha256) &&
               CommandCaptureContract.IsLowerSha256(docker.DockerCliConfigDirectorySha256) &&
               docker.DockerTlsVerify &&
               docker.ClearInheritedEnvironment;
    }

    private static bool IsSafeNetworkMode(string value) =>
        SafeDockerModeRegex().IsMatch(value) &&
        !value.Equals("host", StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeContainerPath(string value) =>
        value.StartsWith("/", StringComparison.Ordinal) &&
        value.IndexOfAny([':', ',', '\r', '\n', '\0']) < 0 &&
        !value.Contains("..", StringComparison.Ordinal);

    private static void ValidateIdentifier(string? value, string expected, string name)
    {
        if (!string.Equals(value, expected, StringComparison.Ordinal))
            throw Invalid(name);
    }

    private static void ValidateText(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > CommandExecutionEnvironmentFingerprintLimits.MaximumConfigurationValueCharacters ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
            value.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw Invalid(name);
        }
    }

    private static DurableOperationIntegrityException Invalid(string name) =>
        new($"Command target environment field {name} is invalid.");
}


