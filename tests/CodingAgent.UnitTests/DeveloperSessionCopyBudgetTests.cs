using System.Reflection;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class DeveloperSessionCopyBudgetTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(5, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(5, true)]
    public async Task DirectoryOnlyTree_RejectsEntryExcess(int count, bool nested)
    {
        using var tree = new OwnedTree();
        for (var i = 1; i <= count; i++)
            tree.SourceDirectory(nested ? string.Join('/', Enumerable.Range(1, i).Select(n => "d" + n)) : "d" + i);
        var options = Limits(entries: count - 1);
        await Assert.ThrowsAsync<IOException>(() => CopyAsync(tree, options));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Files_AlsoConsumeTreeEntryBudget(int count)
    {
        using var tree = new OwnedTree();
        for (var i = 0; i < count; i++) tree.SourceFile("f" + i, []);
        await Assert.ThrowsAsync<IOException>(() => CopyAsync(tree, Limits(entries: count - 1)));
    }

    [Theory]
    [InlineData(".git")]
    [InlineData("bin")]
    [InlineData("node_modules")]
    public async Task IgnoredDirectory_StillConsumesOneObservedEntry(string ignored)
    {
        using var tree = new OwnedTree();
        tree.SourceDirectory(ignored);
        tree.SourceDirectory("kept");
        await Assert.ThrowsAsync<IOException>(() => CopyAsync(tree, Limits(entries: 1)));
        Assert.False(Directory.Exists(Path.Combine(tree.Destination, ignored)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(1024)]
    public async Task ExactMixedBudget_PreservesEmptyDirectoriesAndFileBytes(int length)
    {
        using var tree = new OwnedTree();
        tree.SourceDirectory("empty");
        tree.SourceFile("root.bin", Payload(length));
        tree.SourceFile("d/input.bin", Payload(length));
        await CopyAsync(tree, Limits(files: 2, entries: 4, fileBytes: length, bytes: 2 * length));
        Assert.True(Directory.Exists(Path.Combine(tree.Destination, "empty")));
        Assert.Equal(Payload(length), File.ReadAllBytes(Path.Combine(tree.Destination, "root.bin")));
        Assert.Equal(Payload(length), File.ReadAllBytes(Path.Combine(tree.Destination, "d/input.bin")));
        tree.AssertFilesReleased();
    }

    [Theory]
    [InlineData(".git")]
    [InlineData("OBJ")]
    [InlineData("TestResults")]
    public async Task IgnoredSubtree_IsNotTraversedOrMaterialized(string ignored)
    {
        using var tree = new OwnedTree();
        tree.SourceFile(ignored + "/nested/large.bin", Payload(32));
        tree.SourceFile("kept.bin", [7]);
        await CopyAsync(tree, Limits(files: 1, entries: 2, fileBytes: 1, bytes: 1));
        Assert.False(Directory.Exists(Path.Combine(tree.Destination, ignored)));
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(Path.Combine(tree.Destination, "kept.bin")));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task FileCountLimit_RemainsEnforced(int count)
    {
        using var tree = new OwnedTree();
        for (var i = 0; i < count; i++) tree.SourceFile("f" + i, []);
        await Assert.ThrowsAsync<IOException>(() => CopyAsync(tree, Limits(files: count - 1)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(65536)]
    public async Task ExactFileByteLimit_CopiesBytesAndReleasesHandles(int length)
    {
        using var tree = new OwnedTree();
        tree.SourceFile("input.bin", Payload(length));
        await CopyAsync(tree, Limits(fileBytes: Math.Max(1, length), bytes: Math.Max(1, length)));
        Assert.Equal(Payload(length), File.ReadAllBytes(Path.Combine(tree.Destination, "input.bin")));
        tree.AssertFilesReleased();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(65536)]
    [InlineData(65537)]
    public async Task OversizedFile_IsRejectedBeforeDestinationFileCreation(int limit)
    {
        using var tree = new OwnedTree();
        tree.SourceFile("input.bin", Payload(limit + 1));
        await Assert.ThrowsAsync<IOException>(() => CopyAsync(tree, Limits(fileBytes: limit)));
        Assert.False(File.Exists(Path.Combine(tree.Destination, "input.bin")));
        tree.AssertFilesReleased();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(65537)]
    public async Task ExactAggregateBudget_AllowsEmptyFilesAfterExhaustion(int length)
    {
        using var tree = new OwnedTree();
        tree.SourceFile("first.bin", Payload(length));
        tree.SourceFile("second.bin", Payload(length));
        tree.SourceFile("empty.bin", []);
        await CopyAsync(tree, Limits(fileBytes: length, bytes: 2 * length));
        foreach (var name in new[] { "first.bin", "second.bin" })
            Assert.Equal(Payload(length), File.ReadAllBytes(Path.Combine(tree.Destination, name)));
        Assert.Empty(File.ReadAllBytes(Path.Combine(tree.Destination, "empty.bin")));
        tree.AssertFilesReleased();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(65537)]
    public async Task AggregateBudget_CannotBeResetForEachFile(int length)
    {
        using var tree = new OwnedTree();
        tree.SourceFile("first.bin", Payload(length));
        tree.SourceFile("second.bin", Payload(length));
        await Assert.ThrowsAsync<IOException>(() => CopyAsync(tree, Limits(fileBytes: length, bytes: 2 * length - 1)));
        Assert.True(Directory.EnumerateFiles(tree.Destination).Sum(f => new FileInfo(f).Length) <= 2 * length - 1);
        tree.AssertFilesReleased();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task ExistingDestinationFile_IsNeverTruncatedOrOverwritten(int sourceLength)
    {
        using var tree = new OwnedTree();
        tree.SourceFile("input.bin", Payload(sourceLength));
        tree.DestinationFile("input.bin", [0xa5, 0x5a, 0x11]);
        await Assert.ThrowsAsync<IOException>(() => CopyAsync(tree, Limits()));
        Assert.Equal(new byte[] { 0xa5, 0x5a, 0x11 }, File.ReadAllBytes(Path.Combine(tree.Destination, "input.bin")));
        Assert.Equal(Payload(sourceLength), File.ReadAllBytes(Path.Combine(tree.Source, "input.bin")));
        tree.AssertFilesReleased();
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("directories")]
    [InlineData("files")]
    public async Task PreCancelledCopy_DoesNotCreateDestination(string shape)
    {
        using var tree = new OwnedTree();
        if (shape == "directories") tree.SourceDirectory("d/nested");
        if (shape == "files") tree.SourceFile("input.bin", [1]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CopyAsync(tree, Limits(), cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.False(Directory.Exists(tree.Destination));
    }

    [Theory]
    [InlineData("files", 0)]
    [InlineData("files", -1)]
    [InlineData("entries", 0)]
    [InlineData("entries", -1)]
    [InlineData("fileBytes", 0)]
    [InlineData("fileBytes", -1)]
    [InlineData("bytes", 0)]
    [InlineData("bytes", -1)]
    public async Task InvalidCopyBudget_FailsEvenForEmptySource(string budget, int value)
    {
        using var tree = new OwnedTree();
        var options = Limits();
        switch (budget)
        {
            case "files": options.MaxWorkspaceFiles = value; break;
            case "entries": options.MaxWorkspaceTreeEntries = value; break;
            case "fileBytes": options.MaxWorkspaceFileBytes = value; break;
            case "bytes": options.MaxWorkspaceBytes = value; break;
        }
        await Assert.ThrowsAsync<IOException>(() => CopyAsync(tree, options));
        Assert.False(Directory.Exists(tree.Destination));
    }

    [Fact]
    public async Task MissingSource_DoesNotCreateDestination()
    {
        using var tree = new OwnedTree();
        // Delete only the verified empty source belonging to this fixture, nonrecursively.
        tree.RemoveEmptySource();
        await Assert.ThrowsAnyAsync<IOException>(() => CopyAsync(tree, Limits()));
        Assert.False(Directory.Exists(tree.Destination));
    }

    private static AgentOptions Limits(int files = 32, int entries = 64, long fileBytes = 1_000_000, long bytes = 2_000_000) => new()
    {
        MaxWorkspaceFiles = files, MaxWorkspaceTreeEntries = entries,
        MaxWorkspaceFileBytes = fileBytes, MaxWorkspaceBytes = bytes
    };

    private static Task CopyAsync(OwnedTree tree, AgentOptions options, CancellationToken cancellationToken = default)
    {
        // White-box invocation of the actual unchanged private entry point; no injected copier or new seam.
        // These unrelated collaborators are not used by CopyDirectoryAsync.
        var executor = new DeveloperToolExecutor(null!, null!, options);
        var method = typeof(DeveloperToolExecutor).GetMethod("CopyDirectoryAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)method.Invoke(executor, [tree.Source, tree.Destination, cancellationToken])!;
    }

    private static byte[] Payload(int length) => Enumerable.Range(0, length).Select(i => (byte)(i % 251)).ToArray();

    private sealed class OwnedTree : IDisposable
    {
        private readonly string _owner = Guid.NewGuid().ToString("N");
        private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
        private readonly string _root;
        private readonly HashSet<string> _files = new(StringComparer.Ordinal);
        private readonly HashSet<string> _directories = new(StringComparer.Ordinal);
        public string Source { get; }
        public string Destination { get; }

        public OwnedTree()
        {
            AssertPlainAncestors(_scratch);
            _root = Path.Combine(_scratch, "developer-copy-budget-" + _owner);
            Assert.False(Directory.Exists(_root) || File.Exists(_root));
            _directories.Add(_root);
            Source = Register("source", directory: true);
            Destination = Register("destination", directory: true);
            Directory.CreateDirectory(Source);
            File.WriteAllText(Register(".fixture-owner", directory: false), _owner);
            File.WriteAllText(Register("keep.txt", directory: false), "synthetic-canary");
        }

        public void SourceDirectory(string relative)
        {
            Directory.CreateDirectory(Register("source/" + relative, directory: true));
            Register("destination/" + relative, directory: true);
        }

        public void SourceFile(string relative, byte[] bytes)
        {
            var path = Register("source/" + relative, directory: false);
            Register("destination/" + relative, directory: false);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        public void DestinationFile(string relative, byte[] bytes)
        {
            var path = Register("destination/" + relative, directory: false);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        private string Register(string relative, bool directory)
        {
            var path = Path.GetFullPath(Path.Combine(_root, relative));
            Assert.StartsWith(_root + Path.DirectorySeparatorChar, path, StringComparison.Ordinal);
            if (directory) _directories.Add(path); else _files.Add(path);
            for (var parent = Path.GetDirectoryName(path)!; parent != _root; parent = Path.GetDirectoryName(parent)!)
            {
                Assert.StartsWith(_root + Path.DirectorySeparatorChar, parent, StringComparison.Ordinal);
                _directories.Add(parent);
            }
            Assert.True(_directories.Count + _files.Count <= 64);
            return path;
        }

        public void RemoveEmptySource()
        {
            VerifyOwnership();
            Assert.Empty(Directory.EnumerateFileSystemEntries(Source));
            Directory.Delete(Source);
        }

        public void AssertFilesReleased()
        {
            VerifyOwnership();
            foreach (var path in _files.Where(File.Exists))
            {
                using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
        }

        private static void AssertPlainAncestors(string path)
        {
            for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
                Assert.False((current.Attributes & FileAttributes.ReparsePoint) != 0);
        }

        private void VerifyOwnership()
        {
            Assert.Equal(Path.Combine(_scratch, "developer-copy-budget-" + _owner), Path.GetFullPath(_root));
            Assert.Equal("developer-copy-budget-" + _owner, Path.GetRelativePath(_scratch, _root));
            AssertPlainAncestors(_root);
            Assert.Equal(_owner, File.ReadAllText(Path.Combine(_root, ".fixture-owner")));
            Assert.Equal("synthetic-canary", File.ReadAllText(Path.Combine(_root, "keep.txt")));
            foreach (var directory in _directories.Where(Directory.Exists))
            {
                AssertPlainAncestors(directory);
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    Assert.True(_files.Contains(entry) || _directories.Contains(entry), "Unexpected fixture entry: " + entry);
                    Assert.False((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0);
                    Assert.Equal(_directories.Contains(entry), Directory.Exists(entry));
                }
            }
        }

        public void Dispose()
        {
            // Verify the whole tiny allowlisted owned tree before any delete; no recursive cleanup.
            VerifyOwnership();
            foreach (var file in _files.Where(File.Exists)) File.Delete(file);
            foreach (var directory in _directories.OrderByDescending(p => p.Length))
                if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }
}
