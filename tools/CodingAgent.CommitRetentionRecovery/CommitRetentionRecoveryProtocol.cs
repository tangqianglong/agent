using System.Globalization;
using System.Security.Cryptography;

namespace CodingAgent.CommitRetentionRecovery;

internal static class CommitRetentionRecoveryProtocol
{
    internal const string ApprovalSchemaVersion =
        "coding-agent.commit-retention-recovery-approval/v1";
    internal const string PublisherAttestationSchemaVersion =
        "coding-agent.commit-retention-recovery-publisher-attestation/v1";
    internal const string EvidenceSchemaVersion =
        "coding-agent.commit-retention-recovery-evidence/v1";
    internal const short RecoveryContractVersion = 1;
    internal const string TransportVersion = "openai-transport/v8";
    internal const string HandlerVersion = "semantic-kernel-json/v10";
    internal const string ReplayManifestSha256 =
        "bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec";
    internal const string ProtectedWorkflowPublisher = "github-protected-workflow/v1";
    internal const string LocalPublisher = "local/v1";
    internal const string GetStoredProcedureName =
        "agent.GetRetainedGitReferenceForRecovery";
    internal const string RecordStoredProcedureName =
        "agent.RecordRetainedGitReferenceRecovery";

    internal const string ConnectionStringEnvironmentVariable =
        "CODING_AGENT_COMMIT_RETENTION_RECOVERY_CONNECTION_STRING";
    internal const string PublisherHmacKeyEnvironmentVariable =
        "CODING_AGENT_COMMIT_RETENTION_RECOVERY_PUBLISHER_HMAC_KEY";
    internal const string TrustedRepositoryEnvironmentVariable =
        "CODING_AGENT_COMMIT_RETENTION_RECOVERY_TRUSTED_REPOSITORY";
    internal const string TrustedWorkflowRefEnvironmentVariable =
        "CODING_AGENT_COMMIT_RETENTION_RECOVERY_TRUSTED_WORKFLOW_REF";
    internal const string TrustedEnvironmentEnvironmentVariable =
        "CODING_AGENT_COMMIT_RETENTION_RECOVERY_TRUSTED_ENVIRONMENT";

    internal const int MaximumInputBytes = 64 * 1024;
    internal const int MaximumApprovalLifetimeSeconds = 86400;
    internal const int MaximumPublisherAttestationLifetimeSeconds = 900;
    internal const int MaximumGitOutputCharacters = 64 * 1024;
    internal const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    internal static readonly HashSet<string> AllowedOutcomeCodes = new(StringComparer.Ordinal)
    {
        "reference-already-missing",
        "reference-deleted",
        "reference-moved",
        "repository-safety-check-failed",
        "reference-inspection-failed",
        "delete-conflict",
        "delete-command-failed",
        "delete-outcome-indeterminate",
        "delete-outcome-unverified"
    };

    internal static bool IsLowercaseHex(string? value, params int[] lengths) =>
        value is not null && lengths.Contains(value.Length) &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool IsLowercaseSha256(string? value) => IsLowercaseHex(value, 64);

    internal static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);

    internal static bool TryParseTimestamp(string? value, out DateTimeOffset timestamp)
    {
        if (!DateTimeOffset.TryParseExact(
                value,
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out timestamp))
        {
            return false;
        }

        return string.Equals(value, FormatTimestamp(timestamp), StringComparison.Ordinal);
    }

    internal static bool IsCanonicalGuid(string? value, out Guid guid) =>
        Guid.TryParseExact(value, "D", out guid) &&
        string.Equals(value, guid.ToString("D"), StringComparison.Ordinal);
}

internal enum RecoveryInputFailureKind
{
    Source,
    Conflict
}

internal sealed class RecoveryInputException(
    RecoveryInputFailureKind failureKind,
    string code) : Exception(code)
{
    internal RecoveryInputFailureKind FailureKind { get; } = failureKind;
    internal string Code { get; } = code;
}
