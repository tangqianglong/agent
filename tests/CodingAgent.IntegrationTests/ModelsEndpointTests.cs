using System.Net;
using System.Net.Http.Json;
using CodingAgent.Application.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodingAgent.IntegrationTests;

public sealed class ModelsEndpointTests
{
    [Fact]
    public async Task Models_ReturnsConfiguredModelAndProviderModelsWithoutCredentials()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IOpenAIModelCatalog>();
                services.AddSingleton<IOpenAIModelCatalog>(new FakeModelCatalog());
            });
        });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/models");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var catalog = await response.Content.ReadFromJsonAsync<OpenAIModelCatalog>();
        Assert.NotNull(catalog);
        Assert.Equal("gpt-5.5", catalog.ConfiguredModelId);
        Assert.True(catalog.ConfiguredModelAvailable);
        Assert.Equal("gpt-5.6-sol", catalog.SelectedModelId);
        Assert.True(catalog.SelectedModelAvailable);
        Assert.Equal("highest-version-gpt-model", catalog.SelectionReason);
        Assert.Equal("gpt-5.6-sol", catalog.RoleSelections["Planning"]);
        Assert.Equal("gpt-5.6-sol", catalog.RoleSelections["Coding"]);
        Assert.Equal("codex-auto-review", catalog.RoleSelections["Reviewing"]);
        Assert.Contains("gpt-5.3-codex", catalog.Models);
        Assert.DoesNotContain("secret", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("apiKey", body, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakeModelCatalog : IOpenAIModelCatalog
    {
        public Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new OpenAIModelCatalog(
                "https://provider.example/v1",
                "gpt-5.5",
                true,
                "gpt-5.6-sol",
                true,
                "highest-version-gpt-model",
                ["codex-auto-review", "gpt-5.3-codex", "gpt-5.5", "gpt-5.6-sol"],
                DateTimeOffset.UtcNow)
            {
                RoleSelections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Planning"] = "gpt-5.6-sol",
                    ["Coding"] = "gpt-5.6-sol",
                    ["PatchSelection"] = "codex-auto-review",
                    ["Reviewing"] = "codex-auto-review"
                }
            });
    }
}

