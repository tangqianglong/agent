namespace CodingAgent.Api.Configuration;

/// <summary>Controls which responsibilities are enabled in the current process.</summary>
public sealed class AgentHostOptions
{
    public const string SectionName = "AgentHost";

    public AgentHostRole Role { get; set; } = AgentHostRole.Unspecified;

    public bool RunsApi => Role is AgentHostRole.Combined or AgentHostRole.Api;
    public bool RunsWorker => Role is AgentHostRole.Combined or AgentHostRole.Worker;
    public bool ExecutesDecisionsInline => Role == AgentHostRole.Combined;
}

public enum AgentHostRole
{
    Unspecified = -1,
    Combined = 0,
    Api = 1,
    Worker = 2
}

/// <summary>Resolves the effective process role before any role-dependent services are registered.</summary>
public static class AgentHostRoleStartupPolicy
{
    public static AgentHostRole Resolve(string? configuredRole, bool isProduction)
    {
        if (string.IsNullOrWhiteSpace(configuredRole))
        {
            throw new InvalidOperationException(
                isProduction
                    ? "Production requires AgentHost:Role to be explicitly configured as Api or Worker."
                    : "AgentHost:Role must be explicitly configured as Combined, Api, or Worker.");
        }

        if (!Enum.TryParse<AgentHostRole>(configuredRole, ignoreCase: true, out var role) ||
            !Enum.IsDefined(role) ||
            role == AgentHostRole.Unspecified)
        {
            throw new InvalidOperationException(
                $"Unsupported AgentHost:Role '{configuredRole}'. Expected Combined, Api, or Worker.");
        }

        if (isProduction && role == AgentHostRole.Combined)
        {
            throw new InvalidOperationException(
                "Production AgentHost:Role must be Api or Worker; Combined is not allowed.");
        }

        return role;
    }
}
