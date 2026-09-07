using System.Security.Cryptography;

namespace CodingAgent.LlmTokenReservationRecovery;

internal sealed record LlmTokenReservationRecoveryPublisherTrust(
    string Repository,
    string WorkflowRef,
    string ProtectedEnvironment,
    byte[] HmacKey);

internal sealed record LlmTokenReservationRecoveryPublisherDecision(
    bool IsAuthorized,
    string Code)
{
    internal static LlmTokenReservationRecoveryPublisherDecision Allow() =>
        new(true, "ProtectedWorkflowPublisherAuthorized");

    internal static LlmTokenReservationRecoveryPublisherDecision Deny(string code) =>
        new(false, code);
}

internal static class LlmTokenReservationRecoveryPublisherPolicy
{
    internal static LlmTokenReservationRecoveryPublisherDecision Authorize(
        LlmTokenReservationRecoveryPublisherAttestation? attestation,
        LlmTokenReservationRecoveryApprovalDocument approvalDocument,
        DateTimeOffset nowUtc,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(approvalDocument);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        if (attestation is null)
            return LlmTokenReservationRecoveryPublisherDecision.Deny("LocalPublisherNotTrusted");

        if (string.Equals(
                attestation.Publisher,
                LlmTokenReservationRecoveryProtocol.LocalPublisher,
                StringComparison.Ordinal))
        {
            return LlmTokenReservationRecoveryPublisherDecision.Deny("LocalPublisherNotTrusted");
        }

        if (!string.Equals(
                attestation.SchemaVersion,
                LlmTokenReservationRecoveryProtocol.PublisherAttestationSchemaVersion,
                StringComparison.Ordinal) ||
            !string.Equals(
                attestation.Publisher,
                LlmTokenReservationRecoveryProtocol.ProtectedWorkflowPublisher,
                StringComparison.Ordinal))
        {
            return LlmTokenReservationRecoveryPublisherDecision.Deny(
                "PublisherAttestationUnsupported");
        }

        if (!TryLoadTrust(getEnvironmentVariable, out var trust))
        {
            return LlmTokenReservationRecoveryPublisherDecision.Deny(
                "TrustedPublisherConfigurationMissingOrInvalid");
        }

        try
        {
            if (!string.Equals(attestation.Repository, trust.Repository, StringComparison.Ordinal) ||
                !string.Equals(attestation.WorkflowRef, trust.WorkflowRef, StringComparison.Ordinal) ||
                !string.Equals(
                    attestation.ProtectedEnvironment,
                    trust.ProtectedEnvironment,
                    StringComparison.Ordinal))
            {
                return LlmTokenReservationRecoveryPublisherDecision.Deny(
                    "PublisherIdentityNotTrusted");
            }

            if (!IsBoundedIdentity(attestation.Repository, 256) ||
                !IsBoundedIdentity(attestation.WorkflowRef, 512) ||
                !IsBoundedIdentity(attestation.ProtectedEnvironment, 128) ||
                !LlmTokenReservationRecoveryProtocol.IsLowercaseSha256(
                    attestation.WorkflowSha256) ||
                attestation.RunId <= 0 ||
                attestation.RunAttempt <= 0)
            {
                return LlmTokenReservationRecoveryPublisherDecision.Deny(
                    "PublisherClaimsInvalid");
            }

            if (!string.Equals(
                    attestation.ApprovalEnvelopeSha256,
                    approvalDocument.Sha256,
                    StringComparison.Ordinal) ||
                attestation.RecoveryId != approvalDocument.Approval.RecoveryId)
            {
                return LlmTokenReservationRecoveryPublisherDecision.Deny(
                    "PublisherApprovalBindingMismatch");
            }

            nowUtc = nowUtc.ToUniversalTime();
            if (attestation.ExpiresAt <= attestation.IssuedAt ||
                attestation.ExpiresAt - attestation.IssuedAt >
                    TimeSpan.FromSeconds(
                        LlmTokenReservationRecoveryProtocol.MaximumPublisherAttestationLifetimeSeconds) ||
                attestation.IssuedAt > nowUtc ||
                nowUtc >= attestation.ExpiresAt)
            {
                return LlmTokenReservationRecoveryPublisherDecision.Deny(
                    "PublisherAttestationExpiredOrInvalid");
            }

            if (!LlmTokenReservationRecoveryProtocol.IsLowercaseSha256(attestation.MacSha256))
            {
                return LlmTokenReservationRecoveryPublisherDecision.Deny(
                    "PublisherAttestationMacInvalid");
            }

            var expectedMac = LlmTokenReservationRecoveryJson.ComputePublisherMacSha256(
                attestation,
                trust.HmacKey);
            var validMac = CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expectedMac),
                Convert.FromHexString(attestation.MacSha256));
            return validMac
                ? LlmTokenReservationRecoveryPublisherDecision.Allow()
                : LlmTokenReservationRecoveryPublisherDecision.Deny(
                    "PublisherAttestationMacInvalid");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(trust.HmacKey);
        }
    }

    private static bool TryLoadTrust(
        Func<string, string?> getEnvironmentVariable,
        out LlmTokenReservationRecoveryPublisherTrust trust)
    {
        trust = default!;
        var repository = getEnvironmentVariable(
            LlmTokenReservationRecoveryProtocol.TrustedRepositoryEnvironmentVariable);
        var workflowRef = getEnvironmentVariable(
            LlmTokenReservationRecoveryProtocol.TrustedWorkflowRefEnvironmentVariable);
        var protectedEnvironment = getEnvironmentVariable(
            LlmTokenReservationRecoveryProtocol.TrustedEnvironmentEnvironmentVariable);
        var encodedKey = getEnvironmentVariable(
            LlmTokenReservationRecoveryProtocol.PublisherHmacKeyEnvironmentVariable);

        if (!IsBoundedIdentity(repository, 256) ||
            !IsBoundedIdentity(workflowRef, 512) ||
            !IsBoundedIdentity(protectedEnvironment, 128) ||
            string.IsNullOrWhiteSpace(encodedKey))
        {
            return false;
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(encodedKey);
        }
        catch (FormatException)
        {
            return false;
        }

        if (key.Length < 32 || key.Length > 64)
        {
            CryptographicOperations.ZeroMemory(key);
            return false;
        }

        trust = new(repository!, workflowRef!, protectedEnvironment!, key);
        return true;
    }

    private static bool IsBoundedIdentity(string? value, int maximumLength) =>
        value is { Length: > 0 } &&
        value.Length <= maximumLength &&
        string.Equals(value, value.Trim(), StringComparison.Ordinal) &&
        value.All(character => character is >= '!' and <= '~');
}
