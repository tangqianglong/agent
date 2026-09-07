using CodingAgent.Api.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

internal sealed class AgentOtlpTlsMaterialHealthCheck(
    AgentOtlpTlsMaterialRuntimeState runtimeState,
    TimeProvider timeProvider)
    : IHealthCheck
{
    private const string DisabledDescription =
        "OTLP mutual TLS runtime material monitoring is not enabled.";
    private const string MissingBaselineDescription =
        "OTLP mutual TLS exporter transport identity is not initialized.";
    private const string InvalidCurrentMaterialDescription =
        "OTLP mutual TLS material is unavailable or no longer satisfies runtime policy.";
    private const string ChangedMaterialDescription =
        "OTLP mutual TLS material changed after exporter transport initialization; restart is required.";
    private const string ExpiredMaterialDescription =
        "OTLP mutual TLS exporter transport material has expired.";
    private const string ExpiringMaterialDescription =
        "OTLP mutual TLS exporter transport material is approaching expiration; restart with renewed material is required.";
    private const string HealthyDescription =
        "OTLP mutual TLS exporter transport material matches the active runtime identity.";

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!runtimeState.MonitoringEnabled)
            return Task.FromResult(HealthCheckResult.Healthy(DisabledDescription));

        if (!runtimeState.TryGetBaseline(out var baseline) || baseline is null)
            return Task.FromResult(HealthCheckResult.Unhealthy(MissingBaselineDescription));

        if (runtimeState.HasObservedTransportExpiration)
            return Task.FromResult(HealthCheckResult.Unhealthy(ExpiredMaterialDescription));

        try
        {
            var now = timeProvider.GetUtcNow();
            if (now >= baseline.EarliestNotAfterUtc)
                return Task.FromResult(HealthCheckResult.Unhealthy(ExpiredMaterialDescription));

            var paths = runtimeState.Paths;
            if (paths is null)
                return Task.FromResult(HealthCheckResult.Unhealthy(MissingBaselineDescription));

            var current = AgentOtlpSecureHttpClientFactory.InspectMaterial(paths, now);
            if (!baseline.HasSameIdentity(current))
                return Task.FromResult(HealthCheckResult.Unhealthy(ChangedMaterialDescription));

            if (baseline.EarliestNotAfterUtc - now <=
                AgentOtlpTlsMaterialRuntimeState.ExpirationWarningHorizon)
            {
                return Task.FromResult(HealthCheckResult.Degraded(ExpiringMaterialDescription));
            }

            return Task.FromResult(HealthCheckResult.Healthy(HealthyDescription));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy(InvalidCurrentMaterialDescription));
        }
    }
}
