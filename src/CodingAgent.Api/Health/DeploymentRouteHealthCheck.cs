using CodingAgent.Api.Jobs;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

internal sealed class DeploymentRouteHealthCheck(
    DeploymentRouteWorkerExecutionAdmissionGate gate) : IHealthCheck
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
            return HealthCheckResult.Unhealthy(
                "Worker deployment-route target admission check failed.");
        }

        return decision.ReasonCode switch
        {
            "deployment-route-target-not-required" =>
                HealthCheckResult.Healthy(
                    "Worker deployment-route target admission is not required for this development topology."),
            "deployment-route-target-verified" =>
                HealthCheckResult.Healthy(
                    "Worker deployment-route target matches the signed attestation."),
            "deployment-route-target-mismatch" =>
                HealthCheckResult.Unhealthy(
                    "Worker deployment-route target does not match the signed attestation."),
            "deployment-route-target-unavailable" =>
                HealthCheckResult.Unhealthy(
                    "Worker deployment-route target could not be verified."),
            _ when decision.CanAcceptWork =>
                HealthCheckResult.Healthy("Worker deployment-route target admission passed."),
            _ => HealthCheckResult.Unhealthy("Worker deployment-route target admission was denied.")
        };
    }
}
