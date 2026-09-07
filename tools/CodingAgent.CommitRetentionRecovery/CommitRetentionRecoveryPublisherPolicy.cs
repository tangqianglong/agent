using System.Security.Cryptography;

namespace CodingAgent.CommitRetentionRecovery;

internal sealed record CommitRetentionRecoveryPublisherTrust(
    string Repository,
    string WorkflowRef,
    string ProtectedEnvironment,
    byte[] HmacKey);

internal sealed record CommitRetentionRecoveryPublisherDecision(
    bool IsAuthorized,
    string Code)
{
    internal static CommitRetentionRecoveryPublisherDecision Allow() =>
        new(true, "ProtectedWorkflowPublisherAuthorized");

    internal static CommitRetentionRecoveryPublisherDecision Deny(string code) =>
        new(false, code);
}

internal static class CommitRetentionRecoveryPublisherPolicy
{
    internal static CommitRetentionRecoveryPublisherDecision Authorize(
        CommitRetentionRecoveryPublisherAttestation? attestation,
        CommitRetentionRecoveryApprovalDocument approvalDocument,
        DateTimeOffset nowUtc,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(approvalDocument);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        if (attestation is null)
            return CommitRetentionRecoveryPublisherDecision.Deny("LocalPublisherNotTrusted");

        if (string.Equals(
                attestation.Publisher,
                CommitRetentionRecoveryProtocol.LocalPublisher,
                StringComparison.Ordinal))
        {
            return CommitRetentionRecoveryPublisherDecision.Deny("LocalPublisherNotTrusted");
        }

        if (!string.Equals(
                attestation.SchemaVersion,
                CommitRetentionRecoveryProtocol.PublisherAttestationSchemaVersion,
                StringComparison.Ordinal) ||
            !string.Equals(
                attestation.Publisher,
                CommitRetentionRecoveryProtocol.ProtectedWorkflowPublisher,
                StringComparison.Ordinal))
        {
            return CommitRetentionRecoveryPublisherDecision.Deny(
                "PublisherAttestationUnsupported");
        }

        if (!TryLoadTrust(getEnvironmentVariable, out var trust))
        {
            return CommitRetentionRecoveryPublisherDecision.Deny(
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
                return CommitRetentionRecoveryPublisherDecision.Deny(
                    "PublisherIdentityNotTrusted");
            }

            if (!IsBoundedIdentity(attestation.Repository, 256) ||
                !IsBoundedIdentity(attestation.WorkflowRef, 512) ||
                !IsBoundedIdentity(attestation.ProtectedEnvironment, 128) ||
                !CommitRetentionRecoveryProtocol.IsLowercaseSha256(
                    attestation.WorkflowSha256) ||
                attestation.RunId <= 0 ||
                attestation.RunAttempt <= 0)
            {
                return CommitRetentionRecoveryPublisherDecision.Deny(
                    "PublisherClaimsInvalid");
            }

            if (!string.Equals(
                    attestation.ApprovalEnvelopeSha256,
                    approvalDocument.Sha256,
                    StringComparison.Ordinal) ||
                attestation.RecoveryId != approvalDocument.Approval.RecoveryId)
            {
                return CommitRetentionRecoveryPublisherDecision.Deny(
                    "PublisherApprovalBindingMismatch");
            }

            nowUtc = nowUtc.ToUniversalTime();
            if (attestation.ExpiresAt <= attestation.IssuedAt ||
                attestation.ExpiresAt - attestation.IssuedAt >
                    TimeSpan.FromSeconds(
                        CommitRetentionRecoveryProtocol.MaximumPublisherAttestationLifetimeSeconds) ||
                attestation.IssuedAt > nowUtc ||
                nowUtc >= attestation.ExpiresAt)
            {
                return CommitRetentionRecoveryPublisherDecision.Deny(
                    "PublisherAttestationExpiredOrInvalid");
            }

            if (!CommitRetentionRecoveryProtocol.IsLowercaseSha256(attestation.MacSha256))
            {
                return CommitRetentionRecoveryPublisherDecision.Deny(
                    "PublisherAttestationMacInvalid");
            }

            var expectedMac = CommitRetentionRecoveryJson.ComputePublisherMacSha256(
                attestation,
                trust.HmacKey);
            var validMac = CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expectedMac),
                Convert.FromHexString(attestation.MacSha256));
            return validMac
                ? CommitRetentionRecoveryPublisherDecision.Allow()
                : CommitRetentionRecoveryPublisherDecision.Deny(
                    "PublisherAttestationMacInvalid");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(trust.HmacKey);
        }
    }

    private static bool TryLoadTrust(
        Func<string, string?> getEnvironmentVariable,
        out CommitRetentionRecoveryPublisherTrust trust)
    {
        trust = default!;
        var repository = getEnvironmentVariable(
            CommitRetentionRecoveryProtocol.TrustedRepositoryEnvironmentVariable);
        var workflowRef = getEnvironmentVariable(
            CommitRetentionRecoveryProtocol.TrustedWorkflowRefEnvironmentVariable);
        var protectedEnvironment = getEnvironmentVariable(
            CommitRetentionRecoveryProtocol.TrustedEnvironmentEnvironmentVariable);
        var encodedKey = getEnvironmentVariable(
            CommitRetentionRecoveryProtocol.PublisherHmacKeyEnvironmentVariable);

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
