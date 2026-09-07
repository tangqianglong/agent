using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.UnitTests;

public sealed class AgentWriterArtifactCompatibilityPolicyTests
{
    private static readonly AgentWriterArtifactIdentity Source = new(1, new string('a', 64));
    private static readonly AgentWriterArtifactIdentity Target = new(1, new string('b', 64));
    private static readonly DateTimeOffset Now = new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ExactMatchOnly_AllowsOnlyExactCanonicalIdentity()
    {
        var policy = AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly;

        Assert.True(policy.Evaluate(new CompatibilityEvaluationContext(Target, Target, AgentWriterArtifactPhase.Prepare, Now)).IsCompatible);
        Assert.False(policy.Evaluate(new CompatibilityEvaluationContext(Source, Target, AgentWriterArtifactPhase.Prepare, Now)).IsCompatible);
        Assert.False(policy.UsesReviewedAllowlist);
    }

    [Fact]
    public void ReviewedPolicy_IsDirectionalPhaseScopedTargetBoundAndTimeBound()
    {
        var policy = Load(PolicyJson(["prepare", "dispatch"]));

        Assert.True(policy.UsesReviewedAllowlist);
        Assert.True(policy.Evaluate(new CompatibilityEvaluationContext(Source, Target, AgentWriterArtifactPhase.Prepare, Now)).IsCompatible);
        Assert.True(policy.Evaluate(new CompatibilityEvaluationContext(Source, Target, AgentWriterArtifactPhase.Dispatch, Now)).IsCompatible);
        Assert.False(policy.Evaluate(new CompatibilityEvaluationContext(Source, Target, AgentWriterArtifactPhase.Observation, Now)).IsCompatible);
        Assert.False(policy.Evaluate(new CompatibilityEvaluationContext(Target, Source, AgentWriterArtifactPhase.Prepare, Now)).IsCompatible);
        Assert.False(policy.Evaluate(new CompatibilityEvaluationContext(Source, Target, AgentWriterArtifactPhase.Prepare, Now.AddDays(16))).IsCompatible);
        Assert.True(policy.Evaluate(new CompatibilityEvaluationContext(Target, Target, AgentWriterArtifactPhase.Observation, Now.AddYears(1))).IsCompatible);
    }

    [Fact]
    public void Evaluate_ReturnsStableNonSecretDecisionCodesForEveryFailClosedBranch()
    {
        var reviewed = Load(PolicyJson(["prepare"]));
        var exactOnly = AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly;
        var otherTarget = new AgentWriterArtifactIdentity(1, new string('c', 64));

        AssertDecision(
            reviewed,
            new(null, Target, AgentWriterArtifactPhase.Prepare, Now),
            CompatibilityDecisionCode.InvalidSourceIdentity);
        AssertDecision(
            reviewed,
            new(Source, null, AgentWriterArtifactPhase.Prepare, Now),
            CompatibilityDecisionCode.InvalidTargetIdentity);
        AssertDecision(
            reviewed,
            new(Source, Target, (AgentWriterArtifactPhase)999, Now),
            CompatibilityDecisionCode.InvalidPhase);
        AssertDecision(
            reviewed,
            new(Source, Target, AgentWriterArtifactPhase.Prepare, Now.ToOffset(TimeSpan.FromHours(8))),
            CompatibilityDecisionCode.EvaluationTimeNotUtc);
        AssertDecision(
            exactOnly,
            new(Source, Target, AgentWriterArtifactPhase.Prepare, Now),
            CompatibilityDecisionCode.ReviewedPolicyRequired);
        AssertDecision(
            reviewed,
            new(Source, otherTarget, AgentWriterArtifactPhase.Prepare, Now),
            CompatibilityDecisionCode.PolicyTargetMismatch);
        AssertDecision(
            reviewed,
            new(Source, Target, AgentWriterArtifactPhase.Prepare, Now.AddDays(-2)),
            CompatibilityDecisionCode.PolicyNotYetValid);
        AssertDecision(
            reviewed,
            new(Source, Target, AgentWriterArtifactPhase.Prepare, Now.AddDays(16)),
            CompatibilityDecisionCode.PolicyExpired);
        AssertDecision(
            reviewed,
            new(Source, Target, AgentWriterArtifactPhase.Observation, Now),
            CompatibilityDecisionCode.GrantNotFound);

        var grant = AssertDecision(
            reviewed,
            new(Source, Target, AgentWriterArtifactPhase.Prepare, Now),
            CompatibilityDecisionCode.ReviewedGrant,
            compatible: true);
        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-000000000001"), grant.PolicyId);

        var exact = AssertDecision(
            reviewed,
            new(Target, Target, AgentWriterArtifactPhase.Observation, Now.AddYears(1)),
            CompatibilityDecisionCode.ExactIdentity,
            compatible: true);
        Assert.Null(exact.PolicyId);
    }

    [Fact]
    public void Evaluate_DecisionAndRuntimeSafeDiagnosticDoNotContainWriterDigests()
    {
        var decision = Load(PolicyJson(["prepare"])).Evaluate(
            new CompatibilityEvaluationContext(
                Source,
                Target,
                AgentWriterArtifactPhase.Observation,
                Now));

        var diagnostic = decision.ToString();
        Assert.Equal(CompatibilityDecisionCode.GrantNotFound, decision.Code);
        Assert.DoesNotContain(Source.Sha256, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(Target.Sha256, diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("duplicate-property")]
    [InlineData("unknown-property")]
    [InlineData("wrong-target")]
    [InlineData("duplicate-phase")]
    [InlineData("same-source-target")]
    [InlineData("expired")]
    [InlineData("overlong-window")]
    [InlineData("unsupported-schema")]
    [InlineData("uppercase-source")]
    public void Load_FailsClosedForMalformedOrOverbroadPolicies(string mutation)
    {
        var json = PolicyJson(["prepare"]);
        var target = Target;
        var now = Now;
        switch (mutation)
        {
            case "duplicate-property":
                json = json.Replace("\"policyId\":", "\"policyId\":\"00000000-0000-0000-0000-000000000001\",\"policyId\":", StringComparison.Ordinal);
                break;
            case "unknown-property":
                json = json.Replace("\"limitations\":[]", "\"unknown\":true,\"limitations\":[]", StringComparison.Ordinal);
                break;
            case "wrong-target":
                target = new AgentWriterArtifactIdentity(1, new string('c', 64));
                break;
            case "duplicate-phase":
                json = PolicyJson(["prepare", "prepare"]);
                break;
            case "same-source-target":
                json = json.Replace(Source.Sha256, Target.Sha256, StringComparison.Ordinal);
                break;
            case "expired":
                now = Now.AddDays(16);
                break;
            case "overlong-window":
                json = json.Replace("2026-09-05T12:00:00+00:00", "2026-10-05T12:00:00+00:00", StringComparison.Ordinal);
                break;
            case "unsupported-schema":
                json = json.Replace("\"schemaVersion\":1,\"sha256\":\"" + Source.Sha256, "\"schemaVersion\":2,\"sha256\":\"" + Source.Sha256, StringComparison.Ordinal);
                break;
            case "uppercase-source":
                json = json.Replace(Source.Sha256, Source.Sha256.ToUpperInvariant(), StringComparison.Ordinal);
                break;
        }

        var bytes = Encoding.UTF8.GetBytes(json);
        var digest = Hash(bytes);
        if (mutation == "digest") digest = new string('0', 64);

        var material = WriterArtifactCompatibilityTrustTestFixture.Create(json, now);
        Assert.Throws<AgentWriterArtifactCompatibilityPolicyException>(() =>
            AgentWriterArtifactCompatibilityPolicyAdmission.VerifyAndLoad(
                bytes,
                digest,
                material.SignatureEnvelopeBytes,
                material.TrustBundleBytes,
                material.TrustBundleSha256,
                1,
                1,
                target,
                now));
    }

    [Fact]
    public void Load_RejectsInvalidPinnedDigestAndOversizedPolicyWithoutParsing()
    {
        var bytes = Encoding.UTF8.GetBytes(PolicyJson(["prepare"]));
        var invalidDigest = Assert.Throws<AgentWriterArtifactCompatibilityPolicyException>(() =>
            AgentWriterArtifactCompatibilityPolicyAdmission.VerifyAndLoad(
                bytes, "ABC", [], [], "", 1, 1, Target, Now));
        Assert.Equal(
            AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidPinnedDigest,
            invalidDigest.FailureCode);

        var oversized = new byte[AgentWriterArtifactCompatibilityPolicy.MaximumPolicyBytes + 1];
        var oversizedException = Assert.Throws<AgentWriterArtifactCompatibilityPolicyException>(() =>
            AgentWriterArtifactCompatibilityPolicyAdmission.VerifyAndLoad(
                oversized, new string('0', 64), [], [], "", 1, 1, Target, Now));
        Assert.Equal(
            AgentWriterArtifactCompatibilityPolicyFailureCode.PolicyTooLarge,
            oversizedException.FailureCode);
    }

    private static CompatibilityDecision AssertDecision(
        AgentWriterArtifactCompatibilityPolicy policy,
        CompatibilityEvaluationContext context,
        CompatibilityDecisionCode expectedCode,
        bool compatible = false)
    {
        var decision = policy.Evaluate(context);
        Assert.Equal(expectedCode, decision.Code);
        Assert.Equal(compatible, decision.IsCompatible);
        return decision;
    }

    private static AgentWriterArtifactCompatibilityPolicy Load(string json)
    {
        return WriterArtifactCompatibilityTrustTestFixture.Verify(json, Target, Now);
    }

    private static string PolicyJson(IReadOnlyList<string> phases) => $$"""
        {
          "schemaVersion":"{{AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion}}",
          "policyId":"00000000-0000-0000-0000-000000000001",
          "policySequence":1,
          "validFromUtc":"2026-08-20T12:00:00+00:00",
          "validUntilUtc":"2026-09-05T12:00:00+00:00",
          "grants":[
            {
              "source":{"schemaVersion":1,"sha256":"{{Source.Sha256}}"},
              "target":{"schemaVersion":1,"sha256":"{{Target.Sha256}}"},
              "phases":[{{string.Join(',', phases.Select(value => $"\"{value}\""))}}]
            }
          ],
          "limitations":[]
        }
        """;

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

