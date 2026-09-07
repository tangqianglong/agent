using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CodingAgent.Application.Configuration;

namespace CodingAgent.Infrastructure.Execution;

internal enum DockerDaemonTlsPeerIdentityProbeStatus
{
    Verified,
    VerificationFailed,
    Unavailable,
    TimedOut,
    InvalidConfiguration
}

/// <summary>
/// Intentionally returns only low-cardinality status. Certificate, endpoint, digest, subject and
/// transport diagnostics must never cross this boundary.
/// </summary>
internal sealed record DockerDaemonTlsPeerIdentityProbeResult(
    DockerDaemonTlsPeerIdentityProbeStatus Status);

internal interface IDockerDaemonTlsPeerIdentityProbe
{
    Task<DockerDaemonTlsPeerIdentityProbeResult> ProbeAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Establishes a bounded, independently authenticated TLS connection to the configured Docker
/// endpoint before any Docker CLI process is launched. The probe preserves DNS/SAN verification,
/// builds the server chain only against the immutable configured CA snapshot, requires serverAuth,
/// and constant-time compares both the leaf DER and public-key SPKI pins.
/// </summary>
internal sealed class DockerDaemonTlsPeerIdentityProbe : IDockerDaemonTlsPeerIdentityProbe
{
    private readonly AgentExecutionOptions _options;
    private readonly IDockerClientTlsMaterialIdentityProvider _tlsMaterialIdentityProvider;
    private readonly TimeProvider _timeProvider;

    public DockerDaemonTlsPeerIdentityProbe(
        AgentExecutionOptions options,
        IDockerClientTlsMaterialIdentityProvider tlsMaterialIdentityProvider,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _tlsMaterialIdentityProvider = tlsMaterialIdentityProvider ??
                                      throw new ArgumentNullException(nameof(tlsMaterialIdentityProvider));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<DockerDaemonTlsPeerIdentityProbeResult> ProbeAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_options.DockerProbeTimeoutSeconds is < 1 or > 60 ||
            !_options.HasValidPinnedExplicitDockerClientProfile() ||
            !TryParseEndpoint(_options.DockerHost, out var host, out var port))
        {
            return Result(DockerDaemonTlsPeerIdentityProbeStatus.InvalidConfiguration);
        }

        DockerClientTlsMaterialSnapshot snapshot;
        try
        {
            snapshot = _tlsMaterialIdentityProvider.ResolveSnapshotAndVerify();
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or IOException or
            UnauthorizedAccessException or NotSupportedException or CryptographicException)
        {
            return Result(DockerDaemonTlsPeerIdentityProbeStatus.InvalidConfiguration);
        }

        var expectedLeaf = Convert.FromHexString(_options.DockerExpectedServerLeafCertificateSha256);
        var expectedSpki = Convert.FromHexString(_options.DockerExpectedServerPublicKeySpkiSha256);
        var caCertificates = new X509Certificate2Collection();
        var clientCertificates = new X509Certificate2Collection();
        X509Certificate2? clientLeaf = null;
        try
        {
            caCertificates.ImportFromPemFile(snapshot.CaCertificatePath);
            clientCertificates.ImportFromPemFile(snapshot.ClientCertificatePath);
            clientLeaf = LoadSslClientCertificate(
                snapshot.ClientCertificatePath,
                snapshot.ClientKeyPath);
            if (caCertificates.Count is < 1 or > DockerClientTlsMaterialIdentityProvider.MaximumCaCertificates ||
                clientCertificates.Count is < 1 or > DockerClientTlsMaterialIdentityProvider.MaximumClientCertificates ||
                !CryptographicOperations.FixedTimeEquals(
                    clientCertificates[0].RawDataMemory.Span,
                    clientLeaf.RawDataMemory.Span))
            {
                return Result(DockerDaemonTlsPeerIdentityProbeStatus.InvalidConfiguration);
            }

            var additionalClientCertificates = new X509Certificate2Collection();
            for (var index = 1; index < clientCertificates.Count; index++)
            {
                if (!ContainsCertificate(caCertificates, clientCertificates[index]))
                    additionalClientCertificates.Add(clientCertificates[index]);
            }
            var clientContext = SslStreamCertificateContext.Create(
                clientLeaf,
                additionalClientCertificates,
                offline: true);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(TimeSpan.FromSeconds(_options.DockerProbeTimeoutSeconds));
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeoutSource.Token).ConfigureAwait(false);
            using var tls = new SslStream(
                client.GetStream(),
                leaveInnerStreamOpen: false,
                (_, certificate, peerChain, policyErrors) => ValidateServerCertificate(
                    certificate,
                    peerChain,
                    policyErrors,
                    caCertificates,
                    expectedLeaf,
                    expectedSpki));
            var authenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                ClientCertificateContext = clientContext,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false
            };
            await tls.AuthenticateAsClientAsync(authenticationOptions, timeoutSource.Token)
                .ConfigureAwait(false);
            return Result(DockerDaemonTlsPeerIdentityProbeStatus.Verified);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Result(DockerDaemonTlsPeerIdentityProbeStatus.TimedOut);
        }
        catch (AuthenticationException)
        {
            return Result(DockerDaemonTlsPeerIdentityProbeStatus.VerificationFailed);
        }
        catch (Exception exception) when (
            exception is SocketException or IOException or ObjectDisposedException)
        {
            return Result(DockerDaemonTlsPeerIdentityProbeStatus.Unavailable);
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or NotSupportedException or
            CryptographicException)
        {
            return Result(DockerDaemonTlsPeerIdentityProbeStatus.InvalidConfiguration);
        }
        finally
        {
            clientLeaf?.Dispose();
            DisposeCertificates(clientCertificates);
            DisposeCertificates(caCertificates);
            CryptographicOperations.ZeroMemory(expectedLeaf);
            CryptographicOperations.ZeroMemory(expectedSpki);
        }
    }

    private bool ValidateServerCertificate(
        X509Certificate? certificate,
        X509Chain? peerChain,
        SslPolicyErrors policyErrors,
        X509Certificate2Collection caCertificates,
        ReadOnlySpan<byte> expectedLeaf,
        ReadOnlySpan<byte> expectedSpki)
    {
        if (certificate is null ||
            (policyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
        {
            return false;
        }

        try
        {
            using var serverCertificate = new X509Certificate2(certificate);
            if (!HasServerAuthenticationUsage(serverCertificate))
                return false;

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(caCertificates);
            if (peerChain is not null)
            {
                for (var index = 1; index < peerChain.ChainElements.Count; index++)
                    chain.ChainPolicy.ExtraStore.Add(peerChain.ChainElements[index].Certificate);
            }
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.VerificationTime = _timeProvider.GetUtcNow().UtcDateTime;
            chain.ChainPolicy.ApplicationPolicy.Add(
                new Oid(DockerClientTlsMaterialIdentityProvider.ServerAuthenticationOid));
            if (!chain.Build(serverCertificate))
                return false;

            Span<byte> leaf = stackalloc byte[SHA256.HashSizeInBytes];
            Span<byte> spki = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(serverCertificate.RawDataMemory.Span, leaf);
            SHA256.HashData(serverCertificate.PublicKey.ExportSubjectPublicKeyInfo(), spki);
            return CryptographicOperations.FixedTimeEquals(leaf, expectedLeaf) &&
                   CryptographicOperations.FixedTimeEquals(spki, expectedSpki);
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or CryptographicException)
        {
            return false;
        }
    }

    private static bool HasServerAuthenticationUsage(X509Certificate2 certificate)
    {
        X509EnhancedKeyUsageExtension? usage = null;
        X509BasicConstraintsExtension? constraints = null;
        foreach (var extension in certificate.Extensions)
        {
            if (extension is X509EnhancedKeyUsageExtension currentUsage)
            {
                if (usage is not null)
                    return false;
                usage = currentUsage;
            }
            else if (extension is X509BasicConstraintsExtension currentConstraints)
            {
                if (constraints is not null)
                    return false;
                constraints = currentConstraints;
            }
        }

        if (usage is null || constraints?.CertificateAuthority == true)
            return false;
        return usage.EnhancedKeyUsages
            .Cast<Oid>()
            .Any(oid => string.Equals(
                oid.Value,
                DockerClientTlsMaterialIdentityProvider.ServerAuthenticationOid,
                StringComparison.Ordinal));
    }

    private static bool TryParseEndpoint(string value, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (!AgentExecutionOptions.IsCanonicalDockerTcpHost(value))
            return false;
        var authority = value[6..];
        var separator = authority.LastIndexOf(':');
        host = authority[..separator];
        return int.TryParse(
            authority[(separator + 1)..],
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out port);
    }



    private static X509Certificate2 LoadSslClientCertificate(
        string certificatePath,
        string keyPath)
    {
        var certificate = X509Certificate2.CreateFromPemFile(certificatePath, keyPath);
        if (!OperatingSystem.IsWindows())
            return certificate;

        try
        {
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
        finally
        {
            certificate.Dispose();
        }
    }

    private static bool ContainsCertificate(
        X509Certificate2Collection certificates,
        X509Certificate2 candidate)
    {
        foreach (var certificate in certificates)
        {
            if (CryptographicOperations.FixedTimeEquals(
                    certificate.RawDataMemory.Span,
                    candidate.RawDataMemory.Span))
            {
                return true;
            }
        }
        return false;
    }

    private static void DisposeCertificates(X509Certificate2Collection certificates)
    {
        foreach (var certificate in certificates)
            certificate.Dispose();
    }

    private static DockerDaemonTlsPeerIdentityProbeResult Result(
        DockerDaemonTlsPeerIdentityProbeStatus status) => new(status);
}
