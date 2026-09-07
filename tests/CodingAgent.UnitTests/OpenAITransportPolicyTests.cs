using System.Net;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class OpenAITransportPolicyTests
{
    [Fact]
    public void Resolve_WithoutProxyExplicitlyDisablesEnvironmentProxyDiscovery()
    {
        var descriptor = OpenAITransportPolicy.Resolve(null, requireEgressProxy: false);
        using var requestBodyLimit = Assert.IsType<OpenAIRequestBodyLimitHandler>(descriptor.CreatePrimaryHandler());
        var responseBodyLimit = Assert.IsType<OpenAIResponseBodyLimitHandler>(requestBodyLimit.InnerHandler);
        var handler = Assert.IsType<SocketsHttpHandler>(responseBodyLimit.InnerHandler);

        Assert.False(descriptor.UsesEgressProxy);
        Assert.Null(descriptor.CanonicalProxyEndpoint);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
        Assert.Null(handler.ConnectCallback);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("http://proxy.example:3128", true)]
    public void Descriptor_CreatesStatelessNonRedirectingHandler(
        string? configuredProxy,
        bool requireProxy)
    {
        var descriptor = OpenAITransportPolicy.Resolve(configuredProxy, requireProxy);
        using var requestBodyLimit = Assert.IsType<OpenAIRequestBodyLimitHandler>(descriptor.CreatePrimaryHandler());
        var responseBodyLimit = Assert.IsType<OpenAIResponseBodyLimitHandler>(requestBodyLimit.InnerHandler);
        var handler = Assert.IsType<SocketsHttpHandler>(responseBodyLimit.InnerHandler);

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.Credentials);
        Assert.False(handler.PreAuthenticate);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.Equal(TimeSpan.FromSeconds(15), handler.ConnectTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), handler.PooledConnectionLifetime);
        Assert.Equal(TimeSpan.FromMinutes(1), handler.PooledConnectionIdleTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), handler.ResponseDrainTimeout);
        Assert.Equal(64 * 1024, handler.MaxResponseDrainSize);
        Assert.Equal(64, handler.MaxResponseHeadersLength);
        Assert.Equal(16 * 1024 * 1024, descriptor.MaximumRequestBodyBytes);
        Assert.Equal(descriptor.MaximumRequestBodyBytes, requestBodyLimit.MaximumRequestBodyBytes);
        Assert.Equal(64L * 1024 * 1024, descriptor.MaximumBufferedRequestBytes);
        Assert.Equal(descriptor.MaximumBufferedRequestBytes, requestBodyLimit.MaximumBufferedRequestBytes);
        Assert.Equal(64, descriptor.MaximumRequestBufferWaiters);
        Assert.Equal(TimeSpan.FromSeconds(5), descriptor.RequestBufferAdmissionTimeout);
        Assert.Equal(16 * 1024 * 1024, descriptor.MaximumResponseBodyBytes);
        Assert.Equal(descriptor.MaximumResponseBodyBytes, responseBodyLimit.MaximumResponseBodyBytes);
        Assert.Equal(64L * 1024 * 1024, descriptor.MaximumBufferedResponseBytes);
        Assert.Equal(descriptor.MaximumBufferedResponseBytes, responseBodyLimit.MaximumBufferedResponseBytes);
        Assert.Equal(64, descriptor.MaximumResponseBufferWaiters);
        Assert.Equal(TimeSpan.FromSeconds(5), descriptor.ResponseBufferAdmissionTimeout);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
        Assert.Equal(configuredProxy is not null, handler.ConnectCallback is not null);
        Assert.StartsWith("openai-transport/v8\n", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("allow-auto-redirect=false", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("use-cookies=false", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("use-default-credentials=false", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("ambient-proxy=false", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("proxy-connect-automatic-retry=false", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("proxy-connect-response-header-limit-bytes=32768", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("proxy-connect-response-status=final-2xx", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("proxy-connect-response-headers=strict-ascii-token-no-obs-fold", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("proxy-connect-response-body=forbidden", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("proxy-tls-trust=system", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("proxy-tls-hostname-validation=enabled", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("connect-timeout-milliseconds=15000", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("pooled-connection-lifetime-milliseconds=120000", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("pooled-connection-idle-timeout-milliseconds=60000", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("response-drain-timeout-milliseconds=5000", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("maximum-response-drain-bytes=65536", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("maximum-response-header-kibibytes=64", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("maximum-request-body-bytes=16777216", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("maximum-buffered-request-bytes=67108864", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("maximum-request-buffer-waiters=64", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("request-buffer-admission-timeout-milliseconds=5000", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("request-buffer-admission=process-shared-weighted-fifo", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("request-buffer-growth=fail-fast-transient-allocation-accounted", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("request-buffer-lease=retained-until-content-disposal", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("request-body-limit=pre-dispatch-bounded-buffer", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("request-body-content-length=exact", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("request-transfer-encoding=none", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("maximum-response-body-bytes=16777216", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("maximum-buffered-response-bytes=67108864", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("maximum-response-buffer-waiters=64", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("response-buffer-admission-timeout-milliseconds=5000", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("response-buffer-admission=process-shared-full-limit-fifo", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("response-buffer-lease=retained-until-content-disposal", descriptor.FingerprintMaterial, StringComparison.Ordinal);
        Assert.Contains("response-body-limit=content-length-and-bounded-copy", descriptor.FingerprintMaterial, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_RequiresProxyWhenConfiguredFailClosed()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            OpenAITransportPolicy.Resolve("  ", requireEgressProxy: true));

        Assert.Contains("OpenAI:EgressProxyEndpoint", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("HTTP_PROXY", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("HTTP://Proxy.Example:80/", "http://proxy.example")]
    [InlineData("https://Proxy.Example:8443", "https://proxy.example:8443")]
    [InlineData("http://[2001:0db8:0:0:0:0:0:1]:3128", "http://[2001:db8::1]:3128")]
    [InlineData("http://bücher.example:3128", "http://xn--bcher-kva.example:3128")]
    public void Resolve_CanonicalizesExactProxyAuthority(string configured, string expected)
    {
        var descriptor = OpenAITransportPolicy.Resolve(configured, requireEgressProxy: true);
        using var requestBodyLimit = Assert.IsType<OpenAIRequestBodyLimitHandler>(descriptor.CreatePrimaryHandler());
        var responseBodyLimit = Assert.IsType<OpenAIResponseBodyLimitHandler>(requestBodyLimit.InnerHandler);
        var handler = Assert.IsType<SocketsHttpHandler>(responseBodyLimit.InnerHandler);

        Assert.True(descriptor.UsesEgressProxy);
        Assert.Equal(expected, descriptor.CanonicalProxyEndpoint);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Theory]
    [InlineData("ftp://proxy.example:21")]
    [InlineData("http://user:secret@proxy.example:3128")]
    [InlineData("http://proxy.example:3128/connect")]
    [InlineData("http://proxy.example:3128?tenant=a")]
    [InlineData("http://proxy.example:3128#fragment")]
    [InlineData("proxy.example:3128")]
    public void Resolve_RejectsAmbiguousOrCredentialBearingProxy(string configured)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            OpenAITransportPolicy.Resolve(configured, requireEgressProxy: true));

        Assert.Contains("OpenAI:EgressProxyEndpoint", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Descriptor_FreezesProxyBeforeOptionsMutation()
    {
        var options = new OpenAIOptions
        {
            EgressProxyEndpoint = "http://proxy-a.example:3128",
            RequireEgressProxy = true
        };
        var descriptor = OpenAITransportPolicy.Resolve(
            options.EgressProxyEndpoint,
            options.RequireEgressProxy);

        options.EgressProxyEndpoint = "http://proxy-b.example:8080";
        options.RequireEgressProxy = false;
        using var requestBodyLimit = Assert.IsType<OpenAIRequestBodyLimitHandler>(descriptor.CreatePrimaryHandler());
        var responseBodyLimit = Assert.IsType<OpenAIResponseBodyLimitHandler>(requestBodyLimit.InnerHandler);
        var handler = Assert.IsType<SocketsHttpHandler>(responseBodyLimit.InnerHandler);

        Assert.Equal("http://proxy-a.example:3128", descriptor.CanonicalProxyEndpoint);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public void FingerprintSeparatesDirectAndDistinctProxyTransports()
    {
        var direct = OpenAITransportPolicy.Resolve(null, requireEgressProxy: false);
        var first = OpenAITransportPolicy.Resolve("http://proxy-a.example:3128", requireEgressProxy: true);
        var second = OpenAITransportPolicy.Resolve("http://proxy-b.example:3128", requireEgressProxy: true);

        Assert.NotEqual(direct.TransportFingerprint, first.TransportFingerprint);
        Assert.NotEqual(first.TransportFingerprint, second.TransportFingerprint);
        Assert.Matches("^[0-9a-f]{64}$", first.TransportFingerprint);
    }
}
