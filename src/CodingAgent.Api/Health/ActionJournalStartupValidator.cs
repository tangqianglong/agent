using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;

namespace CodingAgent.Api.Health;

/// <summary>Fails startup when the required durable action journal is unavailable or schema-incompatible.</summary>
public sealed class ActionJournalStartupValidator(
    AgentActionJournalOptions options,
    IEnumerable<IActionJournalRepository> repositories) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.UsesSqlServer)
            return;

        var repository = GetSingleRepository(repositories);
        await repository.InitializeAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static IActionJournalRepository GetSingleRepository(
        IEnumerable<IActionJournalRepository> repositories)
    {
        var configured = repositories.Take(2).ToArray();
        return configured.Length switch
        {
            1 => configured[0],
            0 => throw new InvalidOperationException(
                "AgentJournal:Provider=SqlServer requires an IActionJournalRepository registration."),
            _ => throw new InvalidOperationException(
                "Exactly one IActionJournalRepository must be registered when AgentJournal is enabled.")
        };
    }
}
