using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace CodingAgent.IntegrationTests;

public sealed class WorkerControlFrameWriterTests
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ActualBridge_CancellationBeforeAdmissionDoesNotSerializeSecrets(bool lifetimeCancellation, bool queued)
    {
        using var caller = new CancellationTokenSource();
        using var lifetime = new CancellationTokenSource();
        using var gate = new SemaphoreSlim(queued ? 0 : 1, 1);
        var canceled = lifetimeCancellation ? lifetime : caller;
        if (!queued)
        {
            canceled.Cancel();
        }

        // Only exercise the real private method's pre-I/O admission boundary.
        // Bypass construction so this test cannot launch a worker or open a socket.
        var handler = (NodeHttpHandler)RuntimeHelpers.GetUninitializedObject(typeof(NodeHttpHandler));
        SetField(handler, "_write", gate);
        SetField(handler, "_lifetime", lifetime);
        var secret = new SerializationProbe();
        var method = typeof(NodeHttpHandler).GetMethod("WriteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pending = (Task)method.Invoke(handler, new object[] { secret, caller.Token })!;
        if (queued)
        {
            canceled.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestDeadline));
        Assert.Equal(0, secret.Reads);
        Assert.Equal(queued ? 0 : 1, gate.CurrentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlreadyCanceled_DoesNotSerializeOrAcquirePermit(bool lifetimeCancellation)
    {
        using var caller = new CancellationTokenSource();
        using var lifetime = new CancellationTokenSource();
        using var gate = new SemaphoreSlim(1, 1);
        using var stream = new RecordingStream();
        (lifetimeCancellation ? lifetime : caller).Cancel();
        var calls = 0;
        var breaks = 0;
        var bytes = Frame();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkerControlFrameWriter.WriteAsync(
            () => { calls++; return bytes; }, () => stream, gate, lifetime.Token, () => breaks++, 64, caller.Token));
        Assert.Equal(0, calls);
        Assert.Equal(0, breaks);
        Assert.Equal(0, stream.WriteCalls);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledWhileQueued_DoesNotCreateAnotherSerializedCopy(bool lifetimeCancellation)
    {
        using var caller = new CancellationTokenSource();
        using var lifetime = new CancellationTokenSource();
        using var gate = new SemaphoreSlim(0, 1);
        using var stream = new RecordingStream();
        var calls = 0;
        var breaks = 0;
        var bytes = Frame();
        var pending = WorkerControlFrameWriter.WriteAsync(
            () => { calls++; return bytes; }, () => stream, gate, lifetime.Token, () => breaks++, 64, caller.Token);
        (lifetimeCancellation ? lifetime : caller).Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestDeadline));
        Assert.Equal(0, calls);
        Assert.Equal(0, breaks);
        Assert.Equal(0, stream.WriteCalls);
        Assert.Equal(0, gate.CurrentCount);
    }

    [Theory]
    [InlineData(64, 65)]
    [InlineData(2097152, 2097153)]
    public async Task OversizedReturnedBuffer_IsClearedWithoutDispatch(int limit, int length)
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var stream = new RecordingStream();
        var bytes = Enumerable.Repeat((byte)'x', length).ToArray();
        var breaks = 0;
        var opens = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => WorkerControlFrameWriter.WriteAsync(
            () => bytes, () => { opens++; return stream; }, gate, default, () => breaks++, limit));
        AssertCleared(bytes);
        Assert.Equal(0, opens);
        Assert.Equal(0, stream.WriteCalls);
        Assert.Equal(0, breaks);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringSerialization_ClearsReturnedBufferWithoutDispatch(bool lifetimeCancellation)
    {
        using var caller = new CancellationTokenSource();
        using var lifetime = new CancellationTokenSource();
        using var gate = new SemaphoreSlim(1, 1);
        using var stream = new RecordingStream();
        var bytes = Frame();
        var breaks = 0;
        var opens = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkerControlFrameWriter.WriteAsync(
            () => { (lifetimeCancellation ? lifetime : caller).Cancel(); return bytes; },
            () => { opens++; return stream; }, gate, lifetime.Token, () => breaks++, 64, caller.Token));
        AssertCleared(bytes);
        Assert.Equal(0, opens);
        Assert.Equal(0, breaks);
        Assert.Equal(0, stream.WriteCalls);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData("body", "cancel")]
    [InlineData("body", "io")]
    [InlineData("body", "disposed")]
    [InlineData("delimiter", "cancel")]
    [InlineData("delimiter", "io")]
    [InlineData("delimiter", "disposed")]
    [InlineData("flush", "cancel")]
    [InlineData("flush", "io")]
    [InlineData("flush", "disposed")]
    public async Task AmbiguousIoFailure_ClearsBufferAndBreaksWorker(string stage, string kind)
    {
        using var gate = new SemaphoreSlim(1, 1);
        var failure = Failure(kind);
        using var stream = new RecordingStream { FailureStage = stage, Failure = failure };
        var bytes = Frame();
        var breaks = 0;
        var observed = await Record.ExceptionAsync(() => WorkerControlFrameWriter.WriteAsync(
            () => bytes, () => stream, gate, default, () => breaks++, 64));
        Assert.Same(failure, observed);
        AssertCleared(bytes);
        Assert.Equal(1, breaks);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(stage == "body" ? 1 : 2, stream.WriteCalls);
        Assert.Equal(stage == "flush" ? 1 : 0, stream.FlushCalls);
        Assert.True(stream.Length > 0, "The fault double must model bytes accepted before the failure.");
    }

    [Fact]
    public async Task ExactLimitSuccess_PreservesFrameAndDelimiterThenClearsOwnedBytes()
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var stream = new RecordingStream();
        var bytes = Encoding.UTF8.GetBytes("\"" + new string('x', 62) + "\"");
        var expected = bytes.Concat(new byte[] { 10 }).ToArray();
        var breaks = 0;
        await WorkerControlFrameWriter.WriteAsync(() => bytes, () => stream, gate, default, () => breaks++, 64);
        Assert.Equal(expected, stream.ToArray());
        AssertCleared(bytes);
        Assert.Equal(0, breaks);
        Assert.Equal(2, stream.WriteCalls);
        Assert.Equal(1, stream.FlushCalls);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task SerializationFailure_DoesNotBreakUnmodifiedStreamOrLeakPermit()
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var stream = new RecordingStream();
        var failure = new IOException("Synthetic serialization failure.");
        var breaks = 0;
        var observed = await Record.ExceptionAsync(() => WorkerControlFrameWriter.WriteAsync(
            () => throw failure, () => stream, gate, default, () => breaks++, 64));
        Assert.Same(failure, observed);
        Assert.Equal(0, breaks);
        Assert.Equal(0, stream.WriteCalls);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task StreamAcquisitionFailure_StillClearsReturnedBuffer()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var bytes = Frame();
        var failure = new InvalidOperationException("Synthetic stream acquisition failure.");
        var breaks = 0;
        var observed = await Record.ExceptionAsync(() => WorkerControlFrameWriter.WriteAsync(
            () => bytes, () => throw failure, gate, default, () => breaks++, 64));
        Assert.Same(failure, observed);
        AssertCleared(bytes);
        Assert.Equal(0, breaks);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task BrokenWorkerCallbackFailure_DoesNotBypassZeroizationOrPermitRelease()
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var stream = new RecordingStream { FailureStage = "body", Failure = Failure("io") };
        var bytes = Frame();
        var callbackFailure = new InvalidOperationException("Synthetic lifecycle failure.");
        var observed = await Record.ExceptionAsync(() => WorkerControlFrameWriter.WriteAsync(
            () => bytes, () => stream, gate, default, () => throw callbackFailure, 64));
        Assert.Same(callbackFailure, observed);
        AssertCleared(bytes);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task ConcurrentSend_DoesNotSerializeUntilOwnerFinishesAndNeverInterleavesFrames()
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var stream = new RecordingStream { HoldFirstWrite = true };
        var firstBytes = Frame();
        var secondBytes = Encoding.UTF8.GetBytes("{\"kind\":\"stop\"}");
        var expected = firstBytes.Concat(new byte[] { 10 }).Concat(secondBytes).Concat(new byte[] { 10 }).ToArray();
        var secondCalls = 0;
        var breaks = 0;
        var first = WorkerControlFrameWriter.WriteAsync(() => firstBytes, () => stream, gate, default, () => breaks++, 64);
        await stream.FirstWriteStarted.Task.WaitAsync(TestDeadline);
        var second = WorkerControlFrameWriter.WriteAsync(
            () => { secondCalls++; return secondBytes; }, () => stream, gate, default, () => breaks++, 64);
        var serializedWhileQueued = secondCalls;
        stream.ReleaseFirstWrite.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(TestDeadline);
        Assert.Equal(0, serializedWhileQueued);
        Assert.Equal(1, secondCalls);
        Assert.Equal(expected, stream.ToArray());
        AssertCleared(firstBytes);
        AssertCleared(secondBytes);
        Assert.Equal(0, breaks);
        Assert.Equal(1, gate.CurrentCount);
    }

    private static void SetField(NodeHttpHandler handler, string name, object value) =>
        typeof(NodeHttpHandler).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(handler, value);

    private static byte[] Frame() => Encoding.UTF8.GetBytes("{\"kind\":\"init\",\"key\":\"synthetic-secret\"}");

    private static void AssertCleared(byte[] bytes) =>
        Assert.True(bytes.All(value => value == 0), "A returned serialized frame buffer was not fully cleared.");

    private static Exception Failure(string kind) => kind switch
    {
        "cancel" => new OperationCanceledException("Synthetic write cancellation."),
        "io" => new IOException("Synthetic partial write failure."),
        "disposed" => new ObjectDisposedException("synthetic-pipe"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private sealed class SerializationProbe
    {
        public int Reads;
        public string Key
        {
            get
            {
                Interlocked.Increment(ref Reads);
                return "synthetic-secret";
            }
        }
    }

    private sealed class RecordingStream : MemoryStream
    {
        internal string? FailureStage { get; init; }
        internal Exception? Failure { get; init; }
        internal bool HoldFirstWrite { get; init; }
        internal int WriteCalls { get; private set; }
        internal int FlushCalls { get; private set; }
        internal TaskCompletionSource FirstWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseFirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            if (HoldFirstWrite && WriteCalls == 1)
            {
                FirstWriteStarted.TrySetResult();
                await ReleaseFirstWrite.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            var stage = WriteCalls == 1 ? "body" : "delimiter";
            if (FailureStage == stage)
            {
                // Model a pipe that accepted a prefix before surfacing the error.
                base.Write(buffer.Span[..Math.Min(3, buffer.Length)]);
                throw Failure!;
            }

            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCalls++;
            return FailureStage == "flush" ? Task.FromException(Failure!) : base.FlushAsync(cancellationToken);
        }
    }
}
