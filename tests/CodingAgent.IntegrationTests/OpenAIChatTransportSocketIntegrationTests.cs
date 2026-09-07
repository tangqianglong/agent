using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel.ChatCompletion;

namespace CodingAgent.IntegrationTests;

/// <summary>
/// Exercises the production OpenAI/Semantic Kernel transport through the operating-system socket
/// stack. These tests deliberately do not replace live provider, TLS, proxy-tunnel, CNI, or billing
/// acceptance; they protect the local no-ambiguous-retry and no-redirect transport contract without
/// substituting an in-memory HttpMessageHandler.
/// </summary>
public sealed class OpenAIChatTransportSocketIntegrationTests
{
    private static readonly TimeSpan ProviderCallTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(500, "Internal Server Error", false)]
    [InlineData(429, "Too Many Requests", true)]
    public async Task ProductionTransport_DoesNotRetryAmbiguousHttpFailure(
        int statusCode,
        string reasonPhrase,
        bool includeRetryAfter)
    {
        await using var server = LoopbackHttpServer.Start(async (request, requestNumber, stream, cancellationToken) =>
        {
            if (requestNumber == 1)
            {
                var headers = includeRetryAfter
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Retry-After"] = "0"
                    }
                    : null;
                await WriteResponseAsync(
                    stream,
                    statusCode,
                    reasonPhrase,
                    headers,
                    "{\"error\":{\"message\":\"ambiguous provider failure\",\"type\":\"server_error\"}}",
                    cancellationToken);
                return;
            }

            await WriteSuccessAsync(stream, cancellationToken);
        });

        await InvokeAndExpectFailureAsync(
            new Uri(server.BaseUri, "v1").AbsoluteUri,
            proxyEndpoint: null);

        server.ThrowIfFaulted();
        var request = Assert.Single(server.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/v1/chat/completions", request.Target);
        Assert.Equal("HTTP/1.1", request.ProtocolVersion);
        Assert.True(request.BodyLength > 0);
    }

    [Fact]
    public async Task ProductionTransport_DoesNotResendPostAfterPeerDropsCompletedRequest()
    {
        await using var server = LoopbackHttpServer.Start(async (request, requestNumber, stream, cancellationToken) =>
        {
            if (requestNumber == 1)
            {
                // The harness has already consumed the complete request body. Closing this socket
                // models the provider accepting a potentially billable operation and disappearing
                // before an authoritative response reaches the caller.
                return;
            }

            await WriteSuccessAsync(stream, cancellationToken);
        });

        await InvokeAndExpectFailureAsync(
            new Uri(server.BaseUri, "v1").AbsoluteUri,
            proxyEndpoint: null);

        server.ThrowIfFaulted();
        var request = Assert.Single(server.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/v1/chat/completions", request.Target);
        Assert.Equal("HTTP/1.1", request.ProtocolVersion);
        Assert.True(request.BodyLength > 0);
    }

    [Fact]
    public async Task ProductionTransport_RejectsDeclaredResponseBodyAboveFrozenLimitWithoutRetry()
    {
        await using var server = LoopbackHttpServer.Start(async (request, requestNumber, stream, cancellationToken) =>
        {
            if (requestNumber == 1)
            {
                var declaredLength = OpenAITransportRuntimePolicy.MaximumResponseBodyBytes + 1L;
                var headerBytes = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
                    $"Content-Length: {declaredLength.ToString(CultureInfo.InvariantCulture)}\r\n" +
                    "Connection: close\r\n\r\n");
                await stream.WriteAsync(headerBytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                return;
            }

            await WriteSuccessAsync(stream, cancellationToken);
        });

        await InvokeAndExpectFailureAsync(
            new Uri(server.BaseUri, "v1").AbsoluteUri,
            proxyEndpoint: null);

        server.ThrowIfFaulted();
        var request = Assert.Single(server.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/v1/chat/completions", request.Target);
    }

    [Fact]
    public async Task ProductionTransport_RejectsOversizedSdkRequestBeforeOpeningProviderConnection()
    {
        await using var server = LoopbackHttpServer.Start(
            (request, requestNumber, stream, cancellationToken) => WriteSuccessAsync(stream, cancellationToken));
        var oversizedPrompt = new string(
            'x',
            OpenAITransportRuntimePolicy.MaximumRequestBodyBytes + 1);

        var error = await InvokeAndExpectFailureAsync(
            new Uri(server.BaseUri, "v1").AbsoluteUri,
            proxyEndpoint: null,
            userPrompt: oversizedPrompt);

        var bodyLimit = FindException<OpenAIRequestBodyLimitExceededException>(error);
        Assert.NotNull(bodyLimit);
        Assert.Equal(OpenAITransportRuntimePolicy.MaximumRequestBodyBytes, bodyLimit.MaximumBytes);
        Assert.True(bodyLimit.ObservedBytes > bodyLimit.MaximumBytes);
        server.ThrowIfFaulted();
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ProductionTransport_SendsExactLimitBodyOnceWithContentLengthAndNoChunking()
    {
        await using var server = LoopbackHttpServer.Start(
            (request, requestNumber, stream, cancellationToken) => WriteSuccessAsync(stream, cancellationToken));
        var transport = OpenAITransportPolicy.Resolve(null, requireEgressProxy: false);
        using var client = new HttpClient(transport.CreatePrimaryHandler())
        {
            Timeout = ProviderCallTimeout
        };
        using var content = new ByteArrayContent(
            new byte[OpenAITransportRuntimePolicy.MaximumRequestBodyBytes]);

        using var response = await client.PostAsync(server.BaseUri, content, CancellationToken.None);

        response.EnsureSuccessStatusCode();
        server.ThrowIfFaulted();
        var request = Assert.Single(server.Requests);
        Assert.Equal(OpenAITransportRuntimePolicy.MaximumRequestBodyBytes, request.BodyLength);
        Assert.Contains("Content-Length", request.HeaderNames);
        Assert.DoesNotContain("Transfer-Encoding", request.HeaderNames);
    }

    [Theory]
    [InlineData(307, "Temporary Redirect")]
    [InlineData(308, "Permanent Redirect")]
    public async Task ProductionTransport_DoesNotFollowRedirectForProviderPost(
        int statusCode,
        string reasonPhrase)
    {
        await using var redirectTarget = LoopbackHttpServer.Start(
            (request, requestNumber, stream, cancellationToken) =>
                WriteSuccessAsync(stream, cancellationToken));
        await using var provider = LoopbackHttpServer.Start(async (request, requestNumber, stream, cancellationToken) =>
        {
            var redirectUri = new Uri(redirectTarget.BaseUri, "redirected/chat/completions");
            await WriteResponseAsync(
                stream,
                statusCode,
                reasonPhrase,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Location"] = redirectUri.AbsoluteUri
                },
                body: string.Empty,
                cancellationToken);
        });

        await InvokeAndExpectFailureAsync(
            new Uri(provider.BaseUri, "v1").AbsoluteUri,
            proxyEndpoint: null);

        provider.ThrowIfFaulted();
        redirectTarget.ThrowIfFaulted();
        var request = Assert.Single(provider.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/v1/chat/completions", request.Target);
        Assert.Equal("HTTP/1.1", request.ProtocolVersion);
        Assert.Empty(redirectTarget.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionTransport_UsesFrozenProxyAndDoesNotRetryFailedConnectTunnel(
        bool dropTunnelWithoutResponse)
    {
        await using var proxy = LoopbackHttpServer.Start(async (request, requestNumber, stream, cancellationToken) =>
        {
            if (dropTunnelWithoutResponse)
                return;

            await WriteResponseAsync(
                stream,
                502,
                "Bad Gateway",
                headers: null,
                body: string.Empty,
                cancellationToken);
        });

        await InvokeAndExpectFailureAsync(
            "https://provider.invalid/v1",
            proxy.BaseUri.AbsoluteUri.TrimEnd('/'));

        proxy.ThrowIfFaulted();
        var request = Assert.Single(proxy.Requests);
        Assert.Equal("CONNECT", request.Method);
        Assert.Equal("provider.invalid:443", request.Target);
        Assert.Equal("HTTP/1.1", request.ProtocolVersion);
        Assert.Equal(0, request.BodyLength);
    }

    [Fact]
    public async Task ProductionTransport_DoesNotRetryUntrustedHttpsProxyTlsHandshake()
    {
        await using var proxy = SelfSignedTlsProxy.Start();

        await InvokeAndExpectFailureAsync(
            "https://provider.invalid/v1",
            proxy.ProxyUri.AbsoluteUri.TrimEnd('/'));

        await Task.Delay(TimeSpan.FromMilliseconds(100));
        proxy.ThrowIfFaulted();
        Assert.Equal(1, proxy.ConnectionCount);
    }

    [Theory]
    [InlineData("https://[::1]:4443/v1", "[::1]:4443")]
    [InlineData("https://bücher.example:4443/v1", "xn--bcher-kva.example:4443")]
    public async Task ProductionTransport_FormatsCanonicalConnectAuthorityWithoutRetry(
        string providerEndpoint,
        string expectedAuthority)
    {
        await using var proxy = LoopbackHttpServer.Start((request, requestNumber, stream, cancellationToken) =>
            WriteResponseAsync(
                stream,
                502,
                "Bad Gateway",
                headers: null,
                body: string.Empty,
                cancellationToken));

        await InvokeAndExpectFailureAsync(
            providerEndpoint,
            proxy.BaseUri.AbsoluteUri.TrimEnd('/'));

        proxy.ThrowIfFaulted();
        var request = Assert.Single(proxy.Requests);
        Assert.Equal("CONNECT", request.Method);
        Assert.Equal(expectedAuthority, request.Target);
    }

    [Theory]
    [InlineData("invalid-header-name")]
    [InlineData("nul-header-value")]
    [InlineData("non-ascii-header-value")]
    [InlineData("obsolete-header-fold")]
    [InlineData("transfer-encoding")]
    [InlineData("nonzero-content-length")]
    [InlineData("duplicate-content-length")]
    [InlineData("informational-status")]
    [InlineData("proxy-auth-required")]
    public async Task ProductionTransport_RejectsMalformedOrNonFinalConnectResponseWithoutRetry(
        string scenario)
    {
        await using var proxy = LoopbackHttpServer.Start(async (request, requestNumber, stream, cancellationToken) =>
        {
            var response = CreateInvalidConnectResponse(scenario);
            await stream.WriteAsync(response, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        });

        await InvokeAndExpectFailureAsync(
            "https://provider.invalid/v1",
            proxy.BaseUri.AbsoluteUri.TrimEnd('/'));

        proxy.ThrowIfFaulted();
        var request = Assert.Single(proxy.Requests);
        Assert.Equal("CONNECT", request.Method);
        Assert.Equal("provider.invalid:443", request.Target);
    }

    [Fact]
    public async Task ProductionTransport_RejectsOversizedConnectResponseHeadersWithoutRetry()
    {
        await using var proxy = LoopbackHttpServer.Start(async (request, requestNumber, stream, cancellationToken) =>
        {
            var prefix = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nX-Fill: ");
            var fill = new byte[(32 * 1024) + 1];
            Array.Fill(fill, (byte)'a');
            await stream.WriteAsync(prefix, cancellationToken);
            await stream.WriteAsync(fill, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        });

        await InvokeAndExpectFailureAsync(
            "https://provider.invalid/v1",
            proxy.BaseUri.AbsoluteUri.TrimEnd('/'));

        proxy.ThrowIfFaulted();
        Assert.Single(proxy.Requests);
    }

    [Fact]
    public async Task ProxyTunnelCancellation_ClosesSocketWhileConnectResponseIsPending()
    {
        var requestObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var proxy = LoopbackHttpServer.Start(async (request, requestNumber, stream, cancellationToken) =>
        {
            requestObserved.TrySetResult();
            var buffer = new byte[1];
            while (await stream.ReadAsync(buffer, cancellationToken) != 0)
            {
                // The client must not send provider bytes before the CONNECT response succeeds.
            }
            peerClosed.TrySetResult();
        });
        using var timeout = new CancellationTokenSource(ProviderCallTimeout);
        var connect = OpenAIProxyTunnelConnector.ConnectAsync(
            proxy.BaseUri,
            new DnsEndPoint("provider.invalid", 443),
            timeout.Token).AsTask();

        await requestObserved.Task.WaitAsync(ProviderCallTimeout);
        timeout.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        await peerClosed.Task.WaitAsync(ProviderCallTimeout);
        proxy.ThrowIfFaulted();
        Assert.Single(proxy.Requests);
    }

    private static byte[] CreateInvalidConnectResponse(string scenario)
    {
        var response = scenario switch
        {
            "invalid-header-name" => "HTTP/1.1 200 OK\r\nBad Name: value\r\n\r\n",
            "nul-header-value" => "HTTP/1.1 200 OK\r\nX-Test: before\0after\r\n\r\n",
            "non-ascii-header-value" => "HTTP/1.1 200 OK\r\nX-Test: \u00ff\r\n\r\n",
            "obsolete-header-fold" => "HTTP/1.1 200 OK\r\nX-Test: value\r\n continuation\r\n\r\n",
            "transfer-encoding" => "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n",
            "nonzero-content-length" => "HTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\n",
            "duplicate-content-length" => "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nContent-Length: 0\r\n\r\n",
            "informational-status" => "HTTP/1.1 100 Continue\r\n\r\n",
            "proxy-auth-required" => "HTTP/1.1 407 Proxy Authentication Required\r\n\r\n",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown CONNECT response scenario.")
        };
        return Encoding.Latin1.GetBytes(response);
    }

    private static async Task<Exception> InvokeAndExpectFailureAsync(
        string endpoint,
        string? proxyEndpoint,
        string userPrompt = "Return a short reply.")
    {
        var options = new OpenAIOptions
        {
            ApiKey = "integration-test-secret",
            Endpoint = endpoint,
            EgressProxyEndpoint = proxyEndpoint,
            RequireEgressProxy = proxyEndpoint is not null
        };
        var endpointDescriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var transportDescriptor = OpenAITransportPolicy.Resolve(
            options.EgressProxyEndpoint,
            options.RequireEgressProxy);
        var factory = new AgentKernelFactory(
            options,
            endpointDescriptor,
            transportDescriptor,
            NullLogger<OpenAICompatibilityHandler>.Instance);
        var instance = factory.Create("test-model", "socket-failure-injection");
        using var transportLifetime = instance.TransportLifetime;
        var history = new ChatHistory();
        history.AddUserMessage(userPrompt);
        using var timeout = new CancellationTokenSource(ProviderCallTimeout);

        var exception = await Assert.ThrowsAnyAsync<Exception>(() =>
            instance.Context.ChatCompletionService.GetChatMessageContentAsync(
                history,
                executionSettings: null,
                instance.Context.Kernel,
                timeout.Token));

        Assert.False(
            timeout.IsCancellationRequested,
            $"The real-socket provider call exceeded the bounded {ProviderCallTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} second test timeout.");
        return exception;
    }

    private static TException? FindException<TException>(Exception exception, int depth = 0)
        where TException : Exception
    {
        if (depth > 16)
            return null;
        if (exception is TException match)
            return match;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                var innerMatch = FindException<TException>(inner, depth + 1);
                if (innerMatch is not null)
                    return innerMatch;
            }
        }

        return exception.InnerException is null
            ? null
            : FindException<TException>(exception.InnerException, depth + 1);
    }

    private static Task WriteSuccessAsync(NetworkStream stream, CancellationToken cancellationToken) =>
        WriteResponseAsync(
            stream,
            200,
            "OK",
            headers: null,
            """
            {
              "id": "chatcmpl-socket-integration",
              "object": "chat.completion",
              "created": 0,
              "model": "test-model",
              "choices": [
                {
                  "index": 0,
                  "message": { "role": "assistant", "content": "ok" },
                  "finish_reason": "stop"
                }
              ],
              "usage": { "prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2 }
            }
            """,
            cancellationToken);

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        IReadOnlyDictionary<string, string>? headers,
        string body,
        CancellationToken cancellationToken)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var response = new StringBuilder()
            .Append("HTTP/1.1 ")
            .Append(statusCode.ToString(CultureInfo.InvariantCulture))
            .Append(' ')
            .Append(reasonPhrase)
            .Append("\r\nContent-Type: application/json\r\nContent-Length: ")
            .Append(bodyBytes.Length.ToString(CultureInfo.InvariantCulture))
            .Append("\r\nConnection: close\r\n");
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
                response.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        response.Append("\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(response.ToString());
        await stream.WriteAsync(headerBytes, cancellationToken);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private sealed record SafeHttpRequest(
        string Method,
        string Target,
        string ProtocolVersion,
        long BodyLength,
        IReadOnlyList<string> HeaderNames);

    private sealed class SelfSignedTlsProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly X509Certificate2 _certificate;
        private readonly Task _acceptLoop;
        private Exception? _backgroundFailure;
        private int _connectionCount;

        private SelfSignedTlsProxy()
        {
            _certificate = CreateCertificate();
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(backlog: 8);
            var endpoint = (IPEndPoint)_listener.LocalEndpoint;
            ProxyUri = new Uri($"https://127.0.0.1:{endpoint.Port.ToString(CultureInfo.InvariantCulture)}/");
            _acceptLoop = AcceptLoopAsync();
        }

        public Uri ProxyUri { get; }
        public int ConnectionCount => Volatile.Read(ref _connectionCount);

        public static SelfSignedTlsProxy Start() => new();

        public void ThrowIfFaulted()
        {
            var failure = Volatile.Read(ref _backgroundFailure);
            if (failure is not null)
                throw new InvalidOperationException("The self-signed TLS proxy harness failed.", failure);
        }

        public async ValueTask DisposeAsync()
        {
            _shutdown.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
                // Expected when shutdown interrupts listener or TLS I/O.
            }
            catch (TimeoutException)
            {
                // Do not allow a broken test peer to hang cleanup.
            }
            finally
            {
                _certificate.Dispose();
                _shutdown.Dispose();
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_shutdown.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    Volatile.Write(ref _backgroundFailure, exception);
                    return;
                }

                Interlocked.Increment(ref _connectionCount);
                try
                {
                    using (client)
                    using (var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false))
                    {
                        await tls.AuthenticateAsServerAsync(
                            new SslServerAuthenticationOptions
                            {
                                ServerCertificate = _certificate,
                                ClientCertificateRequired = false,
                                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                                ApplicationProtocols = [SslApplicationProtocol.Http11]
                            },
                            _shutdown.Token);

                        var buffer = new byte[1];
                        while (await tls.ReadAsync(buffer, _shutdown.Token) != 0)
                        {
                            // A rejecting client may send a TLS alert before closing.
                        }
                    }
                }
                catch (AuthenticationException)
                {
                    // Expected because the client must reject this untrusted test certificate.
                }
                catch (IOException)
                {
                    // Expected when the client closes immediately after certificate rejection.
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    Volatile.Write(ref _backgroundFailure, exception);
                    return;
                }
            }
        }

        private static X509Certificate2 CreateCertificate()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=untrusted-proxy.invalid",
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(false, false, 0, critical: true));
            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
            var enhancedKeyUsage = new OidCollection
            {
                new("1.3.6.1.5.5.7.3.1")
            };
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(enhancedKeyUsage, critical: true));
            var subjectAlternativeName = new SubjectAlternativeNameBuilder();
            subjectAlternativeName.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(subjectAlternativeName.Build(critical: true));
            return request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-1),
                DateTimeOffset.UtcNow.AddMinutes(10));
        }
    }

    private sealed class LoopbackHttpServer : IAsyncDisposable
    {
        private const int MaximumHeaderBytes = 64 * 1024;
        private const int MaximumBodyBytes = OpenAITransportRuntimePolicy.MaximumRequestBodyBytes;
        private const int MaximumLineBytes = 8 * 1024;

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Func<SafeHttpRequest, int, NetworkStream, CancellationToken, Task> _handler;
        private readonly object _requestsSync = new();
        private readonly List<SafeHttpRequest> _requests = [];
        private readonly Task _acceptLoop;
        private Exception? _backgroundFailure;
        private int _requestCount;

        private LoopbackHttpServer(
            Func<SafeHttpRequest, int, NetworkStream, CancellationToken, Task> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(backlog: 8);
            var endpoint = (IPEndPoint)_listener.LocalEndpoint;
            BaseUri = new Uri($"http://127.0.0.1:{endpoint.Port.ToString(CultureInfo.InvariantCulture)}/");
            _acceptLoop = AcceptLoopAsync();
        }

        public Uri BaseUri { get; }

        public IReadOnlyList<SafeHttpRequest> Requests
        {
            get
            {
                lock (_requestsSync)
                    return [.. _requests];
            }
        }

        public static LoopbackHttpServer Start(
            Func<SafeHttpRequest, int, NetworkStream, CancellationToken, Task> handler) =>
            new(handler);

        public void ThrowIfFaulted()
        {
            var failure = Volatile.Read(ref _backgroundFailure);
            if (failure is not null)
                throw new InvalidOperationException("The loopback HTTP harness failed.", failure);
        }

        public async ValueTask DisposeAsync()
        {
            _shutdown.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
                // Expected when shutdown interrupts AcceptTcpClientAsync or request reads.
            }
            catch (TimeoutException)
            {
                // Do not allow a broken test peer to hang the test process during cleanup.
            }
            finally
            {
                _shutdown.Dispose();
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_shutdown.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    Volatile.Write(ref _backgroundFailure, exception);
                    return;
                }

                try
                {
                    using (client)
                    {
                        client.NoDelay = true;
                        var stream = client.GetStream();
                        var request = await ReadRequestAsync(stream, _shutdown.Token);
                        if (request is null)
                            continue;

                        var requestNumber = Interlocked.Increment(ref _requestCount);
                        lock (_requestsSync)
                            _requests.Add(request);
                        await _handler(request, requestNumber, stream, _shutdown.Token);
                    }
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (IOException) when (_shutdown.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    Volatile.Write(ref _backgroundFailure, exception);
                    return;
                }
            }
        }

        private static async Task<SafeHttpRequest?> ReadRequestAsync(
            NetworkStream stream,
            CancellationToken cancellationToken)
        {
            using var headerBuffer = new MemoryStream();
            var singleByte = new byte[1];
            while (headerBuffer.Length < MaximumHeaderBytes)
            {
                var read = await stream.ReadAsync(singleByte, cancellationToken);
                if (read == 0)
                {
                    if (headerBuffer.Length == 0)
                        return null;
                    throw new IOException("Peer closed before completing HTTP headers.");
                }

                headerBuffer.WriteByte(singleByte[0]);
                if (EndsWithHeaderTerminator(headerBuffer))
                    break;
            }

            if (!EndsWithHeaderTerminator(headerBuffer))
                throw new InvalidDataException($"HTTP headers exceeded {MaximumHeaderBytes} bytes.");

            var headerText = Encoding.ASCII.GetString(headerBuffer.ToArray());
            var lines = headerText[..^4].Split("\r\n", StringSplitOptions.None);
            var requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (requestLine.Length != 3 || !requestLine[2].StartsWith("HTTP/", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid HTTP request line.");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 1; index < lines.Length; index++)
            {
                var separator = lines[index].IndexOf(':');
                if (separator <= 0)
                    throw new InvalidDataException("Invalid HTTP request header.");

                var name = lines[index][..separator].Trim();
                var value = lines[index][(separator + 1)..].Trim();
                headers[name] = headers.TryGetValue(name, out var existing)
                    ? $"{existing},{value}"
                    : value;
            }

            if (headers.TryGetValue("Expect", out var expect) &&
                expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
            {
                await stream.WriteAsync(
                    "HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(),
                    cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            long bodyLength;
            if (headers.TryGetValue("Transfer-Encoding", out var transferEncoding) &&
                transferEncoding.Split(',').Any(value =>
                    string.Equals(value.Trim(), "chunked", StringComparison.OrdinalIgnoreCase)))
            {
                bodyLength = await ConsumeChunkedBodyAsync(stream, cancellationToken);
            }
            else if (headers.TryGetValue("Content-Length", out var contentLengthValue))
            {
                if (!long.TryParse(
                        contentLengthValue,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out bodyLength) ||
                    bodyLength < 0 ||
                    bodyLength > MaximumBodyBytes)
                {
                    throw new InvalidDataException("Invalid or oversized HTTP Content-Length.");
                }

                await ConsumeExactlyAsync(stream, bodyLength, cancellationToken);
            }
            else
            {
                bodyLength = 0;
            }

            return new SafeHttpRequest(
                requestLine[0],
                requestLine[1],
                requestLine[2],
                bodyLength,
                headers.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        }

        private static async Task<long> ConsumeChunkedBodyAsync(
            NetworkStream stream,
            CancellationToken cancellationToken)
        {
            long total = 0;
            while (true)
            {
                var chunkLine = await ReadAsciiLineAsync(stream, cancellationToken);
                var extensionSeparator = chunkLine.IndexOf(';');
                var sizeText = extensionSeparator < 0 ? chunkLine : chunkLine[..extensionSeparator];
                if (!long.TryParse(
                        sizeText.Trim(),
                        NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture,
                        out var chunkSize) ||
                    chunkSize < 0 ||
                    total + chunkSize > MaximumBodyBytes)
                {
                    throw new InvalidDataException("Invalid or oversized HTTP chunk.");
                }

                if (chunkSize == 0)
                {
                    while ((await ReadAsciiLineAsync(stream, cancellationToken)).Length != 0)
                    {
                        // Consume bounded trailer lines without retaining possibly sensitive values.
                    }
                    return total;
                }

                await ConsumeExactlyAsync(stream, chunkSize, cancellationToken);
                total += chunkSize;
                if ((await ReadAsciiLineAsync(stream, cancellationToken)).Length != 0)
                    throw new InvalidDataException("Invalid HTTP chunk terminator.");
            }
        }

        private static async Task ConsumeExactlyAsync(
            NetworkStream stream,
            long bytesToConsume,
            CancellationToken cancellationToken)
        {
            var buffer = new byte[16 * 1024];
            while (bytesToConsume > 0)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, bytesToConsume)),
                    cancellationToken);
                if (read == 0)
                    throw new IOException("Peer closed before completing the HTTP request body.");
                bytesToConsume -= read;
            }
        }

        private static async Task<string> ReadAsciiLineAsync(
            NetworkStream stream,
            CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            var singleByte = new byte[1];
            var sawCarriageReturn = false;
            while (buffer.Length < MaximumLineBytes)
            {
                var read = await stream.ReadAsync(singleByte, cancellationToken);
                if (read == 0)
                    throw new IOException("Peer closed before completing an HTTP line.");

                if (sawCarriageReturn)
                {
                    if (singleByte[0] != (byte)'\n')
                        throw new InvalidDataException("HTTP line used an invalid terminator.");
                    return Encoding.ASCII.GetString(buffer.ToArray());
                }

                if (singleByte[0] == (byte)'\r')
                {
                    sawCarriageReturn = true;
                    continue;
                }

                buffer.WriteByte(singleByte[0]);
            }

            throw new InvalidDataException($"HTTP line exceeded {MaximumLineBytes} bytes.");
        }

        private static bool EndsWithHeaderTerminator(MemoryStream buffer)
        {
            if (buffer.Length < 4)
                return false;
            var bytes = buffer.GetBuffer();
            var offset = (int)buffer.Length - 4;
            return bytes[offset] == (byte)'\r' &&
                   bytes[offset + 1] == (byte)'\n' &&
                   bytes[offset + 2] == (byte)'\r' &&
                   bytes[offset + 3] == (byte)'\n';
        }
    }
}
