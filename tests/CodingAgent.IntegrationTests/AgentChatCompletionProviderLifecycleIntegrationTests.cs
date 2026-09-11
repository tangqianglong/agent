using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class AgentChatCompletionProviderLifecycleIntegrationTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    [InlineData(true, 3)]
    public async Task ActualSdkFactory_ClosedDuringConstructionCannotDispatchOrLeakLateHandler(bool close, int retries)
    {
        var options = new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1", ApiKey = "synthetic-lifecycle-key",
            ModelId = "gpt-5.5", JsonRetryCount = retries, RetryBaseDelayMilliseconds = 0
        };
        var catalog = new Catalog();
        var handlers = new ConcurrentQueue<CompletionHandler>();
        AgentChatCompletionProvider? provider = null;
        var factory = new AgentKernelFactory(options, NullLogger<OpenAICompatibilityHandler>.Instance, () =>
        {
            var handler = new CompletionHandler();
            handlers.Enqueue(handler);
            if (close) provider!.Dispose();
            return handler;
        });
        using var ownedProvider = new AgentChatCompletionProvider(catalog, options, factory,
            NullLogger<AgentChatCompletionProvider>.Instance);
        provider = ownedProvider;
        var budget = new AgentExecutionBudget();
        using var run = budget.BeginRun(Guid.NewGuid(), 4);
        var client = new SemanticKernelJsonClient(provider, options, new AgentOptions(), budget,
            NullLogger<SemanticKernelJsonClient>.Instance);
        try
        {
            Reply? reply = null;
            var error = await Record.ExceptionAsync(async () => reply = await client.CompleteAsync<Reply>(
                AgentModelPurpose.Coding, "Return JSON", "hello", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15)));
            if (close)
            {
                Assert.NotNull(error);
                Assert.Contains(Errors(error), exception => exception is ObjectDisposedException);
                Assert.Null(reply);
            }
            else
            {
                Assert.Null(error);
                Assert.Equal("ok", reply!.Value);
            }
            var handler = Assert.Single(handlers);
            Assert.Equal(close ? 0 : 1, handler.Calls);
            Assert.Equal(close ? 0 : 1, budget.GetCurrent()!.ConsumedLlmCalls);
            Assert.Equal(1, catalog.Calls);
            provider.Dispose();
            Assert.Equal(1, handler.DisposeCount);
        }
        finally
        {
            provider.Dispose();
            // Also clean the deliberately leaked in-memory fake on the original RED implementation.
            foreach (var handler in handlers)
                if (handler.DisposeCount == 0) handler.Dispose();
        }
        // Real provider, factory, SemanticKernel/OpenAI adapter; in-memory HttpMessageHandler only.
        // No network, model-provider, SQL, distributed revocation or durable-journal acceptance claim.
    }

    private static IEnumerable<Exception> Errors(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            yield return current;
    }
    private sealed record Reply(string Value);
    private sealed class Catalog : IOpenAIModelCatalog
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new OpenAIModelCatalog("https://provider.example/v1", "gpt-5.5", true,
                "gpt-5.6", true, "lifecycle", ["gpt-5.5", "gpt-5.6"], DateTimeOffset.UtcNow));
        }
    }
    private sealed class CompletionHandler : HttpMessageHandler
    {
        private int _calls, _disposed;
        public int Calls => Volatile.Read(ref _calls);
        public int DisposeCount => Volatile.Read(ref _disposed);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var model = document.RootElement.GetProperty("model").GetString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    id = "chatcmpl-lifecycle", @object = "chat.completion", created = 0, model,
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = "{\"value\":\"ok\"}" }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 }
                }), Encoding.UTF8, "application/json")
            };
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Interlocked.Increment(ref _disposed);
            base.Dispose(disposing);
        }
    }
}
