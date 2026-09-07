using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

public sealed class ApiSecurityEndpointTests
{
    private const string ApiKey = "integration-test-api-key-at-least-32-characters";

    [Fact]
    public async Task ApiKeyPolicy_ProtectsApiRoutes_ButLeavesHealthAvailable()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("AgentJobs:Provider", "File");
            TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:ApiKey"] = ApiKey
                }));
        });
        using var client = factory.CreateClient();
        var conversationId = Guid.NewGuid();

        var health = await client.GetAsync("/health");
        var unauthorized = await client.GetAsync($"/api/conversations/{conversationId}/messages");
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiKey);
        var authorized = await client.GetAsync($"/api/conversations/{conversationId}/messages");

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
        Assert.Equal("Bearer", unauthorized.Headers.WwwAuthenticate.Single().Scheme);
    }
    [Fact]
    public void StartupRejectsAuthorizationAsCustomCredentialHeader()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:ApiKeyHeaderName"] = "Authorization",
                    ["AgentApi:ApiKey"] = ApiKey
                }));
        });

        var exception = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains(
            "AgentApi:ApiKeyHeaderName must not be Authorization",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void StartupRejectsOversizedConfiguredCredential()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:ApiKey"] = new string('x', 4097)
                }));
        });

        var exception = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains("between 32 and 4096 UTF-8 bytes", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CredentialAwareRateLimiting_IsolatesAcceptedKeysFromUnauthenticatedTraffic()
    {
        const string nextKey = "integration-test-next-api-key-at-least-32-characters";
        using var factory = CreateRateLimitedFactory(nextKey);
        using var client = factory.CreateClient();
        var conversationId = Guid.NewGuid();
        var endpoint = $"/api/conversations/{conversationId}/messages";

        var missing = await client.GetAsync(endpoint);
        using var invalidRequest = CreateBearerRequest(
            endpoint,
            "invalid-integration-api-key-at-least-32-characters");
        var invalid = await client.SendAsync(invalidRequest);
        using var currentRequest = CreateBearerRequest(endpoint, ApiKey);
        var current = await client.SendAsync(currentRequest);
        using var nextRequest = CreateBearerRequest(endpoint, nextKey);
        var next = await client.SendAsync(nextRequest);
        using var repeatedCurrentRequest = CreateBearerRequest(endpoint, ApiKey);
        var repeatedCurrent = await client.SendAsync(repeatedCurrentRequest);

        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, repeatedCurrent.StatusCode);
    }

    [Fact]
    public async Task JobSubmissionRateLimiting_UsesTheSameCredentialIdentity()
    {
        const string nextKey = "integration-test-next-api-key-at-least-32-characters";
        using var factory = CreateRateLimitedFactory(
            nextKey,
            globalPermitLimit: 100,
            jobSubmissionPermitLimit: 1);
        using var client = factory.CreateClient();

        using var currentRequest = CreateBearerJsonRequest("/api/jobs", ApiKey, "{}");
        var current = await client.SendAsync(currentRequest);
        using var nextRequest = CreateBearerJsonRequest("/api/jobs", nextKey, "{}");
        var next = await client.SendAsync(nextRequest);
        using var repeatedCurrentRequest = CreateBearerJsonRequest("/api/jobs", ApiKey, "{}");
        var repeatedCurrent = await client.SendAsync(repeatedCurrentRequest);

        Assert.Equal(HttpStatusCode.BadRequest, current.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, next.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, repeatedCurrent.StatusCode);
    }

    [Fact]
    public async Task RetryJobSubmissionRateLimiting_SharesCreatePolicyAndCredentialPartition()
    {
        const string nextKey = "integration-test-next-api-key-at-least-32-characters";
        using var factory = CreateRateLimitedFactory(
            nextKey,
            globalPermitLimit: 100,
            jobSubmissionPermitLimit: 1);
        using var client = factory.CreateClient();

        using var createRequest = CreateBearerJsonRequest("/api/jobs", ApiKey, "{}");
        var create = await client.SendAsync(createRequest);
        using var limitedRetryRequest = CreateBearerJsonRequest(
            $"/api/jobs/{Guid.NewGuid():D}/retry",
            ApiKey,
            "{}");
        var limitedRetry = await client.SendAsync(limitedRetryRequest);
        using var independentRetryRequest = CreateBearerJsonRequest(
            $"/api/jobs/{Guid.NewGuid():D}/retry",
            nextKey,
            "{}");
        var independentRetry = await client.SendAsync(independentRetryRequest);

        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limitedRetry.StatusCode);
        Assert.Equal("3600", Assert.Single(limitedRetry.Headers.GetValues("Retry-After")));
        Assert.Equal(HttpStatusCode.NotFound, independentRetry.StatusCode);
    }

    [Fact]
    public async Task HealthEndpoints_AreExemptFromGlobalRateLimiting()
    {
        using var factory = CreateRateLimitedFactory(
            "integration-test-next-api-key-at-least-32-characters");
        using var client = factory.CreateClient();

        var first = await client.GetAsync("/health/live");
        var second = await client.GetAsync("/health/live");
        var third = await client.GetAsync("/health/live");
        var api = await client.GetAsync($"/api/conversations/{Guid.NewGuid()}/messages");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
    }

    private static WebApplicationFactory<Program> CreateRateLimitedFactory(
        string nextKey,
        int globalPermitLimit = 1,
        int jobSubmissionPermitLimit = 30) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("AgentJobs:Provider", "File");
            TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:ApiKey"] = ApiKey,
                    ["AgentApi:ApiKeys:0"] = nextKey,
                    ["AgentApi:GlobalPermitLimit"] = globalPermitLimit.ToString(),
                    ["AgentApi:JobSubmissionPermitLimit"] = jobSubmissionPermitLimit.ToString(),
                    ["AgentApi:RateLimitWindowSeconds"] = "3600"
                }));
        });

    private static HttpRequestMessage CreateBearerRequest(string endpoint, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    private static HttpRequestMessage CreateBearerJsonRequest(
        string endpoint,
        string key,
        string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

}

