namespace CodingAgent.Api.Configuration;

/// <summary>Controls bounded reconciliation of expired durable command approvals.</summary>
public sealed class AgentCommandApprovalExpiryOptions
{
    public const string SectionName = "AgentCommandApprovalExpiry";
    public const int SqlMaximumPageSize = 500;

    public bool Enabled { get; set; } = true;
    public int PollIntervalSeconds { get; set; } = 5;
    public int BatchSize { get; set; } = 100;
    public int QueryPageSize { get; set; } = 50;
    public int CommandTimeoutSeconds { get; set; } = 15;
}
