using System.Buffers;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DeveloperBaselineReadBudgetTests
{
    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(0, 16, 16)]
    [InlineData(1, 16, 16)]
    [InlineData(15, 16, 16)]
    [InlineData(16, 16, 16)]
    [InlineData(17, 16, 16)]
    [InlineData(33, 16, 3)]
    [InlineData(129, 32, 7)]
    public async Task ExactFile_UsesPositiveBoundedRequestsAndPreservesHash(int length, int capacity, int chunk)
    {
        using var stream = new ControlledStream(length, chunk);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Assert.Equal(length, await AppendAsync(stream, hash, capacity, length));
        Assert.Equal(SHA256.HashData(Payload(length)), hash.GetHashAndReset());
        Assert.Equal(1, stream.EofReads);
        Assert.Equal(length, stream.Returned);
        Assert.Equal(0, stream.Disposals);
        AssertBounded(stream, capacity, length);
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(0, 16, 16)]
    [InlineData(1, 16, 16)]
    [InlineData(15, 16, 16)]
    [InlineData(16, 16, 16)]
    [InlineData(17, 16, 16)]
    [InlineData(33, 16, 3)]
    [InlineData(129, 32, 7)]
    public async Task ExcessFile_RejectsWholeExcessReadBeforeHashWithoutDraining(int admitted, int capacity, int chunk)
    {
        using var stream = new ControlledStream(admitted + 4096, chunk);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData([0xa5]);
        var error = await Assert.ThrowsAsync<IOException>(() => AppendAsync(stream, hash, capacity, admitted));
        Assert.Equal("Developer parent workspace changed while fingerprinting: input.bin", error.Message);
        Assert.Equal(admitted + 1, stream.Returned);
        Assert.Equal(0, stream.EofReads);
        Assert.Equal(0, stream.Disposals);
        var admittedChunks = new List<byte> { 0xa5 };
        long total = 0;
        foreach (var bytes in stream.Chunks)
        {
            total += bytes.Length;
            if (total <= admitted) admittedChunks.AddRange(bytes);
        }
        Assert.Equal(SHA256.HashData(admittedChunks.ToArray()), hash.GetHashAndReset());
        AssertBounded(stream, capacity, admitted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(33)]
    public async Task ContinuingGrowth_StopsBeforeFiniteEscapeGuard(int admitted)
    {
        using var stream = new ControlledStream(null, 5);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var error = await Assert.ThrowsAsync<IOException>(() => AppendAsync(stream, hash, 16, admitted));
        Assert.Equal("Developer parent workspace changed while fingerprinting: input.bin", error.Message);
        Assert.False(stream.EscapeReached);
        Assert.Equal(admitted + 1, stream.Returned);
        AssertBounded(stream, 16, admitted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    public async Task ShortFile_ReturnsObservedLengthForCallerMismatchCheck(int actual)
    {
        using var stream = new ControlledStream(actual, 3);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var observed = await AppendAsync(stream, hash, 16, 17);
        Assert.Equal(actual, observed);
        Assert.NotEqual(17, observed); // The unchanged caller rejects the short observed length.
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
    public async Task TokenIgnoringStream_CancellationPreventsHashOrSuccessfulEof(string stage, bool asynchronous)
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new ControlledStream(stage == "eof" ? 0 : 1, 1) { Asynchronous = asynchronous };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData([0xa5]);
        if (stage == "before") cancellation.Cancel();
        else stream.AfterRead = cancellation.Cancel;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AppendAsync(stream, hash, 16, stage == "excess" ? 0 : 1, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(stage == "before" ? 0 : 1, stream.Requests.Count);
        Assert.Equal(SHA256.HashData(new byte[] { 0xa5 }), hash.GetHashAndReset());
        Assert.Equal(0, stream.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InFlightRead_CancellationCheckedAfterCompletion(bool eof)
    {
        using var cancellation = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new ControlledStream(eof ? 0 : 1, 1) { Release = release };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var pending = AppendAsync(stream, hash, 16, 1, cancellation.Token);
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
        Assert.Equal(cancellation.Token, stream.LastToken);
        Assert.Single(stream.Requests);
        Assert.Equal(SHA256.HashData(Array.Empty<byte>()), hash.GetHashAndReset());
    }

    [Fact]
    public async Task PrivateHelper_LargeAdmissionDoesNotOverflowRequestCalculation()
    {
        using var stream = new ControlledStream(3, 2);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Assert.Equal(3, await AppendAsync(stream, hash, 16, long.MaxValue));
        Assert.All(stream.Requests, request => Assert.Equal(16, request.Count));
        // Public ComputeAsync's configured per-file and total limits remain separate admission checks.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadFailure_PropagatesWithoutDisposingBorrowedStream(bool asynchronous)
    {
        var failure = new IOException("synthetic baseline read failure");
        using var stream = new ControlledStream(3, 2) { Failure = failure, Asynchronous = asynchronous };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => AppendAsync(stream, hash, 16, 3)));
        Assert.Equal(0, stream.Disposals);
        Assert.Equal(SHA256.HashData(Array.Empty<byte>()), hash.GetHashAndReset());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicCompute_CancelAtRentRejectsEvenEmptyWorkspaceAndErasesRental(bool hasFile)
    {
        using var fixture = new TinyWorkspace();
        if (hasFile) fixture.WritePayload(Payload(17));
        using var cancellation = new CancellationTokenSource();
        var pool = new RecordingPool { OnRent = cancellation.Cancel };
        var provider = new DeveloperSessionBaselineFingerprintProvider(new AgentOptions(), pool);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.ComputeAsync(fixture.Workspace, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        pool.AssertErasedAndReturned(1);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(17)]
    [InlineData(131083)]
    public async Task PublicCompute_PreservesIndependentV1DigestAtConfiguredLimits(int length)
    {
        using var fixture = new TinyWorkspace();
        var payload = Payload(Math.Max(0, length));
        if (length >= 0) fixture.WritePayload(payload);
        using var manifest = new MemoryStream();
        void Field(string value) { manifest.Write(Encoding.UTF8.GetBytes(value)); manifest.WriteByte(0); }
        Field("developer-session-baseline/v1");
        if (length >= 0)
        {
            Field("input.bin"); Field(length.ToString(CultureInfo.InvariantCulture));
            manifest.Write(payload); manifest.WriteByte(0);
        }
        var expected = Convert.ToHexString(SHA256.HashData(manifest.ToArray())).ToLowerInvariant();
        var pool = new RecordingPool();
        var limit = Math.Max(1, length);
        var provider = new DeveloperSessionBaselineFingerprintProvider(new AgentOptions
        {
            MaxWorkspaceFileBytes = limit, MaxWorkspaceBytes = limit
        }, pool);
        for (var iteration = 1; iteration <= 2; iteration++)
        {
            Assert.Equal(expected, await provider.ComputeAsync(fixture.Workspace, CancellationToken.None));
            Assert.Equal((short)1, provider.SchemaVersion);
            pool.AssertErasedAndReturned(iteration);
        }
        if (length >= 0) Assert.Equal(payload, File.ReadAllBytes(Path.Combine(fixture.Workspace, "input.bin")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublicCompute_ExistingPerFileAndTotalAdmissionStillReject(bool perFile)
    {
        using var fixture = new TinyWorkspace();
        fixture.WritePayload(Payload(17));
        var pool = new RecordingPool();
        var provider = new DeveloperSessionBaselineFingerprintProvider(new AgentOptions
        {
            MaxWorkspaceFileBytes = perFile ? 16 : 100, MaxWorkspaceBytes = perFile ? 100 : 16
        }, pool);
        var error = await Assert.ThrowsAsync<IOException>(() => provider.ComputeAsync(fixture.Workspace, CancellationToken.None));
        Assert.Contains(perFile ? "per-file safety limit" : "byte safety limit", error.Message, StringComparison.Ordinal);
        pool.AssertErasedAndReturned(1);
    }

    private static void AssertBounded(ControlledStream stream, int capacity, int admitted) =>
        Assert.All(stream.Requests, request => Assert.InRange(request.Count, 1, (int)Math.Min(capacity, admitted - request.Before + 1)));

    private static Task<long> AppendAsync(Stream stream, IncrementalHash hash, int capacity, long admitted,
        CancellationToken token = default)
    {
        var method = typeof(DeveloperSessionBaselineFingerprintProvider).GetMethod("AppendFileContentAsync", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsType<Task<long>>(method.Invoke(null, [stream, hash, new byte[capacity], admitted, "input.bin", token]), exactMatch: false);
    }

    private static byte[] Payload(int length) => Enumerable.Range(0, length).Select(x => (byte)(x % 251)).ToArray();

    // A finite escape makes the pre-repair drain deterministic without unbounded allocation or a native append race.
    private sealed class ControlledStream(int? length, int chunk) : Stream
    {
        public List<(long Before, int Count)> Requests { get; } = [];
        public List<byte[]> Chunks { get; } = [];
        public long Returned { get; private set; }
        public int EofReads { get; private set; }
        public int Disposals { get; private set; }
        public bool EscapeReached { get; private set; }
        public bool Asynchronous { get; init; }
        public Exception? Failure { get; init; }
        public Action? AfterRead { get; set; }
        public TaskCompletionSource? Release { get; init; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken LastToken { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            LastToken = cancellationToken;
            Requests.Add((Returned, buffer.Length));
            if (Requests.Count > 32) { EscapeReached = true; throw new IOException("finite escape guard"); }
            Entered.TrySetResult();
            if (Release is not null) await Release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (Asynchronous) await Task.Yield();
            if (Failure is not null) throw Failure;
            var read = (int)Math.Min(Math.Min(buffer.Length, chunk), length.HasValue ? length.Value - Returned : int.MaxValue);
            for (var index = 0; index < read; index++) buffer.Span[index] = (byte)((Returned + index) % 251);
            Chunks.Add(buffer[..read].ToArray()); Returned += read;
            if (read == 0) EofReads++;
            AfterRead?.Invoke(); // Deliberately ignore the token so the provider must check it itself.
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
        private int _rents;
        private int _returns;
        public Action? OnRent { get; init; }
        public override byte[] Rent(int minimumLength)
        {
            Assert.Null(_rental); _rental = Enumerable.Repeat((byte)0xa5, minimumLength + 29).ToArray();
            _rents++; OnRent?.Invoke(); return _rental;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.Same(_rental, array); Assert.All(array, b => Assert.Equal((byte)0, b));
            _returns++; _rental = null;
        }
        public void AssertErasedAndReturned(int count)
        {
            Assert.Equal(count, _rents); Assert.Equal(count, _returns); Assert.Null(_rental);
        }
    }

    private sealed class TinyWorkspace : IDisposable
    {
        private readonly string _owner = Guid.NewGuid().ToString("N");
        private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
        private readonly string _root;
        private bool _hasPayload;
        public string Workspace { get; }
        public TinyWorkspace()
        {
            AssertPlainAncestors(_scratch);
            _root = Path.Combine(_scratch, "developer-baseline-read-" + _owner);
            Assert.False(Directory.Exists(_root) || File.Exists(_root));
            Workspace = Path.Combine(_root, "workspace"); Directory.CreateDirectory(Workspace);
            File.WriteAllText(Path.Combine(_root, ".fixture-owner"), _owner);
            File.WriteAllText(Path.Combine(_root, "keep.txt"), "synthetic-canary");
        }
        public void WritePayload(byte[] bytes)
        {
            Assert.False(_hasPayload); File.WriteAllBytes(Path.Combine(Workspace, "input.bin"), bytes); _hasPayload = true;
        }
        private static void AssertPlainAncestors(string path)
        {
            for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
                Assert.False((current.Attributes & FileAttributes.ReparsePoint) != 0);
        }
        public void Dispose()
        {
            // Only this exact owned fixture, with an allowlisted set of files; no recursive deletion.
            Assert.Equal(Path.Combine(_scratch, "developer-baseline-read-" + _owner), Path.GetFullPath(_root));
            Assert.Equal("developer-baseline-read-" + _owner, Path.GetRelativePath(_scratch, _root));
            AssertPlainAncestors(Workspace);
            Assert.Equal(_owner, File.ReadAllText(Path.Combine(_root, ".fixture-owner")));
            Assert.Equal("synthetic-canary", File.ReadAllText(Path.Combine(_root, "keep.txt")));
            Assert.Equal(new[] { ".fixture-owner", "keep.txt", "workspace" }, Directory.GetFileSystemEntries(_root).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(_hasPayload ? new[] { "input.bin" } : Array.Empty<string>(), Directory.GetFileSystemEntries(Workspace).Select(Path.GetFileName).ToArray());
            foreach (var path in new[] { Path.Combine(Workspace, "input.bin"), Path.Combine(_root, ".fixture-owner"), Path.Combine(_root, "keep.txt") })
            {
                Assert.StartsWith(_root + Path.DirectorySeparatorChar, Path.GetFullPath(path), StringComparison.Ordinal);
                if (!File.Exists(path)) continue;
                Assert.False((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0); File.Delete(path);
            }
            Directory.Delete(Workspace); Directory.Delete(_root);
        }
    }
}
