namespace CodingAgent.Application.Configuration;

/// <summary>
/// Configures Worker-only ECDSA authentication for durable Developer verification receipts.
/// Local PEM and Azure Key Vault providers share one digest-pinned public trust bundle so key
/// rotation does not require retaining old private keys on the Worker.
/// </summary>
public sealed class DeveloperReceiptAuthenticationOptions
{
    public const string SectionName = "DeveloperReceiptAuthentication";
    public const string LocalPemProvider = "local-pem";
    public const string AzureKeyVaultProvider = "azure-key-vault";
    public const int ProductionExpirationWarningSeconds = 604_800;
    public const int MinimumExpirationWarningSeconds = 300;
    public const int MaximumExpirationWarningSeconds = 2_592_000;
    public const int DefaultSignTimeoutSeconds = 10;
    public const int DefaultSignCancellationGraceSeconds = 2;
    public const int DefaultMaxConcurrentSignOperations = 2;
    public const int DefaultSignCapacityRecoveryStabilitySeconds = 30;
    public const int DefaultAzureNetworkTimeoutSeconds = 5;
    public const int DefaultAzureMaxRetries = 2;
    public const int DefaultAzureRetryDelayMilliseconds = 200;
    public const int DefaultAzureMaxRetryDelayMilliseconds = 2_000;
    public const int DefaultProviderProbeIntervalSeconds = 30;
    public const int MinimumSignTimeoutSeconds = 1;
    public const int MaximumSignTimeoutSeconds = 120;
    public const int MinimumSignCancellationGraceSeconds = 1;
    public const int MaximumSignCancellationGraceSeconds = 30;
    public const int MinimumMaxConcurrentSignOperations = 1;
    public const int MaximumMaxConcurrentSignOperations = 64;
    public const int MinimumSignCapacityRecoveryStabilitySeconds = 1;
    public const int MaximumSignCapacityRecoveryStabilitySeconds = 300;
    public const int MinimumAzureNetworkTimeoutSeconds = 1;
    public const int MaximumAzureNetworkTimeoutSeconds = 30;
    public const int MinimumAzureMaxRetries = 0;
    public const int MaximumAzureMaxRetries = 5;
    public const int MinimumAzureRetryDelayMilliseconds = 50;
    public const int MaximumAzureRetryDelayMilliseconds = 5_000;
    public const int MinimumAzureMaxRetryDelayMilliseconds = 50;
    public const int MaximumAzureMaxRetryDelayMilliseconds = 30_000;
    public const int MinimumProviderProbeIntervalSeconds = 5;
    public const int MaximumProviderProbeIntervalSeconds = 3_600;

    public bool Enabled { get; set; }
    public string Provider { get; set; } = LocalPemProvider;
    public string SigningKeyPath { get; set; } = string.Empty;
    public string TrustBundlePath { get; set; } = string.Empty;
    public string TrustBundleSha256 { get; set; } = string.Empty;
    public long MinimumTrustBundleSequence { get; set; } = 1;
    public int ExpirationWarningSeconds { get; set; } = ProductionExpirationWarningSeconds;

    /// <summary>Versioned HTTPS Key Vault key URI ending in /keys/{name}/{version}.</summary>
    public string AzureKeyVaultKeyUri { get; set; } = string.Empty;

    /// <summary>Lowercase SHA-256 identifier of the matching public key in the pinned bundle.</summary>
    public string AzureSigningKeyId { get; set; } = string.Empty;

    /// <summary>Explicit Microsoft Entra tenant ID for Workload Identity.</summary>
    public string AzureTenantId { get; set; } = string.Empty;

    /// <summary>Explicit Microsoft Entra client ID for Workload Identity.</summary>
    public string AzureClientId { get; set; } = string.Empty;

    /// <summary>Canonical absolute path to the projected federated identity token.</summary>
    public string AzureFederatedTokenFilePath { get; set; } = string.Empty;

    /// <summary>Explicit canonical HTTP CONNECT proxy used for both Entra and Key Vault traffic.</summary>
    public string AzureEgressProxyEndpoint { get; set; } = string.Empty;

    /// <summary>Per-attempt token acquisition and Key Vault network deadline.</summary>
    public int AzureNetworkTimeoutSeconds { get; set; } = DefaultAzureNetworkTimeoutSeconds;

    /// <summary>Maximum retries after the initial Key Vault attempt for classified transient failures.</summary>
    public int AzureMaxRetries { get; set; } = DefaultAzureMaxRetries;

    /// <summary>Initial retry delay for classified transient failures.</summary>
    public int AzureRetryDelayMilliseconds { get; set; } = DefaultAzureRetryDelayMilliseconds;

    /// <summary>Maximum exponential retry delay for classified transient failures.</summary>
    public int AzureMaxRetryDelayMilliseconds { get; set; } = DefaultAzureMaxRetryDelayMilliseconds;

    /// <summary>Fixed interval between bounded provider-possession recovery probes.</summary>
    public int ProviderProbeIntervalSeconds { get; set; } = DefaultProviderProbeIntervalSeconds;

    /// <summary>Soft deadline after which an in-flight remote signing call is cancelled.</summary>
    public int SignTimeoutSeconds { get; set; } = DefaultSignTimeoutSeconds;

    /// <summary>Bounded grace between soft cancellation and fail-closed caller release.</summary>
    public int SignCancellationGraceSeconds { get; set; } = DefaultSignCancellationGraceSeconds;

    /// <summary>
    /// Maximum process-local signing calls. A timed-out or caller-abandoned call retains its slot
    /// until the physical provider task settles so a non-cooperative provider cannot grow without bound.
    /// </summary>
    public int MaxConcurrentSignOperations { get; set; } = DefaultMaxConcurrentSignOperations;

    /// <summary>
    /// Monotonic stability window after retained-slot saturation clears. Existing work may use newly
    /// available capacity immediately, while readiness and pre-claim admission remain drained until
    /// the provider has stayed below full retained saturation for this duration.
    /// </summary>
    public int SignCapacityRecoveryStabilitySeconds { get; set; } =
        DefaultSignCapacityRecoveryStabilitySeconds;

    // Every instance field is currently a primitive value or immutable string. Snapshot tests
    // enforce that invariant so a future mutable reference requires an explicit deep-copy policy.
    internal DeveloperReceiptAuthenticationOptions Copy() =>
        (DeveloperReceiptAuthenticationOptions)MemberwiseClone();

    public bool HasAnySetting() =>
        Enabled ||
        !string.Equals(Provider, LocalPemProvider, StringComparison.Ordinal) ||
        !string.IsNullOrWhiteSpace(SigningKeyPath) ||
        !string.IsNullOrWhiteSpace(TrustBundlePath) ||
        !string.IsNullOrWhiteSpace(TrustBundleSha256) ||
        MinimumTrustBundleSequence != 1 ||
        ExpirationWarningSeconds != ProductionExpirationWarningSeconds ||
        !string.IsNullOrWhiteSpace(AzureKeyVaultKeyUri) ||
        !string.IsNullOrWhiteSpace(AzureSigningKeyId) ||
        !string.IsNullOrWhiteSpace(AzureTenantId) ||
        !string.IsNullOrWhiteSpace(AzureClientId) ||
        !string.IsNullOrWhiteSpace(AzureFederatedTokenFilePath) ||
        !string.IsNullOrWhiteSpace(AzureEgressProxyEndpoint) ||
        AzureNetworkTimeoutSeconds != DefaultAzureNetworkTimeoutSeconds ||
        AzureMaxRetries != DefaultAzureMaxRetries ||
        AzureRetryDelayMilliseconds != DefaultAzureRetryDelayMilliseconds ||
        AzureMaxRetryDelayMilliseconds != DefaultAzureMaxRetryDelayMilliseconds ||
        ProviderProbeIntervalSeconds != DefaultProviderProbeIntervalSeconds ||
        SignTimeoutSeconds != DefaultSignTimeoutSeconds ||
        SignCancellationGraceSeconds != DefaultSignCancellationGraceSeconds ||
        MaxConcurrentSignOperations != DefaultMaxConcurrentSignOperations ||
        SignCapacityRecoveryStabilitySeconds != DefaultSignCapacityRecoveryStabilitySeconds;

    public bool HasCompleteSettings() =>
        Enabled &&
        HasCompleteCommonSettings() &&
        (string.Equals(Provider, LocalPemProvider, StringComparison.Ordinal)
            ? HasCompleteLocalPemSettings()
            : string.Equals(Provider, AzureKeyVaultProvider, StringComparison.Ordinal) &&
                HasCompleteAzureKeyVaultSettings());

    public static bool IsValidExpirationWarningSeconds(int value) =>
        value is >= MinimumExpirationWarningSeconds and <= MaximumExpirationWarningSeconds;

    public static bool IsValidSignTimeoutSeconds(int value) =>
        value is >= MinimumSignTimeoutSeconds and <= MaximumSignTimeoutSeconds;

    public static bool IsValidSignCancellationGraceSeconds(int value) =>
        value is >= MinimumSignCancellationGraceSeconds and <= MaximumSignCancellationGraceSeconds;

    public static bool IsValidMaxConcurrentSignOperations(int value) =>
        value is >= MinimumMaxConcurrentSignOperations and <= MaximumMaxConcurrentSignOperations;

    public static bool IsValidSignCapacityRecoveryStabilitySeconds(int value) =>
        value is >= MinimumSignCapacityRecoveryStabilitySeconds and
            <= MaximumSignCapacityRecoveryStabilitySeconds;

    public static bool IsValidAzureNetworkTimeoutSeconds(int value) =>
        value is >= MinimumAzureNetworkTimeoutSeconds and <= MaximumAzureNetworkTimeoutSeconds;

    public static bool IsValidAzureMaxRetries(int value) =>
        value is >= MinimumAzureMaxRetries and <= MaximumAzureMaxRetries;

    public static bool IsValidAzureRetryDelayMilliseconds(int value) =>
        value is >= MinimumAzureRetryDelayMilliseconds and <= MaximumAzureRetryDelayMilliseconds;

    public static bool IsValidAzureMaxRetryDelayMilliseconds(int value) =>
        value is >= MinimumAzureMaxRetryDelayMilliseconds and
            <= MaximumAzureMaxRetryDelayMilliseconds;

    public static bool IsValidProviderProbeIntervalSeconds(int value) =>
        value is >= MinimumProviderProbeIntervalSeconds and <= MaximumProviderProbeIntervalSeconds;

    public static bool IsLowercaseSha256(string? value) =>
        value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static bool IsCanonicalGuid(string? value) =>
        Guid.TryParseExact(value, "D", out var parsed) &&
        string.Equals(parsed.ToString("D"), value, StringComparison.Ordinal);

    public static bool IsCanonicalAbsolutePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
            return false;
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)),
                Path.TrimEndingDirectorySeparator(value),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private bool HasCompleteCommonSettings() =>
        !string.IsNullOrWhiteSpace(TrustBundlePath) &&
        IsLowercaseSha256(TrustBundleSha256) &&
        MinimumTrustBundleSequence > 0 &&
        IsValidExpirationWarningSeconds(ExpirationWarningSeconds) &&
        IsValidSignTimeoutSeconds(SignTimeoutSeconds) &&
        IsValidSignCancellationGraceSeconds(SignCancellationGraceSeconds) &&
        IsValidMaxConcurrentSignOperations(MaxConcurrentSignOperations) &&
        IsValidSignCapacityRecoveryStabilitySeconds(SignCapacityRecoveryStabilitySeconds) &&
        IsValidProviderProbeIntervalSeconds(ProviderProbeIntervalSeconds);

    private bool HasCompleteLocalPemSettings() =>
        !string.IsNullOrWhiteSpace(SigningKeyPath) &&
        !HasAnyAzureKeyVaultSetting();

    private bool HasCompleteAzureKeyVaultSettings() =>
        string.IsNullOrEmpty(SigningKeyPath) &&
        AzureKeyVaultKeyUriPolicy.IsCanonicalVersionedKeyUri(AzureKeyVaultKeyUri) &&
        IsLowercaseSha256(AzureSigningKeyId) &&
        IsCanonicalGuid(AzureTenantId) &&
        IsCanonicalGuid(AzureClientId) &&
        IsCanonicalAbsolutePath(AzureFederatedTokenFilePath) &&
        DeveloperReceiptAuthenticationProxyEndpointPolicy.IsCanonicalHttpProxyEndpoint(
            AzureEgressProxyEndpoint) &&
        IsValidAzureNetworkTimeoutSeconds(AzureNetworkTimeoutSeconds) &&
        IsValidAzureMaxRetries(AzureMaxRetries) &&
        IsValidAzureRetryDelayMilliseconds(AzureRetryDelayMilliseconds) &&
        IsValidAzureMaxRetryDelayMilliseconds(AzureMaxRetryDelayMilliseconds) &&
        AzureMaxRetryDelayMilliseconds >= AzureRetryDelayMilliseconds;

    private bool HasAnyAzureKeyVaultSetting() =>
        !string.IsNullOrWhiteSpace(AzureKeyVaultKeyUri) ||
        !string.IsNullOrWhiteSpace(AzureSigningKeyId) ||
        !string.IsNullOrWhiteSpace(AzureTenantId) ||
        !string.IsNullOrWhiteSpace(AzureClientId) ||
        !string.IsNullOrWhiteSpace(AzureFederatedTokenFilePath) ||
        !string.IsNullOrWhiteSpace(AzureEgressProxyEndpoint) ||
        AzureNetworkTimeoutSeconds != DefaultAzureNetworkTimeoutSeconds ||
        AzureMaxRetries != DefaultAzureMaxRetries ||
        AzureRetryDelayMilliseconds != DefaultAzureRetryDelayMilliseconds ||
        AzureMaxRetryDelayMilliseconds != DefaultAzureMaxRetryDelayMilliseconds;
}

/// <summary>Canonical public-Azure, version-pinned Key Vault key URI policy.</summary>
public static class AzureKeyVaultKeyUriPolicy
{
    private const string PublicAzureVaultSuffix = ".vault.azure.net";
    private const int MaximumUriLength = 512;

    public static bool IsCanonicalVersionedKeyUri(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumUriLength ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !uri.Host.EndsWith(PublicAzureVaultSuffix, StringComparison.Ordinal) ||
            uri.Host.Length <= PublicAzureVaultSuffix.Length ||
            !string.Equals(uri.AbsoluteUri, value, StringComparison.Ordinal))
        {
            return false;
        }

        var vaultName = uri.Host[..^PublicAzureVaultSuffix.Length];
        if (!IsCanonicalVaultName(vaultName))
            return false;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 3 &&
            string.Equals(segments[0], "keys", StringComparison.Ordinal) &&
            IsCanonicalKeyName(segments[1]) &&
            IsCanonicalKeyVersion(segments[2]);
    }

    private static bool IsCanonicalVaultName(string value) =>
        value.Length is >= 3 and <= 24 &&
        value[0] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        value[^1] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        !value.Contains("--", StringComparison.Ordinal) &&
        value.All(character =>
            character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static bool IsCanonicalKeyName(string value) =>
        value.Length is >= 1 and <= 127 &&
        value.All(character =>
            character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-');

    private static bool IsCanonicalKeyVersion(string value) =>
        value.Length == 32 &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>Canonical explicit HTTP CONNECT proxy endpoint policy for Azure control-plane egress.</summary>
public static class DeveloperReceiptAuthenticationProxyEndpointPolicy
{
    private const int MaximumEndpointLength = 512;

    public static bool IsCanonicalHttpProxyEndpoint(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumEndpointLength ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) ||
            uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal) ||
            uri.HostNameType is not UriHostNameType.Dns ||
            !IsCanonicalDnsName(uri.Host))
        {
            return false;
        }

        return string.Equals(
            value,
            $"http://{uri.Host}:{uri.Port}",
            StringComparison.Ordinal);
    }

    private static bool IsCanonicalDnsName(string value)
    {
        if (value.Length is < 1 or > 253 ||
            !string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal))
        {
            return false;
        }

        var labels = value.Split('.', StringSplitOptions.None);
        return labels.All(label =>
            label.Length is >= 1 and <= 63 &&
            label[0] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
            label[^1] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
            label.All(character =>
                character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'));
    }
}
