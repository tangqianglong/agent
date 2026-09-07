using CodingAgent.Application.ActionJournal;

namespace CodingAgent.UnitTests;

public sealed class DurableCommandApprovalContractsTests
{
    [Fact]
    public void Binding_PreservesExactCanonicalProofMaterial()
    {
        var binding = CreateBinding();

        Assert.Equal(DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion, binding.RequestSchemaVersion);
        Assert.Equal((short)2, binding.CommandFingerprintSchemaVersion);
        Assert.Equal(Hash('a'), binding.CommandFingerprintSha256);
        Assert.Equal((short)3, binding.WorkspaceFingerprintSchemaVersion);
        Assert.Equal(Hash('b'), binding.WorkspaceFingerprintSha256);
        Assert.Equal((short)4, binding.HardPolicySchemaVersion);
        Assert.Equal(Hash('c'), binding.HardPolicySha256);
        Assert.Equal((short)5, binding.AuthorizationPolicySchemaVersion);
        Assert.Equal(Hash('d'), binding.AuthorizationPolicySha256);
        Assert.Equal((short)6, binding.ExecutionEnvironmentSchemaVersion);
        Assert.Equal(Hash('e'), binding.ExecutionEnvironmentSha256);
        Assert.Equal((short)7, binding.TargetEnvironmentSchemaVersion);
        Assert.Equal(Hash('f'), binding.TargetEnvironmentSha256);
        Assert.Equal((short)8, binding.ToolArtifactSchemaVersion);
        Assert.Equal(Hash('0'), binding.ToolArtifactSha256);
        Assert.Equal(Hash('1'), binding.OperationInputHash);
    }

    [Fact]
    public void Binding_RejectsNonCurrentRequestSchema()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateBinding(requestSchemaVersion: 2));
    }

    [Theory]
    [InlineData("command")]
    [InlineData("workspace")]
    [InlineData("hard-policy")]
    [InlineData("authorization-policy")]
    [InlineData("execution-environment")]
    [InlineData("target-environment")]
    [InlineData("tool-artifact")]
    public void Binding_RejectsNonPositiveComponentSchemaVersions(string component)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => component switch
        {
            "command" => CreateBinding(commandFingerprintSchemaVersion: 0),
            "workspace" => CreateBinding(workspaceFingerprintSchemaVersion: 0),
            "hard-policy" => CreateBinding(hardPolicySchemaVersion: 0),
            "authorization-policy" => CreateBinding(authorizationPolicySchemaVersion: 0),
            "execution-environment" => CreateBinding(executionEnvironmentSchemaVersion: 0),
            "target-environment" => CreateBinding(targetEnvironmentSchemaVersion: 0),
            "tool-artifact" => CreateBinding(toolArtifactSchemaVersion: 0),
            _ => throw new InvalidOperationException("Unknown test component.")
        });
    }

    [Theory]
    [InlineData("uppercase")]
    [InlineData("short")]
    [InlineData("non-hex")]
    public void Binding_RejectsNonCanonicalSha256(string defect)
    {
        var value = defect switch
        {
            "uppercase" => Hash('a').ToUpperInvariant(),
            "short" => new string('a', 63),
            "non-hex" => new string('g', 64),
            _ => throw new InvalidOperationException("Unknown test defect.")
        };

        Assert.Throws<ArgumentException>(() => CreateBinding(commandFingerprintSha256: value));
        Assert.Throws<ArgumentException>(() => CreateBinding(operationInputHash: value));
    }

    [Fact]
    public void Proof_RequiresNonEmptyIdentityAndBinding()
    {
        Assert.Throws<ArgumentException>(() => new DurableCommandApprovalProof(Guid.Empty, CreateBinding()));
        Assert.Throws<ArgumentNullException>(() => new DurableCommandApprovalProof(Guid.NewGuid(), null!));
    }

    [Fact]
    public void Requirement_DefaultIsExplicitNoApprovalRequired()
    {
        DurableCommandApprovalRequirement requirement = default;

        Assert.False(requirement.IsRequired);
        Assert.Null(requirement.Proof);
        Assert.Equal(DurableCommandApprovalRequirement.NoApprovalRequired, requirement);
    }

    [Fact]
    public void Requirement_RequiredRetainsExactProof()
    {
        var proof = new DurableCommandApprovalProof(Guid.NewGuid(), CreateBinding());

        var requirement = DurableCommandApprovalRequirement.Required(proof);

        Assert.True(requirement.IsRequired);
        Assert.Same(proof, requirement.Proof);
        Assert.Throws<ArgumentNullException>(() => DurableCommandApprovalRequirement.Required(null!));
    }

    private static DurableCommandApprovalBinding CreateBinding(
        short requestSchemaVersion = DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion,
        short commandFingerprintSchemaVersion = 2,
        string? commandFingerprintSha256 = null,
        short workspaceFingerprintSchemaVersion = 3,
        short hardPolicySchemaVersion = 4,
        short authorizationPolicySchemaVersion = 5,
        short executionEnvironmentSchemaVersion = 6,
        short targetEnvironmentSchemaVersion = 7,
        short toolArtifactSchemaVersion = 8,
        string? operationInputHash = null) =>
        new(
            requestSchemaVersion,
            commandFingerprintSchemaVersion,
            commandFingerprintSha256 ?? Hash('a'),
            workspaceFingerprintSchemaVersion,
            Hash('b'),
            hardPolicySchemaVersion,
            Hash('c'),
            authorizationPolicySchemaVersion,
            Hash('d'),
            executionEnvironmentSchemaVersion,
            Hash('e'),
            targetEnvironmentSchemaVersion,
            Hash('f'),
            toolArtifactSchemaVersion,
            Hash('0'),
            operationInputHash ?? Hash('1'));

    private static string Hash(char character) => new(character, 64);
}
