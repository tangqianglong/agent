using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(OperatorTlsRotationCollection.Name)]
public sealed class OperatorServerChainPolicyTests
{
    [Theory]
    [InlineData("unrelated", false)]
    [InlineData("unrelated", true)]
    [InlineData("same-subject-wrong-key", false)]
    [InlineData("same-subject-wrong-key", true)]
    [InlineData("bad-signature", false)]
    [InlineData("bad-signature", true)]
    [InlineData("wrong-ca-eku", false)]
    [InlineData("wrong-ca-eku", true)]
    [InlineData("path-length", false)]
    [InlineData("path-length", true)]
    [InlineData("missing-middle", false)]
    [InlineData("missing-middle", true)]
    [InlineData("extra-unrelated", false)]
    [InlineData("extra-unrelated", true)]
    public void RejectsDisconnectedOrConstraintInvalidSuppliedChain(string defect, bool includeRoot)
    {
        using var fixture = new ServerChainFixture(defect, includeRoot: includeRoot);
        var error = Assert.Throws<InvalidOperationException>(() => fixture.Load());
        Assert.Equal("The operator listener TLS material did not satisfy the required stable-file and certificate policy.", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(fixture.Options.ServerCertificatePath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Leaf.Subject, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(false, false, 2)]
    [InlineData(false, true, 2)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 2)]
    [InlineData(true, true, 2)]
    public void AcceptsLinkedChainWithOptionalRoot(bool ecdsa, bool includeRoot, int depth)
    {
        using var fixture = new ServerChainFixture(ecdsa: ecdsa, includeRoot: includeRoot, depth: depth);
        using var material = fixture.Load();
        Assert.Equal(fixture.Leaf.RawData, material.ServerCertificate.RawData);
        Assert.NotEqual(fixture.Root.Thumbprint, material.ClientCertificateAuthorities[0].Thumbprint);
        foreach (var intermediate in fixture.Intermediates)
            Assert.Contains(material.ServerCertificateContext.IntermediateCertificates.Cast<X509Certificate2>(),
                supplied => supplied.RawData.AsSpan().SequenceEqual(intermediate.RawData));
        // Structural server validation must never promote its root into inbound client authentication trust.
        Assert.False(material.ValidateClientCertificate(fixture.Leaf, null, SslPolicyErrors.None, fixture.Now));
    }

    [Fact]
    public void PreservesLeafOnlyIndependentServerAndClientTrust()
    {
        using var pki = TemporaryOperatorPkiMaterial.Create();
        using var material = AgentOperatorTlsMaterial.Load(pki.CreateOptions(8080, 8443), DateTimeOffset.UtcNow);
        Assert.Equal(pki.ServerCertificate.RawData, material.ServerCertificate.RawData);
        Assert.NotEqual(pki.ServerRootCertificate.Thumbprint, material.ClientCertificateAuthorities[0].Thumbprint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreservesUnorderedCaBundleInputWhenNativeBuilderCanOrderIt(bool includeRoot)
    {
        using var fixture = new ServerChainFixture(includeRoot: includeRoot, depth: 2);
        fixture.Publish(fixture.ValidBundle.AsEnumerable().Reverse());
        using var material = fixture.Load();
        Assert.Equal(fixture.Leaf.RawData, material.ServerCertificate.RawData);
    }

    [Theory]
    [InlineData(-45)]
    [InlineData(45)]
    public void UsesCallerEvaluationTimeForEntireSuppliedPath(int dayOffset)
    {
        using var fixture = new ServerChainFixture(referenceNow: DateTimeOffset.UtcNow.AddDays(dayOffset));
        using var material = fixture.Load();
        Assert.Throws<InvalidOperationException>(() => AgentOperatorTlsMaterial.Load(fixture.Options, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void OmittedRootRemainsValidWhenItIsInAmbientIntermediateCache()
    {
        using var fixture = new ServerChainFixture(includeRoot: false);
        using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        using var publicRoot = X509CertificateLoader.LoadCertificate(fixture.Root.RawData);
        store.Add(publicRoot);
        try
        {
            using var material = fixture.Load();
            Assert.Equal(fixture.Leaf.RawData, material.ServerCertificate.RawData);
        }
        finally { store.Remove(publicRoot); }
    }

    [Fact]
    public void CachedIssuerCannotBridgeAHoleBetweenSuppliedCertificates()
    {
        using var fixture = new ServerChainFixture("missing-middle");
        using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        using var cachedIssuer = X509CertificateLoader.LoadCertificate(fixture.Intermediates[1].RawData);
        store.Add(cachedIssuer);
        try { Assert.Throws<InvalidOperationException>(() => fixture.Load()); }
        finally { store.Remove(cachedIssuer); }
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("bad-signature")]
    [InlineData("wrong-ca-eku")]
    [InlineData("path-length")]
    public void InvalidSuppliedChainCannotInitializeProvider(string defect)
    {
        using var fixture = new ServerChainFixture(defect);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = fixture.Provider(new MutableClock(fixture.Now), metrics);
        Assert.Throws<InvalidOperationException>(() => provider.InitializeRequired());
        Assert.False(provider.GetStatus().AcceptingNewConnections);
        Assert.False(provider.GetStatus().HasActiveMaterial);
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("bad-signature")]
    [InlineData("wrong-ca-eku")]
    [InlineData("path-length")]
    public async Task BadRotationRetainsLastKnownGoodWithoutExtendingStaleDeadline(string defect)
    {
        using var fixture = new ServerChainFixture();
        using var broken = new ServerChainFixture(defect);
        var clock = new MutableClock(fixture.Now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = fixture.Provider(clock, metrics);
        provider.InitializeRequired();
        await using var connection = new DefaultConnectionContext();
        using var lease = provider.AcquireRequiredMaterial(connection);
        var original = provider.GetStatus();
        fixture.PublishFrom(broken);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, provider.Reload());
        var failed = provider.GetStatus();
        Assert.Equal(original.MaterialGeneration, failed.MaterialGeneration);
        Assert.Equal(original.LastSuccessfulValidationUtc, failed.LastSuccessfulValidationUtc);
        Assert.False(failed.LastReloadSucceeded);
        Assert.Equal(1, failed.ConsecutiveReloadFailures);
        Assert.True(failed.AcceptingNewConnections);
        clock.Advance(TimeSpan.FromSeconds(fixture.Options.MaximumStaleDurationSeconds));
        Assert.Equal(AgentOperatorTlsReloadOutcome.FailedClosed, provider.Reload());
        Assert.False(provider.GetStatus().AcceptingNewConnections);
        await using var rejectedConnection = new DefaultConnectionContext();
        Assert.Throws<AuthenticationException>(() => provider.AcquireRequiredMaterial(rejectedConnection));
        fixture.RestoreOwnMaterial();
        Assert.Equal(AgentOperatorTlsReloadOutcome.Initialized, provider.Reload());
        Assert.True(provider.GetStatus().AcceptingNewConnections);
        Assert.Equal(2, provider.GetStatus().MaterialGeneration);
        Assert.Equal(0, provider.GetStatus().ConsecutiveReloadFailures);
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    private sealed class ServerChainFixture : IDisposable
    {
        private readonly TemporaryOperatorPkiMaterial _pki;
        private readonly List<X509Certificate2> _certificates = [];
        private readonly List<AsymmetricAlgorithm> _keys = [];
        private readonly bool _ecdsa;
        private readonly string _privateKey;

        public ServerChainFixture(string defect = "none", bool ecdsa = false, bool includeRoot = true,
            int depth = 1, DateTimeOffset? referenceNow = null)
        {
            Now = referenceNow ?? DateTimeOffset.UtcNow;
            _ecdsa = ecdsa;
            _pki = TemporaryOperatorPkiMaterial.Create(referenceNow: Now);
            Options = _pki.CreateOptions(8080, 8443);
            Options.MaximumStaleDurationSeconds = 120;
            try
            {
                Root = Create("root", true);
                if (defect is "path-length" or "bad-signature") depth = 2;
                if (defect == "missing-middle") depth = 3;
                var issuer = Root;
                for (var index = 0; index < depth; index++)
                {
                    var intermediate = Create("intermediate-" + index, true, issuer,
                        pathLength: defect == "path-length" && index == 0 ? 0 : null,
                        clientOnly: defect == "wrong-ca-eku");
                    Intermediates.Add(intermediate);
                    issuer = intermediate;
                }
                Leaf = Create("leaf", false, issuer);
                _privateKey = ExportPrivateKey(Leaf);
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
                File.WriteAllText(Options.ServerPrivateKeyPath, _privateKey, new UTF8Encoding(false));
                Publish(bundle);
            }
            catch { Dispose(); throw; }
        }

        public DateTimeOffset Now { get; }
        public X509Certificate2 Root { get; } = null!;
        public X509Certificate2 Leaf { get; } = null!;
        public List<X509Certificate2> Intermediates { get; } = [];
        public List<X509Certificate2> ValidBundle { get; } = [];
        public AgentOperatorListenerOptions Options { get; }
        public AgentOperatorTlsMaterial Load() => AgentOperatorTlsMaterial.Load(Options, Now);
        public AgentOperatorTlsMaterialProvider Provider(TimeProvider clock, AgentOperatorTlsRotationMetrics metrics) =>
            new(Options, clock, metrics, NullLogger<AgentOperatorTlsMaterialProvider>.Instance);

        public void Publish(IEnumerable<X509Certificate2> bundle)
        {
            File.WriteAllText(Options.ServerCertificatePath,
                string.Join("\n", new[] { Leaf }.Concat(bundle).Select(certificate => certificate.ExportCertificatePem())),
                new UTF8Encoding(false));
            _pki.ChangeGenerationOnly();
        }

        public void PublishFrom(ServerChainFixture other)
        {
            File.WriteAllText(Options.ServerCertificatePath, File.ReadAllText(other.Options.ServerCertificatePath), new UTF8Encoding(false));
            File.WriteAllText(Options.ServerPrivateKeyPath, File.ReadAllText(other.Options.ServerPrivateKeyPath), new UTF8Encoding(false));
            _pki.ChangeGenerationOnly();
        }

        public void RestoreOwnMaterial()
        {
            File.WriteAllText(Options.ServerPrivateKeyPath, _privateKey, new UTF8Encoding(false));
            Publish(ValidBundle);
        }

        private X509Certificate2 Create(string label, bool ca, X509Certificate2? issuer = null,
            int? pathLength = null, bool clientOnly = false, X500DistinguishedName? subject = null)
        {
            AsymmetricAlgorithm key = _ecdsa ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : RSA.Create(2048);
            _keys.Add(key);
            var name = subject ?? new X500DistinguishedName($"CN=operator-server-chain-{label}-{Guid.NewGuid():N}");
            var request = key is RSA rsa
                ? new CertificateRequest(name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                : new CertificateRequest(name, (ECDsa)key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, pathLength.HasValue, pathLength ?? 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(ca
                ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign : X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            if (!ca || clientOnly)
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new(clientOnly ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1") }, true));
            if (!ca)
            {
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName(Options.ServerCertificateDnsName);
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

        private static string ExportPrivateKey(X509Certificate2 certificate)
        {
            using var rsa = certificate.GetRSAPrivateKey();
            if (rsa is not null) return rsa.ExportPkcs8PrivateKeyPem();
            using var ec = certificate.GetECDsaPrivateKey()!;
            return ec.ExportPkcs8PrivateKeyPem();
        }

        public void Dispose()
        {
            // Remove only exact randomly generated fixture identities, never unrelated user certificates.
            if (OperatingSystem.IsWindows())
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
            foreach (var certificate in _certificates) certificate.Dispose();
            foreach (var key in _keys) key.Dispose();
            _pki.Dispose();
        }
    }
}
