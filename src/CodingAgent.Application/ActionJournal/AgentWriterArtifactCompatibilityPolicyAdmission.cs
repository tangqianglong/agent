using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodingAgent.Application.ActionJournal;

public enum AgentWriterArtifactCompatibilityTrustFailureCode
{
    SignatureRequired,
    SignatureTooLarge,
    TrustBundleRequired,
    TrustBundleTooLarge,
    InvalidPinnedTrustBundleDigest,
    TrustBundleDigestMismatch,
    InvalidSignatureEnvelope,
    DuplicateSignatureProperty,
    UnsupportedSignatureAlgorithm,
    InvalidTrustBundleJson,
    DuplicateTrustBundleProperty,
    InvalidTrustBundle,
    TrustBundleNotYetValid,
    TrustBundleExpired,
    TrustBundleSequenceBelowMinimum,
    UnknownKeyId,
    KeyNotYetValid,
    KeyExpired,
    KeyRevoked,
    PolicyRevoked,
    SignatureInvalid,
    PolicySequenceBelowMinimum
}

public sealed class AgentWriterArtifactCompatibilityTrustException(
    AgentWriterArtifactCompatibilityTrustFailureCode failureCode)
    : Exception($"Writer artifact compatibility trust validation failed: {failureCode}.")
{
    public AgentWriterArtifactCompatibilityTrustFailureCode FailureCode { get; } = failureCode;
}

/// <summary>
/// Stable offline-signing protocol for reviewed cross-artifact compatibility policies. The
/// signature input is a custom, length-prefixed, domain-separated encoding; it is inspired by
/// DSSE pre-authentication encoding but is intentionally not DSSE wire-compatible.
/// </summary>
public static class AgentWriterArtifactCompatibilitySignatureProtocol
{
    public const string CurrentSignatureEnvelopeSchemaVersion =
        "coding-agent-writer-artifact-compatibility-signature/v1";
    public const string CurrentTrustBundleSchemaVersion =
        "coding-agent-writer-artifact-compatibility-trust-bundle/v1";
    public const string Algorithm = "ecdsa-p256-sha256-p1363";
    public const int MaximumSignatureEnvelopeBytes = 16 * 1024;
    public const int MaximumTrustBundleBytes = 256 * 1024;
    public const int MaximumTrustedKeys = 32;
    public const int MaximumRevokedPolicyIds = 4096;

    private static ReadOnlySpan<byte> Domain =>
        "CODING-AGENT-WRITER-ARTIFACT-COMPATIBILITY-SIGNATURE-V1"u8;

    public static byte[] CreateSignatureInput(
        ReadOnlySpan<byte> exactPolicyBytes,
        string keyId)
    {
        if (exactPolicyBytes.Length is <= 0 or > AgentWriterArtifactCompatibilityPolicy.MaximumPolicyBytes)
            throw new ArgumentOutOfRangeException(nameof(exactPolicyBytes));
        if (!IsCanonicalKeyId(keyId))
            throw new ArgumentException("Key ID must be a canonical lowercase SHA-256 value.", nameof(keyId));

        var writer = new ArrayBufferWriter<byte>(
            checked(Domain.Length + exactPolicyBytes.Length + 512));
        WriteField(writer, Domain);
        WriteField(writer, Encoding.UTF8.GetBytes(CurrentSignatureEnvelopeSchemaVersion));
        WriteField(writer, Encoding.UTF8.GetBytes(AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion));
        WriteField(writer, Encoding.UTF8.GetBytes(Algorithm));
        WriteField(writer, Encoding.ASCII.GetBytes(keyId));
        WriteField(writer, exactPolicyBytes);
        return writer.WrittenSpan.ToArray();
    }

    public static string ComputeKeyId(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo)).ToLowerInvariant();

    internal static bool IsCanonicalKeyId(string? value) =>
        value is { Length: 64 } &&
        value.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void WriteField(ArrayBufferWriter<byte> writer, ReadOnlySpan<byte> value)
    {
        var lengthBytes = Encoding.ASCII.GetBytes(
            value.Length.ToString(CultureInfo.InvariantCulture));
        Write(writer, lengthBytes);
        Write(writer, ":"u8);
        Write(writer, value);
    }

    private static void Write(ArrayBufferWriter<byte> writer, ReadOnlySpan<byte> value)
    {
        value.CopyTo(writer.GetSpan(value.Length));
        writer.Advance(value.Length);
    }
}

/// <summary>
/// Verifies a detached policy signature against an immutable, digest-pinned public trust bundle
/// and control-plane monotonic sequence floors before a reviewed allowlist can be constructed.
/// Runtime components never need access to an offline signing private key.
/// </summary>
public static class AgentWriterArtifactCompatibilityPolicyAdmission
{
    private const string P256Oid = "1.2.840.10045.3.1.7";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static AgentWriterArtifactCompatibilityPolicy VerifyAndLoad(
        ReadOnlySpan<byte> policyBytes,
        string expectedPolicySha256,
        ReadOnlySpan<byte> signatureEnvelopeBytes,
        ReadOnlySpan<byte> trustBundleBytes,
        string expectedTrustBundleSha256,
        long minimumPolicySequence,
        long minimumTrustBundleSequence,
        AgentWriterArtifactIdentity currentTarget,
        DateTimeOffset nowUtc)
    {
        AgentWriterArtifactCompatibilityPolicy.VerifyContentAddress(
            policyBytes,
            expectedPolicySha256);

        if (signatureEnvelopeBytes.IsEmpty)
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.SignatureRequired);
        if (signatureEnvelopeBytes.Length >
            AgentWriterArtifactCompatibilitySignatureProtocol.MaximumSignatureEnvelopeBytes)
        {
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.SignatureTooLarge);
        }
        if (trustBundleBytes.IsEmpty)
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.TrustBundleRequired);
        if (trustBundleBytes.Length >
            AgentWriterArtifactCompatibilitySignatureProtocol.MaximumTrustBundleBytes)
        {
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.TrustBundleTooLarge);
        }
        if (!AgentWriterArtifactIdentityProtocol.IsCanonicalSha256(expectedTrustBundleSha256))
        {
            throw Failure(
                AgentWriterArtifactCompatibilityTrustFailureCode.InvalidPinnedTrustBundleDigest);
        }
        if (minimumPolicySequence <= 0 || minimumTrustBundleSequence <= 0 ||
            !AgentWriterArtifactIdentityProtocol.IsValid(currentTarget) ||
            nowUtc.Offset != TimeSpan.Zero)
        {
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundle);
        }

        var expectedTrustDigest = Convert.FromHexString(expectedTrustBundleSha256);
        var actualTrustDigest = SHA256.HashData(trustBundleBytes);
        if (!CryptographicOperations.FixedTimeEquals(expectedTrustDigest, actualTrustDigest))
        {
            throw Failure(
                AgentWriterArtifactCompatibilityTrustFailureCode.TrustBundleDigestMismatch);
        }

        var signatureEnvelope = ParseSignatureEnvelope(signatureEnvelopeBytes);
        var trustBundle = ParseTrustBundle(trustBundleBytes);
        ValidateTrustBundle(trustBundle, minimumTrustBundleSequence, nowUtc);

        if (!string.Equals(
                signatureEnvelope.PolicySchemaVersion,
                AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion,
                StringComparison.Ordinal))
        {
            throw Failure(
                AgentWriterArtifactCompatibilityTrustFailureCode.InvalidSignatureEnvelope);
        }
        if (!string.Equals(
                signatureEnvelope.Algorithm,
                AgentWriterArtifactCompatibilitySignatureProtocol.Algorithm,
                StringComparison.Ordinal))
        {
            throw Failure(
                AgentWriterArtifactCompatibilityTrustFailureCode.UnsupportedSignatureAlgorithm);
        }
        if (!AgentWriterArtifactCompatibilitySignatureProtocol.IsCanonicalKeyId(
                signatureEnvelope.KeyId))
        {
            throw Failure(
                AgentWriterArtifactCompatibilityTrustFailureCode.InvalidSignatureEnvelope);
        }

        var signature = DecodeCanonicalBase64(signatureEnvelope.SignatureBase64, expectedBytes: 64)
            ?? throw Failure(
                AgentWriterArtifactCompatibilityTrustFailureCode.InvalidSignatureEnvelope);

        var trustedKey = trustBundle.Keys!
            .SingleOrDefault(key => key is not null && string.Equals(
                key.KeyId,
                signatureEnvelope.KeyId,
                StringComparison.Ordinal));
        if (trustedKey is null)
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.UnknownKeyId);
        if (nowUtc < trustedKey.ValidFromUtc)
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.KeyNotYetValid);
        if (nowUtc > trustedKey.ValidUntilUtc)
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.KeyExpired);
        if (trustedKey.RevokedAtUtc is DateTimeOffset revokedAtUtc && nowUtc >= revokedAtUtc)
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.KeyRevoked);

        var publicKeyBytes = DecodeCanonicalBase64(
            trustedKey.PublicKeySubjectPublicKeyInfoBase64,
            expectedBytes: null)
            ?? throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundle);
        if (publicKeyBytes.Length is <= 0 or > 1024 ||
            !string.Equals(
                AgentWriterArtifactCompatibilitySignatureProtocol.ComputeKeyId(publicKeyBytes),
                trustedKey.KeyId,
                StringComparison.Ordinal))
        {
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundle);
        }

        VerifySignature(policyBytes, signatureEnvelope.KeyId, signature, publicKeyBytes);

        var policy = AgentWriterArtifactCompatibilityPolicy.LoadVerified(
            policyBytes,
            currentTarget,
            nowUtc);
        if (trustBundle.RevokedPolicyIds!.Contains(policy.PolicyId!.Value))
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.PolicyRevoked);

        var effectiveMinimumPolicySequence = Math.Max(
            minimumPolicySequence,
            trustBundle.MinimumPolicySequence);
        if (policy.PolicySequence < effectiveMinimumPolicySequence)
        {
            throw Failure(
                AgentWriterArtifactCompatibilityTrustFailureCode.PolicySequenceBelowMinimum);
        }

        return policy;
    }

    private static SignatureEnvelopeDocument ParseSignatureEnvelope(ReadOnlySpan<byte> bytes)
    {
        EnsureNoDuplicateProperties(
            bytes,
            AgentWriterArtifactCompatibilityTrustFailureCode.InvalidSignatureEnvelope,
            AgentWriterArtifactCompatibilityTrustFailureCode.DuplicateSignatureProperty);
        try
        {
            var document = JsonSerializer.Deserialize<SignatureEnvelopeDocument>(bytes, SerializerOptions)
                ?? throw Failure(
                    AgentWriterArtifactCompatibilityTrustFailureCode.InvalidSignatureEnvelope);
            if (!string.Equals(
                    document.SchemaVersion,
                    AgentWriterArtifactCompatibilitySignatureProtocol.CurrentSignatureEnvelopeSchemaVersion,
                    StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(document.PolicySchemaVersion) ||
                string.IsNullOrWhiteSpace(document.Algorithm) ||
                string.IsNullOrWhiteSpace(document.KeyId) ||
                string.IsNullOrWhiteSpace(document.SignatureBase64))
            {
                throw Failure(
                    AgentWriterArtifactCompatibilityTrustFailureCode.InvalidSignatureEnvelope);
            }
            return document;
        }
        catch (AgentWriterArtifactCompatibilityTrustException)
        {
            throw;
        }
        catch (JsonException)
        {
            throw Failure(
                AgentWriterArtifactCompatibilityTrustFailureCode.InvalidSignatureEnvelope);
        }
    }

    private static TrustBundleDocument ParseTrustBundle(ReadOnlySpan<byte> bytes)
    {
        EnsureNoDuplicateProperties(
            bytes,
            AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundleJson,
            AgentWriterArtifactCompatibilityTrustFailureCode.DuplicateTrustBundleProperty);
        try
        {
            return JsonSerializer.Deserialize<TrustBundleDocument>(bytes, SerializerOptions)
                ?? throw Failure(
                    AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundle);
        }
        catch (AgentWriterArtifactCompatibilityTrustException)
        {
            throw;
        }
        catch (JsonException)
        {
            throw Failure(
                AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundleJson);
        }
    }

    private static void ValidateTrustBundle(
        TrustBundleDocument bundle,
        long minimumTrustBundleSequence,
        DateTimeOffset nowUtc)
    {
        if (!string.Equals(
                bundle.SchemaVersion,
                AgentWriterArtifactCompatibilitySignatureProtocol.CurrentTrustBundleSchemaVersion,
                StringComparison.Ordinal) ||
            bundle.BundleSequence <= 0 ||
            bundle.MinimumPolicySequence <= 0 ||
            bundle.ValidFromUtc.Offset != TimeSpan.Zero ||
            bundle.ValidUntilUtc.Offset != TimeSpan.Zero ||
            bundle.ValidFromUtc >= bundle.ValidUntilUtc ||
            bundle.Keys is not
            {
                Count: > 0 and <= AgentWriterArtifactCompatibilitySignatureProtocol.MaximumTrustedKeys
            } ||
            bundle.RevokedPolicyIds is null ||
            bundle.RevokedPolicyIds.Count >
            AgentWriterArtifactCompatibilitySignatureProtocol.MaximumRevokedPolicyIds ||
            bundle.RevokedPolicyIds.Any(policyId => policyId == Guid.Empty) ||
            bundle.RevokedPolicyIds.Distinct().Count() != bundle.RevokedPolicyIds.Count)
        {
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundle);
        }
        if (bundle.BundleSequence < minimumTrustBundleSequence)
        {
            throw Failure(
                AgentWriterArtifactCompatibilityTrustFailureCode.TrustBundleSequenceBelowMinimum);
        }
        if (nowUtc < bundle.ValidFromUtc)
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.TrustBundleNotYetValid);
        if (nowUtc > bundle.ValidUntilUtc)
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.TrustBundleExpired);

        var keyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in bundle.Keys)
        {
            if (key is null ||
                !AgentWriterArtifactCompatibilitySignatureProtocol.IsCanonicalKeyId(key.KeyId) ||
                !keyIds.Add(key.KeyId) ||
                !string.Equals(
                    key.Algorithm,
                    AgentWriterArtifactCompatibilitySignatureProtocol.Algorithm,
                    StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(key.PublicKeySubjectPublicKeyInfoBase64) ||
                key.ValidFromUtc.Offset != TimeSpan.Zero ||
                key.ValidUntilUtc.Offset != TimeSpan.Zero ||
                key.ValidFromUtc >= key.ValidUntilUtc ||
                (key.RevokedAtUtc is DateTimeOffset revokedAt &&
                 (revokedAt.Offset != TimeSpan.Zero ||
                  revokedAt < key.ValidFromUtc ||
                  revokedAt > key.ValidUntilUtc)))
            {
                throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundle);
            }
        }
    }

    private static void VerifySignature(
        ReadOnlySpan<byte> policyBytes,
        string keyId,
        ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> publicKeyBytes)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKeyBytes, out var bytesRead);
            var parameters = key.ExportParameters(includePrivateParameters: false);
            if (bytesRead != publicKeyBytes.Length ||
                !string.Equals(parameters.Curve.Oid.Value, P256Oid, StringComparison.Ordinal) ||
                parameters.Q.X is not { Length: 32 } ||
                parameters.Q.Y is not { Length: 32 })
            {
                throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundle);
            }

            var input = AgentWriterArtifactCompatibilitySignatureProtocol.CreateSignatureInput(
                policyBytes,
                keyId);
            if (!key.VerifyData(
                    input,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.SignatureInvalid);
            }
        }
        catch (AgentWriterArtifactCompatibilityTrustException)
        {
            throw;
        }
        catch (CryptographicException)
        {
            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundle);
        }
    }

    private static byte[]? DecodeCanonicalBase64(string? value, int? expectedBytes)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096)
            return null;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return null;
        }

        if ((expectedBytes is int length && bytes.Length != length) ||
            !string.Equals(Convert.ToBase64String(bytes), value, StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(bytes);
            return null;
        }
        return bytes;
    }

    private static void EnsureNoDuplicateProperties(
        ReadOnlySpan<byte> bytes,
        AgentWriterArtifactCompatibilityTrustFailureCode invalidJsonCode,
        AgentWriterArtifactCompatibilityTrustFailureCode duplicatePropertyCode)
    {
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(
                bytes.ToArray(),
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 16
                });
        }
        catch (JsonException)
        {
            throw Failure(invalidJsonCode);
        }

        using (json)
        {
            EnsureNoDuplicateProperties(json.RootElement, duplicatePropertyCode);
        }
    }

    private static void EnsureNoDuplicateProperties(
        JsonElement element,
        AgentWriterArtifactCompatibilityTrustFailureCode duplicatePropertyCode)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                        throw Failure(duplicatePropertyCode);
                    EnsureNoDuplicateProperties(property.Value, duplicatePropertyCode);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    EnsureNoDuplicateProperties(item, duplicatePropertyCode);
                break;
        }
    }

    private static AgentWriterArtifactCompatibilityTrustException Failure(
        AgentWriterArtifactCompatibilityTrustFailureCode code) => new(code);

    private sealed class SignatureEnvelopeDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;
        public string PolicySchemaVersion { get; init; } = string.Empty;
        public string Algorithm { get; init; } = string.Empty;
        public string KeyId { get; init; } = string.Empty;
        public string SignatureBase64 { get; init; } = string.Empty;
    }

    private sealed class TrustBundleDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;
        public long BundleSequence { get; init; }
        public long MinimumPolicySequence { get; init; }
        public DateTimeOffset ValidFromUtc { get; init; }
        public DateTimeOffset ValidUntilUtc { get; init; }
        public IReadOnlyList<TrustedKeyDocument?>? Keys { get; init; }
        public IReadOnlyList<Guid>? RevokedPolicyIds { get; init; }
    }

    private sealed class TrustedKeyDocument
    {
        public string KeyId { get; init; } = string.Empty;
        public string Algorithm { get; init; } = string.Empty;
        public string PublicKeySubjectPublicKeyInfoBase64 { get; init; } = string.Empty;
        public DateTimeOffset ValidFromUtc { get; init; }
        public DateTimeOffset ValidUntilUtc { get; init; }
        public DateTimeOffset? RevokedAtUtc { get; init; }
    }
}

