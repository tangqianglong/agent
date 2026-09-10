using System.Collections;
using System.Net;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelCatalogSnapshotTests
{
    private const string UnadvertisedModel = "gpt-9.9";
    private const string Payload = """{"data":[{"id":" gpt-5.6 "},{"id":"gpt-5.5"},{"id":"GPT-5.5"},{"id":"codex-auto-review"}]}""";
    private static readonly string[] ExpectedModels = ["codex-auto-review", "gpt-5.5", "gpt-5.6"];

    [Theory]
    [InlineData("generic-set")]
    [InlineData("generic-add")]
    [InlineData("generic-insert")]
    [InlineData("generic-remove")]
    [InlineData("generic-remove-at")]
    [InlineData("generic-clear")]
    [InlineData("nongeneric-set")]
    [InlineData("nongeneric-add")]
    [InlineData("nongeneric-insert")]
    [InlineData("nongeneric-remove")]
    [InlineData("nongeneric-remove-at")]
    [InlineData("nongeneric-clear")]
    public async Task PublishedModels_RejectAllOrdinaryCollectionWrites(string operation)
    {
        var handler = new Handler(_ => Task.FromResult(Response(Payload)));
        using var service = Create(handler);
        var first = await GetAsync(service);
        var serialized = JsonSerializer.Serialize(first);

        Assert.Throws<NotSupportedException>(() => MutateModels(first.Models, operation));

        Assert.Equal(ExpectedModels, first.Models);
        var cached = await GetAsync(service);
        Assert.Same(first, cached);
        Assert.Equal(serialized, JsonSerializer.Serialize(cached));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("generic-set")]
    [InlineData("generic-new-key")]
    [InlineData("generic-add")]
    [InlineData("generic-remove")]
    [InlineData("generic-clear")]
    [InlineData("pair-add")]
    [InlineData("pair-remove")]
    [InlineData("pair-clear")]
    [InlineData("nongeneric-set")]
    [InlineData("nongeneric-new-key")]
    [InlineData("nongeneric-add")]
    [InlineData("nongeneric-remove")]
    [InlineData("nongeneric-clear")]
    public async Task PublishedRolePreviews_RejectAllOrdinaryDictionaryWrites(string operation)
    {
        var handler = new Handler(_ => Task.FromResult(Response(Payload)));
        using var service = Create(handler);
        var first = await GetAsync(service);
        var serialized = JsonSerializer.Serialize(first);

        Assert.Throws<NotSupportedException>(() => MutateRoles(first.RoleSelections, operation));

        var cached = await GetAsync(service);
        Assert.Same(first, cached);
        Assert.Equal(serialized, JsonSerializer.Serialize(cached));
        Assert.Equal("gpt-5.6", cached.RoleSelections["coding"]);
        Assert.Equal("codex-auto-review", cached.RoleSelections["REVIEWING"]);
        Assert.Equal(4, cached.RoleSelections.Count);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(AgentModelPurpose.Planning)]
    [InlineData(AgentModelPurpose.Coding)]
    [InlineData(AgentModelPurpose.General)]
    public async Task CallerCannotPoisonLaterProviderRouting(AgentModelPurpose purpose)
    {
        var options = Options();
        var handler = new Handler(_ => Task.FromResult(Response(Payload)));
        using var service = new OpenAIModelCatalogService(options, handler,
            NullLogger<OpenAIModelCatalogService>.Instance);
        var first = await GetAsync(service);
        TryWrite(() => Assert.IsAssignableFrom<IList<string>>(first.Models)[0] = UnadvertisedModel);
        TryWrite(() => Assert.IsAssignableFrom<IDictionary<string, string>>(first.RoleSelections)["Coding"] = UnadvertisedModel);
        var factory = new RecordingFactory(options);
        using var provider = new AgentChatCompletionProvider(service, options, factory,
            NullLogger<AgentChatCompletionProvider>.Instance);

        var selected = await provider.GetAsync(new AgentModelRequest(purpose, 10, "SnapshotTest"), [],
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // The original cache alias selected gpt-9.9, which the transport never advertised.
        // A recording kernel factory is not a real provider request or live LLM acceptance.
        Assert.Equal("gpt-5.6", selected.ModelId);
        Assert.Equal(["gpt-5.6"], factory.CreatedModels);
        Assert.DoesNotContain(UnadvertisedModel, JsonSerializer.Serialize(await GetAsync(service)), StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedRefreshWaiters_CannotPoisonEachOthersSnapshot(bool roles)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async _ =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return Response(Payload);
        });
        using var service = Create(handler);
        var first = GetAsync(service);
        var waiters = new List<Task<OpenAIModelCatalog>> { first };
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            waiters.AddRange(Enumerable.Range(0, 11).Select(_ => GetAsync(service)));
            Assert.All(waiters, waiter => Assert.False(waiter.IsCompleted));
            release.TrySetResult();
            var results = await Task.WhenAll(waiters).WaitAsync(TimeSpan.FromSeconds(5));
            var before = JsonSerializer.Serialize(results[0]);
            if (roles) TryWrite(() => MutateRoles(results[0].RoleSelections, "generic-set"));
            else TryWrite(() => MutateModels(results[0].Models, "generic-set"));

            Assert.All(results, result =>
            {
                Assert.Same(results[0], result);
                Assert.Equal(before, JsonSerializer.Serialize(result));
            });
            Assert.Same(results[0], await GetAsync(service));
            Assert.Equal(1, handler.Calls);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(waiters).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task NormalizationMetadataAndWireShapeRemainCompatible()
    {
        var handler = new Handler(_ => Task.FromResult(Response(Payload)));
        using var service = Create(handler);
        var result = await GetAsync(service);
        Assert.Equal(ExpectedModels, result.Models);
        Assert.Equal("gpt-5.5", result.ConfiguredModelId);
        Assert.True(result.ConfiguredModelAvailable);
        Assert.Equal("gpt-5.6", result.SelectedModelId);
        Assert.True(result.SelectedModelAvailable);
        Assert.NotEqual(default, result.RetrievedAt);
        Assert.NotEmpty(result.SelectionReason);
        Assert.True(Assert.IsAssignableFrom<IList>(result.Models).IsReadOnly);
        Assert.True(Assert.IsAssignableFrom<IDictionary>(result.RoleSelections).IsReadOnly);
        Assert.Equal("gpt-5.6", result.RoleSelections["cOdInG"]);
        Assert.Equal("codex-auto-review", result.RoleSelections["PatchSelection"]);
        using var wire = JsonDocument.Parse(JsonSerializer.Serialize(result));
        Assert.Equal(JsonValueKind.Array, wire.RootElement.GetProperty("Models").ValueKind);
        Assert.Equal(JsonValueKind.Object, wire.RootElement.GetProperty("RoleSelections").ValueKind);
        Assert.Same(result, await GetAsync(service));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CallerOwnedCopiesAndWithExpressions_DoNotReplaceSharedSnapshot()
    {
        var handler = new Handler(_ => Task.FromResult(Response(Payload)));
        using var service = Create(handler);
        var result = await GetAsync(service);
        var before = JsonSerializer.Serialize(result);
        var models = result.Models.ToArray();
        var roles = result.RoleSelections.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        models[0] = UnadvertisedModel;
        roles["Coding"] = UnadvertisedModel;
        var callerCopy = result with { Models = models, RoleSelections = roles };

        Assert.Contains(UnadvertisedModel, JsonSerializer.Serialize(callerCopy), StringComparison.Ordinal);
        Assert.Same(result, await GetAsync(service));
        Assert.Equal(before, JsonSerializer.Serialize(result));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task SnapshotRemainsReadOnlyAfterServiceDisposal()
    {
        var service = Create(new Handler(_ => Task.FromResult(Response(Payload))));
        var result = await GetAsync(service);
        service.Dispose();
        Assert.Throws<NotSupportedException>(() => MutateModels(result.Models, "generic-set"));
        Assert.Throws<NotSupportedException>(() => MutateRoles(result.RoleSelections, "generic-set"));
        Assert.Equal(ExpectedModels, result.Models);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.GetModelsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CanceledCallerStillCannotReadFreshCache()
    {
        var handler = new Handler(_ => Task.FromResult(Response(Payload)));
        using var service = Create(handler);
        var result = await GetAsync(service);
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetModelsAsync(caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Same(result, await GetAsync(service));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task MaximumCatalogStillPublishesAllEntriesWithoutWritableAlias()
    {
        var models = Enumerable.Range(0, OpenAIOptions.MaximumModelCatalogEntries)
            .Select(i => $"gpt-5.5-{i:D4}").ToArray();
        var payload = JsonSerializer.Serialize(new { data = models.Select(id => new { id }) });
        var handler = new Handler(_ => Task.FromResult(Response(payload)));
        using var service = Create(handler);
        var result = await GetAsync(service);
        Assert.Equal(models, result.Models);
        TryWrite(() => Assert.IsAssignableFrom<IList<string>>(result.Models)[^1] = UnadvertisedModel);
        Assert.Equal(models, (await GetAsync(service)).Models);
        Assert.Equal(1, handler.Calls);
    }

    private static void MutateModels(IReadOnlyList<string> models, string operation)
    {
        var generic = Assert.IsAssignableFrom<IList<string>>(models);
        var nongeneric = Assert.IsAssignableFrom<IList>(models);
        switch (operation)
        {
            case "generic-set": generic[0] = UnadvertisedModel; break;
            case "generic-add": generic.Add(UnadvertisedModel); break;
            case "generic-insert": generic.Insert(0, UnadvertisedModel); break;
            case "generic-remove": generic.Remove(generic[0]); break;
            case "generic-remove-at": generic.RemoveAt(0); break;
            case "generic-clear": generic.Clear(); break;
            case "nongeneric-set": nongeneric[0] = UnadvertisedModel; break;
            case "nongeneric-add": nongeneric.Add(UnadvertisedModel); break;
            case "nongeneric-insert": nongeneric.Insert(0, UnadvertisedModel); break;
            case "nongeneric-remove": nongeneric.Remove(nongeneric[0]); break;
            case "nongeneric-remove-at": nongeneric.RemoveAt(0); break;
            case "nongeneric-clear": nongeneric.Clear(); break;
            default: throw new InvalidOperationException("Unknown test mutation.");
        }
    }

    private static void MutateRoles(IReadOnlyDictionary<string, string> roles, string operation)
    {
        var generic = Assert.IsAssignableFrom<IDictionary<string, string>>(roles);
        var pairs = Assert.IsAssignableFrom<ICollection<KeyValuePair<string, string>>>(roles);
        var nongeneric = Assert.IsAssignableFrom<IDictionary>(roles);
        switch (operation)
        {
            case "generic-set": generic["Coding"] = UnadvertisedModel; break;
            case "generic-new-key": generic["UnadvertisedRole"] = UnadvertisedModel; break;
            case "generic-add": generic.Add("UnadvertisedRole", UnadvertisedModel); break;
            case "generic-remove": generic.Remove("Coding"); break;
            case "generic-clear": generic.Clear(); break;
            case "pair-add": pairs.Add(new("UnadvertisedRole", UnadvertisedModel)); break;
            case "pair-remove": pairs.Remove(new("Coding", generic["Coding"])); break;
            case "pair-clear": pairs.Clear(); break;
            case "nongeneric-set": nongeneric["Coding"] = UnadvertisedModel; break;
            case "nongeneric-new-key": nongeneric["UnadvertisedRole"] = UnadvertisedModel; break;
            case "nongeneric-add": nongeneric.Add("UnadvertisedRole", UnadvertisedModel); break;
            case "nongeneric-remove": nongeneric.Remove("Coding"); break;
            case "nongeneric-clear": nongeneric.Clear(); break;
            default: throw new InvalidOperationException("Unknown test mutation.");
        }
    }

    private static void TryWrite(Action write)
    {
        try { write(); }
        catch (NotSupportedException) { }
    }

    private static Task<OpenAIModelCatalog> GetAsync(IOpenAIModelCatalog service) =>
        service.GetModelsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

    private static OpenAIOptions Options() => new()
    {
        Endpoint = "https://provider.example/v1", ApiKey = "synthetic-snapshot-key",
        ModelId = "gpt-5.5", ModelCatalogCacheSeconds = 300
    };

    private static OpenAIModelCatalogService Create(HttpMessageHandler handler) =>
        new(Options(), handler, NullLogger<OpenAIModelCatalogService>.Instance);

    private static HttpResponseMessage Response(string payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(payload, Encoding.UTF8, "application/json")
    };

    private sealed class Handler(Func<int, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(Interlocked.Increment(ref _calls));
    }

    private sealed class RecordingFactory(OpenAIOptions options) : IAgentKernelFactory
    {
        public List<string> CreatedModels { get; } = [];
        public string EndpointFingerprint => OpenAIEndpointPolicy.Resolve(options.Endpoint).EndpointFingerprint;
        public string TransportFingerprint => OpenAITransportPolicy.Resolve(null, false).TransportFingerprint;
        public AgentKernelInstance Create(string modelId, string selectionReason)
        {
            CreatedModels.Add(modelId);
            return new AgentKernelInstance(new AgentChatCompletionContext(modelId, selectionReason,
                Kernel.CreateBuilder().Build(), null!), new Lifetime());
        }
        private sealed class Lifetime : IDisposable
        {
            public void Dispose() { }
        }
    }
}
