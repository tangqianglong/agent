namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Detached authentication metadata for a Developer verification receipt. The key identifier and
/// trust-bundle sequence are public routing metadata; only the private signing key is secret.
/// </summary>
public sealed record DeveloperReceiptAuthentication(
    string ContractId,
    string Algorithm,
    string KeyId,
    long TrustBundleSequence,
    string SignatureBase64);

/// <summary>
/// Low-sensitivity process-local capability state for Worker readiness. It intentionally excludes
/// key identifiers, file paths, pinned digests, public-key bytes, signatures, and private material.
/// </summary>
public sealed record DeveloperReceiptAuthenticationRuntimeStatus(
    DeveloperReceiptAuthenticationRuntimeCondition Condition,
    long? TrustBundleSequence = null,
    DateTimeOffset? TrustBundleValidUntilUtc = null,
    DateTimeOffset? SigningKeyRevokedAtUtc = null)
{
    public bool Enabled => Condition is not DeveloperReceiptAuthenticationRuntimeCondition.Disabled;

    public bool CanSign =>
        Condition is DeveloperReceiptAuthenticationRuntimeCondition.Ready or
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering;

    public bool TrustBundleCurrentlyValid =>
        Condition is DeveloperReceiptAuthenticationRuntimeCondition.Ready or
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated or
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering or
            DeveloperReceiptAuthenticationRuntimeCondition.SigningKeyInactive;

    public bool SigningKeyActive =>
        Condition is DeveloperReceiptAuthenticationRuntimeCondition.Ready or
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated or
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering;

    public DateTimeOffset? SigningCapabilityValidUntilUtc =>
        Min(TrustBundleValidUntilUtc, SigningKeyRevokedAtUtc);

    private static DateTimeOffset? Min(DateTimeOffset? left, DateTimeOffset? right) =>
        left is null ? right : right is null ? left : left <= right ? left : right;
}

public enum DeveloperReceiptAuthenticationRuntimeCondition
{
    Disabled,
    Ready,
    TrustBundleNotYetValid,
    TrustBundleExpired,
    SigningKeyInactive,
    SigningCapacitySaturated,
    SigningCapacityRecovering,
    Unavailable
}

/// <summary>
/// Signs and verifies domain-separated Developer receipt subjects. Implementations must retain
/// historical public verification keys for rotation while refusing unknown or revoked keys.
/// </summary>
public interface IDeveloperReceiptAuthenticator
{
    bool CanSign { get; }

    DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus();

    DeveloperReceiptAuthentication Sign(
        string receiptDomain,
        ReadOnlySpan<byte> receiptSubject);

    /// <summary>
    /// Signs a receipt subject without forcing a remote KMS/HSM implementation to block a Worker
    /// thread. Existing process-local implementations inherit the synchronous compatibility path;
    /// remote provider adapters should override this member, honor cancellation, and translate only
    /// classified transient provider failures to
    /// <see cref="DeveloperReceiptAuthenticationProviderUnavailableException"/>.
    /// </summary>
    ValueTask<DeveloperReceiptAuthentication> SignAsync(
        string receiptDomain,
        ReadOnlyMemory<byte> receiptSubject,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Sign(receiptDomain, receiptSubject.Span));
    }

    bool Verify(
        string receiptDomain,
        DeveloperReceiptAuthentication authentication,
        ReadOnlySpan<byte> receiptSubject);
}

public sealed class DisabledDeveloperReceiptAuthenticator : IDeveloperReceiptAuthenticator
{
    public static DisabledDeveloperReceiptAuthenticator Instance { get; } = new();

    private DisabledDeveloperReceiptAuthenticator() { }

    public bool CanSign => false;

    public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() =>
        new(DeveloperReceiptAuthenticationRuntimeCondition.Disabled);

    public DeveloperReceiptAuthentication Sign(
        string receiptDomain,
        ReadOnlySpan<byte> receiptSubject) =>
        throw new InvalidOperationException("Developer receipt authentication is disabled.");

    public bool Verify(
        string receiptDomain,
        DeveloperReceiptAuthentication authentication,
        ReadOnlySpan<byte> receiptSubject) => false;
}
