using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Core;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Security;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class AzureKeyVaultResponseRecoveryTests
{
    [Theory]
    [InlineData("io", false)]
    [InlineData("http", false)]
    [InlineData("http-io", false)]
    [InlineData("io", true)]
    [InlineData("http", true)]
    [InlineData("http-io", true)]
    public async Task BodyTransportFailureRetriesWithSameDigestAndDisposesFailedResponse(
        string fault, bool failOpeningStream)
    {
        using var fixture = new SigningFixture();
        var failedStream = new FaultStream(fault);
        using var failedContent = new FaultContent(failedStream, failOpeningStream ? fault : null);
        var requests = new List<string>();
        var delays = new List<TimeSpan>();
        var handler = new DelegateHandler(async (request, token) =>
        {
            requests.Add(await request.Content!.ReadAsStringAsync(token));
            return requests.Count == 1 ? Response(failedContent) : fixture.SignResponse(requests[^1]);
        });
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, (delay, _) =>
        {
            Assert.True(failedContent.Disposed);
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var result = await signer.SignDigestAsync(new byte[32], CancellationToken.None);

        Assert.Equal(2, handler.Calls);
        Assert.Equal(requests[0], requests[1]);
        Assert.Equal([TimeSpan.FromMilliseconds(250)], delays);
        Assert.Equal(fixture.Options.AzureKeyVaultKeyUri, result.KeyId);
        Assert.True(failedContent.Disposed);
        if (!failOpeningStream)
            Assert.True(failedStream.Disposed);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("http")]
    [InlineData("http-io")]
    public async Task BodyTransportExhaustionHonorsRetryCeilingAndSanitizesError(string fault)
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 2;
        var contents = new List<FaultContent>();
        var delays = new List<TimeSpan>();
        var handler = new DelegateHandler((_, _) =>
        {
            var content = new FaultContent(new FaultStream(fault));
            contents.Add(content);
            return Task.FromResult(Response(content));
        });
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, (delay, _) =>
        {
            Assert.All(contents, content => Assert.True(content.Disposed));
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var exception = await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());

        Assert.Equal(3, handler.Calls);
        Assert.Equal([TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500)], delays);
        Assert.Equal(DeveloperReceiptAuthenticationProviderUnavailableException.PublicMessage, exception.Message);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain("secret", exception.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.All(contents, content => Assert.True(content.Disposed));
    }

    [Theory]
    [InlineData("io")]
    [InlineData("http")]
    [InlineData("http-io")]
    [InlineData("timeout")]
    public async Task RealRestSignerBodyFailureKeepsRecoveryEligibleUntilLocallyVerifiedSuccess(string fault)
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 0;
        var calls = 0;
        var handler = new DelegateHandler(async (request, token) =>
        {
            if (++calls == 2)
                return Response(new FaultContent(new FaultStream(fault)));
            return fixture.SignResponse(await request.Content!.ReadAsStringAsync(token));
        });
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client);
        using var authenticator = fixture.CreateAuthenticator(signer);
        var subject = Encoding.UTF8.GetBytes("response-body-recovery");
        await authenticator.SignAsync("developer-command/v3", subject, CancellationToken.None);
        Assert.True(authenticator.CanSign);

        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() =>
            authenticator.SignAsync("developer-command/v3", subject, CancellationToken.None).AsTask());

        Assert.False(authenticator.CanSign);
        Assert.True(authenticator.RequiresRecoveryProbe);
        Assert.Equal(DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
            authenticator.GetRuntimeStatus().Condition);
        var recovered = await authenticator.SignAsync("developer-command/v3", subject, CancellationToken.None);
        Assert.True(authenticator.Verify("developer-command/v3", recovered, subject));
        Assert.True(authenticator.CanSign);
        Assert.False(authenticator.RequiresRecoveryProbe);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("cancel-io")]
    [InlineData("cancel-http")]
    public async Task CallerCancellationDuringBodyReadWinsWithoutRetry(string fault)
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureNetworkTimeoutSeconds = 10;
        var stream = new FaultStream(fault);
        var handler = new DelegateHandler((_, _) => Task.FromResult(Response(new FaultContent(stream))));
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, (_, _) => throw new InvalidOperationException("must not retry"));
        using var cancellation = new CancellationTokenSource();
        var operation = signer.SignDigestAsync(new byte[32], cancellation.Token).AsTask();
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(1, handler.Calls);
        Assert.True(stream.Disposed);
    }

    [Theory]
    [InlineData("malformed-json")]
    [InlineData("duplicate-property")]
    [InlineData("wrong-key")]
    [InlineData("wrong-signature")]
    [InlineData("invalid-base64url")]
    [InlineData("wrong-media-type")]
    [InlineData("declared-oversize")]
    [InlineData("streamed-oversize")]
    [InlineData("unexpected-cancellation")]
    public async Task PermanentBodyValidationFailureNeverRetriesOrEnablesRecovery(string fault)
    {
        using var fixture = new SigningFixture();
        var handler = new DelegateHandler(async (request, token) =>
        {
            var response = fixture.SignResponse(await request.Content!.ReadAsStringAsync(token));
            if (fault == "wrong-media-type")
            {
                response.Content.Headers.ContentType = new("text/html");
                return response;
            }
            var valid = await response.Content.ReadAsStringAsync(token);
            response.Dispose();
            var json = fault switch
            {
                "malformed-json" => "{secret provider text",
                "duplicate-property" => valid.Insert(1, "\"kid\":\"secret\","),
                "wrong-key" => valid.Replace(fixture.Options.AzureKeyVaultKeyUri,
                    "https://other.vault.azure.net/keys/key/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", StringComparison.Ordinal),
                "wrong-signature" => JsonSerializer.Serialize(new
                {
                    kid = fixture.Options.AzureKeyVaultKeyUri,
                    value = Base64Url(new byte[64])
                }),
                "invalid-base64url" => JsonSerializer.Serialize(new
                {
                    kid = fixture.Options.AzureKeyVaultKeyUri,
                    value = "not+canonical="
                }),
                _ => new string('a', AzureKeyVaultRestDigestSigner.MaximumResponseBytes + 1)
            };
            if (fault == "unexpected-cancellation")
                return Response(new FaultContent(new FaultStream(fault)));
            if (fault == "streamed-oversize")
                return Response(new FaultContent(new MemoryStream(Encoding.UTF8.GetBytes(json))));
            return Response(new StringContent(json, Encoding.UTF8, "application/json"));
        });
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, (_, _) => throw new InvalidOperationException("must not retry"));
        using var authenticator = fixture.CreateAuthenticator(signer);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            authenticator.SignAsync("developer-command/v3", new byte[] { 1 }, CancellationToken.None).AsTask());

        Assert.Equal(1, handler.Calls);
        Assert.False(authenticator.CanSign);
        Assert.False(authenticator.RequiresRecoveryProbe);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain("secret", exception.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("truncated-content-length")]
    [InlineData("invalid-chunk")]
    [InlineData("stalled-body")]
    public async Task RealSocketsResponseBodyFailureRetriesAndRecovers(string fault)
    {
        using var fixture = new SigningFixture();
        await using var peer = new LoopbackPeer(fixture, fault);
        using var transport = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        using var rewrite = new LoopbackRewriteHandler(fixture.Options, peer.Endpoint, transport);
        using var client = CreateClient(rewrite);
        var delays = new List<TimeSpan>();
        using var signer = fixture.CreateSigner(client, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });
        using var authenticator = fixture.CreateAuthenticator(signer);
        var subject = Encoding.UTF8.GetBytes("real-response-body-transport");

        var receipt = await authenticator.SignAsync("developer-command/v3", subject, CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await peer.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(authenticator.Verify("developer-command/v3", receipt, subject));
        Assert.True(authenticator.CanSign);
        Assert.False(authenticator.RequiresRecoveryProbe);
        Assert.Equal(2, peer.Bodies.Count);
        Assert.Equal(peer.Bodies[0], peer.Bodies[1]);
        Assert.Equal([TimeSpan.FromMilliseconds(250)], delays);
    }

    private static HttpClient CreateClient(HttpMessageHandler handler) => new(handler)
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static HttpResponseMessage Response(HttpContent content)
    {
        content.Headers.ContentType ??= new("application/json");
        return new(HttpStatusCode.OK) { Content = content };
    }
    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Exception Failure(string fault) => fault switch
    {
        "io" or "cancel-io" => new IOException("secret endpoint and provider response"),
        "http" or "cancel-http" => new HttpRequestException("secret request id"),
        "http-io" => new HttpIOException(HttpRequestError.ResponseEnded, "secret truncated response"),
        "unexpected-cancellation" => new OperationCanceledException("secret unsolicited cancellation"),
        _ => new InvalidOperationException("Unknown test fault")
    };

    private sealed class FaultStream(string fault) : Stream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            if (fault is "timeout" or "cancel-io" or "cancel-http")
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (fault != "timeout")
                {
                    throw Failure(fault);
                }
            }
            throw Failure(fault);
        }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class FaultContent(Stream stream, string? openingFault = null) : HttpContent
    {
        public bool Disposed { get; private set; }
        public FaultContent(Stream stream) : this(stream, null) { }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) => throw new NotSupportedException();
        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return openingFault is null ? Task.FromResult(stream) : Task.FromException<Stream>(Failure(openingFault));
        }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            if (disposing)
                stream.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return send(request, token);
        }
    }

    private sealed class Credential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AccessToken("test-only-token", DateTimeOffset.UtcNow.AddMinutes(5)));
    }

    private sealed class SigningFixture : IDisposable
    {
        private readonly DeveloperReceiptAuthenticationTestFixture _files = new();
        private readonly DeveloperReceiptAuthenticationTestFixture.TestKey _key;
        public DeveloperReceiptAuthenticationOptions Options { get; }
        public SigningFixture()
        {
            _key = _files.CreateKey("body-recovery");
            Options = _files.CreateAzureOptions(_key, 1, 1,
                new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(_key));
            Options.AzureMaxRetries = 1;
            Options.AzureNetworkTimeoutSeconds = 1;
            Options.AzureRetryDelayMilliseconds = 250;
        }
        public AzureKeyVaultRestDigestSigner CreateSigner(HttpClient client,
            Func<TimeSpan, CancellationToken, Task>? delay = null) =>
            new(Options, new Credential(), client, delay: delay ?? ((_, _) => Task.CompletedTask));
        public AzureKeyVaultDeveloperReceiptAuthenticator CreateAuthenticator(IAzureKeyVaultDigestSigner signer) =>
            new(EcdsaDeveloperReceiptAuthenticator.LoadVerificationOnly(Options, Options.AzureSigningKeyId,
                new FixedTimeProvider()), signer, Options.AzureKeyVaultKeyUri, Options.AzureSigningKeyId);
        public HttpResponseMessage SignResponse(string requestBody)
        {
            using var document = JsonDocument.Parse(requestBody);
            Assert.Equal("ES256", document.RootElement.GetProperty("alg").GetString());
            var value = document.RootElement.GetProperty("value").GetString()!;
            var digest = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "=");
            using var key = ECDsa.Create();
            key.ImportFromPem(_key.PrivateKeyPem);
            var signature = key.SignHash(digest, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return Response(new StringContent(JsonSerializer.Serialize(new
            {
                kid = Options.AzureKeyVaultKeyUri,
                value = Base64Url(signature)
            }), Encoding.UTF8, "application/json"));
        }
        public void Dispose() => _files.Dispose();
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DeveloperReceiptAuthenticationTestFixture.NowUtc;
    }

    // Test-only URI rewriting exercises the actual HTTP body reader on loopback. It does not
    // change production TLS/proxy configuration or claim Azure/OIDC/live TLS acceptance.
    private sealed class LoopbackRewriteHandler(DeveloperReceiptAuthenticationOptions options,
        Uri endpoint, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal($"{options.AzureKeyVaultKeyUri}/sign?api-version={AzureKeyVaultRestDigestSigner.ApiVersion}", request.RequestUri!.AbsoluteUri);
            Assert.Equal("test-only-token", request.Headers.Authorization!.Parameter);
            request.RequestUri = endpoint;
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            return base.SendAsync(request, token);
        }
    }

    private sealed class LoopbackPeer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(15));
        public List<string> Bodies { get; } = [];
        public Uri Endpoint { get; }
        public Task Completion { get; }
        public LoopbackPeer(SigningFixture fixture, string fault)
        {
            _listener.Start();
            Endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/sign");
            Completion = ServeAsync(fixture, fault);
        }
        private async Task ServeAsync(SigningFixture fixture, string fault)
        {
            using var first = await _listener.AcceptTcpClientAsync(_stop.Token);
            var stream = first.GetStream();
            Bodies.Add(await ReadRequestAsync(stream, _stop.Token));
            var broken = fault == "invalid-chunk"
                ? "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\nZZ\r\nsecret"
                : "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 1000\r\nConnection: close\r\n\r\n{\"kid\":\"secret";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(broken), _stop.Token);
            await stream.FlushAsync(_stop.Token);
            if (fault != "stalled-body")
                first.Dispose();
            using var second = await _listener.AcceptTcpClientAsync(_stop.Token);
            var next = second.GetStream();
            Bodies.Add(await ReadRequestAsync(next, _stop.Token));
            using var response = fixture.SignResponse(Bodies[^1]);
            var body = await response.Content.ReadAsByteArrayAsync(_stop.Token);
            await next.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), _stop.Token);
            await next.WriteAsync(body, _stop.Token);
        }
        private static async Task<string> ReadRequestAsync(NetworkStream stream, CancellationToken token)
        {
            using var header = new MemoryStream();
            var one = new byte[1];
            while (true)
            {
                Assert.Equal(1, await stream.ReadAsync(one, token));
                header.WriteByte(one[0]);
                Assert.True(header.Length <= 4096);
                var bytes = header.GetBuffer();
                var n = (int)header.Length;
                if (n >= 4 && bytes[n - 4] == 13 && bytes[n - 3] == 10 && bytes[n - 2] == 13 && bytes[n - 1] == 10)
                    break;
            }
            var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");
            Assert.Contains("Authorization: Bearer test-only-token", lines);
            var length = int.Parse(Assert.Single(lines, line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Split(':')[1]);
            Assert.InRange(length, 1, 4096);
            var body = new byte[length];
            await stream.ReadExactlyAsync(body, token);
            return Encoding.UTF8.GetString(body);
        }
        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try { await Completion; }
            catch (OperationCanceledException) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
            _stop.Dispose();
        }
    }
}
