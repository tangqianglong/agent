using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CodingAgent.Api.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed class OtlpCertificateStrengthTests
{
    private static readonly Func<X509Certificate?, X509Chain?, SslPolicyErrors, X509Certificate2Collection, bool>
        ValidatePeer = typeof(AgentOtlpSecureHttpClientFactory)
            .GetMethod("ValidateServerCertificate", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<X509Certificate?, X509Chain?, SslPolicyErrors, X509Certificate2Collection, bool>>();

    [Theory]
    [InlineData("root", 1024)]
    [InlineData("root", 1536)]
    [InlineData("client", 1024)]
    [InlineData("client", 1536)]
    [InlineData("client-issuer", 1024)]
    [InlineData("client-issuer", 1536)]
    public void RejectsWeakConfiguredMaterialAtStartup(string role, int keySize)
    {
        using var fixture = new TlsFixture(role, keySize);
        var failures = new List<string>();
        AgentOtlpTlsMaterial.Validate(fixture.Options, failures);
        Assert.Contains(failures, failure => failure.Contains("public key", StringComparison.Ordinal));
        Assert.All(failures, failure => Assert.DoesNotContain(fixture.DirectoryPath, failure));
    }

    [Theory]
    [InlineData("root", 1024)]
    [InlineData("root", 1536)]
    [InlineData("client", 1024)]
    [InlineData("client", 1536)]
    [InlineData("client-issuer", 1024)]
    [InlineData("client-issuer", 1536)]
    public void RejectsWeakConfiguredMaterialInActualFactory(string role, int keySize)
    {
        using var fixture = new TlsFixture(role, keySize);
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(fixture.Options)();
        });
        Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", exception.Message);
        Assert.Null(exception.InnerException);
    }

    [Theory]
    [InlineData("root", 1024)]
    [InlineData("root", 1536)]
    [InlineData("server", 1024)]
    [InlineData("server", 1536)]
    [InlineData("server-issuer", 1024)]
    [InlineData("server-issuer", 1536)]
    public void RejectsWeakSelectedCollectorPath(string role, int keySize)
    {
        using var fixture = new TlsFixture(role, keySize);
        using var peerChain = fixture.CreatePeerChain();
        // Native providers may reject weak chains themselves. On this Windows baseline they build;
        // either way, our actual callback must reject rather than rely on platform strength defaults.
        _ = peerChain.Build(fixture.Server);
        Assert.False(ValidatePeer(fixture.Server, peerChain,
            SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection(fixture.Root)));
    }

    [Theory]
    [InlineData("rsa", 2048)]
    [InlineData("rsa", 3072)]
    [InlineData("ecdsa", 256)]
    [InlineData("ecdsa", 384)]
    [InlineData("ecdsa", 521)]
    public void AcceptsStrongMaterialAndSelectedCollectorPath(string algorithm, int keySize)
    {
        using var fixture = new TlsFixture(algorithm: algorithm, strongKeySize: keySize);
        var failures = new List<string>();
        AgentOtlpTlsMaterial.Validate(fixture.Options, failures);
        Assert.Empty(failures);
        using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(fixture.Options)();
        using var peerChain = fixture.CreatePeerChain();
        Assert.True(peerChain.Build(fixture.Server));
        Assert.True(ValidatePeer(fixture.Server, peerChain,
            SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection(fixture.Root)));
    }

    [Fact]
    public void RejectsWeakAdditionalConfiguredTrustAnchor()
    {
        using var strong = new TlsFixture();
        using var weak = new TlsFixture("root", 1024);
        File.AppendAllText(strong.Options.TlsCaCertificatePath, weak.Root.ExportCertificatePem(), new UTF8Encoding(false));
        var failures = new List<string>();
        AgentOtlpTlsMaterial.Validate(strong.Options, failures);
        Assert.Contains(failures, failure => failure.Contains("public key", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(strong.Options)();
        });
    }

    [Fact]
    public void PreservesClientWithoutExtendedKeyUsageCompatibility()
    {
        using var fixture = new TlsFixture(omitClientEku: true);
        var failures = new List<string>();
        AgentOtlpTlsMaterial.Validate(fixture.Options, failures);
        Assert.Empty(failures);
        using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(fixture.Options)();
    }

    [Theory]
    [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch)]
    [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch)]
    public void PreservesNonChainErrorRejection(SslPolicyErrors errors)
    {
        using var fixture = new TlsFixture();
        using var chain = fixture.CreatePeerChain();
        Assert.True(chain.Build(fixture.Server));
        Assert.False(ValidatePeer(fixture.Server, chain, errors, new X509Certificate2Collection(fixture.Root)));
    }

    [Fact]
    public void PreservesForeignTrustAndMissingPeerRejection()
    {
        using var trusted = new TlsFixture();
        using var foreign = new TlsFixture();
        using var chain = foreign.CreatePeerChain();
        Assert.True(chain.Build(foreign.Server));
        var roots = new X509Certificate2Collection(trusted.Root);
        Assert.False(ValidatePeer(foreign.Server, chain, SslPolicyErrors.None, roots));
        Assert.False(ValidatePeer(null, null, SslPolicyErrors.None, roots));
    }

    [Fact]
    public void MaterialDowngradeFailsClosedAndRestoredMaterialCanCreateANewClient()
    {
        using var strong = new TlsFixture();
        using var weak = new TlsFixture("client-issuer", 1024);
        var factory = AgentOtlpSecureHttpClientFactory.CreateFactory(strong.Options);
        using (var initialClient = factory()) { }
        var certificate = File.ReadAllBytes(strong.Options.TlsClientCertificatePath);
        var key = File.ReadAllBytes(strong.Options.TlsClientKeyPath);
        try
        {
            File.WriteAllBytes(strong.Options.TlsClientCertificatePath, File.ReadAllBytes(weak.Options.TlsClientCertificatePath));
            File.WriteAllBytes(strong.Options.TlsClientKeyPath, File.ReadAllBytes(weak.Options.TlsClientKeyPath));
            Assert.Throws<InvalidOperationException>(() => { using var rejected = factory(); });
            File.WriteAllBytes(strong.Options.TlsClientCertificatePath, certificate);
            File.WriteAllBytes(strong.Options.TlsClientKeyPath, key);
            using var restored = factory();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    [Theory]
    [InlineData(2048, true)]
    [InlineData(1024, false)]
    [InlineData(1536, false)]
    public async Task ActualFactoryEnforcesCollectorIntermediateStrengthOnTlsWire(int issuerKeySize, bool accepted)
    {
        using var fixture = new TlsFixture("server-issuer", issuerKeySize);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var requestCount = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
        {
            listen.Protocols = HttpProtocols.Http1;
            listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = fixture.Server,
                ServerCertificateChain = new X509Certificate2Collection(fixture.ServerIssuer),
                ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                // Test server authentication only: exact fixture identity, never a production validator.
                ClientCertificateValidation = (certificate, _, _) =>
                    certificate.Thumbprint == fixture.Client.Thumbprint
            });
        }));
        await using var app = builder.Build();
        app.Run(context =>
        {
            Interlocked.Increment(ref requestCount);
            return context.Response.WriteAsync("accepted", context.RequestAborted);
        });
        await app.StartAsync(deadline.Token);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(fixture.Options)();
        var endpoint = Assert.Single(addresses.Addresses);
        if (accepted)
        {
            using var response = await client.GetAsync(endpoint, deadline.Token);
            Assert.True(response.IsSuccessStatusCode);
            Assert.Equal(1, Volatile.Read(ref requestCount));
        }
        else
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(endpoint, deadline.Token));
            Assert.Equal(0, Volatile.Read(ref requestCount));
        }
        await app.StopAsync(deadline.Token);
    }

    private sealed class TlsFixture : IDisposable
    {
        private readonly List<AsymmetricAlgorithm> _keys = [];
        private readonly List<X509Certificate2> _certificates = [];
        private readonly string _weakRole;
        private readonly int _weakKeySize;
        private readonly string _algorithm;
        private readonly int _strongKeySize;
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

        public TlsFixture(string weakRole = "", int weakKeySize = 2048, string algorithm = "rsa",
            int strongKeySize = 2048, bool omitClientEku = false)
        {
            _weakRole = weakRole;
            _weakKeySize = weakKeySize;
            _algorithm = algorithm;
            _strongKeySize = strongKeySize;
            DirectoryPath = Path.Combine(Path.GetTempPath(), "otlp-strength-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DirectoryPath);
            Options = new AgentOtlpExporterOptions
            {
                TlsCaCertificatePath = Path.Combine(DirectoryPath, "ca.pem"),
                TlsClientCertificatePath = Path.Combine(DirectoryPath, "client.pem"),
                TlsClientKeyPath = Path.Combine(DirectoryPath, "client.key"),
                ExportTimeoutMilliseconds = 5000
            };
            try
            {
                WindowsOtlpTestTransport.Configure(Options, DirectoryPath);
            }
            catch
            {
                // No certificate material exists yet. Do not enter store-aware Dispose.
                Directory.Delete(DirectoryPath); // Non-recursive: only the newly created empty scratch.
                throw;
            }
            Root = CreateCertificate("root", true);
            ClientIssuer = CreateCertificate("client-issuer", true, Root);
            Client = CreateCertificate("client", false, ClientIssuer, omitClientEku);
            ServerIssuer = CreateCertificate("server-issuer", true, Root);
            var ephemeralServer = CreateCertificate("server", false, ServerIssuer);
            var pfx = ephemeralServer.Export(X509ContentType.Pkcs12);
            try
            {
                Server = X509CertificateLoader.LoadPkcs12(pfx, null, OperatingSystem.IsWindows()
                    ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet);
                _certificates.Add(Server);
            }
            finally { CryptographicOperations.ZeroMemory(pfx); }
            File.WriteAllText(Options.TlsCaCertificatePath, Root.ExportCertificatePem() + "\n", new UTF8Encoding(false));
            File.WriteAllText(Options.TlsClientCertificatePath,
                Client.ExportCertificatePem() + "\n" + ClientIssuer.ExportCertificatePem() + "\n", new UTF8Encoding(false));
            using var rsa = Client.GetRSAPrivateKey();
            using var ec = Client.GetECDsaPrivateKey();
            var key = (rsa is not null ? rsa.ExportPkcs8PrivateKeyPem() : ec!.ExportPkcs8PrivateKeyPem()).ToCharArray();
            try { File.WriteAllText(Options.TlsClientKeyPath, key, new UTF8Encoding(false)); }
            finally { Array.Clear(key); }
        }

        public string DirectoryPath { get; }
        public X509Certificate2 Root { get; }
        public X509Certificate2 ClientIssuer { get; }
        public X509Certificate2 Client { get; }
        public X509Certificate2 ServerIssuer { get; }
        public X509Certificate2 Server { get; }
        public AgentOtlpExporterOptions Options { get; }

        public X509Chain CreatePeerChain()
        {
            var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(Root);
            chain.ChainPolicy.ExtraStore.Add(ServerIssuer);
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            return chain;
        }

        private X509Certificate2 CreateCertificate(string role, bool ca, X509Certificate2? issuer = null,
            bool omitEku = false)
        {
            var size = role == _weakRole ? _weakKeySize : _strongKeySize;
            AsymmetricAlgorithm key = _algorithm == "rsa" ? RSA.Create(size) : ECDsa.Create(size switch
            {
                256 => ECCurve.NamedCurves.nistP256,
                384 => ECCurve.NamedCurves.nistP384,
                521 => ECCurve.NamedCurves.nistP521,
                _ => throw new ArgumentOutOfRangeException(nameof(size))
            });
            _keys.Add(key);
            var name = new X500DistinguishedName("CN=otlp-strength-" + role + "-" + Guid.NewGuid().ToString("N"));
            var request = key is RSA rsa
                ? new CertificateRequest(name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                : new CertificateRequest(name, (ECDsa)key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(ca
                ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign
                : X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            if (!ca && !omitEku)
            {
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new(role == "server" ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
            }
            if (role == "server")
            {
                var san = new SubjectAlternativeNameBuilder();
                san.AddIpAddress(IPAddress.Loopback);
                san.AddDnsName("localhost");
                request.CertificateExtensions.Add(san.Build());
            }
            X509Certificate2 certificate;
            if (issuer is null)
            {
                certificate = request.CreateSelfSigned(_now.AddDays(-2), _now.AddDays(2));
            }
            else
            {
                using var issued = request.Create(issuer, _now.AddDays(-1), _now.AddDays(1), RandomNumberGenerator.GetBytes(16));
                certificate = key is RSA signingRsa ? issued.CopyWithPrivateKey(signingRsa) : issued.CopyWithPrivateKey((ECDsa)key);
            }
            _certificates.Add(certificate);
            return certificate;
        }

        public void Dispose()
        {
            // Windows certificate contexts may cache test intermediates. Remove only our unique test identities.
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    foreach (var generated in _certificates)
                    {
                        foreach (var certificate in store.Certificates.Find(X509FindType.FindByThumbprint, generated.Thumbprint, false))
                        {
                            store.Remove(certificate);
                            certificate.Dispose();
                        }
                    }
                }
                catch (Exception exception) when (exception is CryptographicException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    // Best-effort test-only cleanup must not mask assertions.
                }
            }
            foreach (var certificate in _certificates) certificate.Dispose();
            foreach (var key in _keys) key.Dispose();
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}
