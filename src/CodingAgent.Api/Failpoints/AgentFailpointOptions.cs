namespace CodingAgent.Api.Failpoints;

/// <summary>
/// Failpoints are disabled unless this option is explicitly enabled in the Testing environment
/// or registered through AddAgentFailpointHarnessForTesting.
/// </summary>
public sealed class AgentFailpointOptions
{
    public bool Enabled { get; set; }

    public List<AgentFailpointDefinition> Failpoints { get; set; } = [];
}

public sealed class AgentFailpointDefinition
{
    public string Name { get; set; } = string.Empty;

    public AgentFailpointBehavior Behavior { get; set; } = AgentFailpointBehavior.ThrowControlledException;

    /// <summary>The first hit number eligible to trigger this failpoint.</summary>
    public int TriggerOnHit { get; set; } = 1;

    /// <summary>The maximum number of eligible hits that trigger. The default is one-shot.</summary>
    public int MaxTriggerCount { get; set; } = 1;
}

public enum AgentFailpointBehavior
{
    ThrowControlledException,
    WaitUntilReleased
}
