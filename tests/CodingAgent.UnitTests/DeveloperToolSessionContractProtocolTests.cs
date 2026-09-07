using CodingAgent.Application.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DeveloperToolSessionContractProtocolTests
{
    [Fact]
    public void CurrentContract_IsPinnedToCanonicalCatalog()
    {
        var contract = DeveloperToolSessionContractProtocol.Current;

        DeveloperToolSessionContractProtocol.Validate(contract);
        Assert.Equal((short)1, contract.SchemaVersion);
        Assert.Equal("codingagent-tool-session/v1", contract.ProtocolId);
        Assert.Equal("codingagent-developer-tools/in-process/v1", contract.ProviderId);
        Assert.Equal(
            "778f49bc3023eb0c309dcf23ef80301118da3568026589366f1a9d847c996256",
            contract.ToolCatalogSha256);
    }

    [Fact]
    public void CreateIdentitySha256_IsStableAndContainsNoRawIdentity()
    {
        var digest = DeveloperToolSessionContractProtocol.CreateIdentitySha256(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            DeveloperToolSessionContractProtocol.Current);

        Assert.Equal(
            "9498d4b0e6ed2852837a8dbb1eb4ea9525a0fbdf93aa88fb8ee6fa773269b57c",
            digest);
        Assert.Equal(64, digest.Length);
        Assert.Equal(digest.ToLowerInvariant(), digest);
    }

    [Fact]
    public void EnsureExactMatch_RejectsLegacyUnknownContract()
    {
        var error = Assert.Throws<DeveloperToolSessionContractCompatibilityException>(() =>
            DeveloperToolSessionContractProtocol.EnsureExactMatch(
                null,
                DeveloperToolSessionContractProtocol.Current));

        Assert.Contains("no durable tool-session contract", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureExactMatch_RejectsPreviousUnboundedEnumerationCatalog()
    {
        var previous = DeveloperToolSessionContractProtocol.Current with
        {
            ToolCatalogSha256 = "416339b3dd14ed770df44c0ba9bb1373412fd911c32c17c66d73b09307e74840"
        };

        Assert.Throws<DeveloperToolSessionContractCompatibilityException>(() =>
            DeveloperToolSessionContractProtocol.EnsureExactMatch(
                previous,
                DeveloperToolSessionContractProtocol.Current));
    }

    [Fact]
    public void EnsureExactMatch_RejectsCatalogDrift()
    {
        var drifted = DeveloperToolSessionContractProtocol.Current with
        {
            ToolCatalogSha256 = new string('0', 64)
        };

        Assert.Throws<DeveloperToolSessionContractCompatibilityException>(() =>
            DeveloperToolSessionContractProtocol.EnsureExactMatch(
                drifted,
                DeveloperToolSessionContractProtocol.Current));
    }

    [Theory]
    [InlineData(0, "codingagent-tool-session/v1", "codingagent-developer-tools/in-process/v1", "778f49bc3023eb0c309dcf23ef80301118da3568026589366f1a9d847c996256")]
    [InlineData(1, "codingagent-tool-session/v2", "codingagent-developer-tools/in-process/v1", "778f49bc3023eb0c309dcf23ef80301118da3568026589366f1a9d847c996256")]
    [InlineData(1, "codingagent-tool-session/v1", "mcp/unpinned", "778f49bc3023eb0c309dcf23ef80301118da3568026589366f1a9d847c996256")]
    [InlineData(1, "codingagent-tool-session/v1", "codingagent-developer-tools/in-process/v1", "9D626A78F72F3315BA340F488A182DAC6D5D273C67F53B0E4278E93923C85FF7")]
    public void Validate_RejectsUnsupportedOrMalformedContract(
        short schemaVersion,
        string protocolId,
        string providerId,
        string catalogSha256)
    {
        var contract = new DurableToolSessionContract
        {
            SchemaVersion = schemaVersion,
            ProtocolId = protocolId,
            ProviderId = providerId,
            ToolCatalogSha256 = catalogSha256
        };

        Assert.Throws<DeveloperToolSessionContractIntegrityException>(() =>
            DeveloperToolSessionContractProtocol.Validate(contract));
    }
}
