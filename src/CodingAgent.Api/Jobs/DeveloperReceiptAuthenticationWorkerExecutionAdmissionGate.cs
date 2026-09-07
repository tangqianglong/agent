using CodingAgent.Api.Health;

namespace CodingAgent.Api.Jobs;

/// <summary>
/// Prevents Worker run and decision loops from claiming new SQL/local work when the process-local
/// Developer receipt signer cannot safely issue the authenticated completion receipts required by
/// the active finish policy.
/// </summary>
internal sealed class DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate(
    DeveloperReceiptAuthenticationCapabilityEvaluator capabilityEvaluator)
    : IWorkerExecutionAdmissionGate
{
    internal static readonly TimeSpan DeniedRetryDelay = TimeSpan.FromSeconds(30);

    public Task<WorkerExecutionAdmissionDecision> CheckAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var evaluation = capabilityEvaluator.Evaluate();
        var decision = evaluation.State switch
        {
            DeveloperReceiptAuthenticationCapabilityState.NotRequired =>
                WorkerExecutionAdmissionDecision.Accepted(
                    "developer-receipt-authentication-not-required"),
            DeveloperReceiptAuthenticationCapabilityState.Ready =>
                WorkerExecutionAdmissionDecision.Accepted(
                    "developer-receipt-authentication-ready"),
            DeveloperReceiptAuthenticationCapabilityState.Expiring => Denied(
                "developer-receipt-authentication-expiring"),
            DeveloperReceiptAuthenticationCapabilityState.TrustBundleNotYetValid => Denied(
                "developer-receipt-authentication-not-yet-valid"),
            DeveloperReceiptAuthenticationCapabilityState.TrustBundleExpired => Denied(
                "developer-receipt-authentication-expired"),
            DeveloperReceiptAuthenticationCapabilityState.SigningKeyInactive => Denied(
                "developer-receipt-authentication-signing-key-inactive"),
            DeveloperReceiptAuthenticationCapabilityState.SigningCapacitySaturated => Denied(
                "developer-receipt-authentication-signing-capacity-saturated"),
            DeveloperReceiptAuthenticationCapabilityState.SigningCapacityRecovering => Denied(
                "developer-receipt-authentication-signing-capacity-recovering"),
            _ => Denied("developer-receipt-authentication-unavailable")
        };
        return Task.FromResult(decision);
    }

    private static WorkerExecutionAdmissionDecision Denied(string reasonCode) =>
        WorkerExecutionAdmissionDecision.Denied(reasonCode, DeniedRetryDelay);
}
