using System.Security.Cryptography;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using Microsoft.Identity.Client;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;

namespace CodingAgent.Infrastructure.Security;

internal interface IAzureKeyVaultDigestSigner
{
    ValueTask<AzureKeyVaultSignResult> SignDigestAsync(
        ReadOnlyMemory<byte> digest,
        CancellationToken cancellationToken);
}

internal sealed record AzureKeyVaultSignResult(
    string KeyId,
    string Algorithm,
    byte[] Signature);

/// <summary>
/// Minimal Key Vault REST adapter with explicit Workload Identity, bounded response buffering,
/// deterministic retry ceilings, no redirects, and a deliberately small transient-failure set.
/// </summary>
internal sealed class AzureKeyVaultRestDigestSigner : IAzureKeyVaultDigestSigner, IDisposable
{
    internal const string SignatureAlgorithm = "ES256";
    internal const string ApiVersion = "2025-07-01";
    internal const int DigestBytes = 32;
    internal const int SignatureBytes = 64;
    internal const int MaximumResponseBytes = 16 * 1024;

    private static readonly TokenRequestContext TokenRequest =
        new(["https://vault.azure.net/.default"]);

    private readonly Uri _configuredKeyUri;
    private readonly Uri _signUri;
    private readonly TokenCredential _credential;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _networkTimeout;
    private readonly int _maxRetries;
    private readonly TimeSpan _initialRetryDelay;
    private readonly TimeSpan _maximumRetryDelay;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly bool _ownsHttpClient;
    private readonly TimeProvider _timeProvider;
    private readonly object _retryAfterSync = new();
    private TimeSpan _retryAfterDuration;
    private long _retryAfterTimestamp;
    private int _disposed;

    public static AzureKeyVaultRestDigestSigner Create(
        DeveloperReceiptAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.HasCompleteSettings() ||
            !string.Equals(
                options.Provider,
                DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Azure Key Vault receipt signing configuration is incomplete.");
        }

        var handler = CreateHttpHandler(options);
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        try
        {
            var credential = new WorkloadIdentityCredential(
                new WorkloadIdentityCredentialOptions
                {
                    TenantId = options.AzureTenantId,
                    ClientId = options.AzureClientId,
                    TokenFilePath = options.AzureFederatedTokenFilePath,
                    Transport = CreateCredentialTransport(client)
                });
            return new AzureKeyVaultRestDigestSigner(
                options,
                credential,
                client,
                ownsHttpClient: true);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static HttpPipelineTransport CreateCredentialTransport(HttpClient client) =>
        new BoundedAzureCredentialTransport(new HttpClientTransport(client));

    internal static SocketsHttpHandler CreateHttpHandler(
        DeveloperReceiptAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!DeveloperReceiptAuthenticationProxyEndpointPolicy.IsCanonicalHttpProxyEndpoint(
                options.AzureEgressProxyEndpoint))
        {
            throw new InvalidOperationException(
                "Azure Key Vault receipt signing proxy configuration is incomplete.");
        }

        var proxy = new WebProxy(new Uri(options.AzureEgressProxyEndpoint, UriKind.Absolute), false)
        {
            Credentials = null
        };
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(options.AzureNetworkTimeoutSeconds),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = options.MaxConcurrentSignOperations,
            UseProxy = true,
            Proxy = proxy
        };
    }

    internal AzureKeyVaultRestDigestSigner(
        DeveloperReceiptAuthenticationOptions options,
        TokenCredential credential,
        HttpClient httpClient,
        bool ownsHttpClient = false,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(httpClient);
        if (!options.HasCompleteSettings() ||
            !string.Equals(
                options.Provider,
                DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Azure Key Vault receipt signing configuration is incomplete.");
        }

        _configuredKeyUri = new Uri(options.AzureKeyVaultKeyUri, UriKind.Absolute);
        _signUri = new Uri(
            $"{options.AzureKeyVaultKeyUri}/sign?api-version={ApiVersion}",
            UriKind.Absolute);
        _credential = credential;
        _httpClient = httpClient;
        _networkTimeout = TimeSpan.FromSeconds(options.AzureNetworkTimeoutSeconds);
        _maxRetries = options.AzureMaxRetries;
        _initialRetryDelay = TimeSpan.FromMilliseconds(options.AzureRetryDelayMilliseconds);
        _maximumRetryDelay = TimeSpan.FromMilliseconds(options.AzureMaxRetryDelayMilliseconds);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delay = delay ?? ((duration, token) => Task.Delay(duration, _timeProvider, token));
        _ownsHttpClient = ownsHttpClient;
    }

    public async ValueTask<AzureKeyVaultSignResult> SignDigestAsync(
        ReadOnlyMemory<byte> digest,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (digest.Length != DigestBytes)
            throw new ArgumentOutOfRangeException(nameof(digest));

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await WaitForRetryWindowAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
                return await SignOnceAsync(digest, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IsTransient(exception))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt >= _maxRetries)
                    throw new DeveloperReceiptAuthenticationProviderUnavailableException();

                await WaitForRetryWindowAsync(GetRetryDelay(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is CredentialUnavailableException or AuthenticationFailedException)
            {
                throw new InvalidOperationException(
                    "Azure Workload Identity could not authenticate the receipt signing workload.");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    private async Task<AzureKeyVaultSignResult> SignOnceAsync(
        ReadOnlyMemory<byte> digest,
        CancellationToken cancellationToken)
    {
        var attemptStarted = _timeProvider.GetTimestamp();
        using var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCancellation.CancelAfter(_networkTimeout);
        var attemptToken = attemptCancellation.Token;
        var deadline = new AttemptDeadline(
            _timeProvider, attemptStarted, _networkTimeout, cancellationToken, attemptToken);
        deadline.ThrowIfExpired();

        AccessToken token;
        try
        {
            token = await _credential.GetTokenAsync(TokenRequest, attemptToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TransientProviderTransportException();
        }
        catch (AuthenticationFailedException exception) when (
            FindCredentialServiceFailure(exception) is { } serviceFailure &&
            IsTransientStatus((HttpStatusCode)serviceFailure.StatusCode))
        {
            // Azure.Identity wraps token-endpoint HTTP errors in a typed MSAL service
            // exception, not HttpRequestException. Preserve its shared retry floor.
            ObserveRetryAfter(serviceFailure.Headers);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TransientProviderTransportException();
        }
        catch (AuthenticationFailedException exception) when (ContainsTransientTransport(exception))
        {
            throw new TransientProviderTransportException();
        }

        deadline.ThrowIfExpired();
        using var request = new HttpRequestMessage(HttpMethod.Post, _signUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("coding-agent-worker/1.0");
        request.Content = new StringContent(
            CreateRequestJson(digest.Span),
            Encoding.UTF8,
            "application/json");

        HttpResponseMessage response;
        try
        {
            // Another operation may have learned a provider cooldown during token acquisition.
            await WaitForRetryWindowAsync(TimeSpan.Zero, attemptToken).ConfigureAwait(false);
            deadline.ThrowIfExpired();
            response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                attemptToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TransientProviderTransportException();
        }
        catch (HttpRequestException)
        {
            throw new TransientProviderTransportException();
        }

        byte[] responseBytes;
        using (response)
        {
            if (IsTransientStatus(response.StatusCode))
            {
                ObserveRetryAfter(response.Headers);
                throw new TransientProviderResponseException();
            }
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new InvalidOperationException(
                    "Azure Key Vault rejected the receipt signing request with a permanent status.");
            }
            if (!string.Equals(
                    response.Content.Headers.ContentType?.MediaType,
                    "application/json",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Azure Key Vault returned a non-canonical receipt signing response.");
            }

            deadline.ThrowIfExpired();
            try
            {
                // ResponseHeadersRead completes before content transport does. Body failures
                // must retain bounded retries/recovery, not become permanent signing failures.
                responseBytes = await ReadBoundedResponseAsync(
                    response.Content,
                    attemptToken,
                    deadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested && attemptToken.IsCancellationRequested)
            {
                throw new TransientProviderTransportException();
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException)
            {
                // Some transports report an I/O error when the caller cancels a body read.
                cancellationToken.ThrowIfCancellationRequested();
                throw new TransientProviderTransportException();
            }
        }

        // Stream/response cleanup may itself complete after cancellation or the deadline.
        // Do not publish a late result, even when a provider ignored the attempt token.
        deadline.ThrowIfExpired();
        var result = ParseResponse(responseBytes);
        try
        {
            deadline.ThrowIfExpired();
            return result;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(result.Signature);
            throw;
        }
    }

    private AzureKeyVaultSignResult ParseResponse(ReadOnlySpan<byte> responseBytes)
    {
        try
        {
            using var document = JsonDocument.Parse(
                responseBytes.ToArray(),
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 4
                });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException(
                    "Azure Key Vault returned a non-canonical receipt signing response.");

            string? keyId = null;
            string? signatureValue = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!names.Add(property.Name) ||
                    property.Value.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidOperationException(
                        "Azure Key Vault returned a non-canonical receipt signing response.");
                }

                switch (property.Name)
                {
                    case "kid":
                        keyId = property.Value.GetString();
                        break;
                    case "value":
                        signatureValue = property.Value.GetString();
                        break;
                    default:
                        throw new InvalidOperationException(
                            "Azure Key Vault returned a non-canonical receipt signing response.");
                }
            }

            if (!string.Equals(keyId, _configuredKeyUri.AbsoluteUri, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "Azure Key Vault returned an unexpected receipt signing key identity.");
            var signature = DecodeCanonicalBase64Url(signatureValue, SignatureBytes);
            if (signature is null)
                throw new InvalidOperationException(
                    "Azure Key Vault returned an invalid receipt signature.");
            return new AzureKeyVaultSignResult(keyId!, SignatureAlgorithm, signature);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                "Azure Key Vault returned a non-canonical receipt signing response.");
        }
    }

    private static async Task<byte[]> ReadBoundedResponseAsync(
        HttpContent content,
        CancellationToken cancellationToken,
        AttemptDeadline deadline)
    {
        deadline.ThrowIfExpired();
        if (content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidOperationException(
                "Azure Key Vault receipt signing response exceeded its fixed limit.");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        deadline.ThrowIfExpired();
        using var buffer = new MemoryStream(capacity: 1024);
        var chunk = new byte[4096];
        while (true)
        {
            deadline.ThrowIfExpired();
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            deadline.ThrowIfExpired();
            if (read == 0)
                break;
            if (buffer.Length + read > MaximumResponseBytes)
                throw new InvalidOperationException(
                    "Azure Key Vault receipt signing response exceeded its fixed limit.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string CreateRequestJson(ReadOnlySpan<byte> digest) =>
        $"{{\"alg\":\"{SignatureAlgorithm}\",\"value\":\"{EncodeBase64Url(digest)}\"}}";

    private static string EncodeBase64Url(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static byte[]? DecodeCanonicalBase64Url(string? value, int expectedBytes)
    {
        if (string.IsNullOrEmpty(value) || value.Contains('=') ||
            value.Any(character =>
                character is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or
                    >= '0' and <= '9' or '-' or '_')))
        {
            return null;
        }

        var padding = (4 - (value.Length % 4)) % 4;
        var base64 = value.Replace('-', '+').Replace('_', '/') + new string('=', padding);
        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }
        if (decoded.Length != expectedBytes ||
            !string.Equals(EncodeBase64Url(decoded), value, StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(decoded);
            return null;
        }
        return decoded;
    }

    private TimeSpan GetRetryDelay(int completedAttempt)
    {
        var multiplier = 1L << Math.Min(completedAttempt, 30);
        var delayMilliseconds = Math.Min(
            _maximumRetryDelay.TotalMilliseconds,
            _initialRetryDelay.TotalMilliseconds * multiplier);
        return TimeSpan.FromMilliseconds(delayMilliseconds);
    }

    private void ObserveRetryAfter(HttpResponseHeaders? headers)
    {
        var retryAfter = headers?.RetryAfter;
        var duration = retryAfter?.Delta ?? TimeSpan.Zero;
        if (retryAfter?.Date is { } retryAt)
        {
            duration = retryAt - _timeProvider.GetUtcNow();
            // A fast local wall clock must not erase an explicit server-relative floor.
            if (headers?.Date is { } serverDate && retryAt - serverDate > duration)
                duration = retryAt - serverDate;
        }
        if (duration <= TimeSpan.Zero)
            return;

        lock (_retryAfterSync)
        {
            var now = _timeProvider.GetTimestamp();
            // Already in-flight responses may extend a cooldown, never shorten it. Do not
            // retain response objects, credentials, or a timer for a long provider window.
            if (duration > GetRemainingRetryAfter(now))
            {
                _retryAfterDuration = duration;
                _retryAfterTimestamp = now;
            }
        }
    }

    // Caller holds _retryAfterSync. Wall-clock corrections cannot shorten this window.
    private TimeSpan GetRemainingRetryAfter(long now)
    {
        if (_retryAfterDuration <= TimeSpan.Zero)
            return TimeSpan.Zero;
        var elapsed = _timeProvider.GetElapsedTime(_retryAfterTimestamp, now);
        if (elapsed <= TimeSpan.Zero)
            return _retryAfterDuration;
        return elapsed >= _retryAfterDuration ? TimeSpan.Zero : _retryAfterDuration - elapsed;
    }

    private async Task WaitForRetryWindowAsync(TimeSpan backoff, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        var elapsed = TimeSpan.Zero;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan remaining;
            lock (_retryAfterSync)
                remaining = GetRemainingRetryAfter(_timeProvider.GetTimestamp());
            var delay = remaining > backoff ? remaining : backoff;
            if (delay <= TimeSpan.Zero)
                return;
            // The local bound is a waiting budget, not permission to retry before the
            // service's floor. Recovery probes and new calls share the same window.
            if (elapsed >= _maximumRetryDelay || delay > _maximumRetryDelay - elapsed)
                throw new DeveloperReceiptAuthenticationProviderUnavailableException();

            await _delay(delay, cancellationToken).ConfigureAwait(false);
            backoff = TimeSpan.Zero;
            elapsed = _timeProvider.GetElapsedTime(started);
        }
    }

    private static bool IsTransient(Exception exception) =>
        exception is TransientProviderTransportException or TransientProviderResponseException ||
        exception is AuthenticationFailedException authenticationFailed &&
            ContainsTransientTransport(authenticationFailed);

    private static MsalServiceException? FindCredentialServiceFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is MsalServiceException serviceFailure)
                return serviceFailure;
        }
        return null;
    }

    private static bool ContainsTransientTransport(Exception exception)
    {
        // A concrete non-transient token endpoint status must not become retryable merely
        // because a nested diagnostic contains a transport exception or a transient message.
        if (FindCredentialServiceFailure(exception) is not null)
            return false;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException)
                return true;
        }
        return false;
    }

    private static bool IsTransientStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or
            HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;

    // Cancellation is cooperative: a timer requests cancellation, while the monotonic
    // budget independently fences successful stage transitions and result publication.
    // This does not abandon an in-flight operation or release its retained concurrency slot.
    private readonly struct AttemptDeadline(
        TimeProvider clock,
        long started,
        TimeSpan timeout,
        CancellationToken callerToken,
        CancellationToken attemptToken)
    {
        internal void ThrowIfExpired()
        {
            callerToken.ThrowIfCancellationRequested();
            if (attemptToken.IsCancellationRequested || clock.GetElapsedTime(started) >= timeout)
                throw new TransientProviderTransportException();
        }
    }

    private sealed class TransientProviderTransportException : Exception;

    private sealed class TransientProviderResponseException : Exception;
}
