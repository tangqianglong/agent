using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.UnitTests;

internal sealed record SignedWriterArtifactCompatibilityMaterial(
    byte[] PolicyBytes,
    string PolicySha256,
    byte[] SignatureEnvelopeBytes,
    byte[] TrustBundleBytes,
    string TrustBundleSha256,
    string KeyId,
    byte[] PublicKeySubjectPublicKeyInfo);

internal static class WriterArtifactCompatibilityTrustTestFixture
{
    public static SignedWriterArtifactCompatibilityMaterial Create(
        string policyJson,
        DateTimeOffset nowUtc,
        long bundleSequence = 1,
        long minimumPolicySequence = 1,
        DateTimeOffset? keyValidFromUtc = null,
        DateTimeOffset? keyValidUntilUtc = null,
        DateTimeOffset? keyRevokedAtUtc = null,
        IReadOnlyList<Guid>? revokedPolicyIds = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var policyBytes = Encoding.UTF8.GetBytes(policyJson);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var keyId = AgentWriterArtifactCompatibilitySignatureProtocol.ComputeKeyId(publicKey);
        var signature = key.SignData(
            AgentWriterArtifactCompatibilitySignatureProtocol.CreateSignatureInput(
                policyBytes,
                keyId),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var signatureEnvelope = Encoding.UTF8.GetBytes($$"""
            {
              "schemaVersion":"{{AgentWriterArtifactCompatibilitySignatureProtocol.CurrentSignatureEnvelopeSchemaVersion}}",
              "policySchemaVersion":"{{AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion}}",
              "algorithm":"{{AgentWriterArtifactCompatibilitySignatureProtocol.Algorithm}}",
              "keyId":"{{keyId}}",
              "signatureBase64":"{{Convert.ToBase64String(signature)}}"
            }
            """);
        var revoked = revokedPolicyIds ?? [];
        var trustBundle = Encoding.UTF8.GetBytes($$"""
            {
              "schemaVersion":"{{AgentWriterArtifactCompatibilitySignatureProtocol.CurrentTrustBundleSchemaVersion}}",
              "bundleSequence":{{bundleSequence}},
              "minimumPolicySequence":{{minimumPolicySequence}},
              "validFromUtc":"{{nowUtc.AddDays(-30):O}}",
              "validUntilUtc":"{{nowUtc.AddDays(30):O}}",
              "keys":[
                {
                  "keyId":"{{keyId}}",
                  "algorithm":"{{AgentWriterArtifactCompatibilitySignatureProtocol.Algorithm}}",
                  "publicKeySubjectPublicKeyInfoBase64":"{{Convert.ToBase64String(publicKey)}}",
                  "validFromUtc":"{{(keyValidFromUtc ?? nowUtc.AddDays(-10)):O}}",
                  "validUntilUtc":"{{(keyValidUntilUtc ?? nowUtc.AddDays(10)):O}}",
                  "revokedAtUtc":{{(keyRevokedAtUtc is null ? "null" : $"\"{keyRevokedAtUtc:O}\"")}}
                }
              ],
              "revokedPolicyIds":[{{string.Join(',', revoked.Select(id => $"\"{id:D}\""))}}]
            }
            """);
        return new SignedWriterArtifactCompatibilityMaterial(
            policyBytes,
            Hash(policyBytes),
            signatureEnvelope,
            trustBundle,
            Hash(trustBundle),
            keyId,
            publicKey);
    }

    public static AgentWriterArtifactCompatibilityPolicy Verify(
        string policyJson,
        AgentWriterArtifactIdentity target,
        DateTimeOffset nowUtc,
        long minimumPolicySequence = 1,
        long minimumTrustBundleSequence = 1)
    {
        var material = Create(policyJson, nowUtc);
        return AgentWriterArtifactCompatibilityPolicyAdmission.VerifyAndLoad(
            material.PolicyBytes,
            material.PolicySha256,
            material.SignatureEnvelopeBytes,
            material.TrustBundleBytes,
            material.TrustBundleSha256,
            minimumPolicySequence,
            minimumTrustBundleSequence,
            target,
            nowUtc);
    }

    public static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
