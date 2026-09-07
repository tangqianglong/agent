using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace CodingAgent.Api.Configuration;

internal sealed record AgentOtlpTlsMaterialPaths(
    string CaCertificatePath,
    string ClientCertificatePath,
    string ClientKeyPath);

internal sealed class AgentOtlpTlsMaterialRuntimeState
{
    public static readonly TimeSpan ExpirationWarningHorizon = TimeSpan.FromMinutes(15);

    private readonly object _sync = new();
    private AgentOtlpTlsMaterialSnapshot? _baseline;
    private int _transportExpirationObserved;

    public AgentOtlpTlsMaterialRuntimeState(
        bool observabilityEnabled,
        AgentOtlpExporterOptions configured)
    {
        ArgumentNullException.ThrowIfNull(configured);

        MonitoringEnabled = observabilityEnabled &&
                            configured.Enabled &&
                            AgentOtlpTlsMaterial.GetConfiguredPathCount(configured) ==
                            AgentOtlpTlsMaterial.RequiredPathCount;
        if (MonitoringEnabled)
        {
            Paths = new AgentOtlpTlsMaterialPaths(
                configured.TlsCaCertificatePath,
                configured.TlsClientCertificatePath,
                configured.TlsClientKeyPath);
        }
    }

    public bool MonitoringEnabled { get; }

    internal AgentOtlpTlsMaterialPaths? Paths { get; }

    internal bool HasObservedTransportExpiration => Volatile.Read(ref _transportExpirationObserved) != 0;

    // Report actual lease rejection only. Neither probes nor snapshot registration clear
    // this instance-scoped signal; a disposed/retired exporter cannot recover by rollback.
    internal void ObserveTransportExpiration() => Interlocked.Exchange(ref _transportExpirationObserved, 1);

    internal void RegisterExporterSnapshot(AgentOtlpTlsMaterialSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!MonitoringEnabled)
            throw new InvalidOperationException("OTLP mutual TLS runtime monitoring is not enabled.");

        lock (_sync)
        {
            if (_baseline is null)
            {
                _baseline = snapshot;
                return;
            }

            if (!_baseline.HasSameIdentity(snapshot))
            {
                throw new InvalidOperationException(
                    "OTLP mutual TLS material changed between exporter transport initializations.");
            }
        }
    }

    internal bool TryGetBaseline(out AgentOtlpTlsMaterialSnapshot? snapshot)
    {
        lock (_sync)
        {
            snapshot = _baseline;
            return snapshot is not null;
        }
    }
}

internal sealed class AgentOtlpTlsMaterialSnapshot
{
    private static readonly byte[] FingerprintDomain =
        Encoding.ASCII.GetBytes("coding-agent/otlp-tls-material/v1\0");

    private readonly byte[][] _caCertificateDer;
    private readonly byte[][] _clientCertificateDer;
    private readonly byte[] _fingerprint;

    private AgentOtlpTlsMaterialSnapshot(
        byte[][] caCertificateDer,
        byte[][] clientCertificateDer,
        byte[] fingerprint,
        DateTimeOffset earliestNotAfterUtc)
    {
        _caCertificateDer = caCertificateDer;
        _clientCertificateDer = clientCertificateDer;
        _fingerprint = fingerprint;
        EarliestNotAfterUtc = earliestNotAfterUtc;
    }

    public DateTimeOffset EarliestNotAfterUtc { get; }

    public static AgentOtlpTlsMaterialSnapshot Create(
        X509Certificate2Collection caCertificates,
        X509Certificate2Collection clientCertificates)
    {
        ArgumentNullException.ThrowIfNull(caCertificates);
        ArgumentNullException.ThrowIfNull(clientCertificates);
        if (caCertificates.Count == 0 || clientCertificates.Count == 0)
            throw new InvalidOperationException("OTLP mutual TLS material snapshot requires both certificate bundles.");

        var caCertificateDer = caCertificates
            .Cast<X509Certificate2>()
            .Select(certificate => certificate.RawDataMemory.ToArray())
            .ToArray();
        var clientCertificateDer = clientCertificates
            .Cast<X509Certificate2>()
            .Select(certificate => certificate.RawDataMemory.ToArray())
            .ToArray();
        var fingerprint = ComputeFingerprint(caCertificateDer, clientCertificateDer);
        var earliestNotAfterUtc = caCertificates
            .Cast<X509Certificate2>()
            .Concat(clientCertificates.Cast<X509Certificate2>())
            .Select(certificate => new DateTimeOffset(certificate.NotAfter.ToUniversalTime()))
            .Min();

        return new AgentOtlpTlsMaterialSnapshot(
            caCertificateDer,
            clientCertificateDer,
            fingerprint,
            earliestNotAfterUtc);
    }

    public bool HasSameIdentity(AgentOtlpTlsMaterialSnapshot other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return CryptographicOperations.FixedTimeEquals(_fingerprint, other._fingerprint) &&
               CertificateBundlesEqual(_caCertificateDer, other._caCertificateDer) &&
               CertificateBundlesEqual(_clientCertificateDer, other._clientCertificateDer);
    }

    private static byte[] ComputeFingerprint(
        IReadOnlyList<byte[]> caCertificateDer,
        IReadOnlyList<byte[]> clientCertificateDer)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(FingerprintDomain);
        AppendBundle(hash, 1, caCertificateDer);
        AppendBundle(hash, 2, clientCertificateDer);
        return hash.GetHashAndReset();
    }

    private static void AppendBundle(
        IncrementalHash hash,
        byte bundleDomain,
        IReadOnlyList<byte[]> certificates)
    {
        Span<byte> integer = stackalloc byte[sizeof(int)];
        hash.AppendData([bundleDomain]);
        BinaryPrimitives.WriteInt32BigEndian(integer, certificates.Count);
        hash.AppendData(integer);
        foreach (var certificate in certificates)
        {
            BinaryPrimitives.WriteInt32BigEndian(integer, certificate.Length);
            hash.AppendData(integer);
            hash.AppendData(certificate);
        }
    }

    private static bool CertificateBundlesEqual(
        IReadOnlyList<byte[]> left,
        IReadOnlyList<byte[]> right)
    {
        if (left.Count != right.Count)
            return false;

        for (var index = 0; index < left.Count; index++)
        {
            if (!CryptographicOperations.FixedTimeEquals(left[index], right[index]))
                return false;
        }

        return true;
    }
}
