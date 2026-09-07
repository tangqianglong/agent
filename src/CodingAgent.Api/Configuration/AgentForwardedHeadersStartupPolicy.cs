using Microsoft.Extensions.Configuration;

namespace CodingAgent.Api.Configuration;

/// <summary>
/// Prevents host configuration from silently installing permissive forwarded-header processing.
/// </summary>
internal static class AgentForwardedHeadersStartupPolicy
{
    internal const string FrameworkConfigurationKey = "ForwardedHeaders_Enabled";
    internal const string RejectionMessage =
        "Ambient forwarded-header auto-enablement is forbidden; configure trusted proxies and forwarding explicitly in reviewed application code.";

    internal static IReadOnlyList<string> AmbientEnvironmentVariableNames { get; } = Array.AsReadOnly(
    [
        "ASPNETCORE_FORWARDEDHEADERS_ENABLED",
        "DOTNET_FORWARDEDHEADERS_ENABLED",
        FrameworkConfigurationKey,
    ]);

    internal static void RejectAmbientEnvironmentEnablement(
        Func<string, string?>? readEnvironmentVariable = null)
    {
        readEnvironmentVariable ??= Environment.GetEnvironmentVariable;

        foreach (var variableName in AmbientEnvironmentVariableNames)
        {
            if (EnablesFrameworkForwarding(readEnvironmentVariable(variableName)))
            {
                throw new InvalidOperationException(RejectionMessage);
            }
        }
    }

    internal static void RejectAmbientConfigurationEnablement(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (EnablesFrameworkForwarding(configuration[FrameworkConfigurationKey]))
        {
            throw new InvalidOperationException(RejectionMessage);
        }
    }

    private static bool EnablesFrameworkForwarding(string? value) =>
        string.Equals("true", value, StringComparison.OrdinalIgnoreCase);
}
