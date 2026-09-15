using System.Buffers;
using System.Net;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class OpenAIResponseCopyReturnDisposalTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(0, false, true)]
    [InlineData(0, true, false)]
    [InlineData(0, true, true)]
    [InlineData(6, false, false)]
    [InlineData(6, false, true)]
    [InlineData(6, true, false)]
    [InlineData(6, true, true)]
    [InlineData(32, false, false)]
    [InlineData(32, false, true)]
    [InlineData(32, true, false)]
    [InlineData(32, true, true)]
    public async Task DisposalDuringReturn_CannotPublishSuccessfulCopy(
        int payloadBytes, bool disposeResponse, bool disposeThrows)
    {
        await using var f = await Fixture.CreateAsync(payloadBytes, disposeThrows: disposeThrows);
        var copy = f.StartCopy();
        await f.ReturnGate.Entered.Task.WaitAsync(Limit);
        var waiting = f.StartWaiter();
        f.AssertReturnHeld(copy, waiting);
        var disposeError = Record.Exception(disposeResponse ? f.Response.Dispose : f.Content.Dispose);
        if (disposeThrows) Assert.Same(f.DisposeFailure, disposeError);
        else Assert.Null(disposeError);
        f.AssertReturnHeld(copy, waiting);

        f.ReturnGate.Release();
        var error = await Record.ExceptionAsync(() => copy.WaitAsync(Limit));
        AssertDisposed(error);
        // Destination bytes may already exist. Failure revokes success, not prior writes.
        Assert.Equal(f.Payload, f.Destination.ToArray());
        await f.AssertReleasedAndTerminalAsync(waiting);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReturnFailure_IsNotReplacedByDisposalOrCancellation(bool cancel, bool disposeThrows)
    {
        await using var f = await Fixture.CreateAsync(6, returnThrows: true, disposeThrows: disposeThrows);
        var copy = f.StartCopy();
        await f.ReturnGate.Entered.Task.WaitAsync(Limit);
        var waiting = f.StartWaiter();
        if (cancel) f.Cancellation.Cancel();
        Record.Exception(f.Content.Dispose);
        f.AssertReturnHeld(copy, waiting);
        f.ReturnGate.Release();
        Assert.Same(f.ReturnFailure, await Record.ExceptionAsync(() => copy.WaitAsync(Limit)));
        await f.AssertReleasedAndTerminalAsync(waiting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringReturn_KeepsExistingPrecedenceAndToken(bool disposeThrows)
    {
        await using var f = await Fixture.CreateAsync(6, disposeThrows: disposeThrows);
        var copy = f.StartCopy();
        await f.ReturnGate.Entered.Task.WaitAsync(Limit);
        var waiting = f.StartWaiter();
        f.Cancellation.Cancel();
        Record.Exception(f.Response.Dispose);
        f.AssertReturnHeld(copy, waiting);
        f.ReturnGate.Release();
        var error = await Record.ExceptionAsync(() => copy.WaitAsync(Limit));
        Assert.Equal(f.Cancellation.Token,
            Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        await f.AssertReleasedAndTerminalAsync(waiting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyRejection_DoesNotReleaseReservationBeforeOwningDisposeSettles(bool disposeThrows)
    {
        await using var f = await Fixture.CreateAsync(6, disposeThrows: disposeThrows, blockDispose: true);
        var copy = f.StartCopy();
        await f.ReturnGate.Entered.Task.WaitAsync(Limit);
        var waiting = f.StartWaiter();
        var disposing = f.StartDispose();
        await f.DisposeGate.Entered.Task.WaitAsync(Limit);
        f.Content.Dispose(); // Repeated Dispose does not own the pending external cleanup.
        f.AssertReturnHeld(copy, waiting);
        f.ReturnGate.Release();
        AssertDisposed(await Record.ExceptionAsync(() => copy.WaitAsync(Limit)));
        Assert.False(disposing.IsCompleted);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(32, f.Budget.ReservedBytes);

        f.DisposeGate.Release();
        var error = await Record.ExceptionAsync(() => disposing.WaitAsync(Limit));
        if (disposeThrows) Assert.Same(f.DisposeFailure, error);
        else Assert.Null(error);
        await f.AssertReleasedAndTerminalAsync(waiting);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(32)]
    public async Task SuccessfulReturn_PreservesBytesAndReservationUntilLaterDispose(int payloadBytes)
    {
        await using var f = await Fixture.CreateAsync(payloadBytes);
        var copy = f.StartCopy();
        await f.ReturnGate.Entered.Task.WaitAsync(Limit);
        var waiting = f.StartWaiter();
        f.AssertReturnHeld(copy, waiting);
        f.ReturnGate.Release();
        await copy.WaitAsync(Limit);
        Assert.Equal(f.Payload, f.Destination.ToArray());
        Assert.False(waiting.IsCompleted);
        Assert.Equal(32, f.Budget.ReservedBytes);
        Assert.Equal(0, f.Pool.NonZeroAtReturn);
        f.Response.Dispose();
        await f.AssertReleasedAndTerminalAsync(waiting);
    }

    private static void AssertDisposed(Exception? error) =>
        Assert.IsType<ObjectDisposedException>(Assert.IsType<HttpRequestException>(error).InnerException);

    private sealed class Fixture : IAsyncDisposable
    {
        public byte[] Payload { get; private set; } = [];
        public OpenAIResponseBufferBudget Budget { get; } = new(32, 2, Limit);
        public CancellationTokenSource Cancellation { get; } = new();
        private CancellationTokenSource WaiterCancellation { get; } = new();
        public Gate ReturnGate { get; } = new();
        public Gate DisposeGate { get; } = new();
        public InvalidOperationException DisposeFailure { get; } = new("controlled owning disposal failure");
        public InvalidOperationException ReturnFailure { get; } = new("controlled return failure");
        public MemoryStream Source { get; private set; } = null!;
        public MemoryStream Destination { get; } = new();
        public Pool Pool { get; private set; } = null!;
        public OpenAIResponseBodyLimitContent Content { get; private set; } = null!;
        public HttpResponseMessage Response { get; private set; } = null!;
        private readonly List<Task> _operations = [];
        private Task<OpenAIResponseBufferLease>? _waiting;

        public static async Task<Fixture> CreateAsync(int payloadBytes, bool returnThrows = false,
            bool disposeThrows = false, bool blockDispose = false)
        {
            var f = new Fixture { Payload = Enumerable.Range(1, payloadBytes).Select(i => (byte)i).ToArray() };
            f.Source = new MemoryStream(f.Payload, writable: false);
            f.Pool = new Pool(f, returnThrows);
            var lease = await f.Budget.AcquireAsync(32, CancellationToken.None);
            f.Content = new OpenAIResponseBodyLimitContent(
                new InnerContent(f, disposeThrows, blockDispose), 32, lease, f.Pool);
            f.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = f.Content };
            return f;
        }

        public Task StartCopy()
        {
            var task = Task.Run(() => Content.CopyToAsync(Destination, Cancellation.Token));
            _operations.Add(task);
            return task;
        }

        public Task StartDispose()
        {
            var task = Task.Run(Content.Dispose);
            _operations.Add(task);
            return task;
        }

        public Task<OpenAIResponseBufferLease> StartWaiter() =>
            _waiting = Budget.AcquireAsync(32, WaiterCancellation.Token).AsTask();

        public void AssertReturnHeld(Task copy, Task waiting)
        {
            Assert.False(copy.IsCompleted);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(32, Budget.ReservedBytes);
            Assert.Equal(1, Budget.WaitingCount);
            Assert.Equal(1, Pool.RentCount);
            Assert.Equal(1, Pool.ReturnCount);
            Assert.Equal(0, Pool.NonZeroAtReturn);
        }

        public async Task AssertReleasedAndTerminalAsync(Task<OpenAIResponseBufferLease> waiting)
        {
            var admitted = await waiting.WaitAsync(Limit);
            admitted.Dispose();
            admitted.Dispose();
            Assert.Equal(0, Budget.WaitingCount);
            Assert.Equal(0, Budget.ReservedBytes);
            var rents = Pool.RentCount;
            Assert.IsType<ObjectDisposedException>(await Record.ExceptionAsync(() => Content.CopyToAsync(Stream.Null)));
            Assert.Equal(rents, Pool.RentCount);
            Assert.Equal(1, Pool.ReturnCount);
            Assert.Equal(0, Pool.NonZeroAtReturn);
        }

        public async ValueTask DisposeAsync()
        {
            // Always unblock and observe actual physical operations, including on pristine RED.
            ReturnGate.Release();
            DisposeGate.Release();
            Cancellation.Cancel();
            foreach (var operation in _operations)
            {
                var error = await Record.ExceptionAsync(() => operation.WaitAsync(Limit));
                Assert.IsNotType<TimeoutException>(error);
            }
            Record.Exception(Response.Dispose);
            Record.Exception(Content.Dispose);
            WaiterCancellation.Cancel();
            if (_waiting is not null)
            {
                var error = await Record.ExceptionAsync(async () => (await _waiting.WaitAsync(Limit)).Dispose());
                Assert.IsNotType<TimeoutException>(error);
            }
            Source.Dispose();
            Destination.Dispose();
            Cancellation.Dispose();
            WaiterCancellation.Dispose();
            Assert.Equal(0, Budget.ReservedBytes);
            Assert.Equal(0, Budget.WaitingCount);
        }
    }

    private sealed class Gate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Hold()
        {
            Entered.TrySetResult();
            _released.Task.WaitAsync(Limit).GetAwaiter().GetResult();
        }
        public void Release() => _released.TrySetResult();
    }

    private sealed class InnerContent(Fixture f, bool disposeThrows, bool blockDispose) : HttpContent
    {
        private int _disposeCalls;
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(f.Source);
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(f.Source);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override void Dispose(bool disposing)
        {
            var first = disposing && Interlocked.Increment(ref _disposeCalls) == 1;
            if (first && blockDispose) f.DisposeGate.Hold();
            base.Dispose(disposing);
            if (first && disposeThrows) throw f.DisposeFailure;
        }
    }

    private sealed class Pool(Fixture f, bool returnThrows) : ArrayPool<byte>
    {
        private byte[]? _rental;
        public int RentCount { get; private set; }
        public int ReturnCount { get; private set; }
        public int NonZeroAtReturn { get; private set; }
        public override byte[] Rent(int minimumLength)
        {
            RentCount++;
            _rental = Enumerable.Repeat((byte)0xa5, minimumLength + 19).ToArray();
            return _rental;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.Same(_rental, array);
            ReturnCount++;
            NonZeroAtReturn = array.Count(value => value != 0);
            f.ReturnGate.Hold();
            if (returnThrows) throw f.ReturnFailure;
        }
    }
}
