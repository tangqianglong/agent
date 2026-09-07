using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

public sealed class AgentActionJournalHealthCheck(
    AgentActionJournalOptions options,
    IEnumerable<IActionJournalRepository> repositories) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (!options.UsesSqlServer)
            return HealthCheckResult.Healthy("Agent action journal is disabled for this non-production host.");

        try
        {
            var repository = ActionJournalStartupValidator.GetSingleRepository(repositories);
            await repository.InitializeAsync(cancellationToken);
            return HealthCheckResult.Healthy("Agent action journal is available.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Agent action journal is unavailable.", exception);
        }
    }
}
