using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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