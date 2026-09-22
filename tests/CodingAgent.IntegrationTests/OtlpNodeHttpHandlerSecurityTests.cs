using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class OtlpNodeHttpHandlerSecurityTests
{
    [Fact]
    public async Task ScratchDirectoryReparseMutationFailsBeforeHelperStartup()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var reviewedNode = RequireReviewedNodePath();
        var reviewedWorker = RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Api", "OtlpTransport", "agent-otlp-node-worker.cjs");
        var directory = Directory.CreateTempSubdirectory("coding-agent-otlp-helper-scratch-");
        var realScratch = Directory.CreateDirectory(Path.Combine(directory.FullName, "real-scratch"));
        var redirectedScratch = Path.Combine(directory.FullName, "redirected-scratch");
        try
        {
            CreateDirectoryJunction(redirectedScratch, realScratch.FullName);
            Assert.True(
                (new DirectoryInfo(redirectedScratch).Attributes & FileAttributes.ReparsePoint) != 0,
                "The test fixture must create a real reparse point.");

            using var handler = new AgentOtlpNodeHttpHandler(
                reviewedNode,
                reviewedWorker,
                redirectedScratch,
                "synthetic-ca"u8.ToArray(),
                "synthetic-certificate"u8.ToArray(),
                "synthetic-private-key"u8.ToArray(),
                TimeSpan.FromSeconds(2));
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://127.0.0.1:9/v1/traces")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent([])
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => invoker.SendAsync(request, CancellationToken.None));

            Assert.Equal("The configured OTLP helper scratch directory is invalid.", exception.Message);
            Assert.DoesNotContain(directory.FullName, exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("synthetic-private-key", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(redirectedScratch))
                Directory.Delete(redirectedScratch, recursive: false);
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PinnedHelperIdentityMismatchFailsBeforeProcessStartupOrNetwork(bool mutateNode)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var reviewedNode = RequireReviewedNodePath();
        var reviewedWorker = RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Api", "OtlpTransport", "agent-otlp-node-worker.cjs");
        var directory = Directory.CreateTempSubdirectory("coding-agent-otlp-helper-identity-");
        try
        {
            var rejectedPath = Path.Combine(
                directory.FullName,
                mutateNode ? "node.exe" : "agent-otlp-node-worker.cjs");
            File.WriteAllBytes(rejectedPath, mutateNode ? [0x7f] : new byte[13_715]);

            using var handler = new AgentOtlpNodeHttpHandler(
                mutateNode ? rejectedPath : reviewedNode,
                mutateNode ? reviewedWorker : rejectedPath,
                directory.FullName,
                "synthetic-ca"u8.ToArray(),
                "synthetic-certificate"u8.ToArray(),
                "synthetic-private-key"u8.ToArray(),
                TimeSpan.FromSeconds(2));
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://127.0.0.1:9/v1/traces")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent([])
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => invoker.SendAsync(request, CancellationToken.None));

            Assert.Equal(
                "The configured OTLP helper identity did not match the reviewed release.",
                exception.Message);
            Assert.DoesNotContain(directory.FullName, exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("synthetic-private-key", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Fact]
    public void RequestIdentitySequenceExhaustionFailsClosedAtJavaScriptBoundary()
    {
        var sequence = new AgentOtlpRequestIdSequence();
        Assert.Equal(1, sequence.Next());

        var current = typeof(AgentOtlpRequestIdSequence).GetField(
            "_current",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(current);
        current.SetValue(sequence, AgentOtlpRequestIdSequence.MaximumValue - 1);

        Assert.Equal(AgentOtlpRequestIdSequence.MaximumValue, sequence.Next());
        var exhausted = Assert.Throws<HttpRequestException>(() => sequence.Next());
        Assert.Equal("OTLP helper request identity exhausted.", exhausted.Message);
        Assert.Equal(
            AgentOtlpRequestIdSequence.MaximumValue,
            Assert.IsType<long>(current.GetValue(sequence)));

        current.SetValue(sequence, long.MaxValue);
        var overflow = Assert.Throws<HttpRequestException>(() => sequence.Next());
        Assert.Equal("OTLP helper request identity exhausted.", overflow.Message);
        Assert.Equal(long.MaxValue, Assert.IsType<long>(current.GetValue(sequence)));

        current.SetValue(sequence, -1L);
        var corrupted = Assert.Throws<HttpRequestException>(() => sequence.Next());
        Assert.Equal("OTLP helper request identity exhausted.", corrupted.Message);
        Assert.Equal(-1L, Assert.IsType<long>(current.GetValue(sequence)));
    }

    [Fact]
    public async Task RequestIdentitySequenceAllocatesUniquePositiveValuesConcurrently()
    {
        const int count = 64;
        var sequence = new AgentOtlpRequestIdSequence();
        using var start = new ManualResetEventSlim(initialState: false);
        var tasks = Enumerable.Range(0, count)
            .Select(_ => Task.Run(() =>
            {
                start.Wait();
                return sequence.Next();
            }))
            .ToArray();

        start.Set();
        var values = await Task.WhenAll(tasks);

        Assert.Equal(
            Enumerable.Range(1, count).Select(value => (long)value),
            values.Order());
    }

    [Fact]
    public async Task RequestBodyReadPreservesCallerOwnedContentStream()
    {
        var stream = new MemoryStream([0x01, 0x02, 0x03, 0x04]);
        var content = new StreamContent(stream);
        try
        {
            var body = await AgentOtlpNodeHttpHandler.ReadRequestBodyAsync(
                content,
                CancellationToken.None);

            Assert.Equal([0x01, 0x02, 0x03, 0x04], body);
            Assert.True(stream.CanRead);
            Assert.True(stream.CanSeek);
        }
        finally
        {
            content.Dispose();
        }

        Assert.False(stream.CanRead);
        stream.Dispose();
    }

    [Fact]
    public void RequestFrameSerializationKeepsBodyBinaryUntilJsonSerialization()
    {
        var body = new byte[] { 0x00, 0x01, 0x7f, 0x80, 0xfe, 0xff };
        byte[]? frame = null;
        byte[]? decodedBody = null;
        try
        {
            frame = AgentOtlpNodeHttpHandler.CreateRequestFrame(
                17,
                new Uri("https://127.0.0.1:4318/v1/traces"),
                HttpMethod.Post,
                HttpVersion.Version20,
                new List<string[]> { new[] { "content-type", "application/x-protobuf" } },
                body);

            using var document = JsonDocument.Parse(frame);
            var root = document.RootElement;
            Assert.Equal("request", root.GetProperty("kind").GetString());
            Assert.Equal(17, root.GetProperty("id").GetInt64());
            Assert.Equal("https://127.0.0.1:4318/v1/traces", root.GetProperty("uri").GetString());
            Assert.Equal("POST", root.GetProperty("method").GetString());
            Assert.Equal("h2", root.GetProperty("protocol").GetString());
            Assert.Equal("content-type", root.GetProperty("headers")[0][0].GetString());
            Assert.Equal("application/x-protobuf", root.GetProperty("headers")[0][1].GetString());
            decodedBody = root.GetProperty("body").GetBytesFromBase64();
            Assert.Equal(body, decodedBody);

            var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
                "src", "CodingAgent.Api", "Configuration", "AgentOtlpNodeHttpHandler.cs"));
            Assert.DoesNotContain("Convert.ToBase64String(body)", source, StringComparison.Ordinal);
        }
        finally
        {
            ZeroTestMaterial(decodedBody);
            ZeroTestMaterial(frame);
            ZeroTestMaterial(body);
        }
    }

    [Fact]
    public async Task ResponseContentClearsDecodedBodyOnDispose()
    {
        var body = Encoding.ASCII.GetBytes("OTLP-SENSITIVE-RESPONSE-5F62");
        var expectedLength = body.Length;
        HttpContent? content = null;
        try
        {
            content = AgentOtlpNodeHttpHandler.CreateResponseContent(body);
            Assert.Equal("OTLP-SENSITIVE-RESPONSE-5F62", await content.ReadAsStringAsync());

            content.Dispose();
            content.Dispose();

            Assert.Equal(expectedLength, body.Length);
            Assert.All(body, value => Assert.Equal(0, value));

            var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
                "src", "CodingAgent.Api", "Configuration", "AgentOtlpNodeHttpHandler.cs"));
            Assert.Contains("Content = CreateResponseContent(responseBody)", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Content = new ByteArrayContent(responseBody)", source, StringComparison.Ordinal);
        }
        finally
        {
            content?.Dispose();
            ZeroTestMaterial(body);
        }
    }

    [Fact]
    public void OversizedResponseBodyIsClearedBeforeRejection()
    {
        var body = GC.AllocateUninitializedArray<byte>((1024 * 1024) + 1);
        body.AsSpan().Fill(0xa5);
        try
        {
            var exception = Assert.ThrowsAny<Exception>(
                () => AgentOtlpNodeHttpHandler.CreateResponseContent(body));

            Assert.Equal("OTLP helper response exceeded the configured bound.", exception.Message);
            Assert.True(
                body.AsSpan().IndexOfAnyExcept((byte)0) < 0,
                "The rejected OTLP response buffer must be fully cleared.");
        }
        finally
        {
            ZeroTestMaterial(body);
        }
    }

    [Fact]
    public void SensitiveResponseFrameClearsOriginalJsonBufferOnDispose()
    {
        var frameBytes = Encoding.UTF8.GetBytes(
            """{"kind":"response","id":17,"error":null,"diagnostic":null,"status":200,"protocol":"h2","headers":{},"trailers":{},"body":"T1RMUC1TRUNSRVQtRlJBTUUtOEMyQQ=="}""");
        AgentOtlpSensitiveJsonFrame? frame = null;
        try
        {
            frame = AgentOtlpSensitiveJsonFrame.Parse(frameBytes);
            Assert.Equal("response", frame.RootElement.GetProperty("kind").GetString());
            Assert.Equal("T1RMUC1TRUNSRVQtRlJBTUUtOEMyQQ==", frame.RootElement.GetProperty("body").GetString());

            frame.Dispose();
            frame.Dispose();

            Assert.True(
                frameBytes.AsSpan().IndexOfAnyExcept((byte)0) < 0,
                "Disposing the parsed response frame must clear its original JSON storage.");

            var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
                "src", "CodingAgent.Api", "Configuration", "AgentOtlpNodeHttpHandler.cs"));
            Assert.DoesNotContain("TaskCompletionSource<JsonElement>", source, StringComparison.Ordinal);
            Assert.DoesNotContain("frame.Clone()", source, StringComparison.Ordinal);
            Assert.Contains("AgentOtlpSensitiveJsonFrame.Parse(line.ToArray())", source, StringComparison.Ordinal);
        }
        finally
        {
            frame?.Dispose();
            ZeroTestMaterial(frameBytes);
        }
    }

    [Fact]
    public void ClosedPendingResponseRejectsAndClearsLateFrame()
    {
        var frameBytes = Encoding.UTF8.GetBytes(
            """{"kind":"response","id":23,"error":null,"diagnostic":null,"status":200,"protocol":"h2","headers":{},"trailers":{},"body":"T1RMUC1MQVRFLVJFU1BPTlNFLUZSQU1FLTlENkY="}""");
        AgentOtlpSensitiveJsonFrame? frame = null;
        using var pending = new AgentOtlpPendingResponse();
        try
        {
            frame = AgentOtlpSensitiveJsonFrame.Parse(frameBytes);
            pending.Dispose();

            Assert.False(pending.TrySetResult(frame));
            Assert.True(
                frameBytes.AsSpan().IndexOfAnyExcept((byte)0) < 0,
                "A response that races with pending-request closure must be cleared immediately.");
        }
        finally
        {
            frame?.Dispose();
            ZeroTestMaterial(frameBytes);
        }
    }

    [Fact]
    public void SensitiveFrameBufferClearZeroesBackingStorage()
    {
        var secret = Encoding.ASCII.GetBytes("OTLP-SENSITIVE-FRAME-7B4E");
        using var buffer = new MemoryStream();
        byte[]? backing = null;
        var backingOffset = 0;
        try
        {
            buffer.Write(secret);
            Assert.True(buffer.TryGetBuffer(out var before));
            backing = Assert.IsType<byte[]>(before.Array);
            backingOffset = before.Offset;
            Assert.Equal(secret, backing.AsSpan(backingOffset, secret.Length).ToArray());

            AgentOtlpNodeHttpHandler.ClearSensitiveFrameBuffer(buffer);

            Assert.Equal(0, buffer.Length);
            Assert.Equal(0, buffer.Position);
            Assert.All(
                backing.AsSpan(backingOffset, secret.Length).ToArray(),
                value => Assert.Equal(0, value));
        }
        finally
        {
            if (backing is not null)
                CryptographicOperations.ZeroMemory(backing);
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    [Fact]
    public void SensitiveFrameBufferClearRejectsNonExposableStorage()
    {
        var secret = Encoding.ASCII.GetBytes("OTLP-NONEXPOSABLE-FRAME-2C91");
        using var buffer = new MemoryStream(
            secret,
            0,
            secret.Length,
            writable: true,
            publiclyVisible: false);
        try
        {
            var exception = Assert.Throws<InvalidOperationException>(
                () => AgentOtlpNodeHttpHandler.ClearSensitiveFrameBuffer(buffer));

            Assert.Equal("Sensitive OTLP frame buffer is not exposable.", exception.Message);
            Assert.Equal(secret.Length, buffer.Length);
            Assert.Equal(0, buffer.Position);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    [Fact]
    public void TlsMaterialIsCopiedAndClearedOnDispose()
    {
        var caPem = Encoding.ASCII.GetBytes("synthetic-ca-lifetime");
        var clientCertificatePem = Encoding.ASCII.GetBytes("synthetic-certificate-lifetime");
        var clientKeyPem = Encoding.ASCII.GetBytes("synthetic-private-key-lifetime");
        AgentOtlpNodeHttpHandler? handler = null;
        byte[]? ownedCaPem = null;
        byte[]? ownedClientCertificatePem = null;
        byte[]? ownedClientKeyPem = null;
        try
        {
            handler = new AgentOtlpNodeHttpHandler(
                Path.Combine(Path.GetTempPath(), "missing-node.exe"),
                Path.Combine(Path.GetTempPath(), "missing-worker.cjs"),
                Path.GetTempPath(),
                caPem,
                clientCertificatePem,
                clientKeyPem,
                TimeSpan.FromSeconds(2));
            ownedCaPem = RequireOwnedTlsMaterial(handler, "_caPem");
            ownedClientCertificatePem = RequireOwnedTlsMaterial(handler, "_clientCertificatePem");
            ownedClientKeyPem = RequireOwnedTlsMaterial(handler, "_clientKeyPem");

            Assert.NotSame(caPem, ownedCaPem);
            Assert.NotSame(clientCertificatePem, ownedClientCertificatePem);
            Assert.NotSame(clientKeyPem, ownedClientKeyPem);
            Assert.Equal(caPem, ownedCaPem);
            Assert.Equal(clientCertificatePem, ownedClientCertificatePem);
            Assert.Equal(clientKeyPem, ownedClientKeyPem);

            var ownedCaFirst = ownedCaPem[0];
            var ownedCertificateFirst = ownedClientCertificatePem[0];
            var ownedKeyFirst = ownedClientKeyPem[0];
            caPem[0] ^= 0xff;
            clientCertificatePem[0] ^= 0xff;
            clientKeyPem[0] ^= 0xff;
            Assert.Equal(ownedCaFirst, ownedCaPem[0]);
            Assert.Equal(ownedCertificateFirst, ownedClientCertificatePem[0]);
            Assert.Equal(ownedKeyFirst, ownedClientKeyPem[0]);

            handler.Dispose();

            AssertOwnedTlsMaterialCleared(
                handler,
                ownedCaPem,
                ownedClientCertificatePem,
                ownedClientKeyPem);
        }
        finally
        {
            handler?.Dispose();
            ZeroTestMaterial(ownedClientKeyPem);
            ZeroTestMaterial(ownedClientCertificatePem);
            ZeroTestMaterial(ownedCaPem);
            ZeroTestMaterial(clientKeyPem);
            ZeroTestMaterial(clientCertificatePem);
            ZeroTestMaterial(caPem);
        }
    }

    [Fact]
    public async Task TlsMaterialIsClearedAfterRejectedStartupAttempt()
    {
        var caPem = Encoding.ASCII.GetBytes("synthetic-ca-startup");
        var clientCertificatePem = Encoding.ASCII.GetBytes("synthetic-certificate-startup");
        var clientKeyPem = Encoding.ASCII.GetBytes("synthetic-private-key-startup");
        var missingRoot = Path.Combine(Path.GetTempPath(), $"coding-agent-missing-{Guid.NewGuid():N}");
        AgentOtlpNodeHttpHandler? handler = null;
        byte[]? ownedCaPem = null;
        byte[]? ownedClientCertificatePem = null;
        byte[]? ownedClientKeyPem = null;
        try
        {
            Assert.False(Directory.Exists(missingRoot));
            handler = new AgentOtlpNodeHttpHandler(
                Path.Combine(missingRoot, "node.exe"),
                Path.Combine(missingRoot, "worker.cjs"),
                Path.Combine(missingRoot, "scratch"),
                caPem,
                clientCertificatePem,
                clientKeyPem,
                TimeSpan.FromSeconds(2));
            ownedCaPem = RequireOwnedTlsMaterial(handler, "_caPem");
            ownedClientCertificatePem = RequireOwnedTlsMaterial(handler, "_clientCertificatePem");
            ownedClientKeyPem = RequireOwnedTlsMaterial(handler, "_clientKeyPem");
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://127.0.0.1:9/v1/traces")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent([])
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => invoker.SendAsync(request, CancellationToken.None));

            Assert.Equal("The configured OTLP helper scratch directory is invalid.", exception.Message);
            AssertOwnedTlsMaterialCleared(
                handler,
                ownedCaPem,
                ownedClientCertificatePem,
                ownedClientKeyPem);
            Assert.False(Directory.Exists(missingRoot));
        }
        finally
        {
            handler?.Dispose();
            ZeroTestMaterial(ownedClientKeyPem);
            ZeroTestMaterial(ownedClientCertificatePem);
            ZeroTestMaterial(ownedCaPem);
            ZeroTestMaterial(clientKeyPem);
            ZeroTestMaterial(clientCertificatePem);
            ZeroTestMaterial(caPem);
        }
    }

    [Fact]
    public async Task Ipv6LiteralUsesIpSanWithoutBracketedSni()
    {
        if (!OperatingSystem.IsWindows() || !Socket.OSSupportsIPv6)
            return;

        var reviewedNode = RequireReviewedNodePeerPath();
        var reviewedWorker = RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Api", "OtlpTransport", "agent-otlp-node-worker.cjs");
        var directory = Directory.CreateTempSubdirectory("coding-agent-otlp-helper-ipv6-");
        using var authorityKey = RSA.Create(2048);
        using var authority = CreateCertificateAuthority(authorityKey);
        using var serverKey = RSA.Create(2048);
        using var server = CreateIssuedCertificate(
            authority,
            serverKey,
            "otlp-ipv6-server",
            "1.3.6.1.5.5.7.3.1",
            IPAddress.IPv6Loopback);
        using var clientKey = RSA.Create(2048);
        using var client = CreateIssuedCertificate(
            authority,
            clientKey,
            "otlp-ipv6-client",
            "1.3.6.1.5.5.7.3.2",
            ipAddress: null);
        var caPem = Encoding.ASCII.GetBytes(authority.ExportCertificatePem());
        var clientCertificatePem = Encoding.ASCII.GetBytes(
            client.ExportCertificatePem() + "\n" + authority.ExportCertificatePem());
        var clientKeyPem = Encoding.ASCII.GetBytes(clientKey.ExportPkcs8PrivateKeyPem());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = StartIpv6Peer(reviewedNode, directory.FullName);

        try
        {
            var peerConfiguration = JsonSerializer.Serialize(new
            {
                ca = authority.ExportCertificatePem(),
                serverCertificate = server.ExportCertificatePem(),
                serverKey = serverKey.ExportPkcs8PrivateKeyPem(),
                expectedClientSha256 = Convert.ToHexString(SHA256.HashData(client.RawData)).ToLowerInvariant()
            });
            await peer.StandardInput.WriteLineAsync(peerConfiguration.AsMemory(), deadline.Token);
            peer.StandardInput.Close();
            var ready = ParsePeerFrame(
                await peer.StandardOutput.ReadLineAsync(deadline.Token),
                "ready");
            var port = ready.GetProperty("port").GetInt32();

            using var handler = new AgentOtlpNodeHttpHandler(
                reviewedNode,
                reviewedWorker,
                directory.FullName,
                caPem,
                clientCertificatePem,
                clientKeyPem,
                TimeSpan.FromSeconds(10));
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"https://[::1]:{port}/v1/traces")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent([])
            };

            using var response = await invoker.SendAsync(request, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("OK", await response.Content.ReadAsStringAsync(deadline.Token));

            var result = ParsePeerFrame(
                await peer.StandardOutput.ReadLineAsync(deadline.Token),
                "result");
            Assert.True(result.GetProperty("authorized").GetBoolean());
            Assert.True(result.GetProperty("clientMatched").GetBoolean());
            Assert.Equal("IPv6", result.GetProperty("remoteFamily").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("servername").ValueKind);
            await peer.WaitForExitAsync(deadline.Token);
            var stderr = await peer.StandardError.ReadToEndAsync(deadline.Token);
            Assert.True(peer.ExitCode == 0, $"IPv6 peer failed (exit={peer.ExitCode}; stderr={stderr}).");
        }
        finally
        {
            if (!peer.HasExited)
            {
                peer.Kill(entireProcessTree: true);
                await peer.WaitForExitAsync(CancellationToken.None);
            }
            CryptographicOperations.ZeroMemory(caPem);
            CryptographicOperations.ZeroMemory(clientCertificatePem);
            CryptographicOperations.ZeroMemory(clientKeyPem);
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledH2ConnectOnlyOutlivesCallerWhenAnotherWaiterNeedsIt(bool retainSecondWaiter)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var reviewedNode = RequireReviewedNodePeerPath();
        var reviewedWorker = RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Api", "OtlpTransport", "agent-otlp-node-worker.cjs");
        using var authorityKey = RSA.Create(2048);
        using var authority = CreateCertificateAuthority(authorityKey);
        using var serverKey = RSA.Create(2048);
        using var server = CreateIssuedCertificate(
            authority,
            serverKey,
            "otlp-cancel-server",
            "1.3.6.1.5.5.7.3.1",
            IPAddress.Loopback);
        using var clientKey = RSA.Create(2048);
        using var client = CreateIssuedCertificate(
            authority,
            clientKey,
            "otlp-cancel-client",
            "1.3.6.1.5.5.7.3.2",
            ipAddress: null);
        var caPem = Encoding.ASCII.GetBytes(authority.ExportCertificatePem());
        var clientCertificatePem = Encoding.ASCII.GetBytes(
            client.ExportCertificatePem() + "\n" + authority.ExportCertificatePem());
        var clientKeyPem = Encoding.ASCII.GetBytes(clientKey.ExportPkcs8PrivateKeyPem());
        byte[]? initialization = null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = StartCancellationPeer(reviewedNode, Path.GetDirectoryName(reviewedWorker)!);
        using var helper = StartReviewedWorker(reviewedNode, reviewedWorker);

        try
        {
            var peerConfiguration = JsonSerializer.Serialize(new
            {
                kind = "init",
                ca = authority.ExportCertificatePem(),
                certificate = server.ExportCertificatePem() + "\n" + authority.ExportCertificatePem(),
                key = serverKey.ExportPkcs8PrivateKeyPem()
            });
            await peer.StandardInput.WriteLineAsync(peerConfiguration.AsMemory(), deadline.Token);
            await peer.StandardInput.FlushAsync(deadline.Token);
            var ready = ParsePeerFrame(
                await peer.StandardOutput.ReadLineAsync(deadline.Token),
                "ready");
            var port = ready.GetProperty("port").GetInt32();
            var origin = new Uri($"https://127.0.0.1:{port}/", UriKind.Absolute);

            initialization = CreateWorkerInitialization(
                origin,
                caPem,
                clientCertificatePem,
                clientKeyPem);
            await helper.StandardInput.BaseStream.WriteAsync(initialization, deadline.Token);
            await helper.StandardInput.BaseStream.FlushAsync(deadline.Token);
            ParsePeerFrame(
                await helper.StandardOutput.ReadLineAsync(deadline.Token),
                "ready");

            var frames = new List<object>
            {
                new
                {
                    kind = "request",
                    id = 1,
                    uri = new Uri(origin, "v1/traces").AbsoluteUri,
                    method = "POST",
                    protocol = "h2",
                    headers = Array.Empty<string[]>(),
                    body = string.Empty
                }
            };
            if (retainSecondWaiter)
            {
                frames.Add(new
                {
                    kind = "request",
                    id = 2,
                    uri = new Uri(origin, "v1/metrics").AbsoluteUri,
                    method = "POST",
                    protocol = "h2",
                    headers = Array.Empty<string[]>(),
                    body = string.Empty
                });
            }
            frames.Add(new { kind = "cancel", id = 1 });
            var controlBytes = Encoding.UTF8.GetBytes(
                string.Join("\n", frames.Select(frame => JsonSerializer.Serialize(frame))) + "\n");
            try
            {
                await helper.StandardInput.BaseStream.WriteAsync(controlBytes, deadline.Token);
                await helper.StandardInput.BaseStream.FlushAsync(deadline.Token);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(controlBytes);
            }

            var responseCount = retainSecondWaiter ? 2 : 1;
            var responses = new Dictionary<long, JsonElement>();
            for (var index = 0; index < responseCount; index++)
            {
                var response = ParsePeerFrame(
                    await helper.StandardOutput.ReadLineAsync(deadline.Token),
                    "response");
                responses.Add(response.GetProperty("id").GetInt64(), response);
            }

            Assert.Equal("cancelled", responses[1].GetProperty("error").GetString());
            Assert.Equal(0, responses[1].GetProperty("tlsVerified").GetInt32());
            if (retainSecondWaiter)
            {
                Assert.Equal(JsonValueKind.Null, responses[2].GetProperty("error").ValueKind);
                Assert.Equal(200, responses[2].GetProperty("status").GetInt32());
                Assert.Equal("b2s=", responses[2].GetProperty("body").GetString());
                Assert.Equal(1, responses[2].GetProperty("tlsVerified").GetInt32());
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
            await peer.StandardInput.WriteLineAsync("{\"kind\":\"report\"}".AsMemory(), deadline.Token);
            await peer.StandardInput.FlushAsync(deadline.Token);
            var report = ParsePeerFrame(
                await peer.StandardOutput.ReadLineAsync(deadline.Token),
                "report");
            Assert.Equal(retainSecondWaiter ? 1 : 0, report.GetProperty("secure").GetInt32());
            Assert.Equal(retainSecondWaiter ? 1 : 0, report.GetProperty("sessions").GetInt32());
            Assert.Equal(retainSecondWaiter ? 1 : 0, report.GetProperty("streams").GetInt32());
            Assert.False(
                helper.HasExited,
                "The reviewed helper must remain available after the cancellation boundary.");
        }
        finally
        {
            if (!helper.HasExited)
            {
                try
                {
                    var shutdown = "{\"kind\":\"shutdown\"}\n"u8.ToArray();
                    await helper.StandardInput.BaseStream.WriteAsync(shutdown, CancellationToken.None);
                    await helper.StandardInput.BaseStream.FlushAsync(CancellationToken.None);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException) { }
            }
            await StopProcessAsync(helper);
            await StopProcessAsync(peer);
            if (initialization is not null)
                CryptographicOperations.ZeroMemory(initialization);
            CryptographicOperations.ZeroMemory(caPem);
            CryptographicOperations.ZeroMemory(clientCertificatePem);
            CryptographicOperations.ZeroMemory(clientKeyPem);
        }
    }

    private static Process StartCancellationPeer(string reviewedNode, string workingDirectory) =>
        StartNode(reviewedNode, workingDirectory, "-e", H2CancellationPeerScript);

    private static Process StartReviewedWorker(string reviewedNode, string reviewedWorker) =>
        StartNode(reviewedNode, Path.GetDirectoryName(reviewedWorker)!, reviewedWorker);

    private static Process StartNode(
        string reviewedNode,
        string workingDirectory,
        params string[] arguments)
    {
        var start = new ProcessStartInfo(reviewedNode)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory
        };
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        }
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Unable to start the reviewed Node process.");
    }

    private static byte[] CreateWorkerInitialization(
        Uri origin,
        ReadOnlySpan<byte> caPem,
        ReadOnlySpan<byte> clientCertificatePem,
        ReadOnlySpan<byte> clientKeyPem)
    {
        var originBytes = Encoding.UTF8.GetBytes(origin.AbsoluteUri);
        var frame = GC.AllocateUninitializedArray<byte>(checked(
            24 + originBytes.Length + caPem.Length + clientCertificatePem.Length + clientKeyPem.Length));
        "CAOTLP01"u8.CopyTo(frame);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8, 4), originBytes.Length);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(12, 4), caPem.Length);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(16, 4), clientCertificatePem.Length);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(20, 4), clientKeyPem.Length);
        var offset = 24;
        originBytes.CopyTo(frame, offset);
        offset += originBytes.Length;
        caPem.CopyTo(frame.AsSpan(offset));
        offset += caPem.Length;
        clientCertificatePem.CopyTo(frame.AsSpan(offset));
        offset += clientCertificatePem.Length;
        clientKeyPem.CopyTo(frame.AsSpan(offset));
        CryptographicOperations.ZeroMemory(originBytes);
        return frame;
    }

    private static async Task StopProcessAsync(Process process)
    {
        if (!process.HasExited)
        {
            try
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await process.WaitForExitAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static Process StartIpv6Peer(string reviewedNode, string workingDirectory)
    {
        var start = new ProcessStartInfo(reviewedNode)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory
        };
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        }
        start.Environment["TEMP"] = workingDirectory;
        start.Environment["TMP"] = workingDirectory;
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(Ipv6PeerScript);
        return Process.Start(start) ?? throw new InvalidOperationException("Unable to start the IPv6 test peer.");
    }

    private static JsonElement ParsePeerFrame(string? line, string expectedKind)
    {
        Assert.False(string.IsNullOrEmpty(line));
        using var document = JsonDocument.Parse(line!);
        var root = document.RootElement;
        Assert.Equal(expectedKind, root.GetProperty("kind").GetString());
        return root.Clone();
    }

    private static X509Certificate2 CreateCertificateAuthority(RSA key)
    {
        var request = new CertificateRequest(
            $"CN=otlp-ipv6-root-{Guid.NewGuid():N}",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
    }

    private static X509Certificate2 CreateIssuedCertificate(
        X509Certificate2 issuer,
        RSA key,
        string commonName,
        string enhancedKeyUsage,
        IPAddress? ipAddress)
    {
        var request = new CertificateRequest(
            $"CN={commonName}-{Guid.NewGuid():N}",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(enhancedKeyUsage) },
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (ipAddress is not null)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(ipAddress);
            request.CertificateExtensions.Add(names.Build());
        }

        using var issued = request.Create(
            issuer,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(1),
            RandomNumberGenerator.GetBytes(16));
        return issued.CopyWithPrivateKey(key);
    }

    private const string H2CancellationPeerScript = """
        'use strict';
        const http2 = require('node:http2');
        let input = '';
        let server;
        let secure = 0;
        let sessions = 0;
        let streams = 0;
        process.stdin.setEncoding('utf8');
        process.stdin.on('data', chunk => {
          input += chunk;
          for (;;) {
            const end = input.indexOf('\n');
            if (end < 0) return;
            const frame = JSON.parse(input.slice(0, end));
            input = input.slice(end + 1);
            if (frame.kind === 'init') {
              server = http2.createSecureServer({
                key: frame.key,
                cert: frame.certificate,
                ca: frame.ca,
                requestCert: true,
                rejectUnauthorized: true,
                allowHTTP1: false,
                minVersion: 'TLSv1.2',
                maxVersion: 'TLSv1.3'
              });
              server.on('secureConnection', () => secure++);
              server.on('session', () => sessions++);
              server.on('stream', stream => {
                streams++;
                stream.respond({':status': 200});
                stream.end('ok');
              });
              server.on('tlsClientError', () => {});
              server.listen({host: '127.0.0.1', port: 0}, () => {
                console.log(JSON.stringify({kind: 'ready', port: server.address().port}));
              });
            } else if (frame.kind === 'report') {
              console.log(JSON.stringify({kind: 'report', secure, sessions, streams}));
              server.close();
            }
          }
        });
        """;

    private const string Ipv6PeerScript = """
        'use strict';
        const crypto = require('node:crypto');
        const tls = require('node:tls');
        let input = '';
        process.stdin.setEncoding('utf8');
        process.stdin.on('data', chunk => input += chunk);
        process.stdin.on('end', () => {
          const config = JSON.parse(input);
          const server = tls.createServer({
            key: config.serverKey,
            cert: config.serverCertificate,
            ca: config.ca,
            requestCert: true,
            rejectUnauthorized: true,
            minVersion: 'TLSv1.2',
            maxVersion: 'TLSv1.2',
            ALPNProtocols: ['http/1.1']
          }, socket => {
            let request = Buffer.alloc(0);
            socket.on('data', chunk => {
              request = Buffer.concat([request, chunk]);
              if (request.length > 16384) return socket.destroy(Error('request_too_large'));
              if (request.indexOf('\r\n\r\n') < 0) return;
              const peer = socket.getPeerCertificate();
              const digest = peer.raw
                ? crypto.createHash('sha256').update(peer.raw).digest('hex')
                : null;
              const result = {
                kind: 'result',
                authorized: socket.authorized,
                clientMatched: digest === config.expectedClientSha256,
                remoteFamily: socket.remoteFamily,
                servername: socket.servername || null
              };
              socket.end('HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK', () => {
                console.log(JSON.stringify(result));
                server.close();
              });
            });
          });
          server.on('tlsClientError', error => {
            console.log(JSON.stringify({kind: 'failure', code: String(error.code || 'TLS_FAILED')}));
            server.close();
            process.exitCode = 2;
          });
          server.listen({host: '::1', port: 0, ipv6Only: true}, () => {
            console.log(JSON.stringify({kind: 'ready', port: server.address().port}));
          });
        });
        """;

    private static byte[] RequireOwnedTlsMaterial(AgentOtlpNodeHttpHandler handler, string fieldName)
    {
        var field = typeof(AgentOtlpNodeHttpHandler).GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Unable to inspect {fieldName}.");
        return Assert.IsType<byte[]>(field.GetValue(handler));
    }

    private static void AssertOwnedTlsMaterialCleared(
        AgentOtlpNodeHttpHandler handler,
        params byte[][] ownedMaterials)
    {
        foreach (var fieldName in new[] { "_caPem", "_clientCertificatePem", "_clientKeyPem" })
        {
            var field = typeof(AgentOtlpNodeHttpHandler).GetField(
                fieldName,
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"Unable to inspect {fieldName}.");
            Assert.Null(field.GetValue(handler));
        }

        foreach (var material in ownedMaterials)
            Assert.All(material, value => Assert.Equal(0, value));
    }

    private static void ZeroTestMaterial(byte[]? material)
    {
        if (material is not null)
            CryptographicOperations.ZeroMemory(material);
    }

    private static string RequireReviewedNodePath()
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

    private static string RequireReviewedNodePeerPath()
    {
        const string variable = "CODING_AGENT_TEST_WINDOWS_OTLP_NODE_PATH";
        var path = RequireReviewedNodePath();
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 128 * 1024,
            FileOptions.SequentialScan);
        var identity = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (!string.Equals(
                identity,
                "5c976096e04e5c2c1f091938926234cc9fbebfe9787ddd149351b3b0ecc707b5",
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{variable} did not match the reviewed Node executable identity.");
        }

        return path;
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetPath)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J");
        start.ArgumentList.Add(junctionPath);
        start.ArgumentList.Add(targetPath);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to create test junction.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(
            process.ExitCode == 0,
            $"Unable to create test junction (exit={process.ExitCode}; stdout={stdout}; stderr={stderr}).");
    }
}
