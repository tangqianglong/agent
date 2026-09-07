using CodingAgent.Api.Jobs;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

public sealed class AgentSubmissionAdmissionHealthCheck(
    IAgentSubmissionAdmissionGate gate) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var decision = await gate.CheckAsync(cancellationToken);
            return decision.Outcome == AgentSubmissionAdmissionOutcome.Unavailable
                ? HealthCheckResult.Unhealthy("Submission admission control is unavailable or invalid.")
                : HealthCheckResult.Healthy("Submission admission control is reachable and valid.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return HealthCheckResult.Unhealthy("Submission admission control is unavailable or invalid.");
        }
    }
}
