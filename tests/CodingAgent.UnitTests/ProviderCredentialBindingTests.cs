using System.Collections.Concurrent;
using System.Net;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace CodingAgent.UnitTests;

public sealed class ProviderCredentialBindingTests
{
    // Synthetic canaries only: the terminal handlers never open network connections.
    private const string KeyA = "synthetic-provider-a-credential";
    private const string KeyB = "synthetic-provider-b-credential";
    private const string EndpointA = "https://provider-a.example/v1/TenantA/";
    private const string EndpointB = "https://provider-b.example/v1/TenantB/";

    [Theory]
    [InlineData(null, KeyB)]
    [InlineData(null, "")]
    [InlineData(null, " ")]
    [InlineData(null, null)]
    [InlineData(EndpointA, KeyB)]
    [InlineData(EndpointA, "")]
    [InlineData(EndpointA, " ")]
    [InlineData(EndpointA, null)]
    public async Task CatalogDispatch_BindsOriginalCredentialToOriginalEndpoint(
        string? endpoint, string? replacementKey)
    {
        var options = Options(endpoint);
        var descriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var handler = new CaptureHandler();
        using var catalog = Catalog(options, handler);

        options.Endpoint = EndpointB;
        options.ApiKey = replacementKey!;
        var result = await catalog.GetModelsAsync(CancellationToken.None);

        Assert.Equal(descriptor.CanonicalEndpoint, result.Endpoint);
        AssertRequest(Assert.Single(handler.Requests), descriptor.ModelsEndpoint, KeyA);
    }

    [Theory]
    [InlineData(null, KeyB)]
    [InlineData(null, "")]
    [InlineData(null, " ")]
    [InlineData(null, null)]
    [InlineData(EndpointA, KeyB)]
    [InlineData(EndpointA, "")]
    [InlineData(EndpointA, " ")]
    [InlineData(EndpointA, null)]
    public async Task LazyChatClients_KeepOneCredentialAcrossModelGenerations(
        string? endpoint, string? replacementKey)
    {
        var options = Options(endpoint);
        var descriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var captures = new ConcurrentQueue<CapturedRequest>();
        var factory = Factory(options, () => new CaptureHandler(captures));
        var fingerprint = factory.EndpointFingerprint;
        var transportFingerprint = factory.TransportFingerprint;
        var first = factory.Create("gpt-5.5", "test");
        using var firstLifetime = first.TransportLifetime;

        options.Endpoint = EndpointB;
        options.ApiKey = replacementKey!;
        var second = factory.Create("gpt-5.5-mini", "test");
        using var secondLifetime = second.TransportLifetime;
        await Chat(first);
        await Chat(second);

        Assert.Equal(fingerprint, factory.EndpointFingerprint);
        Assert.Equal(transportFingerprint, factory.TransportFingerprint);
        Assert.Equal(2, captures.Count);
        Assert.All(captures, request => AssertRequest(
            request, new Uri(descriptor.CanonicalEndpoint + "/chat/completions"), KeyA));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task CatalogMissingInitialCredential_CannotBeActivatedByMutatingOptions(string? initialKey)
    {
        var options = Options(EndpointA);
        options.ApiKey = initialKey!;
        var handler = new CaptureHandler();
        using var catalog = Catalog(options, handler);
        options.Endpoint = EndpointB;
        options.ApiKey = KeyB;

        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.GetModelsAsync(CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void ChatMissingInitialCredential_CannotBeActivatedByMutatingOptions(string? initialKey)
    {
        var options = Options(EndpointA);
        options.ApiKey = initialKey!;
        var handlerCreations = 0;
        var factory = Factory(options, () =>
        {
            Interlocked.Increment(ref handlerCreations);
            return new CaptureHandler();
        });
        options.Endpoint = EndpointB;
        options.ApiKey = KeyB;

        Assert.Throws<InvalidOperationException>(() =>
        {
            var instance = factory.Create("gpt-5.5", "test");
            // Also release an unexpectedly accepted baseline client during RED.
            instance.TransportLifetime.Dispose();
        });
        Assert.Equal(0, handlerCreations);
    }

    [Fact]
    public async Task NewCatalogInstance_RebindsCredentialAndEndpointWithoutChangingOldInstance()
    {
        var options = Options(EndpointA);
        var oldDescriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var oldHandler = new CaptureHandler();
        using var oldCatalog = Catalog(options, oldHandler);
        options.Endpoint = EndpointB;
        options.ApiKey = KeyB;
        var newDescriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var newHandler = new CaptureHandler();
        using var newCatalog = Catalog(options, newHandler);
        options.ApiKey = "synthetic-unused-third-credential";

        await Task.WhenAll(oldCatalog.GetModelsAsync(CancellationToken.None), newCatalog.GetModelsAsync(CancellationToken.None));

        AssertRequest(Assert.Single(oldHandler.Requests), oldDescriptor.ModelsEndpoint, KeyA);
        AssertRequest(Assert.Single(newHandler.Requests), newDescriptor.ModelsEndpoint, KeyB);
    }

    [Fact]
    public async Task NewChatFactory_RebindsCredentialAndEndpointWithoutChangingOldFactory()
    {
        var options = Options(EndpointA);
        var oldDescriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var oldHandler = new CaptureHandler();
        var oldFactory = Factory(options, () => oldHandler);
        options.Endpoint = EndpointB;
        options.ApiKey = KeyB;
        var newDescriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var newHandler = new CaptureHandler();
        var newFactory = Factory(options, () => newHandler);
        options.ApiKey = "synthetic-unused-third-credential";
        var oldClient = oldFactory.Create("gpt-5.5", "test");
        using var oldLifetime = oldClient.TransportLifetime;
        var newClient = newFactory.Create("gpt-5.5-mini", "test");
        using var newLifetime = newClient.TransportLifetime;

        await Task.WhenAll(Chat(oldClient), Chat(newClient));

        AssertRequest(Assert.Single(oldHandler.Requests), new Uri(oldDescriptor.CanonicalEndpoint + "/chat/completions"), KeyA);
        AssertRequest(Assert.Single(newHandler.Requests), new Uri(newDescriptor.CanonicalEndpoint + "/chat/completions"), KeyB);
    }

    [Fact]
    public async Task ConcurrentLazyChatClients_DoNotReadReplacementCredential()
    {
        var options = Options(EndpointA);
        var descriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var requests = new ConcurrentQueue<CapturedRequest>();
        var factory = Factory(options, () => new CaptureHandler(requests));
        options.ApiKey = KeyB;
        // Same-endpoint rotation is also instance-scoped, not a partial hot reload.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
        {
            var client = factory.Create($"model-{index}", "test");
            using var lifetime = client.TransportLifetime;
            await Chat(client);
        })));

        Assert.Equal(8, requests.Count);
        Assert.All(requests, request => AssertRequest(
            request, new Uri(descriptor.CanonicalEndpoint + "/chat/completions"), KeyA));
    }

    [Fact]
    public async Task CachedCatalog_StillReturnsSameResultWithoutAnotherDispatch()
    {
        var options = Options(EndpointA);
        var descriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var handler = new CaptureHandler();
        using var catalog = Catalog(options, handler);
        var first = await catalog.GetModelsAsync(CancellationToken.None);
        options.ApiKey = KeyB;
        options.Endpoint = EndpointB;
        var second = await catalog.GetModelsAsync(CancellationToken.None);

        Assert.Same(first, second);
        AssertRequest(Assert.Single(handler.Requests), descriptor.ModelsEndpoint, KeyA);
    }

    [Fact]
    public async Task InFlightCatalog_PreservesAlreadyDispatchedAuthorization()
    {
        var options = Options(EndpointA);
        var descriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new CaptureHandler(beforeResponse: async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        using var catalog = Catalog(options, handler);
        var requestTask = catalog.GetModelsAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            options.ApiKey = KeyB;
            options.Endpoint = EndpointB;
        }
        finally
        {
            release.TrySetResult();
            await requestTask.WaitAsync(TimeSpan.FromSeconds(10));
        }

        AssertRequest(Assert.Single(handler.Requests), descriptor.ModelsEndpoint, KeyA);
    }

    private static OpenAIOptions Options(string? endpoint) => new()
    {
        Endpoint = endpoint,
        ApiKey = KeyA,
        ModelId = "gpt-5.5",
        ModelCatalogCacheSeconds = 300
    };

    private static OpenAIModelCatalogService Catalog(OpenAIOptions options, HttpMessageHandler handler) =>
        new(options, handler, NullLogger<OpenAIModelCatalogService>.Instance);

    private static AgentKernelFactory Factory(OpenAIOptions options, Func<HttpMessageHandler> handlers) =>
        new(options, NullLogger<OpenAICompatibilityHandler>.Instance, handlers);

    private static async Task Chat(AgentKernelInstance instance)
    {
        var history = new ChatHistory();
        history.AddUserMessage("Synthetic credential boundary test.");
        var reply = await instance.Context.ChatCompletionService.GetChatMessageContentAsync(
            history, executionSettings: null, instance.Context.Kernel, CancellationToken.None);
        Assert.Equal("ok", reply.Content);
    }

    private static void AssertRequest(CapturedRequest request, Uri endpoint, string key)
    {
        Assert.Equal(endpoint, request.Uri);
        Assert.Equal("Bearer", request.Scheme);
        Assert.Equal(key, request.Key);
    }

    private sealed record CapturedRequest(Uri? Uri, string? Scheme, string? Key);

    private sealed class CaptureHandler(
        ConcurrentQueue<CapturedRequest>? requests = null,
        Func<Task>? beforeResponse = null) : HttpMessageHandler
    {
        public ConcurrentQueue<CapturedRequest> Requests { get; } = requests ?? new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(new CapturedRequest(
                request.RequestUri, request.Headers.Authorization?.Scheme, request.Headers.Authorization?.Parameter));
            if (beforeResponse is not null)
                await beforeResponse();
            var payload = request.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)
                ? """{"data":[{"id":"gpt-5.5"},{"id":"gpt-5.5-mini"}]}"""
                : """
                  {"id":"synthetic-chat","object":"chat.completion","created":0,"model":"gpt-5.5",
                  "choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],
                  "usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
                  """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        }
    }
}
