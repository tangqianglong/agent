using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.EventArchiveRestore;

namespace CodingAgent.IntegrationTests;

internal sealed record RuntimeObservationTestInput(
    string EnvelopePath,
    string TrustBundlePath,
    string TrustBundleSha256,
    Guid ObservationId);

internal static class EventArchiveRestoreRuntimeObservationTestFactory
{
    public static async Task<RuntimeObservationTestInput> CreateAsync(
        string runtimePolicyPath,
        string root,
        string filePrefix,
        long observationSequence = 7,
        long bundleSequence = 5,
        long minimumObservationSequence = 1,
        bool imageDigestObserved = true,
        bool toolArtifactVerified = true,
        bool sandboxPolicyObserved = true,
        bool environmentPolicyObserved = true,
        bool egressPolicyObserved = true,
        bool workloadIdentityVerified = true,
        bool policyAttestationVerified = true,
        bool readOnlyMountProbePassed = true,
        bool sentinelSecretProbePassed = true,
        bool denyEgressProbePassed = true,
        DateTimeOffset? issuedAtUtc = null,
        DateTimeOffset? expiresAtUtc = null,
        IReadOnlyList<Guid>? revokedObservationIds = null)
    {
        var policy = await EventArchiveRestoreRuntimePolicyManager.ReadAsync(
            runtimePolicyPath,
            CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var observationId = Guid.NewGuid();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var keyId = EventArchiveRestoreRuntimeObservationManager.ComputeKeyId(publicKey);
        var checks = new JsonObject
        {
            ["imageDigestObserved"] = imageDigestObserved,
            ["toolArtifactVerified"] = toolArtifactVerified,
            ["sandboxPolicyObserved"] = sandboxPolicyObserved,
            ["environmentPolicyObserved"] = environmentPolicyObserved,
            ["egressPolicyObserved"] = egressPolicyObserved,
            ["workloadIdentityVerified"] = workloadIdentityVerified,
            ["policyAttestationVerified"] = policyAttestationVerified,
            ["readOnlyMountProbePassed"] = readOnlyMountProbePassed,
            ["sentinelSecretProbePassed"] = sentinelSecretProbePassed,
            ["denyEgressProbePassed"] = denyEgressProbePassed
        };
        var predicate = new JsonObject
        {
            ["schemaVersion"] = EventArchiveRestoreRuntimeObservationManager.ObservationSchemaVersion,
            ["observationId"] = observationId,
            ["observationSequence"] = observationSequence,
            ["issuedAtUtc"] = issuedAtUtc ?? now.AddMinutes(-1),
            ["expiresAtUtc"] = expiresAtUtc ?? now.AddMinutes(10),
            ["observerType"] = EventArchiveRestoreRuntimeObservationManager.ObserverType,
            ["sourceDocumentSha256"] = new string('3', 64),
            ["runtimePolicyClaimsSha256"] = policy.ClaimsSha256,
            ["imageDigestSha256"] = policy.ImageDigestSha256,
            ["toolArtifactSha256"] = policy.ToolArtifactSha256,
            ["sandboxPolicySha256"] = policy.SandboxPolicySha256,
            ["environmentPolicySha256"] = policy.EnvironmentPolicySha256,
            ["egressPolicySha256"] = policy.EgressPolicySha256,
            ["workloadIdentitySha256"] = policy.WorkloadIdentitySha256,
            ["policyAttestationSha256"] = policy.PolicyAttestationSha256,
            ["checks"] = checks
        };
        var payload = SerializeWithLf(
            new JsonObject
            {
                ["_type"] = EventArchiveRestoreRuntimeObservationManager.StatementType,
                ["subject"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = EventArchiveRestoreRuntimeObservationManager.SubjectName,
                        ["digest"] = new JsonObject
                        {
                            ["sha256"] = policy.BundleSha256.ToLowerInvariant()
                        }
                    }
                },
                ["predicateType"] = EventArchiveRestoreRuntimeObservationManager.PredicateType,
                ["predicate"] = predicate
            });
        var pae = EventArchiveRestoreRuntimeObservationManager.CreateDssePreAuthenticationEncoding(
            EventArchiveRestoreRuntimeObservationManager.PayloadType,
            payload);
        var signature = key.SignData(
            pae,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var envelope = SerializeWithLf(
            new JsonObject
            {
                ["payloadType"] = EventArchiveRestoreRuntimeObservationManager.PayloadType,
                ["payload"] = Convert.ToBase64String(payload),
                ["signatures"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["keyid"] = keyId,
                        ["sig"] = Convert.ToBase64String(signature)
                    }
                }
            });
        var revoked = new JsonArray();
        foreach (var value in revokedObservationIds ?? []) revoked.Add(value);
        var trustBundle = SerializeWithLf(
            new JsonObject
            {
                ["schemaVersion"] = EventArchiveRestoreRuntimeObservationManager.TrustBundleSchemaVersion,
                ["bundleSequence"] = bundleSequence,
                ["minimumObservationSequence"] = minimumObservationSequence,
                ["validFromUtc"] = now.AddDays(-1),
                ["validUntilUtc"] = now.AddDays(1),
                ["keys"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["keyId"] = keyId,
                        ["algorithm"] = EventArchiveRestoreRuntimeObservationManager.Algorithm,
                        ["publicKeySubjectPublicKeyInfoBase64"] = Convert.ToBase64String(publicKey),
                        ["validFromUtc"] = now.AddHours(-1),
                        ["validUntilUtc"] = now.AddHours(1),
                        ["revokedAtUtc"] = null
                    }
                },
                ["revokedObservationIds"] = revoked
            });
        var envelopePath = Path.Combine(root, $"{filePrefix}-observation.dsse.json");
        var trustBundlePath = Path.Combine(root, $"{filePrefix}-observation-trust.json");
        await File.WriteAllBytesAsync(envelopePath, envelope);
        await File.WriteAllBytesAsync(trustBundlePath, trustBundle);
        return new RuntimeObservationTestInput(
            envelopePath,
            trustBundlePath,
            Convert.ToHexString(SHA256.HashData(trustBundle)).ToLowerInvariant(),
            observationId);
    }

    private static byte[] SerializeWithLf(JsonNode node)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(node);
        var result = new byte[bytes.Length + 1];
        bytes.CopyTo(result, 0);
        result[^1] = (byte)'\n';
        return result;
    }
}
