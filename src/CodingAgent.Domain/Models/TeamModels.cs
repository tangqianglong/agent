namespace CodingAgent.Domain.Models;

/// <summary>人类或 Agent 团队成员。</summary>
public sealed class TeamMember
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DisplayName { get; set; } = string.Empty;
    public bool IsAgent { get; set; }
    public List<string> Roles { get; set; } = [];
}

/// <summary>角色驱动的最小权限配置。</summary>
public sealed class AgentRoleProfile
{
    public string RoleName { get; set; } = string.Empty;
    public string SystemPrompt { get; set; } = string.Empty;
    public List<string> AllowedTools { get; set; } = [];
    public List<string> AllowedPaths { get; set; } = [];
    public bool CanApprove { get; set; }
    public bool CanCommit { get; set; }
    public bool CanIntegrate { get; set; }
}
