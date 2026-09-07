using CodingAgent.Application.ActionJournal;

namespace CodingAgent.UnitTests;

public sealed class DurableCommandExecutionContractTests
{
    private const string ToolContractId = "git-tool-command/v1";

    [Fact]
    public void LegacyHostV3TerminalContractRemainsStructurallyValidButIsNotCurrent()
    {
        var contract = CurrentHostContract() with
        {
            SchemaVersion = DurableCommandExecutionContractProtocol.LegacySchemaVersion,
            EnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.LegacyHostEnvironmentDescriptorContractId,
            TargetEnvironmentSchemaVersion = null,
            TargetEnvironmentDescriptorContractId = null,
            TargetEnvironmentSha256 = null,
            ToolArtifactSchemaVersion = null,
            ToolArtifactSha256 = null
        };

        Assert.True(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.False(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    [Fact]
    public void PreviousHostV4TerminalContractRemainsStructurallyValidButIsNotCurrent()
    {
        var contract = CurrentHostContract() with
        {
            SchemaVersion = DurableCommandExecutionContractProtocol.TargetEnvironmentSchemaVersion,
            EnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.PreviousHostEnvironmentDescriptorContractId,
            TargetEnvironmentSchemaVersion =
                CommandTargetEnvironmentContractProtocol.LegacySchemaVersion,
            TargetEnvironmentDescriptorContractId =
                CommandTargetEnvironmentContractProtocol.LegacyDescriptorContractId,
            ToolArtifactSchemaVersion = null,
            ToolArtifactSha256 = null
        };

        Assert.True(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.False(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    [Fact]
    public void SchemaThreeWithTargetV1RemainsStructurallyValidButIsNotCurrent()
    {
        var contract = CurrentHostContract() with
        {
            SchemaVersion = DurableCommandExecutionContractProtocol.PreviousSchemaVersion,
            TargetEnvironmentSchemaVersion =
                CommandTargetEnvironmentContractProtocol.LegacySchemaVersion,
            TargetEnvironmentDescriptorContractId =
                CommandTargetEnvironmentContractProtocol.LegacyDescriptorContractId
        };

        Assert.True(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.False(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    [Fact]
    public void SchemaFourWithTargetV2AndDockerV7RemainsHistoricalOnly()
    {
        var contract = CurrentDockerContract() with
        {
            SchemaVersion = DurableCommandExecutionContractProtocol.PreviousCurrentSchemaVersion,
            EnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.LegacyDockerEnvironmentDescriptorContractId,
            TargetEnvironmentSchemaVersion =
                CommandTargetEnvironmentContractProtocol.PreviousSchemaVersion,
            TargetEnvironmentDescriptorContractId =
                CommandTargetEnvironmentContractProtocol.PreviousDescriptorContractId
        };

        Assert.True(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.False(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    [Fact]
    public void SchemaFiveWithTargetV3AndDockerV8RemainsHistoricalOnly()
    {
        var contract = CurrentDockerContract() with
        {
            SchemaVersion =
                DurableCommandExecutionContractProtocol.PreviousDockerExecutableIdentitySchemaVersion,
            EnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.PreviousDockerEnvironmentDescriptorContractId,
            TargetEnvironmentSchemaVersion =
                CommandTargetEnvironmentContractProtocol.PreviousCurrentSchemaVersion,
            TargetEnvironmentDescriptorContractId =
                CommandTargetEnvironmentContractProtocol.PreviousCurrentDescriptorContractId
        };

        Assert.True(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.False(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    [Fact]
    public void SchemaSixRejectsDockerV8Masquerade()
    {
        var contract = CurrentDockerContract() with
        {
            EnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.PreviousDockerEnvironmentDescriptorContractId
        };

        Assert.False(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.False(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    [Fact]
    public void SchemaFiveRejectsDockerV9Masquerade()
    {
        var contract = CurrentDockerContract() with
        {
            SchemaVersion =
                DurableCommandExecutionContractProtocol.PreviousDockerExecutableIdentitySchemaVersion,
            TargetEnvironmentSchemaVersion =
                CommandTargetEnvironmentContractProtocol.PreviousCurrentSchemaVersion,
            TargetEnvironmentDescriptorContractId =
                CommandTargetEnvironmentContractProtocol.PreviousCurrentDescriptorContractId
        };

        Assert.False(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.False(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    [Fact]
    public void SchemaSixRejectsPreviousTargetV2()
    {
        var contract = CurrentHostContract() with
        {
            TargetEnvironmentSchemaVersion =
                CommandTargetEnvironmentContractProtocol.PreviousSchemaVersion,
            TargetEnvironmentDescriptorContractId =
                CommandTargetEnvironmentContractProtocol.PreviousDescriptorContractId
        };

        Assert.False(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.False(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    [Fact]
    public void SchemaFourRejectsCurrentTargetV4Masquerade()
    {
        var contract = CurrentHostContract() with
        {
            SchemaVersion = DurableCommandExecutionContractProtocol.PreviousCurrentSchemaVersion
        };

        Assert.False(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.False(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    [Fact]
    public void HostV5ContractIsStructurallyValidAndCurrent()
    {
        var contract = CurrentHostContract();

        Assert.True(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.True(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    [Fact]
    public void DockerV9ContractIsStructurallyValidAndCurrent()
    {
        var contract = CurrentDockerContract();

        Assert.True(DurableCommandExecutionContractProtocol.IsStructurallyValid(contract, ToolContractId));
        Assert.True(DurableCommandExecutionContractProtocol.IsCurrent(contract, ToolContractId));
    }

    private static DurableCommandExecutionContract CurrentHostContract() => new(
        DurableCommandExecutionContractProtocol.CurrentSchemaVersion,
        CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
        new string('a', 64),
        DurableCommandExecutionContractProtocol.HostBackend,
        DurableCommandExecutionContractProtocol.HostEnvironmentDescriptorContractId,
        DurableCommandExecutionContractProtocol.HostBackendContractId,
        DurableCommandExecutionContractProtocol.HostLifecycleContractId,
        DurableCommandExecutionContractProtocol.HostCaptureContractId,
        DurableCommandExecutionContractProtocol.RoutingContractId,
        ToolContractId,
        CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
        CommandTargetEnvironmentContractProtocol.DescriptorContractId,
        new string('b', 64),
        AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        new string('c', 64));

    private static DurableCommandExecutionContract CurrentDockerContract() =>
        CurrentHostContract() with
        {
            Backend = DurableCommandExecutionContractProtocol.DockerBackend,
            EnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
            BackendContractId = DurableCommandExecutionContractProtocol.DockerBackendContractId,
            LifecycleContractId = DurableCommandExecutionContractProtocol.DockerLifecycleContractId,
            CaptureContractId = DurableCommandExecutionContractProtocol.DockerCaptureContractId
        };
}
