using System.Buffers;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class WorkspaceFingerprintReadBudgetTests
{
    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(0, 8, 8)]
    [InlineData(1, 1, 1)]
    [InlineData(1, 8, 8)]
    [InlineData(7, 8, 8)]
    [InlineData(8, 8, 8)]
    [InlineData(9, 8, 8)]
    [InlineData(16, 8, 8)]
    [InlineData(17, 8, 3)]
    [InlineData(31, 16, 1)]
    [InlineData(257, 32, 7)]
    public async Task ExactLength_PreservesPayloadHashAndPositiveEofProbe(int length, int capacity, int chunk)
    {
        using var stream = new ProbeStream(length, chunk);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Assert.Equal(length, await AppendAsync(stream, hash, new byte[capacity], length));
        Assert.Equal(SHA256.HashData(Payload(length)), hash.GetHashAndReset());
        Assert.Equal(1, stream.EofReads);
        Assert.Equal(length, stream.Returned);
        Assert.Equal(0, stream.Disposals);
        Assert.All(stream.Requests, request =>
            Assert.InRange(request.Count, 1, (int)Math.Min(capacity, length - request.Before + 1)));
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(0, 8, 8)]
    [InlineData(1, 1, 1)]
    [InlineData(1, 8, 8)]
    [InlineData(7, 8, 8)]
    [InlineData(8, 8, 8)]
    [InlineData(9, 8, 8)]
    [InlineData(16, 8, 8)]
    [InlineData(17, 8, 3)]
    [InlineData(31, 16, 1)]
    [InlineData(257, 32, 7)]
    public async Task Excess_RejectsAfterOneDetectionByteBeforeHashingExcessRead(int expected, int capacity, int chunk)
    {
        using var stream = new ProbeStream(expected + 100, chunk);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData([0xa5]);
        var error = await Assert.ThrowsAsync<IOException>(() => AppendAsync(stream, hash, new byte[capacity], expected));
        Assert.Equal("Workspace file changed while fingerprinting: input.bin", error.Message);
        Assert.Equal(expected + 1, stream.Returned);
        Assert.Equal(0, stream.EofReads);
        Assert.Equal(0, stream.Disposals);
        var admitted = new List<byte> { 0xa5 };
        long observed = 0;
        foreach (var returned in stream.Chunks)
        {
            observed += returned.Length;
            if (observed <= expected) admitted.AddRange(returned);
        }
        Assert.Equal(SHA256.HashData(admitted.ToArray()), hash.GetHashAndReset());
        Assert.All(stream.Requests, request =>
            Assert.InRange(request.Count, 1, (int)Math.Min(capacity, expected - request.Before + 1)));
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(1, 8)]
    [InlineData(7, 8)]
    [InlineData(8, 8)]
    [InlineData(17, 3)]
    public async Task GrowingSource_StopsBeforeFiniteEscapeGuard(int expected, int chunk)
    {
        using var stream = new ProbeStream(null, chunk) { EscapeAfter = 32 };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var error = await Assert.ThrowsAsync<IOException>(() => AppendAsync(stream, hash, new byte[8], expected));
        Assert.Equal("Workspace file changed while fingerprinting: input.bin", error.Message);
        Assert.False(stream.EscapeReached);
        Assert.Equal(expected + 1, stream.Returned);
        Assert.Equal(0, stream.EofReads);
    }

    [Theory]
    [InlineData(0, 9)]
    [InlineData(1, 9)]
    [InlineData(7, 9)]
    [InlineData(8, 9)]
    public async Task ShortEof_ReportsObservedLengthForUnchangedCallerRejection(int actual, int expected)
    {
        using var stream = new ProbeStream(actual, 3);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var observed = await AppendAsync(stream, hash, new byte[8], expected);
        Assert.Equal(actual, observed);
        Assert.NotEqual(expected, observed); // ComputeAsync still rejects this mismatch after the helper.
        Assert.Equal(SHA256.HashData(Payload(actual)), hash.GetHashAndReset());
        Assert.Equal(1, stream.EofReads);
    }

    [Theory]
    [InlineData("before", false)]
    [InlineData("before", true)]
    [InlineData("payload", false)]
    [InlineData("payload", true)]
    [InlineData("eof", false)]
    [InlineData("eof", true)]
    [InlineData("excess", false)]
    [InlineData("excess", true)]
    public async Task Cancellation_IsObservedEvenWhenStreamIgnoresToken(string stage, bool yield)
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new ProbeStream(stage == "eof" ? 0 : 1, 1) { YieldBeforeCompletion = yield };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData([0xa5]);
        if (stage == "before") cancellation.Cancel();
        else stream.AfterRead = _ => cancellation.Cancel();
        var expected = stage == "excess" ? 0 : 1;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AppendAsync(stream, hash, new byte[8], expected, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(stage == "before" ? 0 : 1, stream.Requests.Count);
        Assert.Equal(SHA256.HashData(new byte[] { 0xa5 }), hash.GetHashAndReset());
        Assert.Equal(0, stream.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_AfterSuspendedReadIsObservedBeforeHashOrEof(bool eof)
    {
        using var cancellation = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new ProbeStream(eof ? 0 : 1, 1) { Release = release };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var pending = AppendAsync(stream, hash, new byte[8], 1, cancellation.Token);
        try
        {
            await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(pending.IsCompleted);
            cancellation.Cancel();
        }
        finally { release.TrySetResult(); }
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Single(stream.Requests);
        Assert.Equal(cancellation.Token, stream.LastToken);
        Assert.Equal(SHA256.HashData(Array.Empty<byte>()), hash.GetHashAndReset());
    }

    [Fact]
    public async Task LargeExpectedLength_DoesNotOverflowRequestArithmetic()
    {
        using var stream = new ProbeStream(3, 2);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Assert.Equal(3, await AppendAsync(stream, hash, new byte[8], long.MaxValue));
        Assert.All(stream.Requests, request => Assert.Equal(8, request.Count));
        Assert.Equal(SHA256.HashData(Payload(3)), hash.GetHashAndReset());
        // This private-helper probe does not bypass ComputeAsync's 20 GiB admission or length check.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadFailure_PropagatesWithoutTakingStreamOwnership(bool yield)
    {
        var failure = new IOException("synthetic read failure");
        using var stream = new ProbeStream(9, 3) { Failure = failure, YieldBeforeCompletion = yield };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var error = await Assert.ThrowsAsync<IOException>(() => AppendAsync(stream, hash, new byte[8], 9));
        Assert.Same(failure, error);
        Assert.Equal(0, stream.Disposals);
        Assert.Equal(SHA256.HashData(Array.Empty<byte>()), hash.GetHashAndReset());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicCompute_CancellationAtRentCannotPublishDigest_AndErasesRental(bool hasFile)
    {
        using var fixture = new TinyWorkspace();
        if (hasFile) File.WriteAllBytes(Path.Combine(fixture.Workspace, "input.bin"), Payload(9));
        using var cancellation = new CancellationTokenSource();
        var pool = new RecordingPool { OnRent = cancellation.Cancel };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new WorkspaceFingerprintProvider(pool).ComputeAsync(fixture.Workspace, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, pool.Rents);
        Assert.Equal(1, pool.Returns);
        Assert.True(pool.ErasedAtReturn);
        fixture.AssertCanary();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(131083)]
    public async Task PublicCompute_PreservesIndependentV1BytesAcrossRepeatedInvocations(int length)
    {
        using var fixture = new TinyWorkspace();
        var payload = Payload(Math.Max(0, length));
        if (length >= 0) File.WriteAllBytes(Path.Combine(fixture.Workspace, "input.bin"), payload);
        using var manifest = new MemoryStream();
        void Field(string text) { manifest.Write(Encoding.UTF8.GetBytes(text)); manifest.WriteByte(0); }
        Field("workspace-input/v1");
        if (length >= 0)
        {
            Field("input.bin");
            Field(length.ToString(CultureInfo.InvariantCulture));
            manifest.Write(payload);
            manifest.WriteByte(0);
        }
        var expected = Convert.ToHexString(SHA256.HashData(manifest.ToArray())).ToLowerInvariant();
        var pool = new RecordingPool();
        var provider = new WorkspaceFingerprintProvider(pool);
        for (var index = 0; index < 2; index++)
        {
            Assert.Equal(expected, await provider.ComputeAsync(fixture.Workspace, CancellationToken.None));
            Assert.Equal(index + 1, pool.Rents);
            Assert.Equal(index + 1, pool.Returns);
            Assert.True(pool.ErasedAtReturn);
        }
        if (length >= 0) Assert.Equal(payload, File.ReadAllBytes(Path.Combine(fixture.Workspace, "input.bin")));
        fixture.AssertCanary();
    }

    private static Task<long> AppendAsync(Stream stream, IncrementalHash hash, byte[] buffer, long expected,
        CancellationToken token = default)
    {
        var method = typeof(WorkspaceFingerprintProvider).GetMethod("AppendFileContentAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<Task<long>>(method.Invoke(null, [stream, hash, buffer, expected, "input.bin", token]), exactMatch: false);
    }

    private static byte[] Payload(int length) => Enumerable.Range(0, length).Select(index => (byte)(index % 251)).ToArray();

    // Finite synthetic stream deliberately ignores cancellation, is not seekable, and never allocates a growing body.
    private sealed class ProbeStream(int? length, int chunk) : Stream
    {
        public List<(long Before, int Count)> Requests { get; } = [];
        public List<byte[]> Chunks { get; } = [];
        public long Returned { get; private set; }
        public int EofReads { get; private set; }
        public int Disposals { get; private set; }
        public int EscapeAfter { get; init; } = 1024;
        public bool EscapeReached { get; private set; }
        public bool YieldBeforeCompletion { get; init; }
        public Action<int>? AfterRead { get; set; }
        public Exception? Failure { get; init; }
        public TaskCompletionSource? Release { get; init; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken LastToken { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            LastToken = cancellationToken;
            Requests.Add((Returned, buffer.Length));
            if (Requests.Count > EscapeAfter)
            {
                EscapeReached = true;
                throw new IOException("Finite synthetic escape guard: unbounded fingerprint read continued.");
            }
            Assert.True(buffer.Length > 0);
            Entered.TrySetResult();
            if (Release is not null) await Release.Task;
            if (YieldBeforeCompletion) await Task.Yield();
            if (Failure is not null) throw Failure;
            var read = (int)Math.Min(Math.Min(buffer.Length, chunk), length.HasValue ? length.Value - Returned : int.MaxValue);
            for (var index = 0; index < read; index++) buffer.Span[index] = (byte)((Returned + index) % 251);
            Chunks.Add(buffer[..read].ToArray());
            Returned += read;
            if (read == 0) EofReads++;
            AfterRead?.Invoke(read);
            return read;
        }
        protected override void Dispose(bool disposing) { if (disposing) Disposals++; base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RecordingPool : ArrayPool<byte>
    {
        private byte[]? _rental;
        public Action? OnRent { get; init; }
        public int Rents { get; private set; }
        public int Returns { get; private set; }
        public bool ErasedAtReturn { get; private set; }
        public override byte[] Rent(int minimumLength)
        {
            Assert.Null(_rental);
            _rental = Enumerable.Repeat((byte)0xa5, minimumLength + 37).ToArray();
            Rents++;
            OnRent?.Invoke();
            return _rental;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.Same(_rental, array);
            ErasedAtReturn = array.All(value => value == 0);
            Returns++;
            _rental = null;
        }
    }

    private sealed class TinyWorkspace : IDisposable
    {
        private readonly string _owner = Guid.NewGuid().ToString("N");
        private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
        private readonly string _root;
        public string Workspace { get; }
        public TinyWorkspace()
        {
            AssertPlainAncestors(_scratch);
            _root = Path.Combine(_scratch, "workspace-fingerprint-read-" + _owner);
            Assert.False(Directory.Exists(_root) || File.Exists(_root));
            Workspace = Path.Combine(_root, "workspace");
            Directory.CreateDirectory(Workspace);
            File.WriteAllText(Path.Combine(_root, ".fixture-owner"), _owner);
            File.WriteAllText(Path.Combine(_root, "keep.txt"), "synthetic-canary");
        }
        public void AssertCanary()
        {
            Assert.Equal(_owner, File.ReadAllText(Path.Combine(_root, ".fixture-owner")));
            Assert.Equal("synthetic-canary", File.ReadAllText(Path.Combine(_root, "keep.txt")));
        }
        private static void AssertPlainAncestors(string path)
        {
            for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
                Assert.False((current.Attributes & FileAttributes.ReparsePoint) != 0);
        }
        public void Dispose()
        {
            Assert.Equal(Path.Combine(_scratch, "workspace-fingerprint-read-" + _owner), Path.GetFullPath(_root));
            Assert.Equal("workspace-fingerprint-read-" + _owner, Path.GetRelativePath(_scratch, _root));
            AssertPlainAncestors(_root);
            AssertCanary();
            var pending = new Stack<string>();
            pending.Push(_root);
            while (pending.TryPop(out var directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    Assert.StartsWith(_root + Path.DirectorySeparatorChar, Path.GetFullPath(entry), StringComparison.Ordinal);
                    var attributes = File.GetAttributes(entry);
                    Assert.False((attributes & FileAttributes.ReparsePoint) != 0);
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                }
            }
            Directory.Delete(_root, recursive: true);
        }
    }
}
