using CodingAgent.Application.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DurableIdentityTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-durable-identity-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void ExplicitSourceLockResource_IsVersionedNormalizedAndNonReversible()
    {
        var composed = SourceMutationLockResource.CreateExplicit(" tenant/仓库/café ");
        var decomposed = SourceMutationLockResource.CreateExplicit("tenant/仓库/café");

        Assert.Equal(composed, decomposed);
        Assert.StartsWith(SourceMutationLockResource.ExplicitPrefix, composed, StringComparison.Ordinal);
        Assert.Equal(SourceMutationLockResource.ExplicitPrefix.Length + 64, composed.Length);
        Assert.DoesNotContain("tenant", composed, StringComparison.Ordinal);
    }

    [Fact]
    public void RepositoryPathIdentity_NormalizesTrailingSeparatorsAndRelativeSegments()
    {
        Directory.CreateDirectory(_root);
        var nested = Path.Combine(_root, "nested");
        Directory.CreateDirectory(nested);

        var direct = RepositoryPathIdentity.Compute(nested);
        var trailing = RepositoryPathIdentity.Compute(nested + Path.DirectorySeparatorChar);
        var relativeSegments = RepositoryPathIdentity.Compute(
            Path.Combine(nested, "..", "nested", "."));

        Assert.Equal(direct, trailing);
        Assert.Equal(direct, relativeSegments);
        Assert.Equal(64, direct.Length);
        Assert.All(direct, character => Assert.True(
            character is >= '0' and <= '9' or >= 'a' and <= 'f'));
    }

    [Fact]
    public void RepositoryPathIdentity_UsesPlatformPathCaseSemantics()
    {
        Directory.CreateDirectory(_root);
        var lower = RepositoryPathIdentity.Compute(_root.ToLowerInvariant());
        var upper = RepositoryPathIdentity.Compute(_root.ToUpperInvariant());

        if (OperatingSystem.IsWindows())
            Assert.Equal(lower, upper);
        else
            Assert.NotEqual(lower, upper);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void RepositoryPathIdentity_RejectsBlankPaths(string path)
    {
        Assert.Throws<ArgumentException>(() => RepositoryPathIdentity.Compute(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
