using System.Net;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelCatalogShapeAdmissionTests
{
    private const string Canary = "SHAPE-PROVIDER-CANARY";
    private const string Valid = """{"data":[{"id":"gpt-5.5"}]}""";

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"error\":{\"message\":\"SHAPE-PROVIDER-CANARY\"}}")]
    [InlineData("{\"data\":null}")]
    [InlineData("{\"DATA\":null}")]
    [InlineData("{\"data\":[null]}")]
    [InlineData("{\"data\":[{\"id\":\"gpt-5.5\"},null,{\"id\":\"SHAPE-PROVIDER-CANARY\"}]}")]
    [InlineData("null")]
    public async Task InvalidShape_IsDependencyFailureWithoutProviderPayload(string payload)
    {
        var handler = new Handler(_ => Task.FromResult(Response(payload)));
        using var catalog = Create(handler);
        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => catalog.GetModelsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("{\"data\":[]}", 0)]
    [InlineData("{\"data\":[{}, {\"id\":null}, {\"id\":\" \"}]}", 0)]
    [InlineData("{\"DATA\":[{\"id\":\" gpt-5.5 \"},{\"ID\":\"GPT-5.5\"}],\"metadata\":null}", 1)]
    public async Task ExplicitArrays_PreserveEmptyRejectionAndNormalization(string payload, int count)
    {
        var handler = new Handler(_ => Task.FromResult(Response(payload)));
        using var catalog = Create(handler);
        if (count == 0)
        {
            // Empty/blank-only arrays have valid shape but the existing router refuses no usable models.
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => catalog.GetModelsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("The configured provider returned no usable chat models.", error.Message);
            Assert.Equal(1, handler.Calls);
            return;
        }
        var result = await catalog.GetModelsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(count, result.Models.Count);
        Assert.Equal(count != 0, result.ConfiguredModelAvailable);
        Assert.Same(result, await catalog.GetModelsAsync(CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("{\"data\":{}}")]
    [InlineData("{\"data\":1}")]
    [InlineData("{\"data\":\"wrong-type\"}")]
    [InlineData("{\"data\":[1]}")]
    public async Task InvalidJsonTypes_KeepSerializerFailure(string payload)
    {
        using var catalog = Create(new Handler(_ => Task.FromResult(Response(payload))));
        await Assert.ThrowsAsync<JsonException>(
            () => catalog.GetModelsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"data\":null}")]
    [InlineData("{\"data\":[{\"id\":\"gpt-5.5\"},null]}")]
    public async Task InvalidShape_DoesNotPoisonCacheAndSettledRefreshCanRecover(string payload)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var handler = new Handler(call => Task.FromResult(Response(call == 1 ? payload : Valid)));
        using var catalog = Create(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.GetModelsAsync(guard.Token));

        OpenAIModelCatalog recovered;
        while (true)
        {
            try
            {
                recovered = await catalog.GetModelsAsync(guard.Token);
                break;
            }
            catch (InvalidDataException)
            {
                // A finished request may still be owned by its asynchronous settlement continuation.
                // Do not clear private state or manufacture a second physical refresh in this test.
                await Task.Delay(1, guard.Token);
            }
        }

        Assert.Equal(["gpt-5.5"], recovered.Models);
        Assert.True(recovered.SelectedModelAvailable);
        Assert.Same(recovered, await catalog.GetModelsAsync(guard.Token));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ConcurrentCallers_ShareOneRejectedPhysicalResponse()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return Response("{\"data\":[null]}");
        });
        using var catalog = Create(handler);
        List<Task<OpenAIModelCatalog>> calls = [catalog.GetModelsAsync(guard.Token)];
        try
        {
            await entered.Task.WaitAsync(guard.Token);
            calls.AddRange(Enumerable.Range(0, 11).Select(_ => catalog.GetModelsAsync(guard.Token)));
            Assert.Equal(1, handler.Calls);
            release.TrySetResult();
            await Task.WhenAll(calls.Select(async call =>
                await Assert.ThrowsAsync<InvalidDataException>(() => call)));
            Assert.Equal(1, handler.Calls);
        }
        finally
        {
            release.TrySetResult();
            // Observe every owned request even when an assertion fails on the RED implementation.
            foreach (var call in calls)
                _ = await Record.ExceptionAsync(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"data\":null}")]
    [InlineData("{\"data\":[null]}")]
    public async Task ActualCatalogFailure_UsesOnlyExistingConfiguredProviderFallback(string payload)
    {
        var options = Options();
        using var catalog = Create(new Handler(_ => Task.FromResult(Response(payload))));
        var factory = new RecordingFactory(options);
        using var provider = new AgentChatCompletionProvider(catalog, options, factory,
            NullLogger<AgentChatCompletionProvider>.Instance);
        var result = await provider.GetAsync(new AgentModelRequest(AgentModelPurpose.Coding, 10, "ShapeTest"),
            [], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("gpt-5.5", result.ModelId);
        Assert.Equal("catalog-unavailable-configured-fallback", result.SelectionReason);
        Assert.Equal(1, factory.Calls);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"data\":null}", false)]
    [InlineData("{\"data\":[null]}", false)]
    [InlineData("{}", true)]
    [InlineData("{\"data\":null}", true)]
    [InlineData("{\"data\":[null]}", true)]
    public async Task InvalidShape_CannotCreateUnconfiguredOrExcludedModel(string payload, bool excluded)
    {
        var options = Options();
        if (!excluded)
            options.ModelId = string.Empty;
        using var catalog = new OpenAIModelCatalogService(options,
            new Handler(_ => Task.FromResult(Response(payload))), NullLogger<OpenAIModelCatalogService>.Instance);
        var factory = new RecordingFactory(options);
        using var provider = new AgentChatCompletionProvider(catalog, options, factory,
            NullLogger<AgentChatCompletionProvider>.Instance);
        var request = new AgentModelRequest(AgentModelPurpose.Coding, 10, "ShapeTest");
        if (excluded)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAsync(request,
                ["GPT-5.5"], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => provider.GetAsync(request,
                [], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(0, factory.Calls);
    }

    [Theory]
    [InlineData("{\"data\":[]}")]
    [InlineData("{\"data\":[{}, {\"id\":null}, {\"id\":\" \"}]}")]
    public async Task StructurallyValidEmptyCatalog_DoesNotGainConfiguredFallback(string payload)
    {
        var options = Options();
        using var catalog = Create(new Handler(_ => Task.FromResult(Response(payload))));
        var factory = new RecordingFactory(options);
        using var provider = new AgentChatCompletionProvider(catalog, options, factory,
            NullLogger<AgentChatCompletionProvider>.Instance);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAsync(
            new AgentModelRequest(AgentModelPurpose.Coding, 10, "ShapeTest"), [], CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("The configured provider returned no usable chat models.", error.Message);
        Assert.Equal(0, factory.Calls);
    }

    [Fact]
    public async Task CanceledCaller_IsRejectedBeforeShapeRead()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var handler = new Handler(_ => Task.FromResult(Response("{\"data\":null}")));
        using var catalog = Create(handler);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => catalog.GetModelsAsync(caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(0, handler.Calls);
    }

    private static OpenAIOptions Options() => new()
    {
        Endpoint = "https://provider.example/v1", ApiKey = "synthetic-shape-key",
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
        public int Calls { get; private set; }
        public string EndpointFingerprint => OpenAIEndpointPolicy.Resolve(options.Endpoint).EndpointFingerprint;
        public string TransportFingerprint => OpenAITransportPolicy.Resolve(null, false).TransportFingerprint;
        public AgentKernelInstance Create(string modelId, string selectionReason)
        {
            Calls++;
            // Routing only: this fixture never dispatches an LLM completion or creates a real transport.
            return new AgentKernelInstance(new AgentChatCompletionContext(modelId, selectionReason,
                Kernel.CreateBuilder().Build(), null!), new Lifetime());
        }
        private sealed class Lifetime : IDisposable
        {
            public void Dispose() { }
        }
    }
}
