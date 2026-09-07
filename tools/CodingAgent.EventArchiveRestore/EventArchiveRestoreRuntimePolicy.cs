using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.EventArchive;

namespace CodingAgent.EventArchiveRestore;

internal static class EventArchiveRestoreRuntimePolicyManager
{
    public const string SchemaVersion = "coding-agent-event-archive-restore-runtime-policy/v1";
    private const int MaximumPolicyBytes = 64 * 1024;

    public static async Task<EventArchiveRestoreRuntimePolicy> ReadAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var normalized = EventArchivePathSafety.NormalizePath(path);
        if (!File.Exists(normalized) || Directory.Exists(normalized))
            throw new EventArchiveReadWriteException("The restore runtime policy bundle does not exist as a regular file.");

        var bytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            normalized,
            MaximumPolicyBytes,
            "The restore runtime policy bundle",
            cancellationToken);
        byte[]? bundleHash = null;
        byte[]? claimsBytes = null;
        byte[]? claimsHash = null;
        try
        {
            ValidateEncoding(bytes);
            EventArchiveRestoreRuntimePolicyBundle bundle;
            try
            {
                bundle = JsonSerializer.Deserialize<EventArchiveRestoreRuntimePolicyBundle>(
                    bytes,
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException("The restore runtime policy bundle is empty.");
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException(
                    "The restore runtime policy bundle contains invalid, duplicate, missing, or unknown JSON members.",
                    exception);
            }

            ValidateBundle(bundle);
            bundleHash = SHA256.HashData(bytes);
            claimsBytes = JsonSerializer.SerializeToUtf8Bytes(
                bundle,
                EventArchiveJson.CreatePersistenceOptions());
            claimsHash = SHA256.HashData(claimsBytes);
            return new EventArchiveRestoreRuntimePolicy(
                bundle.SchemaVersion,
                bundle.ImageDigestSha256,
                bundle.ToolArtifactSha256,
                bundle.SandboxPolicySha256,
                bundle.EnvironmentPolicySha256,
                bundle.EgressPolicySha256,
                bundle.WorkloadIdentitySha256,
                bundle.PolicyAttestationSha256,
                Convert.ToHexString(bundleHash),
                Convert.ToHexString(claimsHash));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (bundleHash is not null) CryptographicOperations.ZeroMemory(bundleHash);
            if (claimsBytes is not null) CryptographicOperations.ZeroMemory(claimsBytes);
            if (claimsHash is not null) CryptographicOperations.ZeroMemory(claimsHash);
        }
    }

    public static async Task EnsureStableAsync(
        string path,
        EventArchiveRestoreRuntimePolicy expected,
        CancellationToken cancellationToken)
    {
        var current = await ReadAsync(path, cancellationToken);
        if (!Matches(expected, current))
        {
            throw new EventArchiveIntegrityException(
                "The restore runtime policy bundle changed during the operation.");
        }
    }

    public static bool Validate(EventArchiveRestoreRuntimePolicy? policy)
    {
        if (policy is null ||
            !string.Equals(policy.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !AllDigestsAreValid(policy) ||
            !EventArchiveRestoreEvidenceManager.IsUpperHex(policy.BundleSha256, 32) ||
            !EventArchiveRestoreEvidenceManager.IsUpperHex(policy.ClaimsSha256, 32))
        {
            return false;
        }

        var bundle = new EventArchiveRestoreRuntimePolicyBundle(
            policy.SchemaVersion,
            policy.ImageDigestSha256,
            policy.ToolArtifactSha256,
            policy.SandboxPolicySha256,
            policy.EnvironmentPolicySha256,
            policy.EgressPolicySha256,
            policy.WorkloadIdentitySha256,
            policy.PolicyAttestationSha256);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            bundle,
            EventArchiveJson.CreatePersistenceOptions());
        byte[]? hash = null;
        try
        {
            hash = SHA256.HashData(bytes);
            return EventArchiveCrypto.FixedTimeEqualsHex(
                policy.ClaimsSha256,
                Convert.ToHexString(hash));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (hash is not null) CryptographicOperations.ZeroMemory(hash);
        }
    }

    public static bool Matches(
        EventArchiveRestoreRuntimePolicy? expected,
        EventArchiveRestoreRuntimePolicy? actual) =>
        Validate(expected) &&
        Validate(actual) &&
        EventArchiveCrypto.FixedTimeEqualsHex(expected!.BundleSha256, actual!.BundleSha256) &&
        EventArchiveCrypto.FixedTimeEqualsHex(expected.ClaimsSha256, actual.ClaimsSha256);

    private static void ValidateEncoding(byte[] bytes)
    {
        if (bytes.Length < 2 || bytes[^1] != (byte)'\n' ||
            bytes.AsSpan().Contains((byte)'\r') ||
            bytes.AsSpan().Contains((byte)0) ||
            bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
        {
            throw new EventArchiveIntegrityException(
                "The restore runtime policy bundle must be UTF-8 without BOM, NUL, or CR and must end with LF.");
        }
    }

    private static void ValidateBundle(EventArchiveRestoreRuntimePolicyBundle bundle)
    {
        if (!string.Equals(bundle.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !AllDigestsAreValid(bundle))
        {
            throw new EventArchiveIntegrityException(
                "The restore runtime policy bundle has an unsupported schema or invalid digest claim.");
        }
    }

    private static bool AllDigestsAreValid(EventArchiveRestoreRuntimePolicyBundle bundle) =>
        EventArchiveRestoreEvidenceManager.IsUpperHex(bundle.ImageDigestSha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(bundle.ToolArtifactSha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(bundle.SandboxPolicySha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(bundle.EnvironmentPolicySha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(bundle.EgressPolicySha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(bundle.WorkloadIdentitySha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(bundle.PolicyAttestationSha256, 32);

    private static bool AllDigestsAreValid(EventArchiveRestoreRuntimePolicy policy) =>
        EventArchiveRestoreEvidenceManager.IsUpperHex(policy.ImageDigestSha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(policy.ToolArtifactSha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(policy.SandboxPolicySha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(policy.EnvironmentPolicySha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(policy.EgressPolicySha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(policy.WorkloadIdentitySha256, 32) &&
        EventArchiveRestoreEvidenceManager.IsUpperHex(policy.PolicyAttestationSha256, 32);
}
