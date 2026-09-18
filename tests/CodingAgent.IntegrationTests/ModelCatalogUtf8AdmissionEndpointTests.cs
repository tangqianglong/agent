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

public sealed class ModelCatalogUtf8AdmissionEndpointTests
{
    private const string Correlation = "1234567890abcdef1234567890abcdef";
    private const string Canary = "UTF8-ENDPOINT-CANARY";
    private const string Valid = """{"data":[{"id":"gpt-5.5"},{"id":"model-模型🧪"}]}""";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ActualWireFailure_Is503WithExistingPublicSecurityContract(int scenario)
    {
        byte[] payload;
        if (scenario == 0)
            payload = Join(Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"gpt-5.5\"},{\"id\":\"" + Canary),
                [0xff], Encoding.UTF8.GetBytes("\"}]}"));
        else if (scenario == 1)
            payload = Join([0xef, 0xbb, 0xbf], Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"gpt-5.5\"}],\"note\":\"" + Canary),
                [0xed, 0xa0, 0x80], Encoding.UTF8.GetBytes("\"}"));
        else if (scenario == 2)
        {
            var codec = new UnicodeEncoding(false, true, true);
            payload = Join(codec.GetPreamble(), codec.GetBytes(Valid));
        }
        else
            payload = Join(Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"gpt-5.5\"}],\"note\":\"" + Canary), [0xe2, 0x82]);

        using var catalog = Create(payload);
        await using var app = await StartAsync(catalog);
        using var client = app.GetTestClient();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/models");
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, Correlation);
        using var response = await client.SendAsync(request, guard.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(guard.Token);
        Assert.DoesNotContain(Canary, body, StringComparison.Ordinal);
        Assert.DoesNotContain("UTF-8", body, StringComparison.Ordinal);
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidUtf8_Is200AndPreservesModelScalars(bool bom)
    {
        var payload = Encoding.UTF8.GetBytes(Valid);
        if (bom) payload = Join([0xef, 0xbb, 0xbf], payload);
        using var catalog = Create(payload);
        await using var app = await StartAsync(catalog);
        using var client = app.GetTestClient();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await client.GetAsync("/api/models", guard.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(guard.Token));
        Assert.Contains("model-模型🧪", body.RootElement.GetProperty("models").EnumerateArray().Select(item => item.GetString()));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(part => part).ToArray();

    private static OpenAIModelCatalogService Create(byte[] payload) => new(new OpenAIOptions
    {
        Endpoint = "https://provider.invalid/v1", ApiKey = "synthetic-unusable-utf8-key", ModelId = "gpt-5.5"
    }, new Handler(payload), NullLogger<OpenAIModelCatalogService>.Instance);

    private static async Task<WebApplication> StartAsync(IOpenAIModelCatalog catalog)
    {
        // Real MVC/error/correlation/security components in memory, not full Program authentication.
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
        catch { await app.DisposeAsync(); throw; }
    }

    private sealed class Handler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
    }
}
