using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class HttpControlPlaneHardeningTests
{
    private const string ApiKey = "http-hardening-test-api-key-at-least-32-characters";

    [Theory]
    [InlineData("/api")]
    [InlineData("/api/not-found")]
    [InlineData("/api/not-found.css")]
    public async Task UnknownApiRoute_ReturnsCanonicalProblemInsteadOfSpa(string path)
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path, CancellationToken.None);
        var correlationId = Assert.Single(response.Headers.GetValues("X-Correlation-ID"));
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("API endpoint not found", problem?.Title);
        Assert.Equal(StatusCodes.Status404NotFound, problem?.Status);
        var extension = Assert.IsType<JsonElement>(problem?.Extensions["correlationId"]);
        Assert.Equal(correlationId, extension.GetString());
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
        AssertSecurityHeaders(response);
    }

    [Theory]
    [InlineData("/health/not-found")]
    [InlineData("/health/not-found.css")]
    public async Task UnknownHealthRoute_ReturnsCanonicalProblemInsteadOfSpa(string path)
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path, CancellationToken.None);
        var correlationId = Assert.Single(response.Headers.GetValues("X-Correlation-ID"));
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Health endpoint not found", problem?.Title);
        Assert.Equal(StatusCodes.Status404NotFound, problem?.Status);
        var extension = Assert.IsType<JsonElement>(problem?.Extensions["correlationId"]);
        Assert.Equal(correlationId, extension.GetString());
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
        AssertSecurityHeaders(response);
    }

    [Fact]
    public async Task SpaFallback_RemainsAvailableOutsideReservedControlPlaneNamespaces()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/workspace/not-a-server-route", CancellationToken.None);
        var body = await response.Content.ReadAsStringAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("CodingAgent Control Center", body, StringComparison.Ordinal);
        AssertSecurityHeaders(response);
    }

    [Fact]
    public async Task ApiAndHealthResponses_AreNeverCacheable()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        using var api = await client.GetAsync("/api/models", CancellationToken.None);
        using var health = await client.GetAsync("/health/live", CancellationToken.None);

        Assert.True(api.Headers.CacheControl?.NoStore);
        Assert.True(api.Headers.CacheControl?.NoCache);
        Assert.Contains(
            "no-transform",
            string.Join(",", api.Headers.GetValues("Cache-Control")),
            StringComparison.OrdinalIgnoreCase);
        Assert.True(health.Headers.CacheControl?.NoStore);
        Assert.True(health.Headers.CacheControl?.NoCache);
        Assert.Contains(
            "no-transform",
            string.Join(",", health.Headers.GetValues("Cache-Control")),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(health.Headers.Pragma, value =>
            string.Equals(value.Name, "no-cache", StringComparison.OrdinalIgnoreCase));
        AssertSecurityHeaders(api);
        AssertSecurityHeaders(health);
    }

    [Fact]
    public async Task UnknownApiRoute_RemainsBehindApiAuthentication()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:ApiKey"] = ApiKey
                }));
        });
        using var client = factory.CreateClient();

        using var unauthorized = await client.GetAsync("/api/not-found", CancellationToken.None);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/not-found");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var authorized = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, authorized.StatusCode);
        AssertSecurityHeaders(unauthorized);
        AssertSecurityHeaders(authorized);
    }

    [Fact]
    public async Task RealKestrel_DoesNotAdvertiseServerImplementation()
    {
        using var factory = new TestWebApplicationFactory();
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/live", CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Server"));
        AssertSecurityHeaders(response);
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response)
    {
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Opener-Policy")));
        Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Resource-Policy")));
        Assert.Equal("none", Assert.Single(response.Headers.GetValues("X-Permitted-Cross-Domain-Policies")));

        var contentSecurityPolicy = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'self'", contentSecurityPolicy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", contentSecurityPolicy, StringComparison.Ordinal);
        Assert.Contains("object-src 'none'", contentSecurityPolicy, StringComparison.Ordinal);
        Assert.Contains("connect-src 'self'", contentSecurityPolicy, StringComparison.Ordinal);

        var permissionsPolicy = Assert.Single(response.Headers.GetValues("Permissions-Policy"));
        Assert.Contains("camera=()", permissionsPolicy, StringComparison.Ordinal);
        Assert.Contains("microphone=()", permissionsPolicy, StringComparison.Ordinal);
        Assert.Contains("geolocation=()", permissionsPolicy, StringComparison.Ordinal);
    }
}
