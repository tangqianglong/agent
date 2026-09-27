using System.Net;
using System.Net.Security;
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

public sealed class OtlpClientChainPolicyTests
{
    public static IEnumerable<object[]> InvalidCases()
    {
        foreach (var boundary in new[] { "startup", "inspection", "factory" })
            foreach (var defect in new[] { "unrelated", "same-subject-wrong-key", "bad-signature", "wrong-ca-eku", "path-length", "missing-middle", "extra-unrelated" })
                foreach (var includeRoot in new[] { false, true })
                    yield return [boundary, defect, includeRoot];
    }

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public void RejectsDisconnectedOrConstraintInvalidSuppliedClientPath(string boundary, string defect, bool includeRoot)
    {
        using var fixture = new ClientChainFixture(defect, includeRoot);
        if (boundary == "startup")
        {
            var failures = new List<string>();
            AgentOtlpTlsMaterial.Validate(fixture.Options, failures);
            Assert.NotEmpty(failures);
            Assert.All(failures, failure => Assert.DoesNotContain(fixture.DirectoryPath, failure));
        }
        else if (boundary == "inspection")
        {
            Assert.Throws<InvalidOperationException>(() => fixture.Inspect(fixture.Now));
        }
        else
        {
            var exception = Assert.Throws<InvalidOperationException>(() => { using var client = fixture.Factory()(); });
            Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", exception.Message);
            Assert.Null(exception.InnerException);
        }
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 1)]
    [InlineData(false, false, 2)]
    [InlineData(true, false, 2)]
    [InlineData(false, true, 2)]
    [InlineData(true, true, 2)]
    public void AcceptsLinkedClientPathWithIndependentCollectorTrust(bool includeRoot, bool ecdsa, int depth)
    {
        using var fixture = new ClientChainFixture(includeRoot: includeRoot, ecdsa: ecdsa, depth: depth);
        Assert.NotEqual(fixture.Root.Thumbprint, fixture.CollectorRoot.Thumbprint);
        AssertAccepted(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreservesLeafOnlyAndOptionalLeafEku(bool omitEku)
    {
        using var fixture = new ClientChainFixture(omitLeafEku: omitEku);
        fixture.Publish([]);
        AssertAccepted(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreservesUnorderedCaInputAndAbsentLeafEku(bool includeRoot)
    {
        using var fixture = new ClientChainFixture(includeRoot: includeRoot, depth: 2, omitLeafEku: true);
        fixture.Publish(fixture.ValidBundle.AsEnumerable().Reverse());
        AssertAccepted(fixture);
    }

    [Theory]
    [InlineData(-45)]
    [InlineData(45)]
    public void InspectionAndFactoryUseCallerTimeForEntireClientPath(int dayOffset)
    {
        using var fixture = new ClientChainFixture(referenceNow: DateTimeOffset.UtcNow.AddDays(dayOffset));
        _ = fixture.Inspect(fixture.Now);
        using var client = fixture.Factory(new FixedClock(fixture.Now))();
        Assert.Throws<InvalidOperationException>(() => fixture.Inspect(DateTimeOffset.UtcNow));
        Assert.Throws<InvalidOperationException>(() => { using var rejected = fixture.Factory()(); });
    }

    [Fact]
    public void CachedRootMayExtendTailButCachedIssuerCannotBridgeAnInternalHole()
    {
        using var fixture = new ClientChainFixture(includeRoot: false, depth: 3);
        using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        using var root = X509CertificateLoader.LoadCertificate(fixture.Root.RawData);
        using var middle = X509CertificateLoader.LoadCertificate(fixture.Intermediates[1].RawData);
        store.Add(root);
        store.Add(middle);
        try
        {
            AssertAccepted(fixture);
            fixture.Publish(fixture.ValidBundle.Where(certificate => certificate != fixture.Intermediates[1]));
            Assert.Throws<InvalidOperationException>(() => fixture.Inspect(fixture.Now));
            Assert.Throws<InvalidOperationException>(() => { using var rejected = fixture.Factory()(); });
        }
        finally
        {
            store.Remove(middle);
            store.Remove(root);
        }
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("bad-signature")]
    [InlineData("missing-middle")]
    public void InvalidFirstInitializationDoesNotRegisterBaselineAndCorrectedFilesCanRecover(string defect)
    {
        using var fixture = new ClientChainFixture(defect);
        using var corrected = new ClientChainFixture();
        var state = new AgentOtlpTlsMaterialRuntimeState(true, fixture.Options);
        var factory = AgentOtlpSecureHttpClientFactory.CreateFactory(fixture.Options, state, TimeProvider.System);
        Assert.False(state.TryGetBaseline(out _));
        Assert.Throws<InvalidOperationException>(() => { using var rejected = factory(); });
        Assert.False(state.TryGetBaseline(out _));
        File.WriteAllBytes(fixture.Options.TlsClientCertificatePath, File.ReadAllBytes(corrected.Options.TlsClientCertificatePath));
        var key = File.ReadAllBytes(corrected.Options.TlsClientKeyPath);
        try { File.WriteAllBytes(fixture.Options.TlsClientKeyPath, key); }
        finally { CryptographicOperations.ZeroMemory(key); }
        using var recovered = factory();
        Assert.True(state.TryGetBaseline(out var baseline));
        Assert.True(baseline!.HasSameIdentity(fixture.Inspect(DateTimeOffset.UtcNow)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualMtlsFactorySendsUsableClientPathWithIndependentTrust(bool http2)
    {
        using var fixture = new ClientChainFixture(depth: 2);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var authenticated = 0;
        var requests = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
        {
            listen.Protocols = http2 ? HttpProtocols.Http2 : HttpProtocols.Http1;
            listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = fixture.Server,
                ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                ClientCertificateValidation = (certificate, peerChain, errors) =>
                {
                    if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None ||
                        !certificate.RawData.AsSpan().SequenceEqual(fixture.Leaf.RawData)) return false;
                    using var chain = new X509Chain();
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(fixture.Root);
                    chain.ChainPolicy.DisableCertificateDownloads = true;
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2"));
                    // Only callback hints, not the local fixture issuer inventory, feed the test peer.
                    if (peerChain is not null)
                        foreach (var element in peerChain.ChainElements.Cast<X509ChainElement>().Skip(1))
                            chain.ChainPolicy.ExtraStore.Add(element.Certificate);
                    if (!chain.Build(certificate) || chain.ChainElements.Count != 4 ||
                        !chain.ChainElements[^1].Certificate.RawData.AsSpan().SequenceEqual(fixture.Root.RawData)) return false;
                    Interlocked.Increment(ref authenticated);
                    return true;
                }
            });
        }));
        await using var app = builder.Build();
        app.Run(context =>
        {
            Interlocked.Increment(ref requests);
            return context.Response.WriteAsync("accepted", context.RequestAborted);
        });
        await app.StartAsync(deadline.Token);
        var endpoint = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        using var client = fixture.Factory()();
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint)
        {
            Version = http2 ? HttpVersion.Version20 : HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        using var response = await client.SendAsync(request, deadline.Token);
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(request.Version, response.Version);
        Assert.Equal(1, Volatile.Read(ref requests));
        Assert.True(Volatile.Read(ref authenticated) > 0);
        await app.StopAsync(deadline.Token);
    }

    private static void AssertAccepted(ClientChainFixture fixture)
    {
        var failures = new List<string>();
        AgentOtlpTlsMaterial.Validate(fixture.Options, failures);
        Assert.Empty(failures);
        _ = fixture.Inspect(fixture.Now);
        using var client = fixture.Factory()();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ClientChainFixture : IDisposable
    {
        private readonly List<AsymmetricAlgorithm> _keys = [];
        private readonly List<X509Certificate2> _certificates = [];
        private readonly bool _ecdsa;

        public ClientChainFixture(string defect = "", bool includeRoot = false, bool ecdsa = false,
            int depth = 1, bool omitLeafEku = false, DateTimeOffset? referenceNow = null)
        {
            Now = referenceNow ?? DateTimeOffset.UtcNow;
            _ecdsa = ecdsa;
            DirectoryPath = Path.Combine(Path.GetTempPath(), "otlp-client-chain-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DirectoryPath);
            Options = new AgentOtlpExporterOptions
            {
                Enabled = true,
                TlsCaCertificatePath = Path.Combine(DirectoryPath, "collector-ca.pem"),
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
            try
            {
                Root = Create("client-root", true);
                CollectorRoot = Create("collector-root", true);
                var server = Create("server", false, CollectorRoot, server: true);
                var pfx = server.Export(X509ContentType.Pkcs12);
                try
                {
                    Server = X509CertificateLoader.LoadPkcs12(pfx, null, OperatingSystem.IsWindows()
                        ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet);
                    _certificates.Add(Server);
                }
                finally { CryptographicOperations.ZeroMemory(pfx); }
                if (defect is "path-length" or "bad-signature") depth = 2;
                if (defect == "missing-middle") depth = 3;
                var issuer = Root;
                for (var index = 0; index < depth; index++)
                {
                    var intermediate = Create("intermediate-" + index, true, issuer,
                        pathLength: defect == "path-length" && index == 0 ? 0 : null,
                        server: defect == "wrong-ca-eku");
                    Intermediates.Add(intermediate);
                    issuer = intermediate;
                }
                Leaf = Create("leaf", false, issuer, omitEku: omitLeafEku);
                ValidBundle = Intermediates.AsEnumerable().Reverse().ToList();
                if (includeRoot) ValidBundle.Add(Root);
                var bundle = ValidBundle.ToList();
                switch (defect)
                {
                    case "unrelated": bundle = [Create("foreign", true)]; break;
                    case "same-subject-wrong-key":
                        bundle[0] = Create("impostor", true, Root, subject: issuer.SubjectName);
                        break;
                    case "bad-signature":
                        var damaged = issuer.RawData.ToArray();
                        damaged[^1] ^= 0x01;
                        var damagedIssuer = X509CertificateLoader.LoadCertificate(damaged);
                        _certificates.Add(damagedIssuer);
                        bundle[0] = damagedIssuer;
                        break;
                    case "missing-middle": bundle.Remove(Intermediates[1]); break;
                    case "extra-unrelated": bundle.Add(Create("foreign", true)); break;
                }
                File.WriteAllText(Options.TlsCaCertificatePath, CollectorRoot.ExportCertificatePem() + "\n", new UTF8Encoding(false));
                using var rsa = Leaf.GetRSAPrivateKey();
                using var ec = Leaf.GetECDsaPrivateKey();
                var privateKey = (rsa is not null ? rsa.ExportPkcs8PrivateKeyPem() : ec!.ExportPkcs8PrivateKeyPem()).ToCharArray();
                try { File.WriteAllText(Options.TlsClientKeyPath, privateKey, new UTF8Encoding(false)); }
                finally { Array.Clear(privateKey); }
                Publish(bundle);
            }
            catch { Dispose(); throw; }
        }

        public string DirectoryPath { get; }
        public DateTimeOffset Now { get; }
        public X509Certificate2 Root { get; } = null!;
        public X509Certificate2 CollectorRoot { get; } = null!;
        public X509Certificate2 Server { get; } = null!;
        public X509Certificate2 Leaf { get; } = null!;
        public List<X509Certificate2> Intermediates { get; } = [];
        public List<X509Certificate2> ValidBundle { get; } = [];
        public AgentOtlpExporterOptions Options { get; }
        public AgentOtlpTlsMaterialSnapshot Inspect(DateTimeOffset now) => AgentOtlpSecureHttpClientFactory.InspectMaterial(
            new AgentOtlpTlsMaterialPaths(Options.TlsCaCertificatePath, Options.TlsClientCertificatePath, Options.TlsClientKeyPath), now);
        public Func<HttpClient> Factory(TimeProvider? clock = null) => AgentOtlpSecureHttpClientFactory.CreateFactory(
            Options, new AgentOtlpTlsMaterialRuntimeState(true, Options), clock ?? TimeProvider.System);
        public void Publish(IEnumerable<X509Certificate2> bundle) => File.WriteAllText(Options.TlsClientCertificatePath,
            string.Join("\n", new[] { Leaf }.Concat(bundle).Select(certificate => certificate.ExportCertificatePem())), new UTF8Encoding(false));

        private X509Certificate2 Create(string label, bool ca, X509Certificate2? issuer = null,
            int? pathLength = null, bool server = false, bool omitEku = false, X500DistinguishedName? subject = null)
        {
            AsymmetricAlgorithm key = _ecdsa ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : RSA.Create(2048);
            _keys.Add(key);
            var name = subject ?? new X500DistinguishedName($"CN=otlp-client-chain-{label}-{Guid.NewGuid():N}");
            var request = key is RSA rsa
                ? new CertificateRequest(name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                : new CertificateRequest(name, (ECDsa)key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, pathLength.HasValue, pathLength ?? 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(ca
                ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign : X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            if ((!ca && !omitEku) || server)
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
            if (!ca && server)
            {
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName("localhost");
                san.AddIpAddress(IPAddress.Loopback);
                request.CertificateExtensions.Add(san.Build());
            }
            X509Certificate2 certificate;
            if (issuer is null) certificate = request.CreateSelfSigned(Now.AddDays(-3), Now.AddDays(3));
            else
            {
                using var issued = request.Create(issuer, Now.AddDays(-2), Now.AddDays(2), RandomNumberGenerator.GetBytes(16));
                certificate = key is RSA signingRsa ? issued.CopyWithPrivateKey(signingRsa) : issued.CopyWithPrivateKey((ECDsa)key);
            }
            _certificates.Add(certificate);
            return certificate;
        }

        public void Dispose()
        {
            // Only random fixture identities are removed; never unrelated certificates.
            if (OperatingSystem.IsWindows())
            {
                using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                foreach (var generated in _certificates)
                    foreach (var certificate in store.Certificates.Find(X509FindType.FindByThumbprint, generated.Thumbprint, false))
                    {
                        store.Remove(certificate);
                        certificate.Dispose();
                    }
            }
            foreach (var certificate in _certificates) certificate.Dispose();
            foreach (var key in _keys) key.Dispose();
            var directory = new DirectoryInfo(Path.GetFullPath(DirectoryPath));
            if (!string.Equals(directory.Parent!.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
                !directory.Name.StartsWith("otlp-client-chain-", StringComparison.Ordinal) ||
                (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                directory.EnumerateFileSystemInfos().Any(entry => (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0))
                throw new InvalidOperationException("Unsafe fixture cleanup path.");
            Directory.Delete(directory.FullName, recursive: true);
        }
    }
}
