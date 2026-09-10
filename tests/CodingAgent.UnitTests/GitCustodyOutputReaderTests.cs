using System.Buffers;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Utilities;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class GitCustodyOutputReaderTests(ITestOutputHelper output)
{
    private const int Limit = 1024 * 1024;
    private const string Marker = "SYNTHETIC-CUSTODY-OUTPUT-601";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    public static IEnumerable<object[]> ValidTransfers()
    {
        foreach (var length in new[] { 0, 17, 8192, 8193, Limit - 1, Limit })
        foreach (var rentalSize in new[] { 1024, 4096 })
            yield return [length, rentalSize];
    }

    [Theory]
    [MemberData(nameof(ValidTransfers))]
    public async Task WithinTransferLimit_PreservesExistingHeadTailCapture(int length, int rentalSize)
    {
        var text = new string('x', length);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        using var reader = CreateReader(stream);
        var pool = CreatePool(rentalSize);
        var result = await GitCustodyOutputReader.ReadAsync(reader, pool);
        Assert.Equal(BoundedText.TruncateMiddle(text, 8192), result);
        Assert.InRange(result.Length, 0, 8192);
        Assert.Equal(1, pool.ReturnCalls);
    }

    public static IEnumerable<object[]> ExcessTransfers()
    {
        foreach (var length in new[] { Limit + 1, Limit * 2 })
        foreach (var value in new[] { 'x', '界' })
        foreach (var rentalSize in new[] { 1024, 4096 })
            yield return [length, value, rentalSize];
    }

    [Theory]
    [MemberData(nameof(ExcessTransfers))]
    public async Task OverTransferLimit_FailsClosedAndStopsConsuming(int length, char value, int rentalSize)
    {
        var text = Marker + new string(value, length - Marker.Length);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        using var reader = CreateReader(stream);
        var pool = CreatePool(rentalSize);
        var failure = await Assert.ThrowsAsync<IOException>(() => GitCustodyOutputReader.ReadAsync(reader, pool));
        Assert.Equal("Git custody output exceeded the hard transfer limit.", failure.Message);
        Assert.DoesNotContain(Marker, failure.ToString(), StringComparison.Ordinal);
        Assert.InRange(stream.Position, 1, (long)(Limit + rentalSize + 128) * Encoding.UTF8.GetByteCount(value.ToString()));
        if (length == Limit * 2)
            Assert.True(stream.Position < stream.Length);
        AssertErasedBeforeReturn(pool);
    }

    public static IEnumerable<object[]> LifecycleCases()
    {
        foreach (var scenario in new[] { "empty", "partial", "truncated", "read-failure", "disposed" })
        foreach (var rentalSize in new[] { 1024, 1537, 4096 })
            yield return [scenario, rentalSize];
    }

    [Theory]
    [MemberData(nameof(LifecycleCases))]
    public async Task EveryExit_ErasesEntirePhysicalRentalBeforeReturn(string scenario, int rentalSize)
    {
        var text = scenario == "empty" ? "" : Marker + (scenario == "truncated" ? new string('x', 16384) : "");
        var ioFailure = new IOException("synthetic read failure");
        using var stream = scenario == "read-failure"
            ? new ReadFailureStream(Encoding.UTF8.GetBytes(text), ioFailure)
            : new MemoryStream(Encoding.UTF8.GetBytes(text));
        using var reader = CreateReader(stream);
        var pool = CreatePool(rentalSize);
        if (scenario == "disposed")
        {
            reader.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => GitCustodyOutputReader.ReadAsync(reader, pool));
        }
        else if (scenario == "read-failure")
        {
            Assert.Same(ioFailure, await Assert.ThrowsAsync<IOException>(() => GitCustodyOutputReader.ReadAsync(reader, pool)));
        }
        else
        {
            Assert.Equal(BoundedText.TruncateMiddle(text, 8192), await GitCustodyOutputReader.ReadAsync(reader, pool));
        }
        AssertErasedBeforeReturn(pool);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    public async Task ReturnFailure_HappensOnlyAfterFullErasureAndIsNotRetried(int rentalSize)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Marker));
        using var reader = CreateReader(stream);
        var pool = CreatePool(rentalSize);
        var failure = new InvalidOperationException("synthetic pool failure");
        pool.ReturnFailure = failure;
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => GitCustodyOutputReader.ReadAsync(reader, pool)));
        AssertErasedBeforeReturn(pool);
    }

    [Fact]
    public async Task RentFailure_DoesNotReturnAnUnownedArray()
    {
        using var stream = new MemoryStream();
        using var reader = CreateReader(stream);
        var pool = CreatePool(1024);
        var failure = new OutOfMemoryException("synthetic rent failure");
        pool.RentFailure = failure;
        Assert.Same(failure, await Assert.ThrowsAsync<OutOfMemoryException>(() => GitCustodyOutputReader.ReadAsync(reader, pool)));
        Assert.Equal(0, pool.ReturnCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransferFailure_RemainsVisibleToExistingOutputHealthAndObservers(bool failedStdout)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', Limit + 1)));
        using var reader = CreateReader(stream);
        var pool = CreatePool(1024);
        var failed = GitCustodyOutputReader.ReadAsync(reader, pool);
        var healthy = Task.FromResult("normal peer stream");
        var stdout = failedStdout ? failed : healthy;
        var stderr = failedStdout ? healthy : failed;
        await Assert.ThrowsAsync<IOException>(() => failed);
        var healthFailure = Assert.IsType<AggregateException>(GitCustodyProcessOutput.GetReaderFailure(failed));
        Assert.IsType<IOException>(Assert.Single(healthFailure.InnerExceptions));
        var callbacks = 0;
        await GitCustodyProcessOutput.ObserveFailureAsync(failed, observed =>
        {
            Assert.Same(Assert.Single(healthFailure.InnerExceptions),
                Assert.Single(Assert.IsType<AggregateException>(observed).InnerExceptions));
            callbacks++;
        }).WaitAsync(Deadline);
        Assert.Equal(1, callbacks);
        await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
            GitCustodyProcessOutput.DrainAsync(Task.WhenAll(stdout, stderr), Deadline));
        AssertErasedBeforeReturn(pool);
    }

    [Fact]
    public async Task BothTransferFailures_AreRetainedByExistingOutputDrain()
    {
        using var streamA = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', Limit + 1)));
        using var streamB = new MemoryStream(Encoding.UTF8.GetBytes(new string('y', Limit + 1)));
        using var readerA = CreateReader(streamA);
        using var readerB = CreateReader(streamB);
        var poolA = CreatePool(1024);
        var poolB = CreatePool(1024);
        var outputTasks = Task.WhenAll(GitCustodyOutputReader.ReadAsync(readerA, poolA), GitCustodyOutputReader.ReadAsync(readerB, poolB));
        var failure = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() => GitCustodyProcessOutput.DrainAsync(outputTasks, Deadline));
        var inner = Assert.IsType<AggregateException>(failure.InnerException);
        Assert.Equal(2, inner.InnerExceptions.Count);
        Assert.All(inner.InnerExceptions, exception => Assert.IsType<IOException>(exception));
        AssertErasedBeforeReturn(poolA);
        AssertErasedBeforeReturn(poolB);
    }

    [Fact]
    public async Task DefaultSharedPoolPath_PreservesOrdinaryDiagnostic()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("ordinary Git diagnostic\n"));
        using var reader = CreateReader(stream);
        Assert.Equal("ordinary Git diagnostic\n", await GitCustodyOutputReader.ReadAsync(reader));
    }

    private ProbePool CreatePool(int size) => new(size, (zeroed, markerSeen) =>
        output.WriteLine($"POOL-RETURN zeroed={zeroed}; syntheticMarkerSeen={markerSeen}; physicalChars={size}"));

    private static StreamReader CreateReader(Stream stream) => new(stream, Encoding.UTF8, true, 128, leaveOpen: true);

    private static void AssertErasedBeforeReturn(ProbePool pool)
    {
        Assert.Equal(1, pool.ReturnCalls);
        Assert.True(pool.AllZeroAtReturn, "The physical rental was not erased before pool ownership resumed.");
        Assert.True(pool.Buffer.All(value => value == '#'), "Caller wrote to the array after Return resumed pool ownership.");
    }

    private sealed class ProbePool(int size, Action<bool, bool> observe) : ArrayPool<char>
    {
        public char[] Buffer { get; } = new char[size];
        public int ReturnCalls { get; private set; }
        public bool AllZeroAtReturn { get; private set; }
        public Exception? RentFailure { get; set; }
        public Exception? ReturnFailure { get; set; }

        public override char[] Rent(int minimumLength)
        {
            Assert.Equal(1024, minimumLength);
            if (RentFailure is not null)
                throw RentFailure;
            Array.Fill(Buffer, '~');
            Marker.AsSpan().CopyTo(Buffer.AsSpan(Buffer.Length - Marker.Length));
            return Buffer;
        }

        public override void Return(char[] array, bool clearArray = false)
        {
            Assert.Same(Buffer, array);
            ReturnCalls++;
            AllZeroAtReturn = array.All(value => value == '\0');
            observe(AllZeroAtReturn, array.AsSpan().IndexOf(Marker.AsSpan()) >= 0);
            Array.Fill(array, '#');
            if (ReturnFailure is not null)
                throw ReturnFailure;
        }
    }

    private sealed class ReadFailureStream(byte[] bytes, Exception failure) : MemoryStream(bytes)
    {
        private int _reads;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ++_reads == 1 ? base.ReadAsync(buffer, cancellationToken) : ValueTask.FromException<int>(failure);
    }
}
