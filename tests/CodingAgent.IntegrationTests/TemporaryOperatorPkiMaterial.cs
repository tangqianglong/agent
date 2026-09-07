using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

public enum OperatorServerCertificateProfile
{
    Valid,
    Expired,
    WrongExtendedKeyUsage,
    MissingDigitalSignature
}

public enum OperatorClientAuthorityProfile
{
    Valid,
    NonCertificateAuthority,
    MissingCertificateSigningUsage
}

internal enum OperatorClientCertificateProfile
{
    Valid,
    Expired,
    WrongExtendedKeyUsage,
    MissingDigitalSignature
}

internal sealed class TemporaryOperatorPkiMaterial : IDisposable
{
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";
    private readonly X509Certificate2[] _certificates;

    private TemporaryOperatorPkiMaterial(
        string directoryPath,
        string serverCertificatePath,
        string serverPrivateKeyPath,
        string clientCertificateAuthorityPath,
        string materialGenerationPath,
        X509Certificate2 serverRootCertificate,
        X509Certificate2 serverCertificate,
        X509Certificate2 trustedClientCertificate,
        X509Certificate2 untrustedClientCertificate,
        X509Certificate2 expiredClientCertificate,
        X509Certificate2 wrongEkuClientCertificate,
        X509Certificate2 missingDigitalSignatureClientCertificate)
    {
        DirectoryPath = directoryPath;
        ServerCertificatePath = serverCertificatePath;
        ServerPrivateKeyPath = serverPrivateKeyPath;
        ClientCertificateAuthorityPath = clientCertificateAuthorityPath;
        MaterialGenerationPath = materialGenerationPath;
        ServerRootCertificate = serverRootCertificate;
        ServerCertificate = serverCertificate;
        TrustedClientCertificate = trustedClientCertificate;
        UntrustedClientCertificate = untrustedClientCertificate;
        ExpiredClientCertificate = expiredClientCertificate;
        WrongEkuClientCertificate = wrongEkuClientCertificate;
        MissingDigitalSignatureClientCertificate = missingDigitalSignatureClientCertificate;
        _certificates =
        [
            serverRootCertificate,
            serverCertificate,
            trustedClientCertificate,
            untrustedClientCertificate,
            expiredClientCertificate,
            wrongEkuClientCertificate,
            missingDigitalSignatureClientCertificate
        ];
    }

    public string DirectoryPath { get; }
    public string ServerCertificatePath { get; }
    public string ServerPrivateKeyPath { get; }
    public string ClientCertificateAuthorityPath { get; }
    public string MaterialGenerationPath { get; }
    public X509Certificate2 ServerRootCertificate { get; }
    public X509Certificate2 ServerCertificate { get; }
    public X509Certificate2 TrustedClientCertificate { get; }
    public X509Certificate2 UntrustedClientCertificate { get; }
    public X509Certificate2 ExpiredClientCertificate { get; }
    public X509Certificate2 WrongEkuClientCertificate { get; }
    public X509Certificate2 MissingDigitalSignatureClientCertificate { get; }

    public static TemporaryOperatorPkiMaterial Create(
        OperatorServerCertificateProfile serverProfile = OperatorServerCertificateProfile.Valid,
        OperatorClientAuthorityProfile clientAuthorityProfile = OperatorClientAuthorityProfile.Valid,
        DateTimeOffset? referenceNow = null)
    {
        var now = referenceNow ?? DateTimeOffset.UtcNow;
        var directory = Directory.CreateTempSubdirectory("coding-agent-operator-mtls-");
        var serverCertificatePath = Path.Combine(directory.FullName, "cert.pem");
        var serverPrivateKeyPath = Path.Combine(directory.FullName, "key.pem");
        var clientCertificateAuthorityPath = Path.Combine(directory.FullName, "ca.pem");
        var materialGenerationPath = Path.Combine(directory.FullName, "generation");

        X509Certificate2? serverRoot = null;
        X509Certificate2? serverCertificate = null;
        X509Certificate2? clientRoot = null;
        X509Certificate2? untrustedClientRoot = null;
        X509Certificate2? trustedClient = null;
        X509Certificate2? untrustedClient = null;
        X509Certificate2? expiredClient = null;
        X509Certificate2? wrongEkuClient = null;
        X509Certificate2? missingDigitalSignatureClient = null;
        try
        {
            serverRoot = CreateAuthority("CN=Coding Agent Operator Server Test Root", now);
            var issuedServer = IssueServerCertificate(serverRoot, serverProfile, now);
            serverCertificate = issuedServer.Certificate;

            clientRoot = CreateAuthority(
                "CN=Coding Agent Operator Client Test Root",
                now,
                isCertificateAuthority: clientAuthorityProfile !=
                                        OperatorClientAuthorityProfile.NonCertificateAuthority,
                includeCertificateSigningUsage: clientAuthorityProfile !=
                                                OperatorClientAuthorityProfile.MissingCertificateSigningUsage);
            untrustedClientRoot = CreateAuthority(
                "CN=Coding Agent Operator Untrusted Client Test Root",
                now);
            var clientIssuer = clientAuthorityProfile == OperatorClientAuthorityProfile.Valid
                ? clientRoot
                : untrustedClientRoot;
            trustedClient = IssueClientCertificate(
                clientIssuer,
                "CN=trusted-operator-client",
                OperatorClientCertificateProfile.Valid,
                now);
            untrustedClient = IssueClientCertificate(
                untrustedClientRoot,
                "CN=untrusted-operator-client",
                OperatorClientCertificateProfile.Valid,
                now);
            expiredClient = IssueClientCertificate(
                clientIssuer,
                "CN=expired-operator-client",
                OperatorClientCertificateProfile.Expired,
                now);
            wrongEkuClient = IssueClientCertificate(
                clientIssuer,
                "CN=wrong-eku-operator-client",
                OperatorClientCertificateProfile.WrongExtendedKeyUsage,
                now);
            missingDigitalSignatureClient = IssueClientCertificate(
                clientIssuer,
                "CN=missing-digital-signature-operator-client",
                OperatorClientCertificateProfile.MissingDigitalSignature,
                now);

            WriteUtf8File(serverCertificatePath, serverCertificate.ExportCertificatePem());
            WriteUtf8File(serverPrivateKeyPath, issuedServer.PrivateKeyPem);
            WriteUtf8File(clientCertificateAuthorityPath, clientRoot.ExportCertificatePem());
            WriteGeneration(materialGenerationPath);

            var material = new TemporaryOperatorPkiMaterial(
                directory.FullName,
                serverCertificatePath,
                serverPrivateKeyPath,
                clientCertificateAuthorityPath,
                materialGenerationPath,
                ClonePublicCertificate(serverRoot),
                CloneCertificateWithPrivateKey(serverCertificate),
                CloneCertificateWithPrivateKey(trustedClient),
                CloneCertificateWithPrivateKey(untrustedClient),
                CloneCertificateWithPrivateKey(expiredClient),
                CloneCertificateWithPrivateKey(wrongEkuClient),
                CloneCertificateWithPrivateKey(missingDigitalSignatureClient));
            return material;
        }
        catch
        {
            try
            {
                Directory.Delete(directory.FullName, recursive: true);
            }
            catch (IOException)
            {
                // Preserve the certificate-generation failure.
            }
            catch (UnauthorizedAccessException)
            {
                // Preserve the certificate-generation failure.
            }

            throw;
        }
        finally
        {
            serverRoot?.Dispose();
            serverCertificate?.Dispose();
            clientRoot?.Dispose();
            untrustedClientRoot?.Dispose();
            trustedClient?.Dispose();
            untrustedClient?.Dispose();
            expiredClient?.Dispose();
            wrongEkuClient?.Dispose();
            missingDigitalSignatureClient?.Dispose();
        }
    }

    public AgentOperatorListenerOptions CreateOptions(int publicPort, int operatorPort) => new()
    {
        Enabled = true,
        PublicPort = publicPort,
        Port = operatorPort,
        ServerCertificatePath = ServerCertificatePath,
        ServerPrivateKeyPath = ServerPrivateKeyPath,
        ClientCertificateAuthorityPath = ClientCertificateAuthorityPath,
        MaterialGenerationPath = MaterialGenerationPath,
        ServerCertificateDnsName = AgentOperatorListenerOptions.ProductionServerCertificateDnsName
    };

    public void ReplaceServerPrivateKeyWithUnrelatedKey()
    {
        using var unrelatedKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        WriteUtf8File(ServerPrivateKeyPath, unrelatedKey.ExportPkcs8PrivateKeyPem());
        WriteGeneration(MaterialGenerationPath);
    }

    public void PublishFrom(TemporaryOperatorPkiMaterial source)
    {
        ArgumentNullException.ThrowIfNull(source);
        File.Copy(source.ServerCertificatePath, ServerCertificatePath, overwrite: true);
        File.Copy(source.ServerPrivateKeyPath, ServerPrivateKeyPath, overwrite: true);
        File.Copy(source.ClientCertificateAuthorityPath, ClientCertificateAuthorityPath, overwrite: true);
        WriteGeneration(MaterialGenerationPath);
    }

    public void PublishMalformedPrivateKey()
    {
        WriteUtf8File(ServerPrivateKeyPath, "not-a-private-key");
        WriteGeneration(MaterialGenerationPath);
    }

    public void ChangeGenerationOnly() => WriteGeneration(MaterialGenerationPath);

    public void Dispose()
    {
        foreach (var certificate in _certificates)
            certificate.Dispose();

        try
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup must not mask the test result.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup must not mask the test result.
        }
    }

    private static X509Certificate2 CreateAuthority(
        string subject,
        DateTimeOffset now,
        bool isCertificateAuthority = true,
        bool includeCertificateSigningUsage = true)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            isCertificateAuthority,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            includeCertificateSigningUsage
                ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign
                : X509KeyUsageFlags.DigitalSignature,
            critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var certificate = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(30));
        return CloneCertificateWithPrivateKey(certificate);
    }

    private static IssuedServerCertificate IssueServerCertificate(
        X509Certificate2 issuer,
        OperatorServerCertificateProfile profile,
        DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(
            $"CN={AgentOperatorListenerOptions.ProductionServerCertificateDnsName}",
            key,
            HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            profile == OperatorServerCertificateProfile.MissingDigitalSignature
                ? X509KeyUsageFlags.KeyCertSign
                : X509KeyUsageFlags.DigitalSignature,
            critical: true));
        var enhancedKeyUsages = new OidCollection
        {
            new(profile == OperatorServerCertificateProfile.WrongExtendedKeyUsage
                ? ClientAuthenticationOid
                : ServerAuthenticationOid)
        };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(enhancedKeyUsages, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(AgentOperatorListenerOptions.ProductionServerCertificateDnsName);
        request.CertificateExtensions.Add(names.Build(critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var notBefore = profile == OperatorServerCertificateProfile.Expired
            ? now.AddDays(-2)
            : now.AddHours(-1);
        var notAfter = profile == OperatorServerCertificateProfile.Expired
            ? now.AddDays(-1)
            : now.AddDays(2);
        using var publicCertificate = request.Create(
            issuer,
            notBefore,
            notAfter,
            RandomNumberGenerator.GetBytes(16));
        using var certificateWithKey = publicCertificate.CopyWithPrivateKey(key);
        return new IssuedServerCertificate(
            CloneCertificateWithPrivateKey(certificateWithKey),
            key.ExportPkcs8PrivateKeyPem());
    }

    private static X509Certificate2 IssueClientCertificate(
        X509Certificate2 issuer,
        string subject,
        OperatorClientCertificateProfile profile,
        DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            profile == OperatorClientCertificateProfile.MissingDigitalSignature
                ? X509KeyUsageFlags.KeyCertSign
                : X509KeyUsageFlags.DigitalSignature,
            critical: true));
        var enhancedKeyUsages = new OidCollection
        {
            new(profile == OperatorClientCertificateProfile.WrongExtendedKeyUsage
                ? ServerAuthenticationOid
                : ClientAuthenticationOid)
        };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(enhancedKeyUsages, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var notBefore = profile == OperatorClientCertificateProfile.Expired
            ? now.AddDays(-2)
            : now.AddHours(-1);
        var notAfter = profile == OperatorClientCertificateProfile.Expired
            ? now.AddDays(-1)
            : now.AddDays(2);
        using var publicCertificate = request.Create(
            issuer,
            notBefore,
            notAfter,
            RandomNumberGenerator.GetBytes(16));
        using var certificateWithKey = publicCertificate.CopyWithPrivateKey(key);
        return CloneCertificateWithPrivateKey(certificateWithKey);
    }

    private static X509Certificate2 ClonePublicCertificate(X509Certificate2 certificate) =>
        X509CertificateLoader.LoadCertificate(certificate.RawDataMemory.Span);

    private static X509Certificate2 CloneCertificateWithPrivateKey(X509Certificate2 certificate)
    {
        var pkcs12 = certificate.Export(X509ContentType.Pkcs12);
        try
        {
            return X509CertificateLoader.LoadPkcs12(
                pkcs12,
                password: null,
                OperatingSystem.IsWindows()
                    ? X509KeyStorageFlags.DefaultKeySet | X509KeyStorageFlags.Exportable
                    : X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs12);
        }
    }

    private static void WriteGeneration(string path) =>
        WriteUtf8File(
            path,
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());

    private static void WriteUtf8File(string path, string content)
    {
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        if (!normalized.EndsWith('\n'))
            normalized += "\n";
        File.WriteAllText(path, normalized, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private sealed record IssuedServerCertificate(
        X509Certificate2 Certificate,
        string PrivateKeyPem);
}
