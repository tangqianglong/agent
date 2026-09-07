using System.Text;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;
using Microsoft.Extensions.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class AgentWriterArtifactCompatibilityPolicyProviderTests : IDisposable
{
    private static readonly AgentWriterArtifactIdentity Source = new(1, new string('a', 64));
    private static readonly AgentWriterArtifactIdentity Target = new(1, new string('b', 64));
    private static readonly DateTimeOffset Now = new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-writer-compatibility-policy-tests",
        Guid.NewGuid().ToString("N"));

    public AgentWriterArtifactCompatibilityPolicyProviderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Load_WhenUnconfigured_UsesExactMatchOnly()
    {
        var policy = AgentWriterArtifactCompatibilityPolicyProvider.Load(
            Configuration(),
            Target,
            Now);

        Assert.False(policy.UsesReviewedAllowlist);
        Assert.True(policy.Evaluate(new CompatibilityEvaluationContext(Target, Target, AgentWriterArtifactPhase.Prepare, Now)).IsCompatible);
        Assert.False(policy.Evaluate(new CompatibilityEvaluationContext(Source, Target, AgentWriterArtifactPhase.Prepare, Now)).IsCompatible);
    }

    [Theory]
    [InlineData(AgentWriterArtifactCompatibilityPolicyProvider.PolicyPathKey)]
    [InlineData(AgentWriterArtifactCompatibilityPolicyProvider.PolicySha256Key)]
    [InlineData(AgentWriterArtifactCompatibilityPolicyProvider.SignaturePathKey)]
    [InlineData(AgentWriterArtifactCompatibilityPolicyProvider.TrustBundlePathKey)]
    [InlineData(AgentWriterArtifactCompatibilityPolicyProvider.TrustBundleSha256Key)]
    [InlineData(AgentWriterArtifactCompatibilityPolicyProvider.MinimumPolicySequenceKey)]
    [InlineData(AgentWriterArtifactCompatibilityPolicyProvider.MinimumTrustBundleSequenceKey)]
    public void Load_RejectsAnyPartialTrustConfiguration(string omittedKey)
    {
        var files = WriteMaterial();
        var settings = PolicySettings(files);
        settings.Remove(omittedKey);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            AgentWriterArtifactCompatibilityPolicyProvider.Load(Configuration(settings), Target, Now));

        Assert.Contains("configured together", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(files.PolicyPath, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(files.SignaturePath, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(files.TrustBundlePath, exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsRelativeAndMissingPathsWithoutEchoingThem()
    {
        var files = WriteMaterial();
        var relativeSettings = PolicySettings(files);
        const string relativePath = "secret-relative-policy.json";
        relativeSettings[AgentWriterArtifactCompatibilityPolicyProvider.PolicyPathKey] = relativePath;
        var relativeException = Assert.Throws<InvalidOperationException>(() =>
            AgentWriterArtifactCompatibilityPolicyProvider.Load(
                Configuration(relativeSettings),
                Target,
                Now));
        Assert.DoesNotContain(relativePath, relativeException.ToString(), StringComparison.Ordinal);

        var missingPath = Path.Combine(_root, "secret-missing-signature.json");
        var missingSettings = PolicySettings(files);
        missingSettings[AgentWriterArtifactCompatibilityPolicyProvider.SignaturePathKey] = missingPath;
        var missingException = Assert.Throws<InvalidOperationException>(() =>
            AgentWriterArtifactCompatibilityPolicyProvider.Load(
                Configuration(missingSettings),
                Target,
                Now));
        Assert.DoesNotContain(missingPath, missingException.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Load_AcceptsSignedTargetBoundPolicy()
    {
        var files = WriteMaterial();

        var policy = AgentWriterArtifactCompatibilityPolicyProvider.Load(
            Configuration(PolicySettings(files)),
            Target,
            Now);

        Assert.True(policy.UsesReviewedAllowlist);
        Assert.Equal(1, policy.PolicySequence);
        Assert.True(policy.Evaluate(new CompatibilityEvaluationContext(Source, Target, AgentWriterArtifactPhase.Prepare, Now)).IsCompatible);
        Assert.False(policy.Evaluate(new CompatibilityEvaluationContext(Source, Target, AgentWriterArtifactPhase.Dispatch, Now)).IsCompatible);
    }

    [Fact]
    public void Load_RejectsDigestSignatureAndRollbackFailuresWithoutLeakingTrustMaterial()
    {
        var files = WriteMaterial();
        var cases = new[]
        {
            ("digest", AgentWriterArtifactCompatibilityPolicyProvider.PolicySha256Key, new string('c', 64)),
            ("trust-digest", AgentWriterArtifactCompatibilityPolicyProvider.TrustBundleSha256Key, new string('d', 64)),
            ("rollback", AgentWriterArtifactCompatibilityPolicyProvider.MinimumPolicySequenceKey, "2")
        };

        foreach (var (_, key, value) in cases)
        {
            var settings = PolicySettings(files);
            settings[key] = value;
            var exception = Assert.Throws<InvalidOperationException>(() =>
                AgentWriterArtifactCompatibilityPolicyProvider.Load(
                    Configuration(settings),
                    Target,
                    Now));
            Assert.DoesNotContain(files.PolicyPath, exception.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(files.SignaturePath, exception.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(files.TrustBundlePath, exception.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(files.Material.PolicySha256, exception.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(files.Material.TrustBundleSha256, exception.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(Source.Sha256, exception.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(Target.Sha256, exception.ToString(), StringComparison.Ordinal);
        }

        File.WriteAllText(files.SignaturePath, "{}", Encoding.UTF8);
        var signatureException = Assert.Throws<InvalidOperationException>(() =>
            AgentWriterArtifactCompatibilityPolicyProvider.Load(
                Configuration(PolicySettings(files)),
                Target,
                Now));
        Assert.Contains("InvalidSignatureEnvelope", signatureException.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(files.SignaturePath, signatureException.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsPolicyFileReparsePointWhenPlatformSupportsIt()
    {
        var files = WriteMaterial();
        var linkPath = Path.Combine(_root, "linked-policy.json");
        try
        {
            File.CreateSymbolicLink(linkPath, files.PolicyPath);
        }
        catch (Exception creationException) when (
            creationException is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        var settings = PolicySettings(files);
        settings[AgentWriterArtifactCompatibilityPolicyProvider.PolicyPathKey] = linkPath;
        var exception = Assert.Throws<InvalidOperationException>(() =>
            AgentWriterArtifactCompatibilityPolicyProvider.Load(
                Configuration(settings),
                Target,
                Now));

        Assert.Contains("reparse point", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(linkPath, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(files.Material.PolicySha256, exception.ToString(), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0) continue;
            if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                Directory.Delete(entry);
            else
                File.Delete(entry);
        }

        Directory.Delete(_root, recursive: true);
    }

    private MaterialFiles WriteMaterial()
    {
        var material = WriterArtifactCompatibilityTrustTestFixture.Create(PolicyJson(), Now);
        return new MaterialFiles(
            Write("reviewed-policy.json", material.PolicyBytes),
            Write("reviewed-policy.signature.json", material.SignatureEnvelopeBytes),
            Write("reviewed-trust-bundle.json", material.TrustBundleBytes),
            material);
    }

    private string Write(string fileName, byte[] bytes)
    {
        var path = Path.Combine(_root, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static IConfiguration Configuration(IReadOnlyDictionary<string, string?>? settings = null) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? new Dictionary<string, string?>())
            .Build();

    private static Dictionary<string, string?> PolicySettings(MaterialFiles files) =>
        new()
        {
            [AgentWriterArtifactCompatibilityPolicyProvider.PolicyPathKey] = files.PolicyPath,
            [AgentWriterArtifactCompatibilityPolicyProvider.PolicySha256Key] = files.Material.PolicySha256,
            [AgentWriterArtifactCompatibilityPolicyProvider.SignaturePathKey] = files.SignaturePath,
            [AgentWriterArtifactCompatibilityPolicyProvider.TrustBundlePathKey] = files.TrustBundlePath,
            [AgentWriterArtifactCompatibilityPolicyProvider.TrustBundleSha256Key] = files.Material.TrustBundleSha256,
            [AgentWriterArtifactCompatibilityPolicyProvider.MinimumPolicySequenceKey] = "1",
            [AgentWriterArtifactCompatibilityPolicyProvider.MinimumTrustBundleSequenceKey] = "1"
        };

    private static string PolicyJson() => $$"""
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
              "phases":["prepare"]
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
