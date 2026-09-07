using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodingAgent.UnitTests;

public sealed class KubernetesArtifactTestReaderTests
{
    [Fact]
    public void ExternalPassedEvidenceUsesConfiguredRootAndExpectedAttempt()
    {
        using var f = new Fixture();
        f.Write(f.External, "external");
        f.Write(Path.Combine(f.Repository, "artifacts"), "stale repository payload");
        Assert.Equal("external", f.Read());
    }

    [Fact]
    public void DefaultRepositoryEvidenceRemainsSupported()
    {
        using var f = new Fixture();
        f.Write(Path.Combine(f.Repository, "artifacts"), "default");
        Assert.Equal("default", KubernetesArtifactTestReader.ReadFromRoot(f.Repository, null, null, "rendered-base.yaml"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("contains space")]
    [InlineData("invalid\n")]
    public void ExternalRootRequiresValidExpectedAttempt(string? attempt)
    {
        using var f = new Fixture();
        f.Write(f.External, "data");
        Assert.Throws<InvalidOperationException>(() => KubernetesArtifactTestReader.ReadFromRoot(
            f.Repository, f.External, attempt, "rendered-base.yaml"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative")]
    [InlineData(" ")]
    public void InvalidConfiguredRootCannotFallBack(string root)
    {
        using var f = new Fixture();
        f.Write(Path.Combine(f.Repository, "artifacts"), "stale fallback");
        Assert.Throws<InvalidOperationException>(() => KubernetesArtifactTestReader.ReadFromRoot(
            f.Repository, root, Fixture.Attempt, "rendered-base.yaml"));
    }

    [Fact]
    public void ConfiguredRootMustBeDisjointAndCannotTraverse()
    {
        using var f = new Fixture();
        foreach (var root in new[] { f.Repository, Path.Combine(f.Repository, "artifacts"), f.Root,
                     Path.Combine(f.External, "..", "external") })
            Assert.Throws<InvalidOperationException>(() => KubernetesArtifactTestReader.ReadFromRoot(
                f.Repository, root, Fixture.Attempt, "rendered-base.yaml"));
    }

    [Fact]
    public void MissingExternalEvidenceDoesNotFallBack()
    {
        using var f = new Fixture();
        f.Write(Path.Combine(f.Repository, "artifacts"), "stale fallback");
        Assert.Throws<DirectoryNotFoundException>(() => f.Read());
    }

    [Theory]
    [InlineData("wrong-attempt", "passed", "attempt")]
    [InlineData(Fixture.Attempt, "failed", "not passed")]
    public void WrongAttemptOrFailedStateCannotPass(string attempt, string state, string message)
    {
        using var f = new Fixture();
        f.Write(f.External, "data", attempt: attempt, state: state);
        Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => f.Read()).Message);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("length")]
    [InlineData("duplicate")]
    [InlineData("unbound")]
    public void ExistingLengthHashAndExactRecordBindingsRemainRequired(string mutation)
    {
        using var f = new Fixture();
        f.Write(f.External, "data", mutation: mutation);
        Assert.Throws<InvalidOperationException>(() => f.Read());
    }

    [Fact]
    public void MissingStatusIsNotAccepted()
    {
        using var f = new Fixture();
        f.Write(f.External, "data");
        File.Delete(Path.Combine(f.External, "kubernetes", "gate-status.json"));
        Assert.Throws<FileNotFoundException>(() => f.Read());
    }

    [Fact]
    public void ModifiedPayloadCannotUseOldPassedBinding()
    {
        using var f = new Fixture();
        f.Write(f.External, "data");
        File.WriteAllText(Path.Combine(f.External, "kubernetes", "rendered-base.yaml"), "changed");
        Assert.Throws<InvalidOperationException>(() => f.Read());
    }

    [Theory]
    [InlineData("../outside.yaml")]
    [InlineData("gate-status.json")]
    public void OnlyReviewedArtifactLeavesCanBeRead(string fileName)
    {
        using var f = new Fixture();
        Assert.Throws<ArgumentOutOfRangeException>(() => KubernetesArtifactTestReader.ReadFromRoot(
            f.Repository, f.External, Fixture.Attempt, fileName));
    }

    [Fact]
    public void RunningAttemptDoesNotBecomeAPassAfterWaitExpires()
    {
        using var f = new Fixture();
        f.Write(f.External, "data", state: "running");
        Assert.Throws<TimeoutException>(() => f.Read());
    }

    private sealed class Fixture : IDisposable
    {
        internal const string Attempt = "unit-classified-attempt";
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "coding-agent-k8s-reader-" + Guid.NewGuid().ToString("N"));
        internal string Repository => Path.Combine(Root, "repository");
        internal string External => Path.Combine(Root, "external");
        internal Fixture()
        {
            Directory.CreateDirectory(Path.Combine(Repository, ".github", "workflows"));
            File.WriteAllText(Path.Combine(Repository, "CodingAgent.slnx"), "");
            File.WriteAllText(Path.Combine(Repository, "Directory.Build.props"), "");
            Directory.CreateDirectory(External);
        }
        internal string Read() => KubernetesArtifactTestReader.ReadFromRoot(
            Repository, External, Attempt, "rendered-base.yaml", TimeSpan.FromSeconds(1));
        internal void Write(string parent, string data, string attempt = Attempt, string state = "passed", string? mutation = null)
        {
            var directory = Directory.CreateDirectory(Path.Combine(parent, "kubernetes")).FullName;
            var payload = Encoding.UTF8.GetBytes(data);
            File.WriteAllBytes(Path.Combine(directory, "rendered-base.yaml"), payload);
            var record = new
            {
                path = mutation == "unbound" ? "validation-input.yaml" : "rendered-base.yaml",
                length = payload.LongLength + (mutation == "length" ? 1 : 0),
                sha256 = mutation == "hash" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant()
            };
            File.WriteAllText(Path.Combine(directory, "gate-status.json"), JsonSerializer.Serialize(new
            {
                schema = "coding-agent-kubernetes-gate-artifacts/v1",
                attemptId = attempt,
                state,
                files = mutation == "duplicate" ? new[] { record, record } : new[] { record }
            }));
        }
        public void Dispose()
        {
            var path = Path.GetFullPath(Root);
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(path).StartsWith("coding-agent-k8s-reader-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unsafe test cleanup path.");
            Directory.Delete(path, recursive: true);
        }
    }
}
