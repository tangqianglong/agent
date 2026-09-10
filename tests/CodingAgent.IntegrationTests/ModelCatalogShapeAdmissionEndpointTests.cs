using System.Net;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Controllers;
using CodingAgent.Api.Middleware;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class ModelCatalogShapeAdmissionEndpointTests
{
    private const string Correlation = "112233445566778899aabbccddeeff00";
    private const string Canary = "SHAPE-PROVIDER-CANARY";

    [Theory]
    [InlineData("{\"error\":{\"message\":\"SHAPE-PROVIDER-CANARY\"}}")]
    [InlineData("{\"data\":null}")]
    [InlineData("{\"data\":[{\"id\":\"SHAPE-PROVIDER-CANARY\"},null]}")]
    public async Task ActualCatalog_InvalidShapeReturnsRedacted503ThroughMvc(string payload)
    {
        using var catalog = CreateCatalog(payload);
        await using var app = await StartAsync(catalog);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/models");
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, Correlation);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await client.SendAsync(request, guard.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(guard.Token);
        Assert.DoesNotContain(Canary, body, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-shape-key", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", body, StringComparison.Ordinal);
        var problem = JsonSerializer.Deserialize<ProblemDetails>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(problem);
        Assert.Equal(503, problem.Status);
        Assert.Equal("模型列表暂时不可用", problem.Title);
        Assert.Equal(Correlation, Assert.IsType<JsonElement>(problem.Extensions["correlationId"]).GetString());
        Assert.Equal(Correlation, Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    [Theory]
    [InlineData("{\"data\":[]}", 0)]
    [InlineData("{\"data\":[{}, {\"id\":null}, {\"id\":\"gpt-5.5\"}]}", 1)]
    public async Task ActualCatalog_ExplicitArraysKeepExistingEmptyAndNormalizationContracts(string payload, int count)
    {
        using var catalog = CreateCatalog(payload);
        await using var app = await StartAsync(catalog);
        using var client = app.GetTestClient();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await client.GetAsync("/api/models", guard.Token);
        // A genuine empty catalog already fails routing; this patch must not turn it into success.
        Assert.Equal(count == 0 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(guard.Token));
        if (count == 0)
            Assert.Equal(503, body.RootElement.GetProperty("status").GetInt32());
        else
            Assert.Equal(count, body.RootElement.GetProperty("models").GetArrayLength());
    }

    private static OpenAIModelCatalogService CreateCatalog(string payload) => new(
        new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1", ApiKey = "synthetic-shape-key", ModelId = "gpt-5.5"
        }, new Handler(payload), NullLogger<OpenAIModelCatalogService>.Instance);

    private static async Task<WebApplication> StartAsync(IOpenAIModelCatalog catalog)
    {
        // In-memory real MVC and error/correlation/security pipeline, not full Program or live networking.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(catalog);
        builder.Services.AddControllers(options => options.Filters.Add<CorrelationIdProblemDetailsResultFilter>())
            .AddApplicationPart(typeof(ModelsController).Assembly);
        builder.Services.AddProblemDetails();
        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseMiddleware<ResponseSecurityHeadersMiddleware>();
        app.MapControllers();
        try
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StartAsync(guard.Token);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private sealed class Handler(string payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
    }
}
