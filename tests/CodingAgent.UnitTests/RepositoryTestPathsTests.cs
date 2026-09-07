namespace CodingAgent.UnitTests;

public sealed class RepositoryTestPathsTests
{
    [Fact]
    public void FindRepositoryRoot_ValidConfiguredRoot_ReturnsNormalizedRoot()
    {
        using var repository = TemporaryDirectory.CreateRepository();
        var configuredRoot = repository.Path + Path.DirectorySeparatorChar;

        var actual = RepositoryTestPaths.FindRepositoryRoot(configuredRoot);

        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path)), actual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative-repository")]
    public void FindRepositoryRoot_InvalidConfiguredRoot_IsRejectedWithoutFallback(string configuredRoot)
    {
        using var fallbackRepository = TemporaryDirectory.CreateRepository();

        var exception = Assert.Throws<InvalidOperationException>(
            () => RepositoryTestPaths.FindRepositoryRoot(configuredRoot, fallbackRepository.Path));

        Assert.Contains("CODING_AGENT_REPOSITORY_ROOT", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FindRepositoryRoot_ConfiguredRootMissingMarkers_IsRejectedWithoutFallback()
    {
        using var invalidRepository = new TemporaryDirectory();
        using var fallbackRepository = TemporaryDirectory.CreateRepository();

        var exception = Assert.Throws<DirectoryNotFoundException>(
            () => RepositoryTestPaths.FindRepositoryRoot(
                invalidRepository.Path,
                fallbackRepository.Path));

        Assert.Contains("CODING_AGENT_REPOSITORY_ROOT", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FindRepositoryRoot_SearchesAncestorsWhenNoRootIsConfigured()
    {
        using var repository = TemporaryDirectory.CreateRepository();
        var nested = Directory.CreateDirectory(
            Path.Combine(repository.Path, "artifacts", "tests", "net10.0")).FullName;

        var actual = RepositoryTestPaths.FindRepositoryRoot(null, nested);

        Assert.Equal(repository.Path, actual);
    }

    [Fact]
    public void FindRepositoryRoot_NoValidAncestor_Throws()
    {
        using var directory = new TemporaryDirectory();
        var nested = Directory.CreateDirectory(Path.Combine(directory.Path, "one", "two")).FullName;

        Assert.Throws<DirectoryNotFoundException>(
            () => RepositoryTestPaths.FindRepositoryRoot(null, nested));
    }

    [Theory]
    [InlineData("CodingAgent.slnx")]
    [InlineData("Directory.Build.props")]
    [InlineData(".github/workflows")]
    public void FindRepositoryRoot_RequiresEveryRepositoryMarker(string missingMarker)
    {
        using var repository = TemporaryDirectory.CreateRepository();
        var markerPath = Path.Combine(
            repository.Path,
            missingMarker.Replace('/', Path.DirectorySeparatorChar));
        if (Directory.Exists(markerPath))
            Directory.Delete(markerPath);
        else
            File.Delete(markerPath);

        Assert.Throws<DirectoryNotFoundException>(
            () => RepositoryTestPaths.FindRepositoryRoot(repository.Path));
    }

    [Fact]
    public void GetRepositoryFileFromRoot_ReturnsExistingRepositoryFile()
    {
        using var repository = TemporaryDirectory.CreateRepository();
        var expected = System.IO.Path.Combine(repository.Path, "docs", "contract.txt");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(expected)!);
        File.WriteAllText(expected, "reviewed");

        var actual = RepositoryTestPaths.GetRepositoryFileFromRoot(
            repository.Path,
            "docs",
            "contract.txt");

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void GetRepositoryFileFromRoot_MissingFile_ThrowsWithResolvedPath()
    {
        using var repository = TemporaryDirectory.CreateRepository();
        var expected = System.IO.Path.Combine(repository.Path, "docs", "missing.txt");

        var exception = Assert.Throws<FileNotFoundException>(
            () => RepositoryTestPaths.GetRepositoryFileFromRoot(
                repository.Path,
                "docs",
                "missing.txt"));

        Assert.Equal(expected, exception.FileName);
    }

    [Fact]
    public void GetRepositoryDirectoryFromRoot_ReturnsExistingRepositoryDirectory()
    {
        using var repository = TemporaryDirectory.CreateRepository();
        var expected = Directory.CreateDirectory(
            System.IO.Path.Combine(repository.Path, "tests", "contracts")).FullName;

        var actual = RepositoryTestPaths.GetRepositoryDirectoryFromRoot(
            repository.Path,
            "tests",
            "contracts");

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void RepositoryPathResolution_RejectsParentTraversal()
    {
        using var repository = TemporaryDirectory.CreateRepository();

        var exception = Assert.Throws<InvalidOperationException>(
            () => RepositoryTestPaths.GetRepositoryFileFromRoot(
                repository.Path,
                "..",
                "outside.txt"));

        Assert.Contains("escapes", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GetReviewedReplayContractManifest_ReturnsManifestFromValidatedRoot()
    {
        using var repository = TemporaryDirectory.CreateRepository(includeReviewedManifest: true);

        var actual = RepositoryTestPaths.GetReviewedReplayContractManifest(repository.Path);

        Assert.Equal(
            Path.Combine(
                repository.Path,
                "deploy",
                "replay-contract-manifests",
                "coding-agent-worker-v1.json"),
            actual);
    }

    [Fact]
    public void GetReviewedReplayContractManifest_MissingManifest_Throws()
    {
        using var repository = TemporaryDirectory.CreateRepository();

        var exception = Assert.Throws<FileNotFoundException>(
            () => RepositoryTestPaths.GetReviewedReplayContractManifest(repository.Path));

        Assert.Equal(
            Path.Combine(
                repository.Path,
                "deploy",
                "replay-contract-manifests",
                "coding-agent-worker-v1.json"),
            exception.FileName);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "coding-agent-repository-test-paths",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public static TemporaryDirectory CreateRepository(bool includeReviewedManifest = false)
        {
            var directory = new TemporaryDirectory();
            File.WriteAllText(System.IO.Path.Combine(directory.Path, "CodingAgent.slnx"), string.Empty);
            File.WriteAllText(System.IO.Path.Combine(directory.Path, "Directory.Build.props"), string.Empty);
            Directory.CreateDirectory(System.IO.Path.Combine(directory.Path, ".github", "workflows"));

            if (includeReviewedManifest)
            {
                var manifestDirectory = Directory.CreateDirectory(System.IO.Path.Combine(
                    directory.Path,
                    "deploy",
                    "replay-contract-manifests"));
                File.WriteAllText(
                    System.IO.Path.Combine(manifestDirectory.FullName, "coding-agent-worker-v1.json"),
                    "{}");
            }

            return directory;
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
