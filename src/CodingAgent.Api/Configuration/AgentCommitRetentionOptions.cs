namespace CodingAgent.Api.Configuration;

/// <summary>Controls durable, bounded cleanup of Git branches retained by CommitOnly approvals.</summary>
public sealed class AgentCommitRetentionOptions
{
    public const string SectionName = "AgentCommitRetention";
    public const int SqlMaximumPageSize = 500;

    public bool Enabled { get; set; }
    public int RetentionHours { get; set; } = 168;
    public int PollIntervalSeconds { get; set; } = 30;
    public int BatchSize { get; set; } = 32;
    public int QueryPageSize { get; set; } = 32;
    public int RetryBaseDelaySeconds { get; set; } = 5;
    public int RetryMaxDelaySeconds { get; set; } = 300;
    public int MaxAttempts { get; set; } = 20;
    public int DispatchRecoveryDelaySeconds { get; set; } = 120;
    public int CommandTimeoutSeconds { get; set; } = 15;
    public int HealthMaxReadyRecords { get; set; } = 100;
}
