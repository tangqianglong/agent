using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;

namespace CodingAgent.Application.ActionJournal;

public sealed record CommandTargetEnvironmentAttestation(
    short SchemaVersion,
    Guid AttestationId,
    long AttestationSequence,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string TargetImageDigest,
    short TargetWriterArtifactSchemaVersion,
    string TargetWriterArtifactSha256,
    string ReplayManifestSha256,
    CommandTargetEnvironmentDescriptor Descriptor);

public enum CommandTargetEnvironmentAttestationTrustFailureCode
{
    AttestationRequired,
    AttestationTooLarge,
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
    AttestationRevoked,
    SignatureInvalid,
    InvalidAttestation,
    AttestationNotYetValid,
    AttestationExpired,
    AttestationSequenceBelowMinimum,
    TargetImageMismatch
}

public sealed class CommandTargetEnvironmentAttestationTrustException(
    CommandTargetEnvironmentAttestationTrustFailureCode failureCode)
    : Exception($"Command target-environment attestation trust validation failed: {failureCode}.")
{
    public CommandTargetEnvironmentAttestationTrustFailureCode FailureCode { get; } = failureCode;
}

/// <summary>
/// Stable detached-signature protocol for an exact command target-environment attestation. The
/// input is length-prefixed and domain-separated. It is inspired by DSSE pre-authentication
/// encoding, but is intentionally not DSSE or in-toto wire-compatible.
/// </summary>
public static class CommandTargetEnvironmentAttestationSignatureProtocol
{
    public const short CurrentAttestationSchemaVersion = 2;
    public const string CurrentSignatureEnvelopeSchemaVersion =
        "coding-agent-command-target-environment-signature/v1";
    public const string CurrentTrustBundleSchemaVersion =
        "coding-agent-command-target-environment-trust-bundle/v1";
    public const string Algorithm = "ecdsa-p256-sha256-p1363";
    public const int MaximumAttestationBytes = 256 * 1024;
    public const int MaximumSignatureEnvelopeBytes = 16 * 1024;
    public const int MaximumTrustBundleBytes = 256 * 1024;
    public const int MaximumTrustedKeys = 32;
    public const int MaximumRevokedAttestationIds = 4096;

    private static ReadOnlySpan<byte> Domain =>
        "CODING-AGENT-COMMAND-TARGET-ENVIRONMENT-SIGNATURE-V1"u8;

    public static byte[] CreateSignatureInput(
        ReadOnlySpan<byte> exactAttestationBytes,
        string keyId)
    {
        if (exactAttestationBytes.Length is <= 0 or > MaximumAttestationBytes)
            throw new ArgumentOutOfRangeException(nameof(exactAttestationBytes));
        if (!IsCanonicalKeyId(keyId))
            throw new ArgumentException("Key ID must be a canonical lowercase SHA-256 value.", nameof(keyId));

        var writer = new ArrayBufferWriter<byte>(
            checked(Domain.Length + exactAttestationBytes.Length + 512));
        WriteField(writer, Domain);
        WriteField(writer, Encoding.UTF8.GetBytes(CurrentSignatureEnvelopeSchemaVersion));
        WriteField(
            writer,
            Encoding.ASCII.GetBytes(
                CurrentAttestationSchemaVersion.ToString(CultureInfo.InvariantCulture)));
        WriteField(writer, Encoding.UTF8.GetBytes(Algorithm));
        WriteField(writer, Encoding.ASCII.GetBytes(keyId));
        WriteField(writer, exactAttestationBytes);
        return writer.WrittenSpan.ToArray();
    }

    public static string ComputeKeyId(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo)).ToLowerInvariant();

    public static bool IsCanonicalTargetImageDigest(string? value) =>
        value is { Length: 71 } &&
        value.StartsWith("sha256:", StringComparison.Ordinal) &&
        CommandCaptureContract.IsLowerSha256(value[7..]);

    internal static bool IsCanonicalKeyId(string? value) =>
        value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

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
/// Verifies a detached target attestation against a digest-pinned public trust bundle and external
/// monotonic sequence floors. Runtime components only import public keys; signing keys remain
/// offline. The exact attestation bytes are authenticated before their claims are admitted.
/// </summary>
public static class CommandTargetEnvironmentAttestationAdmission
{
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private static readonly TimeSpan MaximumAttestationLifetime = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };

    public static void Verify(
        ReadOnlySpan<byte> exactAttestationBytes,
        CommandTargetEnvironmentAttestation attestation,
        ReadOnlySpan<byte> signatureEnvelopeBytes,
        ReadOnlySpan<byte> trustBundleBytes,
        string expectedTrustBundleSha256,
        string expectedTargetImageDigest,
        long minimumAttestationSequence,
        long minimumTrustBundleSequence,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(attestation);

        if (exactAttestationBytes.IsEmpty)
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.AttestationRequired);
        if (exactAttestationBytes.Length >
            CommandTargetEnvironmentAttestationSignatureProtocol.MaximumAttestationBytes)
        {
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.AttestationTooLarge);
        }
        if (signatureEnvelopeBytes.IsEmpty)
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.SignatureRequired);
        if (signatureEnvelopeBytes.Length >
            CommandTargetEnvironmentAttestationSignatureProtocol.MaximumSignatureEnvelopeBytes)
        {
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.SignatureTooLarge);
        }
        if (trustBundleBytes.IsEmpty)
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleRequired);
        if (trustBundleBytes.Length >
            CommandTargetEnvironmentAttestationSignatureProtocol.MaximumTrustBundleBytes)
        {
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleTooLarge);
        }
        if (!CommandCaptureContract.IsLowerSha256(expectedTrustBundleSha256))
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.InvalidPinnedTrustBundleDigest);
        }
        if (!CommandTargetEnvironmentAttestationSignatureProtocol.IsCanonicalTargetImageDigest(
                expectedTargetImageDigest) ||
            minimumAttestationSequence <= 0 ||
            minimumTrustBundleSequence <= 0 ||
            nowUtc.Offset != TimeSpan.Zero)
        {
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.InvalidAttestation);
        }

        var expectedTrustDigest = Convert.FromHexString(expectedTrustBundleSha256);
        var actualTrustDigest = SHA256.HashData(trustBundleBytes);
        if (!CryptographicOperations.FixedTimeEquals(expectedTrustDigest, actualTrustDigest))
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleDigestMismatch);
        }

        var signatureEnvelope = ParseSignatureEnvelope(signatureEnvelopeBytes);
        var trustBundle = ParseTrustBundle(trustBundleBytes);
        ValidateTrustBundle(trustBundle, minimumTrustBundleSequence, nowUtc);

        if (signatureEnvelope.AttestationSchemaVersion !=
            CommandTargetEnvironmentAttestationSignatureProtocol.CurrentAttestationSchemaVersion)
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.InvalidSignatureEnvelope);
        }
        if (!string.Equals(
                signatureEnvelope.Algorithm,
                CommandTargetEnvironmentAttestationSignatureProtocol.Algorithm,
                StringComparison.Ordinal))
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.UnsupportedSignatureAlgorithm);
        }
        if (!CommandTargetEnvironmentAttestationSignatureProtocol.IsCanonicalKeyId(
                signatureEnvelope.KeyId))
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.InvalidSignatureEnvelope);
        }

        var signature = DecodeCanonicalBase64(signatureEnvelope.SignatureBase64, expectedBytes: 64)
            ?? throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.InvalidSignatureEnvelope);

        var trustedKey = trustBundle.Keys!
            .SingleOrDefault(key => key is not null && string.Equals(
                key.KeyId,
                signatureEnvelope.KeyId,
                StringComparison.Ordinal));
        if (trustedKey is null)
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.UnknownKeyId);
        if (nowUtc < trustedKey.ValidFromUtc)
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.KeyNotYetValid);
        if (nowUtc > trustedKey.ValidUntilUtc)
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.KeyExpired);
        if (trustedKey.RevokedAtUtc is DateTimeOffset revokedAtUtc && nowUtc >= revokedAtUtc)
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.KeyRevoked);

        var publicKeyBytes = DecodeCanonicalBase64(
            trustedKey.PublicKeySubjectPublicKeyInfoBase64,
            expectedBytes: null)
            ?? throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.InvalidTrustBundle);
        if (publicKeyBytes.Length is <= 0 or > 1024 ||
            !string.Equals(
                CommandTargetEnvironmentAttestationSignatureProtocol.ComputeKeyId(publicKeyBytes),
                trustedKey.KeyId,
                StringComparison.Ordinal))
        {
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.InvalidTrustBundle);
        }

        VerifySignature(
            exactAttestationBytes,
            signatureEnvelope.KeyId,
            signature,
            publicKeyBytes);
        ValidateAttestation(
            attestation,
            trustBundle,
            expectedTargetImageDigest,
            minimumAttestationSequence,
            nowUtc);
    }

    private static void ValidateAttestation(
        CommandTargetEnvironmentAttestation attestation,
        TrustBundleDocument trustBundle,
        string expectedTargetImageDigest,
        long minimumAttestationSequence,
        DateTimeOffset nowUtc)
    {
        if (attestation.SchemaVersion !=
                CommandTargetEnvironmentAttestationSignatureProtocol.CurrentAttestationSchemaVersion ||
            attestation.AttestationId == Guid.Empty ||
            attestation.AttestationSequence <= 0 ||
            attestation.IssuedAtUtc.Offset != TimeSpan.Zero ||
            attestation.ExpiresAtUtc.Offset != TimeSpan.Zero ||
            attestation.IssuedAtUtc >= attestation.ExpiresAtUtc ||
            attestation.ExpiresAtUtc - attestation.IssuedAtUtc > MaximumAttestationLifetime ||
            !CommandTargetEnvironmentAttestationSignatureProtocol.IsCanonicalTargetImageDigest(
                attestation.TargetImageDigest) ||
            attestation.Descriptor is null)
        {
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.InvalidAttestation);
        }
        if (nowUtc < attestation.IssuedAtUtc)
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.AttestationNotYetValid);
        }
        if (nowUtc > attestation.ExpiresAtUtc)
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.AttestationExpired);
        if (trustBundle.RevokedAttestationIds!.Contains(attestation.AttestationId))
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.AttestationRevoked);
        }

        var effectiveMinimumAttestationSequence = Math.Max(
            minimumAttestationSequence,
            trustBundle.MinimumAttestationSequence);
        if (attestation.AttestationSequence < effectiveMinimumAttestationSequence)
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.AttestationSequenceBelowMinimum);
        }

        var descriptorDigest = TryGetDescriptorTargetImageDigest(attestation.Descriptor);
        if (!FixedTimeImageDigestEquals(attestation.TargetImageDigest, expectedTargetImageDigest) ||
            descriptorDigest is null ||
            !FixedTimeImageDigestEquals(attestation.TargetImageDigest, descriptorDigest))
        {
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.TargetImageMismatch);
        }
    }

    private static string? TryGetDescriptorTargetImageDigest(
        CommandTargetEnvironmentDescriptor descriptor)
    {
        if (!string.Equals(
                descriptor.ConfiguredBackend,
                DurableCommandExecutionContractProtocol.DockerBackend,
                StringComparison.Ordinal) ||
            descriptor.Host is null ||
            descriptor.Docker is null ||
            !AgentExecutionOptions.IsDigestPinnedDockerImage(descriptor.Docker.DockerImage))
        {
            return null;
        }

        var separator = descriptor.Docker.DockerImage.LastIndexOf("@sha256:", StringComparison.Ordinal);
        if (separator < 0)
            return null;
        var digest = "sha256:" + descriptor.Docker.DockerImage[(separator + 8)..];
        return CommandTargetEnvironmentAttestationSignatureProtocol.IsCanonicalTargetImageDigest(digest)
            ? digest
            : null;
    }

    private static SignatureEnvelopeDocument ParseSignatureEnvelope(ReadOnlySpan<byte> bytes)
    {
        EnsureNoDuplicateProperties(
            bytes,
            CommandTargetEnvironmentAttestationTrustFailureCode.InvalidSignatureEnvelope,
            CommandTargetEnvironmentAttestationTrustFailureCode.DuplicateSignatureProperty);
        try
        {
            var document = JsonSerializer.Deserialize<SignatureEnvelopeDocument>(bytes, SerializerOptions)
                ?? throw Failure(
                    CommandTargetEnvironmentAttestationTrustFailureCode.InvalidSignatureEnvelope);
            if (!string.Equals(
                    document.SchemaVersion,
                    CommandTargetEnvironmentAttestationSignatureProtocol.CurrentSignatureEnvelopeSchemaVersion,
                    StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(document.Algorithm) ||
                string.IsNullOrWhiteSpace(document.KeyId) ||
                string.IsNullOrWhiteSpace(document.SignatureBase64))
            {
                throw Failure(
                    CommandTargetEnvironmentAttestationTrustFailureCode.InvalidSignatureEnvelope);
            }
            return document;
        }
        catch (CommandTargetEnvironmentAttestationTrustException)
        {
            throw;
        }
        catch (JsonException)
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.InvalidSignatureEnvelope);
        }
    }

    private static TrustBundleDocument ParseTrustBundle(ReadOnlySpan<byte> bytes)
    {
        EnsureNoDuplicateProperties(
            bytes,
            CommandTargetEnvironmentAttestationTrustFailureCode.InvalidTrustBundleJson,
            CommandTargetEnvironmentAttestationTrustFailureCode.DuplicateTrustBundleProperty);
        try
        {
            return JsonSerializer.Deserialize<TrustBundleDocument>(bytes, SerializerOptions)
                ?? throw Failure(
                    CommandTargetEnvironmentAttestationTrustFailureCode.InvalidTrustBundle);
        }
        catch (CommandTargetEnvironmentAttestationTrustException)
        {
            throw;
        }
        catch (JsonException)
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.InvalidTrustBundleJson);
        }
    }

    private static void ValidateTrustBundle(
        TrustBundleDocument bundle,
        long minimumTrustBundleSequence,
        DateTimeOffset nowUtc)
    {
        if (!string.Equals(
                bundle.SchemaVersion,
                CommandTargetEnvironmentAttestationSignatureProtocol.CurrentTrustBundleSchemaVersion,
                StringComparison.Ordinal) ||
            bundle.BundleSequence <= 0 ||
            bundle.MinimumAttestationSequence <= 0 ||
            bundle.ValidFromUtc.Offset != TimeSpan.Zero ||
            bundle.ValidUntilUtc.Offset != TimeSpan.Zero ||
            bundle.ValidFromUtc >= bundle.ValidUntilUtc ||
            bundle.Keys is not
            {
                Count: > 0 and <= CommandTargetEnvironmentAttestationSignatureProtocol.MaximumTrustedKeys
            } ||
            bundle.RevokedAttestationIds is null ||
            bundle.RevokedAttestationIds.Count >
                CommandTargetEnvironmentAttestationSignatureProtocol.MaximumRevokedAttestationIds ||
            bundle.RevokedAttestationIds.Any(attestationId => attestationId == Guid.Empty) ||
            bundle.RevokedAttestationIds.Distinct().Count() != bundle.RevokedAttestationIds.Count)
        {
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.InvalidTrustBundle);
        }
        if (bundle.BundleSequence < minimumTrustBundleSequence)
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleSequenceBelowMinimum);
        }
        if (nowUtc < bundle.ValidFromUtc)
        {
            throw Failure(
                CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleNotYetValid);
        }
        if (nowUtc > bundle.ValidUntilUtc)
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleExpired);

        var keyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in bundle.Keys)
        {
            if (key is null ||
                !CommandTargetEnvironmentAttestationSignatureProtocol.IsCanonicalKeyId(key.KeyId) ||
                !keyIds.Add(key.KeyId) ||
                !string.Equals(
                    key.Algorithm,
                    CommandTargetEnvironmentAttestationSignatureProtocol.Algorithm,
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
                throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.InvalidTrustBundle);
            }
        }
    }

    private static void VerifySignature(
        ReadOnlySpan<byte> attestationBytes,
        string keyId,
        ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> publicKeyBytes)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKeyBytes, out var bytesRead);
            var parameters = key.ExportParameters(includePrivateParameters: false);
            var canonicalPublicKey = key.ExportSubjectPublicKeyInfo();
            if (bytesRead != publicKeyBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(canonicalPublicKey, publicKeyBytes) ||
                !string.Equals(parameters.Curve.Oid.Value, P256Oid, StringComparison.Ordinal) ||
                parameters.Q.X is not { Length: 32 } ||
                parameters.Q.Y is not { Length: 32 })
            {
                throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.InvalidTrustBundle);
            }

            var input = CommandTargetEnvironmentAttestationSignatureProtocol.CreateSignatureInput(
                attestationBytes,
                keyId);
            if (!key.VerifyData(
                    input,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.SignatureInvalid);
            }
        }
        catch (CommandTargetEnvironmentAttestationTrustException)
        {
            throw;
        }
        catch (CryptographicException)
        {
            throw Failure(CommandTargetEnvironmentAttestationTrustFailureCode.InvalidTrustBundle);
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

    private static bool FixedTimeImageDigestEquals(string left, string right)
    {
        if (!CommandTargetEnvironmentAttestationSignatureProtocol.IsCanonicalTargetImageDigest(left) ||
            !CommandTargetEnvironmentAttestationSignatureProtocol.IsCanonicalTargetImageDigest(right))
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left[7..]),
            Convert.FromHexString(right[7..]));
    }

    private static void EnsureNoDuplicateProperties(
        ReadOnlySpan<byte> bytes,
        CommandTargetEnvironmentAttestationTrustFailureCode invalidJsonCode,
        CommandTargetEnvironmentAttestationTrustFailureCode duplicatePropertyCode)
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
        CommandTargetEnvironmentAttestationTrustFailureCode duplicatePropertyCode)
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

    private static CommandTargetEnvironmentAttestationTrustException Failure(
        CommandTargetEnvironmentAttestationTrustFailureCode code) => new(code);

    private sealed class SignatureEnvelopeDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;
        public short AttestationSchemaVersion { get; init; }
        public string Algorithm { get; init; } = string.Empty;
        public string KeyId { get; init; } = string.Empty;
        public string SignatureBase64 { get; init; } = string.Empty;
    }

    private sealed class TrustBundleDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;
        public long BundleSequence { get; init; }
        public long MinimumAttestationSequence { get; init; }
        public DateTimeOffset ValidFromUtc { get; init; }
        public DateTimeOffset ValidUntilUtc { get; init; }
        public IReadOnlyList<TrustedKeyDocument?>? Keys { get; init; }
        public IReadOnlyList<Guid>? RevokedAttestationIds { get; init; }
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
