using System.Buffers.Binary;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CodingAgent.Api.Configuration;

internal sealed class AgentOperatorTlsMaterial : IDisposable
{
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";
    private readonly X509Certificate2Collection _serverIntermediates;
    private int _disposed;

    private AgentOperatorTlsMaterial(
        X509Certificate2 serverCertificate,
        X509Certificate2Collection serverIntermediates,
        X509Certificate2Collection clientCertificateAuthorities,
        string sourceGeneration)
    {
        ServerCertificate = serverCertificate;
        _serverIntermediates = serverIntermediates;
        ClientCertificateAuthorities = clientCertificateAuthorities;
        SourceGeneration = sourceGeneration;
        EarliestNotAfterUtc = EnumerateAllCertificates().Min(static certificate =>
            new DateTimeOffset(certificate.NotAfter.ToUniversalTime()));
        IdentitySha256 = ComputeIdentitySha256();
        ServerCertificateContext = SslStreamCertificateContext.Create(
            serverCertificate,
            serverIntermediates,
            offline: true);
    }

    public X509Certificate2 ServerCertificate { get; }
    public SslStreamCertificateContext ServerCertificateContext { get; }
    public X509Certificate2Collection ClientCertificateAuthorities { get; }
    public string SourceGeneration { get; }
    public string IdentitySha256 { get; }
    public DateTimeOffset EarliestNotAfterUtc { get; }
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public SslProtocols EnabledSslProtocols => SslProtocols.Tls12 | SslProtocols.Tls13;

    public bool IsValidAt(DateTimeOffset now) => now < EarliestNotAfterUtc;

    public static AgentOperatorTlsMaterial Load(
        AgentOperatorListenerOptions options,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled ||
            !options.HasValidEndpointContract() ||
            !options.HasCompleteTlsConfiguration())
        {
            throw new InvalidOperationException(
                "The operator listener TLS configuration is incomplete or invalid.");
        }

        X509Certificate2Collection? serverCertificates = null;
        X509Certificate2Collection? clientCertificateAuthorities = null;
        X509Certificate2? serverCertificate = null;
        try
        {
            var sourceGeneration = ReadSourceGeneration(options.MaterialGenerationPath);
            var serverCertificatePem = AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8File(
                options.ServerCertificatePath,
                AgentOperatorListenerOptions.MaximumCertificateFileBytes);
            serverCertificates = AgentOtlpSecureHttpClientFactory.LoadCertificateBundle(
                serverCertificatePem,
                AgentOperatorListenerOptions.MaximumCertificateCount,
                "operator server");

            var privateKeyPem = AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8SecretFile(
                options.ServerPrivateKeyPath,
                AgentOperatorListenerOptions.MaximumPrivateKeyFileBytes);
            try
            {
                AgentOtlpSecureHttpClientFactory.ValidateSinglePrivateKeyPem(privateKeyPem);
                serverCertificate = LoadServerCertificate(serverCertificates[0], privateKeyPem);
            }
            finally
            {
                AgentOtlpSecureHttpClientFactory.ClearSensitiveCharacters(privateKeyPem);
            }

            var clientCaPem = AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8File(
                options.ClientCertificateAuthorityPath,
                AgentOperatorListenerOptions.MaximumCertificateFileBytes);
            clientCertificateAuthorities = AgentOtlpSecureHttpClientFactory.LoadCertificateBundle(
                clientCaPem,
                AgentOperatorListenerOptions.MaximumCertificateCount,
                "operator client CA");

            ValidateClientCertificateAuthorities(clientCertificateAuthorities, now);
            ValidateServerCertificate(
                serverCertificate,
                serverCertificates.Cast<X509Certificate2>().Skip(1),
                options.ServerCertificateDnsName,
                now);

            var sourceGenerationAfterRead = ReadSourceGeneration(options.MaterialGenerationPath);
            if (!string.Equals(sourceGeneration, sourceGenerationAfterRead, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The operator TLS material generation changed while it was being read.");
            }

            var serverIntermediates = new X509Certificate2Collection();
            for (var index = 1; index < serverCertificates.Count; index++)
                serverIntermediates.Add(serverCertificates[index]);

            var loaded = new AgentOperatorTlsMaterial(
                serverCertificate,
                serverIntermediates,
                clientCertificateAuthorities,
                sourceGeneration);
            serverCertificate = null;
            serverCertificates[0].Dispose();
            serverCertificates.RemoveAt(0);
            serverCertificates = null;
            clientCertificateAuthorities = null;
            return loaded;
        }
        catch (Exception exception) when (
            exception is ArgumentException or CryptographicException or InvalidOperationException or
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException(
                "The operator listener TLS material did not satisfy the required stable-file and certificate policy.");
        }
        finally
        {
            serverCertificate?.Dispose();
            DisposeCertificates(serverCertificates);
            DisposeCertificates(clientCertificateAuthorities);
        }
    }

    public bool ValidateClientCertificate(
        X509Certificate2? certificate,
        X509Chain? peerChain,
        SslPolicyErrors policyErrors) =>
        ValidateClientCertificate(certificate, peerChain, policyErrors, DateTimeOffset.UtcNow);

    public bool ValidateClientCertificate(
        X509Certificate2? certificate,
        X509Chain? peerChain,
        SslPolicyErrors policyErrors,
        DateTimeOffset now)
    {
        if (certificate is null ||
            (policyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
        {
            return false;
        }

        try
        {
            using var clientCertificate = X509CertificateLoader.LoadCertificate(certificate.RawDataMemory.Span);
            if (!IsCurrentlyValid(clientCertificate, now) ||
                IsCertificateAuthority(clientCertificate) ||
                !HasSingleEnhancedKeyUsage(clientCertificate, ClientAuthenticationOid) ||
                !HasDigitalSignatureUsage(clientCertificate) ||
                !HasStrongPublicKey(clientCertificate))
            {
                return false;
            }

            using var chain = new X509Chain();
            ConfigureCustomTrustChain(
                chain,
                ClientCertificateAuthorities,
                ClientAuthenticationOid,
                peerChain,
                now);
            if (!chain.Build(clientCertificate) || chain.ChainElements.Count < 2 ||
                !ContainsCertificate(ClientCertificateAuthorities, chain.ChainElements[^1].Certificate))
            {
                return false;
            }

            // Native chain success proves trust/signatures, not the application's explicit CA strength
            // and key-usage policy. Check the selected path, never treat the peer's chain as trusted.
            for (var index = 1; index < chain.ChainElements.Count; index++)
            {
                var authority = chain.ChainElements[index].Certificate;
                if (!IsCurrentlyValid(authority, now) ||
                    !IsCertificateAuthority(authority) ||
                    !HasCertificateSigningUsage(authority) ||
                    !HasStrongPublicKey(authority))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or CryptographicException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        ServerCertificate.Dispose();
        DisposeCertificates(_serverIntermediates);
        DisposeCertificates(ClientCertificateAuthorities);
    }

    private static string ReadSourceGeneration(string path)
    {
        var value = AgentOtlpSecureHttpClientFactory.ReadBoundedUtf8File(
            path,
            AgentOperatorListenerOptions.MaximumGenerationMarkerFileBytes);
        if (value.Length != 65 || value[^1] != '\n')
        {
            throw new InvalidOperationException(
                "The operator TLS material generation marker must be one canonical SHA-256 line.");
        }

        var generation = value.AsSpan(0, 64);
        foreach (var character in generation)
        {
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
            {
                throw new InvalidOperationException(
                    "The operator TLS material generation marker must be lowercase hexadecimal.");
            }
        }

        return generation.ToString();
    }

    private IEnumerable<X509Certificate2> EnumerateAllCertificates()
    {
        yield return ServerCertificate;
        foreach (var intermediate in _serverIntermediates.Cast<X509Certificate2>())
            yield return intermediate;
        foreach (var authority in ClientCertificateAuthorities.Cast<X509Certificate2>())
            yield return authority;
    }

    private string ComputeIdentitySha256()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendCertificate(hash, 1, ServerCertificate);
        foreach (var intermediate in _serverIntermediates.Cast<X509Certificate2>())
            AppendCertificate(hash, 2, intermediate);
        foreach (var authority in ClientCertificateAuthorities.Cast<X509Certificate2>())
            AppendCertificate(hash, 3, authority);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void AppendCertificate(
        IncrementalHash hash,
        byte domain,
        X509Certificate2 certificate)
    {
        Span<byte> header = stackalloc byte[5];
        header[0] = domain;
        BinaryPrimitives.WriteInt32BigEndian(header[1..], certificate.RawDataMemory.Length);
        hash.AppendData(header);
        hash.AppendData(certificate.RawDataMemory.Span);
    }

    private static X509Certificate2 LoadServerCertificate(
        X509Certificate2 certificate,
        ReadOnlySpan<char> privateKeyPem)
    {
        using var withPrivateKey = X509Certificate2.CreateFromPem(
            certificate.ExportCertificatePem(),
            privateKeyPem);
        var pkcs12 = withPrivateKey.Export(X509ContentType.Pkcs12);
        try
        {
            return X509CertificateLoader.LoadPkcs12(
                pkcs12,
                string.Empty,
                OperatingSystem.IsWindows()
                    ? X509KeyStorageFlags.DefaultKeySet
                    : X509KeyStorageFlags.EphemeralKeySet,
                loaderLimits: null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs12);
        }
    }

    private static void ValidateClientCertificateAuthorities(
        X509Certificate2Collection authorities,
        DateTimeOffset now)
    {
        foreach (var authority in authorities.Cast<X509Certificate2>())
        {
            if (authority.HasPrivateKey ||
                !IsCurrentlyValid(authority, now) ||
                !IsCertificateAuthority(authority) ||
                !HasCertificateSigningUsage(authority) ||
                !HasStrongPublicKey(authority) ||
                !IsSelfSignedTrustAnchor(authority, now))
            {
                throw new InvalidOperationException(
                    "Every operator client trust anchor must be a currently valid self-signed CA without a private key.");
            }
        }
    }

    private static void ValidateServerCertificate(
        X509Certificate2 certificate,
        IEnumerable<X509Certificate2> intermediates,
        string requiredDnsName,
        DateTimeOffset now)
    {
        var intermediateCollection = new X509Certificate2Collection();
        intermediateCollection.AddRange(intermediates.ToArray());
        if (!certificate.HasPrivateKey ||
            !IsCurrentlyValid(certificate, now) ||
            IsCertificateAuthority(certificate) ||
            !HasSingleEnhancedKeyUsage(certificate, ServerAuthenticationOid) ||
            !HasDigitalSignatureUsage(certificate) ||
            !HasStrongPublicKey(certificate) ||
            !HasRequiredDnsSubjectAlternativeName(certificate, requiredDnsName))
        {
            throw new InvalidOperationException(
                "The operator server certificate does not satisfy the leaf certificate policy.");
        }

        foreach (var intermediate in intermediateCollection.Cast<X509Certificate2>())
        {
            if (!IsCurrentlyValid(intermediate, now) ||
                !IsCertificateAuthority(intermediate) ||
                !HasCertificateSigningUsage(intermediate) ||
                !HasStrongPublicKey(intermediate))
            {
                throw new InvalidOperationException(
                    "The operator server certificate chain contains an invalid intermediate CA.");
            }
        }

        ValidateSuppliedServerChain(certificate, intermediateCollection, now);
    }

    private static void ValidateSuppliedServerChain(
        X509Certificate2 certificate,
        X509Certificate2Collection intermediates,
        DateTimeOffset now) =>
        AgentTlsPresentationChainPolicy.Validate(
            certificate, intermediates, now, ServerAuthenticationOid, "operator supplied server");

    private static void ConfigureCustomTrustChain(
        X509Chain chain,
        X509Certificate2Collection authorities,
        string applicationPolicyOid,
        X509Chain? peerChain,
        DateTimeOffset now)
    {
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(authorities);
        chain.ChainPolicy.ExtraStore.AddRange(authorities);
        if (peerChain is not null)
        {
            for (var index = 1; index < peerChain.ChainElements.Count; index++)
                chain.ChainPolicy.ExtraStore.Add(peerChain.ChainElements[index].Certificate);
        }

        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(applicationPolicyOid));
    }

    private static bool IsSelfSignedTrustAnchor(X509Certificate2 certificate, DateTimeOffset now)
    {
        if (!certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData))
            return false;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(certificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        return chain.Build(certificate) && chain.ChainElements.Count == 1;
    }

    private static bool HasRequiredDnsSubjectAlternativeName(
        X509Certificate2 certificate,
        string requiredDnsName)
    {
        var extensions = certificate.Extensions
            .Where(extension => extension.Oid?.Value == "2.5.29.17")
            .ToArray();
        if (extensions.Length != 1)
            return false;

        try
        {
            var subjectAlternativeName = new X509SubjectAlternativeNameExtension(
                extensions[0].RawData,
                extensions[0].Critical);
            return subjectAlternativeName.EnumerateDnsNames().Any(name =>
                string.Equals(name, requiredDnsName, StringComparison.OrdinalIgnoreCase));
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool HasSingleEnhancedKeyUsage(
        X509Certificate2 certificate,
        string requiredOid)
    {
        var extensions = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().ToArray();
        return extensions.Length == 1 &&
               extensions[0].EnhancedKeyUsages.Cast<Oid>().Any(oid =>
                   string.Equals(oid.Value, requiredOid, StringComparison.Ordinal));
    }

    private static bool IsCertificateAuthority(X509Certificate2 certificate)
    {
        var extensions = certificate.Extensions.OfType<X509BasicConstraintsExtension>().ToArray();
        return extensions.Length == 1 && extensions[0].CertificateAuthority;
    }

    private static bool HasCertificateSigningUsage(X509Certificate2 certificate)
    {
        var extensions = certificate.Extensions.OfType<X509KeyUsageExtension>().ToArray();
        return extensions.Length == 1 &&
               (extensions[0].KeyUsages & X509KeyUsageFlags.KeyCertSign) != 0;
    }

    private static bool HasDigitalSignatureUsage(X509Certificate2 certificate)
    {
        var extensions = certificate.Extensions.OfType<X509KeyUsageExtension>().ToArray();
        return extensions.Length == 1 &&
               (extensions[0].KeyUsages & X509KeyUsageFlags.DigitalSignature) != 0;
    }

    private static bool HasStrongPublicKey(X509Certificate2 certificate)
    {
        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is not null)
            return rsa.KeySize >= 2_048;

        using var ecdsa = certificate.GetECDsaPublicKey();
        return ecdsa is not null && ecdsa.KeySize >= 256;
    }

    private static bool IsCurrentlyValid(X509Certificate2 certificate, DateTimeOffset now) =>
        certificate.NotBefore.ToUniversalTime() <= now.UtcDateTime &&
        certificate.NotAfter.ToUniversalTime() > now.UtcDateTime;

    private static bool ContainsCertificate(
        IEnumerable<X509Certificate2> certificates,
        X509Certificate2 expected)
    {
        foreach (var certificate in certificates)
        {
            if (CryptographicOperations.FixedTimeEquals(
                    certificate.RawDataMemory.Span,
                    expected.RawDataMemory.Span))
            {
                return true;
            }
        }

        return false;
    }

    private static void DisposeCertificates(X509Certificate2Collection? certificates)
    {
        if (certificates is null)
            return;

        foreach (var certificate in certificates.Cast<X509Certificate2>())
            certificate.Dispose();
    }
}
