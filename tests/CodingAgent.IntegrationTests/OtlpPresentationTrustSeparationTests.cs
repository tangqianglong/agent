using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class OtlpPresentationTrustSeparationTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task ActualFactoryHttpsBoundaryRejectsPlaintextBeforeNetworkOrSerialization(
        bool synchronous, bool relativeUri, bool ecdsa)
    {
        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var peerTask = ReceivePlaintextBoundaryProbeAsync(listener, deadline.Token);
        try
        {
            using var client = fixture.Factory()();
            var authority = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            client.BaseAddress = new Uri(authority);
            // Synthetic secrets: neither URI, header nor body may escape on the HTTP wire or exception.
            var path = "boundary?token=synthetic-query-secret";
            using var request = new HttpRequestMessage(HttpMethod.Post,
                relativeUri ? new Uri(path, UriKind.Relative) : new Uri(authority + path));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", "synthetic-header-secret");
            using var content = new BoundaryProbeContent();
            request.Content = content;
            var error = await Xunit.Record.ExceptionAsync(async () =>
            {
                using var response = synchronous
                    ? client.Send(request, deadline.Token)
                    : await client.SendAsync(request, deadline.Token);
            });
            // Preserve affirmative red evidence, not just an exception type or a refused connection.
            var observed = peerTask.IsCompletedSuccessfully ? await peerTask : string.Empty;
            Console.WriteLine($"boundary synchronous={synchronous};relativeUri={relativeUri};" +
                $"serializationCalls={content.SerializationCalls};cleartextBytes={observed.Length};" +
                $"headerLeaked={observed.Contains("synthetic-header-secret", StringComparison.Ordinal)};" +
                $"bodyLeaked={observed.Contains("synthetic-body-secret", StringComparison.Ordinal)}");
            var rejected = Assert.IsType<HttpRequestException>(error);
            Assert.Equal("Configured OTLP mutual TLS transport requires an absolute HTTPS request URI.", rejected.Message);
            Assert.Null(rejected.InnerException);
            Assert.Equal(0, content.SerializationCalls);
            Assert.False(peerTask.IsCompleted, "A rejected HTTP request must not establish a TCP connection.");
        }
        finally
        {
            await deadline.CancelAsync();
            listener.Stop();
            try { await peerTask; }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException) { }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ActualFactoryHttpsBoundaryAllowsAuthenticatedTls(bool synchronous, bool ecdsa)
    {
        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var peerTask = ServeAsync(listener, fixture, deadline.Token);
        try
        {
            using var client = fixture.Factory()();
            // A relative signal path resolved against HTTPS must continue working.
            client.BaseAddress = new Uri($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            using var request = new HttpRequestMessage(HttpMethod.Get, "v1/traces");
            using var response = synchronous
                ? client.Send(request, deadline.Token)
                : await client.SendAsync(request, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("OK", await response.Content.ReadAsStringAsync(deadline.Token));
            var peer = await peerTask;
            Assert.True(peer.RequestReceived);
            Assert.Equal(SslProtocols.Tls12, peer.Protocol);
            Assert.Null(peer.FailureType);
            // This peer pins the leaf; this control is not evidence of full issuer delivery.
            Assert.Empty(fixture.FindGeneratedCertificatesInNativeAuthorityStores());
        }
        finally
        {
            await deadline.CancelAsync();
            listener.Stop();
            try { await peerTask; }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException) { }
        }
    }

    [Theory]
    [InlineData(false, "request-host")]
    [InlineData(false, "matching-host")]
    [InlineData(false, "default-host")]
    [InlineData(false, "raw-host")]
    [InlineData(false, "invalid-raw-host")]
    [InlineData(false, "empty-raw-host")]
    [InlineData(false, "userinfo")]
    [InlineData(false, "query")]
    [InlineData(false, "fragment")]
    [InlineData(false, "relative-query")]
    [InlineData(false, "relative-fragment")]
    [InlineData(true, "request-host")]
    [InlineData(true, "matching-host")]
    [InlineData(true, "default-host")]
    [InlineData(true, "raw-host")]
    [InlineData(true, "invalid-raw-host")]
    [InlineData(true, "empty-raw-host")]
    [InlineData(true, "userinfo")]
    [InlineData(true, "query")]
    [InlineData(true, "fragment")]
    [InlineData(true, "relative-query")]
    [InlineData(true, "relative-fragment")]
    public async Task ActualFactoryAuthorityBoundaryRejectsBeforeNetworkOrSerialization(
        bool synchronous, string kind)
    {
        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerTask = ServeAuthorityBoundaryProbeAsync(listener, fixture, connected, deadline.Token);
        try
        {
            using var client = fixture.Factory()();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var authority = $"https://127.0.0.1:{port}/";
            client.BaseAddress = new Uri(authority);
            var uri = kind switch
            {
                "userinfo" => new Uri($"https://synthetic-user:synthetic-password@127.0.0.1:{port}/v1/traces"),
                "query" => new Uri(authority + "v1/traces?token=synthetic-query-secret"),
                "fragment" => new Uri(authority + "v1/traces#synthetic-fragment-secret"),
                "relative-query" => new Uri("v1/traces?token=synthetic-query-secret", UriKind.Relative),
                "relative-fragment" => new Uri("v1/traces#synthetic-fragment-secret", UriKind.Relative),
                _ => new Uri(authority + "v1/traces")
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            switch (kind)
            {
                case "request-host": request.Headers.Host = "localhost"; break;
                case "matching-host": request.Headers.Host = $"127.0.0.1:{port}"; break;
                case "default-host": client.DefaultRequestHeaders.Host = "localhost"; break;
                case "raw-host": Assert.True(request.Headers.TryAddWithoutValidation("hOsT", "localhost")); break;
                case "invalid-raw-host": Assert.True(request.Headers.TryAddWithoutValidation("Host", "synthetic-host-secret/invalid")); break;
                case "empty-raw-host": Assert.True(request.Headers.TryAddWithoutValidation("Host", "")); break;
            }
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", "synthetic-header-secret");
            using var content = new BoundaryProbeContent();
            request.Content = content;
            var error = await Xunit.Record.ExceptionAsync(async () =>
            {
                using var response = synchronous
                    ? client.Send(request, deadline.Token)
                    : await client.SendAsync(request, deadline.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            });
            var peer = peerTask.IsCompletedSuccessfully ? await peerTask : null;
            var diagnostic = $"kind={kind};synchronous={synchronous};connected={connected.Task.IsCompleted};" +
                $"serializationCalls={content.SerializationCalls};requestReceived={peer is not null};" +
                $"sniLocalhost={peer?.Sni == "localhost"};" +
                $"bodyReceived={peer?.Request.Contains("synthetic-body-secret", StringComparison.Ordinal) == true}";
            Console.WriteLine(diagnostic);
            Assert.True(error is HttpRequestException, diagnostic);
            var rejected = Assert.IsType<HttpRequestException>(error);
            Assert.Equal("Configured OTLP mutual TLS transport forbids URI user information, query, fragment, and explicit Host headers.", rejected.Message);
            Assert.Null(rejected.InnerException);
            Assert.DoesNotContain("synthetic-", rejected.ToString(), StringComparison.Ordinal);
            Assert.Equal(0, content.SerializationCalls);
            Assert.False(connected.Task.IsCompleted, diagnostic);
            Assert.False(listener.Pending());
            Assert.Empty(fixture.FindGeneratedCertificatesInNativeAuthorityStores());
        }
        finally
        {
            await deadline.CancelAsync();
            listener.Stop();
            try { await peerTask; }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or IOException or AuthenticationException) { }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ActualFactoryAuthorityBoundaryAllowsUriDerivedAuthority(bool synchronous, bool ecdsa)
    {
        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerTask = ServeAuthorityBoundaryProbeAsync(listener, fixture, connected, deadline.Token);
        try
        {
            using var client = fixture.Factory()();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            client.BaseAddress = new Uri($"https://localhost:{port}/");
            // Encoded delimiters are path data, not userinfo/query/fragment. Preserve the URI as supplied.
            using var request = new HttpRequestMessage(HttpMethod.Post, "v1/traces%3F%23%40");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", "synthetic-header-secret");
            using var content = new BoundaryProbeContent();
            request.Content = content;
            using var response = synchronous
                ? client.Send(request, deadline.Token)
                : await client.SendAsync(request, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var peer = await peerTask;
            Assert.Equal("localhost", peer.Sni);
            Assert.Contains($"\r\nHost: localhost:{port}\r\n", peer.Request, StringComparison.Ordinal);
            Assert.StartsWith("POST /v1/traces%3F%23%40 HTTP/1.1\r\n", peer.Request, StringComparison.Ordinal);
            Assert.Contains("Authorization: Bearer synthetic-header-secret\r\n", peer.Request, StringComparison.Ordinal);
            Assert.EndsWith("synthetic-body-secret", peer.Request, StringComparison.Ordinal);
            Assert.Equal(1, content.SerializationCalls);
            Assert.True(connected.Task.IsCompletedSuccessfully);
            // Leaf-pinned boundary control only: this does not prove Windows issuer presentation.
            Assert.Empty(fixture.FindGeneratedCertificatesInNativeAuthorityStores());
        }
        finally
        {
            await deadline.CancelAsync();
            listener.Stop();
            try { await peerTask; }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or IOException or AuthenticationException) { }
        }
    }

    private sealed record AuthorityBoundaryPeerResult(string Request, string Sni);

    private static async Task<AuthorityBoundaryPeerResult> ServeAuthorityBoundaryProbeAsync(
        TcpListener listener, PresentationFixture fixture, TaskCompletionSource connected, CancellationToken token)
    {
        using var tcp = await listener.AcceptTcpClientAsync(token);
        connected.SetResult();
        await using var tls = new SslStream(tcp.GetStream());
        var sni = string.Empty;
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateSelectionCallback = (_, name) => { sni = name ?? string.Empty; return fixture.Server; },
            ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            AllowRenegotiation = false,
            RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null &&
                certificate.GetRawCertData().AsSpan().SequenceEqual(fixture.Client.RawData)
        }, token);
        var bytes = new byte[8192];
        var count = 0;
        while (true)
        {
            if (count == bytes.Length) throw new InvalidDataException("Authority probe exceeded capture bound.");
            var read = await tls.ReadAsync(bytes.AsMemory(count), token);
            if (read == 0) throw new InvalidDataException("Authority probe ended before its bounded body.");
            count += read;
            var text = Encoding.ASCII.GetString(bytes, 0, count);
            var separator = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (separator < 0 || count < separator + 4 + BoundaryProbeContent.BodyLength) continue;
            await tls.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray(), token);
            return new AuthorityBoundaryPeerResult(text, sni);
        }
    }

    private static async Task<string> ReceivePlaintextBoundaryProbeAsync(TcpListener listener, CancellationToken token)
    {
        using var tcp = await listener.AcceptTcpClientAsync(token);
        await using var stream = tcp.GetStream();
        var bytes = new byte[8192];
        var count = 0;
        while (true)
        {
            if (count == bytes.Length) throw new InvalidDataException("Boundary probe exceeded capture bound.");
            var read = await stream.ReadAsync(bytes.AsMemory(count), token);
            if (read == 0) throw new InvalidDataException("Boundary probe ended before its bounded body.");
            count += read;
            var text = Encoding.ASCII.GetString(bytes, 0, count);
            var separator = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (separator < 0 || count < separator + 4 + BoundaryProbeContent.BodyLength) continue;
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray(), token);
            return text;
        }
    }

    private sealed class BoundaryProbeContent : HttpContent
    {
        private static readonly byte[] Body = "synthetic-body-secret"u8.ToArray();
        private int _serializationCalls;
        public static int BodyLength => Body.Length;
        public int SerializationCalls => Volatile.Read(ref _serializationCalls);

        protected override bool TryComputeLength(out long length)
        {
            length = Body.Length;
            return true;
        }

        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _serializationCalls);
            stream.Write(Body);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Interlocked.Increment(ref _serializationCalls);
            return stream.WriteAsync(Body).AsTask();
        }
    }

    [Theory]
    [InlineData(false, "TLSv1.2")]
    [InlineData(true, "TLSv1.2")]
    [InlineData(false, "TLSv1.3")]
    [InlineData(true, "TLSv1.3")]
    public async Task ActualFactoryAuthenticatesToIndependentRootsOnlyPeer(bool ecdsa, string protocol)
    {
        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa);
        fixture.WriteIndependentPeerMaterial();
        var directory = Path.GetDirectoryName(fixture.Options.TlsCaCertificatePath)!;
        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "python" : "python3",
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add(RepositoryTestPaths.GetRepositoryFile("tools", "ci", "otlp_roots_only_peer.py"));
        start.ArgumentList.Add(directory);
        start.ArgumentList.Add(protocol);
        using var process = System.Diagnostics.Process.Start(start)
            ?? throw new InvalidOperationException("Independent TLS peer did not start.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var errorsTask = ReadBoundedPeerOutputAsync(process.StandardError, false, deadline.Token);
        try
        {
            var readyText = await ReadBoundedPeerOutputAsync(process.StandardOutput, true, deadline.Token);
            Console.WriteLine(readyText);
            using var ready = System.Text.Json.JsonDocument.Parse(readyText);
            Assert.Equal("ready", ready.RootElement.GetProperty("kind").GetString());
            Assert.Equal(1, ready.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(ready.RootElement.GetProperty("fullChainReferencePassed").GetBoolean());
            Assert.True(ready.RootElement.GetProperty("leafOnlyReferenceRejected").GetBoolean());
            Assert.Equal(1, ready.RootElement.GetProperty("caCount").GetInt32());
            Assert.Equal("127.0.0.1", ready.RootElement.GetProperty("address").GetString());
            Assert.Equal(protocol, ready.RootElement.GetProperty("requestedProtocol").GetString());
            var port = ready.RootElement.GetProperty("port").GetInt32();
            Assert.InRange(port, 1, 65535);
            var requestSucceeded = false;
            using (var client = fixture.Factory()())
            {
                try
                {
                    using var response = await client.GetAsync($"https://localhost:{port}/", deadline.Token);
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    Assert.Equal("OK", await response.Content.ReadAsStringAsync(deadline.Token));
                    requestSucceeded = true;
                }
                catch (HttpRequestException exception)
                {
                    Console.WriteLine("clientRequestError=" + exception.GetType().Name);
                }
            }
            var resultText = await ReadBoundedPeerOutputAsync(process.StandardOutput, true, deadline.Token);
            Console.WriteLine(resultText);
            Assert.Equal(string.Empty, await ReadBoundedPeerOutputAsync(process.StandardOutput, false, deadline.Token));
            Assert.Equal(string.Empty, await errorsTask);
            await process.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, process.ExitCode);
            using var result = System.Text.Json.JsonDocument.Parse(resultText);
            Assert.Equal("exchange", result.RootElement.GetProperty("kind").GetString());
            Assert.Equal(1, result.RootElement.GetProperty("schemaVersion").GetInt32());
            var wire = result.RootElement.GetProperty("clientCertificateWire");
            if (protocol == "TLSv1.2")
            {
                Assert.Equal("observed", wire.GetProperty("status").GetString());
                var fingerprints = wire.GetProperty("certificateSha256").EnumerateArray()
                    .Select(value => value.GetString()).ToArray();
                Assert.Equal(fingerprints.Length, wire.GetProperty("certificateCount").GetInt32());
                Assert.InRange(fingerprints.Length, 3, 4);
                var expected = new[] { fixture.Client }.Concat(fixture.Issuers)
                    .Select(certificate => Convert.ToHexStringLower(SHA256.HashData(certificate.RawData))).ToArray();
                Assert.Equal(expected, fingerprints.Take(3));
                if (fingerprints.Length == 4)
                    Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(fixture.ClientRoot.RawData)), fingerprints[3]);
            }
            else
            {
                Assert.Equal("not-applicable-tls13", wire.GetProperty("status").GetString());
                Assert.Equal(System.Text.Json.JsonValueKind.Null, wire.GetProperty("certificateCount").ValueKind);
                Assert.Empty(wire.GetProperty("certificateSha256").EnumerateArray());
            }
            Assert.True(result.RootElement.GetProperty("requestReceived").GetBoolean(),
                "A roots-only OpenSSL peer must validate the actual factory's client chain.");
            Assert.Equal(System.Text.Json.JsonValueKind.Null, result.RootElement.GetProperty("peerError").ValueKind);
            Assert.Equal(protocol, result.RootElement.GetProperty("protocol").GetString());
            Assert.True(requestSucceeded);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(cleanupDeadline.Token);
            }
            try { await errorsTask; }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or InvalidDataException) { }
        }
    }

    private static async Task<string> ReadBoundedPeerOutputAsync(StreamReader reader, bool oneLine, CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[1];
        while (await reader.ReadAsync(buffer.AsMemory(), token) != 0)
        {
            if (oneLine && buffer[0] == '\n') return result.ToString().TrimEnd('\r');
            if (result.Length == 8192) throw new InvalidDataException("Independent TLS peer output exceeds bound.");
            result.Append(buffer[0]);
        }
        if (oneLine) throw new InvalidDataException("Independent TLS peer exited before a complete result line.");
        return result.ToString();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ActualFactoryPreparationAndDisposalDoesNotPublishPresentationAuthorities(bool includeRoot, bool ecdsa)
    {
        using var fixture = new PresentationFixture("none", includeRoot, ecdsa);
        Assert.Empty(fixture.FindGeneratedCertificatesInNativeAuthorityStores());
        using (var client = fixture.Factory()())
        {
            Assert.NotNull(client);
            Assert.Empty(fixture.FindGeneratedCertificatesInNativeAuthorityStores());
        }
        Assert.Empty(fixture.FindGeneratedCertificatesInNativeAuthorityStores());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RejectedFactoryInitializationDoesNotPublishPresentationAuthorities(bool includeRoot, bool ecdsa)
    {
        using var baseline = new PresentationFixture("none", includeRoot: true, ecdsa);
        using var rejected = new PresentationFixture("none", includeRoot, ecdsa);
        var state = new AgentOtlpTlsMaterialRuntimeState(observabilityEnabled: true, baseline.Options);
        using var active = AgentOtlpSecureHttpClientFactory.CreateFactory(baseline.Options, state, TimeProvider.System)();
        Assert.True(state.TryGetBaseline(out var snapshot));
        Assert.Empty(rejected.FindGeneratedCertificatesInNativeAuthorityStores());
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(rejected.Options, state, TimeProvider.System)();
        });
        Assert.True(state.TryGetBaseline(out var after));
        Assert.Same(snapshot, after);
        Assert.Empty(rejected.FindGeneratedCertificatesInNativeAuthorityStores());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MaterialInspectionDoesNotPublishPresentationAuthorities(bool includeRoot, bool ecdsa)
    {
        using var fixture = new PresentationFixture("none", includeRoot, ecdsa);
        Assert.Empty(fixture.FindGeneratedCertificatesInNativeAuthorityStores());
        var options = fixture.Options;
        var snapshot = AgentOtlpSecureHttpClientFactory.InspectMaterial(new AgentOtlpTlsMaterialPaths(
            options.TlsCaCertificatePath, options.TlsClientCertificatePath, options.TlsClientKeyPath), DateTimeOffset.UtcNow);
        Assert.NotNull(snapshot);
        Assert.Empty(fixture.FindGeneratedCertificatesInNativeAuthorityStores());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ActualFactoryTlsExchangeDoesNotPublishPresentationAuthorities(bool includeRoot, bool ecdsa)
    {
        using var fixture = new PresentationFixture("none", includeRoot, ecdsa);
        Assert.Empty(fixture.FindGeneratedCertificatesInNativeAuthorityStores());
        var peer = await ExchangeAsync(fixture, serverShouldBeTrusted: true);
        Assert.Null(peer.FailureType);
        Assert.True(peer.RequestReceived);
        Assert.Equal(SslProtocols.Tls12, peer.Protocol);
        Assert.Empty(fixture.FindGeneratedCertificatesInNativeAuthorityStores());
    }

    [Theory]
    [InlineData("body")]
    [InlineData("headers")]
    public async Task WindowsNodeHelperRejectsBoundedRequestBeforeNetwork(string defect)
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa: false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = fixture.Factory()();
        var uri = new Uri($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/v1/traces");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = defect == "body"
                ? new ByteArrayContent(new byte[(4 * 1024 * 1024) + 1])
                : new ByteArrayContent([])
        };
        if (defect == "headers")
        {
            for (var index = 0; index < 129; index++)
                Assert.True(request.Headers.TryAddWithoutValidation($"x-agent-{index}", "value"));
        }

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.SendAsync(request, CancellationToken.None));

        Assert.Equal(
            defect == "body"
                ? "OTLP helper request body exceeded the configured bound."
                : "OTLP helper request headers exceeded the configured bound.",
            exception.Message);
        Assert.False(listener.Pending(), "Rejected request bytes must not reach the network boundary.");
    }

    [Fact]
    public async Task WindowsNodeHelperCancellationPreservesHealthySession()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = fixture.Factory()();
        var uri = new Uri($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var acceptStalledPeer = listener.AcceptTcpClientAsync(deadline.Token).AsTask();
        using var requestCancellation = new CancellationTokenSource();
        var cancelledRequest = client.GetAsync(uri, requestCancellation.Token);
        // Do not hide startup, identity, or transport failures behind the listener deadline.
        using (var stalledPeer = await AcceptPeerOrPropagateRequestFailureAsync(
                   acceptStalledPeer,
                   cancelledRequest,
                   deadline.Token))
        {
            requestCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelledRequest);
        }

        var transport = Assert.IsType<AgentOtlpNodeHttpHandler>(GetTransport(client));
        var workerProcess = GetWorkerProcess(transport);
        Assert.False(workerProcess.HasExited);

        var peerTask = ServeAsync(listener, fixture, deadline.Token);
        try
        {
            using var response = await client.GetAsync(uri, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("OK", await response.Content.ReadAsStringAsync(deadline.Token));
            Assert.True((await peerTask).RequestReceived);
            Assert.Equal(workerProcess.Id, GetWorkerProcess(transport).Id);
            Assert.False(workerProcess.HasExited);
        }
        finally
        {
            try { await peerTask; }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException) { }
        }
    }

    [Fact]
    public async Task WindowsNodeHelperCancellationFailsClosedWhenControlChannelIsBusy()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = fixture.Factory()();
        var uri = new Uri($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var acceptStalledPeer = listener.AcceptTcpClientAsync(deadline.Token).AsTask();
        using var requestCancellation = new CancellationTokenSource();
        var cancelledRequest = client.GetAsync(uri, requestCancellation.Token);
        using var stalledPeer = await acceptStalledPeer;
        var transport = Assert.IsType<AgentOtlpNodeHttpHandler>(GetTransport(client));
        var workerProcess = GetWorkerProcess(transport);
        var writeGate = GetWorkerWriteGate(transport);

        await writeGate.WaitAsync(deadline.Token);
        try
        {
            requestCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await cancelledRequest.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token));
        }
        finally
        {
            writeGate.Release();
        }

        await WaitForWorkerStoppedAsync(transport, deadline.Token);
        await workerProcess.WaitForExitAsync(deadline.Token);
        Assert.True(workerProcess.HasExited);
    }

    [Fact]
    public async Task WindowsNodeHelperMalformedResponseFailsClosed()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await AssertMalformedResponseFailsClosedAsync(
            id => $$"""{"kind":"response","id":{{id}},"error":null}""",
            "OTLP helper returned an invalid response frame.");
        await AssertMalformedResponseFailsClosedAsync(
            id => $$$"""{"kind":"response","id":{{{id}}},"error":null,"status":200,"protocol":"http/1.1","body":"","headers":{"x-agent-duplicate":["one"],"x-agent-duplicate":["two"]},"trailers":{}}""",
            "OTLP helper returned invalid headers.");
    }

    private static async Task AssertMalformedResponseFailsClosedAsync(
        Func<long, string> createFrame,
        string expectedMessage)
    {
        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = fixture.Factory()();
        var uri = new Uri($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var acceptStalledPeer = listener.AcceptTcpClientAsync(deadline.Token).AsTask();
        var request = client.GetAsync(uri, deadline.Token);
        using var stalledPeer = await acceptStalledPeer;
        var transport = Assert.IsType<AgentOtlpNodeHttpHandler>(GetTransport(client));
        var workerProcess = GetWorkerProcess(transport);
        var pending = GetWorkerPendingRequests(transport);
        while (pending.Count != 1)
            await Task.Delay(1, deadline.Token);
        var waiting = Assert.Single(pending);
        using (var malformed = JsonDocument.Parse(createFrame(waiting.Key)))
        {
            Assert.True(waiting.Value.TrySetResult(malformed.RootElement.Clone()));
        }

        var exception = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await request.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token));
        Assert.Equal(expectedMessage, exception.Message);
        await WaitForWorkerStoppedAsync(transport, deadline.Token);
        await workerProcess.WaitForExitAsync(deadline.Token);
        Assert.True(workerProcess.HasExited);
    }

    [Fact]
    public async Task WindowsNodeHelperUnexpectedExitFailsClosed()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var peerTask = ServeAsync(listener, fixture, deadline.Token);
        try
        {
            using var client = fixture.Factory()();
            var uri = new Uri($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            using (var response = await client.GetAsync(uri, deadline.Token))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            Assert.True((await peerTask).RequestReceived);

            var transport = Assert.IsType<AgentOtlpNodeHttpHandler>(GetTransport(client));
            var process = GetWorkerProcess(transport);
            Assert.False(process.HasExited);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(deadline.Token);
            await WaitForWorkerStoppedAsync(transport, deadline.Token);

            var exception = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                using var rejected = await client.GetAsync(uri, deadline.Token);
            });
            Assert.Equal("OTLP helper is unavailable.", exception.Message);
        }
        finally
        {
            await deadline.CancelAsync();
            listener.Stop();
            try { await peerTask; }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException) { }
        }
    }

    [Fact]
    public async Task WindowsNodeHelperDisposeDuringStartupDoesNotPublishWorker()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = fixture.Factory()();
        var transport = Assert.IsType<AgentOtlpNodeHttpHandler>(GetTransport(client));
        var startupWindow = WaitForWorkerStartupWindowAsync(transport, deadline.Token);
        var uri = new Uri($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var request = client.GetAsync(uri, deadline.Token);

        await startupWindow;
        transport.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await request.WaitAsync(TimeSpan.FromSeconds(10), deadline.Token));
        Assert.Null(GetWorkerSessionOrNull(transport));
        Assert.False(listener.Pending(), "A disposed startup must not publish a worker or reach the network.");
    }

    [Fact]
    public async Task WindowsNodeHelperDisposeReapsOwnedProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var peerTask = ServeAsync(listener, fixture, deadline.Token);
        HttpClient? client = null;
        try
        {
            client = fixture.Factory()();
            var uri = new Uri($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            using (var response = await client.GetAsync(uri, deadline.Token))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            Assert.True((await peerTask).RequestReceived);

            var transport = Assert.IsType<AgentOtlpNodeHttpHandler>(GetTransport(client));
            var process = GetWorkerProcess(transport);
            Assert.False(process.HasExited);
            using var observedProcess = Process.GetProcessById(process.Id);

            client.Dispose();
            client = null;
            await observedProcess.WaitForExitAsync(deadline.Token);
            Assert.True(observedProcess.HasExited);
        }
        finally
        {
            client?.Dispose();
            await deadline.CancelAsync();
            listener.Stop();
            try { await peerTask; }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException) { }
        }
    }

    public static IEnumerable<object[]> OverlapCases()
    {
        foreach (var overlap in new[] { "none", "root", "issuer", "all" })
            foreach (var includeRoot in new[] { false, true })
                foreach (var ecdsa in new[] { false, true })
                    yield return [overlap, includeRoot, ecdsa];
    }

    [Theory]
    [MemberData(nameof(OverlapCases))]
    public void ActualFactoryContextRetainsSuppliedIssuersRegardlessOfCollectorTrustOverlap(
        string overlap, bool includeRoot, bool ecdsa)
    {
        using var fixture = new PresentationFixture(overlap, includeRoot, ecdsa);
        using var client = fixture.Factory()();
        var transport = GetTransport(client);
        var context = GetPresentationContext(client);
        if (OperatingSystem.IsWindows())
        {
            Assert.IsType<AgentOtlpNodeHttpHandler>(transport);
            Assert.Null(context.NativeContext);
        }
        else
        {
            var handler = Assert.IsType<SocketsHttpHandler>(transport);
            Assert.Same(context.NativeContext, handler.SslOptions.ClientCertificateContext);
            Assert.Null(handler.SslOptions.ClientCertificates);
            Assert.Null(handler.SslOptions.LocalCertificateSelectionCallback);
            Assert.NotNull(handler.SslOptions.RemoteCertificateValidationCallback);
        }
        Assert.Equal(fixture.Client.RawData, context.TargetCertificate.RawData);
        foreach (var issuer in fixture.Issuers)
            Assert.Contains(context.IntermediateCertificates, candidate => candidate.RawData.AsSpan().SequenceEqual(issuer.RawData));
        Assert.DoesNotContain(context.IntermediateCertificates,
            candidate => candidate.RawData.AsSpan().SequenceEqual(fixture.CollectorRoot.RawData));
    }

    [Theory]
    [MemberData(nameof(OverlapCases))]
    public async Task ActualTls12ClientCertificateMessageContainsEverySuppliedIssuer(
        string overlap, bool includeRoot, bool ecdsa)
    {
        using var fixture = new PresentationFixture(overlap, includeRoot, ecdsa);
        var peer = await ExchangeAsync(fixture, serverShouldBeTrusted: true);
        Assert.Null(peer.FailureType);
        Assert.True(peer.RequestReceived);
        Assert.Equal(SslProtocols.Tls12, peer.Protocol);
        var certificates = ParseClientCertificates(peer.InboundRecords);
        Assert.InRange(certificates.Count, 3, 4);
        Assert.Equal(fixture.Client.RawData, certificates[0]);
        // Assert the actual Certificate bytes, NOT the callback's ambient-assisted chain.
        Assert.Equal(fixture.Issuers[0].RawData, certificates[1]);
        Assert.Equal(fixture.Issuers[1].RawData, certificates[2]);
        if (certificates.Count == 4) Assert.Equal(fixture.ClientRoot.RawData, certificates[3]);
        Assert.DoesNotContain(certificates, certificate => certificate.AsSpan().SequenceEqual(fixture.CollectorRoot.RawData));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CollectorTrustIsNotAnImplicitInventoryForOmittedClientIssuers(bool ecdsa)
    {
        using var fixture = new PresentationFixture("all", includeRoot: true, ecdsa);
        fixture.PublishClient(issuers: []);
        using var client = fixture.Factory()();
        var context = GetPresentationContext(client);
        Assert.DoesNotContain(context.IntermediateCertificates, candidate => fixture.Issuers.Any(
            issuer => candidate.RawData.AsSpan().SequenceEqual(issuer.RawData)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuppliedPresentationChainDoesNotAuthorizeAnUntrustedCollector(bool ecdsa)
    {
        using var fixture = new PresentationFixture("none", includeRoot: true, ecdsa, serverFromClientPki: true);
        var peer = await ExchangeAsync(fixture, serverShouldBeTrusted: false);
        Assert.False(peer.RequestReceived);
    }

    [Fact]
    public void CaptureParserReassemblesFragmentedRecordsAndHandshakeMessages()
    {
        var certificates = new[] { new byte[] { 1, 2, 3 }, new byte[] { 4, 5 } };
        var handshake = new byte[] { 1, 0, 0, 2, 3, 3 }.Concat(CertificateHandshake(certificates)).ToArray();
        var records = handshake.SelectMany(value => Record(22, [value]))
            .Concat(Record(20, [1])).Concat(new byte[] { 23, 3 }).ToArray();
        var actual = ParseClientCertificates(records);
        Assert.Equal(certificates.Length, actual.Count);
        for (var index = 0; index < certificates.Length; index++) Assert.Equal(certificates[index], actual[index]);
    }

    [Theory]
    [InlineData("record-header")]
    [InlineData("record-body")]
    [InlineData("handshake-body")]
    [InlineData("certificate-list")]
    [InlineData("certificate-body")]
    [InlineData("empty-certificate")]
    [InlineData("duplicate-certificate-message")]
    [InlineData("missing-certificate-message")]
    [InlineData("oversized-capture")]
    public void CaptureParserRejectsIncompleteOrAmbiguousEvidence(string defect)
    {
        byte[] good = CertificateHandshake([new byte[] { 1, 2, 3 }]);
        var input = defect switch
        {
            "record-header" => new byte[] { 22, 3 },
            "record-body" => Record(22, good)[..^1],
            "handshake-body" => Record(22, good[..^1]),
            "certificate-list" => Record(22, [11, 0, 0, 4, 0, 0, 2, 1]),
            "certificate-body" => Record(22, [11, 0, 0, 6, 0, 0, 3, 0, 0, 9]),
            "empty-certificate" => Record(22, [11, 0, 0, 6, 0, 0, 3, 0, 0, 0]),
            "duplicate-certificate-message" => Record(22, good.Concat(good).ToArray()),
            "missing-certificate-message" => Record(20, [1]),
            "oversized-capture" => new byte[CaptureStream.MaximumBytes + 1],
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.Throws<InvalidDataException>(() => ParseClientCertificates(input));
    }

    private static (X509Certificate2 TargetCertificate, IReadOnlyList<X509Certificate2> IntermediateCertificates,
        SslStreamCertificateContext? NativeContext) GetPresentationContext(HttpClient client)
    {
        // Inspect the real factory-owned inventory. Windows explicitly owns the configured
        // issuers without constructing an SDK context which mutates native CA stores.
        var field = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var lease = Assert.IsAssignableFrom<DelegatingHandler>(field.GetValue(client));
        var property = lease.GetType().GetProperty("PresentationContext", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(property);
        var nativeContext = property.GetValue(lease);
        if (!OperatingSystem.IsWindows())
        {
            var context = Assert.IsType<SslStreamCertificateContext>(nativeContext);
            return (context.TargetCertificate, context.IntermediateCertificates, context);
        }
        Assert.Null(nativeContext);
        var leaf = lease.GetType().GetProperty("PresentationLeaf", BindingFlags.Instance | BindingFlags.Public);
        var issuers = lease.GetType().GetProperty("PresentationIssuers", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(leaf);
        Assert.NotNull(issuers);
        return (Assert.IsType<X509Certificate2>(leaf.GetValue(lease)),
            Assert.IsAssignableFrom<IReadOnlyList<X509Certificate2>>(issuers.GetValue(lease)), null);
    }

    private static async Task<TcpClient> AcceptPeerOrPropagateRequestFailureAsync(
        Task<TcpClient> acceptPeer,
        Task<HttpResponseMessage> request,
        CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(acceptPeer, request).WaitAsync(cancellationToken);
        if (ReferenceEquals(completed, acceptPeer))
            return await acceptPeer;

        using var unexpectedResponse = await request;
        throw new InvalidOperationException(
            $"The OTLP helper request completed with status {(int)unexpectedResponse.StatusCode} before reaching the expected stalled peer.");
    }

    private static HttpMessageHandler GetTransport(HttpClient client)
    {
        // Inspect the actual production factory result; do not expose a production test hook.
        var field = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var lease = Assert.IsAssignableFrom<DelegatingHandler>(field.GetValue(client));
        return Assert.IsAssignableFrom<HttpMessageHandler>(lease.InnerHandler);
    }

    private static object? GetWorkerSessionOrNull(AgentOtlpNodeHttpHandler transport)
    {
        var sessionField = typeof(AgentOtlpNodeHttpHandler).GetField(
            "_session",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(sessionField);
        return sessionField.GetValue(transport);
    }

    private static async Task WaitForWorkerStartupWindowAsync(
        AgentOtlpNodeHttpHandler transport,
        CancellationToken cancellationToken)
    {
        var startupGateField = typeof(AgentOtlpNodeHttpHandler).GetField(
            "_startupGate",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(startupGateField);
        var startupGate = Assert.IsType<SemaphoreSlim>(startupGateField.GetValue(transport));
        while (!cancellationToken.IsCancellationRequested)
        {
            if (startupGate.CurrentCount == 0 && GetWorkerSessionOrNull(transport) is null)
                return;
            await Task.Delay(1, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static Process GetWorkerProcess(AgentOtlpNodeHttpHandler transport)
    {
        var sessionField = typeof(AgentOtlpNodeHttpHandler).GetField(
            "_session",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(sessionField);
        var session = sessionField.GetValue(transport);
        Assert.NotNull(session);
        var processField = session.GetType().GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(processField);
        return Assert.IsType<Process>(processField.GetValue(session));
    }

    private static ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> GetWorkerPendingRequests(
        AgentOtlpNodeHttpHandler transport)
    {
        var sessionField = typeof(AgentOtlpNodeHttpHandler).GetField(
            "_session",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(sessionField);
        var session = sessionField.GetValue(transport);
        Assert.NotNull(session);
        var pendingField = session.GetType().GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(pendingField);
        return Assert.IsType<ConcurrentDictionary<long, TaskCompletionSource<JsonElement>>>(
            pendingField.GetValue(session));
    }

    private static SemaphoreSlim GetWorkerWriteGate(AgentOtlpNodeHttpHandler transport)
    {
        var sessionField = typeof(AgentOtlpNodeHttpHandler).GetField(
            "_session",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(sessionField);
        var session = sessionField.GetValue(transport);
        Assert.NotNull(session);
        var writeGateField = session.GetType().GetField(
            "_writeGate",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(writeGateField);
        return Assert.IsType<SemaphoreSlim>(writeGateField.GetValue(session));
    }

    private static async Task WaitForWorkerStoppedAsync(
        AgentOtlpNodeHttpHandler transport,
        CancellationToken cancellationToken)
    {
        var sessionField = typeof(AgentOtlpNodeHttpHandler).GetField(
            "_session",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(sessionField);
        var session = sessionField.GetValue(transport);
        Assert.NotNull(session);
        var stoppedField = session.GetType().GetField("_stopped", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(stoppedField);
        while (!cancellationToken.IsCancellationRequested)
        {
            if (Assert.IsType<int>(stoppedField.GetValue(session)) != 0)
                return;
            await Task.Delay(10, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task<PeerResult> ExchangeAsync(PresentationFixture fixture, bool serverShouldBeTrusted)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var peerTask = ServeAsync(listener, fixture, deadline.Token);
        try
        {
            using var client = fixture.Factory()();
            var uri = new Uri($"https://localhost:{endpoint.Port}/");
            if (serverShouldBeTrusted)
            {
                using var response = await client.GetAsync(uri, deadline.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("OK", await response.Content.ReadAsStringAsync(deadline.Token));
            }
            else
            {
                await Assert.ThrowsAsync<HttpRequestException>(async () =>
                {
                    using var response = await client.GetAsync(uri, deadline.Token);
                });
            }
            return await peerTask;
        }
        finally
        {
            await deadline.CancelAsync();
            listener.Stop();
            try { await peerTask; }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException) { }
        }
    }

    private static async Task<PeerResult> ServeAsync(TcpListener listener, PresentationFixture fixture, CancellationToken token)
    {
        using var tcp = await listener.AcceptTcpClientAsync(token);
        await using var capture = new CaptureStream(tcp.GetStream());
        await using var tls = new SslStream(capture, leaveInnerStreamOpen: true);
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = fixture.Server,
                ClientCertificateRequired = true,
                EnabledSslProtocols = SslProtocols.Tls12,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                AllowRenegotiation = false,
                // This isolated test peer pins the generated client leaf. Issuer delivery is checked
                // from pre-CCS TLS 1.2 bytes after exchange, not from the native callback chain.
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null &&
                    certificate.GetRawCertData().AsSpan().SequenceEqual(fixture.Client.RawData)
            }, token);
            var buffer = new byte[4096];
            var count = 0;
            while (buffer.AsSpan(0, count).IndexOf("\r\n\r\n"u8) < 0)
            {
                if (count == buffer.Length) throw new InvalidDataException("Test HTTP header exceeds bound.");
                var read = await tls.ReadAsync(buffer.AsMemory(count), token);
                if (read == 0) return new PeerResult(capture.Snapshot(), false, tls.SslProtocol, "eof");
                count += read;
            }
            await tls.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray(), token);
            return new PeerResult(capture.Snapshot(), true, tls.SslProtocol, null);
        }
        catch (Exception exception) when (exception is AuthenticationException or IOException)
        {
            return new PeerResult(capture.Snapshot(), false, SslProtocols.None, exception.GetType().Name);
        }
    }

    private sealed record PeerResult(byte[] InboundRecords, bool RequestReceived, SslProtocols Protocol, string? FailureType);

    private static IReadOnlyList<byte[]> ParseClientCertificates(byte[] records)
    {
        if (records.Length > CaptureStream.MaximumBytes) throw new InvalidDataException("Capture exceeds bound.");
        using var handshake = new MemoryStream();
        var offset = 0;
        while (offset < records.Length)
        {
            if (records.Length - offset < 5) throw new InvalidDataException("Incomplete TLS record header.");
            var type = records[offset];
            if (records[offset + 1] != 3) throw new InvalidDataException("Unexpected TLS record version.");
            var length = BinaryPrimitives.ReadUInt16BigEndian(records.AsSpan(offset + 3, 2));
            offset += 5;
            if (length > records.Length - offset) throw new InvalidDataException("Incomplete TLS record.");
            if (type == 20)
            {
                if (length != 1 || records[offset] != 1) throw new InvalidDataException("Invalid ChangeCipherSpec.");
                break; // TLS 1.2 records after this point are encrypted and deliberately not parsed.
            }
            if (type != 22) throw new InvalidDataException("Unexpected pre-CCS content.");
            handshake.Write(records, offset, length);
            offset += length;
        }
        var messages = handshake.ToArray();
        List<byte[]>? certificates = null;
        offset = 0;
        while (offset < messages.Length)
        {
            if (messages.Length - offset < 4) throw new InvalidDataException("Incomplete handshake header.");
            var type = messages[offset];
            var length = UInt24(messages.AsSpan(offset + 1, 3));
            offset += 4;
            if (length > messages.Length - offset) throw new InvalidDataException("Incomplete handshake message.");
            if (type == 11)
            {
                if (certificates is not null || length < 3) throw new InvalidDataException("Ambiguous Certificate message.");
                var end = offset + length;
                var listLength = UInt24(messages.AsSpan(offset, 3));
                if (listLength != length - 3) throw new InvalidDataException("Invalid certificate list.");
                certificates = [];
                var current = offset + 3;
                while (current < end)
                {
                    if (end - current < 3) throw new InvalidDataException("Incomplete certificate header.");
                    var certificateLength = UInt24(messages.AsSpan(current, 3));
                    current += 3;
                    if (certificateLength == 0 || certificateLength > end - current)
                        throw new InvalidDataException("Incomplete certificate.");
                    certificates.Add(messages.AsSpan(current, certificateLength).ToArray());
                    current += certificateLength;
                }
                if (certificates.Count == 0) throw new InvalidDataException("Empty certificate list.");
            }
            offset += length;
        }
        return certificates ?? throw new InvalidDataException("No client Certificate message captured.");
    }

    private static int UInt24(ReadOnlySpan<byte> value) => (value[0] << 16) | (value[1] << 8) | value[2];
    private static byte[] Length24(int length) => [(byte)(length >> 16), (byte)(length >> 8), (byte)length];
    private static byte[] CertificateHandshake(byte[][] certificates)
    {
        var list = certificates.SelectMany(certificate => Length24(certificate.Length).Concat(certificate)).ToArray();
        var body = Length24(list.Length).Concat(list).ToArray();
        return new byte[] { 11 }.Concat(Length24(body.Length)).Concat(body).ToArray();
    }
    private static byte[] Record(byte type, byte[] payload) => new byte[]
        { type, 3, 3, (byte)(payload.Length >> 8), (byte)payload.Length }.Concat(payload).ToArray();

    private sealed class CaptureStream(Stream inner) : Stream
    {
        internal const int MaximumBytes = 256 * 1024;
        private readonly MemoryStream _capture = new();
        internal byte[] Snapshot() => _capture.ToArray();
        private void Append(ReadOnlySpan<byte> buffer)
        {
            if (_capture.Length + buffer.Length > MaximumBytes) throw new InvalidDataException("Capture exceeds bound.");
            _capture.Write(buffer);
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count); Append(buffer.AsSpan(offset, read)); return read;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var read = await inner.ReadAsync(buffer, token); Append(buffer.Span[..read]); return read;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => inner.WriteAsync(buffer, token);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => inner.WriteAsync(buffer, offset, count, token);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { _capture.Dispose(); inner.Dispose(); }
            base.Dispose(disposing);
        }
    }

    private sealed class PresentationFixture : IDisposable
    {
        private readonly List<AsymmetricAlgorithm> _keys = [];
        private readonly List<X509Certificate2> _certificates = [];
        private readonly bool _ecdsa;
        private readonly string _directory;
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        public PresentationFixture(string overlap, bool includeRoot, bool ecdsa, bool serverFromClientPki = false)
        {
            _ecdsa = ecdsa;
            _directory = Path.Combine(Path.GetTempPath(), "otlp-presentation-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            Options = new AgentOtlpExporterOptions
            {
                Enabled = true,
                TlsCaCertificatePath = Path.Combine(_directory, "collector-ca.pem"),
                TlsClientCertificatePath = Path.Combine(_directory, "client.pem"),
                TlsClientKeyPath = Path.Combine(_directory, "client.key"),
                ExportTimeoutMilliseconds = 10000
            };
            if (OperatingSystem.IsWindows())
            {
                Options.WindowsTlsHelperNodePath = RequireWindowsTlsHelperNodePath();
                Options.WindowsTlsHelperScriptPath = RepositoryTestPaths.GetRepositoryFile(
                    "src", "CodingAgent.Api", "OtlpTransport", "agent-otlp-node-worker.cjs");
                Options.WindowsTlsHelperScratchPath = _directory;
            }
            try
            {
                ClientRoot = Create("client-root", ca: true);
                var upper = Create("upper", ca: true, ClientRoot);
                var lower = Create("lower", ca: true, upper);
                Issuers = [lower, upper];
                Client = Create("client", ca: false, lower);
                CollectorRoot = Create("collector-root", ca: true);
                using var originalServer = Create("server", ca: false, serverFromClientPki ? ClientRoot : CollectorRoot, server: true);
                var pfx = originalServer.Export(X509ContentType.Pkcs12);
                try
                {
                    Server = X509CertificateLoader.LoadPkcs12(pfx, null, OperatingSystem.IsWindows()
                        ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet);
                    _certificates.Add(Server);
                }
                finally { CryptographicOperations.ZeroMemory(pfx); }
                var trust = new List<X509Certificate2> { CollectorRoot };
                if (overlap is "root" or "all") trust.Add(ClientRoot);
                if (overlap == "issuer") trust.Add(lower);
                if (overlap == "all") trust.AddRange(Issuers);
                File.WriteAllText(Options.TlsCaCertificatePath, Pem(trust), new UTF8Encoding(false));
                PublishClient(includeRoot ? [.. Issuers, ClientRoot] : Issuers);
                using var key = Client.GetRSAPrivateKey() as AsymmetricAlgorithm ?? Client.GetECDsaPrivateKey()!;
                File.WriteAllText(Options.TlsClientKeyPath, key.ExportPkcs8PrivateKeyPem(), new UTF8Encoding(false));
            }
            catch { Dispose(); throw; }
        }
        public X509Certificate2 ClientRoot { get; } = null!;
        public X509Certificate2 CollectorRoot { get; } = null!;
        public X509Certificate2 Client { get; } = null!;
        public X509Certificate2 Server { get; } = null!;
        public X509Certificate2[] Issuers { get; } = [];
        public AgentOtlpExporterOptions Options { get; }
        public Func<HttpClient> Factory() => AgentOtlpSecureHttpClientFactory.CreateFactory(Options);
        private static string RequireWindowsTlsHelperNodePath()
        {
            const string variable = "CODING_AGENT_TEST_WINDOWS_OTLP_NODE_PATH";
            var configured = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured))
            {
                throw new InvalidOperationException(
                    $"{variable} must identify the reviewed absolute Node executable used by the Windows OTLP tests.");
            }

            var path = Path.GetFullPath(configured);
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw new FileNotFoundException(
                    $"{variable} must identify an existing regular non-reparse file.",
                    path);
            }

            return path;
        }
        public IReadOnlyList<string> FindGeneratedCertificatesInNativeAuthorityStores()
        {
            // Compare only this fixture's exact DER identities. Other tests can use the stores
            // concurrently; no subjects/thumbprints are trusted as ownership evidence.
            var generated = new[] { Client, ClientRoot, CollectorRoot }.Concat(Issuers).ToArray();
            var matches = new List<string>();
            foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
                foreach (var name in new[] { StoreName.CertificateAuthority, StoreName.Root })
                {
                    using var store = new X509Store(name, location);
                    store.Open(OpenFlags.ReadOnly);
                    var inventory = store.Certificates;
                    try
                    {
                        foreach (var certificate in inventory.Cast<X509Certificate2>())
                            if (generated.Any(own => own.RawData.AsSpan().SequenceEqual(certificate.RawData)))
                                matches.Add($"{location}/{name}/{Convert.ToHexString(SHA256.HashData(certificate.RawData))}");
                    }
                    finally { foreach (var certificate in inventory) certificate.Dispose(); }
                }
            return matches;
        }

        public void WriteIndependentPeerMaterial()
        {
            File.WriteAllText(Path.Combine(_directory, "peer.pem"), Server.ExportCertificatePem(), new UTF8Encoding(false));
            // The imported server key need not be exportable. This is the original generated fixture key.
            File.WriteAllText(Path.Combine(_directory, "peer-key.pem"), _keys[^1].ExportPkcs8PrivateKeyPem(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(_directory, "client-root.pem"), ClientRoot.ExportCertificatePem(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(_directory, "collector-root.pem"), CollectorRoot.ExportCertificatePem(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(_directory, "client-leaf.pem"), Client.ExportCertificatePem(), new UTF8Encoding(false));
        }

        public void PublishClient(IEnumerable<X509Certificate2> issuers) =>
            File.WriteAllText(Options.TlsClientCertificatePath, Pem(new[] { Client }.Concat(issuers)), new UTF8Encoding(false));
        private static string Pem(IEnumerable<X509Certificate2> certificates) =>
            string.Join("\n", certificates.Select(certificate => certificate.ExportCertificatePem()));
        private X509Certificate2 Create(string label, bool ca, X509Certificate2? issuer = null, bool server = false)
        {
            AsymmetricAlgorithm key = _ecdsa ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : RSA.Create(2048);
            _keys.Add(key);
            var subject = new X500DistinguishedName($"CN=otlp-presentation-{label}-{Guid.NewGuid():N}");
            var request = key is RSA rsa
                ? new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                : new CertificateRequest(subject, (ECDsa)key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(ca
                ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign : X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            if (!ca)
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
            if (server)
            {
                var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); san.AddIpAddress(IPAddress.Loopback);
                request.CertificateExtensions.Add(san.Build());
            }
            X509Certificate2 certificate;
            if (issuer is null) certificate = request.CreateSelfSigned(_now.AddDays(-3), _now.AddDays(3));
            else
            {
                using var issued = request.Create(issuer, _now.AddDays(-2), _now.AddDays(2), RandomNumberGenerator.GetBytes(16));
                certificate = key is RSA signingRsa ? issued.CopyWithPrivateKey(signingRsa) : issued.CopyWithPrivateKey((ECDsa)key);
            }
            _certificates.Add(certificate);
            return certificate;
        }
        public void Dispose()
        {
            // SslStreamCertificateContext may persist supplied issuers in a Windows CA store.
            // Remove only exact generated public CA identities, never roots from the Trusted Root store.
            if (OperatingSystem.IsWindows())
                foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
                {
                    using var store = new X509Store(StoreName.CertificateAuthority, location);
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                    var inventory = store.Certificates;
                    try
                    {
                        var generated = new[] { ClientRoot }.Concat(Issuers).Where(c => c is not null).ToArray();
                        var matches = inventory.Cast<X509Certificate2>().Where(candidate => generated.Any(
                            own => own.RawData.AsSpan().SequenceEqual(candidate.RawData))).ToArray();
                        if (matches.Length > 0)
                        {
                            store.Close(); store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
                            foreach (var match in matches) store.Remove(match);
                        }
                    }
                    finally { foreach (var certificate in inventory) certificate.Dispose(); }
                }
            foreach (var certificate in _certificates) certificate.Dispose();
            foreach (var key in _keys) key.Dispose();
            var directory = new DirectoryInfo(Path.GetFullPath(_directory));
            if (!string.Equals(directory.Parent!.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
                !directory.Name.StartsWith("otlp-presentation-", StringComparison.Ordinal) ||
                (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                directory.EnumerateFileSystemInfos().Any(entry => (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0))
                throw new InvalidOperationException("Unsafe presentation fixture cleanup path.");
            Directory.Delete(directory.FullName, recursive: true);
        }
    }
}
