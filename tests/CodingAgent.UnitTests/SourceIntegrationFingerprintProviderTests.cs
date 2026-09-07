using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class SourceIntegrationFingerprintProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-source-fingerprint",
        Guid.NewGuid().ToString("N"));
    private readonly SourceIntegrationFingerprintProvider _sut;

    public SourceIntegrationFingerprintProviderTests()
    {
        Directory.CreateDirectory(_root);
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
        _sut = new SourceIntegrationFingerprintProvider(validator, new AgentOptions { MaxIndexFileBytes = 1024 * 1024 });
    }

    [Fact]
    public async Task CreateAndObserve_MatchPreAndPostTreeAcrossCreateUpdateDelete()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "update.txt"), "before");
        await File.WriteAllTextAsync(Path.Combine(_root, "delete.txt"), "remove");
        var patches = new[]
        {
            Patch(
                Update("update.txt", "before", "after"),
                Delete("delete.txt", "remove"),
                Create("new.txt", "created"))
        };

        var fingerprint = _sut.Create(patches);

        Assert.Equal(64, fingerprint.PatchSetHash.Length);
        Assert.Equal(fingerprint.PreTreeHash, await _sut.ObserveTreeHashAsync(_root, fingerprint.AffectedPaths));

        await File.WriteAllTextAsync(Path.Combine(_root, "update.txt"), "after");
        File.Delete(Path.Combine(_root, "delete.txt"));
        await File.WriteAllTextAsync(Path.Combine(_root, "new.txt"), "created");

        Assert.Equal(fingerprint.PostTreeHash, await _sut.ObserveTreeHashAsync(_root, fingerprint.AffectedPaths));
    }

    [Fact]
    public void Create_SimulatesSequentialChangesToTheSamePath()
    {
        var patches = new[]
        {
            Patch(Create("a.txt", "one")),
            Patch(Update("a.txt", "one", "two")),
            Patch(Delete("a.txt", "two"))
        };

        var fingerprint = _sut.Create(patches);
        var equivalent = _sut.Create([Patch(Create("a.txt", "one")), Patch(Delete("a.txt", "one"))]);

        Assert.Equal(fingerprint.PreTreeHash, fingerprint.PostTreeHash);
        Assert.Equal(equivalent.PreTreeHash, fingerprint.PreTreeHash);
        Assert.Equal(equivalent.PostTreeHash, fingerprint.PostTreeHash);
        Assert.NotEqual(equivalent.PatchSetHash, fingerprint.PatchSetHash);
    }

    [Fact]
    public async Task ObserveTreeHash_IsBomAwareButDetectsSemanticDrift()
    {
        var path = Path.Combine(_root, "a.txt");
        await File.WriteAllTextAsync(path, "same", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var fingerprint = _sut.Create([Patch(Update("a.txt", "same", "next"))]);

        Assert.Equal(fingerprint.PreTreeHash, await _sut.ObserveTreeHashAsync(_root, fingerprint.AffectedPaths));

        await File.WriteAllTextAsync(path, "changed");
        Assert.NotEqual(fingerprint.PreTreeHash, await _sut.ObserveTreeHashAsync(_root, fingerprint.AffectedPaths));
    }

    [Fact]
    public void Create_RejectsDivergentSequentialOriginalContent()
    {
        var patches = new[]
        {
            Patch(Create("a.txt", "one")),
            Patch(Update("a.txt", "different", "two"))
        };

        var exception = Assert.Throws<InvalidOperationException>(() => _sut.Create(patches));
        Assert.Contains("disagree", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("a/../../outside.txt")]
    [InlineData("/absolute.txt")]
    public void Create_RejectsUnsafePaths(string path)
    {
        Assert.ThrowsAny<Exception>(() => _sut.Create([Patch(Create(path, "content"))]));
    }

    private static CodePatch Patch(params FilePatch[] changes) => new()
    {
        WorkItemId = "step",
        Changes = changes.ToList()
    };

    private static FilePatch Create(string path, string content) => new()
    {
        FilePath = path,
        Operation = PatchOperation.Create,
        NewContent = content
    };

    private static FilePatch Update(string path, string original, string next) => new()
    {
        FilePath = path,
        Operation = PatchOperation.Update,
        OriginalContent = original,
        OriginalContentHash = Hash(original),
        NewContent = next
    };

    private static FilePatch Delete(string path, string original) => new()
    {
        FilePath = path,
        Operation = PatchOperation.Delete,
        OriginalContent = original,
        OriginalContentHash = Hash(original)
    };

    private static string Hash(string content) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
