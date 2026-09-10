using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class FingerprintBufferOwnershipTests(ITestOutputHelper output) : IDisposable
{
    private static readonly byte[] Marker = Encoding.UTF8.GetBytes("synthetic-fingerprint-payload|");
    private readonly string _fixtureRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fingerprint-buffer-ownership-tests"));
    private readonly string _fixtureId = Guid.NewGuid().ToString("N");
    private string Root => Path.Combine(_fixtureRoot, _fixtureId);

    public enum PoolMode { Drop, Reuse, Throw }
    public enum Shape { EmptyWorkspace, EmptyFile, ShortPayload, MultiBuffer }
    public enum Failure { CancelAfterRent, LockedSecondFile }
    public enum Limit { PerFile, TotalBytes }

    public static IEnumerable<object[]> SuccessCases() =>
        from developer in new[] { false, true }
        from shape in Enum.GetValues<Shape>()
        from mode in Enum.GetValues<PoolMode>()
        select new object[] { developer, shape, mode };

    public static IEnumerable<object[]> FailureCases() =>
        from developer in new[] { false, true }
        from failure in Enum.GetValues<Failure>()
        from mode in Enum.GetValues<PoolMode>()
        select new object[] { developer, failure, mode };

    public static IEnumerable<object[]> LimitCases() =>
        from limit in Enum.GetValues<Limit>()
        from mode in Enum.GetValues<PoolMode>()
        select new object[] { limit, mode };

    [Theory]
    [MemberData(nameof(SuccessCases))]
    public async Task SuccessfulHash_ErasesWholeRentalBeforeOwnershipTransfer(bool developer, Shape shape, PoolMode mode)
    {
        var files = FilesFor(shape);
        await WriteFixtureAsync(files);
        var pool = new RecordingPool(mode);
        string? digest = null;
        var error = await Record.ExceptionAsync(async () =>
            digest = await ComputeAsync(developer, pool, new AgentOptions(), CancellationToken.None));

        if (mode == PoolMode.Throw)
        {
            Assert.Same(pool.ReturnFailure, error);
            Assert.Null(digest);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(IndependentV1Digest(developer, files), digest);
        }
        await AssertFixtureUnchangedAsync(files);
        AssertReleasedClean(pool);
    }

    [Theory]
    [MemberData(nameof(FailureCases))]
    public async Task ExceptionalExit_ErasesWholeRentalAndPreservesFailure(bool developer, Failure failure, PoolMode mode)
    {
        var files = new Dictionary<string, byte[]> { ["a-payload.bin"] = SyntheticPayload(96) };
        if (failure == Failure.LockedSecondFile) files.Add("z-locked.txt", [1, 2, 3]);
        await WriteFixtureAsync(files);
        using var cancellation = new CancellationTokenSource();
        var pool = new RecordingPool(mode)
        {
            OnRent = failure == Failure.CancelAfterRent ? cancellation.Cancel : null
        };
        Exception? error;
        // The lock is on our own second file; the first file has actually filled the rental.
        using (var held = failure == Failure.LockedSecondFile
                   ? new FileStream(Path.Combine(Root, "z-locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                   : null)
        {
            error = await Record.ExceptionAsync(() => ComputeAsync(developer, pool, new AgentOptions(), cancellation.Token));
        }
        if (mode == PoolMode.Throw)
            Assert.Same(pool.ReturnFailure, error);
        else if (failure == Failure.CancelAfterRent)
            Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(error).CancellationToken);
        else
        {
            Assert.IsType<IOException>(error);
            Assert.NotSame(pool.ReturnFailure, error);
        }
        await AssertFixtureUnchangedAsync(files);
        AssertReleasedClean(pool);
    }

    [Theory]
    [MemberData(nameof(LimitCases))]
    public async Task BaselineSizeRejection_AfterFirstPayload_ErasesWholeRental(Limit limit, PoolMode mode)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["a-payload.bin"] = SyntheticPayload(96),
            ["z-limit.bin"] = SyntheticPayload(limit == Limit.PerFile ? 256 : 96)
        };
        await WriteFixtureAsync(files);
        var options = new AgentOptions
        {
            MaxWorkspaceFileBytes = 128,
            MaxWorkspaceBytes = limit == Limit.TotalBytes ? 128 : 4096
        };
        var pool = new RecordingPool(mode);
        var error = await Record.ExceptionAsync(() => ComputeAsync(true, pool, options, CancellationToken.None));
        if (mode == PoolMode.Throw)
            Assert.Same(pool.ReturnFailure, error);
        else
            Assert.Contains(limit == Limit.PerFile ? "per-file safety limit" : "byte safety limit",
                Assert.IsType<IOException>(error).Message, StringComparison.Ordinal);
        await AssertFixtureUnchangedAsync(files);
        AssertReleasedClean(pool);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreCancelledToken_RejectsBeforeRent(bool developer)
    {
        var files = FilesFor(Shape.ShortPayload);
        await WriteFixtureAsync(files);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var pool = new RecordingPool(PoolMode.Throw);
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ComputeAsync(developer, pool, new AgentOptions(), cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, pool.Rents);
        Assert.Equal(0, pool.Returns);
        await AssertFixtureUnchangedAsync(files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicConstructors_PreserveIndependentV1Manifest(bool developer)
    {
        var files = FilesFor(Shape.MultiBuffer);
        await WriteFixtureAsync(files);
        string digest;
        if (developer)
        {
            var provider = new DeveloperSessionBaselineFingerprintProvider(new AgentOptions());
            Assert.Equal((short)1, provider.SchemaVersion);
            digest = await provider.ComputeAsync(Root, CancellationToken.None);
        }
        else digest = await new WorkspaceFingerprintProvider().ComputeAsync(Root, CancellationToken.None);
        Assert.Equal(IndependentV1Digest(developer, files), digest);
        await AssertFixtureUnchangedAsync(files);
    }

    private Task<string> ComputeAsync(bool developer, RecordingPool pool, AgentOptions options, CancellationToken token)
    {
        if (!developer) return new WorkspaceFingerprintProvider(pool).ComputeAsync(Root, token);
        var provider = new DeveloperSessionBaselineFingerprintProvider(options, pool);
        Assert.Equal((short)1, provider.SchemaVersion);
        return provider.ComputeAsync(Root, token);
    }

    private void AssertReleasedClean(RecordingPool pool)
    {
        output.WriteLine("buffer-return-receipt: " + JsonSerializer.Serialize(new
        {
            pool.Rents, pool.Returns, pool.InvalidReturns, pool.Outstanding, pool.Capacity,
            pool.DirtyBytesAtReturn, pool.PayloadMarkerAtReturn, pool.LastByteAtReturn, pool.ClearArrayRequested
        }));
        Assert.Equal(1, pool.Rents);
        Assert.Equal(1, pool.Returns);
        Assert.Equal(0, pool.InvalidReturns);
        Assert.False(pool.Outstanding);
        Assert.Equal(128 * 1024 + 37, pool.Capacity);
        Assert.False(pool.ClearArrayRequested); // Caller erases; the pool does not provide that guarantee.
        if (pool.Mode == PoolMode.Reuse)
            Assert.All(pool.NewOwnerArray!, value => Assert.Equal((byte)0x5a, value));
        Assert.True(pool.DirtyBytesAtReturn == 0,
            $"Rental reached Return without complete erasure: dirtyBytes={pool.DirtyBytesAtReturn}; payloadMarker={pool.PayloadMarkerAtReturn}; tailByte={pool.LastByteAtReturn}.");
    }

    private static Dictionary<string, byte[]> FilesFor(Shape shape) => shape switch
    {
        Shape.EmptyWorkspace => [],
        Shape.EmptyFile => new() { ["empty.txt"] = [] },
        Shape.ShortPayload => new() { ["src/secret.txt"] = SyntheticPayload(96) },
        Shape.MultiBuffer => new()
        {
            // Deliberately insert out of order; raw binary, UTF8 and repeated reads enter the manifest.
            ["z-payload.bin"] = SyntheticPayload(2 * 128 * 1024 + 311),
            ["src/alpha.txt"] = Encoding.UTF8.GetBytes("synthetic UTF8: \u79d8\u5bc6\n"),
            ["a-empty.bin"] = [],
            ["b-binary.bin"] = [0, 255, 10, 13, 65]
        },
        _ => throw new ArgumentOutOfRangeException(nameof(shape))
    };

    private static byte[] SyntheticPayload(int length) =>
        Enumerable.Range(0, length).Select(index => Marker[index % Marker.Length]).ToArray();

    // Independent oracle: no provider hash/normalization helpers or filesystem enumeration.
    // All fixture paths are already canonical lowercase ASCII, valid on both Windows and Unix.
    private static string IndependentV1Digest(bool developer, Dictionary<string, byte[]> files)
    {
        using var manifest = new MemoryStream();
        void Field(string text) { manifest.Write(Encoding.UTF8.GetBytes(text)); manifest.WriteByte(0); }
        Field(developer ? "developer-session-baseline/v1" : "workspace-input/v1");
        foreach (var (name, bytes) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            Field(name);
            Field(bytes.Length.ToString(CultureInfo.InvariantCulture));
            manifest.Write(bytes);
            manifest.WriteByte(0);
        }
        return Convert.ToHexString(SHA256.HashData(manifest.ToArray())).ToLowerInvariant();
    }

    private async Task WriteFixtureAsync(Dictionary<string, byte[]> files)
    {
        Assert.False(Directory.Exists(Root));
        Directory.CreateDirectory(Root);
        foreach (var (name, bytes) in files)
        {
            var path = Path.GetFullPath(Path.Combine(Root, name));
            Assert.StartsWith(Root + Path.DirectorySeparatorChar, path, StringComparison.OrdinalIgnoreCase);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await stream.WriteAsync(bytes);
        }
    }

    private async Task AssertFixtureUnchangedAsync(Dictionary<string, byte[]> files)
    {
        Assert.Equal(files.Count, Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories).Count());
        foreach (var (name, bytes) in files)
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(Root, name)));
    }

    public void Dispose()
    {
        var target = Path.GetFullPath(Root);
        if (!Directory.Exists(target)) return;
        // Only this newly owned GUID fixture can be recursively deleted.
        Assert.True(Guid.TryParseExact(Path.GetFileName(target), "N", out _));
        Assert.Equal(_fixtureId, Path.GetFileName(target));
        Assert.Equal(_fixtureRoot, Directory.GetParent(target)!.FullName);
        Assert.StartsWith(_fixtureRoot + Path.DirectorySeparatorChar, target, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.GetAttributes(_fixtureRoot).HasFlag(FileAttributes.ReparsePoint));
        Assert.False(File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint));
        foreach (var entry in Directory.EnumerateFileSystemEntries(target, "*", SearchOption.AllDirectories))
            Assert.False(File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint));
        Directory.Delete(target, recursive: true);
    }

    private sealed class RecordingPool(PoolMode mode) : ArrayPool<byte>
    {
        private byte[]? _rental;
        public PoolMode Mode => mode;
        public Action? OnRent { get; init; }
        public IOException ReturnFailure { get; } = new("synthetic pool return failure");
        public int Rents { get; private set; }
        public int Returns { get; private set; }
        public int InvalidReturns { get; private set; }
        public bool Outstanding { get; private set; }
        public int Capacity { get; private set; }
        public int DirtyBytesAtReturn { get; private set; }
        public bool PayloadMarkerAtReturn { get; private set; }
        public byte LastByteAtReturn { get; private set; }
        public bool ClearArrayRequested { get; private set; }
        public byte[]? NewOwnerArray { get; private set; }

        public override byte[] Rent(int minimumLength)
        {
            Assert.False(Outstanding);
            _rental = new byte[checked(minimumLength + 37)];
            _rental.AsSpan().Fill(0xa5);
            Capacity = _rental.Length;
            Outstanding = true;
            Rents++;
            OnRent?.Invoke();
            return _rental;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            if (!Outstanding || !ReferenceEquals(array, _rental)) InvalidReturns++;
            Returns++;
            Outstanding = false;
            // Observe at transfer, BEFORE the pool drops, reuses or throws. Never erase here.
            DirtyBytesAtReturn = array.Count(value => value != 0);
            PayloadMarkerAtReturn = array.AsSpan().IndexOf(Marker) >= 0;
            LastByteAtReturn = array[^1];
            ClearArrayRequested = clearArray;
            _rental = null;
            if (mode == PoolMode.Reuse)
            {
                array.AsSpan().Fill(0x5a);
                NewOwnerArray = array;
            }
            if (mode == PoolMode.Throw) throw ReturnFailure;
        }
    }
}
