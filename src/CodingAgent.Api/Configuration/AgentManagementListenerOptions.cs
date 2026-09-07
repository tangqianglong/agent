namespace CodingAgent.Api.Configuration;

/// <summary>
/// Dedicated non-public transport boundary for liveness and readiness endpoints. Production keeps
/// management traffic off the public application listener and does not publish this port through a Service.
/// </summary>
public sealed class AgentManagementListenerOptions
{
    public const string SectionName = "AgentManagementListener";
    public const int ProductionPublicPort = 8080;
    public const int ProductionPort = 8081;

    public bool Enabled { get; set; }
    public int PublicPort { get; set; } = ProductionPublicPort;
    public int Port { get; set; } = ProductionPort;

    public bool HasValidEndpointContract() =>
        PublicPort is >= 1 and <= 65_535 &&
        Port is >= 1 and <= 65_535 &&
        PublicPort != Port;

    public bool IsCompatibleWith(AgentOperatorListenerOptions operatorOptions)
    {
        ArgumentNullException.ThrowIfNull(operatorOptions);
        return !operatorOptions.Enabled ||
               (PublicPort == operatorOptions.PublicPort && Port != operatorOptions.Port);
    }

    public bool MatchesProductionContract() =>
        Enabled &&
        PublicPort == ProductionPublicPort &&
        Port == ProductionPort;
}
