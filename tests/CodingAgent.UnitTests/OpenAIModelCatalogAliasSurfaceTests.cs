using System.Collections;
using System.Net;
using System.Text;
using System.Text.Json;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelCatalogAliasSurfaceTests
{
    [Theory]
    [InlineData("models")]
    [InlineData("roles")]
    [InlineData("role-keys")]
    [InlineData("role-values")]
    public async Task StandardSynchronizationViews_CannotExposeWritableBackingCollections(string surface)
    {
        var handler = new Handler();
        using var service = new OpenAIModelCatalogService(new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1", ApiKey = "synthetic-alias-key", ModelId = "gpt-5.5"
        }, handler, NullLogger<OpenAIModelCatalogService>.Instance);
        var result = await service.GetModelsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        var before = JsonSerializer.Serialize(result);
        object view = surface switch
        {
            "models" => result.Models,
            "roles" => result.RoleSelections,
            "role-keys" => result.RoleSelections.Keys,
            "role-values" => result.RoleSelections.Values,
            _ => throw new InvalidOperationException("Unknown test surface.")
        };
        // The read-only interfaces do not promise ICollection. If exposed, its standard
        // SyncRoot must not leak writable backing state. No reflection/unsafe access.
        if (view is ICollection collection)
        {
            var syncRoot = collection.SyncRoot;
            try
            {
                if (syncRoot is IList<string> models) models[0] = "gpt-9.9";
                else if (syncRoot is IDictionary<string, string> roles) roles["Coding"] = "gpt-9.9";
            }
            catch (NotSupportedException) { }
        }

        Assert.Equal(before, JsonSerializer.Serialize(result));
        var cached = await service.GetModelsAsync(CancellationToken.None);
        Assert.Same(result, cached);
        Assert.Equal(before, JsonSerializer.Serialize(cached));
        Assert.Equal(1, handler.Calls);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"gpt-5.5"}]}""", Encoding.UTF8, "application/json")
            });
        }
    }
}
