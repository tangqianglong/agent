using CodingAgent.Application.Execution;

namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Explicit, versioned command execution evidence persisted independently from the semantic input
/// hash. Versioned identifiers are compared ordinally; they are never inferred from the current
/// worker, an image tag, or an observation receipt. The tool-artifact identity is the exact
/// content-addressed writer artifact that contains the in-process tool implementation.
/// </summary>
public sealed record DurableCommandExecutionContract(
    short SchemaVersion,
    short EnvironmentSchemaVersion,
    string EnvironmentSha256,
    string Backend,
    string EnvironmentDescriptorContractId,
    string BackendContractId,
    string LifecycleContractId,
    string CaptureContractId,
    string RoutingContractId,
    string ToolContractId,
    short? TargetEnvironmentSchemaVersion = null,
    string? TargetEnvironmentDescriptorContractId = null,
    string? TargetEnvironmentSha256 = null,
    short? ToolArtifactSchemaVersion = null,
    string? ToolArtifactSha256 = null);

public static class DurableCommandExecutionContractProtocol
{
    public const short LegacySchemaVersion = 1;
    public const short TargetEnvironmentSchemaVersion = 2;
    public const short PreviousSchemaVersion = 3;
    public const short PreviousCurrentSchemaVersion = 4;
    public const short PreviousDockerExecutableIdentitySchemaVersion = 5;
    public const short PreviousDockerClientProfileIdentitySchemaVersion = 6;
    public const short PreviousDockerClientMaterialIdentitySchemaVersion = 7;
    public const short CurrentSchemaVersion = 8;
    public const int MaximumContractIdCharacters = 128;

    public const string HostBackend = "host";
    public const string DockerBackend = "docker";

    public const string LegacyHostEnvironmentDescriptorContractId =
        "command-execution-environment/host/v3";
    public const string PreviousHostEnvironmentDescriptorContractId =
        "command-execution-environment/host/v4";
    public const string HostEnvironmentDescriptorContractId =
        "command-execution-environment/host/v5";
    public const string LegacyDockerEnvironmentDescriptorContractId =
        "command-execution-environment/docker/v7";
    public const string PreviousDockerEnvironmentDescriptorContractId =
        "command-execution-environment/docker/v8";
    public const string PreviousDockerClientProfileEnvironmentDescriptorContractId =
        "command-execution-environment/docker/v9";
    public const string PreviousDockerClientMaterialEnvironmentDescriptorContractId =
        "command-execution-environment/docker/v10";
    public const string DockerEnvironmentDescriptorContractId =
        "command-execution-environment/docker/v11";

    public const string HostBackendContractId = "command-execution/host/v1";
    public const string DockerBackendContractId = "command-execution/docker/v5";

    public const string HostLifecycleContractId =
        "command-execution-lifecycle/host-process/v1";
    public const string DockerLifecycleContractId =
        "command-execution-lifecycle/docker-durable-container/v5";

    public const string HostCaptureContractId = "command-capture/host-process/v1";
    public const string DockerCaptureContractId = CommandCaptureContract.Schema;

    public const string RoutingContractId =
        "command-execution-routing/dotnet-docker-otherwise-host/v1";

    /// <summary>
    /// The reviewed manifest binds a command tool to the independently admitted target writer
    /// artifact instead of accepting a mutable path, assembly version, or release label.
    /// </summary>
    public const string TargetWriterArtifactBinding = "target-writer-artifact/v1";

    public static DurableCommandExecutionContract Create(
        CommandExecutionEnvironmentFingerprint environment,
        CommandTargetEnvironmentFingerprint targetEnvironment,
        string toolContractId,
        AgentWriterArtifactIdentity toolArtifact)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(targetEnvironment);
        ArgumentNullException.ThrowIfNull(toolArtifact);
        ValidateToolContractId(toolContractId);

        if (environment.SchemaVersion != CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion)
            throw new ArgumentException(
                "Command execution environment schema is not current.",
                nameof(environment));
        if (!CommandCaptureContract.IsLowerSha256(environment.Sha256))
            throw new ArgumentException(
                "Command execution environment SHA-256 is not canonical.",
                nameof(environment));
        if (!CommandTargetEnvironmentContractProtocol.IsCurrent(targetEnvironment))
            throw new ArgumentException(
                "Command target environment is not current and canonical.",
                nameof(targetEnvironment));
        if (!AgentWriterArtifactIdentityProtocol.IsValid(toolArtifact))
            throw new ArgumentException(
                "Command tool artifact identity is not current and canonical.",
                nameof(toolArtifact));

        return environment.Backend switch
        {
            HostBackend => new DurableCommandExecutionContract(
                CurrentSchemaVersion,
                environment.SchemaVersion,
                environment.Sha256,
                HostBackend,
                HostEnvironmentDescriptorContractId,
                HostBackendContractId,
                HostLifecycleContractId,
                HostCaptureContractId,
                RoutingContractId,
                toolContractId,
                targetEnvironment.SchemaVersion,
                targetEnvironment.DescriptorContractId,
                targetEnvironment.Sha256,
                toolArtifact.SchemaVersion,
                toolArtifact.Sha256),
            DockerBackend => new DurableCommandExecutionContract(
                CurrentSchemaVersion,
                environment.SchemaVersion,
                environment.Sha256,
                DockerBackend,
                DockerEnvironmentDescriptorContractId,
                DockerBackendContractId,
                DockerLifecycleContractId,
                DockerCaptureContractId,
                RoutingContractId,
                toolContractId,
                targetEnvironment.SchemaVersion,
                targetEnvironment.DescriptorContractId,
                targetEnvironment.Sha256,
                toolArtifact.SchemaVersion,
                toolArtifact.Sha256),
            _ => throw new ArgumentException(
                "Command execution backend is not supported by the durable contract.",
                nameof(environment))
        };
    }

    /// <summary>
    /// Validates persisted structure without claiming that a historical envelope is executable by
    /// the current worker. Schemas 1 through 7 remain readable for terminal history; only schema 8
    /// is current. Missing historical identities remain unknown and are never backfilled.
    /// </summary>
    public static bool IsStructurallyValid(
        DurableCommandExecutionContract? contract,
        string expectedToolContractId)
    {
        if (!HasValidBaseEnvelope(contract, expectedToolContractId))
            return false;

        return contract!.SchemaVersion switch
        {
            LegacySchemaVersion =>
                HasNoTargetEnvironment(contract) && HasNoToolArtifact(contract),
            TargetEnvironmentSchemaVersion =>
                HasLegacyTargetEnvironment(contract) && HasNoToolArtifact(contract),
            PreviousSchemaVersion =>
                HasLegacyTargetEnvironment(contract) && HasCurrentToolArtifact(contract),
            PreviousCurrentSchemaVersion =>
                HasPreviousTargetEnvironment(contract) &&
                HasCurrentToolArtifact(contract) &&
                HasSchemaFourEnvironmentDescriptor(contract),
            PreviousDockerExecutableIdentitySchemaVersion =>
                HasPreviousCurrentTargetEnvironment(contract) &&
                HasCurrentToolArtifact(contract) &&
                HasPreviousCurrentEnvironmentDescriptor(contract),
            PreviousDockerClientProfileIdentitySchemaVersion =>
                HasPreviousDockerExecutableIdentityTargetEnvironment(contract) &&
                HasCurrentToolArtifact(contract) &&
                HasPreviousDockerClientProfileEnvironmentDescriptor(contract),
            PreviousDockerClientMaterialIdentitySchemaVersion =>
                HasPreviousDockerClientMaterialTargetEnvironment(contract) &&
                HasCurrentToolArtifact(contract) &&
                HasPreviousDockerClientMaterialEnvironmentDescriptor(contract),
            CurrentSchemaVersion =>
                HasCurrentTargetEnvironment(contract) &&
                HasCurrentToolArtifact(contract) &&
                HasCurrentEnvironmentDescriptor(contract),
            _ => false
        };
    }

    public static bool IsCurrent(
        DurableCommandExecutionContract? contract,
        string expectedToolContractId) =>
        contract?.SchemaVersion == CurrentSchemaVersion &&
        IsStructurallyValid(contract, expectedToolContractId) &&
        HasCurrentEnvironmentDescriptor(contract);

    public static bool IsCanonicalContractId(string? value) =>
        value is { Length: > 0 and <= MaximumContractIdCharacters } &&
        string.Equals(value, value.Trim(), StringComparison.Ordinal) &&
        value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '/' or '.' or '_' or '-');

    private static bool HasValidBaseEnvelope(
        DurableCommandExecutionContract? contract,
        string expectedToolContractId)
    {
        if (contract is null ||
            contract.EnvironmentSchemaVersion !=
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion ||
            !CommandCaptureContract.IsLowerSha256(contract.EnvironmentSha256) ||
            !IsCanonicalContractId(expectedToolContractId) ||
            !string.Equals(contract.ToolContractId, expectedToolContractId, StringComparison.Ordinal) ||
            !string.Equals(contract.RoutingContractId, RoutingContractId, StringComparison.Ordinal))
        {
            return false;
        }

        return contract.Backend switch
        {
            HostBackend =>
                IsRecognizedHostEnvironmentDescriptor(contract.EnvironmentDescriptorContractId) &&
                string.Equals(contract.BackendContractId, HostBackendContractId, StringComparison.Ordinal) &&
                string.Equals(contract.LifecycleContractId, HostLifecycleContractId, StringComparison.Ordinal) &&
                string.Equals(contract.CaptureContractId, HostCaptureContractId, StringComparison.Ordinal),
            DockerBackend =>
                IsRecognizedDockerEnvironmentDescriptor(contract.EnvironmentDescriptorContractId) &&
                string.Equals(contract.BackendContractId, DockerBackendContractId, StringComparison.Ordinal) &&
                string.Equals(contract.LifecycleContractId, DockerLifecycleContractId, StringComparison.Ordinal) &&
                string.Equals(contract.CaptureContractId, DockerCaptureContractId, StringComparison.Ordinal),
            _ => false
        };
    }

    private static bool HasSchemaFourEnvironmentDescriptor(DurableCommandExecutionContract contract) =>
        contract.Backend switch
        {
            HostBackend => string.Equals(
                contract.EnvironmentDescriptorContractId,
                HostEnvironmentDescriptorContractId,
                StringComparison.Ordinal),
            DockerBackend => string.Equals(
                contract.EnvironmentDescriptorContractId,
                LegacyDockerEnvironmentDescriptorContractId,
                StringComparison.Ordinal),
            _ => false
        };

    private static bool HasPreviousCurrentEnvironmentDescriptor(DurableCommandExecutionContract contract) =>
        contract.Backend switch
        {
            HostBackend => string.Equals(
                contract.EnvironmentDescriptorContractId,
                HostEnvironmentDescriptorContractId,
                StringComparison.Ordinal),
            DockerBackend => string.Equals(
                contract.EnvironmentDescriptorContractId,
                PreviousDockerEnvironmentDescriptorContractId,
                StringComparison.Ordinal),
            _ => false
        };

    private static bool HasPreviousDockerClientProfileEnvironmentDescriptor(
        DurableCommandExecutionContract contract) =>
        contract.Backend switch
        {
            HostBackend => string.Equals(
                contract.EnvironmentDescriptorContractId,
                HostEnvironmentDescriptorContractId,
                StringComparison.Ordinal),
            DockerBackend => string.Equals(
                contract.EnvironmentDescriptorContractId,
                PreviousDockerClientProfileEnvironmentDescriptorContractId,
                StringComparison.Ordinal),
            _ => false
        };

    private static bool HasPreviousDockerClientMaterialEnvironmentDescriptor(
        DurableCommandExecutionContract contract) =>
        contract.Backend switch
        {
            HostBackend => string.Equals(
                contract.EnvironmentDescriptorContractId,
                HostEnvironmentDescriptorContractId,
                StringComparison.Ordinal),
            DockerBackend => string.Equals(
                contract.EnvironmentDescriptorContractId,
                PreviousDockerClientMaterialEnvironmentDescriptorContractId,
                StringComparison.Ordinal),
            _ => false
        };

    private static bool HasCurrentEnvironmentDescriptor(DurableCommandExecutionContract contract) =>
        contract.Backend switch
        {
            HostBackend => string.Equals(
                contract.EnvironmentDescriptorContractId,
                HostEnvironmentDescriptorContractId,
                StringComparison.Ordinal),
            DockerBackend => string.Equals(
                contract.EnvironmentDescriptorContractId,
                DockerEnvironmentDescriptorContractId,
                StringComparison.Ordinal),
            _ => false
        };

    private static bool IsRecognizedHostEnvironmentDescriptor(string? contractId) =>
        string.Equals(contractId, HostEnvironmentDescriptorContractId, StringComparison.Ordinal) ||
        string.Equals(contractId, PreviousHostEnvironmentDescriptorContractId, StringComparison.Ordinal) ||
        string.Equals(contractId, LegacyHostEnvironmentDescriptorContractId, StringComparison.Ordinal);

    private static bool IsRecognizedDockerEnvironmentDescriptor(string? contractId) =>
        string.Equals(contractId, DockerEnvironmentDescriptorContractId, StringComparison.Ordinal) ||
        string.Equals(contractId, PreviousDockerClientMaterialEnvironmentDescriptorContractId, StringComparison.Ordinal) ||
        string.Equals(contractId, PreviousDockerClientProfileEnvironmentDescriptorContractId, StringComparison.Ordinal) ||
        string.Equals(contractId, PreviousDockerEnvironmentDescriptorContractId, StringComparison.Ordinal) ||
        string.Equals(contractId, LegacyDockerEnvironmentDescriptorContractId, StringComparison.Ordinal);

    private static bool HasNoTargetEnvironment(DurableCommandExecutionContract contract) =>
        contract.TargetEnvironmentSchemaVersion is null &&
        contract.TargetEnvironmentDescriptorContractId is null &&
        contract.TargetEnvironmentSha256 is null;

    private static bool HasLegacyTargetEnvironment(DurableCommandExecutionContract contract) =>
        contract.TargetEnvironmentSchemaVersion ==
            CommandTargetEnvironmentContractProtocol.LegacySchemaVersion &&
        string.Equals(
            contract.TargetEnvironmentDescriptorContractId,
            CommandTargetEnvironmentContractProtocol.LegacyDescriptorContractId,
            StringComparison.Ordinal) &&
        CommandCaptureContract.IsLowerSha256(contract.TargetEnvironmentSha256);

    private static bool HasPreviousTargetEnvironment(DurableCommandExecutionContract contract) =>
        contract.TargetEnvironmentSchemaVersion ==
            CommandTargetEnvironmentContractProtocol.PreviousSchemaVersion &&
        string.Equals(
            contract.TargetEnvironmentDescriptorContractId,
            CommandTargetEnvironmentContractProtocol.PreviousDescriptorContractId,
            StringComparison.Ordinal) &&
        CommandCaptureContract.IsLowerSha256(contract.TargetEnvironmentSha256);

    private static bool HasPreviousCurrentTargetEnvironment(DurableCommandExecutionContract contract) =>
        contract.TargetEnvironmentSchemaVersion ==
            CommandTargetEnvironmentContractProtocol.PreviousCurrentSchemaVersion &&
        string.Equals(
            contract.TargetEnvironmentDescriptorContractId,
            CommandTargetEnvironmentContractProtocol.PreviousCurrentDescriptorContractId,
            StringComparison.Ordinal) &&
        CommandCaptureContract.IsLowerSha256(contract.TargetEnvironmentSha256);

    private static bool HasPreviousDockerExecutableIdentityTargetEnvironment(
        DurableCommandExecutionContract contract) =>
        contract.TargetEnvironmentSchemaVersion ==
            CommandTargetEnvironmentContractProtocol.PreviousDockerExecutableIdentitySchemaVersion &&
        string.Equals(
            contract.TargetEnvironmentDescriptorContractId,
            CommandTargetEnvironmentContractProtocol.PreviousDockerExecutableIdentityDescriptorContractId,
            StringComparison.Ordinal) &&
        CommandCaptureContract.IsLowerSha256(contract.TargetEnvironmentSha256);

    private static bool HasPreviousDockerClientMaterialTargetEnvironment(
        DurableCommandExecutionContract contract) =>
        contract.TargetEnvironmentSchemaVersion ==
            CommandTargetEnvironmentContractProtocol.PreviousDockerClientMaterialIdentitySchemaVersion &&
        string.Equals(
            contract.TargetEnvironmentDescriptorContractId,
            CommandTargetEnvironmentContractProtocol.PreviousDockerClientMaterialIdentityDescriptorContractId,
            StringComparison.Ordinal) &&
        CommandCaptureContract.IsLowerSha256(contract.TargetEnvironmentSha256);

    private static bool HasCurrentTargetEnvironment(DurableCommandExecutionContract contract) =>
        contract.TargetEnvironmentSchemaVersion ==
            CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion &&
        string.Equals(
            contract.TargetEnvironmentDescriptorContractId,
            CommandTargetEnvironmentContractProtocol.DescriptorContractId,
            StringComparison.Ordinal) &&
        CommandCaptureContract.IsLowerSha256(contract.TargetEnvironmentSha256);

    private static bool HasNoToolArtifact(DurableCommandExecutionContract contract) =>
        contract.ToolArtifactSchemaVersion is null &&
        contract.ToolArtifactSha256 is null;

    private static bool HasCurrentToolArtifact(DurableCommandExecutionContract contract) =>
        AgentWriterArtifactIdentityProtocol.IsValid(
            contract.ToolArtifactSchemaVersion is short schemaVersion &&
            contract.ToolArtifactSha256 is string sha256
                ? new AgentWriterArtifactIdentity(schemaVersion, sha256)
                : null);

    private static void ValidateToolContractId(string toolContractId)
    {
        if (!IsCanonicalContractId(toolContractId))
            throw new ArgumentException(
                "Tool contract ID must be a canonical versioned identifier.",
                nameof(toolContractId));
    }
}
