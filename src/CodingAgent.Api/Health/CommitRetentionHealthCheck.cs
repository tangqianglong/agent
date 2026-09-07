using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

public sealed class CommitRetentionHealthCheck(
    IRetainedGitReferenceStore store,
    AgentCommitRetentionOptions options,
    TimeProvider timeProvider) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (!options.Enabled)
            return HealthCheckResult.Healthy("CommitOnly Git reference retention is disabled.");
        try
        {
            var status = await store.GetHealthAsync(
                timeProvider.GetUtcNow(),
                options.HealthMaxReadyRecords + 1,
                cancellationToken);
            var data = new Dictionary<string, object>
            {
                ["readyRecords"] = status.ReadyCount,
                ["manualRecoveryRecords"] = status.ManualRecoveryCount,
                ["oldestReadyAt"] = status.OldestReadyAt?.ToString("O") ?? string.Empty
            };
            if (status.ManualRecoveryCount > 0)
                return HealthCheckResult.Unhealthy(
                    "CommitOnly Git reference retention requires manual recovery.", data: data);
            if (status.ReadyCount > options.HealthMaxReadyRecords)
                return HealthCheckResult.Degraded(
                    "CommitOnly Git reference retention backlog exceeds the configured threshold.", data: data);
            return HealthCheckResult.Healthy(
                "CommitOnly Git reference retention is within limits.", data);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy(
                "CommitOnly Git reference retention could not be inspected.", exception);
        }
    }
}
