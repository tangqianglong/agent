using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Security;
using Microsoft.Identity.Client;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class AzureKeyVaultCredentialRecoveryTests
{
    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task RealWorkloadIdentityServiceFailureDrainsAndCanRecover(int status)
    {
        using var fixture = new Fixture(status);
        using var signer = fixture.CreateSigner();
        using var authenticator = fixture.CreateAuthenticator(signer);
        var failure = await Record.ExceptionAsync(() =>
            authenticator.SignAsync("developer-command/v3", new byte[] { 1, 2 }, CancellationToken.None).AsTask());
        Assert.NotNull(fixture.Credential.LastServiceFailure);
        Assert.Equal(status, fixture.Credential.LastServiceFailure.StatusCode);
        Assert.Equal(1, fixture.Credential.Calls);
        Assert.True(fixture.TokenRequests > 0);
        var error = Assert.IsType<DeveloperReceiptAuthenticationProviderUnavailableException>(failure);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fixture.SignRequests);
        Assert.False(authenticator.CanSign);
        Assert.True(authenticator.RequiresRecoveryProbe);
        // The first failure comes from the real pinned SDK. Provider restoration is simulated;
        // the new receipt still has to pass real local ES256 verification before reopening.
        fixture.Credential.Recovered = true;
        var receipt = await authenticator.SignAsync("developer-command/v3", new byte[] { 1, 2 }, CancellationToken.None);
        Assert.NotNull(receipt);
        Assert.True(authenticator.CanSign);
        Assert.False(authenticator.RequiresRecoveryProbe);
        Assert.Equal(1, fixture.SignRequests);
        Assert.Empty(fixture.Delays);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(501)]
    public async Task RealWorkloadIdentityPermanentStatusStaysLatched(int status)
    {
        using var fixture = new Fixture(status);
        fixture.Options.AzureMaxRetries = 3;
        using var signer = fixture.CreateSigner();
        using var authenticator = fixture.CreateAuthenticator(signer);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            authenticator.SignAsync("developer-command/v3", new byte[] { 1, 2 }, CancellationToken.None).AsTask());
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(status, fixture.Credential.LastServiceFailure!.StatusCode);
        Assert.Equal(1, fixture.Credential.Calls);
        Assert.False(authenticator.CanSign);
        Assert.False(authenticator.RequiresRecoveryProbe);
        fixture.Credential.Recovered = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            authenticator.SignAsync("developer-command/v3", new byte[] { 1, 2 }, CancellationToken.None).AsTask());
        Assert.Equal(1, fixture.Credential.Calls);
        Assert.Equal(0, fixture.SignRequests);
        Assert.Empty(fixture.Delays);
    }

    [Theory]
    [InlineData(408, false)]
    [InlineData(429, false)]
    [InlineData(500, false)]
    [InlineData(502, false)]
    [InlineData(503, false)]
    [InlineData(504, false)]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(504, true)]
    public async Task TypedServiceStatusRespectsRetryCeilingAndRecoversOnlyOnVerifiedSuccess(int status, bool recover)
    {
        using var fixture = new Fixture(status);
        fixture.Options.AzureMaxRetries = 2;
        fixture.Options.AzureRetryDelayMilliseconds = 250;
        var calls = 0;
        var credential = new DelegateCredential(_ =>
        {
            calls++;
            return recover && calls == 3 ? RecoveredToken() : throw ServiceFailure(status);
        });
        using var signer = fixture.CreateSigner(credential);
        using var authenticator = fixture.CreateAuthenticator(signer);
        if (recover)
        {
            Assert.NotNull(await authenticator.SignAsync("developer-command/v3", new byte[] { 3, 4 }, CancellationToken.None));
            Assert.True(authenticator.CanSign);
            Assert.False(authenticator.RequiresRecoveryProbe);
            Assert.Equal(1, fixture.SignRequests);
        }
        else
        {
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() =>
                authenticator.SignAsync("developer-command/v3", new byte[] { 3, 4 }, CancellationToken.None).AsTask());
            Assert.False(authenticator.CanSign);
            Assert.True(authenticator.RequiresRecoveryProbe);
            Assert.Equal(0, fixture.SignRequests);
        }
        Assert.Equal(3, calls);
        Assert.Equal([TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500)], fixture.Delays);
        Assert.Equal(0, fixture.TokenRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TokenServiceRetryAfterIsSharedAcrossCallsAndUsesMonotonicTime(bool httpDate)
    {
        using var fixture = new Fixture(429);
        fixture.Options.AzureMaxRetries = 2;
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.Date = fixture.Clock.GetUtcNow();
        response.Headers.RetryAfter = httpDate
            ? new System.Net.Http.Headers.RetryConditionHeaderValue(fixture.Clock.GetUtcNow().AddMinutes(1))
            : new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(1));
        // Simulate a local clock ahead of the service; the explicit server-relative floor survives.
        fixture.Clock.WallOffset = TimeSpan.FromHours(2);
        var calls = 0;
        var credential = new DelegateCredential(_ =>
        {
            calls++;
            if (calls == 1) throw new AuthenticationFailedException("secret",
                new MsalServiceException("temporarily_unavailable", "secret", 429) { Headers = response.Headers });
            return RecoveredToken();
        });
        using var signer = fixture.CreateSigner(credential);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());
        Assert.Equal(1, calls);
        Assert.Empty(fixture.Delays);
        fixture.Clock.Advance(TimeSpan.FromSeconds(59));
        // Remaining one second fits the waiting budget: it must be delayed, never bypassed.
        var result = await signer.SignDigestAsync(new byte[32], CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Equal([TimeSpan.FromSeconds(1)], fixture.Delays);
        Assert.Equal(64, result.Signature.Length);
        Assert.Equal(1, fixture.SignRequests);
        CryptographicOperations.ZeroMemory(result.Signature);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(401)]
    [InlineData(501)]
    public async Task NonTransientServiceStatusOverridesNestedTransportAndRetryableMessage(int status)
    {
        using var fixture = new Fixture(status);
        fixture.Options.AzureMaxRetries = 3;
        var calls = 0;
        var credential = new DelegateCredential(_ =>
        {
            calls++;
            throw new AuthenticationFailedException("503 temporarily_unavailable secret",
                new MsalServiceException("temporarily_unavailable", "secret", status, new HttpRequestException("429 secret")));
        });
        using var signer = fixture.CreateSigner(credential);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());
        Assert.Null(error.InnerException);
        Assert.Equal(1, calls);
        Assert.Empty(fixture.Delays);
        Assert.Equal(0, fixture.SignRequests);
    }

    [Fact]
    public async Task CallerCancellationWinsOverTransientCredentialFailureWithoutRetry()
    {
        using var fixture = new Fixture(503);
        fixture.Options.AzureMaxRetries = 3;
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var credential = new DelegateCredential(_ =>
        {
            calls++;
            cancellation.Cancel();
            throw ServiceFailure(503);
        });
        using var signer = fixture.CreateSigner(credential);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signer.SignDigestAsync(new byte[32], cancellation.Token).AsTask());
        Assert.Equal(1, calls);
        Assert.Empty(fixture.Delays);
        Assert.Equal(0, fixture.SignRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableCredentialOrMessageOnlyFailureNeverBecomesRetryable(bool unavailable)
    {
        using var fixture = new Fixture(503);
        fixture.Options.AzureMaxRetries = 3;
        var calls = 0;
        var credential = new DelegateCredential(_ =>
        {
            calls++;
            throw unavailable ? new CredentialUnavailableException("429 temporarily_unavailable secret")
                : new AuthenticationFailedException("503 Retry-After: 0 secret");
        });
        using var signer = fixture.CreateSigner(credential);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());
        Assert.Null(error.InnerException);
        Assert.Equal(1, calls);
        Assert.Empty(fixture.Delays);
    }

    [Fact]
    public async Task TypedServiceFailureMayBeNestedWithoutMatchingExceptionMessage()
    {
        using var fixture = new Fixture(503);
        var credential = new DelegateCredential(_ => throw new AuthenticationFailedException("opaque",
            new InvalidOperationException("opaque", new MsalServiceException("opaque", "opaque", 503))));
        using var signer = fixture.CreateSigner(credential);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());
        Assert.Equal(0, fixture.SignRequests);
    }

    private static AuthenticationFailedException ServiceFailure(int status) =>
        new("secret token diagnostics", new MsalServiceException("temporarily_unavailable", "secret response", status));
    private static AccessToken RecoveredToken() => new("test-only-recovered-token", DateTimeOffset.UtcNow.AddMinutes(5));
    private sealed class DelegateCredential(Func<CancellationToken, AccessToken> get) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => get(cancellationToken);
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(get(cancellationToken));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DeveloperReceiptAuthenticationTestFixture _files = new();
        private readonly DeveloperReceiptAuthenticationTestFixture.TestKey _key;
        private readonly HttpClient _tokenClient;
        private readonly HttpClient _signClient;
        internal DeveloperReceiptAuthenticationOptions Options { get; }
        internal ObservedCredential Credential { get; }
        internal int TokenRequests { get; private set; }
        internal int SignRequests { get; private set; }
        internal List<TimeSpan> Delays { get; } = [];
        internal FixedClock Clock { get; } = new();
        internal Fixture(int status)
        {
            _key = _files.CreateKey("credential-recovery");
            Options = _files.CreateAzureOptions(_key, 1, 1,
                new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(_key));
            Options.AzureMaxRetries = 0;
            Options.AzureNetworkTimeoutSeconds = 10;
            _tokenClient = new HttpClient(new Handler((request, _) =>
            {
                Assert.Equal("https", request.RequestUri!.Scheme);
                Assert.Equal("login.microsoftonline.com", request.RequestUri.Host);
                Assert.EndsWith("/oauth2/v2.0/token", request.RequestUri.AbsolutePath);
                Assert.Equal(HttpMethod.Post, request.Method);
                TokenRequests++;
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        error = "temporarily_unavailable",
                        error_description = "secret tenant/assertion diagnostic must never escape"
                    }), Encoding.UTF8, "application/json")
                });
            }))
            { Timeout = Timeout.InfiniteTimeSpan };
            var credentialOptions = new WorkloadIdentityCredentialOptions
            {
                TenantId = Options.AzureTenantId,
                ClientId = Guid.NewGuid().ToString(),
                TokenFilePath = Options.AzureFederatedTokenFilePath,
                AuthorityHost = AzureAuthorityHosts.AzurePublicCloud,
                DisableInstanceDiscovery = true,
                Transport = new HttpClientTransport(_tokenClient)
            };
            // Bound the SDK's own retries in this test, independently of the signer's retry ceiling.
            // No actual Entra or Key Vault connection is made by either intercepting handler.
            credentialOptions.Retry.MaxRetries = 0;
            Credential = new ObservedCredential(new WorkloadIdentityCredential(credentialOptions));
            _signClient = new HttpClient(new Handler(async (request, token) =>
            {
                SignRequests++;
                Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
                Assert.Equal("test-only-recovered-token", request.Headers.Authorization.Parameter);
                Assert.Equal(Options.AzureKeyVaultKeyUri + "/sign?api-version=" + AzureKeyVaultRestDigestSigner.ApiVersion,
                    request.RequestUri!.AbsoluteUri);
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var value = document.RootElement.GetProperty("value").GetString()!;
                var digest = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "=");
                using var key = ECDsa.Create();
                key.ImportFromPem(_key.PrivateKeyPem);
                var signature = key.SignHash(digest, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        kid = Options.AzureKeyVaultKeyUri,
                        value = Convert.ToBase64String(signature).TrimEnd('=').Replace('+', '-').Replace('/', '_')
                    }), Encoding.UTF8, "application/json")
                };
            }))
            { Timeout = Timeout.InfiniteTimeSpan };
        }
        internal AzureKeyVaultRestDigestSigner CreateSigner(TokenCredential? credential = null) =>
            new(Options, credential ?? Credential, _signClient, delay: (duration, token) =>
            {
                token.ThrowIfCancellationRequested();
                Delays.Add(duration);
                Clock.Advance(duration);
                return Task.CompletedTask;
            }, timeProvider: Clock);
        internal AzureKeyVaultDeveloperReceiptAuthenticator CreateAuthenticator(IAzureKeyVaultDigestSigner signer) =>
            new(EcdsaDeveloperReceiptAuthenticator.LoadVerificationOnly(Options, Options.AzureSigningKeyId, new FixedClock()),
                signer, Options.AzureKeyVaultKeyUri, Options.AzureSigningKeyId);
        public void Dispose()
        {
            _signClient.Dispose();
            _tokenClient.Dispose();
            _files.Dispose();
        }
    }

    private sealed class ObservedCredential(TokenCredential inner) : TokenCredential
    {
        internal bool Recovered { get; set; }
        internal int Calls { get; private set; }
        internal MsalServiceException? LastServiceFailure { get; private set; }
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            if (Recovered) return new AccessToken("test-only-recovered-token", DateTimeOffset.UtcNow.AddMinutes(5));
            try { return await inner.GetTokenAsync(requestContext, cancellationToken); }
            catch (AuthenticationFailedException error)
            {
                var current = error.InnerException;
                while (current is not null && current is not MsalServiceException) current = current.InnerException;
                LastServiceFailure = Assert.IsAssignableFrom<MsalServiceException>(current);
                throw;
            }
        }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
    private sealed class FixedClock : TimeProvider
    {
        private long _timestamp;
        internal TimeSpan WallOffset { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);
        public override DateTimeOffset GetUtcNow() => DeveloperReceiptAuthenticationTestFixture.NowUtc + WallOffset;
    }
}
