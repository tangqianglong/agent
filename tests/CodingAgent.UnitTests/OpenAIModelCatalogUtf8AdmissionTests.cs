using System.Net;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelCatalogUtf8AdmissionTests
{
    private const string Valid = """{"data":[{"id":"gpt-5.5"}]}""";
    private const string Canary = "UTF8-WIRE-CANARY";
    private const string Failure = "The model endpoint response must be valid UTF-8.";

    public static IEnumerable<object[]> InvalidWireCases()
    {
        foreach (var hex in new[] { "80", "C0AF", "E080AF", "EDA080", "F08080AF", "F4908080", "FF", "E282" })
        foreach (var bom in new[] { false, true })
        foreach (var chunk in new[] { 1, 4096 })
            yield return [hex, bom, chunk];
    }

    [Theory]
    [MemberData(nameof(InvalidWireCases))]
    public async Task InvalidBytes_CannotBecomeReplacementModelEvidence(string hex, bool bom, int chunk)
    {
        var payload = Join(Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"gpt-5.5\"},{\"id\":\"model-"),
            Convert.FromHexString(hex), Encoding.UTF8.GetBytes("\"}],\"note\":\"" + Canary + "\"}"));
        var stream = new ChunkStream(WithBom(payload, bom), chunk);
        var handler = new Handler(_ => Task.FromResult(Response(stream)));
        using var catalog = Create(handler);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Get(catalog));
        AssertFailure(error);
        Assert.True(stream.Disposed);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidIgnoredMetadata_IsRejectedEvenAfterValidCatalogAndReadBoundary(bool eof)
    {
        var prefix = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"gpt-5.5\"}],\"ignored\":\"" +
            new string('x', 1100) + Canary);
        var payload = Join(prefix, [0xe2, 0x82], eof ? [] : Encoding.UTF8.GetBytes("\"}"));
        using var catalog = Create(new Handler(_ => Task.FromResult(Response(new ChunkStream(payload, 7)))));
        AssertFailure(await Assert.ThrowsAsync<InvalidDataException>(() => Get(catalog)));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 4096)]
    [InlineData(1, 1)]
    [InlineData(1, 4096)]
    [InlineData(2, 1)]
    [InlineData(2, 4096)]
    [InlineData(3, 1)]
    [InlineData(3, 4096)]
    public async Task AlternateBom_CannotSwitchAwayFromUtf8(int codec, int chunk)
    {
        Encoding encoding = codec switch
        {
            0 => new UnicodeEncoding(false, true, true),
            1 => new UnicodeEncoding(true, true, true),
            2 => new UTF32Encoding(false, true, true),
            _ => new UTF32Encoding(true, true, true)
        };
        var stream = new ChunkStream(Join(encoding.GetPreamble(), encoding.GetBytes(Valid)), chunk);
        using var catalog = Create(new Handler(_ => Task.FromResult(Response(stream))));
        AssertFailure(await Assert.ThrowsAsync<InvalidDataException>(() => Get(catalog)));
        Assert.True(stream.Disposed);
    }

    public static IEnumerable<object[]> HealthyWireCases()
    {
        foreach (var suffix in new[] { "ascii", "模型", "\U0001F9EA", "\uFFFD" })
        foreach (var bom in new[] { false, true })
        foreach (var chunk in new[] { 1, 4096 })
            yield return [suffix, bom, chunk];
    }

    [Theory]
    [MemberData(nameof(HealthyWireCases))]
    public async Task ValidUtf8_PreservesExactScalarsAndCache(string suffix, bool bom, int chunk)
    {
        var model = "model-" + suffix;
        var payload = Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"gpt-5.5\"},{\"id\":\"" + model + "\"}]}");
        var stream = new ChunkStream(WithBom(payload, bom), chunk);
        var handler = new Handler(_ => Task.FromResult(Response(stream)));
        using var catalog = Create(handler);
        var result = await Get(catalog);
        Assert.Equal(2, result.Models.Count);
        Assert.Contains(model, result.Models, StringComparer.Ordinal);
        Assert.True(result.ConfiguredModelAvailable);
        Assert.Same(result, await Get(catalog));
        Assert.Equal(1, handler.Calls);
        Assert.True(stream.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidUtf8_KeepsExactCharacterBudget(bool oversized)
    {
        var options = Options();
        options.MaxResponseCharacters = 1024;
        // Whitespace is JSON data for the reader's character budget, even with a BOM.
        var payload = WithBom(Encoding.UTF8.GetBytes(Valid.PadRight(1024 + (oversized ? 1 : 0))), true);
        using var catalog = Create(new Handler(_ => Task.FromResult(Response(new ChunkStream(payload, 7)))), options);
        if (oversized)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => Get(catalog));
            Assert.Equal("The model endpoint response exceeded 1024 characters.", error.Message);
        }
        else
            Assert.Equal(["gpt-5.5"], (await Get(catalog)).Models);
    }

    [Fact]
    public async Task RejectedBytes_DoNotPublishCacheAndNextSettledRefreshRecovers()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var handler = new Handler(call => Task.FromResult(Response(new ChunkStream(
            call == 1 ? InvalidMetadata() : Encoding.UTF8.GetBytes(Valid), 1))));
        using var catalog = Create(handler);
        AssertFailure(await Assert.ThrowsAsync<InvalidDataException>(() => catalog.GetModelsAsync(guard.Token)));
        OpenAIModelCatalog recovered;
        while (true)
        {
            try { recovered = await catalog.GetModelsAsync(guard.Token); break; }
            catch (InvalidDataException) { await Task.Delay(1, guard.Token); }
        }
        Assert.Equal(["gpt-5.5"], recovered.Models);
        Assert.Same(recovered, await catalog.GetModelsAsync(guard.Token));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ConcurrentWaiters_ObserveOneRejectedPhysicalResponse()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async _ =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(guard.Token);
            return Response(new ChunkStream(InvalidMetadata(), 1));
        });
        using var catalog = Create(handler);
        var first = catalog.GetModelsAsync(guard.Token);
        Task<OpenAIModelCatalog>[] calls = [first];
        try
        {
            await entered.Task.WaitAsync(guard.Token);
            calls = [first, .. Enumerable.Range(0, 11).Select(_ => catalog.GetModelsAsync(guard.Token))];
            Assert.Equal(1, handler.Calls);
            release.TrySetResult();
            foreach (var call in calls)
                AssertFailure(await Assert.ThrowsAsync<InvalidDataException>(() => call));
            Assert.Equal(1, handler.Calls);
        }
        finally
        {
            release.TrySetResult();
            foreach (var call in calls)
            {
                try { await call.WaitAsync(guard.Token); }
                catch (Exception) when (call.IsCompleted) { }
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ActualProvider_UsesOnlyExistingConfiguredFallbackPolicy(int policy)
    {
        var options = Options();
        if (policy == 1) options.ModelId = string.Empty;
        using var catalog = Create(new Handler(_ => Task.FromResult(Response(new ChunkStream(InvalidMetadata(), 1)))), options);
        var factory = new RecordingFactory(options);
        using var provider = new AgentChatCompletionProvider(catalog, options, factory,
            NullLogger<AgentChatCompletionProvider>.Instance);
        var request = new AgentModelRequest(AgentModelPurpose.Coding, 10, "Utf8Admission");
        var call = provider.GetAsync(request, policy == 2 ? ["GPT-5.5"] : [], CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        if (policy == 0)
        {
            var result = await call;
            Assert.Equal("gpt-5.5", result.ModelId);
            Assert.Equal("catalog-unavailable-configured-fallback", result.SelectionReason);
            Assert.Equal(1, factory.Calls);
        }
        else
        {
            if (policy == 1) AssertFailure(await Assert.ThrowsAsync<InvalidDataException>(() => call));
            else await Assert.ThrowsAsync<InvalidOperationException>(() => call);
            Assert.Equal(0, factory.Calls);
        }
    }

    [Fact]
    public async Task PrecanceledCaller_IsRejectedBeforeWireReadWithOriginalToken()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var handler = new Handler(_ => throw new InvalidOperationException("must not dispatch"));
        using var catalog = Create(handler);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.GetModelsAsync(caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(0, handler.Calls);
    }

    private static void AssertFailure(InvalidDataException error)
    {
        Assert.Equal(Failure, error.Message);
        Assert.Null(error.InnerException);
        Assert.Empty(error.Data);
        Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
    }

    private static OpenAIOptions Options() => new()
    {
        Endpoint = "https://provider.invalid/v1", ApiKey = "synthetic-unusable-utf8-key",
        ModelId = "gpt-5.5", ModelCatalogCacheSeconds = 300
    };

    private static OpenAIModelCatalogService Create(HttpMessageHandler handler, OpenAIOptions? options = null) =>
        new(options ?? Options(), handler, NullLogger<OpenAIModelCatalogService>.Instance);

    private static Task<OpenAIModelCatalog> Get(OpenAIModelCatalogService catalog) =>
        catalog.GetModelsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

    private static byte[] InvalidMetadata() => Join(
        Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"gpt-5.5\"}],\"ignored\":\"" + Canary), [0xff],
        Encoding.UTF8.GetBytes("\"}"));

    private static byte[] WithBom(byte[] payload, bool bom) => bom ? Join([0xef, 0xbb, 0xbf], payload) : payload;
    private static byte[] Join(params byte[][] parts) => parts.SelectMany(part => part).ToArray();

    private static HttpResponseMessage Response(Stream stream) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(stream)
    };

    private sealed class Handler(Func<int, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(Interlocked.Increment(ref _calls));
    }

    private sealed class ChunkStream(byte[] bytes, int chunk) : MemoryStream(bytes, writable: false)
    {
        public bool Disposed { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }

    private sealed class RecordingFactory(OpenAIOptions options) : IAgentKernelFactory
    {
        public int Calls { get; private set; }
        public string EndpointFingerprint => OpenAIEndpointPolicy.Resolve(options.Endpoint).EndpointFingerprint;
        public string TransportFingerprint => OpenAITransportPolicy.Resolve(null, false).TransportFingerprint;
        public AgentKernelInstance Create(string modelId, string selectionReason)
        {
            Calls++;
            return new AgentKernelInstance(new AgentChatCompletionContext(modelId, selectionReason,
                Kernel.CreateBuilder().Build(), null!), new Lifetime());
        }
        private sealed class Lifetime : IDisposable { public void Dispose() { } }
    }
}
