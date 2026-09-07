using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.EventArchive;

namespace CodingAgent.EventArchiveRestore;

/// <summary>
/// Verifies a short-lived, organizational-key-signed DSSE runtime observation. The observation
/// is deliberately separate from the operator-supplied runtime policy: the policy is the
/// expectation, while this artifact is a trusted observer's measurement/result statement.
/// </summary>
internal static class EventArchiveRestoreRuntimeObservationManager
{
    public const string StatementType = "https://in-toto.io/Statement/v1";
    public const string PayloadType = "application/vnd.in-toto+json";
    public const string PredicateType = "urn:coding-agent:event-archive-restore-runtime-observation:v1";
    public const string ObservationSchemaVersion =
        "coding-agent-event-archive-restore-runtime-observation/v1";
    public const string TrustBundleSchemaVersion =
        "coding-agent-event-archive-restore-runtime-observation-trust-bundle/v1";
    public const string Algorithm = "ecdsa-p256-sha256-p1363";
    public const string ObserverType = "kubernetes-pod-status/v1";
    public const string SubjectName = "coding-agent-event-archive-restore-runtime-policy";

    private const string P256Oid = "1.2.840.10045.3.1.7";
    private const int MaximumEnvelopeBytes = 512 * 1024;
    private const int MaximumPayloadBytes = 256 * 1024;
    private const int MaximumTrustBundleBytes = 256 * 1024;
    private const int MaximumTrustedKeys = 32;
    private const int MaximumRevokedObservationIds = 4096;
    private static readonly TimeSpan MaximumObservationLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaximumTrustLifetime = TimeSpan.FromDays(366);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 24
    };

    public static async Task<EventArchiveRestoreRuntimeObservation> ReadVerifiedAsync(
        string envelopePath,
        string trustBundlePath,
        string expectedTrustBundleSha256,
        long minimumObservationSequence,
        long minimumTrustBundleSequence,
        EventArchiveRestoreRuntimePolicy runtimePolicy,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (!EventArchiveRestoreRuntimePolicyManager.Validate(runtimePolicy) ||
            !IsLowerSha256(expectedTrustBundleSha256) ||
            minimumObservationSequence <= 0 ||
            minimumTrustBundleSequence <= 0 ||
            nowUtc.Offset != TimeSpan.Zero)
        {
            throw new EventArchiveIntegrityException(
                "The restore runtime observation verification expectations are invalid.");
        }

        var envelopeBytes = await ReadStrictArtifactAsync(
            envelopePath,
            MaximumEnvelopeBytes,
            "runtime observation DSSE envelope",
            cancellationToken);
        var trustBundleBytes = await ReadStrictArtifactAsync(
            trustBundlePath,
            MaximumTrustBundleBytes,
            "runtime observation trust bundle",
            cancellationToken);
        byte[]? expectedTrustDigest = null;
        byte[]? actualTrustDigest = null;
        byte[]? payloadBytes = null;
        byte[]? signatureBytes = null;
        byte[]? publicKeyBytes = null;
        byte[]? envelopeHash = null;
        byte[]? payloadHash = null;
        try
        {
            expectedTrustDigest = Convert.FromHexString(expectedTrustBundleSha256);
            actualTrustDigest = SHA256.HashData(trustBundleBytes);
            if (!CryptographicOperations.FixedTimeEquals(expectedTrustDigest, actualTrustDigest))
            {
                throw new EventArchiveIntegrityException(
                    "The restore runtime observation trust bundle does not match its pinned SHA-256.");
            }

            EnsureNoDuplicateProperties(envelopeBytes, "runtime observation DSSE envelope");
            EnsureNoDuplicateProperties(trustBundleBytes, "runtime observation trust bundle");
            var envelope = Deserialize<DsseEnvelopeDocument>(
                envelopeBytes,
                "The restore runtime observation DSSE envelope is invalid.");
            var trustBundle = Deserialize<TrustBundleDocument>(
                trustBundleBytes,
                "The restore runtime observation trust bundle is invalid.");

            if (!string.Equals(envelope.PayloadType, PayloadType, StringComparison.Ordinal) ||
                envelope.Signatures is not { Count: 1 } ||
                envelope.Signatures[0] is null ||
                !IsCanonicalKeyId(envelope.Signatures[0]!.KeyId))
            {
                throw new EventArchiveIntegrityException(
                    "The restore runtime observation DSSE envelope shape is invalid.");
            }

            payloadBytes = DecodeCanonicalBase64(envelope.Payload, MaximumPayloadBytes, expectedBytes: null)
                ?? throw new EventArchiveIntegrityException(
                    "The restore runtime observation DSSE payload is not canonical base64.");
            ValidateStrictEncoding(payloadBytes, "runtime observation statement");
            EnsureNoDuplicateProperties(payloadBytes, "runtime observation statement");
            signatureBytes = DecodeCanonicalBase64(
                envelope.Signatures[0]!.Signature,
                maximumBytes: 128,
                expectedBytes: 64)
                ?? throw new EventArchiveIntegrityException(
                    "The restore runtime observation DSSE signature is not canonical P-256 P1363 data.");

            ValidateTrustBundle(
                trustBundle,
                minimumTrustBundleSequence,
                nowUtc);
            var trustedKey = trustBundle.Keys!
                .SingleOrDefault(key => string.Equals(
                    key!.KeyId,
                    envelope.Signatures[0]!.KeyId,
                    StringComparison.Ordinal))
                ?? throw new EventArchiveIntegrityException(
                    "The restore runtime observation signing key is not trusted.");
            ValidateTrustedKeyAtVerificationTime(trustedKey, nowUtc);
            publicKeyBytes = DecodeCanonicalBase64(
                trustedKey.PublicKeySubjectPublicKeyInfoBase64,
                maximumBytes: 1024,
                expectedBytes: null)
                ?? throw new EventArchiveIntegrityException(
                    "The restore runtime observation trust bundle public key is invalid.");
            var computedKeyId = Convert.ToHexString(SHA256.HashData(publicKeyBytes)).ToLowerInvariant();
            if (!FixedTimeLowerHexEquals(computedKeyId, trustedKey.KeyId))
            {
                throw new EventArchiveIntegrityException(
                    "The restore runtime observation trust bundle key ID does not match its public key.");
            }

            VerifyDsseSignature(
                envelope.PayloadType,
                payloadBytes,
                signatureBytes,
                publicKeyBytes);

            var statement = Deserialize<InTotoStatementDocument>(
                payloadBytes,
                "The restore runtime observation statement is invalid.");
            var predicate = ValidateStatementAndPredicate(
                statement,
                trustBundle,
                minimumObservationSequence,
                runtimePolicy,
                nowUtc);

            envelopeHash = SHA256.HashData(envelopeBytes);
            payloadHash = SHA256.HashData(payloadBytes);
            return new EventArchiveRestoreRuntimeObservation(
                predicate.SchemaVersion,
                predicate.ObservationId,
                predicate.ObservationSequence,
                predicate.IssuedAtUtc,
                predicate.ExpiresAtUtc,
                predicate.ObserverType,
                predicate.SourceDocumentSha256,
                Convert.ToHexString(envelopeHash),
                Convert.ToHexString(payloadHash),
                Convert.ToHexString(actualTrustDigest),
                trustBundle.BundleSequence,
                trustedKey.KeyId,
                runtimePolicy.BundleSha256,
                predicate.RuntimePolicyClaimsSha256,
                predicate.Checks!);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(envelopeBytes);
            CryptographicOperations.ZeroMemory(trustBundleBytes);
            Zero(expectedTrustDigest);
            Zero(actualTrustDigest);
            Zero(payloadBytes);
            Zero(signatureBytes);
            Zero(publicKeyBytes);
            Zero(envelopeHash);
            Zero(payloadHash);
        }
    }

    public static async Task EnsureStableAsync(
        string envelopePath,
        string trustBundlePath,
        string expectedTrustBundleSha256,
        long minimumObservationSequence,
        long minimumTrustBundleSequence,
        EventArchiveRestoreRuntimePolicy runtimePolicy,
        EventArchiveRestoreRuntimeObservation expected,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var current = await ReadVerifiedAsync(
            envelopePath,
            trustBundlePath,
            expectedTrustBundleSha256,
            minimumObservationSequence,
            minimumTrustBundleSequence,
            runtimePolicy,
            nowUtc,
            cancellationToken);
        if (!Matches(expected, current))
        {
            throw new EventArchiveIntegrityException(
                "The restore runtime observation changed during the operation.");
        }
    }

    public static bool Validate(EventArchiveRestoreRuntimeObservation? observation)
    {
        if (observation is null ||
            !string.Equals(observation.SchemaVersion, ObservationSchemaVersion, StringComparison.Ordinal) ||
            observation.ObservationId == Guid.Empty ||
            observation.ObservationSequence <= 0 ||
            observation.IssuedAtUtc.Offset != TimeSpan.Zero ||
            observation.ExpiresAtUtc.Offset != TimeSpan.Zero ||
            observation.IssuedAtUtc >= observation.ExpiresAtUtc ||
            observation.ExpiresAtUtc - observation.IssuedAtUtc > MaximumObservationLifetime ||
            !string.Equals(observation.ObserverType, ObserverType, StringComparison.Ordinal) ||
            !IsUpperSha256(observation.SourceDocumentSha256) ||
            !IsUpperSha256(observation.EnvelopeSha256) ||
            !IsUpperSha256(observation.PayloadSha256) ||
            !IsUpperSha256(observation.TrustBundleSha256) ||
            observation.TrustBundleSequence <= 0 ||
            !IsCanonicalKeyId(observation.SigningKeyId) ||
            !IsUpperSha256(observation.RuntimePolicyBundleSha256) ||
            !IsUpperSha256(observation.RuntimePolicyClaimsSha256) ||
            !AllChecksPassed(observation.Checks))
        {
            return false;
        }
        return true;
    }

    public static bool Matches(
        EventArchiveRestoreRuntimeObservation? expected,
        EventArchiveRestoreRuntimeObservation? actual) =>
        Validate(expected) &&
        Validate(actual) &&
        expected!.ObservationId == actual!.ObservationId &&
        expected.ObservationSequence == actual.ObservationSequence &&
        expected.IssuedAtUtc == actual.IssuedAtUtc &&
        expected.ExpiresAtUtc == actual.ExpiresAtUtc &&
        string.Equals(expected.ObserverType, actual.ObserverType, StringComparison.Ordinal) &&
        FixedTimeUpperHexEquals(expected.SourceDocumentSha256, actual.SourceDocumentSha256) &&
        FixedTimeUpperHexEquals(expected.EnvelopeSha256, actual.EnvelopeSha256) &&
        FixedTimeUpperHexEquals(expected.PayloadSha256, actual.PayloadSha256) &&
        FixedTimeUpperHexEquals(expected.TrustBundleSha256, actual.TrustBundleSha256) &&
        expected.TrustBundleSequence == actual.TrustBundleSequence &&
        FixedTimeLowerHexEquals(expected.SigningKeyId, actual.SigningKeyId) &&
        FixedTimeUpperHexEquals(
            expected.RuntimePolicyBundleSha256,
            actual.RuntimePolicyBundleSha256) &&
        FixedTimeUpperHexEquals(
            expected.RuntimePolicyClaimsSha256,
            actual.RuntimePolicyClaimsSha256) &&
        expected.Checks == actual.Checks;

    public static bool BindsPolicy(
        EventArchiveRestoreRuntimeObservation? observation,
        EventArchiveRestoreRuntimePolicy? policy) =>
        Validate(observation) &&
        EventArchiveRestoreRuntimePolicyManager.Validate(policy) &&
        FixedTimeUpperHexEquals(
            observation!.RuntimePolicyBundleSha256,
            policy!.BundleSha256) &&
        FixedTimeUpperHexEquals(
            observation.RuntimePolicyClaimsSha256,
            policy.ClaimsSha256);

    public static byte[] CreateDssePreAuthenticationEncoding(
        string payloadType,
        ReadOnlySpan<byte> payload)
    {
        if (!string.Equals(payloadType, PayloadType, StringComparison.Ordinal) ||
            payload.IsEmpty || payload.Length > MaximumPayloadBytes)
        {
            throw new ArgumentException("The DSSE payload input is invalid.", nameof(payload));
        }

        var prefix = Encoding.ASCII.GetBytes(
            $"DSSEv1 {Encoding.UTF8.GetByteCount(payloadType).ToString(CultureInfo.InvariantCulture)} {payloadType} {payload.Length.ToString(CultureInfo.InvariantCulture)} ");
        var writer = new ArrayBufferWriter<byte>(checked(prefix.Length + payload.Length));
        writer.Write(prefix);
        writer.Write(payload);
        return writer.WrittenSpan.ToArray();
    }

    public static string ComputeKeyId(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo)).ToLowerInvariant();

    private static RuntimeObservationPredicateDocument ValidateStatementAndPredicate(
        InTotoStatementDocument statement,
        TrustBundleDocument trustBundle,
        long minimumObservationSequence,
        EventArchiveRestoreRuntimePolicy runtimePolicy,
        DateTimeOffset nowUtc)
    {
        if (!string.Equals(statement.Type, StatementType, StringComparison.Ordinal) ||
            !string.Equals(statement.PredicateType, PredicateType, StringComparison.Ordinal) ||
            statement.Subject is not { Count: 1 } ||
            statement.Subject[0] is null ||
            !string.Equals(statement.Subject[0]!.Name, SubjectName, StringComparison.Ordinal) ||
            statement.Subject[0]!.Digest is null ||
            !IsLowerSha256(statement.Subject[0]!.Digest!.Sha256) ||
            !FixedTimeMixedHexEquals(
                statement.Subject[0]!.Digest!.Sha256,
                runtimePolicy.BundleSha256) ||
            statement.Predicate is null)
        {
            throw new EventArchiveIntegrityException(
                "The restore runtime observation in-toto statement does not bind the expected runtime policy.");
        }

        var predicate = statement.Predicate;
        if (!string.Equals(predicate.SchemaVersion, ObservationSchemaVersion, StringComparison.Ordinal) ||
            predicate.ObservationId == Guid.Empty ||
            predicate.ObservationSequence < minimumObservationSequence ||
            predicate.ObservationSequence < trustBundle.MinimumObservationSequence ||
            trustBundle.RevokedObservationIds!.Contains(predicate.ObservationId) ||
            predicate.IssuedAtUtc.Offset != TimeSpan.Zero ||
            predicate.ExpiresAtUtc.Offset != TimeSpan.Zero ||
            predicate.IssuedAtUtc > nowUtc ||
            predicate.ExpiresAtUtc < nowUtc ||
            predicate.IssuedAtUtc >= predicate.ExpiresAtUtc ||
            predicate.ExpiresAtUtc - predicate.IssuedAtUtc > MaximumObservationLifetime ||
            !string.Equals(predicate.ObserverType, ObserverType, StringComparison.Ordinal) ||
            !IsUpperSha256(predicate.SourceDocumentSha256) ||
            !AllChecksPassed(predicate.Checks) ||
            !ObservedClaimsMatchPolicy(predicate, runtimePolicy))
        {
            throw new EventArchiveIntegrityException(
                "The restore runtime observation predicate is invalid, stale, revoked, incomplete, or mismatched.");
        }
        return predicate;
    }

    private static bool ObservedClaimsMatchPolicy(
        RuntimeObservationPredicateDocument predicate,
        EventArchiveRestoreRuntimePolicy policy) =>
        FixedTimeUpperHexEquals(predicate.RuntimePolicyClaimsSha256, policy.ClaimsSha256) &&
        FixedTimeUpperHexEquals(predicate.ImageDigestSha256, policy.ImageDigestSha256) &&
        FixedTimeUpperHexEquals(predicate.ToolArtifactSha256, policy.ToolArtifactSha256) &&
        FixedTimeUpperHexEquals(predicate.SandboxPolicySha256, policy.SandboxPolicySha256) &&
        FixedTimeUpperHexEquals(predicate.EnvironmentPolicySha256, policy.EnvironmentPolicySha256) &&
        FixedTimeUpperHexEquals(predicate.EgressPolicySha256, policy.EgressPolicySha256) &&
        FixedTimeUpperHexEquals(predicate.WorkloadIdentitySha256, policy.WorkloadIdentitySha256) &&
        FixedTimeUpperHexEquals(
            predicate.PolicyAttestationSha256,
            policy.PolicyAttestationSha256);

    private static bool AllChecksPassed(EventArchiveRestoreRuntimeObservationChecks? checks) =>
        checks is not null &&
        checks.ImageDigestObserved &&
        checks.ToolArtifactVerified &&
        checks.SandboxPolicyObserved &&
        checks.EnvironmentPolicyObserved &&
        checks.EgressPolicyObserved &&
        checks.WorkloadIdentityVerified &&
        checks.PolicyAttestationVerified &&
        checks.ReadOnlyMountProbePassed &&
        checks.SentinelSecretProbePassed &&
        checks.DenyEgressProbePassed;

    private static void ValidateTrustBundle(
        TrustBundleDocument trustBundle,
        long minimumTrustBundleSequence,
        DateTimeOffset nowUtc)
    {
        if (!string.Equals(
                trustBundle.SchemaVersion,
                TrustBundleSchemaVersion,
                StringComparison.Ordinal) ||
            trustBundle.BundleSequence < minimumTrustBundleSequence ||
            trustBundle.MinimumObservationSequence <= 0 ||
            trustBundle.ValidFromUtc.Offset != TimeSpan.Zero ||
            trustBundle.ValidUntilUtc.Offset != TimeSpan.Zero ||
            trustBundle.ValidFromUtc > nowUtc ||
            trustBundle.ValidUntilUtc < nowUtc ||
            trustBundle.ValidFromUtc >= trustBundle.ValidUntilUtc ||
            trustBundle.ValidUntilUtc - trustBundle.ValidFromUtc > MaximumTrustLifetime ||
            trustBundle.Keys is not { Count: > 0 and <= MaximumTrustedKeys } ||
            trustBundle.Keys.Any(key => key is null) ||
            trustBundle.RevokedObservationIds is null ||
            trustBundle.RevokedObservationIds.Count > MaximumRevokedObservationIds ||
            trustBundle.RevokedObservationIds.Any(id => id == Guid.Empty) ||
            trustBundle.RevokedObservationIds.Distinct().Count() !=
            trustBundle.RevokedObservationIds.Count)
        {
            throw new EventArchiveIntegrityException(
                "The restore runtime observation trust bundle policy is invalid or stale.");
        }

        var keyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in trustBundle.Keys!)
        {
            if (!IsCanonicalKeyId(key!.KeyId) ||
                !keyIds.Add(key.KeyId) ||
                !string.Equals(key.Algorithm, Algorithm, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(key.PublicKeySubjectPublicKeyInfoBase64) ||
                key.ValidFromUtc.Offset != TimeSpan.Zero ||
                key.ValidUntilUtc.Offset != TimeSpan.Zero ||
                key.ValidFromUtc >= key.ValidUntilUtc ||
                key.ValidUntilUtc - key.ValidFromUtc > MaximumTrustLifetime ||
                (key.RevokedAtUtc is DateTimeOffset revokedAt &&
                 (revokedAt.Offset != TimeSpan.Zero ||
                  revokedAt < key.ValidFromUtc ||
                  revokedAt > key.ValidUntilUtc)))
            {
                throw new EventArchiveIntegrityException(
                    "The restore runtime observation trust bundle contains an invalid key.");
            }
        }
    }

    private static void ValidateTrustedKeyAtVerificationTime(
        TrustedKeyDocument key,
        DateTimeOffset nowUtc)
    {
        if (key.ValidFromUtc > nowUtc || key.ValidUntilUtc < nowUtc ||
            (key.RevokedAtUtc is DateTimeOffset revokedAt && revokedAt <= nowUtc))
        {
            throw new EventArchiveIntegrityException(
                "The restore runtime observation signing key is not currently valid.");
        }
    }

    private static void VerifyDsseSignature(
        string payloadType,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> publicKey)
    {
        byte[]? pae = null;
        byte[]? canonicalPublicKey = null;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out var bytesRead);
            var parameters = key.ExportParameters(includePrivateParameters: false);
            canonicalPublicKey = key.ExportSubjectPublicKeyInfo();
            if (bytesRead != publicKey.Length ||
                !CryptographicOperations.FixedTimeEquals(canonicalPublicKey, publicKey) ||
                !string.Equals(parameters.Curve.Oid.Value, P256Oid, StringComparison.Ordinal) ||
                parameters.Q.X is not { Length: 32 } ||
                parameters.Q.Y is not { Length: 32 })
            {
                throw new EventArchiveIntegrityException(
                    "The restore runtime observation public key is not canonical P-256 SPKI.");
            }

            pae = CreateDssePreAuthenticationEncoding(payloadType, payload);
            if (!key.VerifyData(
                    pae,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                throw new EventArchiveIntegrityException(
                    "The restore runtime observation DSSE signature is invalid.");
            }
        }
        catch (EventArchiveIntegrityException)
        {
            throw;
        }
        catch (CryptographicException exception)
        {
            throw new EventArchiveIntegrityException(
                "The restore runtime observation trust key cannot be imported or verified.",
                exception);
        }
        finally
        {
            Zero(pae);
            Zero(canonicalPublicKey);
        }
    }

    private static async Task<byte[]> ReadStrictArtifactAsync(
        string path,
        int maximumBytes,
        string artifactKind,
        CancellationToken cancellationToken)
    {
        var normalized = EventArchivePathSafety.NormalizePath(path);
        if (!File.Exists(normalized) || Directory.Exists(normalized))
        {
            throw new EventArchiveReadWriteException(
                $"The restore {artifactKind} does not exist as a regular file.");
        }
        var bytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            normalized,
            maximumBytes,
            $"The restore {artifactKind}",
            cancellationToken);
        try
        {
            ValidateStrictEncoding(bytes, artifactKind);
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    private static void ValidateStrictEncoding(byte[] bytes, string artifactKind)
    {
        if (bytes.Length < 2 ||
            bytes[^1] != (byte)'\n' ||
            bytes.AsSpan().Contains((byte)'\r') ||
            bytes.AsSpan().Contains((byte)0) ||
            bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
        {
            throw new EventArchiveIntegrityException(
                $"The restore {artifactKind} must be UTF-8 without BOM, NUL, or CR and must end with LF.");
        }
        try
        {
            _ = new UTF8Encoding(false, true).GetCharCount(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new EventArchiveIntegrityException(
                $"The restore {artifactKind} must contain valid UTF-8.",
                exception);
        }
    }

    private static T Deserialize<T>(ReadOnlySpan<byte> bytes, string message)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions)
                ?? throw new EventArchiveIntegrityException(message);
        }
        catch (JsonException exception)
        {
            throw new EventArchiveIntegrityException(message, exception);
        }
    }

    private static void EnsureNoDuplicateProperties(byte[] bytes, string artifactKind)
    {
        try
        {
            using var document = JsonDocument.Parse(
                bytes,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = JsonOptions.MaxDepth
                });
            EnsureNoDuplicateProperties(document.RootElement, artifactKind);
        }
        catch (EventArchiveIntegrityException)
        {
            throw;
        }
        catch (JsonException exception)
        {
            throw new EventArchiveIntegrityException(
                $"The restore {artifactKind} contains invalid JSON.",
                exception);
        }
    }

    private static void EnsureNoDuplicateProperties(JsonElement element, string artifactKind)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        throw new EventArchiveIntegrityException(
                            $"The restore {artifactKind} contains a duplicate JSON property.");
                    }
                    EnsureNoDuplicateProperties(property.Value, artifactKind);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    EnsureNoDuplicateProperties(item, artifactKind);
                break;
        }
    }

    private static byte[]? DecodeCanonicalBase64(
        string? value,
        int maximumBytes,
        int? expectedBytes)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumBytes * 2)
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
        if (bytes.Length <= 0 || bytes.Length > maximumBytes ||
            (expectedBytes is int exact && bytes.Length != exact) ||
            !string.Equals(Convert.ToBase64String(bytes), value, StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(bytes);
            return null;
        }
        return bytes;
    }

    private static bool IsUpperSha256(string? value) =>
        EventArchiveRestoreEvidenceManager.IsUpperHex(value, 32);

    private static bool IsLowerSha256(string? value) =>
        value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsCanonicalKeyId(string? value) => IsLowerSha256(value);

    private static bool FixedTimeUpperHexEquals(string left, string right) =>
        IsUpperSha256(left) &&
        IsUpperSha256(right) &&
        CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left),
            Convert.FromHexString(right));

    private static bool FixedTimeLowerHexEquals(string left, string right) =>
        IsLowerSha256(left) &&
        IsLowerSha256(right) &&
        CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left),
            Convert.FromHexString(right));

    private static bool FixedTimeMixedHexEquals(string lower, string upper) =>
        IsLowerSha256(lower) &&
        IsUpperSha256(upper) &&
        CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(lower),
            Convert.FromHexString(upper));

    private static void Zero(byte[]? bytes)
    {
        if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
    }

    private sealed class DsseEnvelopeDocument
    {
        public string PayloadType { get; init; } = string.Empty;
        public string Payload { get; init; } = string.Empty;
        public IReadOnlyList<DsseSignatureDocument?>? Signatures { get; init; }
    }

    private sealed class DsseSignatureDocument
    {
        [JsonPropertyName("keyid")]
        public string KeyId { get; init; } = string.Empty;

        [JsonPropertyName("sig")]
        public string Signature { get; init; } = string.Empty;
    }

    private sealed class InTotoStatementDocument
    {
        [JsonPropertyName("_type")]
        public string Type { get; init; } = string.Empty;

        public IReadOnlyList<InTotoSubjectDocument?>? Subject { get; init; }
        public string PredicateType { get; init; } = string.Empty;
        public RuntimeObservationPredicateDocument? Predicate { get; init; }
    }

    private sealed class InTotoSubjectDocument
    {
        public string Name { get; init; } = string.Empty;
        public InTotoDigestDocument? Digest { get; init; }
    }

    private sealed class InTotoDigestDocument
    {
        public string Sha256 { get; init; } = string.Empty;
    }

    private sealed class RuntimeObservationPredicateDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;
        public Guid ObservationId { get; init; }
        public long ObservationSequence { get; init; }
        public DateTimeOffset IssuedAtUtc { get; init; }
        public DateTimeOffset ExpiresAtUtc { get; init; }
        public string ObserverType { get; init; } = string.Empty;
        public string SourceDocumentSha256 { get; init; } = string.Empty;
        public string RuntimePolicyClaimsSha256 { get; init; } = string.Empty;
        public string ImageDigestSha256 { get; init; } = string.Empty;
        public string ToolArtifactSha256 { get; init; } = string.Empty;
        public string SandboxPolicySha256 { get; init; } = string.Empty;
        public string EnvironmentPolicySha256 { get; init; } = string.Empty;
        public string EgressPolicySha256 { get; init; } = string.Empty;
        public string WorkloadIdentitySha256 { get; init; } = string.Empty;
        public string PolicyAttestationSha256 { get; init; } = string.Empty;
        public EventArchiveRestoreRuntimeObservationChecks? Checks { get; init; }
    }

    private sealed class TrustBundleDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;
        public long BundleSequence { get; init; }
        public long MinimumObservationSequence { get; init; }
        public DateTimeOffset ValidFromUtc { get; init; }
        public DateTimeOffset ValidUntilUtc { get; init; }
        public IReadOnlyList<TrustedKeyDocument?>? Keys { get; init; }
        public IReadOnlyList<Guid>? RevokedObservationIds { get; init; }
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

