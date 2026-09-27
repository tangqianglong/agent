using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

// Test-only fresh-process probe. No runtime patch, certificate-store installation or trust relaxation.
internal static class OtlpClientIdentityProbe
{
    private static readonly string[] Modes = ["factory-default", "factory-null-selection", "factory-live-default", "factory-live-null-selection", "collection-control", "anonymous-control"];

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 4 || !Modes.Contains(args[1], StringComparer.Ordinal) ||
            args[2] is not ("TLSv1.2" or "TLSv1.3") || args[3] is not ("RSA" or "ECDSA"))
        {
            Console.Error.WriteLine("unsupported OTLP client identity probe invocation");
            return 64;
        }
        try
        {
            Write(new { phase = "cold", pid = Environment.ProcessId, runtime = Environment.Version.ToString(), tlsConnections = 0 });
            using var fixture = new Fixture(args[3] == "ECDSA");
            var protocol = args[2] == "TLSv1.2" ? SslProtocols.Tls12 : SslProtocols.Tls13;
            var keepDonorAlive = args[1] is "factory-live-default" or "factory-live-null-selection";
            using var retainedDonor = keepDonorAlive
                ? AgentOtlpSecureHttpClientFactory.CreateFactory(fixture.Options)() : null;
            Exchange? donor = null;
            if (args[1] != "anonymous-control")
            {
                using var client = args[1] == "collection-control"
                    ? fixture.PlainClient(withCertificate: true, nullSelection: false)
                    : retainedDonor is null ? AgentOtlpSecureHttpClientFactory.CreateFactory(fixture.Options)() : null;
                donor = await ExchangeAsync(fixture, protocol, retainedDonor ?? client!, "localhost");
                Require(donor.RequestReceived && donor.CallbackCalls == 1 &&
                    donor.CallbackIdentity == fixture.ClientIdentity && donor.RemoteIdentity == fixture.ClientIdentity,
                    "donor-did-not-authenticate-as-configured");
            }
            using var anonymous = fixture.PlainClient(withCertificate: false, nullSelection: args[1] is "factory-null-selection" or "factory-live-null-selection");
            // Different authority/SNI and socket; identical credential-cache options. Do not evade the
            // defect by changing the protocol mask, revocation mode or resumption setting of the probe.
            var probe = await ExchangeAsync(fixture, protocol, anonymous, "127.0.0.1");
            Require(probe.RequestReceived && probe.CallbackCalls == 1, "anonymous-exchange-incomplete");
            var identityAbsent = probe.CallbackIdentity is null && probe.RemoteIdentity is null;
            Exchange? donorAfterProbe = retainedDonor is null ? null
                : await ExchangeAsync(fixture, protocol, retainedDonor, "localhost");
            if (donorAfterProbe is not null)
                Require(donorAfterProbe.RequestReceived && donorAfterProbe.CallbackCalls == 1 &&
                    donorAfterProbe.CallbackIdentity == fixture.ClientIdentity && donorAfterProbe.RemoteIdentity == fixture.ClientIdentity,
                    "retained-donor-lost-configured-identity");
            Write(new
            {
                phase = "exchange",
                pid = Environment.ProcessId,
                mode = args[1],
                requestedProtocol = args[2],
                key = args[3],
                configuredClientIdentity = fixture.ClientIdentity,
                donor,
                donorAfterProbe,
                keepDonorAlive,
                probe,
                identityAbsent,
                inheritedDonorIdentity = probe.CallbackIdentity == fixture.ClientIdentity || probe.RemoteIdentity == fixture.ClientIdentity
            });
            Require(identityAbsent, "unconfigured-client-presented-certificate");
            Write(new { phase = "passed", pid = Environment.ProcessId });
            return 0;
        }
        catch (ProbeFailure error)
        {
            Write(new { phase = "failure", pid = Environment.ProcessId, code = error.Code });
            return 65;
        }
        catch (Exception error)
        {
            // Fixture secrets, exception messages, inherited environment and private keys are not evidence.
            Write(new { phase = "failure", pid = Environment.ProcessId, code = "unexpected", type = error.GetType().Name });
            return 66;
        }
    }

    private static async Task<Exchange> ExchangeAsync(Fixture fixture, SslProtocols protocol, HttpClient client, string host)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = ServeAsync();
        try
        {
            using var response = await client.GetAsync($"https://{host}:{((IPEndPoint)listener.LocalEndpoint).Port}/probe", deadline.Token);
            Require(response.StatusCode == HttpStatusCode.NoContent, "unexpected-http-response");
            return await server;
        }
        finally
        {
            await deadline.CancelAsync();
            listener.Stop();
            try { await server; }
            catch (Exception error) when (error is OperationCanceledException or SocketException or IOException or AuthenticationException) { }
        }

        async Task<Exchange> ServeAsync()
        {
            using var tcp = await listener.AcceptTcpClientAsync(deadline.Token);
            await using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            var callbackCalls = 0;
            string? callbackIdentity = null;
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = fixture.Server,
                ClientCertificateRequired = true,
                EnabledSslProtocols = protocol,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                AllowRenegotiation = false,
                // An isolated identity observer, not an issuer-delivery or roots-only trust test.
                // Accept only the exact random fixture leaf or absence, then complete TLS and HTTP.
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    callbackCalls++;
                    callbackIdentity = Identity(certificate);
                    return certificate is null || callbackIdentity == fixture.ClientIdentity;
                }
            }, deadline.Token);
            Require(tls.IsAuthenticated && tls.IsEncrypted && tls.SslProtocol == protocol, "unexpected-negotiated-transport");
            var buffer = new byte[4096];
            var count = 0;
            while (buffer.AsSpan(0, count).IndexOf("\r\n\r\n"u8) < 0)
            {
                if (count == buffer.Length) throw new ProbeFailure("http-header-overflow");
                var read = await tls.ReadAsync(buffer.AsMemory(count), deadline.Token);
                if (read == 0) throw new ProbeFailure("http-header-truncated");
                count += read;
            }
            Require(buffer.AsSpan(0, count).StartsWith("GET /probe HTTP/1.1\r\n"u8), "unexpected-test-request");
            await tls.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), deadline.Token);
            return new Exchange(true, callbackCalls, callbackIdentity, Identity(tls.RemoteCertificate), tls.SslProtocol.ToString());
        }
    }

    private static string? Identity(X509Certificate? certificate) => certificate is null
        ? null : Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
    private static void Write(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
    private static void Require(bool condition, string code) { if (!condition) throw new ProbeFailure(code); }
    private sealed class ProbeFailure(string code) : Exception { internal string Code { get; } = code; }
    private sealed record Exchange(bool RequestReceived, int CallbackCalls, string? CallbackIdentity, string? RemoteIdentity, string Protocol);

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "otlp-identity-" + Guid.NewGuid().ToString("N"));
        private readonly List<X509Certificate2> _certificates = [];
        private readonly List<AsymmetricAlgorithm> _keys = [];
        private readonly bool _ecdsa;
        internal X509Certificate2 Server { get; } = null!;
        internal X509Certificate2 Client { get; } = null!;
        internal string ClientIdentity => Identity(Client)!;
        internal AgentOtlpExporterOptions Options { get; }

        internal Fixture(bool ecdsa)
        {
            _ecdsa = ecdsa;
            Directory.CreateDirectory(_directory);
            Options = new AgentOtlpExporterOptions
            {
                ExportTimeoutMilliseconds = 10000,
                TlsCaCertificatePath = Path.Combine(_directory, "collector-root.pem"),
                TlsClientCertificatePath = Path.Combine(_directory, "client.pem"),
                TlsClientKeyPath = Path.Combine(_directory, "client-key.pem")
            };
            try
            {
                WindowsOtlpTestTransport.Configure(Options, _directory);
                var root = Create("collector-root", ca: true);
                Server = Create("server", ca: false, root, server: true);
                // Leaf-only is an existing supported material contract. No extra CA is given to
                // SslStreamCertificateContext, so this probe need not write any certificate store.
                Client = Create("client", ca: false);
                File.WriteAllText(Options.TlsCaCertificatePath, root.ExportCertificatePem(), new UTF8Encoding(false));
                File.WriteAllText(Options.TlsClientCertificatePath, Client.ExportCertificatePem(), new UTF8Encoding(false));
                using var key = Client.GetRSAPrivateKey() as AsymmetricAlgorithm ?? Client.GetECDsaPrivateKey()!;
                File.WriteAllText(Options.TlsClientKeyPath, key.ExportPkcs8PrivateKeyPem(), new UTF8Encoding(false));
            }
            catch { Dispose(); throw; }
        }

        internal HttpClient PlainClient(bool withCertificate, bool nullSelection)
        {
            var options = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                AllowRenegotiation = false,
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null &&
                    certificate.GetRawCertData().AsSpan().SequenceEqual(Server.RawData)
            };
            if (withCertificate) options.ClientCertificates = new X509CertificateCollection { Client };
            if (nullSelection) options.LocalCertificateSelectionCallback = (_, _, _, _, _) => null!;
            Require(options.ClientCertificateContext is null, "unexpected-probe-context");
            return new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                UseCookies = false,
                SslOptions = options,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            })
            { Timeout = TimeSpan.FromSeconds(10), DefaultRequestVersion = HttpVersion.Version11 };
        }

        private X509Certificate2 Create(string name, bool ca, X509Certificate2? issuer = null, bool server = false)
        {
            AsymmetricAlgorithm key = _ecdsa ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : RSA.Create(2048);
            _keys.Add(key);
            var subject = new X500DistinguishedName($"CN=otlp-identity-{name}-{Guid.NewGuid():N}");
            var request = key is RSA rsa ? new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                : new CertificateRequest(subject, (ECDsa)key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(ca ? X509KeyUsageFlags.KeyCertSign : X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            if (!ca) request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
            if (server)
            {
                var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); san.AddIpAddress(IPAddress.Loopback);
                request.CertificateExtensions.Add(san.Build());
            }
            var now = DateTimeOffset.UtcNow;
            X509Certificate2 original;
            if (issuer is null) original = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));
            else
            {
                using var issued = request.Create(issuer, now.AddDays(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
                original = key is RSA signingRsa ? issued.CopyWithPrivateKey(signingRsa) : issued.CopyWithPrivateKey((ECDsa)key);
            }
            using (original)
            {
                var pfx = original.Export(X509ContentType.Pkcs12);
                try
                {
                    var certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable |
                        (OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet));
                    _certificates.Add(certificate);
                    return certificate;
                }
                finally { CryptographicOperations.ZeroMemory(pfx); }
            }
        }

        public void Dispose()
        {
            foreach (var certificate in _certificates) certificate.Dispose();
            foreach (var key in _keys) key.Dispose();
            var directory = new DirectoryInfo(Path.GetFullPath(_directory));
            if (!string.Equals(directory.Parent!.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
                !directory.Name.StartsWith("otlp-identity-", StringComparison.Ordinal) ||
                (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                directory.EnumerateFileSystemInfos().Any(entry => (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0))
                throw new InvalidOperationException("Unsafe identity fixture cleanup path.");
            Directory.Delete(directory.FullName, recursive: true);
        }
    }
}
