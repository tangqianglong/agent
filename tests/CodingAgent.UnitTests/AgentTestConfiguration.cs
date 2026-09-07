using Microsoft.Extensions.Configuration;

namespace CodingAgent.UnitTests;

internal static class AgentTestConfiguration
{
    public static IConfigurationBuilder AddValidAgentSecurityDefaults(this IConfigurationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentSecurity:AllowedExecutables:0"] = "dotnet",
            ["AgentSecurity:AllowedExecutables:1"] = "git"
        });
    }
}
