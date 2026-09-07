using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.UnitTests;

internal sealed record SignedTargetEnvironmentAttestationMaterial(
    byte[] AttestationBytes,
    string AttestationSha256,
    byte[] SignatureEnvelopeBytes,
    byte[] TrustBundleBytes,
    string TrustBundleSha256,
    string KeyId,
    byte[] PublicKeySubjectPublicKeyInfo);

internal static class TargetEnvironmentAttestationTrustTestFixture
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static SignedTargetEnvironmentAttestationMaterial Create(
        CommandTargetEnvironmentAttestation attestation,
        DateTimeOffset nowUtc,
        long bundleSequence = 1,
        long minimumAttestationSequence = 1,
        DateTimeOffset? bundleValidFromUtc = null,
        DateTimeOffset? bundleValidUntilUtc = null,
        DateTimeOffset? keyValidFromUtc = null,
        DateTimeOffset? keyValidUntilUtc = null,
        DateTimeOffset? keyRevokedAtUtc = null,
        IReadOnlyList<Guid>? revokedAttestationIds = null) =>
        Create(
            JsonSerializer.SerializeToUtf8Bytes(attestation, JsonOptions),
            nowUtc,
            bundleSequence,
            minimumAttestationSequence,
            bundleValidFromUtc,
            bundleValidUntilUtc,
            keyValidFromUtc,
            keyValidUntilUtc,
            keyRevokedAtUtc,
            revokedAttestationIds);

    public static SignedTargetEnvironmentAttestationMaterial Create(
        byte[] exactAttestationBytes,
        DateTimeOffset nowUtc,
        long bundleSequence = 1,
        long minimumAttestationSequence = 1,
        DateTimeOffset? bundleValidFromUtc = null,
        DateTimeOffset? bundleValidUntilUtc = null,
        DateTimeOffset? keyValidFromUtc = null,
        DateTimeOffset? keyValidUntilUtc = null,
        DateTimeOffset? keyRevokedAtUtc = null,
        IReadOnlyList<Guid>? revokedAttestationIds = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var keyId = CommandTargetEnvironmentAttestationSignatureProtocol.ComputeKeyId(publicKey);
        var signature = key.SignData(
            CommandTargetEnvironmentAttestationSignatureProtocol.CreateSignatureInput(
                exactAttestationBytes,
                keyId),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var signatureEnvelope = Encoding.UTF8.GetBytes($$"""
            {
              "schemaVersion":"{{CommandTargetEnvironmentAttestationSignatureProtocol.CurrentSignatureEnvelopeSchemaVersion}}",
              "attestationSchemaVersion":{{CommandTargetEnvironmentAttestationSignatureProtocol.CurrentAttestationSchemaVersion}},
              "algorithm":"{{CommandTargetEnvironmentAttestationSignatureProtocol.Algorithm}}",
              "keyId":"{{keyId}}",
              "signatureBase64":"{{Convert.ToBase64String(signature)}}"
            }
            """);
        var revoked = revokedAttestationIds ?? [];
        var trustBundle = Encoding.UTF8.GetBytes($$"""
            {
              "schemaVersion":"{{CommandTargetEnvironmentAttestationSignatureProtocol.CurrentTrustBundleSchemaVersion}}",
              "bundleSequence":{{bundleSequence}},
              "minimumAttestationSequence":{{minimumAttestationSequence}},
              "validFromUtc":"{{(bundleValidFromUtc ?? nowUtc.AddDays(-30)):O}}",
              "validUntilUtc":"{{(bundleValidUntilUtc ?? nowUtc.AddDays(30)):O}}",
              "keys":[
                {
                  "keyId":"{{keyId}}",
                  "algorithm":"{{CommandTargetEnvironmentAttestationSignatureProtocol.Algorithm}}",
                  "publicKeySubjectPublicKeyInfoBase64":"{{Convert.ToBase64String(publicKey)}}",
                  "validFromUtc":"{{(keyValidFromUtc ?? nowUtc.AddDays(-10)):O}}",
                  "validUntilUtc":"{{(keyValidUntilUtc ?? nowUtc.AddDays(10)):O}}",
                  "revokedAtUtc":{{(keyRevokedAtUtc is null ? "null" : $"\"{keyRevokedAtUtc:O}\"")}}
                }
              ],
              "revokedAttestationIds":[{{string.Join(',', revoked.Select(id => $"\"{id:D}\""))}}]
            }
            """);
        return new SignedTargetEnvironmentAttestationMaterial(
            exactAttestationBytes,
            Hash(exactAttestationBytes),
            signatureEnvelope,
            trustBundle,
            Hash(trustBundle),
            keyId,
            publicKey);
    }

    public static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
