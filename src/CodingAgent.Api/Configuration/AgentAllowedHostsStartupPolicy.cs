using System.Collections.ObjectModel;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Api.Configuration;

/// <summary>
/// Freezes a reviewed fail-closed production host-filtering policy before the service provider is built.
/// </summary>
internal static class AgentAllowedHostsStartupPolicy
{
    internal const string ConfigurationKey = "AllowedHosts";
    internal const string RejectionMessage =
        "Production requires an explicit AllowedHosts allowlist without a top-level wildcard.";

    private static readonly HashSet<string> TopLevelWildcards = new(StringComparer.OrdinalIgnoreCase)
    {
        "*",
        "0.0.0.0",
        "[::]",
    };

    internal static ReadOnlyCollection<string>? Capture(
        IConfiguration configuration,
        bool isProduction)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return isProduction
            ? CreateProductionSnapshot(configuration[ConfigurationKey])
            : null;
    }

    internal static void Apply(
        IServiceCollection services,
        ReadOnlyCollection<string>? snapshot)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (snapshot is null)
            return;

        // Register last, immediately before builder.Build(), so every options reconstruction caused
        // by configuration reload ends with the reviewed immutable startup snapshot, rejects empty Hosts,
        // and emits no framework diagnostic body to unauthenticated clients.
        services.PostConfigure<HostFilteringOptions>(options =>
        {
            options.AllowedHosts = snapshot;
            options.AllowEmptyHosts = false;
            options.IncludeFailureMessage = false;
        });
    }

    internal static ReadOnlyCollection<string> CreateProductionSnapshot(string? configuredValue)
    {
        if (!TryCreateProductionSnapshot(configuredValue, out var snapshot))
            throw new InvalidOperationException(RejectionMessage);

        return snapshot;
    }

    internal static bool IsValidProductionValue(string? configuredValue) =>
        TryCreateProductionSnapshot(configuredValue, out _);

    private static bool TryCreateProductionSnapshot(
        string? configuredValue,
        out ReadOnlyCollection<string> snapshot)
    {
        snapshot = Array.AsReadOnly(Array.Empty<string>());
        if (string.IsNullOrWhiteSpace(configuredValue))
            return false;

        var entries = configuredValue.Split(
            ';',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0 || entries.Any(TopLevelWildcards.Contains))
            return false;

        snapshot = Array.AsReadOnly(entries);
        return true;
    }
}
