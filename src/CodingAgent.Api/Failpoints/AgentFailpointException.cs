namespace CodingAgent.Api.Failpoints;

/// <summary>A deterministic exception emitted only by an enabled test failpoint.</summary>
public sealed class AgentFailpointException : Exception
{
    public AgentFailpointException(string failpointName, long hitNumber, int triggerNumber)
        : base($"Agent failpoint '{failpointName}' triggered at hit {hitNumber} (trigger {triggerNumber}).")
    {
        FailpointName = failpointName;
        HitNumber = hitNumber;
        TriggerNumber = triggerNumber;
    }

    public string FailpointName { get; }

    public long HitNumber { get; }

    public int TriggerNumber { get; }
}
