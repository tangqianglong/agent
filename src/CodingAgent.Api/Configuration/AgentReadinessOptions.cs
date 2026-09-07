namespace CodingAgent.Api.Configuration;

public sealed class AgentReadinessOptions
{
    public const string SectionName = "AgentReadiness";
    public const int ProductionHardDeadlineSeconds = 6;
    public const int ProductionMaximumConcurrentWaiters = 64;

    public int HardDeadlineSeconds { get; set; } = ProductionHardDeadlineSeconds;
    public int MaximumConcurrentWaiters { get; set; } = ProductionMaximumConcurrentWaiters;
}
