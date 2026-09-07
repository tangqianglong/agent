namespace CodingAgent.Api.Configuration;

public enum AgentSubmissionAdmissionProvider
{
    Configuration,
    SqlServer
}

public enum AgentSubmissionAdmissionMode : byte
{
    Open = 0,
    Frozen = 1
}

/// <summary>
/// Controls fail-closed admission of new agent work. In SQL Server mode, <see cref="Mode"/> is a
/// required frozen fallback contract; the live mode is always read from the durable control row.
/// </summary>
public sealed class AgentSubmissionAdmissionOptions
{
    public const string SectionName = "AgentSubmissionAdmission";

    public AgentSubmissionAdmissionProvider Provider { get; set; } =
        AgentSubmissionAdmissionProvider.Configuration;
    public AgentSubmissionAdmissionMode Mode { get; set; } = AgentSubmissionAdmissionMode.Open;
    public int CacheTtlMilliseconds { get; set; } = 2_000;
    public double RefreshJitterRatio { get; set; } = 0.2;
    public int QueryTimeoutSeconds { get; set; } = 3;
    public int RefreshTimeoutSeconds { get; set; } = 5;
    public int RetryAfterSeconds { get; set; } = 30;
    public int MaxFutureClockSkewSeconds { get; set; } = 30;

    public bool UsesSqlServer => Provider == AgentSubmissionAdmissionProvider.SqlServer;
}
