using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class OperatorClientChainPolicyTests
{
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    [Theory]
    [InlineData(1024, 1, 0)]
    [InlineData(1536, 1, 0)]
    [InlineData(1024, 2, 0)]
    [InlineData(1024, 2, 1)]
    public void RejectsWeakIntermediate(int keySize, int depth, int weakIndex)
    {
        using var fixture = new ChainFixture(depth, weakIndex, keySize);
        // The platform can build this signature-valid path; it does not enforce our >=2048-bit CA policy.
        Assert.True(fixture.PeerChain.Build(fixture.Client));
        Assert.Equal(depth + 2, fixture.PeerChain.ChainElements.Count);
        Assert.False(fixture.Validate(fixture.Now));
    }

    [Theory]
    [InlineData(-3)]
    [InlineData(3)]
    public void RejectsIntermediateOutsideEvaluationTime(int evaluationOffsetDays)
    {
        using var fixture = new ChainFixture();
        Assert.True(fixture.PeerChain.Build(fixture.Client));
        // The leaf and root remain valid at both times; only the intermediate is outside its window.
        Assert.False(fixture.Validate(fixture.Now.AddDays(evaluationOffsetDays)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void RejectsIntermediateWithoutExplicitCertificateSigningUsage(int missingUsageIndex)
    {
        using var fixture = new ChainFixture(depth: 2, missingUsageIndex: missingUsageIndex);
        Assert.True(fixture.PeerChain.Build(fixture.Client));
        Assert.False(fixture.Validate(fixture.Now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void AcceptsStrongTrustedPath(int depth)
    {
        using var fixture = new ChainFixture(depth);
        Assert.True(fixture.Validate(fixture.Now));
    }

    [Theory]
    [InlineData(-4)]
    [InlineData(4)]
    public void AcceptsStrongPathAtExplicitEvaluationTimeNotWallClock(int evaluationOffsetDays)
    {
        using var fixture = new ChainFixture(intermediateCenterDays: evaluationOffsetDays);
        Assert.True(fixture.PeerChain.Build(fixture.Client));
        Assert.True(fixture.Validate(fixture.Now.AddDays(evaluationOffsetDays)));
        Assert.False(fixture.Validate(fixture.Now));
    }

    [Theory]
    [InlineData(-20)]
    [InlineData(20)]
    public void RejectsLeafOutsideEvaluationTime(int evaluationOffsetDays)
    {
        using var fixture = new ChainFixture();
        Assert.False(fixture.Validate(fixture.Now.AddDays(evaluationOffsetDays)));
    }

    [Theory]
    [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch)]
    [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable)]
    [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors)]
    public void RejectsNonChainTlsErrors(SslPolicyErrors errors)
    {
        using var fixture = new ChainFixture();
        Assert.False(fixture.Material.ValidateClientCertificate(fixture.Client, fixture.PeerChain, errors, fixture.Now));
    }

    [Fact]
    public void RejectsAbsentClientCertificate()
    {
        using var fixture = new ChainFixture();
        Assert.False(fixture.Material.ValidateClientCertificate(null, fixture.PeerChain, SslPolicyErrors.None, fixture.Now));
    }

    [Fact]
    public void RejectsForeignTrustEvenWhenPeerChainBuilds()
    {
        using var trusted = new ChainFixture();
        using var foreign = new ChainFixture();
        Assert.True(foreign.PeerChain.Build(foreign.Client));
        Assert.False(trusted.Material.ValidateClientCertificate(
            foreign.Client, foreign.PeerChain, SslPolicyErrors.RemoteCertificateChainErrors, trusted.Now));
    }

    [Fact]
    public void RejectsCertificateAuthorityAsClientLeaf()
    {
        using var fixture = new ChainFixture();
        Assert.False(fixture.Material.ValidateClientCertificate(
            fixture.Root, fixture.PeerChain, SslPolicyErrors.RemoteCertificateChainErrors, fixture.Now));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AcceptsDirectRootSignedClientWithoutPeerChain(bool reportChainError)
    {
        using var fixture = new ChainFixture(depth: 0);
        Assert.True(fixture.Material.ValidateClientCertificate(
            fixture.Client, null,
            reportChainError ? SslPolicyErrors.RemoteCertificateChainErrors : SslPolicyErrors.None, fixture.Now));
    }

    [Theory]
    [InlineData(-45)]
    [InlineData(45)]
    public void LoadsMaterialUsingExplicitEvaluationTime(int referenceOffsetDays)
    {
        var reference = DateTimeOffset.UtcNow.AddDays(referenceOffsetDays);
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: reference);
        using var material = AgentOperatorTlsMaterial.Load(pki.CreateOptions(8080, 8443), reference);
        Assert.True(material.ValidateClientCertificate(
            pki.TrustedClientCertificate, null, SslPolicyErrors.RemoteCertificateChainErrors, reference));
    }

    private sealed class ChainFixture : IDisposable
    {
        private readonly TemporaryOperatorPkiMaterial _pki;
        private readonly List<X509Certificate2> _certificates = [];

        public ChainFixture(
            int depth = 1,
            int weakIndex = -1,
            int keySize = 2048,
            int missingUsageIndex = -1,
            int intermediateCenterDays = 0)
        {
            Now = DateTimeOffset.UtcNow;
            _pki = TemporaryOperatorPkiMaterial.Create(referenceNow: Now);
            try
            {
                using var rootKey = RSA.Create(2048);
                var rootRequest = CreateRequest(rootKey, "root", isAuthority: true, includeSigningUsage: true);
                Root = rootRequest.CreateSelfSigned(Now.AddDays(-60), Now.AddDays(60));
                _certificates.Add(Root);
                var issuer = Root;
                var intermediates = new List<X509Certificate2>();
                for (var index = 0; index < depth; index++)
                {
                    using var key = RSA.Create(index == weakIndex ? keySize : 2048);
                    var request = CreateRequest(key, $"intermediate-{index}", isAuthority: true,
                        includeSigningUsage: index != missingUsageIndex);
                    using var issued = Issue(request, issuer,
                        Now.AddDays(intermediateCenterDays - 2), Now.AddDays(intermediateCenterDays + 2));
                    var intermediate = issued.CopyWithPrivateKey(key);
                    _certificates.Add(intermediate);
                    intermediates.Add(intermediate);
                    issuer = intermediate;
                }

                using var leafKey = RSA.Create(2048);
                var leafRequest = CreateRequest(leafKey, "client", isAuthority: false, includeSigningUsage: true);
                // Deliberately allow leaf validity to extend beyond the issuer's validity: this is legal DER,
                // and the verifier, not this fixture's signing API, must reject an invalid path at evaluation time.
                Client = Issue(leafRequest, issuer, Now.AddDays(-10), Now.AddDays(10));
                _certificates.Add(Client);
                File.WriteAllText(_pki.ClientCertificateAuthorityPath, Root.ExportCertificatePem(), new UTF8Encoding(false));
                _pki.ChangeGenerationOnly();
                Material = AgentOperatorTlsMaterial.Load(_pki.CreateOptions(8080, 8443), Now);
                PeerChain = new X509Chain();
                PeerChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                PeerChain.ChainPolicy.CustomTrustStore.Add(Root);
                PeerChain.ChainPolicy.ExtraStore.AddRange(intermediates.ToArray());
                PeerChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                PeerChain.ChainPolicy.DisableCertificateDownloads = true;
                PeerChain.ChainPolicy.VerificationTime = Now.AddDays(intermediateCenterDays).UtcDateTime;
                PeerChain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthenticationOid));
                Assert.True(PeerChain.Build(Client));
                Assert.Equal(depth + 2, PeerChain.ChainElements.Count);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public DateTimeOffset Now { get; }
        public X509Certificate2 Root { get; } = null!;
        public X509Certificate2 Client { get; } = null!;
        public AgentOperatorTlsMaterial Material { get; } = null!;
        public X509Chain PeerChain { get; } = null!;

        public bool Validate(DateTimeOffset evaluationTime) => Material.ValidateClientCertificate(
            Client, PeerChain, SslPolicyErrors.RemoteCertificateChainErrors, evaluationTime);

        public void Dispose()
        {
            PeerChain?.Dispose();
            Material?.Dispose();
            foreach (var certificate in _certificates)
                certificate.Dispose();
            _pki.Dispose();
        }

        private static CertificateRequest CreateRequest(RSA key, string label, bool isAuthority, bool includeSigningUsage)
        {
            var request = new CertificateRequest($"CN=operator-chain-{label}-{Guid.NewGuid():N}", key,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isAuthority, false, 0, true));
            if (!isAuthority || includeSigningUsage)
            {
                request.CertificateExtensions.Add(new X509KeyUsageExtension(isAuthority
                    ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign
                    : X509KeyUsageFlags.DigitalSignature, true));
            }

            if (!isAuthority)
            {
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new(ClientAuthenticationOid) }, true));
            }

            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            return request;
        }

        private static X509Certificate2 Issue(
            CertificateRequest request, X509Certificate2 issuer, DateTimeOffset notBefore, DateTimeOffset notAfter)
        {
            using var issuerKey = issuer.GetRSAPrivateKey()!;
            return request.Create(issuer.SubjectName,
                X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                notBefore, notAfter, RandomNumberGenerator.GetBytes(16));
        }
    }
}
