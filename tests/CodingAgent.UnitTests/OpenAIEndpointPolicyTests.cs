using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class OpenAIEndpointPolicyTests
{
    [Fact]
    public void Resolve_DefaultEndpoint_UsesVersionedCanonicalIdentity()
    {
        var descriptor = OpenAIEndpointPolicy.Resolve(null);

        Assert.Equal("https://api.openai.com/v1", descriptor.ClientEndpoint.ToString());
        Assert.Equal("https://api.openai.com/v1/models", descriptor.ModelsEndpoint.ToString());
        Assert.Equal(
            "openai-endpoint/v2\nhttps://api.openai.com/v1",
            descriptor.FingerprintMaterial);
    }

    [Fact]
    public void Resolve_NormalizesAuthorityDefaultPortAndTrailingSlash_ButPreservesPathCase()
    {
        var first = OpenAIEndpointPolicy.Resolve("HTTPS://PROVIDER.Example:443/v1/TenantA/");
        var equivalent = OpenAIEndpointPolicy.Resolve("https://provider.example/v1/TenantA");
        var caseDistinct = OpenAIEndpointPolicy.Resolve("https://provider.example/v1/tenanta");

        Assert.Equal("https://provider.example/v1/TenantA", first.ClientEndpoint.ToString());
        Assert.Equal("https://provider.example/v1/TenantA/models", first.ModelsEndpoint.ToString());
        Assert.Equal(first.FingerprintMaterial, equivalent.FingerprintMaterial);
        Assert.NotEqual(first.FingerprintMaterial, caseDistinct.FingerprintMaterial);
    }


    [Fact]
    public void Resolve_BlankAndExplicitDefaultEndpointsShareDurableIdentity()
    {
        var missing = OpenAIEndpointPolicy.Resolve(null);
        var empty = OpenAIEndpointPolicy.Resolve(string.Empty);
        var whitespace = OpenAIEndpointPolicy.Resolve("   ");
        var explicitDefault = OpenAIEndpointPolicy.Resolve("HTTPS://API.OPENAI.COM:443/v1/");

        Assert.Equal(missing.FingerprintMaterial, empty.FingerprintMaterial);
        Assert.Equal(missing.FingerprintMaterial, whitespace.FingerprintMaterial);
        Assert.Equal(missing.FingerprintMaterial, explicitDefault.FingerprintMaterial);
        Assert.Equal(missing.EndpointFingerprint, explicitDefault.EndpointFingerprint);
        Assert.False(missing.UseCompatibilityHandler);
        Assert.True(explicitDefault.UseCompatibilityHandler);
    }

    [Fact]
    public void Resolve_NormalizesIdnAndIpv6AuthorityForms()
    {
        var unicodeIdn = OpenAIEndpointPolicy.Resolve("https://bücher.example/v1");
        var punycodeIdn = OpenAIEndpointPolicy.Resolve("https://xn--bcher-kva.example:443/v1/");
        var expandedIpv6 = OpenAIEndpointPolicy.Resolve("https://[2001:0db8:0:0:0:0:0:1]:443/v1");
        var compressedIpv6 = OpenAIEndpointPolicy.Resolve("https://[2001:db8::1]/v1/");

        Assert.Equal("https://xn--bcher-kva.example/v1", unicodeIdn.CanonicalEndpoint);
        Assert.Equal(unicodeIdn.FingerprintMaterial, punycodeIdn.FingerprintMaterial);
        Assert.Equal("https://[2001:db8::1]/v1", expandedIpv6.CanonicalEndpoint);
        Assert.Equal(expandedIpv6.FingerprintMaterial, compressedIpv6.FingerprintMaterial);
    }

    [Fact]
    public void Resolve_PreservesNonDefaultPortInIdentity()
    {
        var defaultPort = OpenAIEndpointPolicy.Resolve("https://provider.example:443/v1");
        var nonDefaultPort = OpenAIEndpointPolicy.Resolve("https://provider.example:8443/v1");

        Assert.Equal("https://provider.example:8443/v1", nonDefaultPort.CanonicalEndpoint);
        Assert.NotEqual(defaultPort.EndpointFingerprint, nonDefaultPort.EndpointFingerprint);
    }

    [Fact]
    public void Resolve_NormalizesPercentEscapeHexCaseWithoutDecodingReservedCharacters()
    {
        var upperEscape = OpenAIEndpointPolicy.Resolve("https://provider.example/v1/a%2Fb");
        var lowerEscape = OpenAIEndpointPolicy.Resolve("https://provider.example/v1/a%2fb");
        var literalSlash = OpenAIEndpointPolicy.Resolve("https://provider.example/v1/a/b");

        Assert.Equal("https://provider.example/v1/a%2Fb", upperEscape.CanonicalEndpoint);
        Assert.Equal(upperEscape.EndpointFingerprint, lowerEscape.EndpointFingerprint);
        Assert.NotEqual(upperEscape.EndpointFingerprint, literalSlash.EndpointFingerprint);
        Assert.Equal("https://provider.example/v1/a%2Fb/models", upperEscape.ModelsEndpoint.ToString());
    }

    [Theory]
    [InlineData("https://user:secret@provider.example/v1")]
    [InlineData("https://@provider.example/v1")]
    [InlineData("https://provider.example/v1?api_key=secret")]
    [InlineData("https://provider.example/v1#fragment")]
    [InlineData("http://provider.example/v1")]
    [InlineData("ftp://provider.example/v1")]
    [InlineData("/v1")]
    public void Resolve_RejectsAmbiguousOrSecretBearingEndpoints(string endpoint)
    {
        var error = Assert.Throws<InvalidOperationException>(() => OpenAIEndpointPolicy.Resolve(endpoint));

        Assert.Contains("OpenAI:Endpoint", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://localhost:11434/v1")]
    [InlineData("http://127.0.0.1:11434/v1/")]
    [InlineData("http://[::1]:11434/v1")]
    public void Resolve_AllowsLoopbackHttpForLocalCompatibility(string endpoint)
    {
        var descriptor = OpenAIEndpointPolicy.Resolve(endpoint);

        Assert.Equal(Uri.UriSchemeHttp, descriptor.ClientEndpoint.Scheme);
        Assert.True(descriptor.ClientEndpoint.IsLoopback);
    }
}
