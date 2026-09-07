using CodingAgent.Api.Jobs;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

public sealed class AgentJobStoreHealthCheck(IAgentJobStore store) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await store.InitializeAsync(cancellationToken);
            return HealthCheckResult.Healthy("Agent job store is available.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Agent job store is unavailable.", exception);
        }
    }
}
