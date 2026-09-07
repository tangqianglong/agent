using System.Net;
using System.Text;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using CodingAgent.Infrastructure.Security;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;

namespace CodingAgent.UnitTests;

public sealed class AzureKeyVaultCredentialResponseBoundaryTests
{
    private const int MaximumBytes = 64 * 1024;

    [Theory]
    [InlineData(200, false)]
    [InlineData(200, true)]
    [InlineData(400, false)]
    [InlineData(400, true)]
    [InlineData(429, false)]
    [InlineData(429, true)]
    [InlineData(503, false)]
    [InlineData(503, true)]
    public async Task RealWorkloadIdentityNeverBuffersOversizedServiceResponse(int status, bool declaredLength)
    {
        using var fixture = new Fixture(status, MaximumBytes * 4, declaredLength);
        var error = await Record.ExceptionAsync(() => fixture.Credential.GetTokenAsync(
            new TokenRequestContext(["https://vault.azure.net/.default"]), CancellationToken.None).AsTask());
        Assert.True(fixture.Requests > 0);
        Assert.True(fixture.BytesRead <= (declaredLength ? 0 : MaximumBytes + 1), $"SDK consumed {fixture.BytesRead} response bytes.");
        Assert.NotNull(error);
        Assert.Contains("Azure credential response exceeded its byte limit.", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, fixture.Requests);
        Assert.True(fixture.StreamDisposals > 0);
        Assert.DoesNotContain("provider-body-secret", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealWorkloadIdentityAcceptsExactLimitSuccess(bool declaredLength)
    {
        using var fixture = new Fixture(200, MaximumBytes, declaredLength);
        var token = await fixture.Credential.GetTokenAsync(
            new TokenRequestContext(["https://vault.azure.net/.default"]), CancellationToken.None);
        Assert.Equal("test-only-token", token.Token);
        Assert.Equal(MaximumBytes, fixture.BytesRead);
        Assert.Equal(1, fixture.Requests);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(200, true)]
    [InlineData(400, false)]
    [InlineData(400, true)]
    [InlineData(429, false)]
    [InlineData(429, true)]
    [InlineData(503, false)]
    [InlineData(503, true)]
    public void SynchronousRealCredentialAlsoBoundsEveryStatus(int status, bool declaredLength)
    {
        using var fixture = new Fixture(status, MaximumBytes * 4, declaredLength);
        var error = Record.Exception(() => fixture.Credential.GetToken(
            new TokenRequestContext(["https://vault.azure.net/.default"]), CancellationToken.None));
        Assert.NotNull(error);
        Assert.True(fixture.BytesRead <= (declaredLength ? 0 : MaximumBytes + 1));
        Assert.Contains(BoundedAzureCredentialTransport.LimitMessage, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, fixture.Requests);
        Assert.True(fixture.StreamDisposals > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SynchronousRealCredentialAcceptsExactLimit(bool declaredLength)
    {
        using var fixture = new Fixture(200, MaximumBytes, declaredLength);
        var token = fixture.Credential.GetToken(new TokenRequestContext(["https://vault.azure.net/.default"]), CancellationToken.None);
        Assert.Equal("test-only-token", token.Token);
        Assert.Equal(MaximumBytes, fixture.BytesRead);
        Assert.Equal(1, fixture.Requests);
    }

    [Theory]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(504, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(409, false)]
    [InlineData(501, false)]
    public async Task BoundedCredentialRetainsTypedTransientAndPermanentClassification(int status, bool transient)
    {
        using var fixture = new Fixture(status, 256, true);
        using var signer = fixture.CreateSigner();
        var error = await Record.ExceptionAsync(() => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());
        if (transient) Assert.IsType<DeveloperReceiptAuthenticationProviderUnavailableException>(error);
        else Assert.IsType<InvalidOperationException>(error);
        Assert.Null(error!.InnerException);
        Assert.DoesNotContain("provider-body-secret", error.ToString(), StringComparison.Ordinal);
        Assert.InRange(fixture.Requests, 1, 2); // MSAL may independently retry a 5xx once.
        Assert.Equal(fixture.Requests * 256, fixture.BytesRead);
    }

    [Theory]
    [InlineData(false, "read")]
    [InlineData(true, "read")]
    [InlineData(false, "eof")]
    [InlineData(true, "eof")]
    [InlineData(false, "dispose")]
    [InlineData(true, "dispose")]
    public async Task CancellationAfterUncooperativeReadOrSettlementNeverPublishesResponse(bool sync, string phase)
    {
        using var cancellation = new CancellationTokenSource();
        var disposals = 0;
        var stream = new CountedStream(new byte[128], count =>
        {
            if ((phase == "read" && count > 0) || (phase == "eof" && count == 0)) cancellation.Cancel();
        }, () => { disposals++; if (phase == "dispose") cancellation.Cancel(); });
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        var published = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendPipelineAsync(sync, response, cancellation.Token, _ => published = true));
        Assert.False(published);
        Assert.Equal(1, disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundedResponsePreservesHeadersBytesAndSettlesOwnedStreams(bool sync)
    {
        var disposals = 0;
        var expected = Encoding.UTF8.GetBytes("local-response-body");
        var stream = new CountedStream(expected, _ => { }, () => disposals++);
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StreamContent(stream) };
        response.Headers.RetryAfter = new(TimeSpan.FromSeconds(60));
        response.Headers.Date = DeveloperReceiptAuthenticationTestFixture.NowUtc;
        response.Headers.TryAddWithoutValidation("x-ms-request-id", "test-request-id");
        Stream? bounded = null;
        await SendPipelineAsync(sync, response, CancellationToken.None, message =>
        {
            Assert.Equal(429, message.Response.Status);
            Assert.Equal(1, disposals); // Network body is settled before publication.
            Assert.True(message.Response.Headers.TryGetValue("Retry-After", out var retryAfter));
            Assert.Equal("60", retryAfter);
            Assert.True(message.Response.Headers.TryGetValue("x-ms-request-id", out var requestId));
            Assert.Equal("test-request-id", requestId);
            bounded = message.Response.ContentStream!;
            Assert.True(bounded.CanRead);
            using var copy = new MemoryStream();
            bounded.CopyTo(copy);
            Assert.Equal(expected, copy.ToArray());
        });
        Assert.NotNull(bounded);
        Assert.False(bounded.CanRead); // Actual Azure transport response owns the replacement stream.
        Assert.Equal(1, disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtractedResponseStreamRemainsReadableUntilCallerDisposes(bool sync)
    {
        var disposals = 0;
        var expected = Encoding.UTF8.GetBytes("local-extracted-body");
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StreamContent(new CountedStream(expected, _ => { }, () => disposals++)) };
        Stream? extracted = null;
        await SendPipelineAsync(sync, response, CancellationToken.None, message =>
        {
            extracted = message.ExtractResponseContent();
            Assert.Equal(1, disposals);
        });
        Assert.NotNull(extracted);
        using (extracted)
        {
            Assert.True(extracted.CanRead);
            using var copy = new MemoryStream();
            await extracted.CopyToAsync(copy);
            Assert.Equal(expected, copy.ToArray());
        }
        Assert.False(extracted.CanRead);
        Assert.Equal(1, disposals);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FragmentedOrDishonestLengthCannotExceedOneByteOverflowProbe(bool sync, bool dishonestLength)
    {
        var consumed = 0;
        var disposals = 0;
        var stream = new CountedStream(new byte[MaximumBytes * 4], count => consumed += count, () => disposals++, chunkSize: 7);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        if (dishonestLength) response.Content.Headers.ContentLength = 1;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SendPipelineAsync(sync, response, CancellationToken.None, _ => Assert.Fail("Oversized response published.")));
        Assert.Equal(BoundedAzureCredentialTransport.LimitMessage, error.Message);
        Assert.Equal(MaximumBytes + 1, consumed);
        Assert.Equal(1, disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadFailureIsPreservedEvenWhenCleanupThrows(bool sync)
    {
        var original = new InvalidOperationException("test-read-failure");
        var disposals = 0;
        var stream = new CountedStream(new byte[128], _ => throw original,
            () => { disposals++; throw new InvalidOperationException("test-cleanup-failure"); });
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        var error = await Record.ExceptionAsync(() => SendPipelineAsync(sync, response, CancellationToken.None, _ => Assert.Fail("Failed response published.")));
        Assert.Same(original, error);
        Assert.Equal(1, disposals);
    }

    private static async Task SendPipelineAsync(bool sync, HttpResponseMessage response, CancellationToken token, Action<HttpMessage> inspect)
    {
        using var client = new HttpClient(new Handler(() => response));
        var options = new ProbeOptions { Transport = CreateTransport(client) };
        options.Retry.MaxRetries = 0;
        var pipeline = HttpPipelineBuilder.Build(options);
        using var message = pipeline.CreateMessage();
        message.BufferResponse = false;
        message.Request.Method = RequestMethod.Get;
        message.Request.Uri.Reset(new Uri("https://login.microsoftonline.com/test-only"));
        if (sync) pipeline.Send(message, token);
        else await pipeline.SendAsync(message, token);
        inspect(message);
    }

    private sealed class ProbeOptions : ClientOptions { }

    // Exercise the exact transport factory used by the production WorkloadIdentityCredential.
    private static HttpPipelineTransport CreateTransport(HttpClient client) => AzureKeyVaultRestDigestSigner.CreateCredentialTransport(client);

    private sealed class Fixture : IDisposable
    {
        private readonly DeveloperReceiptAuthenticationTestFixture _files = new();
        private readonly HttpClient _client;
        internal int Requests { get; private set; }
        internal long BytesRead { get; private set; }
        internal int StreamDisposals { get; private set; }
        internal WorkloadIdentityCredential Credential { get; }
        private readonly DeveloperReceiptAuthenticationOptions _options;
        internal AzureKeyVaultRestDigestSigner CreateSigner() => new(_options, Credential, _client);
        internal Fixture(int status, int bytes, bool declaredLength)
        {
            var key = _files.CreateKey("credential-response-bounds");
            var options = _files.CreateAzureOptions(key, 1, 1,
                new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
            options.AzureMaxRetries = 0;
            _options = options;
            var prefix = status == 200
                ? "{\"access_token\":\"test-only-token\",\"expires_in\":3600,\"token_type\":\"Bearer\",\"padding\":\""
                : "{\"error\":\"temporarily_unavailable\",\"error_description\":\"provider-body-secret\",\"padding\":\"";
            var body = Encoding.UTF8.GetBytes(prefix + new string('x', bytes - prefix.Length - 2) + "\"}");
            _client = new HttpClient(new Handler(() =>
            {
                Requests++;
                var stream = new CountedStream(body, count => BytesRead += count, () => StreamDisposals++);
                var content = new StreamContent(stream);
                if (declaredLength) content.Headers.ContentLength = bytes;
                content.Headers.ContentType = new("application/json");
                return new HttpResponseMessage((HttpStatusCode)status) { Content = content };
            }))
            { Timeout = Timeout.InfiniteTimeSpan };
            var credentialOptions = new WorkloadIdentityCredentialOptions
            {
                TenantId = options.AzureTenantId,
                ClientId = options.AzureClientId,
                TokenFilePath = options.AzureFederatedTokenFilePath,
                AuthorityHost = AzureAuthorityHosts.AzurePublicCloud,
                DisableInstanceDiscovery = true,
                Transport = CreateTransport(_client)
            };
            credentialOptions.Retry.MaxRetries = 0;
            Credential = new WorkloadIdentityCredential(credentialOptions);
        }
        public void Dispose() { _client.Dispose(); _files.Dispose(); }
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(respond());
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token) => respond();
    }

    private sealed class CountedStream(byte[] bytes, Action<int> read, Action disposed, int chunkSize = int.MaxValue) : Stream
    {
        private int _position;
        private int _disposed;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(chunkSize, Math.Min(buffer.Length, bytes.Length - _position));
            bytes.AsSpan(_position, count).CopyTo(buffer); _position += count; read(count); return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(Read(buffer.Span)); }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        protected override void Dispose(bool disposing) { if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0) disposed(); base.Dispose(disposing); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
    }
}
