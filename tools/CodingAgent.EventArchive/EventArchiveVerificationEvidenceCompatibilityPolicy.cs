using System.Security.Cryptography;
using System.Text.Json;

namespace CodingAgent.EventArchive;

internal static class EventArchiveVerificationEvidenceCompatibilityPolicy
{
    public const string ExternalPolicySchemaVersion =
        "coding-agent-event-archive-verification-evidence-policy/v1";
    public const string BuiltInPolicySchemaVersion =
        "coding-agent-event-archive-verification-evidence-policy/built-in-current-artifact/v1";
    public const string BuiltInMode = "built-in-current-verifier-artifact";
    public const string ExternalMode = "external-reviewed-allowlist";
    private const int MaximumPolicyBytes = 1024 * 1024;
    private static readonly TimeSpan MaximumPolicyLifetime = TimeSpan.FromDays(366);

    public static async Task<EventArchiveVerificationEvidenceCompatibility> EvaluateAsync(
        EventArchiveOptions options,
        EventArchiveVerificationEvidence evidence,
        CancellationToken cancellationToken)
    {
        if (options.VerifierPolicyPath is null)
            return await EvaluateBuiltInAsync(evidence, cancellationToken);

        return await EvaluateExternalAsync(options, evidence, cancellationToken);
    }

    private static async Task<EventArchiveVerificationEvidenceCompatibility> EvaluateBuiltInAsync(
        EventArchiveVerificationEvidence evidence,
        CancellationToken cancellationToken)
    {
        var currentVerifier = await EventArchiveVerificationEvidenceWriter.CreateVerifierIdentityAsync(
            cancellationToken);
        var evidenceSchemaAllowed = IsSupportedEvidenceSchema(evidence.SchemaVersion);
        var manifestSchemaAllowed = IsSupportedManifestSchema(evidence.Subject.ManifestSchemaVersion);
        var verificationSchemaAllowed =
            IsSupportedVerificationSchema(evidence.Verifier.VerificationSchemaVersion) &&
            IsSupportedVerificationSchema(evidence.Verification.SchemaVersion);
        var verifierAllowed = VerifierMatches(evidence.Verifier, currentVerifier);
        var satisfied = evidenceSchemaAllowed && manifestSchemaAllowed &&
                        verificationSchemaAllowed && verifierAllowed;
        return new EventArchiveVerificationEvidenceCompatibility(
            BuiltInMode,
            BuiltInPolicySchemaVersion,
            PolicyId: null,
            currentVerifier.ArtifactSha256,
            ValidFromUtc: null,
            ValidUntilUtc: null,
            PolicyTimeWindowValid: true,
            evidenceSchemaAllowed,
            manifestSchemaAllowed,
            verificationSchemaAllowed,
            verifierAllowed,
            satisfied);
    }

    private static async Task<EventArchiveVerificationEvidenceCompatibility> EvaluateExternalAsync(
        EventArchiveOptions options,
        EventArchiveVerificationEvidence evidence,
        CancellationToken cancellationToken)
    {
        if (options.VerifierPolicySha256 is null)
            throw new EventArchiveIntegrityException("The verifier policy is missing its pinned SHA-256 digest.");
        var policyPath = EventArchivePathSafety.NormalizePath(options.VerifierPolicyPath!);
        if (!File.Exists(policyPath))
            throw new EventArchiveReadWriteException("The verifier policy file does not exist.");
        EventArchivePathSafety.EnsureDetachedFromArchive(
            options.ArchivePath,
            policyPath,
            "The verifier policy");
        if (options.EvidencePath is not null)
        {
            EventArchivePathSafety.EnsureDistinctFiles(
                options.EvidencePath,
                policyPath,
                "The verifier policy must be distinct from detached verification evidence.");
        }
        EventArchivePathSafety.EnsureNoReparsePoints(policyPath, includeLeaf: true);

        var policyBytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            policyPath,
            MaximumPolicyBytes,
            "The verifier policy",
            cancellationToken);
        EventArchiveVerificationEvidencePolicy policy;
        string policySha256;
        try
        {
            policySha256 = Convert.ToHexString(SHA256.HashData(policyBytes));
            if (!EventArchiveCrypto.FixedTimeEqualsHex(options.VerifierPolicySha256, policySha256))
                throw new EventArchiveIntegrityException("The verifier policy SHA-256 does not match its pinned digest.");
            try
            {
                policy = JsonSerializer.Deserialize<EventArchiveVerificationEvidencePolicy>(
                    policyBytes,
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException("The verifier policy is empty.");
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException("The verifier policy contains invalid JSON.", exception);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(policyBytes);
        }

        ValidatePolicy(policy);
        var now = DateTimeOffset.UtcNow;
        var timeWindowValid = now >= policy.ValidFromUtc && now <= policy.ValidUntilUtc;
        var evidenceSchemaAllowed = IsSupportedEvidenceSchema(evidence.SchemaVersion) &&
                                    policy.EvidenceSchemaVersions.Contains(
                                        evidence.SchemaVersion,
                                        StringComparer.Ordinal);
        var manifestSchemaAllowed = IsSupportedManifestSchema(evidence.Subject.ManifestSchemaVersion) &&
                                    policy.ManifestSchemaVersions.Contains(
                                        evidence.Subject.ManifestSchemaVersion,
                                        StringComparer.Ordinal);
        var verificationSchemaAllowed =
            IsSupportedVerificationSchema(evidence.Verifier.VerificationSchemaVersion) &&
            IsSupportedVerificationSchema(evidence.Verification.SchemaVersion) &&
            policy.VerificationSchemaVersions.Contains(
                evidence.Verifier.VerificationSchemaVersion,
                StringComparer.Ordinal) &&
            policy.VerificationSchemaVersions.Contains(
                evidence.Verification.SchemaVersion,
                StringComparer.Ordinal);
        var verifierAllowed = policy.AllowedVerifiers.Any(
            allowed => VerifierMatches(evidence.Verifier, allowed));
        var satisfied = timeWindowValid && evidenceSchemaAllowed && manifestSchemaAllowed &&
                        verificationSchemaAllowed && verifierAllowed;
        return new EventArchiveVerificationEvidenceCompatibility(
            ExternalMode,
            policy.SchemaVersion,
            policy.PolicyId,
            policySha256,
            policy.ValidFromUtc,
            policy.ValidUntilUtc,
            timeWindowValid,
            evidenceSchemaAllowed,
            manifestSchemaAllowed,
            verificationSchemaAllowed,
            verifierAllowed,
            satisfied);
    }

    private static void ValidatePolicy(EventArchiveVerificationEvidencePolicy policy)
    {
        if (!string.Equals(policy.SchemaVersion, ExternalPolicySchemaVersion, StringComparison.Ordinal) ||
            policy.PolicyId == Guid.Empty ||
            policy.ValidFromUtc == default ||
            policy.ValidUntilUtc == default ||
            policy.ValidUntilUtc <= policy.ValidFromUtc ||
            policy.ValidUntilUtc - policy.ValidFromUtc > MaximumPolicyLifetime ||
            !policy.RequireAuthenticatedEvidence ||
            policy.EvidenceSchemaVersions is null ||
            policy.ManifestSchemaVersions is null ||
            policy.VerificationSchemaVersions is null ||
            policy.AllowedVerifiers is null ||
            policy.Limitations is null)
        {
            throw new EventArchiveIntegrityException("The verifier policy has an invalid shape or lifetime.");
        }

        ValidateSchemaAllowlist(
            policy.EvidenceSchemaVersions,
            IsSupportedEvidenceSchema,
            "evidence");
        ValidateSchemaAllowlist(
            policy.ManifestSchemaVersions,
            IsSupportedManifestSchema,
            "manifest");
        ValidateSchemaAllowlist(
            policy.VerificationSchemaVersions,
            IsSupportedVerificationSchema,
            "verification");
        if (policy.AllowedVerifiers.Count is < 1 or > 128 ||
            policy.AllowedVerifiers.Any(verifier => !VerifierShapeIsValid(verifier)) ||
            policy.AllowedVerifiers.Distinct().Count() != policy.AllowedVerifiers.Count)
        {
            throw new EventArchiveIntegrityException("The verifier policy has an invalid verifier allowlist.");
        }
        if (policy.Limitations.Count is < 1 or > 32 ||
            policy.Limitations.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 1024))
        {
            throw new EventArchiveIntegrityException("The verifier policy has invalid limitations.");
        }
    }

    private static void ValidateSchemaAllowlist(
        IReadOnlyList<string> versions,
        Func<string, bool> isSupported,
        string subject)
    {
        if (versions.Count is < 1 or > 8 ||
            versions.Any(version => string.IsNullOrWhiteSpace(version) || !isSupported(version)) ||
            versions.Distinct(StringComparer.Ordinal).Count() != versions.Count)
        {
            throw new EventArchiveIntegrityException(
                $"The verifier policy contains an unsupported or duplicate {subject} schema version.");
        }
    }

    private static bool VerifierShapeIsValid(EventArchiveVerifierIdentity verifier) =>
        IsSupportedVerificationSchema(verifier.VerificationSchemaVersion) &&
        IsBoundedText(verifier.AssemblyName) &&
        IsBoundedText(verifier.InformationalVersion) &&
        IsBoundedText(verifier.ArtifactName) &&
        IsUpperHex(verifier.ArtifactSha256, 32);

    private static bool VerifierMatches(
        EventArchiveVerifierIdentity actual,
        EventArchiveVerifierIdentity allowed) =>
        string.Equals(actual.VerificationSchemaVersion, allowed.VerificationSchemaVersion, StringComparison.Ordinal) &&
        string.Equals(actual.AssemblyName, allowed.AssemblyName, StringComparison.Ordinal) &&
        string.Equals(actual.InformationalVersion, allowed.InformationalVersion, StringComparison.Ordinal) &&
        string.Equals(actual.ArtifactName, allowed.ArtifactName, StringComparison.Ordinal) &&
        EventArchiveCrypto.FixedTimeEqualsHex(actual.ArtifactSha256, allowed.ArtifactSha256);

    private static bool IsBoundedText(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256;

    private static bool IsSupportedEvidenceSchema(string value) =>
        string.Equals(value, EventArchiveVerificationEvidenceWriter.SchemaVersion, StringComparison.Ordinal);

    private static bool IsSupportedManifestSchema(string value) =>
        string.Equals(value, EventArchiveCreator.ManifestSchemaVersion, StringComparison.Ordinal);

    private static bool IsSupportedVerificationSchema(string value) =>
        string.Equals(value, EventArchiveCreator.VerificationSchemaVersion, StringComparison.Ordinal);

    private static bool IsUpperHex(string value, int bytes)
    {
        if (value.Length != bytes * 2) return false;
        foreach (var character in value)
        {
            if (character is >= '0' and <= '9' or >= 'A' and <= 'F') continue;
            return false;
        }
        return true;
    }
}
