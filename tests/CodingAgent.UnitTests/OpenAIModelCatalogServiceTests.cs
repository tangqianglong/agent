using System.Net;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelCatalogServiceTests
{
    [Fact]
    public async Task GetModelsAsync_UsesBearerToken_NormalizesModels_AndCachesResult()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"data":[{"id":"gpt-5.5"},{"id":" gpt-5.3-codex "},{"id":"GPT-5.5"},{"id":""}]}""",
                Encoding.UTF8,
                "application/json")
        });
        var options = new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1",
            ApiKey = "test-secret",
            ModelId = "gpt-5.5",
            ModelCatalogCacheSeconds = 300
        };
        using var service = new OpenAIModelCatalogService(
            options,
            handler,
            NullLogger<OpenAIModelCatalogService>.Instance);

        var first = await service.GetModelsAsync(CancellationToken.None);
        var second = await service.GetModelsAsync(CancellationToken.None);

        Assert.Equal("https://provider.example/v1", first.Endpoint);
        Assert.Equal("gpt-5.5", first.ConfiguredModelId);
        Assert.True(first.ConfiguredModelAvailable);
        Assert.Equal("gpt-5.5", first.SelectedModelId);
        Assert.True(first.SelectedModelAvailable);
        Assert.Equal("highest-version-gpt-model", first.SelectionReason);
        Assert.Equal("gpt-5.5", first.RoleSelections["Planning"]);
        Assert.Equal("gpt-5.5", first.RoleSelections["Coding"]);
        Assert.Equal("gpt-5.5", first.RoleSelections["Reviewing"]);
        Assert.Equal(["gpt-5.3-codex", "gpt-5.5"], first.Models);
        Assert.Same(first, second);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal("https://provider.example/v1/models", handler.LastRequestUri?.ToString());
        Assert.Equal("Bearer", handler.LastAuthorizationScheme);
        Assert.Equal("test-secret", handler.LastAuthorizationParameter);
    }

    [Fact]
    public void Constructor_RejectsInsecureRemoteEndpointBeforeSendingRequest()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("must not be called"));
        var options = new OpenAIOptions
        {
            Endpoint = "http://provider.example/v1",
            ApiKey = "test-secret",
            ModelId = "gpt-5.5"
        };

        Assert.Throws<InvalidOperationException>(() => new OpenAIModelCatalogService(
            options,
            handler,
            NullLogger<OpenAIModelCatalogService>.Instance));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task GetModelsAsync_UsesFrozenEndpointAfterOptionsMutation()
    {
        var handler = new RecordingHandler(_ => SuccessfulCatalogResponse());
        var options = new OpenAIOptions
        {
            Endpoint = "https://provider-a.example/v1/TenantA/",
            ApiKey = "test-secret",
            ModelId = "gpt-5.5"
        };
        var endpoint = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        using var service = new OpenAIModelCatalogService(
            options,
            endpoint,
            handler,
            NullLogger<OpenAIModelCatalogService>.Instance);

        options.Endpoint = "https://provider-b.example/v1/tenanta";
        var result = await service.GetModelsAsync(CancellationToken.None);

        Assert.Equal("https://provider-a.example/v1/TenantA", result.Endpoint);
        Assert.Equal("https://provider-a.example/v1/TenantA/models", handler.LastRequestUri?.ToString());
    }

    [Fact]
    public async Task GetModelsAsync_RejectsOversizedResponse()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string('x', 2_000), Encoding.UTF8, "application/json")
        });
        var options = new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1",
            ApiKey = "test-secret",
            ModelId = "gpt-5.5",
            MaxResponseCharacters = 1_024
        };
        using var service = new OpenAIModelCatalogService(
            options,
            handler,
            NullLogger<OpenAIModelCatalogService>.Instance);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => service.GetModelsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetModelsAsync_AcceptsCatalogAtSemanticEntryLimit()
    {
        var modelIds = new[] { "gpt-5.5" }
            .Concat(Enumerable.Range(1, OpenAIOptions.MaximumModelCatalogEntries - 1)
                .Select(index => $"model-{index:D4}"))
            .ToArray();
        var handler = new RecordingHandler(_ => CatalogResponse(modelIds));
        using var service = CreateService(handler, modelId: modelIds[0]);

        var result = await service.GetModelsAsync(CancellationToken.None);

        Assert.Equal(OpenAIOptions.MaximumModelCatalogEntries, result.Models.Count);
        Assert.Contains(modelIds[0], result.Models, StringComparer.Ordinal);
        Assert.Contains(modelIds[^1], result.Models, StringComparer.Ordinal);
    }

    [Fact]
    public async Task GetModelsAsync_RejectsCatalogAboveSemanticEntryLimit()
    {
        var modelIds = Enumerable.Range(0, OpenAIOptions.MaximumModelCatalogEntries + 1)
            .Select(index => $"model-{index:D4}")
            .ToArray();
        var handler = new RecordingHandler(_ => CatalogResponse(modelIds));
        using var service = CreateService(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.GetModelsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetModelsAsync_RejectsModelIdAboveCharacterLimit()
    {
        var handler = new RecordingHandler(_ => CatalogResponse(
            new string('m', OpenAIOptions.MaximumModelIdCharacters + 1)));
        using var service = CreateService(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.GetModelsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetModelsAsync_RejectsModelIdContainingControlCharacter()
    {
        var handler = new RecordingHandler(_ => CatalogResponse("model\u000Acontrol"));
        using var service = CreateService(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.GetModelsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetModelsAsync_RejectsDuplicateJsonProperties()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"data\":[{\"id\":\"model-a\"}],\"data\":[{\"id\":\"model-b\"}]}",
                Encoding.UTF8,
                "application/json")
        });
        using var service = CreateService(handler);

        await Assert.ThrowsAsync<JsonException>(() =>
            service.GetModelsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetModelsAsync_RejectsJsonAboveMaximumDepth()
    {
        var nested = "{}";
        for (var depth = 0; depth < 16; depth++)
            nested = $"{{\"nested\":{nested}}}";
        var payload = $"{{\"metadata\":{nested},\"data\":[]}}";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        });
        using var service = CreateService(handler);

        await Assert.ThrowsAsync<JsonException>(() =>
            service.GetModelsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetModelsAsync_SynchronouslyBlockingRefresh_HardDeadlineBoundsCallersAndRemainsSingleFlight()
    {
        using var releaseHandler = new ManualResetEventSlim();
        var handler = new SynchronouslyBlockingHandler(releaseHandler);
        var options = new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1",
            ApiKey = "test-secret",
            ModelId = "gpt-5.5"
        };
        using var service = new OpenAIModelCatalogService(
            options,
            handler,
            NullLogger<OpenAIModelCatalogService>.Instance,
            requestTimeout: TimeSpan.FromMilliseconds(150),
            cancellationGrace: TimeSpan.FromMilliseconds(50));

        try
        {
            var first = service.GetModelsAsync(CancellationToken.None);
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.ThrowsAsync<TimeoutException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, handler.CallCount);

            var second = service.GetModelsAsync(CancellationToken.None);
            await Assert.ThrowsAsync<TimeoutException>(() => second.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Equal(1, handler.CallCount);

            releaseHandler.Set();
            OpenAIModelCatalog? recovered = null;
            var recoveryDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (recovered is null)
            {
                try
                {
                    recovered = await service.GetModelsAsync(CancellationToken.None);
                }
                catch (TimeoutException) when (DateTimeOffset.UtcNow < recoveryDeadline)
                {
                    await Task.Delay(10);
                }
            }

            Assert.Equal("gpt-5.5", recovered.SelectedModelId);
            Assert.InRange(handler.CallCount, 1, 2);
        }
        finally
        {
            releaseHandler.Set();
        }
    }

    [Fact]
    public async Task GetModelsAsync_CallerCancellationLeavesSharedPhysicalRefreshAvailableToOtherCallers()
    {
        var response = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncRecordingHandler((_, _) => response.Task);
        var options = new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1",
            ApiKey = "test-secret",
            ModelId = "gpt-5.5"
        };
        using var service = new OpenAIModelCatalogService(
            options,
            handler,
            NullLogger<OpenAIModelCatalogService>.Instance,
            requestTimeout: TimeSpan.FromSeconds(5),
            cancellationGrace: TimeSpan.FromMilliseconds(50));
        using var cancellation = new CancellationTokenSource();

        var cancelledCaller = service.GetModelsAsync(cancellation.Token);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelledCaller.WaitAsync(TimeSpan.FromSeconds(5)));

        var survivingCaller = service.GetModelsAsync(CancellationToken.None);
        Assert.Equal(1, handler.CallCount);
        response.TrySetResult(SuccessfulCatalogResponse());

        var result = await survivingCaller.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("gpt-5.5", result.SelectedModelId);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task GetModelsAsync_ThrowingLoggerCannotTurnPublishedCacheIntoFailure()
    {
        var handler = new RecordingHandler(_ => SuccessfulCatalogResponse());
        var options = new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1",
            ApiKey = "test-secret",
            ModelId = "gpt-5.5",
            ModelCatalogCacheSeconds = 300
        };
        using var service = new OpenAIModelCatalogService(
            options,
            handler,
            new ThrowingLogger<OpenAIModelCatalogService>());

        var first = await service.GetModelsAsync(CancellationToken.None);
        var cached = await service.GetModelsAsync(CancellationToken.None);

        Assert.Equal("gpt-5.5", first.SelectedModelId);
        Assert.Same(first, cached);
        Assert.Equal(1, handler.CallCount);
    }

    private static OpenAIModelCatalogService CreateService(
        HttpMessageHandler handler,
        string modelId = "gpt-5.5") =>
        new(
            new OpenAIOptions
            {
                Endpoint = "https://provider.example/v1",
                ApiKey = "test-secret",
                ModelId = modelId
            },
            handler,
            NullLogger<OpenAIModelCatalogService>.Instance);

    private static HttpResponseMessage CatalogResponse(params string[] modelIds) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(new
            {
                data = modelIds.Select(id => new { id }).ToArray()
            }),
            Encoding.UTF8,
            "application/json")
    };

    private static HttpResponseMessage SuccessfulCatalogResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            """{"data":[{"id":"gpt-5.5"}]}""",
            Encoding.UTF8,
            "application/json")
    };

    private sealed class ThrowingLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("simulated logging provider failure");
    }

    private sealed class SynchronouslyBlockingHandler(ManualResetEventSlim release) : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            Entered.TrySetResult();
            release.Wait();
            return Task.FromResult(SuccessfulCatalogResponse());
        }
    }

    private sealed class AsyncRecordingHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responseFactory)
        : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            Entered.TrySetResult();
            return responseFactory(request, cancellationToken);
        }
    }
    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public Uri? LastRequestUri { get; private set; }
        public string? LastAuthorizationScheme { get; private set; }
        public string? LastAuthorizationParameter { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequestUri = request.RequestUri;
            LastAuthorizationScheme = request.Headers.Authorization?.Scheme;
            LastAuthorizationParameter = request.Headers.Authorization?.Parameter;
            return Task.FromResult(responseFactory(request));
        }
    }
}
