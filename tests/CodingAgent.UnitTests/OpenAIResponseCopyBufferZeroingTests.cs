using System.Buffers;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class OpenAIResponseCopyBufferZeroingTests
{
    [Theory]
    [InlineData("empty", false)]
    [InlineData("empty", true)]
    [InlineData("exact", false)]
    [InlineData("exact", true)]
    [InlineData("small", false)]
    [InlineData("small", true)]
    [InlineData("oversized", false)]
    [InlineData("oversized", true)]
    [InlineData("read-fault", false)]
    [InlineData("read-fault", true)]
    [InlineData("write-fault", false)]
    [InlineData("write-fault", true)]
    [InlineData("canceled", false)]
    [InlineData("canceled", true)]
    [InlineData("cleanup-fault", false)]
    [InlineData("cleanup-fault", true)]
    public async Task ActualContent_ClearsEntireRentedStorageBeforeReturn_OnEveryExit(
        string mode,
        bool asynchronous)
    {
        byte[] payload = mode == "empty" ? [] : "provider-secret!"u8.ToArray();
        var limit = mode == "oversized" ? payload.Length - 1 : mode == "exact" ? payload.Length : 32;
        var primary = new InvalidOperationException("controlled copy failure");
        using var cancellation = new CancellationTokenSource();
        var pool = new RecordingPool();
        var source = new ControlledSource(payload, mode, asynchronous, primary, cancellation);
        using var inner = new StreamContent(source);
        var budget = new OpenAIResponseBufferBudget(limit, 1, TimeSpan.FromSeconds(15));
        var lease = await budget.AcquireAsync(limit, CancellationToken.None);
        var content = new OpenAIResponseBodyLimitContent(inner, limit, lease, pool);
        using var destination = new ControlledDestination(mode, asynchronous, primary);
        try
        {
            var error = await Record.ExceptionAsync(() => content.CopyToAsync(destination, cancellation.Token));
            bool succeeded = mode is "empty" or "exact" or "small";
            if (succeeded)
            {
                Assert.Null(error);
                Assert.Equal(payload, destination.ToArray());
                Assert.False(source.Disposed);
                Assert.Equal(limit, budget.ReservedBytes);
            }
            else
            {
                if (mode == "oversized")
                {
                    var rejection = Assert.IsType<OpenAIResponseBodyLimitExceededException>(error);
                    Assert.Equal(limit, rejection.MaximumBytes);
                    Assert.Equal(payload.Length, rejection.ObservedBytes);
                }
                else if (mode == "canceled")
                {
                    var canceled = Assert.IsAssignableFrom<OperationCanceledException>(error);
                    Assert.Equal(cancellation.Token, canceled.CancellationToken);
                }
                else
                {
                    Assert.Same(primary, error);
                }

                Assert.True(source.Disposed);
                Assert.Equal(0, budget.ReservedBytes);
                var repeated = await Assert.ThrowsAsync<HttpRequestException>(() => content.CopyToAsync(Stream.Null));
                Assert.IsType<ObjectDisposedException>(repeated.InnerException);
            }

            Assert.Equal(1, pool.RentCount);
            Assert.Equal(64 * 1024, pool.RequestedLength);
            Assert.Equal(1, pool.ReturnCount);
            Assert.Equal(128 * 1024, pool.ReturnedLength);
            // Snapshot is taken at Return entry, before ownership transfers back to the pool.
            // Check the whole oversized dirty rental, not just this response's written prefix.
            Assert.Equal(0, pool.NonZeroBytesAtReturn);
        }
        finally
        {
            content.Dispose();
        }

        Assert.True(source.Disposed);
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal(1, pool.ReturnCount);
    }

    [Fact]
    public void InternalPoolSeam_RejectsNullBeforeTakingContentOwnership()
    {
        using var inner = new ByteArrayContent([]);
        var error = Assert.Throws<ArgumentNullException>(() =>
            new OpenAIResponseBodyLimitContent(inner, 32, null, null!));
        Assert.Equal("copyBufferPool", error.ParamName);
    }

    [Fact]
    public async Task RentFailure_ReleasesAdmissionAndDoesNotReturnAnUnownedBuffer()
    {
        var primary = new InvalidOperationException("controlled rent failure");
        var pool = new RecordingPool { RentFailure = primary };
        using var cancellation = new CancellationTokenSource();
        var source = new ControlledSource("secret"u8.ToArray(), "small", false, primary, cancellation);
        var budget = new OpenAIResponseBufferBudget(32, 1, TimeSpan.FromSeconds(15));
        using var content = new OpenAIResponseBodyLimitContent(
            new StreamContent(source), 32, await budget.AcquireAsync(32, CancellationToken.None), pool);

        var error = await Record.ExceptionAsync(() => content.CopyToAsync(Stream.Null));

        Assert.Same(primary, error);
        Assert.True(source.Disposed);
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal(1, pool.RentCount);
        Assert.Equal(0, pool.ReturnCount);
    }

    private sealed class RecordingPool : ArrayPool<byte>
    {
        private byte[]? _rented;
        public Exception? RentFailure { get; init; }
        public int RentCount { get; private set; }
        public int RequestedLength { get; private set; }
        public int ReturnCount { get; private set; }
        public int ReturnedLength { get; private set; }
        public int NonZeroBytesAtReturn { get; private set; } = -1;

        public override byte[] Rent(int minimumLength)
        {
            RentCount++;
            RequestedLength = minimumLength;
            if (RentFailure is not null)
                throw RentFailure;
            Assert.Null(_rented);
            _rented = new byte[128 * 1024];
            Array.Fill(_rented, (byte)0xa5);
            return _rented;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.Same(_rented, array);
            ReturnCount++;
            ReturnedLength = array.Length;
            NonZeroBytesAtReturn = array.Count(value => value != 0);
            // Deliberately do not implement clearArray: production must erase while it still owns storage.
            _rented = null;
        }
    }

    private sealed class ControlledSource(
        byte[] payload,
        string mode,
        bool asynchronous,
        Exception primary,
        CancellationTokenSource cancellation) : Stream
    {
        private int _offset;
        private bool _cleanupFailureReported;
        public bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (asynchronous)
                await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (_offset == payload.Length)
            {
                if (mode is "read-fault" or "cleanup-fault")
                    throw primary;
                if (mode == "canceled")
                {
                    cancellation.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return 0;
            }
            var count = Math.Min(buffer.Length, payload.Length - _offset);
            payload.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
            if (disposing && mode == "cleanup-fault" && !_cleanupFailureReported)
            {
                _cleanupFailureReported = true;
                throw new InvalidOperationException("controlled source disposal failure");
            }
        }
    }

    private sealed class ControlledDestination(string mode, bool asynchronous, Exception primary) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (asynchronous)
                await Task.Yield();
            if (mode == "write-fault")
                throw primary;
            await base.WriteAsync(buffer, cancellationToken);
        }
    }
}
