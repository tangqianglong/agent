using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.ReplayContractPreflight;

namespace CodingAgent.UnitTests;

public sealed class ReplayWriterArtifactAdmissionLoaderTests : IDisposable
{
    private static readonly DateTimeOffset Now =
        new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly AgentWriterArtifactIdentity Source = new(1, new string('b', 64));
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-replay-admission-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Load_ComputesTargetFromBytesAndDefaultsToExactMatchOnly()
    {
        var targetRoot = CreateTargetArtifact();

        var admission = ReplayWriterArtifactAdmissionLoader.Load(
            targetRoot,
            policyPath: null,
            policySha256: null,
            signaturePath: null,
            trustBundlePath: null,
            trustBundleSha256: null,
            minimumPolicySequence: null,
            minimumTrustBundleSequence: null,
            Now);

        Assert.Equal(AgentWriterArtifactIdentityCalculator.Compute(targetRoot), admission.Target);
        var decision = admission.Policy.Evaluate(
            new CompatibilityEvaluationContext(
                admission.Target,
                admission.Target,
                AgentWriterArtifactPhase.RunAttempt,
                Now));
        Assert.Equal(CompatibilityDecisionCode.ExactIdentity, decision.Code);
        Assert.True(decision.IsCompatible);
    }

    [Fact]
    public void Load_UsesSignedTargetBoundPolicyWithSharedEvaluator()
    {
        var targetRoot = CreateTargetArtifact();
        var target = AgentWriterArtifactIdentityCalculator.Compute(targetRoot);
        var files = WriteMaterial(PolicyJson(target));

        var admission = ReplayWriterArtifactAdmissionLoader.Load(
            targetRoot,
            files.PolicyPath,
            files.Material.PolicySha256,
            files.SignaturePath,
            files.TrustBundlePath,
            files.Material.TrustBundleSha256,
            minimumPolicySequence: 1,
            minimumTrustBundleSequence: 1,
            Now);

        var decision = admission.Policy.Evaluate(
            new CompatibilityEvaluationContext(
                Source,
                admission.Target,
                AgentWriterArtifactPhase.RunAttempt,
                Now));
        Assert.Equal(CompatibilityDecisionCode.ReviewedGrant, decision.Code);
        Assert.True(decision.IsCompatible);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("relative-target")]
    [InlineData("relative-policy")]
    [InlineData("digest")]
    [InlineData("signature")]
    [InlineData("rollback")]
    public void Load_FailsClosedWithoutLeakingPathsDigestsOrSignatures(string mutation)
    {
        var targetRoot = CreateTargetArtifact();
        var target = AgentWriterArtifactIdentityCalculator.Compute(targetRoot);
        var files = WriteMaterial(PolicyJson(target));
        string? policyPath = files.PolicyPath;
        string? policyDigest = files.Material.PolicySha256;
        string? signaturePath = files.SignaturePath;
        string? trustBundlePath = files.TrustBundlePath;
        string? trustBundleDigest = files.Material.TrustBundleSha256;
        long? minimumPolicySequence = 1;
        long? minimumTrustBundleSequence = 1;

        switch (mutation)
        {
            case "partial":
                policyDigest = null;
                break;
            case "relative-target":
                targetRoot = "relative-target";
                break;
            case "relative-policy":
                policyPath = "relative-policy.json";
                break;
            case "digest":
                policyDigest = new string('c', 64);
                break;
            case "signature":
                File.WriteAllText(signaturePath, "{}", Encoding.UTF8);
                break;
            case "rollback":
                minimumPolicySequence = 2;
                break;
        }

        var exception = Assert.Throws<ReplayWriterArtifactAdmissionException>(() =>
            ReplayWriterArtifactAdmissionLoader.Load(
                targetRoot,
                policyPath,
                policyDigest,
                signaturePath,
                trustBundlePath,
                trustBundleDigest,
                minimumPolicySequence,
                minimumTrustBundleSequence,
                Now));

        var diagnostic = exception.ToString();
        Assert.DoesNotContain(files.PolicyPath, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(files.SignaturePath, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(files.TrustBundlePath, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(files.Material.PolicySha256, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(files.Material.TrustBundleSha256, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(Source.Sha256, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(target.Sha256, diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsPolicySymlinkWhenPlatformSupportsIt()
    {
        var targetRoot = CreateTargetArtifact();
        var target = AgentWriterArtifactIdentityCalculator.Compute(targetRoot);
        var files = WriteMaterial(PolicyJson(target));
        var linkPath = Path.Combine(_root, "policy-link.json");
        try
        {
            File.CreateSymbolicLink(linkPath, files.PolicyPath);
        }
        catch (Exception creationException) when (
            creationException is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        var exception = Assert.Throws<ReplayWriterArtifactAdmissionException>(() =>
            ReplayWriterArtifactAdmissionLoader.Load(
                targetRoot,
                linkPath,
                files.Material.PolicySha256,
                files.SignaturePath,
                files.TrustBundlePath,
                files.Material.TrustBundleSha256,
                1,
                1,
                Now));
        Assert.Equal(ReplayWriterArtifactAdmissionFailureCode.PolicyReparsePoint, exception.FailureCode);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(
                     _root,
                     "*",
                     SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0) continue;
            if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                Directory.Delete(entry);
            else
                File.Delete(entry);
        }
        Directory.Delete(_root, recursive: true);
    }

    private string CreateTargetArtifact()
    {
        var path = Path.Combine(_root, "target");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "agent.dll"), "immutable-agent-bytes", Encoding.UTF8);
        return path;
    }

    private MaterialFiles WriteMaterial(string policyJson)
    {
        var material = WriterArtifactCompatibilityTrustTestFixture.Create(policyJson, Now);
        return new MaterialFiles(
            WriteOutsideTarget("reviewed-policy.json", material.PolicyBytes),
            WriteOutsideTarget("reviewed-policy.signature.json", material.SignatureEnvelopeBytes),
            WriteOutsideTarget("reviewed-trust-bundle.json", material.TrustBundleBytes),
            material);
    }

    private string WriteOutsideTarget(string fileName, byte[] bytes)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string PolicyJson(AgentWriterArtifactIdentity target) => $$"""
        {
          "schemaVersion":"{{AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion}}",
          "policyId":"00000000-0000-0000-0000-000000000003",
          "policySequence":1,
          "validFromUtc":"2026-08-20T12:00:00+00:00",
          "validUntilUtc":"2026-09-05T12:00:00+00:00",
          "grants":[
            {
              "source":{"schemaVersion":1,"sha256":"{{Source.Sha256}}"},
              "target":{"schemaVersion":1,"sha256":"{{target.Sha256}}"},
              "phases":["run-attempt"]
            }
          ],
          "limitations":[]
        }
        """;

    private sealed record MaterialFiles(
        string PolicyPath,
        string SignaturePath,
        string TrustBundlePath,
        SignedWriterArtifactCompatibilityMaterial Material);
}
