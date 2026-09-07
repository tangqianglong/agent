using CodingAgent.Api.Configuration;
using CodingAgent.Api.Middleware;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.IntegrationTests;

public sealed class ApiKeyAuthenticationMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_ProductionApiWithDisabledAuthenticationFailsClosed()
    {
        var nextCalled = false;
        var middleware = new ApiKeyAuthenticationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new ApiKeyCredentialResolver(new AgentApiOptions { RequireApiKey = false }),
            new TestHostEnvironment(Environments.Production));
        var context = CreateContext("/api/jobs");

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
    }

    [Fact]
    public async Task InvokeAsync_NonProductionMayExplicitlyDisableAuthentication()
    {
        var nextCalled = false;
        var middleware = new ApiKeyAuthenticationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new ApiKeyCredentialResolver(new AgentApiOptions { RequireApiKey = false }),
            new TestHostEnvironment(Environments.Development));
        var context = CreateContext("/api/jobs");

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_AuthenticationPolicyIsFrozenAtMiddlewareConstruction()
    {
        var options = new AgentApiOptions
        {
            RequireApiKey = true,
            ApiKeyHeaderName = "X-Startup-Key",
            ApiKey = new string('k', 40)
        };
        var middleware = new ApiKeyAuthenticationMiddleware(
            _ => Task.CompletedTask,
            new ApiKeyCredentialResolver(options),
            new TestHostEnvironment(Environments.Production));
        options.RequireApiKey = false;
        options.ApiKeyHeaderName = "X-Mutated-Key";
        var context = CreateContext("/api/jobs");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("X-Startup-Key", body, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Mutated-Key", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_ProductionHealthProbeRemainsUnauthenticated()
    {
        var nextCalled = false;
        var middleware = new ApiKeyAuthenticationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new ApiKeyCredentialResolver(new AgentApiOptions { RequireApiKey = false }),
            new TestHostEnvironment(Environments.Production));
        var context = CreateContext("/health/ready");

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    private static DefaultHttpContext CreateContext(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = nameof(ApiKeyAuthenticationMiddlewareTests);
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
