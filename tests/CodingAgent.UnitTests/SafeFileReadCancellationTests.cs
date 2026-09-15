using CodingAgent.Infrastructure.Projects;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class SafeFileReadCancellationTests(ITestOutputHelper output)
{
    public enum Operation { Read, Copy }
    public enum Boundary { FirstData, LaterData, EmptyEof, PrefixEof, FileExcess, CopyExcess }

    public static IEnumerable<object[]> CancelledReads() =>
        from operation in Enum.GetValues<Operation>()
        from boundary in Enum.GetValues<Boundary>()
        where operation == Operation.Copy || boundary != Boundary.CopyExcess
        from asynchronous in new[] { false, true }
        select new object[] { operation, boundary, asynchronous };

    [Theory]
    [MemberData(nameof(CancelledReads))]
    public async Task CancelledReadCompletion_RejectsResultAndFurtherSideEffects(
        Operation operation, Boundary boundary, bool asynchronous)
    {
        using var cancellation = new CancellationTokenSource();
        var chunks = boundary switch
        {
            Boundary.FirstData => new[] { 2, 0 },
            Boundary.LaterData => new[] { 2, 2, 0 },
            Boundary.EmptyEof => new[] { 0 },
            Boundary.PrefixEof => new[] { 2, 0 },
            _ => new[] { 2, 2, 0 }
        };
        var cancelAt = boundary is Boundary.FirstData or Boundary.EmptyEof ? 1 : 2;
        var fileLimit = boundary == Boundary.FileExcess ? 3 : 7;
        var copyLimit = boundary == Boundary.CopyExcess ? 3 : 7;
        using var source = new ScriptedSource(chunks)
        {
            CancelAt = cancelAt,
            Cancel = cancellation.Cancel,
            GateAt = asynchronous ? cancelAt : 0
        };
        using var destination = new RecordingDestination();
        var task = InvokeAsync(operation, source, destination, fileLimit, copyLimit, cancellation.Token);
        try
        {
            if (asynchronous)
            {
                await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(task.IsCompleted);
                source.Release.TrySetResult();
            }
            var error = await Record.ExceptionAsync(() => task.WaitAsync(TimeSpan.FromSeconds(10)));
            output.WriteLine($"boundary={boundary}; async={asynchronous}; reads={source.ReadCalls}; writes={destination.WriteCalls}; bytes={destination.Bytes.Count}; error={error?.GetType().Name ?? "none"}");
            Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(error).CancellationToken);
            Assert.Equal(cancelAt, source.ReadCalls);
            Assert.Equal(operation == Operation.Copy && cancelAt == 2 ? 2 : 0, destination.Bytes.Count);
            Assert.Equal(operation == Operation.Copy && cancelAt == 2 ? 1 : 0, destination.WriteCalls);
            Assert.All(source.Tokens, token => Assert.Equal(cancellation.Token, token));
            Assert.All(destination.Tokens, token => Assert.Equal(cancellation.Token, token));
            Assert.False(source.Disposed);
            Assert.False(destination.Disposed);
        }
        finally
        {
            source.Release.TrySetResult();
            // Only a bounded escape for a broken fixture, not a timing assertion.
            try { await task.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(Operation.Read)]
    [InlineData(Operation.Copy)]
    public async Task AlreadyCancelled_DoesNotReadOrWrite(Operation operation)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var source = new ScriptedSource([2, 0]);
        using var destination = new RecordingDestination();
        var error = await Record.ExceptionAsync(() => InvokeAsync(operation, source, destination, 7, 7, cancellation.Token));
        Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(error).CancellationToken);
        Assert.Equal(0, source.ReadCalls);
        Assert.Equal(0, destination.WriteCalls);
        Assert.False(source.Disposed);
        Assert.False(destination.Disposed);
    }

    [Theory]
    [InlineData(Operation.Read, 0)]
    [InlineData(Operation.Copy, 0)]
    [InlineData(Operation.Read, 3)]
    [InlineData(Operation.Copy, 3)]
    [InlineData(Operation.Read, 7)]
    [InlineData(Operation.Copy, 7)]
    public async Task UncancelledShortReads_PreserveContentEofProbeAndOwnership(Operation operation, int length)
    {
        var chunks = new List<int>();
        for (var remaining = length; remaining > 0; remaining -= Math.Min(2, remaining))
            chunks.Add(Math.Min(2, remaining));
        chunks.Add(0);
        using var source = new ScriptedSource(chunks.ToArray());
        using var destination = new RecordingDestination();
        var result = await InvokeAsync(operation, source, destination, 7, 7, CancellationToken.None);
        var expected = Enumerable.Repeat((byte)0x5A, length).ToArray();
        if (operation == Operation.Read)
            Assert.Equal(expected, Assert.IsType<byte[]>(result));
        else
        {
            Assert.Equal((long)length, Assert.IsType<long>(result));
            Assert.Equal(expected, destination.Bytes.ToArray());
        }
        Assert.Equal(chunks.Count, source.ReadCalls);
        var consumed = 0;
        for (var index = 0; index < source.Requests.Count; index++)
        {
            Assert.InRange(source.Requests[index], 1, 7 - consumed + 1);
            consumed += chunks[index];
        }
        if (length == 7) Assert.Equal(1, source.Requests[^1]);
        Assert.False(source.Disposed);
        Assert.False(destination.Disposed);
    }

    [Theory]
    [InlineData(Operation.Read, false)]
    [InlineData(Operation.Copy, false)]
    [InlineData(Operation.Copy, true)]
    public async Task UncancelledExcess_PreservesFailClosedLimitAndDoesNotWriteExcessChunk(Operation operation, bool copyBudget)
    {
        using var source = new ScriptedSource([2, 2, 0]);
        using var destination = new RecordingDestination();
        var fileLimit = copyBudget ? 7 : 3;
        var copyLimit = copyBudget ? 3 : 7;
        if (operation == Operation.Read)
            Assert.Null(await InvokeAsync(operation, source, destination, fileLimit, copyLimit, CancellationToken.None));
        else
        {
            var error = await Assert.ThrowsAsync<IOException>(() => InvokeAsync(operation, source, destination, fileLimit, copyLimit, CancellationToken.None));
            Assert.Equal(copyBudget ? SafeFileAccess.WorkspaceTotalByteLimitExceededMessage : SafeFileAccess.WorkspaceFileByteLimitExceededMessage, error.Message);
            Assert.Equal(2, destination.Bytes.Count);
            Assert.Equal(1, destination.WriteCalls);
        }
        Assert.Equal(2, source.ReadCalls);
        Assert.Equal(new[] { 4, 2 }, source.Requests);
        Assert.False(source.Disposed);
        Assert.False(destination.Disposed);
    }

    [Theory]
    [InlineData(Operation.Read, 1)]
    [InlineData(Operation.Read, 2)]
    [InlineData(Operation.Copy, 1)]
    [InlineData(Operation.Copy, 2)]
    public async Task SourceFailure_PreservesExceptionAndStopsWithoutDisposingCallerStreams(Operation operation, int failAt)
    {
        var failure = new IOException("synthetic source failure");
        using var source = new ScriptedSource([2, 2, 0]) { FailAt = failAt, Failure = failure };
        using var destination = new RecordingDestination();
        var error = await Record.ExceptionAsync(() => InvokeAsync(operation, source, destination, 7, 7, CancellationToken.None));
        Assert.Same(failure, error);
        Assert.Equal(failAt, source.ReadCalls);
        Assert.Equal(operation == Operation.Copy ? failAt - 1 : 0, destination.WriteCalls);
        Assert.False(source.Disposed);
        Assert.False(destination.Disposed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DestinationFailure_PreservesExceptionAndStopsFurtherReads(int failAt)
    {
        var failure = new IOException("synthetic destination failure");
        using var source = new ScriptedSource([2, 2, 0]);
        using var destination = new RecordingDestination { FailAt = failAt, Failure = failure };
        var error = await Record.ExceptionAsync(() => InvokeAsync(Operation.Copy, source, destination, 7, 7, CancellationToken.None));
        Assert.Same(failure, error);
        Assert.Equal(failAt, source.ReadCalls);
        Assert.Equal(failAt, destination.WriteCalls);
        Assert.Equal(2 * (failAt - 1), destination.Bytes.Count);
        Assert.False(source.Disposed);
        Assert.False(destination.Disposed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CancellationDuringWrite_AlreadyAcceptedPrefixIsNotRolledBackButNoFurtherReadOccurs(int cancelAt)
    {
        using var cancellation = new CancellationTokenSource();
        using var source = new ScriptedSource([2, 2, 0]);
        using var destination = new RecordingDestination { CancelAt = cancelAt, Cancel = cancellation.Cancel };
        var error = await Record.ExceptionAsync(() => InvokeAsync(Operation.Copy, source, destination, 7, 7, cancellation.Token));
        Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(error).CancellationToken);
        Assert.Equal(cancelAt, source.ReadCalls);
        Assert.Equal(cancelAt, destination.WriteCalls);
        Assert.Equal(cancelAt * 2, destination.Bytes.Count);
        Assert.False(source.Disposed);
        Assert.False(destination.Disposed);
    }

    private static async Task<object?> InvokeAsync(Operation operation, Stream source, Stream destination,
        long fileLimit, long copyLimit, CancellationToken cancellationToken)
    {
        if (operation == Operation.Read)
            return await SafeFileAccess.ReadBytesWithinLimitAsync(source, fileLimit, cancellationToken);
        return await SafeFileAccess.CopyStreamWithinLimitsAsync(source, destination, fileLimit, copyLimit, cancellationToken);
    }

    private sealed class ScriptedSource(int[] chunks) : Stream
    {
        public int CancelAt { get; init; }
        public Action? Cancel { get; init; }
        public int GateAt { get; init; }
        public int FailAt { get; init; }
        public Exception? Failure { get; init; }
        public int ReadCalls { get; private set; }
        public bool Disposed { get; private set; }
        public List<int> Requests { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            Requests.Add(buffer.Length);
            Tokens.Add(cancellationToken);
            if (ReadCalls == FailAt) return ValueTask.FromException<int>(Failure!);
            if (ReadCalls > chunks.Length) throw new InvalidOperationException("Finite fixture read budget exhausted.");
            var count = chunks[ReadCalls - 1];
            if (count > buffer.Length) throw new InvalidOperationException("Fixture attempted an invalid read length.");
            if (ReadCalls == GateAt)
            {
                Entered.TrySetResult();
                return new ValueTask<int>(CompleteAfterReleaseAsync(buffer, count));
            }
            return ValueTask.FromResult(Complete(buffer, count));
        }

        private async Task<int> CompleteAfterReleaseAsync(Memory<byte> buffer, int count)
        {
            // Deliberately ignores the token, as a cooperative Stream may do.
            await Release.Task;
            return Complete(buffer, count);
        }

        private int Complete(Memory<byte> buffer, int count)
        {
            buffer.Span[..count].Fill(0x5A);
            if (ReadCalls == CancelAt) Cancel!();
            return count;
        }

        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RecordingDestination : Stream
    {
        public int FailAt { get; init; }
        public Exception? Failure { get; init; }
        public int CancelAt { get; init; }
        public Action? Cancel { get; init; }
        public int WriteCalls { get; private set; }
        public bool Disposed { get; private set; }
        public List<byte> Bytes { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            Tokens.Add(cancellationToken);
            if (WriteCalls == FailAt) return ValueTask.FromException(Failure!);
            // Recording calls even with a cancelled token detects forbidden copy attempts.
            Bytes.AddRange(buffer.ToArray());
            if (WriteCalls == CancelAt) Cancel!();
            return ValueTask.CompletedTask;
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
