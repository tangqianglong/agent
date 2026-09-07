namespace CodingAgent.Api.Failpoints;

/// <summary>
/// A payload-free hook that production workflows can call at a named recovery boundary.
/// </summary>
public interface IAgentFailpoint
{
    ValueTask HitAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>
/// Test-only control surface for observing and releasing configured failpoints.
/// Production workflow code should depend only on <see cref="IAgentFailpoint"/>.
/// </summary>
public interface IAgentFailpointController
{
    AgentFailpointSnapshot GetSnapshot(string name);

    void Release(string name, int count = 1);
}

public sealed record AgentFailpointSnapshot(
    string Name,
    long HitCount,
    int TriggerCount,
    int WaitingCount,
    AgentFailpointBehavior Behavior);
