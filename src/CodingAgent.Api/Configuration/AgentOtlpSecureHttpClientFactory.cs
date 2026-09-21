using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace CodingAgent.Api.Configuration;

internal static class AgentOtlpSecureHttpClientFactory
{
    internal const int MaximumCaCertificateCount = 16;
    internal const int MaximumClientCertificateCount = 16;

    private static readonly TimeSpan MaximumConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2);
    private static readonly object WindowsCertificateContextCreationSync = new();

    public static Func<HttpClient> CreateFactory(AgentOtlpExporterOptions configured)
    {
        ArgumentNullException.ThrowIfNull(configured);
        return CreateFactory(
            configured,
            new AgentOtlpTlsMaterialRuntimeState(observabilityEnabled: true, configured),
            TimeProvider.System);
    }

    internal static Func<HttpClient> CreateFactory(
        AgentOtlpExporterOptions configured,
        AgentOtlpTlsMaterialRuntimeState runtimeState,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentNullException.ThrowIfNull(runtimeState);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var caCertificatePath = configured.TlsCaCertificatePath;
        var clientCertificatePath = configured.TlsClientCertificatePath;
        var clientKeyPath = configured.TlsClientKeyPath;
        var windowsTlsHelperNodePath = configured.WindowsTlsHelperNodePath;
        var windowsTlsHelperScriptPath = configured.WindowsTlsHelperScriptPath;
        var windowsTlsHelperScratchPath = configured.WindowsTlsHelperScratchPath;
        var timeout = TimeSpan.FromMilliseconds(configured.ExportTimeoutMilliseconds);
        return () => CreateClient(
            caCertificatePath,
            clientCertificatePath,
            clientKeyPath,
            windowsTlsHelperNodePath,
            windowsTlsHelperScriptPath,
            windowsTlsHelperScratchPath,
            timeout,
            runtimeState,
            timeProvider);
    }

    internal static AgentOtlpTlsMaterialSnapshot InspectMaterial(
        AgentOtlpTlsMaterialPaths paths,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(paths);
        using var material = LoadMaterial(
            paths.CaCertificatePath,
            paths.ClientCertificatePath,
            paths.ClientKeyPath,
            now);
        return material.Snapshot;
    }

    private static HttpClient CreateClient(
        string caCertificatePath,
        string clientCertificatePath,
        string clientKeyPath,
        string windowsTlsHelperNodePath,
        string windowsTlsHelperScriptPath,
        string windowsTlsHelperScratchPath,
        TimeSpan timeout,
        AgentOtlpTlsMaterialRuntimeState runtimeState,
        TimeProvider timeProvider)
    {
        LoadedOtlpTlsMaterial? material = null;
        HttpMessageHandler? transportHandler = null;

        try
        {
            var now = timeProvider.GetUtcNow();
            material = LoadMaterial(
                caCertificatePath,
                clientCertificatePath,
                clientKeyPath,
                now,
                retainTransportPem: OperatingSystem.IsWindows());

            SslStreamCertificateContext? clientCertificateContext = null;
            if (OperatingSystem.IsWindows())
            {
                transportHandler = new AgentOtlpNodeHttpHandler(
                    windowsTlsHelperNodePath,
                    windowsTlsHelperScriptPath,
                    windowsTlsHelperScratchPath,
                    material.CaPem,
                    material.ClientCertificatePem,
                    material.ClientKeyPem,
                    timeout);
            }
            else
            {
                var intermediates = new X509Certificate2Collection();
                // Presentation issuers and Collector trust are independent roles, even when the
                // same CA certificate is explicitly configured in both bundles.
                for (var index = 1; index < material.ClientCertificates.Count; index++)
                    intermediates.Add(material.ClientCertificates[index]);

                clientCertificateContext = SslStreamCertificateContext.Create(
                    material.ClientLeaf,
                    intermediates,
                    offline: true);
                var trustedCaCertificates = material.CaCertificates;
                transportHandler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    Credentials = null,
                    PreAuthenticate = false,
                    AutomaticDecompression = DecompressionMethods.None,
                    UseProxy = false,
                    Proxy = null,
                    ConnectTimeout = timeout < MaximumConnectTimeout ? timeout : MaximumConnectTimeout,
                    PooledConnectionLifetime = PooledConnectionLifetime,
                    PooledConnectionIdleTimeout = PooledConnectionIdleTimeout,
                    ResponseDrainTimeout = TimeSpan.FromSeconds(2),
                    MaxResponseDrainSize = 64 * 1024,
                    MaxResponseHeadersLength = 32,
                    EnableMultipleHttp2Connections = false,
                    SslOptions = new SslClientAuthenticationOptions
                    {
                        ClientCertificateContext = clientCertificateContext,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        AllowRenegotiation = false,
                        RemoteCertificateValidationCallback = (_, certificate, chain, policyErrors) =>
                            ValidateServerCertificate(
                                certificate,
                                chain,
                                policyErrors,
                                trustedCaCertificates)
                    }
                };
            }

            if (runtimeState.MonitoringEnabled)
                runtimeState.RegisterExporterSnapshot(material.Snapshot);

            var leaseHandler = new CertificateLeaseHandler(transportHandler, material, clientCertificateContext, timeProvider, runtimeState);
            transportHandler = null;
            material = null;
            return new HttpClient(leaseHandler, disposeHandler: true)
            {
                Timeout = timeout
            };
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or CryptographicException or
            ArgumentException or InvalidOperationException or NotSupportedException)
        {
            transportHandler?.Dispose();
            material?.Dispose();
            throw new InvalidOperationException(
                "Failed to initialize the configured OTLP mutual TLS transport.");
        }
    }


    private static LoadedOtlpTlsMaterial LoadMaterial(
        string caCertificatePath,
        string clientCertificatePath,
        string clientKeyPath,
        DateTimeOffset now,
        bool retainTransportPem = false)
    {
        X509Certificate2Collection? caCertificates = null;
        X509Certificate2Collection? clientCertificates = null;
        X509Certificate2? clientLeaf = null;
        byte[]? caCertificatePemBytes = null;
        byte[]? clientCertificatePemBytes = null;
        byte[]? clientKeyPemBytes = null;

        try
        {
            caCertificatePemBytes = AgentOtlpTlsMaterialFileReader.ReadStableBytes(
                caCertificatePath,
                AgentOtlpTlsMaterial.MaximumCertificateFileBytes,
                pinned: false);
            var caCertificatePem = new UTF8Encoding(false, true).GetString(caCertificatePemBytes);
            caCertificates = LoadCertificateBundle(
                caCertificatePem,
                MaximumCaCertificateCount,
                "CA");

            clientCertificatePemBytes = AgentOtlpTlsMaterialFileReader.ReadStableBytes(
                clientCertificatePath,
                AgentOtlpTlsMaterial.MaximumCertificateFileBytes,
                pinned: false);
            var clientCertificatePem = new UTF8Encoding(false, true).GetString(clientCertificatePemBytes);
            clientCertificates = LoadCertificateBundle(
                clientCertificatePem,
                MaximumClientCertificateCount,
                "client");

            clientKeyPemBytes = AgentOtlpTlsMaterialFileReader.ReadStableBytes(
                clientKeyPath,
                AgentOtlpTlsMaterial.MaximumPrivateKeyFileBytes,
                pinned: true);
            var encoding = new UTF8Encoding(false, true);
            var clientKeyPem = GC.AllocateUninitializedArray<char>(
                encoding.GetCharCount(clientKeyPemBytes),
                pinned: true);
            try
            {
                if (encoding.GetChars(clientKeyPemBytes, clientKeyPem) != clientKeyPem.Length)
                    throw new InvalidOperationException("The configured OTLP TLS material could not be decoded.");
                ValidateSinglePrivateKeyPem(clientKeyPem);
                clientLeaf = LoadSslClientCertificate(clientCertificatePem, clientKeyPem);
            }
            finally
            {
                ClearSensitiveCharacters(clientKeyPem);
            }

            var semanticFailures = new List<string>();
            AgentOtlpTlsMaterial.ValidateCaCertificateBundleSemantics(
                caCertificates,
                semanticFailures,
                now);
            AgentOtlpTlsMaterial.ValidateClientCertificateBundleSemantics(
                clientLeaf,
                clientCertificates,
                semanticFailures,
                now);
            if (semanticFailures.Count > 0)
            {
                throw new InvalidOperationException(
                    "The configured OTLP TLS certificate material did not satisfy the required semantic policy.");
            }

            if (!retainTransportPem)
            {
                ClearBytes(ref caCertificatePemBytes);
                ClearBytes(ref clientCertificatePemBytes);
                ClearBytes(ref clientKeyPemBytes);
            }

            var snapshot = AgentOtlpTlsMaterialSnapshot.Create(caCertificates, clientCertificates);
            var loaded = new LoadedOtlpTlsMaterial(
                caCertificates,
                clientCertificates,
                clientLeaf,
                snapshot,
                caCertificatePemBytes,
                clientCertificatePemBytes,
                clientKeyPemBytes);
            caCertificates = null;
            clientCertificates = null;
            clientLeaf = null;
            caCertificatePemBytes = null;
            clientCertificatePemBytes = null;
            clientKeyPemBytes = null;
            return loaded;
        }
        catch
        {
            DisposeCertificates(caCertificates?.Cast<X509Certificate2>() ?? []);
            DisposeCertificates(clientCertificates?.Cast<X509Certificate2>() ?? []);
            clientLeaf?.Dispose();
            ClearBytes(ref caCertificatePemBytes);
            ClearBytes(ref clientCertificatePemBytes);
            ClearBytes(ref clientKeyPemBytes);
            throw;
        }
    }

    private static X509Certificate2 LoadSslClientCertificate(
        string certificatePem,
        ReadOnlySpan<char> keyPem)
    {
        var certificate = X509Certificate2.CreateFromPem(certificatePem.AsSpan(), keyPem);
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

    internal static X509Certificate2Collection LoadCertificateBundle(
        string pem,
        int maximumCount,
        string purpose)
    {
        var collection = new X509Certificate2Collection();
        try
        {
            var offset = 0;
            while (offset < pem.Length)
            {
                var remaining = pem.AsSpan(offset);
                if (!PemEncoding.TryFind(remaining, out var fields))
                {
                    if (!IsWhitespaceOnly(remaining))
                    {
                        throw new InvalidOperationException(
                            $"The OTLP {purpose} certificate bundle contains non-certificate data.");
                    }

                    break;
                }

                var location = fields.Location.GetOffsetAndLength(remaining.Length);
                if (!IsWhitespaceOnly(remaining[..location.Offset]) ||
                    !remaining[fields.Label].SequenceEqual("CERTIFICATE"))
                {
                    throw new InvalidOperationException(
                        $"The OTLP {purpose} certificate bundle contains non-certificate data.");
                }

                if (collection.Count >= maximumCount)
                {
                    throw new InvalidOperationException(
                        $"The OTLP {purpose} certificate bundle contains an invalid certificate count.");
                }

                collection.Add(X509Certificate2.CreateFromPem(remaining[fields.Location]));
                offset += location.Offset + location.Length;
            }

            if (collection.Count < 1)
            {
                throw new InvalidOperationException(
                    $"The OTLP {purpose} certificate bundle contains an invalid certificate count.");
            }

            for (var index = 0; index < collection.Count; index++)
            {
                for (var duplicateIndex = 0; duplicateIndex < index; duplicateIndex++)
                {
                    if (CryptographicOperations.FixedTimeEquals(
                            collection[index].RawDataMemory.Span,
                            collection[duplicateIndex].RawDataMemory.Span))
                    {
                        throw new InvalidOperationException(
                            $"The OTLP {purpose} certificate bundle contains a duplicate certificate.");
                    }
                }
            }

            return collection;
        }
        catch
        {
            DisposeCertificates(collection.Cast<X509Certificate2>());
            throw;
        }
    }

    internal static void ValidateSinglePrivateKeyPem(ReadOnlySpan<char> pem)
    {
        var remaining = pem;
        if (!PemEncoding.TryFind(remaining, out var fields))
            throw new InvalidOperationException("The OTLP client private key file is invalid.");

        var location = fields.Location.GetOffsetAndLength(remaining.Length);
        var label = remaining[fields.Label];
        if (!IsWhitespaceOnly(remaining[..location.Offset]) ||
            !IsSupportedPrivateKeyLabel(label) ||
            !IsWhitespaceOnly(remaining[(location.Offset + location.Length)..]))
        {
            throw new InvalidOperationException("The OTLP client private key file is invalid.");
        }
    }

    private static bool IsSupportedPrivateKeyLabel(ReadOnlySpan<char> label) =>
        label.SequenceEqual("PRIVATE KEY") ||
        label.SequenceEqual("RSA PRIVATE KEY") ||
        label.SequenceEqual("EC PRIVATE KEY");

    private static bool IsWhitespaceOnly(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (!char.IsWhiteSpace(character))
                return false;
        }

        return true;
    }

    internal static string ReadBoundedUtf8File(
        string path,
        int maximumBytes,
        Action<AgentOtlpTlsMaterialReadPhase>? observer = null)
    {
        var bytes = AgentOtlpTlsMaterialFileReader.ReadStableBytes(
            path,
            maximumBytes,
            pinned: false,
            observer);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static char[] ReadBoundedUtf8SecretFile(
        string path,
        int maximumBytes,
        Action<AgentOtlpTlsMaterialReadPhase>? observer = null)
    {
        var bytes = AgentOtlpTlsMaterialFileReader.ReadStableBytes(
            path,
            maximumBytes,
            pinned: true,
            observer);
        char[]? characters = null;
        try
        {
            var encoding = new UTF8Encoding(false, true);
            characters = GC.AllocateUninitializedArray<char>(encoding.GetCharCount(bytes), pinned: true);
            if (encoding.GetChars(bytes, characters) != characters.Length)
                throw new InvalidOperationException("The configured OTLP TLS material could not be decoded.");

            return characters;
        }
        catch
        {
            if (characters is not null)
                ClearSensitiveCharacters(characters);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static void ClearSensitiveCharacters(char[] characters)
    {
        ArgumentNullException.ThrowIfNull(characters);
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(characters.AsSpan()));
    }

    private static bool ValidateServerCertificate(
        X509Certificate? certificate,
        X509Chain? peerChain,
        SslPolicyErrors policyErrors,
        X509Certificate2Collection caCertificates)
    {
        if (certificate is null ||
            (policyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
        {
            return false;
        }

        try
        {
            using var serverCertificate = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(caCertificates);
            chain.ChainPolicy.ExtraStore.AddRange(caCertificates);
            if (peerChain is not null)
            {
                for (var index = 1; index < peerChain.ChainElements.Count; index++)
                    chain.ChainPolicy.ExtraStore.Add(peerChain.ChainElements[index].Certificate);
            }

            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            if (!chain.Build(serverCertificate) || chain.ChainElements.Count < 2)
                return false;

            // Check the selected leaf, all intermediates and the exact trust anchor, not just configured PEMs.
            foreach (var element in chain.ChainElements)
            {
                if (!AgentOtlpTlsMaterial.HasStrongPublicKey(element.Certificate) ||
                    !AgentOtlpCertificateSignaturePolicy.IsSupported(element.Certificate))
                    return false;
            }

            return ContainsCertificate(caCertificates, chain.ChainElements[^1].Certificate);
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or CryptographicException)
        {
            return false;
        }
    }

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

    private static void DisposeCertificates(IEnumerable<X509Certificate2> certificates)
    {
        foreach (var certificate in certificates)
            certificate.Dispose();
    }

    private static void ClearBytes(ref byte[]? bytes)
    {
        if (bytes is null)
            return;
        CryptographicOperations.ZeroMemory(bytes);
        bytes = null;
    }

    private sealed class LoadedOtlpTlsMaterial(
        X509Certificate2Collection caCertificates,
        X509Certificate2Collection clientCertificates,
        X509Certificate2 clientLeaf,
        AgentOtlpTlsMaterialSnapshot snapshot,
        byte[]? caPem,
        byte[]? clientCertificatePem,
        byte[]? clientKeyPem)
        : IDisposable
    {
        private byte[]? _caPem = caPem;
        private byte[]? _clientCertificatePem = clientCertificatePem;
        private byte[]? _clientKeyPem = clientKeyPem;
        private int _disposed;

        public X509Certificate2Collection CaCertificates { get; } = caCertificates;
        public X509Certificate2Collection ClientCertificates { get; } = clientCertificates;
        public X509Certificate2 ClientLeaf { get; } = clientLeaf;
        public AgentOtlpTlsMaterialSnapshot Snapshot { get; } = snapshot;
        public ReadOnlyMemory<byte> CaPem => _caPem ?? throw new InvalidOperationException("No OTLP helper CA material lease.");
        public ReadOnlyMemory<byte> ClientCertificatePem => _clientCertificatePem ?? throw new InvalidOperationException("No OTLP helper certificate material lease.");
        public ReadOnlyMemory<byte> ClientKeyPem => _clientKeyPem ?? throw new InvalidOperationException("No OTLP helper key material lease.");

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            DisposeCertificates(CaCertificates.Cast<X509Certificate2>());
            DisposeCertificates(ClientCertificates.Cast<X509Certificate2>());
            ClientLeaf.Dispose();
            ClearBytes(ref _caPem);
            ClearBytes(ref _clientCertificatePem);
            ClearBytes(ref _clientKeyPem);
        }
    }

    private sealed class CertificateLeaseHandler(
        HttpMessageHandler innerHandler,
        LoadedOtlpTlsMaterial material,
        SslStreamCertificateContext? presentationContext,
        TimeProvider timeProvider,
        AgentOtlpTlsMaterialRuntimeState runtimeState)
        : DelegatingHandler(innerHandler)
    {
        private LoadedOtlpTlsMaterial? _material = material;
        private readonly DateTimeOffset _expiresUtc = material.Snapshot.EarliestNotAfterUtc;
        private int _expirationObserved;

        // Keep configured public issuers and their leaf alive with the owned key material.
        // The Windows inventory is not a native context and must not populate global stores.
        public X509Certificate2 PresentationLeaf { get; } = material.ClientLeaf;
        public IReadOnlyList<X509Certificate2> PresentationIssuers { get; } =
            Array.AsReadOnly(material.ClientCertificates.Cast<X509Certificate2>().Skip(1).ToArray());
        public SslStreamCertificateContext? PresentationContext { get; } = presentationContext;

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequireSecureRequest(request);
            RequireUnexpiredMaterial();
            return base.Send(request, cancellationToken);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequireSecureRequest(request);
            RequireUnexpiredMaterial();
            return base.SendAsync(request, cancellationToken);
        }

        private void RequireUnexpiredMaterial()
        {
            // Admission uses the immutable material owned by this client, not mutable files
            // or the optional readiness monitor. Pool lifetime is not an expiry boundary.
            // Once observed, expiration cannot be undone by a later wall-clock rollback.
            if (Volatile.Read(ref _expirationObserved) != 0 || timeProvider.GetUtcNow() >= _expiresUtc)
            {
                Interlocked.Exchange(ref _expirationObserved, 1);
                runtimeState.ObserveTransportExpiration();
                throw new HttpRequestException(
                    "Configured OTLP mutual TLS transport material has expired; restart with renewed material is required.");
            }
            // Requests already admitted are not revoked here; no retry, rotation or I/O.
        }

        private static void RequireSecureRequest(HttpRequestMessage request)
        {
            ArgumentNullException.ThrowIfNull(request);
            // HttpClient resolves BaseAddress before dispatch. Configuring SslOptions alone
            // does not forbid HTTP: reject before the inner handler connects or serializes.
            if (request.RequestUri is not { IsAbsoluteUri: true } uri || uri.Scheme != Uri.UriSchemeHttps)
            {
                // Never include the endpoint, headers or content in transport diagnostics.
                throw new HttpRequestException(
                    "Configured OTLP mutual TLS transport requires an absolute HTTPS request URI.");
            }

            // Match the startup URI policy at dispatch, after BaseAddress/default headers merge.
            // An explicit Host can change both HTTP authority and TLS SNI/certificate hostname.
            // Check presence without parsing even malformed/empty unvalidated header values;
            // reject rather than silently dropping a header or rewriting the supplied URI.
            if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment) || request.Headers.Contains("Host"))
            {
                throw new HttpRequestException(
                    "Configured OTLP mutual TLS transport forbids URI user information, query, fragment, and explicit Host headers.");
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing)
                return;

            Interlocked.Exchange(ref _material, null)?.Dispose();
        }
    }
}
