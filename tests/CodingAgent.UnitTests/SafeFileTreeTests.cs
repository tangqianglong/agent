using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class SafeFileTreeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-safe-tree",
        Guid.NewGuid().ToString("N"));

    public SafeFileTreeTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void EnumerateFiles_AllowsExactlyConfiguredEntryBudget()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(source.FullName, "Program.cs"), "class Program { }");

        var files = SafeFileTree.EnumerateFiles(
                _root,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                maxEntries: 2)
            .Select(Path.GetFileName)
            .ToArray();

        var file = Assert.Single(files);
        Assert.Equal("Program.cs", file);
    }

    [Fact]
    public void EnumerateFiles_RejectsBudgetPlusOneWithoutLeakingRootPath()
    {
        for (var index = 0; index < 64; index++)
            File.WriteAllText(Path.Combine(_root, $"file-{index:D2}.txt"), "x");

        var error = Assert.Throws<IOException>(() => SafeFileTree.EnumerateFiles(
                _root,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                maxEntries: 3)
            .ToArray());

        Assert.Equal(SafeFileTree.EntryLimitExceededMessage, error.Message);
        Assert.DoesNotContain(_root, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnumerateFiles_IgnoredDirectoriesStillConsumeEntryBudget()
    {
        Directory.CreateDirectory(Path.Combine(_root, "bin"));
        File.WriteAllText(Path.Combine(_root, "Program.cs"), "class Program { }");
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bin" };

        var error = Assert.Throws<IOException>(() =>
            SafeFileTree.EnumerateFiles(_root, ignored, maxEntries: 1).ToArray());

        Assert.Equal(SafeFileTree.EntryLimitExceededMessage, error.Message);
    }

    [Fact]
    public void EnumerateFiles_RejectsNonPositiveBudgetBeforeTraversal()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SafeFileTree.EnumerateFiles(
                    _root,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    maxEntries: 0)
                .ToArray());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
