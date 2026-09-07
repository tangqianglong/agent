using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DockerDaemonTlsPeerIdentityProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "CodingAgent",
        "docker-daemon-peer-probe-tests",
        Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    public DockerDaemonTlsPeerIdentityProbeTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task ProbeAsync_ValidMutualTlsChainHostnameLeafAndSpkiPinsIsVerified()
    {
        using var authority = CreateAuthority();
        using var serverCertificate = CreateServerCertificate(authority.Intermediate, includeServerAuth: true);
        using var clientCertificate = CreateClientCertificate(authority.Root);
        await using var server = LoopbackServer.StartTls(serverCertificate, authority.Intermediate, authority.Root);
        using var material = CreateMaterial(authority.Root, clientCertificate, serverCertificate, server.Port);

        var result = await material.Probe.ProbeAsync();

        Assert.Equal(DockerDaemonTlsPeerIdentityProbeStatus.Verified, result.Status);
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ProbeAsync_LeafPinMismatchFailsClosed()
    {
        using var authority = CreateAuthority();
        using var serverCertificate = CreateServerCertificate(authority.Intermediate, includeServerAuth: true);
        using var clientCertificate = CreateClientCertificate(authority.Root);
        await using var server = LoopbackServer.StartTls(serverCertificate, authority.Intermediate, authority.Root);
        using var material = CreateMaterial(
            authority.Root,
            clientCertificate,
            serverCertificate,
            server.Port,
            expectedLeafSha256: DifferentDigest(LeafSha256(serverCertificate)));

        var result = await material.Probe.ProbeAsync();

        Assert.Equal(DockerDaemonTlsPeerIdentityProbeStatus.VerificationFailed, result.Status);
    }

    [Fact]
    public async Task ProbeAsync_SpkiPinMismatchFailsClosed()
    {
        using var authority = CreateAuthority();
        using var serverCertificate = CreateServerCertificate(authority.Intermediate, includeServerAuth: true);
        using var clientCertificate = CreateClientCertificate(authority.Root);
        await using var server = LoopbackServer.StartTls(serverCertificate, authority.Intermediate, authority.Root);
        using var material = CreateMaterial(
            authority.Root,
            clientCertificate,
            serverCertificate,
            server.Port,
            expectedSpkiSha256: DifferentDigest(SpkiSha256(serverCertificate)));

        var result = await material.Probe.ProbeAsync();

        Assert.Equal(DockerDaemonTlsPeerIdentityProbeStatus.VerificationFailed, result.Status);
    }

    [Fact]
    public async Task ProbeAsync_HostnameMismatchFailsClosedWithoutLeakingPeerMaterial()
    {
        using var authority = CreateAuthority();
        using var serverCertificate = CreateServerCertificate(
            authority.Intermediate,
            includeServerAuth: true,
            subjectAlternativeIpAddress: IPAddress.Parse("192.0.2.1"));
        using var clientCertificate = CreateClientCertificate(authority.Root);
        await using var server = LoopbackServer.StartTls(serverCertificate, authority.Intermediate, authority.Root);
        using var material = CreateMaterial(authority.Root, clientCertificate, serverCertificate, server.Port);

        var result = await material.Probe.ProbeAsync();

        Assert.Equal(DockerDaemonTlsPeerIdentityProbeStatus.VerificationFailed, result.Status);
        var rendered = result.ToString();
        Assert.DoesNotContain("127.0.0.1", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(serverCertificate.Subject, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(LeafSha256(serverCertificate), rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(SpkiSha256(serverCertificate), rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeAsync_UntrustedServerAuthorityFailsClosed()
    {
        using var clientAuthority = CreateAuthority();
        using var serverAuthority = CreateAuthority();
        using var serverCertificate = CreateServerCertificate(serverAuthority.Intermediate, includeServerAuth: true);
        using var clientCertificate = CreateClientCertificate(clientAuthority.Root);
        await using var server = LoopbackServer.StartTls(serverCertificate, serverAuthority.Intermediate, serverAuthority.Root);
        using var material = CreateMaterial(
            clientAuthority.Root,
            clientCertificate,
            serverCertificate,
            server.Port);

        var result = await material.Probe.ProbeAsync();

        Assert.Equal(DockerDaemonTlsPeerIdentityProbeStatus.VerificationFailed, result.Status);
    }

    [Fact]
    public async Task ProbeAsync_ServerCertificateWithoutServerAuthEkuFailsClosed()
    {
        using var authority = CreateAuthority();
        using var serverCertificate = CreateServerCertificate(authority.Intermediate, includeServerAuth: false);
        using var clientCertificate = CreateClientCertificate(authority.Root);
        await using var server = LoopbackServer.StartTls(serverCertificate, authority.Intermediate, authority.Root);
        using var material = CreateMaterial(authority.Root, clientCertificate, serverCertificate, server.Port);

        var result = await material.Probe.ProbeAsync();

        Assert.Equal(DockerDaemonTlsPeerIdentityProbeStatus.VerificationFailed, result.Status);
    }

    [Theory]
    [InlineData(-3, -1)]
    [InlineData(1, 3)]
    public async Task ProbeAsync_ServerCertificateOutsideValidityWindowFailsClosed(
        int notBeforeOffsetDays,
        int notAfterOffsetDays)
    {
        using var authority = CreateAuthority();
        using var serverCertificate = CreateServerCertificate(
            authority.Intermediate,
            includeServerAuth: true,
            notBefore: _now.AddDays(notBeforeOffsetDays),
            notAfter: _now.AddDays(notAfterOffsetDays));
        using var clientCertificate = CreateClientCertificate(authority.Root);
        await using var server = LoopbackServer.StartTls(serverCertificate, authority.Intermediate, authority.Root);
        using var material = CreateMaterial(authority.Root, clientCertificate, serverCertificate, server.Port);

        var result = await material.Probe.ProbeAsync();

        Assert.Equal(DockerDaemonTlsPeerIdentityProbeStatus.VerificationFailed, result.Status);
    }

    [Fact]
    public async Task ProbeAsync_HandshakeDeadlineReturnsOnlyTimedOut()
    {
        using var authority = CreateAuthority();
        using var serverCertificate = CreateServerCertificate(authority.Intermediate, includeServerAuth: true);
        using var clientCertificate = CreateClientCertificate(authority.Root);
        await using var server = LoopbackServer.StartWithoutHandshake();
        using var material = CreateMaterial(
            authority.Root,
            clientCertificate,
            serverCertificate,
            server.Port,
            timeoutSeconds: 1);

        var result = await material.Probe.ProbeAsync();

        Assert.Equal(DockerDaemonTlsPeerIdentityProbeStatus.TimedOut, result.Status);
    }

    [Fact]
    public async Task ProbeAsync_CallerCancellationPropagates()
    {
        using var authority = CreateAuthority();
        using var serverCertificate = CreateServerCertificate(authority.Intermediate, includeServerAuth: true);
        using var clientCertificate = CreateClientCertificate(authority.Root);
        await using var server = LoopbackServer.StartWithoutHandshake();
        using var material = CreateMaterial(
            authority.Root,
            clientCertificate,
            serverCertificate,
            server.Port,
            timeoutSeconds: 10);
        using var cancellation = new CancellationTokenSource();
        var probeTask = material.Probe.ProbeAsync(cancellation.Token);
        await server.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probeTask);
    }

    [Fact]
    public async Task ProbeAsync_MalformedEndpointFailsBeforeTlsMaterialResolution()
    {
        var provider = new ThrowingTlsMaterialProvider();
        var options = CreateOptions(
            "tcp://Docker.invalid:2376",
            "/not/read/ca.pem",
            "/not/read/cert.pem",
            "/not/read/key.pem",
            new string('a', 64),
            new string('b', 64),
            timeoutSeconds: 1);
        var probe = new DockerDaemonTlsPeerIdentityProbe(options, provider, new FixedTimeProvider(_now));

        var result = await probe.ProbeAsync();

        Assert.Equal(DockerDaemonTlsPeerIdentityProbeStatus.InvalidConfiguration, result.Status);
        Assert.Equal(0, provider.ResolveCalls);
    }

    [Fact]
    public async Task ProbeAsync_SameKeyReissueStillRequiresNewLeafPin()
    {
        using var authority = CreateAuthority();
        using var sharedKey = RSA.Create(2048);
        using var previousCertificate = CreateServerCertificate(
            authority.Intermediate,
            includeServerAuth: true,
            key: sharedKey,
            serial: RandomNumberGenerator.GetBytes(16));
        using var renewedCertificate = CreateServerCertificate(
            authority.Intermediate,
            includeServerAuth: true,
            key: sharedKey,
            serial: RandomNumberGenerator.GetBytes(16));
        Assert.Equal(SpkiSha256(previousCertificate), SpkiSha256(renewedCertificate));
        Assert.NotEqual(LeafSha256(previousCertificate), LeafSha256(renewedCertificate));
        using var clientCertificate = CreateClientCertificate(authority.Root);
        await using var server = LoopbackServer.StartTls(renewedCertificate, authority.Intermediate, authority.Root);
        using var material = CreateMaterial(
            authority.Root,
            clientCertificate,
            renewedCertificate,
            server.Port,
            expectedLeafSha256: LeafSha256(previousCertificate),
            expectedSpkiSha256: SpkiSha256(previousCertificate));

        var result = await material.Probe.ProbeAsync();

        Assert.Equal(DockerDaemonTlsPeerIdentityProbeStatus.VerificationFailed, result.Status);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
            return;
        var fullRoot = Path.GetFullPath(_root);
        var expectedParent = Path.GetFullPath(Path.Combine(
            Path.GetTempPath(),
            "CodingAgent",
            "docker-daemon-peer-probe-tests"));
        if (!string.Equals(
                Path.GetDirectoryName(fullRoot),
                expectedParent,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Refusing to clean a TLS peer-probe test directory outside its root.");
        }
        Directory.Delete(fullRoot, recursive: true);
    }

    private Authority CreateAuthority()
    {
        var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var root = CreateCertificateAuthority($"CN=CodingAgentTestRoot{suffix}", issuer: null, isRoot: true);
        try
        {
            var intermediate = CreateCertificateAuthority(
                $"CN=CodingAgentTestIntermediate{suffix}",
                root,
                isRoot: false);
            return new Authority(root, intermediate);
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }

    private X509Certificate2 CreateCertificateAuthority(
        string subject,
        X509Certificate2? issuer,
        bool isRoot)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            subject,
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, !isRoot, isRoot ? 1 : 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (issuer is null)
            return request.CreateSelfSigned(_now.AddDays(-10), _now.AddDays(10));

        using var issued = request.Create(
            issuer,
            _now.AddDays(-5),
            _now.AddDays(5),
            PositiveSerial());
        return issued.CopyWithPrivateKey(key);
    }

    private X509Certificate2 CreateServerCertificate(
        X509Certificate2 issuer,
        bool includeServerAuth,
        IPAddress? subjectAlternativeIpAddress = null,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null,
        RSA? key = null,
        byte[]? serial = null)
    {
        var ownsKey = key is null;
        key ??= RSA.Create(2048);
        try
        {
            var request = new CertificateRequest(
                "CN=docker-daemon.test",
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                true));
            var usages = new OidCollection();
            usages.Add(new Oid(includeServerAuth
                ? DockerClientTlsMaterialIdentityProvider.ServerAuthenticationOid
                : DockerClientTlsMaterialIdentityProvider.ClientAuthenticationOid));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, true));
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(subjectAlternativeIpAddress ?? IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            using var issued = request.Create(
                issuer,
                notBefore ?? _now.AddDays(-1),
                notAfter ?? _now.AddDays(1),
                serial ?? PositiveSerial());
            return issued.CopyWithPrivateKey(key);
        }
        finally
        {
            if (ownsKey)
                key.Dispose();
        }
    }

    private X509Certificate2 CreateClientCertificate(X509Certificate2 issuer)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=peer-probe-client",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var usages = new OidCollection
        {
            new(DockerClientTlsMaterialIdentityProvider.ClientAuthenticationOid)
        };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var issued = request.Create(
            issuer,
            _now.AddDays(-1),
            _now.AddDays(1),
            PositiveSerial());
        return issued.CopyWithPrivateKey(key);
    }

    private ProbeMaterial CreateMaterial(
        X509Certificate2 trustedRoot,
        X509Certificate2 clientCertificate,
        X509Certificate2 pinnedServerCertificate,
        int port,
        string? expectedLeafSha256 = null,
        string? expectedSpkiSha256 = null,
        int timeoutSeconds = 3)
    {
        var directory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var caPath = Path.Combine(directory, "ca.pem");
        var clientPath = Path.Combine(directory, "cert.pem");
        var keyPath = Path.Combine(directory, "key.pem");
        WriteText(caPath, CertificatePem(trustedRoot), privateKey: false);
        WriteText(
            clientPath,
            CertificatePem(clientCertificate).TrimEnd() + "\n" + CertificatePem(trustedRoot),
            privateKey: false);
        WriteText(keyPath, PrivateKeyPem(clientCertificate), privateKey: true);
        var configDirectory = Path.Combine(directory, "docker-cli-empty");
        Directory.CreateDirectory(configDirectory);
        var options = CreateOptions(
            $"tcp://127.0.0.1:{port}",
            caPath,
            clientPath,
            keyPath,
            expectedLeafSha256 ?? LeafSha256(pinnedServerCertificate),
            expectedSpkiSha256 ?? SpkiSha256(pinnedServerCertificate),
            timeoutSeconds,
            configDirectory);
        var provider = new DockerClientTlsMaterialIdentityProvider(
            options,
            new FixedTimeProvider(_now));
        var probe = new DockerDaemonTlsPeerIdentityProbe(
            options,
            provider,
            new FixedTimeProvider(_now));
        return new ProbeMaterial(probe, provider);
    }

    private static AgentExecutionOptions CreateOptions(
        string dockerHost,
        string caPath,
        string clientPath,
        string keyPath,
        string expectedLeafSha256,
        string expectedSpkiSha256,
        int timeoutSeconds,
        string? configDirectory = null) => new()
        {
            Backend = "Docker",
            DockerExecutable = OperatingSystem.IsWindows()
                ? @"C:\Program Files\Docker\docker.exe"
                : "/usr/bin/docker",
            DockerHost = dockerHost,
            DockerTlsCaCertificatePath = caPath,
            DockerTlsClientCertificatePath = clientPath,
            DockerTlsClientKeyPath = keyPath,
            DockerExpectedServerLeafCertificateSha256 = expectedLeafSha256,
            DockerExpectedServerPublicKeySpkiSha256 = expectedSpkiSha256,
            DockerCliConfigDirectory = configDirectory ?? (OperatingSystem.IsWindows()
                ? @"C:\Docker\config-empty"
                : "/tmp/docker-config-empty"),
            DockerProbeTimeoutSeconds = timeoutSeconds
        };

    private static byte[] PositiveSerial()
    {
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7f;
        return serial;
    }

    private static string LeafSha256(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.RawDataMemory.Span));

    private static string SpkiSha256(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    private static string DifferentDigest(string value) =>
        (value[0] == '0' ? '1' : '0') + value[1..];

    private static string CertificatePem(X509Certificate2 certificate) =>
        PemEncoding.WriteString("CERTIFICATE", certificate.RawData);

    private static string PrivateKeyPem(X509Certificate2 certificate)
    {
        using var key = certificate.GetRSAPrivateKey() ??
                        throw new InvalidOperationException("Expected an RSA private key.");
        return key.ExportPkcs8PrivateKeyPem();
    }

    private static void WriteText(string path, string contents, bool privateKey)
    {
        File.WriteAllText(path, contents, new UTF8Encoding(false));
        if (privateKey && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static void RemoveWindowsTestCertificatesFromCurrentUserStore(params string[] thumbprints)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            foreach (var thumbprint in thumbprints)
            {
                var matches = store.Certificates.Find(
                    X509FindType.FindByThumbprint,
                    thumbprint,
                    validOnly: false);
                foreach (var certificate in matches)
                {
                    store.Remove(certificate);
                    certificate.Dispose();
                }
            }
        }
        catch (Exception exception) when (
            exception is CryptographicException or UnauthorizedAccessException or
            PlatformNotSupportedException)
        {
            // Best-effort cleanup must not mask the test result.
        }
    }

    private sealed record Authority(X509Certificate2 Root, X509Certificate2 Intermediate) : IDisposable
    {
        public void Dispose()
        {
            RemoveWindowsTestCertificatesFromCurrentUserStore(Root.Thumbprint, Intermediate.Thumbprint);
            Intermediate.Dispose();
            Root.Dispose();
        }
    }

    private sealed record ProbeMaterial(
        DockerDaemonTlsPeerIdentityProbe Probe,
        DockerClientTlsMaterialIdentityProvider Provider) : IDisposable
    {
        public void Dispose() => Provider.Dispose();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class ThrowingTlsMaterialProvider : IDockerClientTlsMaterialIdentityProvider
    {
        private int _resolveCalls;
        public int ResolveCalls => Volatile.Read(ref _resolveCalls);

        public DockerClientTlsMaterialIdentity ResolveAndVerify() =>
            throw new InvalidOperationException("Must not resolve TLS material.");

        public DockerClientTlsMaterialSnapshot ResolveSnapshotAndVerify()
        {
            Interlocked.Increment(ref _resolveCalls);
            throw new InvalidOperationException("Must not resolve TLS material.");
        }
    }

    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Task _completion;

        private LoopbackServer(
            X509Certificate2? serverCertificate,
            X509Certificate2? intermediate,
            X509Certificate2? trustedRoot,
            bool authenticate)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(1);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _completion = RunAsync(serverCertificate, intermediate, trustedRoot, authenticate);
        }

        public int Port { get; }
        public TaskCompletionSource Accepted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => _completion;

        public static LoopbackServer StartTls(
            X509Certificate2 serverCertificate,
            X509Certificate2 intermediate,
            X509Certificate2 trustedRoot) =>
            new(serverCertificate, intermediate, trustedRoot, authenticate: true);

        public static LoopbackServer StartWithoutHandshake() =>
            new(serverCertificate: null, intermediate: null, trustedRoot: null, authenticate: false);

        private async Task RunAsync(
            X509Certificate2? serverCertificate,
            X509Certificate2? intermediate,
            X509Certificate2? trustedRoot,
            bool authenticate)
        {
            X509Certificate2? sslServerCertificate = null;
            try
            {
                if (authenticate)
                {
                    sslServerCertificate = ReloadServerCertificateForSsl(
                        serverCertificate ?? throw new InvalidOperationException("Server certificate required."));
                }
                var serverContext = authenticate
                    ? CreateServerContext(
                        sslServerCertificate ?? serverCertificate ??
                        throw new InvalidOperationException("Server certificate required."),
                        intermediate ?? throw new InvalidOperationException("Intermediate certificate required."),
                        trustedRoot ?? throw new InvalidOperationException("Trusted root required."))
                    : null;
                using var client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
                Accepted.TrySetResult();
                if (!authenticate)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, _shutdown.Token);
                    return;
                }

                using var tls = new SslStream(
                    client.GetStream(),
                    leaveInnerStreamOpen: false,
                    (_, certificate, _, _) => certificate is not null);
                await tls.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = serverContext,
                        ClientCertificateRequired = true,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        AllowRenegotiation = false
                    },
                    _shutdown.Token);
            }
            catch (Exception exception) when (
                exception is AuthenticationException or IOException or OperationCanceledException or
                ObjectDisposedException or SocketException)
            {
            }
            finally
            {
                sslServerCertificate?.Dispose();
                Accepted.TrySetCanceled();
            }
        }

        private static X509Certificate2? ReloadServerCertificateForSsl(X509Certificate2 certificate)
        {
            if (!OperatingSystem.IsWindows())
                return null;

            var pkcs12 = certificate.Export(X509ContentType.Pkcs12);
            try
            {
                return X509CertificateLoader.LoadPkcs12(
                    pkcs12,
                    string.Empty,
                    X509KeyStorageFlags.DefaultKeySet,
                    loaderLimits: null);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs12);
            }
        }

        private static SslStreamCertificateContext CreateServerContext(
            X509Certificate2 serverCertificate,
            X509Certificate2 intermediate,
            X509Certificate2 trustedRoot)
        {
            var serverTrust = SslCertificateTrust.CreateForX509Collection(
                new X509Certificate2Collection(trustedRoot),
                sendTrustInHandshake: false);
            return SslStreamCertificateContext.Create(
                serverCertificate,
                new X509Certificate2Collection(intermediate),
                offline: true,
                serverTrust);
        }

        public async ValueTask DisposeAsync()
        {
            _shutdown.Cancel();
            _listener.Stop();
            try
            {
                await _completion.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception exception) when (
                exception is OperationCanceledException or TimeoutException or ObjectDisposedException or SocketException)
            {
            }
            _shutdown.Dispose();
        }
    }
}
