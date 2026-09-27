using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class OtlpCertificateSignatureTests
{
    private static readonly Func<X509Certificate?, X509Chain?, SslPolicyErrors, X509Certificate2Collection, bool>
        ValidatePeer = typeof(AgentOtlpSecureHttpClientFactory)
            .GetMethod("ValidateServerCertificate", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<X509Certificate?, X509Chain?, SslPolicyErrors, X509Certificate2Collection, bool>>();

    [Theory]
    [InlineData("root")]
    [InlineData("client")]
    [InlineData("client-issuer")]
    public void RejectsWeakConfiguredSignature(string role)
    {
        using var fixture = new SignatureFixture(role);
        var failures = new List<string>();
        AgentOtlpTlsMaterial.Validate(fixture.Options, failures);
        Assert.Contains(failures, failure => failure.Contains("signature digest", StringComparison.Ordinal));
        Assert.All(failures, failure => Assert.DoesNotContain(fixture.DirectoryPath, failure));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("client")]
    [InlineData("client-issuer")]
    public void RejectsWeakConfiguredSignatureInActualFactory(string role)
    {
        using var fixture = new SignatureFixture(role);
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(fixture.Options)();
        });
        Assert.Equal("Failed to initialize the configured OTLP mutual TLS transport.", exception.Message);
        Assert.Null(exception.InnerException);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("server")]
    [InlineData("server-issuer")]
    public void RejectsWeakSelectedCollectorSignature(string role)
    {
        using var fixture = new SignatureFixture(role);
        using var peerChain = fixture.CreatePeerChain();
        _ = peerChain.Build(fixture.Server);
        Assert.False(ValidatePeer(fixture.Server, peerChain,
            SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection(fixture.Root)));
    }

    [Theory]
    [InlineData("rsa", "SHA256")]
    [InlineData("rsa", "SHA384")]
    [InlineData("rsa", "SHA512")]
    [InlineData("ecdsa", "SHA256")]
    [InlineData("ecdsa", "SHA384")]
    [InlineData("ecdsa", "SHA512")]
    [InlineData("pss", "SHA256")]
    [InlineData("pss", "SHA384")]
    [InlineData("pss", "SHA512")]
    public void StrongSignaturesPassStartupFactoryAndRealCollectorCallback(string algorithm, string hash)
    {
        using var fixture = new SignatureFixture(algorithm: algorithm, hash: hash);
        var failures = new List<string>();
        AgentOtlpTlsMaterial.Validate(fixture.Options, failures);
        Assert.Empty(failures);
        using var client = AgentOtlpSecureHttpClientFactory.CreateFactory(fixture.Options)();
        using var peerChain = fixture.CreatePeerChain();
        Assert.True(peerChain.Build(fixture.Server));
        Assert.True(ValidatePeer(fixture.Server, peerChain,
            SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection(fixture.Root)));
        Assert.False(ValidatePeer(fixture.Server, peerChain,
            SslPolicyErrors.RemoteCertificateNameMismatch, new X509Certificate2Collection(fixture.Root)));
    }

    [Fact]
    public void StrongDigestDoesNotReplaceCryptographicSignatureOrTrustValidation()
    {
        using var fixture = new SignatureFixture();
        using var unrelated = new SignatureFixture();
        using var peerChain = fixture.CreatePeerChain();
        Assert.True(peerChain.Build(fixture.Server));
        Assert.False(ValidatePeer(fixture.Server, peerChain,
            SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection(unrelated.Root)));
        var corruptedDer = fixture.Server.RawData;
        corruptedDer[^1] ^= 1;
        using var corrupted = X509CertificateLoader.LoadCertificate(corruptedDer);
        Assert.True(AgentOtlpCertificateSignaturePolicy.IsSupported(corrupted));
        Assert.False(ValidatePeer(corrupted, peerChain,
            SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection(fixture.Root)));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("client")]
    [InlineData("client-issuer")]
    public void ExistingFactoryRejectsWeakReplacementAndRecoversOnlyWithStrongMaterial(string role)
    {
        using var current = new SignatureFixture();
        using var weak = new SignatureFixture(role);
        using var recovery = new SignatureFixture(algorithm: "ecdsa", hash: "SHA384");
        var factory = AgentOtlpSecureHttpClientFactory.CreateFactory(current.Options);
        using (factory()) { }
        ReplaceFiles(weak.Options, current.Options);
        Assert.Throws<InvalidOperationException>(() => { using var rejected = factory(); });
        ReplaceFiles(recovery.Options, current.Options);
        using (factory()) { }
    }

    private static void ReplaceFiles(AgentOtlpExporterOptions from, AgentOtlpExporterOptions to)
    {
        File.Copy(from.TlsCaCertificatePath, to.TlsCaCertificatePath, overwrite: true);
        File.Copy(from.TlsClientCertificatePath, to.TlsClientCertificatePath, overwrite: true);
        File.Copy(from.TlsClientKeyPath, to.TlsClientKeyPath, overwrite: true);
    }

    [Theory]
    [InlineData("1.2.840.113549.1.1.11", true)]
    [InlineData("1.2.840.113549.1.1.12", true)]
    [InlineData("1.2.840.113549.1.1.13", true)]
    [InlineData("1.2.840.10045.4.3.2", true)]
    [InlineData("1.2.840.10045.4.3.3", true)]
    [InlineData("1.2.840.10045.4.3.4", true)]
    [InlineData("1.2.840.113549.1.1.5", false)] // SHA-1
    [InlineData("1.2.840.113549.1.1.4", false)] // MD5
    [InlineData("1.2.840.10045.4.1", false)] // ECDSA SHA-1
    [InlineData("1.2.840.113549.1.1.14", false)] // SHA-224 is outside this profile
    [InlineData("1.3.101.112", false)] // Unsupported profile, not a claim that Ed25519 is weak
    [InlineData("1.2.3.4.5", false)]
    public void AlgorithmEnvelopeHasExplicitAllowlist(string oid, bool accepted)
    {
        var algorithm = AlgorithmIdentifier(oid);
        Assert.Equal(accepted, AgentOtlpCertificateSignaturePolicy.IsSupported(Envelope(algorithm, algorithm)));
    }

    [Fact]
    public void RsaNullAndAbsentAreEquivalentButEcdsaNullAndArbitraryRsaParametersAreRejected()
    {
        var absent = AlgorithmIdentifier("1.2.840.113549.1.1.11");
        var withNull = AlgorithmIdentifier("1.2.840.113549.1.1.11", [0x05, 0x00]);
        Assert.True(AgentOtlpCertificateSignaturePolicy.IsSupported(Envelope(absent, withNull)));
        var ec = AlgorithmIdentifier("1.2.840.10045.4.3.2", [0x05, 0x00]);
        Assert.False(AgentOtlpCertificateSignaturePolicy.IsSupported(Envelope(ec, ec)));
        var rsa = AlgorithmIdentifier("1.2.840.113549.1.1.11", [0x02, 0x01, 0x00]);
        Assert.False(AgentOtlpCertificateSignaturePolicy.IsSupported(Envelope(rsa, rsa)));
    }

    [Theory]
    [InlineData("2.16.840.1.101.3.4.2.1", "2.16.840.1.101.3.4.2.1", true)]
    [InlineData("2.16.840.1.101.3.4.2.2", "2.16.840.1.101.3.4.2.2", true)]
    [InlineData("2.16.840.1.101.3.4.2.3", "2.16.840.1.101.3.4.2.3", true)]
    [InlineData("2.16.840.1.101.3.4.2.1", "2.16.840.1.101.3.4.2.2", true)]
    [InlineData("1.3.14.3.2.26", "2.16.840.1.101.3.4.2.1", false)]
    [InlineData("2.16.840.1.101.3.4.2.1", "1.3.14.3.2.26", false)]
    [InlineData("1.2.3.4", "2.16.840.1.101.3.4.2.1", false)]
    [InlineData("2.16.840.1.101.3.4.2.1", "1.2.3.4", false)]
    public void PssChecksBothDigestAndMgfDigest(string hash, string mgfHash, bool accepted)
    {
        var algorithm = Pss(hash, mgfHash);
        Assert.Equal(accepted, AgentOtlpCertificateSignaturePolicy.IsSupported(Envelope(algorithm, algorithm)));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("null")]
    [InlineData("defaults")]
    [InlineData("missing-hash")]
    [InlineData("missing-mgf")]
    [InlineData("unknown-mgf")]
    [InlineData("negative-salt")]
    [InlineData("oversized-salt")]
    [InlineData("wrong-trailer")]
    [InlineData("duplicate-hash")]
    [InlineData("reordered")]
    [InlineData("extra-field")]
    [InlineData("extra-value")]
    public void MalformedOrDefaultSha1PssFailsClosed(string mutation)
    {
        var algorithm = Pss(mutation: mutation);
        Assert.False(AgentOtlpCertificateSignaturePolicy.IsSupported(Envelope(algorithm, algorithm)));
    }

    [Fact]
    public void PssDefaultSaltAndTrailerHaveSemanticEqualityAndZeroSaltIsNotConfusedWithWeakHash()
    {
        var omitted = Pss(salt: null, trailer: null);
        var explicitDefaults = Pss(salt: 20, trailer: 1);
        Assert.True(AgentOtlpCertificateSignaturePolicy.IsSupported(Envelope(omitted, explicitDefaults)));
        var zero = Pss(salt: 0);
        Assert.True(AgentOtlpCertificateSignaturePolicy.IsSupported(Envelope(zero, zero)));
        Assert.False(AgentOtlpCertificateSignaturePolicy.IsSupported(Envelope(Pss(salt: 32), Pss(salt: 48))));
        Assert.False(AgentOtlpCertificateSignaturePolicy.IsSupported(Envelope(Pss(), Pss(mgfHash: "2.16.840.1.101.3.4.2.2"))));
    }

    [Theory]
    [InlineData("mismatch")]
    [InlineData("trailing")]
    [InlineData("truncated")]
    [InlineData("empty")]
    [InlineData("indefinite")]
    [InlineData("empty-signature")]
    [InlineData("unused-bits")]
    [InlineData("extra-algorithm-value")]
    public void MalformedOrInconsistentSignatureEnvelopeFailsClosed(string mutation)
    {
        var algorithm = AlgorithmIdentifier("1.2.840.113549.1.1.11");
        var outer = mutation == "mismatch" ? AlgorithmIdentifier("1.2.840.113549.1.1.12") : algorithm;
        if (mutation == "extra-algorithm-value") outer = AlgorithmIdentifier("1.2.840.113549.1.1.11", [0x05, 0x00, 0x05, 0x00]);
        var der = Envelope(algorithm, outer, mutation);
        der = mutation switch
        {
            "trailing" => [.. der, 0],
            "truncated" => der[..^1],
            "empty" => [],
            "indefinite" => [0x30, 0x80, .. der.AsSpan(2), 0, 0],
            _ => der
        };
        Assert.False(AgentOtlpCertificateSignaturePolicy.IsSupported(der));
    }

    // Synthetic envelopes exercise only the algorithm parser; they are not native-chain or handshake evidence.
    private static byte[] Envelope(byte[] inner, byte[] outer, string mutation = "")
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        writer.PushSequence();
        writer.PushSequence();
        writer.WriteInteger(1);
        writer.WriteEncodedValue(inner);
        writer.PopSequence();
        writer.WriteEncodedValue(outer);
        writer.WriteBitString(mutation == "empty-signature" ? [] : new byte[] { 0x80 }, mutation == "unused-bits" ? 1 : 0);
        writer.PopSequence();
        return writer.Encode();
    }

    private static byte[] AlgorithmIdentifier(string oid, byte[]? parameters = null)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        writer.PushSequence();
        writer.WriteObjectIdentifier(oid);
        if (parameters is not null)
        {
            var reader = new AsnReader(parameters, AsnEncodingRules.DER);
            while (reader.HasData) writer.WriteEncodedValue(reader.ReadEncodedValue().Span);
        }
        writer.PopSequence();
        return writer.Encode();
    }

    private static byte[] Pss(string hash = "2.16.840.1.101.3.4.2.1", string mgfHash = "2.16.840.1.101.3.4.2.1",
        string mutation = "", int? salt = 32, int? trailer = null)
    {
        const string oid = "1.2.840.113549.1.1.10";
        if (mutation == "absent") return AlgorithmIdentifier(oid);
        if (mutation == "null") return AlgorithmIdentifier(oid, [0x05, 0x00]);
        var writer = new AsnWriter(AsnEncodingRules.DER);
        writer.PushSequence();
        void Field(int index, byte[] value)
        {
            var tag = new Asn1Tag(TagClass.ContextSpecific, index, isConstructed: true);
            writer.PushSequence(tag);
            writer.WriteEncodedValue(value);
            writer.PopSequence(tag);
        }
        void Hash() => Field(0, AlgorithmIdentifier(hash));
        void Mgf() => Field(1, AlgorithmIdentifier(mutation == "unknown-mgf" ? "1.2.3.4" : "1.2.840.113549.1.1.8",
            AlgorithmIdentifier(mgfHash, [0x05, 0x00])));
        if (mutation != "defaults")
        {
            if (mutation == "reordered") { Mgf(); Hash(); }
            else
            {
                if (mutation != "missing-hash") Hash();
                if (mutation == "duplicate-hash") Hash();
                if (mutation != "missing-mgf") Mgf();
            }
            if (salt is not null)
            {
                var value = new AsnWriter(AsnEncodingRules.DER);
                value.WriteInteger(mutation == "negative-salt" ? -1L : mutation == "oversized-salt" ? (long)int.MaxValue + 1 : salt.Value);
                Field(2, value.Encode());
            }
            if (trailer is not null || mutation == "wrong-trailer")
                Field(3, [0x02, 0x01, (byte)(mutation == "wrong-trailer" ? 2 : trailer!.Value)]);
            if (mutation == "extra-field") Field(4, [0x05, 0x00]);
            if (mutation == "extra-value") writer.WriteNull();
        }
        writer.PopSequence();
        return AlgorithmIdentifier(oid, writer.Encode());
    }

    private sealed class SignatureFixture : IDisposable
    {
        private readonly List<AsymmetricAlgorithm> _keys = [];
        private readonly List<X509Certificate2> _certificates = [];
        private readonly string _weakRole;
        private readonly HashAlgorithmName _strongHash;
        private readonly string _algorithm;
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

        public SignatureFixture(string weakRole = "", string algorithm = "rsa", string hash = "SHA256")
        {
            _weakRole = weakRole;
            _algorithm = algorithm;
            DirectoryPath = Path.Combine(Path.GetTempPath(), "otlp-signature-" + Guid.NewGuid().ToString("N"));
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
            _strongHash = new HashAlgorithmName(hash);
            Root = CreateCertificate("root", true);
            ClientIssuer = CreateCertificate("client-issuer", true, Root);
            Client = CreateCertificate("client", false, ClientIssuer);
            ServerIssuer = CreateCertificate("server-issuer", true, Root);
            Server = CreateCertificate("server", false, ServerIssuer);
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

        private X509Certificate2 CreateCertificate(string role, bool ca, X509Certificate2? issuer = null)
        {
            AsymmetricAlgorithm key = _algorithm == "ecdsa" ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : RSA.Create(2048);
            _keys.Add(key);
            var hash = role == _weakRole ? HashAlgorithmName.SHA1 : _strongHash;
            var name = new X500DistinguishedName("CN=otlp-signature-" + role + "-" + Guid.NewGuid().ToString("N"));
            var request = key is RSA rsa
                ? new CertificateRequest(name, rsa, hash, _algorithm == "pss" ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1)
                : new CertificateRequest(name, (ECDsa)key, hash);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(ca
                ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign
                : X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            if (!ca)
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new(role == "server" ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
            if (role == "server")
            {
                var san = new SubjectAlternativeNameBuilder();
                san.AddIpAddress(IPAddress.Loopback);
                san.AddDnsName("localhost");
                request.CertificateExtensions.Add(san.Build());
            }
            using var issuerRsa = issuer?.GetRSAPrivateKey();
            using var issuerEc = issuer?.GetECDsaPrivateKey();
            var signerKey = (AsymmetricAlgorithm?)issuerRsa ?? issuerEc ?? key;
            X509SignatureGenerator signer = signerKey is RSA signingRsa
                ? (hash == HashAlgorithmName.SHA1 ? new TestOnlySha1Signer(signingRsa)
                    : X509SignatureGenerator.CreateForRSA(signingRsa,
                        _algorithm == "pss" ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1))
                : X509SignatureGenerator.CreateForECDsa((ECDsa)signerKey);
            using var issued = request.Create(issuer?.SubjectName ?? name, signer,
                _now.AddDays(-1), _now.AddDays(1), RandomNumberGenerator.GetBytes(16));
            var certificate = key is RSA privateRsa ? issued.CopyWithPrivateKey(privateRsa) : issued.CopyWithPrivateKey((ECDsa)key);
            _certificates.Add(certificate);
            return certificate;
        }

        public void Dispose()
        {
            // Context creation can cache intermediates in CA stores; only remove this fixture's random identities.
            if (OperatingSystem.IsWindows())
                foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
                    try
                    {
                        using var store = new X509Store(StoreName.CertificateAuthority, location);
                        store.Open(OpenFlags.ReadWrite);
                        foreach (var generated in _certificates)
                            foreach (var certificate in store.Certificates.Find(X509FindType.FindByThumbprint, generated.Thumbprint, false))
                                using (certificate) store.Remove(certificate);
                    }
                    catch (Exception exception) when (exception is CryptographicException or UnauthorizedAccessException or PlatformNotSupportedException)
                    { /* Do not hide test assertions behind best-effort fixture cleanup. */ }
            foreach (var certificate in _certificates) certificate.Dispose();
            foreach (var key in _keys) key.Dispose();
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    // The framework's certificate request generator deliberately disallows SHA-1. Test fixture only:
    // generate a mathematically valid deprecated signature to exercise the production policy, not a corrupted cert.
    private sealed class TestOnlySha1Signer(RSA key) : X509SignatureGenerator
    {
        protected override PublicKey BuildPublicKey() => X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1).PublicKey;
        public override byte[] GetSignatureAlgorithmIdentifier(HashAlgorithmName hashAlgorithm)
        {
            Assert.Equal(HashAlgorithmName.SHA1, hashAlgorithm);
            var writer = new AsnWriter(AsnEncodingRules.DER);
            writer.PushSequence();
            writer.WriteObjectIdentifier("1.2.840.113549.1.1.5");
            writer.WriteNull();
            writer.PopSequence();
            return writer.Encode();
        }
        public override byte[] SignData(byte[] data, HashAlgorithmName hashAlgorithm) =>
            key.SignData(data, hashAlgorithm, RSASignaturePadding.Pkcs1);
    }
}
