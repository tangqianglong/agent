using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class FingerprintReadCustodyTests : IDisposable
{
    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly string _owner;
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly List<string> _directories = [];
    private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);
    private string Root => Path.Combine(_owner, "parent", "workspace");
    private string Source => Path.Combine(Root, "dir", "a.bin");

    public FingerprintReadCustodyTests()
    {
        _owner = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fingerprint-read-custody-" + _id));
        ValidateAncestors(Path.GetDirectoryName(_owner)!);
        Assert.False(Directory.Exists(_owner));
        Directory.CreateDirectory(_owner);
        File.WriteAllText(Path.Combine(_owner, "owner.txt"), _id);
        File.WriteAllText(Path.Combine(_owner, "canary.txt"), "untouched-" + _id);
        AddDirectory(Path.Combine(_owner, "parent"));
        AddDirectory(Root);
        AddDirectory(Path.Combine(Root, "dir"));
    }

    public static IEnumerable<object[]> Substitutions()
    {
        foreach (var developer in new[] { false, true })
        foreach (var shape in new[] { "ancestor", "root", "nested", "ancestor-empty", "root-empty" })
            yield return [developer, shape];
    }

    [Theory]
    [MemberData(nameof(Substitutions))]
    public async Task PostEnumerationDirectorySubstitution_RejectsDigestAndErasesRental(bool developer, string shape)
    {
        if (!shape.EndsWith("-empty", StringComparison.Ordinal)) AddFile(Source, [1, 2, 3, 4]);
        var pool = new RecordingPool { OnRent = () => Substitute(shape) };
        var error = await Record.ExceptionAsync(() => Compute(developer, pool, CancellationToken.None));
        if (developer) Assert.IsType<DeveloperSessionCheckpointException>(error);
        else Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(1, pool.Rents);
        Assert.Equal(1, pool.Returns);
        VerifyOwnedTree();
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 7)]
    [InlineData(true, 7)]
    [InlineData(false, 131103)]
    [InlineData(true, 131103)]
    public async Task RegularInput_PreservesIndependentV1AndErasesWholeRental(bool developer, int length)
    {
        var bytes = Enumerable.Range(0, length).Select(i => (byte)(i % 251)).ToArray();
        AddFile(Source, bytes);
        var pool = new RecordingPool();
        Assert.Equal(IndependentV1(developer, bytes), await Compute(developer, pool, CancellationToken.None));
        Assert.Equal(1, pool.Returns);
        VerifyOwnedTree();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyInput_PreservesIndependentV1(bool developer)
    {
        var pool = new RecordingPool();
        Assert.Equal(IndependentV1(developer, null), await Compute(developer, pool, CancellationToken.None));
        Assert.Equal(1, pool.Returns);
        VerifyOwnedTree();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAfterRental_PreservesTokenAndReleasesBuffer(bool developer)
    {
        AddFile(Source, [3, 2, 1]);
        using var cancellation = new CancellationTokenSource();
        var pool = new RecordingPool { OnRent = cancellation.Cancel };
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => Compute(developer, pool, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, pool.Returns);
        VerifyOwnedTree();
    }

    [Theory]
    [InlineData("success")]
    [InlineData("exception")]
    [InlineData("cancellation")]
    public async Task ValidatedHandle_AsyncStrictReadAndDisposalOnEveryCallbackExit(string exit)
    {
        AddFile(Source, [7, 8, 9]);
        FileStream? borrowed = null;
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        var sentinel = new IOException("owned callback failure");
        var error = await Record.ExceptionAsync(() => WithValidatedStream(async (stream, token) =>
        {
            calls++;
            borrowed = stream;
            Assert.True(stream.IsAsync);
            Assert.Equal(cancellation.Token, token);
            Assert.Equal(3, stream.Length);
            var read = new byte[3];
            await stream.ReadExactlyAsync(read, token);
            Assert.Equal(new byte[] { 7, 8, 9 }, read);
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<IOException>(() =>
                {
                    using var writer = new FileStream(Source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                });
                Assert.Throws<IOException>(() =>
                {
                    using var deleter = new FileStream(Source, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
                });
            }
            if (exit == "exception") throw sentinel;
            if (exit == "cancellation") cancellation.Cancel();
        }, cancellation.Token));
        Assert.Equal(1, calls);
        Assert.NotNull(borrowed);
        Assert.False(borrowed.CanRead);
        if (exit == "exception") Assert.Same(sentinel, error);
        else if (exit == "cancellation") Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(error).CancellationToken);
        else Assert.Null(error);
        // The callback cannot retain a usable descriptor or its sharing/lock reservation.
        using (var exclusive = new FileStream(Source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(3, exclusive.Length);
        VerifyOwnedTree();
    }

    [Fact]
    public async Task ValidatedHandle_PreCancelledDoesNotCallConsumer()
    {
        AddFile(Source, [3]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var calls = 0;
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => WithValidatedStream((_, _) =>
        {
            calls++;
            return Task.CompletedTask;
        }, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("ancestor")]
    [InlineData("root")]
    [InlineData("nested")]
    public async Task ValidatedHandle_LinkedPathDoesNotCallConsumer(string shape)
    {
        AddFile(Source, [1, 2, 3, 4]);
        Substitute(shape);
        var calls = 0;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => WithValidatedStream((_, _) =>
        {
            calls++;
            return Task.CompletedTask;
        }, CancellationToken.None));
        Assert.Equal(0, calls);
        VerifyOwnedTree();
    }

    private Task WithValidatedStream(Func<FileStream, CancellationToken, Task> read, CancellationToken token)
    {
        // Reflection permits the exact frozen tests to build against pristine production.
        var method = typeof(SafeFileAccess).GetMethod("WithValidatedReadStreamAsync", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task>(method.Invoke(null, [Root, Source, 4096, read, token]));
    }

    private Task<string> Compute(bool developer, RecordingPool pool, CancellationToken token) => developer
        ? new DeveloperSessionBaselineFingerprintProvider(new AgentOptions(), pool).ComputeAsync(Root, token)
        : new WorkspaceFingerprintProvider(pool).ComputeAsync(Root, token);

    private static string IndependentV1(bool developer, byte[]? payload)
    {
        using var manifest = new MemoryStream();
        void Field(string value) { manifest.Write(Encoding.UTF8.GetBytes(value)); manifest.WriteByte(0); }
        Field(developer ? "developer-session-baseline/v1" : "workspace-input/v1");
        if (payload is not null)
        {
            Field("dir/a.bin");
            Field(payload.Length.ToString(CultureInfo.InvariantCulture));
            manifest.Write(payload);
            manifest.WriteByte(0);
        }
        return Convert.ToHexString(SHA256.HashData(manifest.ToArray())).ToLowerInvariant();
    }

    private void Substitute(string shape)
    {
        var target = Path.Combine(_owner, "target");
        AddDirectory(target);
        var source = shape.StartsWith("ancestor", StringComparison.Ordinal) ? Path.Combine(_owner, "parent")
            : shape.StartsWith("root", StringComparison.Ordinal) ? Root : Path.Combine(Root, "dir");
        var outsideDirectory = target;
        if (shape.StartsWith("ancestor", StringComparison.Ordinal))
        {
            outsideDirectory = Path.Combine(outsideDirectory, "workspace");
            AddDirectory(outsideDirectory);
        }
        if (shape != "nested")
        {
            outsideDirectory = Path.Combine(outsideDirectory, "dir");
            AddDirectory(outsideDirectory);
        }
        AddFile(Path.Combine(outsideDirectory, "a.bin"), [91, 92, 93, 94]);
        var parked = Path.Combine(_owner, "parked");
        VerifyOwnedTree();
        ValidateOwnedPath(source);
        ValidateOwnedPath(parked, mustExist: false);
        Directory.Move(source, parked);
        for (var i = 0; i < _directories.Count; i++)
            if (Within(_directories[i], source)) _directories[i] = parked + _directories[i][source.Length..];
        foreach (var (path, bytes) in _files.ToArray())
        {
            if (!Within(path, source)) continue;
            _files.Remove(path);
            _files.Add(parked + path[source.Length..], bytes);
        }
        CreateLink(source, target);
        VerifyOwnedTree();
    }

    private void CreateLink(string link, string target)
    {
        ValidateOwnedPath(link, mustExist: false);
        ValidateOwnedPath(target);
        if (OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("/d");
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(link);
            start.ArgumentList.Add(target);
            using var process = Process.Start(start)!;
            if (!process.WaitForExit(10000))
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail("Owned junction creation exceeded its 10-second deadline.");
            }
            Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, target);
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
        _links.Add(link, target);
    }

    private void AddDirectory(string path)
    {
        ValidateOwnedPath(path, mustExist: false);
        Directory.CreateDirectory(path);
        _directories.Add(path);
    }

    private void AddFile(string path, byte[] bytes)
    {
        Assert.InRange(bytes.Length, 0, 131103);
        ValidateOwnedPath(path, mustExist: false);
        File.WriteAllBytes(path, bytes);
        _files.Add(path, bytes);
    }

    private static bool Within(string path, string root) => path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static void ValidateAncestors(string path)
    {
        for (DirectoryInfo? current = new(Path.GetFullPath(path)); current is not null; current = current.Parent)
        {
            var attributes = File.GetAttributes(current.FullName);
            Assert.False(attributes.HasFlag(FileAttributes.ReparsePoint));
            Assert.True(attributes.HasFlag(FileAttributes.Directory));
        }
    }

    private void ValidateOwnedPath(string path, bool mustExist = true)
    {
        var full = Path.GetFullPath(path);
        Assert.True(Within(full, _owner) && full != _owner);
        ValidateAncestors(Path.GetDirectoryName(full)!);
        Assert.Equal(_id, File.ReadAllText(Path.Combine(_owner, "owner.txt")));
        if (mustExist) Assert.False(File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint));
        else Assert.False(File.Exists(full) || Directory.Exists(full));
    }

    private void VerifyOwnedTree()
    {
        ValidateAncestors(_owner);
        Assert.Equal(_id, File.ReadAllText(Path.Combine(_owner, "owner.txt")));
        Assert.Equal("untouched-" + _id, File.ReadAllText(Path.Combine(_owner, "canary.txt")));
        foreach (var (link, target) in _links)
        {
            Assert.True(Within(link, _owner));
            ValidateAncestors(Path.GetDirectoryName(link)!);
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
            Assert.Equal(Path.GetFullPath(target), Path.GetFullPath(new DirectoryInfo(link).ResolveLinkTarget(false)!.FullName));
        }
        foreach (var path in _directories) ValidateOwnedPath(path);
        foreach (var (path, bytes) in _files)
        {
            ValidateOwnedPath(path);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        var expected = _directories.Concat(_files.Keys).Concat(_links.Keys)
            .Concat([Path.Combine(_owner, "owner.txt"), Path.Combine(_owner, "canary.txt")]).ToHashSet(StringComparer.Ordinal);
        foreach (var directory in _directories.Prepend(_owner))
        {
            var actual = Directory.EnumerateFileSystemEntries(directory).Take(20).ToArray();
            Assert.True(actual.Length < 20);
            Assert.Equal(expected.Where(p => Path.GetDirectoryName(p) == directory).Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        }
    }

    public void Dispose()
    {
        VerifyOwnedTree();
        foreach (var (link, target) in _links)
        {
            Assert.True(Within(Path.GetFullPath(link), _owner));
            ValidateAncestors(Path.GetDirectoryName(link)!);
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
            Assert.Equal(Path.GetFullPath(target), Path.GetFullPath(new DirectoryInfo(link).ResolveLinkTarget(false)!.FullName));
            Directory.Delete(link, recursive: false);
        }
        foreach (var path in _files.Keys) { ValidateOwnedPath(path); File.Delete(path); }
        foreach (var path in _directories.OrderByDescending(path => path.Length))
        {
            ValidateOwnedPath(path);
            Assert.Empty(Directory.EnumerateFileSystemEntries(path).Take(1));
            Directory.Delete(path, recursive: false);
        }
        var canary = Path.Combine(_owner, "canary.txt");
        ValidateOwnedPath(canary); File.Delete(canary);
        var marker = Path.Combine(_owner, "owner.txt");
        ValidateOwnedPath(marker); File.Delete(marker);
        ValidateAncestors(_owner);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_owner).Take(1));
        Directory.Delete(_owner, recursive: false);
    }

    private sealed class RecordingPool : ArrayPool<byte>
    {
        public Action? OnRent { get; init; }
        public int Rents { get; private set; }
        public int Returns { get; private set; }
        private byte[]? _active;

        public override byte[] Rent(int minimumLength)
        {
            Assert.Null(_active);
            Rents++;
            _active = Enumerable.Repeat((byte)0xa5, minimumLength + 17).ToArray();
            OnRent?.Invoke();
            return _active;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.Same(_active, array);
            Assert.All(array, value => Assert.Equal((byte)0, value));
            Returns++;
            _active = null;
        }
    }
}
