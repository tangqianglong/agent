using CodingAgent.Application.ActionJournal;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

internal sealed class DeveloperReceiptAuthenticationHealthCheck(
    DeveloperReceiptAuthenticationCapabilityEvaluator capabilityEvaluator)
    : IHealthCheck
{
    private const string NotRequiredDescription =
        "Authenticated Developer receipts are not required by the active finish policy.";
    private const string UnavailableDescription =
        "Developer receipt authentication is required but signing capability is unavailable.";
    private const string NotYetValidDescription =
        "Developer receipt trust is not yet valid for signing.";
    private const string ExpiredDescription =
        "Developer receipt trust has expired and cannot sign new receipts.";
    private const string InactiveKeyDescription =
        "Developer receipt signing capability is inactive.";
    private const string SaturatedCapacityDescription =
        "Developer receipt signing capacity is retained by abandoned provider operations; new work is drained.";
    private const string RecoveringCapacityDescription =
        "Developer receipt signing capacity has returned but is still inside the monotonic recovery stability window.";
    private const string ExpiringDescription =
        "Developer receipt signing capability is approaching expiration or scheduled revocation; rotate material and restart the Worker.";
    private const string HealthyDescription =
        "Developer receipt signing capability is active.";

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var evaluation = capabilityEvaluator.Evaluate();
        var data = evaluation.RuntimeStatus is { } status ? CreateData(status) : null;
        var result = evaluation.State switch
        {
            DeveloperReceiptAuthenticationCapabilityState.NotRequired =>
                HealthCheckResult.Healthy(NotRequiredDescription),
            DeveloperReceiptAuthenticationCapabilityState.Ready =>
                HealthCheckResult.Healthy(HealthyDescription, data),
            DeveloperReceiptAuthenticationCapabilityState.Expiring =>
                HealthCheckResult.Degraded(ExpiringDescription, data: data),
            DeveloperReceiptAuthenticationCapabilityState.TrustBundleNotYetValid =>
                HealthCheckResult.Unhealthy(NotYetValidDescription, data: data),
            DeveloperReceiptAuthenticationCapabilityState.TrustBundleExpired =>
                HealthCheckResult.Unhealthy(ExpiredDescription, data: data),
            DeveloperReceiptAuthenticationCapabilityState.SigningKeyInactive =>
                HealthCheckResult.Unhealthy(InactiveKeyDescription, data: data),
            DeveloperReceiptAuthenticationCapabilityState.SigningCapacitySaturated =>
                HealthCheckResult.Unhealthy(SaturatedCapacityDescription, data: data),
            DeveloperReceiptAuthenticationCapabilityState.SigningCapacityRecovering =>
                HealthCheckResult.Unhealthy(RecoveringCapacityDescription, data: data),
            _ => HealthCheckResult.Unhealthy(UnavailableDescription, data: data)
        };
        return Task.FromResult(result);
    }

    private static IReadOnlyDictionary<string, object> CreateData(
        DeveloperReceiptAuthenticationRuntimeStatus status) =>
        new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["enabled"] = status.Enabled,
            ["canSign"] = status.CanSign,
            ["trustBundleCurrentlyValid"] = status.TrustBundleCurrentlyValid,
            ["signingKeyActive"] = status.SigningKeyActive,
            ["trustBundleSequence"] = status.TrustBundleSequence ?? 0
        };
}
