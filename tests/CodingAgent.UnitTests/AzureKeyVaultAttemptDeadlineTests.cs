using System.Net;
using System.Text.Json;
using Azure.Core;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Security;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class AzureKeyVaultAttemptDeadlineTests
{
    [Theory]
    [InlineData("credential", false)]
    [InlineData("headers", false)]
    [InlineData("open", false)]
    [InlineData("data", false)]
    [InlineData("eof", false)]
    [InlineData("dispose", false)]
    [InlineData("credential", true)]
    [InlineData("headers", true)]
    [InlineData("open", true)]
    [InlineData("data", true)]
    [InlineData("eof", true)]
    [InlineData("dispose", true)]
    public async Task LateCompletionCannotPublish(string stage, bool callerCancellation)
    {
        using var fixture = new Fixture();
        fixture.Options.AzureMaxRetries = callerCancellation ? 3 : 0;
        using var cancellation = new CancellationTokenSource();
        fixture.Stage = stage;
        fixture.OnStage = callerCancellation ? cancellation.Cancel : () => fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        using var client = new HttpClient(fixture.Handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var signer = fixture.CreateSigner(client);
        var operation = signer.SignDigestAsync(new byte[32], cancellation.Token).AsTask();
        if (callerCancellation)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        else
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => operation);
        Assert.Equal(stage == "credential" ? 0 : 1, fixture.Handler.Calls);
        Assert.Empty(fixture.Delays);
        Assert.All(fixture.Contents, content => Assert.True(content.Disposed));
    }

    [Theory]
    [InlineData("credential")]
    [InlineData("headers")]
    [InlineData("open")]
    [InlineData("data")]
    [InlineData("eof")]
    [InlineData("dispose")]
    public async Task DeadlineRetryUsesFreshBudgetAndSameDigest(string stage)
    {
        using var fixture = new Fixture();
        fixture.Options.AzureMaxRetries = 1;
        fixture.Stage = stage;
        fixture.OnStage = () => fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        using var client = new HttpClient(fixture.Handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var signer = fixture.CreateSigner(client);
        using var authenticator = fixture.CreateAuthenticator(signer);
        var receipt = await authenticator.SignAsync("developer-command/v3", new byte[] { 1, 2 }, CancellationToken.None);
        Assert.NotNull(receipt);
        Assert.True(authenticator.CanSign);
        Assert.False(authenticator.RequiresRecoveryProbe);
        Assert.Equal(2, fixture.CredentialCalls);
        Assert.Equal(stage == "credential" ? 1 : 2, fixture.Handler.Calls);
        Assert.Equal([TimeSpan.FromMilliseconds(250)], fixture.Delays);
        Assert.All(fixture.Bodies, body => Assert.Equal(fixture.Bodies[0], body));
        Assert.All(fixture.Contents, content => Assert.True(content.Disposed && content.Body.Disposed));
    }

    [Theory]
    [InlineData("credential")]
    [InlineData("headers")]
    [InlineData("open")]
    [InlineData("data")]
    [InlineData("eof")]
    [InlineData("dispose")]
    public async Task LateSignatureDrainsUntilFreshLocallyVerifiedRecovery(string stage)
    {
        using var fixture = new Fixture();
        fixture.Stage = stage;
        fixture.OnStage = () => fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        using var client = new HttpClient(fixture.Handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var signer = fixture.CreateSigner(client);
        using var authenticator = fixture.CreateAuthenticator(signer);
        var error = await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() =>
            authenticator.SignAsync("developer-command/v3", new byte[] { 3 }, CancellationToken.None).AsTask());
        Assert.Equal(DeveloperReceiptAuthenticationProviderUnavailableException.PublicMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.False(authenticator.CanSign);
        Assert.True(authenticator.RequiresRecoveryProbe);
        var receipt = await authenticator.SignAsync("developer-command/v3", new byte[] { 3 }, CancellationToken.None);
        Assert.NotNull(receipt);
        Assert.True(authenticator.CanSign);
        Assert.False(authenticator.RequiresRecoveryProbe);
        Assert.Empty(fixture.Delays);
        Assert.All(fixture.Contents, content => Assert.True(content.Disposed && content.Body.Disposed));
    }

    [Theory]
    [InlineData("credential")]
    [InlineData("headers")]
    [InlineData("open")]
    [InlineData("data")]
    [InlineData("eof")]
    [InlineData("dispose")]
    public async Task CompletionOneTickBeforeDeadlineStillVerifies(string stage)
    {
        using var fixture = new Fixture();
        fixture.Stage = stage;
        fixture.OnStage = () => fixture.Clock.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
        using var client = new HttpClient(fixture.Handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var signer = fixture.CreateSigner(client);
        using var authenticator = fixture.CreateAuthenticator(signer);
        var receipt = await authenticator.SignAsync("developer-command/v3", new byte[] { 4 }, CancellationToken.None);
        Assert.NotNull(receipt);
        Assert.True(authenticator.CanSign);
        Assert.Equal(1, fixture.CredentialCalls);
        Assert.Equal(1, fixture.Handler.Calls);
        Assert.Empty(fixture.Delays);
        Assert.All(fixture.Contents, content => Assert.True(content.Disposed && content.Body.Disposed));
    }

    [Fact]
    public async Task ActualAttemptTimerRejectsNonCooperativeBodyEvenWhenMonotonicTestClockIsStationary()
    {
        using var fixture = new Fixture();
        fixture.WaitForReadCancellation = true;
        using var client = new HttpClient(fixture.Handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var signer = fixture.CreateSigner(client);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() =>
            signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, fixture.Clock.GetTimestamp());
        Assert.Equal(1, fixture.Handler.Calls);
        Assert.Equal(1, Assert.Single(fixture.Contents).Body.Reads);
        Assert.All(fixture.Contents, content => Assert.True(content.Disposed && content.Body.Disposed));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DeveloperReceiptAuthenticationTestFixture _files = new();
        private readonly DeveloperReceiptAuthenticationTestFixture.TestKey _key;
        internal ManualClock Clock { get; } = new();
        internal DeveloperReceiptAuthenticationOptions Options { get; }
        internal bool WaitForReadCancellation { get; set; }
        internal string? Stage { get; set; }
        internal Action? OnStage { get; set; }
        internal int CredentialCalls { get; private set; }
        internal List<TimeSpan> Delays { get; } = [];
        internal List<StageContent> Contents { get; } = [];
        internal List<string> Bodies { get; } = [];
        internal Handler Handler { get; }
        private bool _tripped;
        internal Fixture()
        {
            _key = _files.CreateKey("attempt-deadline");
            Options = _files.CreateAzureOptions(_key, 1, 1,
                new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(_key));
            Options.AzureMaxRetries = 0;
            Options.AzureNetworkTimeoutSeconds = 1;
            Options.AzureRetryDelayMilliseconds = 250;
            Handler = new Handler(async (request, token) =>
            {
                var body = await request.Content!.ReadAsStringAsync(CancellationToken.None);
                Bodies.Add(body);
                var content = new StageContent(SignResponseBytes(body), Trip);
                content.Body.WaitForCancellation = WaitForReadCancellation;
                Contents.Add(content);
                Trip("headers");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });
        }
        private void Trip(string stage)
        {
            if (_tripped || Stage != stage) return;
            _tripped = true;
            OnStage?.Invoke();
        }
        private byte[] SignResponseBytes(string body)
        {
            using var document = JsonDocument.Parse(body);
            var value = document.RootElement.GetProperty("value").GetString()!;
            var digest = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "=");
            using var key = System.Security.Cryptography.ECDsa.Create();
            key.ImportFromPem(_key.PrivateKeyPem);
            var signature = key.SignHash(digest, System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                kid = Options.AzureKeyVaultKeyUri,
                value = Convert.ToBase64String(signature).TrimEnd('=').Replace('+', '-').Replace('/', '_')
            });
        }
        internal AzureKeyVaultRestDigestSigner CreateSigner(HttpClient client) =>
            new(Options, new Credential(() => { CredentialCalls++; Trip("credential"); }), client,
                delay: (duration, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    Assert.All(Contents, content => Assert.True(content.Disposed));
                    Delays.Add(duration);
                    Clock.Advance(duration);
                    return Task.CompletedTask;
                }, timeProvider: Clock);
        internal AzureKeyVaultDeveloperReceiptAuthenticator CreateAuthenticator(IAzureKeyVaultDigestSigner signer) =>
            new(EcdsaDeveloperReceiptAuthenticator.LoadVerificationOnly(Options, Options.AzureSigningKeyId, Clock),
                signer, Options.AzureKeyVaultKeyUri, Options.AzureSigningKeyId);
        public void Dispose() => _files.Dispose();
    }
    private sealed class Credential(Action onCall) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext context, CancellationToken token) => throw new NotSupportedException();
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken token)
        {
            onCall();
            return ValueTask.FromResult(new AccessToken("test-only-token", DateTimeOffset.UtcNow.AddMinutes(5)));
        }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return send(request, token);
        }
    }
    private sealed class StageContent : HttpContent
    {
        private readonly Action<string> _trip;
        internal StageStream Body { get; }
        internal bool Disposed { get; private set; }
        internal StageContent(byte[] bytes, Action<string> trip)
        {
            _trip = trip;
            Body = new StageStream(bytes, trip);
            Headers.ContentType = new("application/json");
        }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();
        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken token)
        {
            _trip("open");
            return Task.FromResult<Stream>(Body);
        }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            if (disposing) Body.Dispose();
            base.Dispose(disposing);
        }
    }
    private sealed class StageStream(byte[] bytes, Action<string> trip) : Stream
    {
        private int _offset;
        internal bool Disposed { get; private set; }
        internal int Reads { get; private set; }
        internal bool WaitForCancellation { get; set; }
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
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            Reads++;
            if (WaitForCancellation)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
            var count = Math.Min(buffer.Length, bytes.Length - _offset);
            bytes.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            trip(count == 0 ? "eof" : "data");
            return count;
        }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            trip("dispose");
            base.Dispose(disposing);
        }
    }
    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public override DateTimeOffset GetUtcNow() => DeveloperReceiptAuthenticationTestFixture.NowUtc;
        internal void Advance(TimeSpan value) => _timestamp += value.Ticks;
    }
}
