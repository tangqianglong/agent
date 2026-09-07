using System.Security.Cryptography;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Security;

namespace CodingAgent.UnitTests;

public sealed class AzureKeyVaultRestDigestSignerTests
{
    [Fact]
    public void CreateHttpHandler_RoutesEntraAndKeyVaultThroughOnlyConfiguredProxy()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("rest-proxy");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));

        using var handler = AzureKeyVaultRestDigestSigner.CreateHttpHandler(options);
        var proxy = Assert.IsType<WebProxy>(handler.Proxy);
        var expectedProxy = new Uri(options.AzureEgressProxyEndpoint, UriKind.Absolute);

        Assert.True(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.Null(proxy.Credentials);
        Assert.Equal(expectedProxy, proxy.GetProxy(new Uri(options.AzureKeyVaultKeyUri)));
        Assert.Equal(expectedProxy, proxy.GetProxy(new Uri("https://login.microsoftonline.com/")));
        Assert.False(proxy.IsBypassed(new Uri(options.AzureKeyVaultKeyUri)));
    }

    [Fact]
    public async Task SignDigestAsync_SendsExactEs256DigestRequestAndValidatesResponseBinding()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("rest-valid");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var signature = Enumerable.Range(0, 64).Select(index => (byte)index).ToArray();
        HttpRequestSnapshot? observed = null;
        var handler = new DelegateHandler(async (request, cancellationToken) =>
        {
            observed = new HttpRequestSnapshot(
                request.RequestUri,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                await request.Content!.ReadAsStringAsync(cancellationToken));
            return JsonResponse(options.AzureKeyVaultKeyUri, signature);
        });
        var credential = new RecordingCredential("test-access-token");
        using var client = CreateClient(handler);
        using var signer = new AzureKeyVaultRestDigestSigner(
            options,
            credential,
            client,
            delay: static (_, _) => Task.CompletedTask);
        var digest = Enumerable.Range(0, 32).Select(index => (byte)(255 - index)).ToArray();

        var result = await signer.SignDigestAsync(digest, CancellationToken.None);

        Assert.NotNull(observed);
        Assert.Equal(
            $"{options.AzureKeyVaultKeyUri}/sign?api-version={AzureKeyVaultRestDigestSigner.ApiVersion}",
            observed.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer", observed.AuthorizationScheme);
        Assert.Equal("test-access-token", observed.AuthorizationParameter);
        using var requestDocument = JsonDocument.Parse(observed.JsonBody);
        Assert.Equal(
            AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
            requestDocument.RootElement.GetProperty("alg").GetString());
        Assert.Equal(
            EncodeBase64Url(digest),
            requestDocument.RootElement.GetProperty("value").GetString());
        var scopes = Assert.IsType<string[]>(credential.LastScopes);
        Assert.Equal(["https://vault.azure.net/.default"], scopes);
        Assert.Equal(options.AzureKeyVaultKeyUri, result.KeyId);
        Assert.Equal(AzureKeyVaultRestDigestSigner.SignatureAlgorithm, result.Algorithm);
        Assert.Equal(signature, result.Signature);
    }

    [Fact]
    public async Task SignDigestAsync_TransientStatusRetriesWithinConfiguredCeiling()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("rest-retry");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        options.AzureMaxRetries = 1;
        options.AzureRetryDelayMilliseconds = 250;
        var calls = 0;
        var signature = Random.Shared.GetItems<byte>([1, 2, 3, 4], 64);
        var handler = new DelegateHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(JsonResponse(options.AzureKeyVaultKeyUri, signature));
        });
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler);
        using var signer = new AzureKeyVaultRestDigestSigner(
            options,
            new RecordingCredential("token"),
            client,
            delay: (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        var result = await signer.SignDigestAsync(
            RandomNumberGenerator.GetBytes(32),
            CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal([TimeSpan.FromMilliseconds(250)], delays);
        Assert.Equal(signature, result.Signature);
    }

    [Fact]
    public async Task SignDigestAsync_TransientTransportExhaustionReturnsOnlySanitizedUnavailableError()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("rest-network");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        options.AzureMaxRetries = 0;
        var handler = new DelegateHandler((_, _) =>
            throw new HttpRequestException("secret request id and endpoint"));
        using var client = CreateClient(handler);
        using var signer = new AzureKeyVaultRestDigestSigner(
            options,
            new RecordingCredential("token"),
            client);

        var exception = await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() =>
            signer.SignDigestAsync(
                RandomNumberGenerator.GetBytes(32),
                CancellationToken.None).AsTask());

        Assert.Equal(
            DeveloperReceiptAuthenticationProviderUnavailableException.PublicMessage,
            exception.Message);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain(options.AzureKeyVaultKeyUri, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("request id", exception.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SignDigestAsync_PermanentHttpStatusIsNotRetriedOrLeaked()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("rest-permanent");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        options.AzureMaxRetries = 5;
        var calls = 0;
        var handler = new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("secret provider response and request id")
            });
        });
        using var client = CreateClient(handler);
        using var signer = new AzureKeyVaultRestDigestSigner(
            options,
            new RecordingCredential("token"),
            client,
            delay: (_, _) => throw new InvalidOperationException("must not retry"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            signer.SignDigestAsync(
                RandomNumberGenerator.GetBytes(32),
                CancellationToken.None).AsTask());

        Assert.Equal(1, calls);
        Assert.Contains("permanent status", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(options.AzureKeyVaultKeyUri, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("request id", exception.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SignDigestAsync_WrongResponseKeyIdentityFailsClosed()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("rest-wrong-key");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        const string wrongKeyUri =
            "https://codingagentprod.vault.azure.net/keys/developer-receipt/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var handler = new DelegateHandler((_, _) => Task.FromResult(
            JsonResponse(wrongKeyUri, RandomNumberGenerator.GetBytes(64))));
        using var client = CreateClient(handler);
        using var signer = new AzureKeyVaultRestDigestSigner(
            options,
            new RecordingCredential("token"),
            client);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            signer.SignDigestAsync(
                RandomNumberGenerator.GetBytes(32),
                CancellationToken.None).AsTask());

        Assert.Contains("unexpected receipt signing key identity", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(wrongKeyUri, exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignDigestAsync_OversizedResponseFailsBeforeBufferingPayload()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("rest-oversized");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var content = new ByteArrayContent(
            new byte[AzureKeyVaultRestDigestSigner.MaximumResponseBytes + 1]);
        content.Headers.ContentType = new("application/json");
        var handler = new DelegateHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        using var client = CreateClient(handler);
        using var signer = new AzureKeyVaultRestDigestSigner(
            options,
            new RecordingCredential("token"),
            client);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            signer.SignDigestAsync(
                RandomNumberGenerator.GetBytes(32),
                CancellationToken.None).AsTask());

        Assert.Contains("fixed limit", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignDigestAsync_WorkloadIdentityFailureIsPermanentSanitizedAndNotRetried()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("rest-identity");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var credential = new ThrowingCredential(
            new AuthenticationFailedException("secret tenant and token path"));
        using var client = CreateClient(new DelegateHandler((_, _) =>
            throw new InvalidOperationException("HTTP must not be called")));
        using var signer = new AzureKeyVaultRestDigestSigner(options, credential, client);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            signer.SignDigestAsync(
                RandomNumberGenerator.GetBytes(32),
                CancellationToken.None).AsTask());

        Assert.Contains("Workload Identity", exception.Message, StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain("tenant", exception.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(options.AzureFederatedTokenFilePath, exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignDigestAsync_CallerCancellationPropagatesWithoutRetry()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("rest-cancel");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        });
        using var client = CreateClient(handler);
        using var signer = new AzureKeyVaultRestDigestSigner(
            options,
            new RecordingCredential("token"),
            client);
        using var cancellation = new CancellationTokenSource();

        var operation = signer.SignDigestAsync(
            RandomNumberGenerator.GetBytes(32),
            cancellation.Token).AsTask();
        await entered.Task;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, handler.CallCount);
    }

    private static HttpClient CreateClient(HttpMessageHandler handler) => new(handler)
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static HttpResponseMessage JsonResponse(string keyUri, byte[] signature) => new(
        HttpStatusCode.OK)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(new
            {
                kid = keyUri,
                value = EncodeBase64Url(signature)
            }),
            Encoding.UTF8,
            "application/json")
    };

    private static string EncodeBase64Url(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private sealed record HttpRequestSnapshot(
        Uri? RequestUri,
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        string JsonBody);

    private sealed class RecordingCredential(string token) : TokenCredential
    {
        public string[]? LastScopes { get; private set; }

        public override AccessToken GetToken(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastScopes = requestContext.Scopes.ToArray();
            return ValueTask.FromResult(
                new AccessToken(token, DateTimeOffset.UtcNow.AddMinutes(5)));
        }
    }

    private sealed class ThrowingCredential(Exception exception) : TokenCredential
    {
        public override AccessToken GetToken(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken) => throw exception;

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken) =>
            ValueTask.FromException<AccessToken>(exception);
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) :
        HttpMessageHandler
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return send(request, cancellationToken);
        }
    }
}
