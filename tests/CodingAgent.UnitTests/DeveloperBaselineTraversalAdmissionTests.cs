using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DeveloperBaselineTraversalAdmissionTests : IDisposable
{
    private const string TreeLimitMessage = "Developer parent workspace exceeds the tree-entry safety limit.";
    private readonly string _fixtureBase = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "developer-baseline-traversal-tests"));
    private readonly string _fixtureId = Guid.NewGuid().ToString("N");
    private string Root => Path.Combine(_fixtureBase, _fixtureId);

    public enum Shape { EmptyFlat, EmptyNested, Mixed, IgnoredDirectories, HiddenEntries, FileNamesMatchIgnoredDirectories, WideIgnored }

    public static IEnumerable<object[]> Shapes() => Enum.GetValues<Shape>().Select(shape => new object[] { shape });

    public static IEnumerable<object[]> BoundaryCases()
    {
        foreach (var shape in Enum.GetValues<Shape>())
        foreach (var spare in new[] { 0, 1 })
            yield return [shape, spare];
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task BaselineTraversal_RejectsExcessEntriesBeforePayloadRental(Shape shape)
    {
        var fixture = CreateFixture(shape);
        var options = Options(fixture.Entries - 1, Math.Max(1, fixture.Files.Count));
        Assert.True(options.MaxWorkspaceTreeEntries >= options.MaxWorkspaceFiles);
        var before = Snapshot();

        // Exercise the actual public production constructor first, without an injected walker.
        var error = await Record.ExceptionAsync(() =>
            new DeveloperSessionBaselineFingerprintProvider(options).ComputeAsync(Root, CancellationToken.None));
        Assert.Equal(TreeLimitMessage, Assert.IsType<IOException>(error).Message);

        var pool = new RecordingPool();
        var instrumented = new DeveloperSessionBaselineFingerprintProvider(options, pool);
        error = await Record.ExceptionAsync(() => instrumented.ComputeAsync(Root, CancellationToken.None));
        Assert.Equal(TreeLimitMessage, Assert.IsType<IOException>(error).Message);
        Assert.Equal(0, pool.Rents);
        Assert.Equal(0, pool.Returns);
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [MemberData(nameof(BoundaryCases))]
    public async Task BaselineTraversal_AcceptsExactEntryBudgetAndPreservesV1(Shape shape, int spare)
    {
        var fixture = CreateFixture(shape);
        var options = Options(fixture.Entries + spare, Math.Max(1, fixture.Files.Count));
        var before = Snapshot();
        var expected = IndependentV1(fixture.Files);
        var publicProvider = new DeveloperSessionBaselineFingerprintProvider(options);
        Assert.Equal((short)1, publicProvider.SchemaVersion);
        Assert.Equal(expected, await publicProvider.ComputeAsync(Root, CancellationToken.None));

        var pool = new RecordingPool();
        Assert.Equal(expected, await new DeveloperSessionBaselineFingerprintProvider(options, pool)
            .ComputeAsync(Root, CancellationToken.None));
        Assert.Equal(1, pool.Rents);
        Assert.Equal(1, pool.Returns);
        Assert.True(pool.ReturnedClean);
        Assert.Equal(before, Snapshot());
    }

    public static IEnumerable<object[]> FileLimitCases()
    {
        foreach (var files in new[] { 1, 2, 3 })
        foreach (var limit in new[] { 1, 2, 3 })
            yield return [files, limit];
    }

    [Theory]
    [MemberData(nameof(FileLimitCases))]
    public async Task BaselineTraversal_PreservesFileCountAdmissionBeforePayloadRental(int files, int limit)
    {
        Directory.CreateDirectory(Root);
        var payloads = Enumerable.Range(0, files).ToDictionary(index => $"file-{index}.txt", index => new byte[] { (byte)index });
        foreach (var (path, bytes) in payloads) File.WriteAllBytes(Path.Combine(Root, path), bytes);
        var pool = new RecordingPool();
        var provider = new DeveloperSessionBaselineFingerprintProvider(Options(16, limit), pool);
        var before = Snapshot();
        if (files > limit)
        {
            var error = await Assert.ThrowsAsync<IOException>(() => provider.ComputeAsync(Root, CancellationToken.None));
            Assert.Equal("Developer parent workspace exceeds the file-count safety limit.", error.Message);
            Assert.Equal(0, pool.Rents);
            Assert.Equal(0, pool.Returns);
        }
        else
        {
            Assert.Equal(IndependentV1(payloads), await provider.ComputeAsync(Root, CancellationToken.None));
            Assert.Equal(1, pool.Rents);
            Assert.Equal(1, pool.Returns);
            Assert.True(pool.ReturnedClean);
        }
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData(Shape.EmptyFlat)]
    [InlineData(Shape.IgnoredDirectories)]
    public async Task BaselineTraversal_PreCancelledTokenRejectsBeforeRental(Shape shape)
    {
        var fixture = CreateFixture(shape);
        var pool = new RecordingPool();
        var provider = new DeveloperSessionBaselineFingerprintProvider(Options(fixture.Entries, 1), pool);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => provider.ComputeAsync(Root, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, pool.Rents);
        Assert.Equal(0, pool.Returns);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, -1)]
    [InlineData(false, 0)]
    [InlineData(false, -1)]
    public async Task BaselineTraversal_RejectsInvalidTraversalBudgetsBeforeRental(bool treeBudget, int value)
    {
        Directory.CreateDirectory(Root);
        var options = Options(1, 1);
        if (treeBudget) options.MaxWorkspaceTreeEntries = value;
        else options.MaxWorkspaceFiles = value;
        var pool = new RecordingPool();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            new DeveloperSessionBaselineFingerprintProvider(options, pool).ComputeAsync(Root, CancellationToken.None));
        Assert.Equal(0, pool.Rents);
        Assert.Equal(0, pool.Returns);
    }

    [Fact]
    public async Task BaselineTraversal_EmptyWorkspaceKeepsV1Digest()
    {
        Directory.CreateDirectory(Root);
        Assert.Equal(IndependentV1(new Dictionary<string, byte[]>()), await new DeveloperSessionBaselineFingerprintProvider(Options(1, 1))
            .ComputeAsync(Root, CancellationToken.None));
    }

    private static AgentOptions Options(int entries, int files) => new()
    {
        MaxWorkspaceTreeEntries = entries,
        MaxWorkspaceFiles = files,
        MaxWorkspaceBytes = 4096,
        MaxWorkspaceFileBytes = 1024
    };

    private Fixture CreateFixture(Shape shape)
    {
        Directory.CreateDirectory(Root);
        var files = new Dictionary<string, byte[]>();
        void DirectoryEntry(string relative) => Directory.CreateDirectory(Path.Combine(Root, relative));
        void FileEntry(string relative, bool eligible = true)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] bytes = [0, 255, 65, 10];
            File.WriteAllBytes(path, bytes);
            if (eligible) files.Add(relative.Replace('\\', '/'), bytes);
        }
        var entries = 0;
        switch (shape)
        {
            case Shape.EmptyFlat:
                for (var i = 0; i < 6; i++) DirectoryEntry($"empty-{i}");
                entries = 6;
                break;
            case Shape.EmptyNested:
                DirectoryEntry("a/b/c/d/e/f");
                entries = 6;
                break;
            case Shape.Mixed:
                DirectoryEntry("empty");
                FileEntry("src/Alpha.txt");
                FileEntry("src/Beta.bin");
                FileEntry("readme.txt");
                FileEntry("bin/ignored/nested.txt", eligible: false);
                entries = 6; // empty,src,Alpha,Beta,readme,bin; not bin descendants.
                break;
            case Shape.IgnoredDirectories:
                foreach (var name in new[] { ".git", "bin", "node_modules" })
                    FileEntry(name + "/ignored/nested.txt", eligible: false);
                entries = 3;
                break;
            case Shape.HiddenEntries:
                DirectoryEntry("hidden-dir");
                DirectoryEntry("system-dir");
                FileEntry("hidden-file.txt");
                FileEntry("system-file.txt");
                if (OperatingSystem.IsWindows())
                {
                    foreach (var entry in Directory.GetFileSystemEntries(Root))
                        File.SetAttributes(entry, File.GetAttributes(entry) | FileAttributes.Hidden | FileAttributes.System);
                }
                entries = 4;
                break;
            case Shape.FileNamesMatchIgnoredDirectories:
                FileEntry("bin");
                FileEntry(".git");
                DirectoryEntry("empty-a");
                DirectoryEntry("empty-b");
                entries = 4;
                break;
            case Shape.WideIgnored:
                foreach (var name in new[] { ".git", ".vs", "bin", "obj", "node_modules", "TestResults", ".agent-workspaces" })
                    FileEntry(name + "/ignored/nested.txt", eligible: false);
                entries = 7;
                break;
            default: throw new ArgumentOutOfRangeException(nameof(shape));
        }
        return new Fixture(entries, files);
    }

    private string[] Snapshot() => Directory.EnumerateFileSystemEntries(Root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/') + "|" + (int)File.GetAttributes(path) + "|" +
            (File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "directory"))
        .Order(StringComparer.Ordinal).ToArray();

    private static string IndependentV1(IReadOnlyDictionary<string, byte[]> files)
    {
        using var stream = new MemoryStream();
        void Field(string value)
        {
            stream.Write(Encoding.UTF8.GetBytes(value));
            stream.WriteByte(0);
        }
        Field("developer-session-baseline/v1");
        foreach (var file in files.Select(pair => new
        {
            Path = OperatingSystem.IsWindows() ? pair.Key.ToLowerInvariant() : pair.Key,
            pair.Value
        }).OrderBy(item => item.Path, StringComparer.Ordinal))
        {
            Field(file.Path);
            Field(file.Value.Length.ToString(CultureInfo.InvariantCulture));
            stream.Write(file.Value);
            stream.WriteByte(0);
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    private sealed record Fixture(int Entries, Dictionary<string, byte[]> Files);

    private sealed class RecordingPool : ArrayPool<byte>
    {
        public int Rents { get; private set; }
        public int Returns { get; private set; }
        public bool ReturnedClean { get; private set; }
        public override byte[] Rent(int minimumLength) { Rents++; return new byte[minimumLength]; }
        public override void Return(byte[] array, bool clearArray = false)
        {
            Returns++;
            ReturnedClean = array.All(value => value == 0);
        }
    }

    public void Dispose()
    {
        var root = Path.GetFullPath(Root);
        if (!root.StartsWith(_fixtureBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(root), _fixtureId, StringComparison.Ordinal))
            throw new InvalidOperationException("Fixture cleanup escaped its owned directory.");
        if (!Directory.Exists(root)) return;
        Assert.False(File.GetAttributes(_fixtureBase).HasFlag(FileAttributes.ReparsePoint));
        Assert.False(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint));
        foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
            Assert.False(File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint));
        Directory.Delete(root, recursive: true);
    }
}
