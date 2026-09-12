namespace CodingAgent.Application.Configuration;

/// <summary>
/// Owns the receipt settings admitted at host registration. Mutable binding options are not a
/// runtime reconfiguration channel: changing receipt policy or material requires a new host.
/// This captures settings, not the contents of key, trust-bundle or workload-identity files.
/// </summary>
public sealed class DeveloperReceiptAuthenticationConfigurationSnapshot
{
    private readonly DeveloperReceiptAuthenticationOptions _options;

    public DeveloperReceiptAuthenticationConfigurationSnapshot(DeveloperReceiptAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Copy();
    }

    public bool Enabled => _options.Enabled;
    public string Provider => _options.Provider;
    public int ExpirationWarningSeconds => _options.ExpirationWarningSeconds;
    public int ProviderProbeIntervalSeconds => _options.ProviderProbeIntervalSeconds;

    /// <summary>Returns a new owned binding object; callers cannot change this snapshot.</summary>
    public DeveloperReceiptAuthenticationOptions CreateOptions() => _options.Copy();
}
