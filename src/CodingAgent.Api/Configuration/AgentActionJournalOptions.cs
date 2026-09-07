namespace CodingAgent.Api.Configuration;

public sealed class AgentActionJournalOptions
{
    public const string SectionName = "AgentJournal";

    public string Provider { get; set; } = "Disabled";

    public bool UsesSqlServer =>
        Provider.Equals("SqlServer", StringComparison.OrdinalIgnoreCase);
}
