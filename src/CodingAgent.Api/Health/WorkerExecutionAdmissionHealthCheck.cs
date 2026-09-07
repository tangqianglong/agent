using CodingAgent.Api.Jobs;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

internal sealed class WorkerExecutionAdmissionHealthCheck : IHealthCheck
{
    internal const string HealthyDescription =
        "Worker execution admission authority accepts new work.";
    internal const string TimeoutDescription =
        "Worker execution admission authority exceeded its bounded deadline.";
    internal const string UnavailableDescription =
        "Worker execution admission authority is unavailable.";
    internal const string InvalidDecisionDescription =
        "Worker execution admission authority returned an invalid decision.";
    internal const string DeniedDescription =
        "Worker execution admission authority denied new work.";
    internal const string FailedDescription =
        "Worker execution admission authority check failed.";

    private readonly IWorkerExecutionAdmissionGate _gate;

    public WorkerExecutionAdmissionHealthCheck(IWorkerExecutionAdmissionGate gate)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        WorkerExecutionAdmissionDecision decision;
        try
        {
            decision = WorkerExecutionAdmissionDecision.FailClosedIfInvalid(
                await _gate.CheckAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return HealthCheckResult.Unhealthy(FailedDescription);
        }

        if (decision.CanAcceptWork)
            return HealthCheckResult.Healthy(HealthyDescription);

        return decision.ReasonCode switch
        {
            BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode =>
                HealthCheckResult.Unhealthy(TimeoutDescription),
            "runtime-gate-unavailable" =>
                HealthCheckResult.Unhealthy(UnavailableDescription),
            WorkerExecutionAdmissionDecision.InvalidDecisionReasonCode =>
                HealthCheckResult.Unhealthy(InvalidDecisionDescription),
            _ => HealthCheckResult.Unhealthy(DeniedDescription)
        };
    }
}
