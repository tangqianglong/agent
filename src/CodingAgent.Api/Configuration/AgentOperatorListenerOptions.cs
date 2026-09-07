namespace CodingAgent.Api.Configuration;

/// <summary>
/// Dedicated transport boundary for the command-approval operator plane. Production keeps the
/// public HTTP API and the mutually authenticated operator API on different Kestrel listeners.
/// </summary>
public sealed class AgentOperatorListenerOptions
{
    public const string SectionName = "AgentOperatorListener";
    public const int ProductionPublicPort = 8080;
    public const int ProductionOperatorPort = 8443;
    public const int MaximumCertificateFileBytes = 1024 * 1024;
    public const int MaximumPrivateKeyFileBytes = 1024 * 1024;
    public const int MaximumGenerationMarkerFileBytes = 512;
    public const int MaximumCertificateCount = 16;
    public const int MinimumTlsHandshakeTimeoutSeconds = 1;
    public const int MaximumTlsHandshakeTimeoutSeconds = 30;
    public const int MinimumReloadIntervalSeconds = 1;
    public const int MaximumReloadIntervalSeconds = 300;
    public const int MaximumAllowedStaleDurationSeconds = 3_600;
    public const int MinimumExpiryWarningSeconds = 60;
    public const int MaximumExpiryWarningSeconds = 604_800;
    public const int ProductionTlsHandshakeTimeoutSeconds = 5;
    public const int ProductionReloadIntervalSeconds = 5;
    public const int ProductionMaximumStaleDurationSeconds = 120;
    public const int ProductionExpiryWarningSeconds = 900;
    public const string ProductionServerCertificateDnsName =
        "coding-agent-operator.coding-agent-system.svc";

    public bool Enabled { get; set; }
    public int PublicPort { get; set; } = ProductionPublicPort;
    public int Port { get; set; } = ProductionOperatorPort;
    public string ServerCertificatePath { get; set; } = string.Empty;
    public string ServerPrivateKeyPath { get; set; } = string.Empty;
    public string ClientCertificateAuthorityPath { get; set; } = string.Empty;
    public string MaterialGenerationPath { get; set; } = string.Empty;
    public string ServerCertificateDnsName { get; set; } = string.Empty;
    public int TlsHandshakeTimeoutSeconds { get; set; } = ProductionTlsHandshakeTimeoutSeconds;
    public int ReloadIntervalSeconds { get; set; } = ProductionReloadIntervalSeconds;
    public int MaximumStaleDurationSeconds { get; set; } = ProductionMaximumStaleDurationSeconds;
    public int ExpiryWarningSeconds { get; set; } = ProductionExpiryWarningSeconds;

    public bool HasValidEndpointContract() =>
        PublicPort is >= 1 and <= 65_535 &&
        Port is >= 1 and <= 65_535 &&
        PublicPort != Port;

    public bool HasValidTlsTransportContract() =>
        TlsHandshakeTimeoutSeconds is >= MinimumTlsHandshakeTimeoutSeconds and
            <= MaximumTlsHandshakeTimeoutSeconds;

    public bool HasValidRotationContract() =>
        ReloadIntervalSeconds is >= MinimumReloadIntervalSeconds and <= MaximumReloadIntervalSeconds &&
        MaximumStaleDurationSeconds >= 2 * ReloadIntervalSeconds &&
        MaximumStaleDurationSeconds <= MaximumAllowedStaleDurationSeconds &&
        ExpiryWarningSeconds is >= MinimumExpiryWarningSeconds and <= MaximumExpiryWarningSeconds;

    public bool HasCompleteTlsConfiguration() =>
        IsAbsoluteTrimmedPath(ServerCertificatePath) &&
        IsAbsoluteTrimmedPath(ServerPrivateKeyPath) &&
        IsAbsoluteTrimmedPath(ClientCertificateAuthorityPath) &&
        IsAbsoluteTrimmedPath(MaterialGenerationPath) &&
        IsCanonicalDnsName(ServerCertificateDnsName) &&
        HasValidTlsTransportContract() &&
        HasValidRotationContract();

    public bool HasNoResidualTlsConfiguration() =>
        string.IsNullOrWhiteSpace(ServerCertificatePath) &&
        string.IsNullOrWhiteSpace(ServerPrivateKeyPath) &&
        string.IsNullOrWhiteSpace(ClientCertificateAuthorityPath) &&
        string.IsNullOrWhiteSpace(MaterialGenerationPath) &&
        string.IsNullOrWhiteSpace(ServerCertificateDnsName);

    public bool MatchesProductionContract() =>
        Enabled &&
        PublicPort == ProductionPublicPort &&
        Port == ProductionOperatorPort &&
        TlsHandshakeTimeoutSeconds == ProductionTlsHandshakeTimeoutSeconds &&
        ReloadIntervalSeconds == ProductionReloadIntervalSeconds &&
        MaximumStaleDurationSeconds == ProductionMaximumStaleDurationSeconds &&
        ExpiryWarningSeconds == ProductionExpiryWarningSeconds &&
        string.Equals(
            ServerCertificateDnsName,
            ProductionServerCertificateDnsName,
            StringComparison.Ordinal);

    private static bool IsAbsoluteTrimmedPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        string.Equals(path, path.Trim(), StringComparison.Ordinal) &&
        Path.IsPathFullyQualified(path);

    private static bool IsCanonicalDnsName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
            value.Length > 253 ||
            value.Contains('*', StringComparison.Ordinal) ||
            Uri.CheckHostName(value) != UriHostNameType.Dns)
        {
            return false;
        }

        return string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal);
    }
}
