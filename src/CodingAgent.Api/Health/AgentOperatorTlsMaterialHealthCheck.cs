using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

internal sealed class AgentOperatorTlsMaterialHealthCheck(
    AgentOperatorListenerOptions options,
    AgentOperatorTlsMaterialProvider materialProvider,
    TimeProvider timeProvider) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (!options.Enabled)
        {
            return Task.FromResult(HealthCheckResult.Healthy(
                "The dedicated operator TLS listener is disabled."));
        }

        var status = materialProvider.GetStatus();
        var data = CreateData(status);
        if (!status.AcceptingNewConnections || !status.HasActiveMaterial)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy(
                "Operator TLS material is unavailable, expired, or beyond the bounded stale window.",
                data: data));
        }

        if (!status.LastReloadSucceeded || status.ConsecutiveReloadFailures > 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                "Operator TLS is using last-known-good material after a reload failure.",
                data: data));
        }

        var now = timeProvider.GetUtcNow();
        if (status.EarliestNotAfterUtc is not null &&
            status.EarliestNotAfterUtc.Value - now <= TimeSpan.FromSeconds(options.ExpiryWarningSeconds))
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                "Operator TLS material is approaching expiration.",
                data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy(
            "Operator TLS material is current and accepting new connections.",
            data));
    }

    private static Dictionary<string, object> CreateData(AgentOperatorTlsMaterialStatus status)
    {
        var data = new Dictionary<string, object>
        {
            ["acceptingNewConnections"] = status.AcceptingNewConnections,
            ["materialGeneration"] = status.MaterialGeneration,
            ["lastReloadSucceeded"] = status.LastReloadSucceeded,
            ["consecutiveReloadFailures"] = status.ConsecutiveReloadFailures,
            ["activeMaterialLeases"] = status.ActiveMaterialLeases,
            ["failureReason"] = status.FailureReason.ToString()
        };
        if (status.LastReloadAttemptUtc is not null)
            data["lastReloadAttemptUtc"] = status.LastReloadAttemptUtc.Value;
        if (status.LastSuccessfulValidationUtc is not null)
            data["lastSuccessfulValidationUtc"] = status.LastSuccessfulValidationUtc.Value;
        if (status.EarliestNotAfterUtc is not null)
            data["earliestNotAfterUtc"] = status.EarliestNotAfterUtc.Value;
        return data;
    }
}
