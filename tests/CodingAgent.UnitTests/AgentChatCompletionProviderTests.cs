using System.Net;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace CodingAgent.UnitTests;

public sealed class AgentChatCompletionProviderTests
{
    [Theory]
    [InlineData(null, HttpStatusCode.InternalServerError)]
    [InlineData(null, HttpStatusCode.TooManyRequests)]
    [InlineData("https://provider.example/v1", HttpStatusCode.InternalServerError)]
    [InlineData("https://provider.example/v1", HttpStatusCode.TooManyRequests)]
    public async Task KernelFactory_ChatTransportNeverRetriesAmbiguousFailure(
        string? endpoint,
        HttpStatusCode firstStatus)
    {
        var handler = new RetryDetectingHandler(firstStatus);
        var factory = new AgentKernelFactory(
            new OpenAIOptions
            {
                ApiKey = "test-secret",
                Endpoint = endpoint ?? string.Empty
            },
            NullLogger<OpenAICompatibilityHandler>.Instance,
            () => handler);
        var instance = factory.Create("test-model", "test-route");
        using var transportLifetime = instance.TransportLifetime;
        var context = instance.Context;
        var history = new ChatHistory();
        history.AddUserMessage("Return a short reply.");

        await Assert.ThrowsAnyAsync<Exception>(() =>
            context.ChatCompletionService.GetChatMessageContentAsync(
                history,
                executionSettings: null,
                context.Kernel,
                CancellationToken.None));

        Assert.Equal(1, handler.CallCount);
    }

    [Theory]
    [InlineData(null, "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://provider.example:443/v1/TenantA/", "https://provider.example/v1/TenantA/chat/completions")]
    [InlineData("https://bücher.example/v1/a%2fb", "https://xn--bcher-kva.example/v1/a%2Fb/chat/completions")]
    [InlineData("https://[2001:0db8:0:0:0:0:0:1]:443/v1", "https://[2001:db8::1]/v1/chat/completions")]
    public async Task KernelFactory_ChatDispatchUsesFrozenCanonicalEndpoint(
        string? configuredEndpoint,
        string expectedRequestUri)
    {
        var handler = new RecordingSuccessHandler();
        var options = new OpenAIOptions
        {
            ApiKey = "test-secret",
            Endpoint = configuredEndpoint
        };
        var endpoint = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var factory = new AgentKernelFactory(
            options,
            endpoint,
            NullLogger<OpenAICompatibilityHandler>.Instance,
            () => handler);

        options.Endpoint = "https://mutated.example/v1";
        var instance = factory.Create("test-model", "test-route");
        using var transportLifetime = instance.TransportLifetime;
        var context = instance.Context;
        var history = new ChatHistory();
        history.AddUserMessage("Return a short reply.");
        var response = await context.ChatCompletionService.GetChatMessageContentAsync(
            history,
            executionSettings: null,
            context.Kernel,
            CancellationToken.None);

        Assert.Equal("ok", response.Content);
        Assert.Equal(expectedRequestUri, handler.LastRequestUri?.ToString());
        Assert.Equal(endpoint.EndpointFingerprint, factory.EndpointFingerprint);
    }

    [Fact]
    public async Task KernelFactory_SequentialCompletionsDisposeRawResponsesAndReleaseSharedBufferBudget()
    {
        const int maximumResponseBodyBytes = 1024;
        var budget = new OpenAIResponseBufferBudget(
            capacityBytes: maximumResponseBodyBytes * 4L,
            maximumWaiters: 4,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        var successHandler = new RecordingSuccessHandler();
        var boundedHandler = new OpenAIResponseBodyLimitHandler(
            successHandler,
            maximumResponseBodyBytes,
            budget);
        var factory = new AgentKernelFactory(
            new OpenAIOptions { ApiKey = "test-secret" },
            NullLogger<OpenAICompatibilityHandler>.Instance,
            () => boundedHandler);
        var instance = factory.Create("test-model", "test-route");
        using var transportLifetime = instance.TransportLifetime;
        var context = instance.Context;
        var history = new ChatHistory();
        history.AddUserMessage("Return a short reply.");

        for (var call = 0; call < 6; call++)
        {
            var response = await context.ChatCompletionService.GetChatMessageContentAsync(
                history,
                executionSettings: null,
                context.Kernel,
                CancellationToken.None);

            Assert.Equal("ok", response.Content);
            Assert.Equal(0, budget.ReservedBytes);
        }

        Assert.Equal(6, successHandler.CallCount);
    }

    [Fact]
    public async Task KernelFactory_MalformedCompletionDisposesRawResponseAndReleasesSharedBufferBudget()
    {
        const int maximumResponseBodyBytes = 1024;
        var budget = new OpenAIResponseBufferBudget(
            capacityBytes: maximumResponseBodyBytes,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        var boundedHandler = new OpenAIResponseBodyLimitHandler(
            new MalformedSuccessHandler(),
            maximumResponseBodyBytes,
            budget);
        var factory = new AgentKernelFactory(
            new OpenAIOptions { ApiKey = "test-secret" },
            NullLogger<OpenAICompatibilityHandler>.Instance,
            () => boundedHandler);
        var instance = factory.Create("test-model", "test-route");
        using var transportLifetime = instance.TransportLifetime;
        var context = instance.Context;
        var history = new ChatHistory();
        history.AddUserMessage("Return a short reply.");

        await Assert.ThrowsAnyAsync<Exception>(() =>
            context.ChatCompletionService.GetChatMessageContentAsync(
                history,
                executionSettings: null,
                context.Kernel,
                CancellationToken.None));

        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task KernelFactory_ChatSdkRequestDeclaresExactNonChunkedContentLength()
    {
        var handler = new RequestCaptureSuccessHandler();
        var factory = new AgentKernelFactory(
            new OpenAIOptions { ApiKey = "test-secret" },
            NullLogger<OpenAICompatibilityHandler>.Instance,
            () => handler);
        var instance = factory.Create("test-model", "test-route");
        using var transportLifetime = instance.TransportLifetime;
        var context = instance.Context;
        var history = new ChatHistory();
        history.AddUserMessage("Preserve UTF-8: 生产级请求体 🛡️");

        var response = await context.ChatCompletionService.GetChatMessageContentAsync(
            history,
            executionSettings: null,
            context.Kernel,
            CancellationToken.None);

        Assert.Equal("ok", response.Content);
        Assert.NotNull(handler.RequestBody);
        Assert.NotEmpty(handler.RequestBody);
        Assert.NotNull(handler.DeclaredContentLength);
        Assert.Equal(handler.RequestBody.LongLength, handler.DeclaredContentLength);
        Assert.NotEqual(true, handler.TransferEncodingChunked);
    }
    [Fact]
    public void KernelFactory_TransportIdentityUsesFrozenDescriptorAfterOptionsMutation()
    {
        var options = new OpenAIOptions
        {
            ApiKey = "test-secret",
            EgressProxyEndpoint = "http://proxy-a.example:8080",
            RequireEgressProxy = true
        };
        var endpoint = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var transport = OpenAITransportPolicy.Resolve(
            options.EgressProxyEndpoint,
            options.RequireEgressProxy);
        var factory = new AgentKernelFactory(
            options,
            endpoint,
            transport,
            NullLogger<OpenAICompatibilityHandler>.Instance);

        options.EgressProxyEndpoint = "http://proxy-b.example:8080";
        options.RequireEgressProxy = false;

        Assert.Equal(transport.TransportFingerprint, factory.TransportFingerprint);
        Assert.NotEqual(
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy)
                .TransportFingerprint,
            factory.TransportFingerprint);
    }

    [Fact]
    public void Constructor_RejectsKernelFactoryTransportIdentityMismatch()
    {
        var options = new OpenAIOptions { ModelId = "gpt-5.5", ApiKey = "test" };
        var endpoint = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var transport = OpenAITransportPolicy.Resolve(null, requireEgressProxy: false);
        var mismatchedTransport = OpenAITransportPolicy.Resolve(
            "http://proxy.example:8080",
            requireEgressProxy: true);
        var factory = new RecordingKernelFactory(
            transportFingerprint: mismatchedTransport.TransportFingerprint);

        var exception = Assert.Throws<InvalidOperationException>(() => new AgentChatCompletionProvider(
            new StubCatalog(new HttpRequestException("catalog should not be used")),
            options,
            endpoint,
            transport,
            factory,
            NullLogger<AgentChatCompletionProvider>.Instance));

        Assert.Contains("transport identity", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, factory.CallCount);
    }

    [Fact]
    public void Provider_ExposesFrozenFactoryTransportIdentityAfterOptionsMutation()
    {
        var options = new OpenAIOptions
        {
            ModelId = "gpt-5.5",
            ApiKey = "test",
            EgressProxyEndpoint = "http://proxy-a.example:8080",
            RequireEgressProxy = true
        };
        var endpoint = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var transport = OpenAITransportPolicy.Resolve(
            options.EgressProxyEndpoint,
            options.RequireEgressProxy);
        var factory = new AgentKernelFactory(
            options,
            endpoint,
            transport,
            NullLogger<OpenAICompatibilityHandler>.Instance);
        using var provider = new AgentChatCompletionProvider(
            new StubCatalog(new HttpRequestException("catalog should not be used")),
            options,
            endpoint,
            transport,
            factory,
            NullLogger<AgentChatCompletionProvider>.Instance);

        options.EgressProxyEndpoint = "http://proxy-b.example:8080";
        options.RequireEgressProxy = false;

        Assert.Equal(transport.TransportFingerprint, factory.TransportFingerprint);
        Assert.Equal(transport.TransportFingerprint, provider.TransportFingerprint);
        Assert.Equal(endpoint.EndpointFingerprint, provider.EndpointFingerprint);
    }

    [Fact]
    public async Task GetAsync_UsesSelectedModelAndCreatesKernelOnlyOnce()
    {
        var catalog = new StubCatalog(new OpenAIModelCatalog(
            "https://provider.example/v1",
            "gpt-5.5",
            true,
            "gpt-5.5",
            true,
            "highest-version-gpt-model",
            ["gpt-5.3-codex", "gpt-5.5"],
            DateTimeOffset.UtcNow));
        var factory = new RecordingKernelFactory();
        using var provider = new AgentChatCompletionProvider(
            catalog,
            new OpenAIOptions { ModelId = "gpt-5.5", ApiKey = "test" },
            factory,
            NullLogger<AgentChatCompletionProvider>.Instance);

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => provider.GetAsync(
                new AgentModelRequest(AgentModelPurpose.Coding, 10_000, "CodePatch"),
                [],
                CancellationToken.None)));

        Assert.All(results, result => Assert.Equal("gpt-5.5", result.ModelId));
        Assert.True(catalog.CallCount >= 1);
        Assert.Equal(1, factory.CallCount);
        Assert.Equal("gpt-5.5", factory.LastModelId);
    }

    [Fact]
    public async Task GetAsync_FallsBackToConfiguredModelWhenCatalogFails()
    {
        var factory = new RecordingKernelFactory();
        using var provider = new AgentChatCompletionProvider(
            new StubCatalog(new HttpRequestException("offline")),
            new OpenAIOptions { ModelId = "gpt-5.5", ApiKey = "test" },
            factory,
            NullLogger<AgentChatCompletionProvider>.Instance);

        var result = await provider.GetAsync(
            new AgentModelRequest(AgentModelPurpose.Planning, 5_000, "TaskPlan"),
            [],
            CancellationToken.None);

        Assert.Equal("gpt-5.5", result.ModelId);
        Assert.Equal("catalog-unavailable-configured-fallback", result.SelectionReason);
        Assert.Equal("gpt-5.5", factory.LastModelId);
    }

    [Fact]
    public async Task GetAsync_FallsBackToConfiguredModelWhenCatalogHardDeadlineExpires()
    {
        var factory = new RecordingKernelFactory();
        using var provider = new AgentChatCompletionProvider(
            new StubCatalog(new TimeoutException("catalog hard deadline")),
            new OpenAIOptions { ModelId = "gpt-5.5", ApiKey = "test" },
            factory,
            NullLogger<AgentChatCompletionProvider>.Instance);

        var result = await provider.GetAsync(
            new AgentModelRequest(AgentModelPurpose.Planning, 5_000, "TaskPlan"),
            [],
            CancellationToken.None);

        Assert.Equal("gpt-5.5", result.ModelId);
        Assert.Equal("catalog-unavailable-configured-fallback", result.SelectionReason);
        Assert.Equal("gpt-5.5", factory.LastModelId);
    }
    [Fact]
    public async Task GetPinnedAsync_RejectsNewModelAfterCacheLimitButReusesExistingModel()
    {
        var factory = new RecordingKernelFactory();
        using var provider = CreateProvider(factory, maximumCachedModelClients: 2);

        var first = await provider.GetPinnedAsync("model-a", "route-a", CancellationToken.None);
        await provider.GetPinnedAsync("model-b", "route-b", CancellationToken.None);
        var firstAgain = await provider.GetPinnedAsync("MODEL-A", "route-a-reused", CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetPinnedAsync("model-c", "route-c", CancellationToken.None));

        Assert.Contains("MaxCachedModelClients", exception.Message, StringComparison.Ordinal);
        Assert.Equal("model-a", first.ModelId);
        Assert.Equal("model-a", firstAgain.ModelId);
        Assert.Equal("route-a-reused", firstAgain.SelectionReason);
        Assert.Equal(2, factory.CallCount);
    }

    [Theory]
    [MemberData(nameof(InvalidPinnedValues))]
    public async Task GetPinnedAsync_RejectsInvalidIdentifiersBeforeCreatingTransport(
        string modelId,
        string selectionReason,
        Type expectedExceptionType)
    {
        var factory = new RecordingKernelFactory();
        using var provider = CreateProvider(factory, maximumCachedModelClients: 1);

        var exception = await Record.ExceptionAsync(() =>
            provider.GetPinnedAsync(modelId, selectionReason, CancellationToken.None));

        Assert.NotNull(exception);
        Assert.IsType(expectedExceptionType, exception);
        Assert.Equal(0, factory.CallCount);
    }

    public static TheoryData<string, string, Type> InvalidPinnedValues => new()
    {
        { new string('m', OpenAIOptions.MaximumModelIdCharacters + 1), "route", typeof(ArgumentOutOfRangeException) },
        { "model\u000Acontrol", "route", typeof(ArgumentException) },
        { "model", new string('r', OpenAIOptions.MaximumModelSelectionReasonCharacters + 1), typeof(ArgumentOutOfRangeException) },
        { "model", "route\u0000control", typeof(ArgumentException) }
    };

    [Fact]
    public async Task Dispose_ReleasesEveryCreatedTransportExactlyOnce_AndRejectsFurtherUse()
    {
        var factory = new RecordingKernelFactory();
        var provider = CreateProvider(factory, maximumCachedModelClients: 2);
        await provider.GetPinnedAsync("model-a", "route-a", CancellationToken.None);
        await provider.GetPinnedAsync("model-b", "route-b", CancellationToken.None);

        provider.Dispose();
        provider.Dispose();

        Assert.All(factory.TransportLifetimes, lifetime => Assert.Equal(1, lifetime.DisposeCount));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            provider.GetPinnedAsync("model-a", "route-a", CancellationToken.None));
    }

    [Fact]
    public async Task GetPinnedAsync_FactoryFailureDoesNotConsumeCacheCapacity()
    {
        var factory = new RecordingKernelFactory(failingModelId: "model-fails");
        using var provider = CreateProvider(factory, maximumCachedModelClients: 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetPinnedAsync("model-fails", "route-fails", CancellationToken.None));
        var recovered = await provider.GetPinnedAsync("model-ok", "route-ok", CancellationToken.None);

        Assert.Equal("model-ok", recovered.ModelId);
        Assert.Equal(2, factory.CallCount);
        Assert.Single(factory.TransportLifetimes);
    }

    [Fact]
    public async Task GetPinnedAsync_ConcurrentDistinctModelsCannotExceedCacheLimit()
    {
        var factory = new RecordingKernelFactory();
        using var provider = CreateProvider(factory, maximumCachedModelClients: 4);
        using var start = new ManualResetEventSlim();

        var attempts = Enumerable.Range(0, 32)
            .Select(index => Task.Run(async () =>
            {
                start.Wait();
                try
                {
                    await provider.GetPinnedAsync($"model-{index}", $"route-{index}", CancellationToken.None);
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }))
            .ToArray();

        start.Set();
        var results = await Task.WhenAll(attempts);

        Assert.Equal(4, results.Count(result => result));
        Assert.Equal(4, factory.CallCount);
        Assert.Equal(4, factory.TransportLifetimes.Count);
    }

    private static AgentChatCompletionProvider CreateProvider(
        RecordingKernelFactory factory,
        int maximumCachedModelClients) =>
        new(
            new StubCatalog(new HttpRequestException("catalog should not be used by pinned routing")),
            new OpenAIOptions
            {
                ModelId = "gpt-5.5",
                ApiKey = "test",
                MaxCachedModelClients = maximumCachedModelClients
            },
            factory,
            NullLogger<AgentChatCompletionProvider>.Instance);

    private sealed class RecordingSuccessHandler : HttpMessageHandler
    {
        private int _callCount;

        public Uri? LastRequestUri { get; private set; }
        public int CallCount => Volatile.Read(ref _callCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            LastRequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "id": "chatcmpl-test",
                      "object": "chat.completion",
                      "created": 0,
                      "model": "test-model",
                      "choices": [
                        {
                          "index": 0,
                          "message": { "role": "assistant", "content": "ok" },
                          "finish_reason": "stop"
                        }
                      ],
                      "usage": { "prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2 }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

    private sealed class MalformedSuccessHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{", Encoding.UTF8, "application/json")
            });
    }

    private sealed class RequestCaptureSuccessHandler : HttpMessageHandler
    {
        public byte[]? RequestBody { get; private set; }
        public long? DeclaredContentLength { get; private set; }
        public bool? TransferEncodingChunked { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Assert.NotNull(request.Content);
            DeclaredContentLength = request.Content.Headers.ContentLength;
            TransferEncodingChunked = request.Headers.TransferEncodingChunked;
            RequestBody = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "id": "chatcmpl-test",
                      "object": "chat.completion",
                      "created": 0,
                      "model": "test-model",
                      "choices": [
                        {
                          "index": 0,
                          "message": { "role": "assistant", "content": "ok" },
                          "finish_reason": "stop"
                        }
                      ],
                      "usage": { "prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2 }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }
    private sealed class RetryDetectingHandler(HttpStatusCode firstStatus) : HttpMessageHandler
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            if (call == 1)
            {
                var failure = new HttpResponseMessage(firstStatus)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"ambiguous provider failure\",\"type\":\"server_error\"}}",
                        Encoding.UTF8,
                        "application/json")
                };
                if (firstStatus == HttpStatusCode.TooManyRequests)
                    failure.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(failure);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "id": "chatcmpl-test",
                      "object": "chat.completion",
                      "created": 0,
                      "model": "test-model",
                      "choices": [
                        {
                          "index": 0,
                          "message": { "role": "assistant", "content": "ok" },
                          "finish_reason": "stop"
                        }
                      ],
                      "usage": { "prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2 }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

    private sealed class StubCatalog : IOpenAIModelCatalog
    {
        private readonly OpenAIModelCatalog? _catalog;
        private readonly Exception? _exception;

        public StubCatalog(OpenAIModelCatalog catalog) => _catalog = catalog;
        public StubCatalog(Exception exception) => _exception = exception;
        public int CallCount { get; private set; }

        public Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return _exception is not null
                ? Task.FromException<OpenAIModelCatalog>(_exception)
                : Task.FromResult(_catalog!);
        }
    }

    private sealed class RecordingKernelFactory(
        string? failingModelId = null,
        string? endpointFingerprint = null,
        string? transportFingerprint = null) : IAgentKernelFactory
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<TrackingDisposable> _transportLifetimes = new();
        private int _callCount;

        public string EndpointFingerprint { get; } = endpointFingerprint ??
            OpenAIEndpointPolicy.Resolve(null).EndpointFingerprint;
        public string TransportFingerprint { get; } = transportFingerprint ??
            OpenAITransportPolicy.Resolve(null, requireEgressProxy: false).TransportFingerprint;
        public int CallCount => Volatile.Read(ref _callCount);
        public string? LastModelId { get; private set; }
        public IReadOnlyList<TrackingDisposable> TransportLifetimes => _transportLifetimes.ToArray();

        public AgentKernelInstance Create(string modelId, string selectionReason)
        {
            Interlocked.Increment(ref _callCount);
            LastModelId = modelId;
            if (string.Equals(modelId, failingModelId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("simulated kernel factory failure");

            var lifetime = new TrackingDisposable();
            _transportLifetimes.Enqueue(lifetime);
            return new AgentKernelInstance(
                new AgentChatCompletionContext(
                    modelId,
                    selectionReason,
                    Kernel.CreateBuilder().Build(),
                    null!),
                lifetime);
        }
    }

    private sealed class TrackingDisposable : IDisposable
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }
}

