using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.EventArchive;
using CodingAgent.EventArchiveRestore;

namespace CodingAgent.IntegrationTests;

public sealed class EventArchiveRestoreRuntimeObservationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"coding-agent-runtime-observation-{Guid.NewGuid():N}");

    [Fact]
    public async Task ReadVerifiedAsync_AcceptsSignedMatchingDsseObservation()
    {
        var now = DateTimeOffset.UtcNow;
        var policy = await CreatePolicyAsync();
        using var material = CreateMaterial(policy, now);
        var paths = WriteMaterial(material);

        var observation = await EventArchiveRestoreRuntimeObservationManager.ReadVerifiedAsync(
            paths.Envelope,
            paths.TrustBundle,
            material.TrustBundleSha256,
            minimumObservationSequence: 1,
            minimumTrustBundleSequence: 1,
            policy,
            now,
            CancellationToken.None);

        Assert.True(EventArchiveRestoreRuntimeObservationManager.Validate(observation));
        Assert.Equal(material.ObservationId, observation.ObservationId);
        Assert.Equal(7, observation.ObservationSequence);
        Assert.Equal(material.KeyId, observation.SigningKeyId);
        Assert.Equal(policy.ClaimsSha256, observation.RuntimePolicyClaimsSha256);
        Assert.Equal(material.EnvelopeSha256.ToUpperInvariant(), observation.EnvelopeSha256);
        Assert.Equal(material.PayloadSha256.ToUpperInvariant(), observation.PayloadSha256);
        Assert.Equal(material.TrustBundleSha256.ToUpperInvariant(), observation.TrustBundleSha256);
        Assert.True(observation.Checks.SentinelSecretProbePassed);
        Assert.True(observation.Checks.DenyEgressProbePassed);
    }

    [Fact]
    public async Task ReadVerifiedAsync_AcceptsCliSequenceFloorAboveBundleFloor()
    {
        var now = DateTimeOffset.UtcNow;
        var policy = await CreatePolicyAsync();
        using var material = CreateMaterial(
            policy,
            now,
            observationSequence: 11,
            minimumObservationSequence: 2);
        var paths = WriteMaterial(material);

        var observation = await EventArchiveRestoreRuntimeObservationManager.ReadVerifiedAsync(
            paths.Envelope,
            paths.TrustBundle,
            material.TrustBundleSha256,
            minimumObservationSequence: 10,
            minimumTrustBundleSequence: 1,
            policy,
            now,
            CancellationToken.None);

        Assert.Equal(11, observation.ObservationSequence);
    }

    [Fact]
    public async Task ReadVerifiedAsync_RejectsObservedPolicyClaimMismatch()
    {
        var now = DateTimeOffset.UtcNow;
        var policy = await CreatePolicyAsync();
        using var material = CreateMaterial(
            policy,
            now,
            imageDigestSha256: new string('F', 64));
        var paths = WriteMaterial(material);

        var exception = await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
            EventArchiveRestoreRuntimeObservationManager.ReadVerifiedAsync(
                paths.Envelope,
                paths.TrustBundle,
                material.TrustBundleSha256,
                1,
                1,
                policy,
                now,
                CancellationToken.None));

        Assert.Contains("mismatched", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(policy.ImageDigestSha256, exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("imageDigestObserved")]
    [InlineData("toolArtifactVerified")]
    [InlineData("sandboxPolicyObserved")]
    [InlineData("environmentPolicyObserved")]
    [InlineData("egressPolicyObserved")]
    [InlineData("workloadIdentityVerified")]
    [InlineData("policyAttestationVerified")]
    [InlineData("readOnlyMountProbePassed")]
    [InlineData("sentinelSecretProbePassed")]
    [InlineData("denyEgressProbePassed")]
    public async Task ReadVerifiedAsync_RejectsAnyFailedRuntimeCheck(string failedCheck)
    {
        var now = DateTimeOffset.UtcNow;
        var policy = await CreatePolicyAsync();
        using var material = CreateMaterial(policy, now, failedCheck: failedCheck);
        var paths = WriteMaterial(material);

        await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
            EventArchiveRestoreRuntimeObservationManager.ReadVerifiedAsync(
                paths.Envelope,
                paths.TrustBundle,
                material.TrustBundleSha256,
                1,
                1,
                policy,
                now,
                CancellationToken.None));
    }

    [Fact]
    public async Task ReadVerifiedAsync_RejectsTamperedSignedPayload()
    {
        var now = DateTimeOffset.UtcNow;
        var policy = await CreatePolicyAsync();
        using var material = CreateMaterial(policy, now);
        var tamperedPayload = material.PayloadBytes.ToArray();
        var marker = Encoding.UTF8.GetBytes("\"observationSequence\":7");
        var replacement = Encoding.UTF8.GetBytes("\"observationSequence\":8");
        var offset = tamperedPayload.AsSpan().IndexOf(marker);
        Assert.True(offset >= 0);
        replacement.CopyTo(tamperedPayload.AsSpan(offset, replacement.Length));
        var envelope = CreateEnvelope(
            tamperedPayload,
            material.KeyId,
            material.SignatureBytes);
        var paths = WriteMaterial(material with { EnvelopeBytes = envelope });

        var exception = await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
            EventArchiveRestoreRuntimeObservationManager.ReadVerifiedAsync(
                paths.Envelope,
                paths.TrustBundle,
                material.TrustBundleSha256,
                1,
                1,
                policy,
                now,
                CancellationToken.None));

        Assert.Contains("signature", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadVerifiedAsync_RejectsRevokedObservation()
    {
        var now = DateTimeOffset.UtcNow;
        var policy = await CreatePolicyAsync();
        var observationId = Guid.NewGuid();
        using var material = CreateMaterial(
            policy,
            now,
            observationId: observationId,
            revokedObservationIds: [observationId]);
        var paths = WriteMaterial(material);

        await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
            EventArchiveRestoreRuntimeObservationManager.ReadVerifiedAsync(
                paths.Envelope,
                paths.TrustBundle,
                material.TrustBundleSha256,
                1,
                1,
                policy,
                now,
                CancellationToken.None));
    }

    [Fact]
    public async Task ReadVerifiedAsync_RejectsRevokedSigningKey()
    {
        var now = DateTimeOffset.UtcNow;
        var policy = await CreatePolicyAsync();
        using var material = CreateMaterial(policy, now, revokedAtUtc: now.AddSeconds(-1));
        var paths = WriteMaterial(material);

        var exception = await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
            EventArchiveRestoreRuntimeObservationManager.ReadVerifiedAsync(
                paths.Envelope,
                paths.TrustBundle,
                material.TrustBundleSha256,
                1,
                1,
                policy,
                now,
                CancellationToken.None));

        Assert.Contains("signing key", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadVerifiedAsync_RejectsTrustBundleSequenceRollback()
    {
        var now = DateTimeOffset.UtcNow;
        var policy = await CreatePolicyAsync();
        using var material = CreateMaterial(policy, now, bundleSequence: 5);
        var paths = WriteMaterial(material);

        var exception = await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
            EventArchiveRestoreRuntimeObservationManager.ReadVerifiedAsync(
                paths.Envelope,
                paths.TrustBundle,
                material.TrustBundleSha256,
                1,
                minimumTrustBundleSequence: 6,
                policy,
                now,
                CancellationToken.None));

        Assert.Contains("trust bundle", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EnsureStableAsync_RejectsEnvelopeReplacement()
    {
        var now = DateTimeOffset.UtcNow;
        var policy = await CreatePolicyAsync();
        using var first = CreateMaterial(policy, now);
        var paths = WriteMaterial(first);
        var expected = await EventArchiveRestoreRuntimeObservationManager.ReadVerifiedAsync(
            paths.Envelope,
            paths.TrustBundle,
            first.TrustBundleSha256,
            1,
            1,
            policy,
            now,
            CancellationToken.None);
        using var replacement = CreateMaterial(policy, now, key: first.PrivateKey);
        File.WriteAllBytes(paths.Envelope, replacement.EnvelopeBytes);

        await Assert.ThrowsAsync<EventArchiveIntegrityException>(() =>
            EventArchiveRestoreRuntimeObservationManager.EnsureStableAsync(
                paths.Envelope,
                paths.TrustBundle,
                first.TrustBundleSha256,
                1,
                1,
                policy,
                expected,
                now,
                CancellationToken.None));
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private async Task<EventArchiveRestoreRuntimePolicy> CreatePolicyAsync()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, $"policy-{Guid.NewGuid():N}.json");
        var bytes = SerializeWithLf(
            new JsonObject
            {
                ["schemaVersion"] = EventArchiveRestoreRuntimePolicyManager.SchemaVersion,
                ["imageDigestSha256"] = new string('A', 64),
                ["toolArtifactSha256"] = new string('B', 64),
                ["sandboxPolicySha256"] = new string('C', 64),
                ["environmentPolicySha256"] = new string('D', 64),
                ["egressPolicySha256"] = new string('E', 64),
                ["workloadIdentitySha256"] = new string('1', 64),
                ["policyAttestationSha256"] = new string('2', 64)
            });
        File.WriteAllBytes(path, bytes);
        return await EventArchiveRestoreRuntimePolicyManager.ReadAsync(path, CancellationToken.None);
    }

    private MaterialPaths WriteMaterial(SignedRuntimeObservationMaterial material)
    {
        Directory.CreateDirectory(_root);
        var suffix = Guid.NewGuid().ToString("N");
        var envelope = Path.Combine(_root, $"observation-{suffix}.dsse.json");
        var trustBundle = Path.Combine(_root, $"trust-{suffix}.json");
        File.WriteAllBytes(envelope, material.EnvelopeBytes);
        File.WriteAllBytes(trustBundle, material.TrustBundleBytes);
        return new MaterialPaths(envelope, trustBundle);
    }

    private static SignedRuntimeObservationMaterial CreateMaterial(
        EventArchiveRestoreRuntimePolicy policy,
        DateTimeOffset now,
        ECDsa? key = null,
        Guid? observationId = null,
        string? imageDigestSha256 = null,
        bool sentinelSecretProbePassed = true,
        IReadOnlyList<Guid>? revokedObservationIds = null,
        long observationSequence = 7,
        long minimumObservationSequence = 1,
        long bundleSequence = 5,
        DateTimeOffset? revokedAtUtc = null,
        string? failedCheck = null)
    {
        var ownsPrivateKey = key is null;
        key ??= ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var keyId = EventArchiveRestoreRuntimeObservationManager.ComputeKeyId(publicKey);
        var id = observationId ?? Guid.NewGuid();
        var checks = new JsonObject
        {
            ["imageDigestObserved"] = true,
            ["toolArtifactVerified"] = true,
            ["sandboxPolicyObserved"] = true,
            ["environmentPolicyObserved"] = true,
            ["egressPolicyObserved"] = true,
            ["workloadIdentityVerified"] = true,
            ["policyAttestationVerified"] = true,
            ["readOnlyMountProbePassed"] = true,
            ["sentinelSecretProbePassed"] = sentinelSecretProbePassed,
            ["denyEgressProbePassed"] = true
        };
        if (failedCheck is not null)
        {
            if (!checks.ContainsKey(failedCheck))
                throw new InvalidOperationException("Unknown runtime observation check name.");
            checks[failedCheck] = false;
        }
        var predicate = new JsonObject
        {
            ["schemaVersion"] = EventArchiveRestoreRuntimeObservationManager.ObservationSchemaVersion,
            ["observationId"] = id,
            ["observationSequence"] = observationSequence,
            ["issuedAtUtc"] = now.AddMinutes(-1),
            ["expiresAtUtc"] = now.AddMinutes(5),
            ["observerType"] = EventArchiveRestoreRuntimeObservationManager.ObserverType,
            ["sourceDocumentSha256"] = new string('3', 64),
            ["runtimePolicyClaimsSha256"] = policy.ClaimsSha256,
            ["imageDigestSha256"] = imageDigestSha256 ?? policy.ImageDigestSha256,
            ["toolArtifactSha256"] = policy.ToolArtifactSha256,
            ["sandboxPolicySha256"] = policy.SandboxPolicySha256,
            ["environmentPolicySha256"] = policy.EnvironmentPolicySha256,
            ["egressPolicySha256"] = policy.EgressPolicySha256,
            ["workloadIdentitySha256"] = policy.WorkloadIdentitySha256,
            ["policyAttestationSha256"] = policy.PolicyAttestationSha256,
            ["checks"] = checks
        };
        var payloadNode = new JsonObject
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
        };
        var payload = SerializeWithLf(payloadNode);
        var pae = EventArchiveRestoreRuntimeObservationManager.CreateDssePreAuthenticationEncoding(
            EventArchiveRestoreRuntimeObservationManager.PayloadType,
            payload);
        var signature = key.SignData(
            pae,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var envelope = CreateEnvelope(payload, keyId, signature);
        var revoked = new JsonArray();
        foreach (var value in revokedObservationIds ?? []) revoked.Add(value);
        var trustBundleNode = new JsonObject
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
                    ["revokedAtUtc"] = revokedAtUtc
                }
            },
            ["revokedObservationIds"] = revoked
        };
        var trustBundle = SerializeWithLf(trustBundleNode);
        return new SignedRuntimeObservationMaterial(
            id,
            payload,
            envelope,
            trustBundle,
            keyId,
            Hash(envelope),
            Hash(payload),
            Hash(trustBundle),
            signature,
            key,
            ownsPrivateKey);
    }

    private static byte[] CreateEnvelope(byte[] payload, string keyId, byte[] signature) =>
        SerializeWithLf(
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

    private static byte[] SerializeWithLf(JsonNode node)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(node);
        var result = new byte[bytes.Length + 1];
        bytes.CopyTo(result, 0);
        result[^1] = (byte)'\n';
        return result;
    }

    private static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed record MaterialPaths(string Envelope, string TrustBundle);

    private sealed record SignedRuntimeObservationMaterial(
        Guid ObservationId,
        byte[] PayloadBytes,
        byte[] EnvelopeBytes,
        byte[] TrustBundleBytes,
        string KeyId,
        string EnvelopeSha256,
        string PayloadSha256,
        string TrustBundleSha256,
        byte[] SignatureBytes,
        ECDsa PrivateKey,
        bool OwnsPrivateKey) : IDisposable
    {
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(PayloadBytes);
            CryptographicOperations.ZeroMemory(EnvelopeBytes);
            CryptographicOperations.ZeroMemory(TrustBundleBytes);
            CryptographicOperations.ZeroMemory(SignatureBytes);
            if (OwnsPrivateKey) PrivateKey.Dispose();
        }
    }
}
