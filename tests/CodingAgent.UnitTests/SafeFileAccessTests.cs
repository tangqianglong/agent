using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class SafeFileAccessTests
{
    [Fact]
    public async Task ReadBytesWithinLimit_StopsAtLimitPlusOne_WhenStreamMetadataUnderstatesContent()
    {
        using var stream = new UnderreportedLengthStream(totalBytes: 4096, reportedLength: 1);

        var bytes = await SafeFileAccess.ReadBytesWithinLimitAsync(
            stream,
            maximumBytes: 32,
            CancellationToken.None);

        Assert.Null(bytes);
        Assert.Equal(33, stream.BytesRead);
    }

    [Fact]
    public void ComputeSha256WithinLimit_StopsAtLimitPlusOne_WhenStreamMetadataUnderstatesContent()
    {
        using var stream = new UnderreportedLengthStream(totalBytes: 4096, reportedLength: 1);

        var hash = SafeFileAccess.ComputeSha256WithinLimit(stream, maximumBytes: 32);

        Assert.Null(hash);
        Assert.Equal(33, stream.BytesRead);
    }

    [Fact]
    public async Task ReadBytesWithinLimit_ReturnsExactContentAtBoundary()
    {
        var expected = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        await using var stream = new MemoryStream(expected, writable: false);

        var bytes = await SafeFileAccess.ReadBytesWithinLimitAsync(
            stream,
            maximumBytes: expected.Length,
            CancellationToken.None);

        Assert.Equal(expected, bytes);
    }

    [Fact]
    public async Task CopyStreamWithinLimits_StopsAtFileLimitPlusOne_WhenMetadataUnderstatesContent()
    {
        using var source = new UnderreportedLengthStream(totalBytes: 4096, reportedLength: 1);
        await using var destination = new MemoryStream();

        var error = await Assert.ThrowsAsync<IOException>(() =>
            SafeFileAccess.CopyStreamWithinLimitsAsync(
                source,
                destination,
                maximumFileBytes: 32,
                maximumCopyBytes: 100,
                CancellationToken.None));

        Assert.Equal(SafeFileAccess.WorkspaceFileByteLimitExceededMessage, error.Message);
        Assert.Equal(33, source.BytesRead);
        Assert.InRange(destination.Length, 0, 32);
    }

    [Fact]
    public async Task CopyStreamWithinLimits_StopsAtWorkspaceLimitPlusOne()
    {
        using var source = new UnderreportedLengthStream(totalBytes: 4096, reportedLength: 1);
        await using var destination = new MemoryStream();

        var error = await Assert.ThrowsAsync<IOException>(() =>
            SafeFileAccess.CopyStreamWithinLimitsAsync(
                source,
                destination,
                maximumFileBytes: 100,
                maximumCopyBytes: 32,
                CancellationToken.None));

        Assert.Equal(SafeFileAccess.WorkspaceTotalByteLimitExceededMessage, error.Message);
        Assert.Equal(33, source.BytesRead);
        Assert.InRange(destination.Length, 0, 32);
    }

    [Fact]
    public async Task CopyStreamWithinLimits_CopiesExactBoundary()
    {
        var expected = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        await using var source = new MemoryStream(expected, writable: false);
        await using var destination = new MemoryStream();

        var copiedBytes = await SafeFileAccess.CopyStreamWithinLimitsAsync(
            source,
            destination,
            maximumFileBytes: expected.Length,
            maximumCopyBytes: expected.Length,
            CancellationToken.None);

        Assert.Equal(expected.Length, copiedBytes);
        Assert.Equal(expected, destination.ToArray());
    }
    [Fact]
    public async Task CopyStreamWithinLimits_AllowsEmptyFileWhenWorkspaceBudgetIsExhausted()
    {
        await using var source = new MemoryStream([]);
        await using var destination = new MemoryStream();

        var copiedBytes = await SafeFileAccess.CopyStreamWithinLimitsAsync(
            source,
            destination,
            maximumFileBytes: 32,
            maximumCopyBytes: 0,
            CancellationToken.None);

        Assert.Equal(0, copiedBytes);
        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public async Task CopyStreamWithinLimits_PreCancelledTokenStopsBeforeReading()
    {
        using var source = new UnderreportedLengthStream(totalBytes: 4096, reportedLength: 1);
        await using var destination = new MemoryStream();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SafeFileAccess.CopyStreamWithinLimitsAsync(
                source,
                destination,
                maximumFileBytes: 32,
                maximumCopyBytes: 32,
                cancellation.Token));

        Assert.Equal(0, source.BytesRead);
        Assert.Equal(0, destination.Length);
    }
    private sealed class UnderreportedLengthStream(int totalBytes, long reportedLength) : Stream
    {
        private int position;
        public int BytesRead => position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => reportedLength;
        public override long Position
        {
            get => position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var bytesRead = Math.Min(count, totalBytes - position);
            if (bytesRead <= 0) return 0;
            Array.Fill(buffer, (byte)'x', offset, bytesRead);
            position += bytesRead;
            return bytesRead;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytesRead = Math.Min(buffer.Length, totalBytes - position);
            if (bytesRead <= 0) return ValueTask.FromResult(0);
            buffer.Span[..bytesRead].Fill((byte)'x');
            position += bytesRead;
            return ValueTask.FromResult(bytesRead);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
