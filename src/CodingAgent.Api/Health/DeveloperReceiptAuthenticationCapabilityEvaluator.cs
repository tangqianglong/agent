using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;

namespace CodingAgent.Api.Health;

internal enum DeveloperReceiptAuthenticationCapabilityState
{
    NotRequired,
    Ready,
    Expiring,
    TrustBundleNotYetValid,
    TrustBundleExpired,
    SigningKeyInactive,
    SigningCapacitySaturated,
    SigningCapacityRecovering,
    Unavailable
}

internal sealed record DeveloperReceiptAuthenticationCapabilityEvaluation(
    DeveloperReceiptAuthenticationCapabilityState State,
    DeveloperReceiptAuthenticationRuntimeStatus? RuntimeStatus = null)
{
    public bool CanAcceptNewWork =>
        State is DeveloperReceiptAuthenticationCapabilityState.NotRequired or
            DeveloperReceiptAuthenticationCapabilityState.Ready;
}

/// <summary>
/// Produces the shared, low-sensitivity Developer receipt signing-capability decision used by both
/// Worker readiness and pre-claim runtime admission. It deliberately performs no synthetic signing.
/// </summary>
internal sealed class DeveloperReceiptAuthenticationCapabilityEvaluator(
    IDeveloperReceiptAuthenticator authenticator,
    AgentOptions agentOptions,
    DeveloperReceiptAuthenticationOptions authenticationOptions,
    TimeProvider timeProvider,
    DeveloperReceiptAuthenticationConfigurationSnapshot? configurationSnapshot = null)
{
    private readonly int _expirationWarningSeconds =
        (configurationSnapshot ?? new(authenticationOptions)).ExpirationWarningSeconds;

    public DeveloperReceiptAuthenticationCapabilityEvaluation Evaluate()
    {
        if (!agentOptions.RequireAuthenticatedDeveloperVerificationBeforeFinish)
        {
            return new DeveloperReceiptAuthenticationCapabilityEvaluation(
                DeveloperReceiptAuthenticationCapabilityState.NotRequired);
        }

        try
        {
            var status = authenticator.GetRuntimeStatus();
            return status.Condition switch
            {
                DeveloperReceiptAuthenticationRuntimeCondition.Disabled or
                DeveloperReceiptAuthenticationRuntimeCondition.Unavailable =>
                    Unavailable(status),
                DeveloperReceiptAuthenticationRuntimeCondition.TrustBundleNotYetValid =>
                    new(DeveloperReceiptAuthenticationCapabilityState.TrustBundleNotYetValid, status),
                DeveloperReceiptAuthenticationRuntimeCondition.TrustBundleExpired =>
                    new(DeveloperReceiptAuthenticationCapabilityState.TrustBundleExpired, status),
                DeveloperReceiptAuthenticationRuntimeCondition.SigningKeyInactive =>
                    new(DeveloperReceiptAuthenticationCapabilityState.SigningKeyInactive, status),
                DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated =>
                    new(DeveloperReceiptAuthenticationCapabilityState.SigningCapacitySaturated, status),
                DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering =>
                    new(DeveloperReceiptAuthenticationCapabilityState.SigningCapacityRecovering, status),
                DeveloperReceiptAuthenticationRuntimeCondition.Ready => EvaluateReady(status),
                _ => Unavailable(status)
            };
        }
        catch (Exception)
        {
            return Unavailable();
        }
    }

    private DeveloperReceiptAuthenticationCapabilityEvaluation EvaluateReady(
        DeveloperReceiptAuthenticationRuntimeStatus status)
    {
        if (!status.CanSign ||
            !status.TrustBundleCurrentlyValid ||
            !status.SigningKeyActive ||
            status.SigningCapabilityValidUntilUtc is not { } validUntilUtc)
        {
            return Unavailable(status);
        }

        var remaining = validUntilUtc - timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return new DeveloperReceiptAuthenticationCapabilityEvaluation(
                DeveloperReceiptAuthenticationCapabilityState.TrustBundleExpired,
                status);
        }

        if (remaining <= TimeSpan.FromSeconds(_expirationWarningSeconds))
        {
            return new DeveloperReceiptAuthenticationCapabilityEvaluation(
                DeveloperReceiptAuthenticationCapabilityState.Expiring,
                status);
        }

        return new DeveloperReceiptAuthenticationCapabilityEvaluation(
            DeveloperReceiptAuthenticationCapabilityState.Ready,
            status);
    }

    private static DeveloperReceiptAuthenticationCapabilityEvaluation Unavailable(
        DeveloperReceiptAuthenticationRuntimeStatus? status = null) =>
        new(DeveloperReceiptAuthenticationCapabilityState.Unavailable, status);
}
