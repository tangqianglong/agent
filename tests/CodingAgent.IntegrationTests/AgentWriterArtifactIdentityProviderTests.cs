using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.IntegrationTests;

public sealed class AgentWriterArtifactIdentityProviderTests
{
    [Fact]
    public void Compute_IsStableCanonicalAndSensitiveToFileContent()
    {
        using var artifact = new TemporaryArtifact();
        artifact.Write("z-last.dll", "z-v1");
        artifact.Write("nested/a-first.dll", "a-v1");

        var first = AgentWriterArtifactIdentityProvider.Compute(artifact.Root);
        var second = AgentWriterArtifactIdentityProvider.Compute(artifact.Root);

        Assert.Equal(first, second);
        Assert.Equal(AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion, first.SchemaVersion);
        Assert.True(AgentWriterArtifactIdentityProtocol.IsCanonicalSha256(first.Sha256));

        artifact.Write("nested/a-first.dll", "a-v2");
        var changed = AgentWriterArtifactIdentityProvider.Compute(artifact.Root);
        Assert.NotEqual(first.Sha256, changed.Sha256);
    }

    [Fact]
    public void Compute_MatchesLocalNativeReleaseProtocolVector()
    {
        using var artifact = new TemporaryArtifact();
        artifact.Write("app/CodingAgent.Api.dll", "api-binary");
        artifact.Write("config/replay-manifest.json", "{}\n");

        var identity = AgentWriterArtifactIdentityProvider.Compute(artifact.Root);

        Assert.Equal(
            "f827babb784f1afb05eee90d45be6038a22575a5b15f4ea443d77afcc54472bb",
            identity.Sha256);
    }

    [Fact]
    public void Compute_BindsCanonicalRelativePaths()
    {
        using var artifact = new TemporaryArtifact();
        artifact.Write("component.dll", "same bytes");
        var original = AgentWriterArtifactIdentityProvider.Compute(artifact.Root);

        Directory.CreateDirectory(Path.Combine(artifact.Root, "nested"));
        File.Move(
            Path.Combine(artifact.Root, "component.dll"),
            Path.Combine(artifact.Root, "nested", "component.dll"));

        var moved = AgentWriterArtifactIdentityProvider.Compute(artifact.Root);
        Assert.NotEqual(original.Sha256, moved.Sha256);
    }

    [Fact]
    public void Compute_RejectsMissingAndEmptyTrees()
    {
        using var artifact = new TemporaryArtifact();
        Assert.Throws<InvalidOperationException>(() =>
            AgentWriterArtifactIdentityProvider.Compute(artifact.Root));
        Assert.Throws<InvalidOperationException>(() =>
            AgentWriterArtifactIdentityProvider.Compute(Path.Combine(artifact.Root, "missing")));
    }

    [Fact]
    public void Compute_RejectsSymbolicLinksOrReparsePoints()
    {
        using var artifact = new TemporaryArtifact();
        artifact.Write("target.dll", "target");
        var link = Path.Combine(artifact.Root, "linked.dll");
        try
        {
            File.CreateSymbolicLink(link, Path.Combine(artifact.Root, "target.dll"));
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        Assert.Throws<InvalidOperationException>(() =>
            AgentWriterArtifactIdentityProvider.Compute(artifact.Root));
    }

    [Theory]
    [InlineData(0, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData(2, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData(1, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(1, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData(1, "gaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Protocol_RejectsNonCanonicalIdentity(short schemaVersion, string sha256)
    {
        Assert.False(AgentWriterArtifactIdentityProtocol.IsValid(
            new AgentWriterArtifactIdentity(schemaVersion, sha256)));
    }

    private sealed class TemporaryArtifact : IDisposable
    {
        public TemporaryArtifact()
        {
            Root = Path.Combine(Path.GetTempPath(), "coding-agent-writer-artifact-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Write(string relativePath, string value)
        {
            var path = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
        }

        public void Dispose()
        {
            if (!Directory.Exists(Root))
                return;

            foreach (var entry in Directory.EnumerateFileSystemEntries(Root, "*", SearchOption.AllDirectories))
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0)
                    continue;
                if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                    Directory.Delete(entry);
                else
                    File.Delete(entry);
            }

            Directory.Delete(Root, recursive: true);
        }
    }
}

