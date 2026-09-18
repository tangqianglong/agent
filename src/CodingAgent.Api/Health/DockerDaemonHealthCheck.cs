using CodingAgent.Api.Jobs;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

internal sealed class DockerDaemonHealthCheck(
    DockerWorkerExecutionAdmissionGate gate) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        WorkerExecutionAdmissionDecision decision;
        try
        {
            decision = await gate.CheckAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return HealthCheckResult.Unhealthy("Docker daemon runtime admission check failed.");
        }

        return decision.ReasonCode switch
        {
            "docker-daemon-verified" =>
                HealthCheckResult.Healthy("Docker daemon identity is verified."),
            "docker-daemon-unpinned" =>
                HealthCheckResult.Degraded("Docker daemon is reachable, but its identity is not pinned."),
            "docker-daemon-identity-mismatch" =>
                HealthCheckResult.Unhealthy("Docker daemon identity does not match the configured deployment identity."),
            "docker-daemon-tls-peer-verification-failed" =>
                HealthCheckResult.Unhealthy("Docker daemon TLS peer verification failed."),
            "docker-daemon-probe-timeout" =>
                HealthCheckResult.Unhealthy("Docker daemon identity probe timed out."),
            "docker-daemon-invalid-response" =>
                HealthCheckResult.Unhealthy("Docker daemon returned an invalid identity response."),
            "docker-daemon-resource-limits-unsupported" =>
                HealthCheckResult.Unhealthy("Docker daemon cannot enforce the required resource limits."),
            "docker-daemon-invalid-configuration" =>
                HealthCheckResult.Unhealthy("Docker daemon identity probe configuration is invalid."),
            _ when decision.CanAcceptWork =>
                HealthCheckResult.Healthy("Docker daemon runtime admission passed."),
            _ => HealthCheckResult.Unhealthy("Docker daemon identity probe failed.")
        };
    }
}
