using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace CodingAgent.Infrastructure.Agents;

/// <summary>
/// Freezes the outbound proxy identity used by every OpenAI-compatible HTTP client.
/// An absent proxy explicitly disables environment-derived proxies rather than inheriting
/// process-level HTTP_PROXY/HTTPS_PROXY values.
/// </summary>
public static class OpenAITransportPolicy
{
    public const string FingerprintVersion = "openai-transport/v8";

    public static OpenAITransportDescriptor Resolve(
        string? configuredProxyEndpoint,
        bool requireEgressProxy)
    {
        if (string.IsNullOrWhiteSpace(configuredProxyEndpoint))
        {
            if (requireEgressProxy)
            {
                throw InvalidProxy(
                    "must be configured when OpenAI:RequireEgressProxy is enabled");
            }

            return CreateDescriptor(null);
        }

        var value = configuredProxyEndpoint.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var proxy) ||
            (proxy.Scheme != Uri.UriSchemeHttp && proxy.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(proxy.Host))
        {
            throw InvalidProxy("must be an absolute HTTP or HTTPS proxy authority");
        }

        if (!string.IsNullOrEmpty(proxy.UserInfo) ||
            proxy.GetLeftPart(UriPartial.Authority).Contains('@', StringComparison.Ordinal))
        {
            throw InvalidProxy("must not contain credentials");
        }

        if (!string.IsNullOrEmpty(proxy.Query) || !string.IsNullOrEmpty(proxy.Fragment))
            throw InvalidProxy("must not contain a query string or fragment");

        var escapedPath = proxy.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        if (!string.IsNullOrEmpty(escapedPath) && escapedPath != "/")
            throw InvalidProxy("must not contain a path");

        var host = proxy.HostNameType == UriHostNameType.IPv6
            ? $"[{proxy.IdnHost.ToLowerInvariant()}]"
            : proxy.IdnHost.ToLowerInvariant();
        var port = proxy.IsDefaultPort ? string.Empty : $":{proxy.Port}";
        var canonicalProxy = $"{proxy.Scheme.ToLowerInvariant()}://{host}{port}";
        return CreateDescriptor(new Uri(canonicalProxy, UriKind.Absolute));
    }

    public static bool TryResolve(
        string? configuredProxyEndpoint,
        bool requireEgressProxy,
        out OpenAITransportDescriptor? descriptor,
        out string? error)
    {
        try
        {
            descriptor = Resolve(configuredProxyEndpoint, requireEgressProxy);
            error = null;
            return true;
        }
        catch (InvalidOperationException exception)
        {
            descriptor = null;
            error = exception.Message;
            return false;
        }
    }

    private static OpenAITransportDescriptor CreateDescriptor(Uri? proxyEndpoint)
    {
        var canonicalProxy = proxyEndpoint?.AbsoluteUri.TrimEnd('/');
        var fingerprintMaterial = string.Join(
            '\n',
            FingerprintVersion,
            $"proxy={canonicalProxy ?? "direct"}",
            $"proxy-routing={(proxyEndpoint is null ? "direct-sockets" : "single-connect-tunnel")}",
            "ambient-proxy=false",
            "proxy-connect-http-version=1.1",
            "proxy-connect-automatic-retry=false",
            "proxy-connect-target-authority=idn-ascii-ipv6-bracketed",
            $"proxy-connect-response-header-limit-bytes={OpenAIProxyTunnelConnector.MaximumConnectResponseHeaderBytes.ToString(CultureInfo.InvariantCulture)}",
            "proxy-connect-response-version=http/1.0-or-http/1.1",
            "proxy-connect-response-status=final-2xx",
            "proxy-connect-response-headers=strict-ascii-token-no-obs-fold",
            "proxy-connect-response-body=forbidden",
            "proxy-connect-cancellation=dispose-socket",
            "proxy-tls-trust=system",
            "proxy-tls-hostname-validation=enabled",
            "proxy-tls-application-protocol=http/1.1",
            "proxy-tls-revocation=no-check",
            "proxy-client-certificate=none",
            $"connect-timeout-milliseconds={OpenAITransportRuntimePolicy.ConnectTimeout.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}",
            $"pooled-connection-lifetime-milliseconds={OpenAITransportRuntimePolicy.PooledConnectionLifetime.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}",
            $"pooled-connection-idle-timeout-milliseconds={OpenAITransportRuntimePolicy.PooledConnectionIdleTimeout.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}",
            $"response-drain-timeout-milliseconds={OpenAITransportRuntimePolicy.ResponseDrainTimeout.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}",
            $"maximum-response-drain-bytes={OpenAITransportRuntimePolicy.MaximumResponseDrainBytes.ToString(CultureInfo.InvariantCulture)}",
            $"maximum-response-header-kibibytes={OpenAITransportRuntimePolicy.MaximumResponseHeaderKibibytes.ToString(CultureInfo.InvariantCulture)}",
            $"maximum-request-body-bytes={OpenAITransportRuntimePolicy.MaximumRequestBodyBytes.ToString(CultureInfo.InvariantCulture)}",
            $"maximum-buffered-request-bytes={OpenAITransportRuntimePolicy.MaximumBufferedRequestBytes.ToString(CultureInfo.InvariantCulture)}",
            $"maximum-request-buffer-waiters={OpenAITransportRuntimePolicy.MaximumRequestBufferWaiters.ToString(CultureInfo.InvariantCulture)}",
            $"request-buffer-admission-timeout-milliseconds={OpenAITransportRuntimePolicy.RequestBufferAdmissionTimeout.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}",
            "request-buffer-admission=process-shared-weighted-fifo",
            "request-buffer-growth=fail-fast-transient-allocation-accounted",
            "request-buffer-lease=retained-until-content-disposal",
            "request-body-limit=pre-dispatch-bounded-buffer",
            "request-body-content-length=exact",
            "request-transfer-encoding=none",
            $"maximum-response-body-bytes={OpenAITransportRuntimePolicy.MaximumResponseBodyBytes.ToString(CultureInfo.InvariantCulture)}",
            $"maximum-buffered-response-bytes={OpenAITransportRuntimePolicy.MaximumBufferedResponseBytes.ToString(CultureInfo.InvariantCulture)}",
            $"maximum-response-buffer-waiters={OpenAITransportRuntimePolicy.MaximumResponseBufferWaiters.ToString(CultureInfo.InvariantCulture)}",
            $"response-buffer-admission-timeout-milliseconds={OpenAITransportRuntimePolicy.ResponseBufferAdmissionTimeout.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}",
            "response-buffer-admission=process-shared-full-limit-fifo",
            "response-buffer-lease=retained-until-content-disposal",
            "response-body-limit=content-length-and-bounded-copy",
            "allow-auto-redirect=false",
            "use-cookies=false",
            "use-default-credentials=false",
            "pre-authenticate=false",
            "automatic-decompression=none");
        var fingerprint = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintMaterial)))
            .ToLowerInvariant();
        return new OpenAITransportDescriptor(
            canonicalProxy,
            proxyEndpoint,
            OpenAITransportRuntimePolicy.MaximumRequestBodyBytes,
            OpenAITransportRuntimePolicy.MaximumBufferedRequestBytes,
            OpenAITransportRuntimePolicy.MaximumRequestBufferWaiters,
            OpenAITransportRuntimePolicy.RequestBufferAdmissionTimeout,
            OpenAITransportRuntimePolicy.MaximumResponseBodyBytes,
            OpenAITransportRuntimePolicy.MaximumBufferedResponseBytes,
            OpenAITransportRuntimePolicy.MaximumResponseBufferWaiters,
            OpenAITransportRuntimePolicy.ResponseBufferAdmissionTimeout,
            fingerprintMaterial,
            fingerprint);
    }

    private static InvalidOperationException InvalidProxy(string requirement) =>
        new($"OpenAI:EgressProxyEndpoint {requirement}; credentials, paths, query parameters, and fragments are forbidden.");
}

/// <summary>
/// Immutable startup evidence for the effective provider transport. The handler factory never
/// consults process proxy environment variables after this descriptor has been created.
/// </summary>
internal static class OpenAITransportRuntimePolicy
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan ResponseDrainTimeout = TimeSpan.FromSeconds(5);
    internal const int MaximumResponseDrainBytes = 64 * 1024;
    internal const int MaximumResponseHeaderKibibytes = 64;
    internal const int MaximumRequestBodyBytes = 16 * 1024 * 1024;
    internal const long MaximumBufferedRequestBytes = 64L * 1024 * 1024;
    internal const int MaximumRequestBufferWaiters = 64;
    internal static readonly TimeSpan RequestBufferAdmissionTimeout = TimeSpan.FromSeconds(5);
    internal const int MaximumResponseBodyBytes = 16 * 1024 * 1024;
    internal const long MaximumBufferedResponseBytes = 64L * 1024 * 1024;
    internal const int MaximumResponseBufferWaiters = 64;
    internal static readonly TimeSpan ResponseBufferAdmissionTimeout = TimeSpan.FromSeconds(5);
}

public sealed record OpenAITransportDescriptor(
    string? CanonicalProxyEndpoint,
    Uri? ProxyEndpoint,
    int MaximumRequestBodyBytes,
    long MaximumBufferedRequestBytes,
    int MaximumRequestBufferWaiters,
    TimeSpan RequestBufferAdmissionTimeout,
    int MaximumResponseBodyBytes,
    long MaximumBufferedResponseBytes,
    int MaximumResponseBufferWaiters,
    TimeSpan ResponseBufferAdmissionTimeout,
    string FingerprintMaterial,
    string TransportFingerprint)
{
    private readonly OpenAIRequestBufferBudget _requestBufferBudget = new(
        MaximumBufferedRequestBytes,
        MaximumRequestBufferWaiters,
        RequestBufferAdmissionTimeout);
    private readonly OpenAIResponseBufferBudget _responseBufferBudget = new(
        MaximumBufferedResponseBytes,
        MaximumResponseBufferWaiters,
        ResponseBufferAdmissionTimeout);

    public bool UsesEgressProxy => ProxyEndpoint is not null;

    public HttpMessageHandler CreatePrimaryHandler() =>
        new OpenAIRequestBodyLimitHandler(
            new OpenAIResponseBodyLimitHandler(
                CreateSocketsHandler(),
                MaximumResponseBodyBytes,
                _responseBufferBudget),
            MaximumRequestBodyBytes,
            _requestBufferBudget);

    internal SocketsHttpHandler CreateSocketsHandler()
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = OpenAITransportRuntimePolicy.ConnectTimeout,
            PooledConnectionLifetime = OpenAITransportRuntimePolicy.PooledConnectionLifetime,
            PooledConnectionIdleTimeout = OpenAITransportRuntimePolicy.PooledConnectionIdleTimeout,
            ResponseDrainTimeout = OpenAITransportRuntimePolicy.ResponseDrainTimeout,
            MaxResponseDrainSize = OpenAITransportRuntimePolicy.MaximumResponseDrainBytes,
            MaxResponseHeadersLength = OpenAITransportRuntimePolicy.MaximumResponseHeaderKibibytes,
            // Environment and platform proxy discovery stay disabled. A configured proxy uses a
            // single explicit CONNECT callback so SocketsHttpHandler cannot multiply an ambiguous
            // dropped CONNECT across its nested proxy/connection retry loops.
            UseProxy = false,
            Proxy = null,
            ConnectCallback = ProxyEndpoint is null
                ? null
                : (context, cancellationToken) => OpenAIProxyTunnelConnector.ConnectAsync(
                    ProxyEndpoint,
                    context.DnsEndPoint,
                    cancellationToken)
        };
    }
}

internal static class OpenAIProxyTunnelConnector
{
    internal const int MaximumConnectResponseHeaderBytes = 32 * 1024;

    public static async ValueTask<Stream> ConnectAsync(
        Uri proxyEndpoint,
        DnsEndPoint targetEndpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proxyEndpoint);
        ArgumentNullException.ThrowIfNull(targetEndpoint);

        Socket? socket = new(SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        Stream? stream = null;
        try
        {
            await socket.ConnectAsync(
                proxyEndpoint.IdnHost,
                proxyEndpoint.Port,
                cancellationToken).ConfigureAwait(false);
            stream = new NetworkStream(socket, ownsSocket: true);
            socket = null;

            if (proxyEndpoint.Scheme == Uri.UriSchemeHttps)
            {
                var tlsStream = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = tlsStream;
                await tlsStream.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = proxyEndpoint.IdnHost,
                        ApplicationProtocols = [SslApplicationProtocol.Http11],
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            await EstablishTunnelAsync(stream, targetEndpoint, cancellationToken).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            stream?.Dispose();
            socket?.Dispose();
            throw;
        }
    }

    private static async Task EstablishTunnelAsync(
        Stream stream,
        DnsEndPoint targetEndpoint,
        CancellationToken cancellationToken)
    {
        var authority = FormatAuthority(targetEndpoint);
        var request = Encoding.ASCII.GetBytes(
            $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nUser-Agent: CodingAgent/1.0\r\n\r\n");
        await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        var responseHeaders = await ReadResponseHeadersAsync(stream, cancellationToken).ConfigureAwait(false);
        ValidateResponseHeaders(responseHeaders);
    }

    private static string FormatAuthority(DnsEndPoint endpoint)
    {
        if (endpoint.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(endpoint.Host))
            throw InvalidConnectAuthority();

        string host;
        if (IPAddress.TryParse(endpoint.Host, out var address))
        {
            host = address.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{address}]"
                : address.ToString();
        }
        else
        {
            try
            {
                host = new IdnMapping().GetAscii(endpoint.Host).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                throw InvalidConnectAuthority();
            }

            if (Uri.CheckHostName(host) != UriHostNameType.Dns)
                throw InvalidConnectAuthority();
        }

        return $"{host}:{endpoint.Port.ToString(CultureInfo.InvariantCulture)}";
    }

    private static HttpRequestException InvalidConnectAuthority() =>
        new("OpenAI proxy CONNECT target authority is invalid.");

    private static async Task<byte[]> ReadResponseHeadersAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var response = new byte[MaximumConnectResponseHeaderBytes];
        var length = 0;
        while (length < response.Length)
        {
            var read = await stream.ReadAsync(
                response.AsMemory(length, 1),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new HttpRequestException(
                    "OpenAI egress proxy closed CONNECT before response headers completed.");
            }

            length += read;
            if (length >= 4 &&
                response[length - 4] == (byte)'\r' &&
                response[length - 3] == (byte)'\n' &&
                response[length - 2] == (byte)'\r' &&
                response[length - 1] == (byte)'\n')
            {
                return response[..length];
            }
        }

        throw new HttpRequestException(
            $"OpenAI egress proxy CONNECT response headers exceeded {MaximumConnectResponseHeaderBytes.ToString(CultureInfo.InvariantCulture)} bytes.");
    }

    private static void ValidateResponseHeaders(byte[] responseHeaders)
    {
        ValidateHeaderOctets(responseHeaders);
        var response = Encoding.ASCII.GetString(responseHeaders);
        var lines = response[..^4].Split("\r\n", StringSplitOptions.None);
        var statusLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (statusLine.Length < 2 ||
            (statusLine[0] != "HTTP/1.1" && statusLine[0] != "HTTP/1.0") ||
            statusLine[1].Length != 3 ||
            !int.TryParse(
                statusLine[1],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var statusCode))
        {
            throw new HttpRequestException("OpenAI egress proxy returned an invalid CONNECT status line.");
        }

        long? contentLength = null;
        for (var index = 1; index < lines.Length; index++)
        {
            var separator = lines[index].IndexOf(':');
            if (separator <= 0 ||
                lines[index][0] is ' ' or '\t' ||
                !lines[index].AsSpan(0, separator).ContainsOnlyHttpTokenCharacters())
            {
                throw new HttpRequestException("OpenAI egress proxy returned invalid CONNECT headers.");
            }

            var name = lines[index][..separator];
            var value = lines[index][(separator + 1)..].Trim(' ', '\t');
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                throw new HttpRequestException(
                    "OpenAI egress proxy CONNECT response must not use transfer encoding.");
            }

            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (contentLength is not null ||
                    !long.TryParse(
                        value,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var parsedLength) ||
                    parsedLength != 0)
                {
                    throw new HttpRequestException(
                        "OpenAI egress proxy CONNECT response must not contain a body.");
                }

                contentLength = parsedLength;
            }
        }

        if (statusCode is < 200 or > 299)
        {
            throw new HttpRequestException(
                $"OpenAI egress proxy CONNECT failed with HTTP {statusCode.ToString(CultureInfo.InvariantCulture)}.");
        }
    }

    private static void ValidateHeaderOctets(ReadOnlySpan<byte> responseHeaders)
    {
        for (var index = 0; index < responseHeaders.Length; index++)
        {
            var value = responseHeaders[index];
            if (value == (byte)'\r')
            {
                if (++index >= responseHeaders.Length || responseHeaders[index] != (byte)'\n')
                    throw InvalidConnectHeaders();
                continue;
            }

            if (value == (byte)'\n' ||
                (value < 0x20 && value != (byte)'\t') ||
                value > 0x7e)
            {
                throw InvalidConnectHeaders();
            }
        }
    }

    private static bool ContainsOnlyHttpTokenCharacters(this ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
            return false;

        foreach (var character in value)
        {
            if (!IsHttpTokenCharacter(character))
                return false;
        }

        return true;
    }

    private static bool IsHttpTokenCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) ||
        character is '!' or '#' or '%' or '&' or '*' or '+' or '-' or '.' or '^' or '_' or '|' or '~' ||
        character is (char)0x24 or (char)0x27 or (char)0x60;

    private static HttpRequestException InvalidConnectHeaders() =>
        new("OpenAI egress proxy returned invalid CONNECT headers.");
}

