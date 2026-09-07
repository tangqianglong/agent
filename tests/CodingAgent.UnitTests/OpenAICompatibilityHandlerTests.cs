using System.Collections.Concurrent;
using System.Net;
using System.Text;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging;

namespace CodingAgent.UnitTests;

public sealed class OpenAICompatibilityHandlerTests
{
    [Fact]
    public async Task SendAsync_LogsOnlySanitizedUriAndStatusWithoutSecrets()
    {
        const string userSecret = "uri-user-secret";
        const string passwordSecret = "uri-password-secret";
        const string querySecret = "query-api-key-secret";
        const string fragmentSecret = "fragment-secret";
        const string headerSecret = "header-token-secret";
        const string promptSecret = "prompt-body-secret";
        const string sourceSecret = "source-body-secret";
        const string responseSecret = "provider-error-secret";

        var logger = new CapturingLogger<OpenAICompatibilityHandler>();
        using var expectedResponse = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                $$"""{"error":"{{responseSecret}}","prompt":"{{promptSecret}}","source":"{{sourceSecret}}"}""",
                Encoding.UTF8,
                "application/json")
        };
        var innerHandler = new RecordingHandler(_ => expectedResponse);
        using var handler = new OpenAICompatibilityHandler(innerHandler, logger);
        using var invoker = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://{userSecret}:{passwordSecret}@gateway.example:8443/v1/chat/completions?api_key={querySecret}#{fragmentSecret}")
        {
            Content = new StringContent(
                $$"""{"api_key":"{{querySecret}}","prompt":"{{promptSecret}}","source":"{{sourceSecret}}"}""",
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {headerSecret}");
        request.Headers.TryAddWithoutValidation("Proxy-Authorization", $"Basic {headerSecret}");
        request.Headers.TryAddWithoutValidation("Cookie", $"session={headerSecret}");
        request.Headers.TryAddWithoutValidation("Baggage", $"secret={headerSecret}");
        request.Headers.TryAddWithoutValidation("X-Gateway-Key", headerSecret);

        var response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Same(expectedResponse, response);
        Assert.Equal(1, innerHandler.CallCount);

        var logs = string.Join(Environment.NewLine, logger.Messages);
        Assert.Contains("POST https://gateway.example:8443/v1/chat/completions", logs, StringComparison.Ordinal);
        Assert.Contains("HTTP 400", logs, StringComparison.Ordinal);
        Assert.DoesNotContain(userSecret, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(passwordSecret, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(querySecret, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(fragmentSecret, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(headerSecret, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(promptSecret, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(sourceSecret, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(responseSecret, logs, StringComparison.Ordinal);
        Assert.DoesNotContain("?", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("#", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("@", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("api_key", logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("prompt", logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("source", logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Authorization", logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Cookie", logs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Baggage", logs, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task SendAsync_ThrowingLoggerDoesNotChangeHttpResult(HttpStatusCode statusCode)
    {
        using var expectedResponse = new HttpResponseMessage(statusCode);
        var innerHandler = new RecordingHandler(_ => expectedResponse);
        using var handler = new OpenAICompatibilityHandler(
            innerHandler,
            new ThrowingLogger<OpenAICompatibilityHandler>());
        using var invoker = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://gateway.example/v1/chat/completions?secret=must-not-be-formatted");

        var response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Same(expectedResponse, response);
        Assert.Equal(1, innerHandler.CallCount);
    }

    [Fact]
    public async Task SendAsync_NonReplayableRequestAndUnreadableErrorContentAreNotConsumedForDiagnostics()
    {
        var requestContent = new SingleUseContent("provider-request-body");
        var responseContent = new ThrowingContent();
        using var expectedResponse = new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = responseContent
        };
        var innerHandler = new ReadingHandler(expectedResponse, requestContent);
        using var handler = new OpenAICompatibilityHandler(
            innerHandler,
            new CapturingLogger<OpenAICompatibilityHandler>());
        using var invoker = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://gateway.example/v1/chat/completions")
        {
            Content = requestContent
        };

        var response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Same(expectedResponse, response);
        Assert.Equal("provider-request-body", innerHandler.RequestBody);
        Assert.Equal(1, requestContent.SerializationCount);
        Assert.Equal(0, responseContent.SerializationCount);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue(formatter(state, exception));
    }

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

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(responseFactory(request));
        }
    }

    private sealed class ReadingHandler(
        HttpResponseMessage response,
        SingleUseContent expectedContent) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var content = Assert.IsType<SingleUseContent>(request.Content);
            Assert.Same(expectedContent, content);
            Assert.Equal(0, expectedContent.SerializationCount);

            await using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            RequestBody = Encoding.UTF8.GetString(buffer.ToArray());
            return response;
        }
    }

    private sealed class SingleUseContent(string value) : HttpContent
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(value);
        private int _serializationCount;

        public int SerializationCount => Volatile.Read(ref _serializationCount);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context)
        {
            if (Interlocked.Increment(ref _serializationCount) != 1)
                throw new InvalidOperationException("Content cannot be replayed.");

            await stream.WriteAsync(_bytes);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class ThrowingContent : HttpContent
    {
        private int _serializationCount;

        public int SerializationCount => Volatile.Read(ref _serializationCount);

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context)
        {
            Interlocked.Increment(ref _serializationCount);
            throw new InvalidOperationException("Response content is not readable for diagnostics.");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}

