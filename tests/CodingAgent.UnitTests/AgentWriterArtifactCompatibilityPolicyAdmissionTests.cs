using System.Text;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.UnitTests;

public sealed class AgentWriterArtifactCompatibilityPolicyAdmissionTests
{
    private static readonly AgentWriterArtifactIdentity Source = new(1, new string('a', 64));
    private static readonly AgentWriterArtifactIdentity Target = new(1, new string('b', 64));
    private static readonly DateTimeOffset Now = new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid PolicyId =
        Guid.Parse("00000000-0000-0000-0000-000000000041");

    [Fact]
    public void VerifyAndLoad_AcceptsDetachedP256SignatureAndExposesMonotonicSequence()
    {
        var material = Create();

        var policy = Verify(material);

        Assert.True(policy.UsesReviewedAllowlist);
        Assert.Equal(PolicyId, policy.PolicyId);
        Assert.Equal(7, policy.PolicySequence);
        Assert.True(policy.Evaluate(
            new CompatibilityEvaluationContext(
                Source,
                Target,
                AgentWriterArtifactPhase.Prepare,
                Now)).IsCompatible);
    }

    [Fact]
    public void VerifyAndLoad_BindsSignatureToExactRawPolicyBytes()
    {
        var material = Create();
        var mutatedPolicy = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(material.PolicyBytes) + "\n");

        var exception = Assert.Throws<AgentWriterArtifactCompatibilityTrustException>(() =>
            AgentWriterArtifactCompatibilityPolicyAdmission.VerifyAndLoad(
                mutatedPolicy,
                WriterArtifactCompatibilityTrustTestFixture.Hash(mutatedPolicy),
                material.SignatureEnvelopeBytes,
                material.TrustBundleBytes,
                material.TrustBundleSha256,
                1,
                1,
                Target,
                Now));

        Assert.Equal(
            AgentWriterArtifactCompatibilityTrustFailureCode.SignatureInvalid,
            exception.FailureCode);
        Assert.DoesNotContain(Source.Sha256, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Target.Sha256, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(material.KeyId, exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unsupported-algorithm", AgentWriterArtifactCompatibilityTrustFailureCode.UnsupportedSignatureAlgorithm)]
    [InlineData("unknown-key", AgentWriterArtifactCompatibilityTrustFailureCode.UnknownKeyId)]
    [InlineData("duplicate-property", AgentWriterArtifactCompatibilityTrustFailureCode.DuplicateSignatureProperty)]
    [InlineData("unknown-property", AgentWriterArtifactCompatibilityTrustFailureCode.InvalidSignatureEnvelope)]
    [InlineData("short-signature", AgentWriterArtifactCompatibilityTrustFailureCode.InvalidSignatureEnvelope)]
    public void VerifyAndLoad_RejectsMalformedOrUntrustedSignatureEnvelopes(
        string mutation,
        AgentWriterArtifactCompatibilityTrustFailureCode expectedCode)
    {
        var material = Create();
        var envelope = Encoding.UTF8.GetString(material.SignatureEnvelopeBytes);
        envelope = mutation switch
        {
            "unsupported-algorithm" => envelope.Replace(
                AgentWriterArtifactCompatibilitySignatureProtocol.Algorithm,
                "rsa-pss-sha256",
                StringComparison.Ordinal),
            "unknown-key" => envelope.Replace(material.KeyId, new string('f', 64), StringComparison.Ordinal),
            "duplicate-property" => envelope.Replace(
                "\"policySchemaVersion\":",
                "\"keyId\":\"" + material.KeyId + "\",\"policySchemaVersion\":",
                StringComparison.Ordinal),
            "unknown-property" => envelope.Replace(
                "\"signatureBase64\":",
                "\"unknown\":true,\"signatureBase64\":",
                StringComparison.Ordinal),
            "short-signature" => envelope.Replace(
                ExtractSignatureBase64(envelope),
                Convert.ToBase64String(new byte[63]),
                StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        var exception = Assert.Throws<AgentWriterArtifactCompatibilityTrustException>(() =>
            Verify(material with { SignatureEnvelopeBytes = Encoding.UTF8.GetBytes(envelope) }));

        Assert.Equal(expectedCode, exception.FailureCode);
    }

    [Fact]
    public void VerifyAndLoad_RejectsTrustBundleDigestMismatchBeforeParsing()
    {
        var material = Create();

        var exception = Assert.Throws<AgentWriterArtifactCompatibilityTrustException>(() =>
            Verify(material with { TrustBundleSha256 = new string('0', 64) }));

        Assert.Equal(
            AgentWriterArtifactCompatibilityTrustFailureCode.TrustBundleDigestMismatch,
            exception.FailureCode);
    }

    [Theory]
    [InlineData("duplicate-property", AgentWriterArtifactCompatibilityTrustFailureCode.DuplicateTrustBundleProperty)]
    [InlineData("unknown-property", AgentWriterArtifactCompatibilityTrustFailureCode.InvalidTrustBundleJson)]
    [InlineData("bundle-rollback", AgentWriterArtifactCompatibilityTrustFailureCode.TrustBundleSequenceBelowMinimum)]
    [InlineData("bundle-expired", AgentWriterArtifactCompatibilityTrustFailureCode.TrustBundleExpired)]
    public void VerifyAndLoad_RejectsMalformedExpiredOrRolledBackTrustBundles(
        string mutation,
        AgentWriterArtifactCompatibilityTrustFailureCode expectedCode)
    {
        var material = Create();
        var trust = Encoding.UTF8.GetString(material.TrustBundleBytes);
        var minimumTrustSequence = 1L;
        switch (mutation)
        {
            case "duplicate-property":
                trust = trust.Replace(
                    "\"bundleSequence\":",
                    "\"bundleSequence\":1,\"bundleSequence\":",
                    StringComparison.Ordinal);
                break;
            case "unknown-property":
                trust = trust.Replace(
                    "\"minimumPolicySequence\":",
                    "\"unknown\":true,\"minimumPolicySequence\":",
                    StringComparison.Ordinal);
                break;
            case "bundle-rollback":
                minimumTrustSequence = 2;
                break;
            case "bundle-expired":
                trust = trust.Replace(
                    $"\"validUntilUtc\":\"{Now.AddDays(30):O}\"",
                    $"\"validUntilUtc\":\"{Now.AddSeconds(-1):O}\"",
                    StringComparison.Ordinal);
                break;
        }
        var trustBytes = Encoding.UTF8.GetBytes(trust);
        material = material with
        {
            TrustBundleBytes = trustBytes,
            TrustBundleSha256 = WriterArtifactCompatibilityTrustTestFixture.Hash(trustBytes)
        };

        var exception = Assert.Throws<AgentWriterArtifactCompatibilityTrustException>(() =>
            Verify(material, minimumTrustBundleSequence: minimumTrustSequence));

        Assert.Equal(expectedCode, exception.FailureCode);
    }

    [Theory]
    [InlineData("not-yet-valid", AgentWriterArtifactCompatibilityTrustFailureCode.KeyNotYetValid)]
    [InlineData("expired", AgentWriterArtifactCompatibilityTrustFailureCode.KeyExpired)]
    [InlineData("revoked", AgentWriterArtifactCompatibilityTrustFailureCode.KeyRevoked)]
    public void VerifyAndLoad_EnforcesTrustedKeyValidityAndRevocation(
        string mutation,
        AgentWriterArtifactCompatibilityTrustFailureCode expectedCode)
    {
        var material = mutation switch
        {
            "not-yet-valid" => WriterArtifactCompatibilityTrustTestFixture.Create(
                PolicyJson(),
                Now,
                keyValidFromUtc: Now.AddMinutes(1),
                keyValidUntilUtc: Now.AddDays(1)),
            "expired" => WriterArtifactCompatibilityTrustTestFixture.Create(
                PolicyJson(),
                Now,
                keyValidFromUtc: Now.AddDays(-2),
                keyValidUntilUtc: Now.AddMinutes(-1)),
            "revoked" => WriterArtifactCompatibilityTrustTestFixture.Create(
                PolicyJson(),
                Now,
                keyRevokedAtUtc: Now),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

        var exception = Assert.Throws<AgentWriterArtifactCompatibilityTrustException>(() =>
            Verify(material));

        Assert.Equal(expectedCode, exception.FailureCode);
    }

    [Fact]
    public void VerifyAndLoad_EnforcesPolicyRevocationAndBothSequenceFloors()
    {
        var revoked = WriterArtifactCompatibilityTrustTestFixture.Create(
            PolicyJson(),
            Now,
            revokedPolicyIds: [PolicyId]);
        var revokedException = Assert.Throws<AgentWriterArtifactCompatibilityTrustException>(() =>
            Verify(revoked));
        Assert.Equal(
            AgentWriterArtifactCompatibilityTrustFailureCode.PolicyRevoked,
            revokedException.FailureCode);

        var controlPlaneRollback = Assert.Throws<AgentWriterArtifactCompatibilityTrustException>(() =>
            Verify(Create(), minimumPolicySequence: 8));
        Assert.Equal(
            AgentWriterArtifactCompatibilityTrustFailureCode.PolicySequenceBelowMinimum,
            controlPlaneRollback.FailureCode);

        var trustBundleFloor = WriterArtifactCompatibilityTrustTestFixture.Create(
            PolicyJson(),
            Now,
            minimumPolicySequence: 8);
        var trustBundleRollback = Assert.Throws<AgentWriterArtifactCompatibilityTrustException>(() =>
            Verify(trustBundleFloor));
        Assert.Equal(
            AgentWriterArtifactCompatibilityTrustFailureCode.PolicySequenceBelowMinimum,
            trustBundleRollback.FailureCode);
    }

    [Fact]
    public void SignatureProtocol_DomainSeparatesEnvelopePolicyAlgorithmKeyAndRawBytes()
    {
        var material = Create();
        var baseline = AgentWriterArtifactCompatibilitySignatureProtocol.CreateSignatureInput(
            material.PolicyBytes,
            material.KeyId);
        var changedKey = AgentWriterArtifactCompatibilitySignatureProtocol.CreateSignatureInput(
            material.PolicyBytes,
            new string('f', 64));
        var changedPolicy = AgentWriterArtifactCompatibilitySignatureProtocol.CreateSignatureInput(
            [.. material.PolicyBytes, (byte)' '],
            material.KeyId);

        Assert.NotEqual(baseline, changedKey);
        Assert.NotEqual(baseline, changedPolicy);
        Assert.Contains(
            Encoding.UTF8.GetBytes(
                AgentWriterArtifactCompatibilitySignatureProtocol.CurrentSignatureEnvelopeSchemaVersion),
            baseline);
        Assert.Contains(
            Encoding.UTF8.GetBytes(AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion),
            baseline);
    }

    private static SignedWriterArtifactCompatibilityMaterial Create() =>
        WriterArtifactCompatibilityTrustTestFixture.Create(PolicyJson(), Now);

    private static AgentWriterArtifactCompatibilityPolicy Verify(
        SignedWriterArtifactCompatibilityMaterial material,
        long minimumPolicySequence = 1,
        long minimumTrustBundleSequence = 1) =>
        AgentWriterArtifactCompatibilityPolicyAdmission.VerifyAndLoad(
            material.PolicyBytes,
            material.PolicySha256,
            material.SignatureEnvelopeBytes,
            material.TrustBundleBytes,
            material.TrustBundleSha256,
            minimumPolicySequence,
            minimumTrustBundleSequence,
            Target,
            Now);

    private static string ExtractSignatureBase64(string envelope)
    {
        const string marker = "\"signatureBase64\":\"";
        var start = envelope.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = envelope.IndexOf('"', start);
        return envelope[start..end];
    }

    private static string PolicyJson() => $$"""
        {
          "schemaVersion":"{{AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion}}",
          "policyId":"{{PolicyId:D}}",
          "policySequence":7,
          "validFromUtc":"2026-08-20T12:00:00+00:00",
          "validUntilUtc":"2026-09-05T12:00:00+00:00",
          "grants":[
            {
              "source":{"schemaVersion":1,"sha256":"{{Source.Sha256}}"},
              "target":{"schemaVersion":1,"sha256":"{{Target.Sha256}}"},
              "phases":["prepare"]
            }
          ],
          "limitations":[]
        }
        """;
}
