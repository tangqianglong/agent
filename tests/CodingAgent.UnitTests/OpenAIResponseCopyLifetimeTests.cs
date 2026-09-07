using System.Buffers;
using System.Net;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class OpenAIResponseCopyLifetimeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("create", "success", false)]
    [InlineData("create", "success", true)]
    [InlineData("create", "fault", false)]
    [InlineData("create", "fault", true)]
    [InlineData("create", "cancel", false)]
    [InlineData("create", "cancel", true)]
    [InlineData("read", "success", false)]
    [InlineData("read", "success", true)]
    [InlineData("read", "fault", false)]
    [InlineData("read", "fault", true)]
    [InlineData("read", "cancel", false)]
    [InlineData("read", "cancel", true)]
    [InlineData("write", "success", false)]
    [InlineData("write", "success", true)]
    [InlineData("write", "fault", false)]
    [InlineData("write", "fault", true)]
    [InlineData("write", "cancel", false)]
    [InlineData("write", "cancel", true)]
    public async Task Dispose_DoesNotGrantWaitingAdmissionUntilPhysicalCopySettles(
        string phase, string outcome, bool disposeThrows)
    {
        await using var fixture = await Fixture.CreateAsync(phase, outcome, disposeThrows);
        var copy = fixture.StartCopy();
        await fixture.Phase.Entered.Task.WaitAsync(Limit);
        var waiting = fixture.StartWaiter();
        if (outcome == "cancel")
            fixture.Cancellation.Cancel();
        fixture.AssertStillReserved(waiting);

        var disposeError = Record.Exception(fixture.Content.Dispose);
        if (disposeThrows)
            Assert.Same(fixture.DisposeFailure, disposeError);
        else
            Assert.Null(disposeError);
        fixture.AssertStillReserved(waiting);
        Assert.False(copy.IsCompleted);

        fixture.Phase.Release();
        var error = await Record.ExceptionAsync(() => copy.WaitAsync(Limit));
        if (outcome == "fault")
            Assert.Same(fixture.CopyFailure, error);
        else if (outcome == "cancel")
            Assert.Equal(fixture.Cancellation.Token,
                Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else
            Assert.IsType<ObjectDisposedException>(Assert.IsType<HttpRequestException>(error).InnerException);

        using var admitted = await waiting.WaitAsync(Limit);
        Assert.Equal(0, fixture.Budget.WaitingCount);
        Assert.True(fixture.Source.DisposeCount > 0 || phase == "create" && outcome != "success");
        if (phase == "create")
            Assert.Equal(0, fixture.Pool.RentCount);
        else
            Assert.Equal(1, fixture.Pool.ReturnCount);
        Assert.Equal(0, fixture.Pool.NonZeroBytesAtReturn);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("read")]
    [InlineData("write")]
    [InlineData("return")]
    public async Task OverlappingSerialization_IsRejectedWithoutTakingAnotherRentalOrPoisoningOwner(string phase)
    {
        await using var fixture = await Fixture.CreateAsync(phase);
        var first = fixture.StartCopy();
        await fixture.Phase.Entered.Task.WaitAsync(Limit);
        var rents = fixture.Pool.RentCount;
        var second = fixture.StartCopy(Stream.Null);
        var error = await Record.ExceptionAsync(() => second.WaitAsync(Limit));
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(rents, fixture.Pool.RentCount);
        Assert.False(first.IsCompleted);
        Assert.Equal(32, fixture.Budget.ReservedBytes);

        fixture.Phase.Release();
        await first.WaitAsync(Limit);
        Assert.Equal("secret"u8.ToArray(), fixture.Destination.ToArray());
        Assert.Equal(1, fixture.Pool.RentCount);
        Assert.Equal(1, fixture.Pool.ReturnCount);
        Assert.Equal(32, fixture.Budget.ReservedBytes);
    }

    [Theory]
    [InlineData("read-fault", false)]
    [InlineData("read-fault", true)]
    [InlineData("write-fault", false)]
    [InlineData("write-fault", true)]
    [InlineData("cancel", false)]
    [InlineData("cancel", true)]
    public async Task FailedCopy_RetainsAdmissionThroughBufferReturn_AndRejectsRetry(
        string failure, bool returnThrows)
    {
        await using var fixture = await Fixture.CreateAsync("return", failure, returnThrows: returnThrows);
        var copy = fixture.StartCopy();
        await fixture.Phase.Entered.Task.WaitAsync(Limit);
        var waiting = fixture.StartWaiter();
        fixture.AssertStillReserved(waiting);
        Assert.Equal(0, fixture.Pool.NonZeroBytesAtReturn);

        fixture.Phase.Release();
        var error = await Record.ExceptionAsync(() => copy.WaitAsync(Limit));
        if (returnThrows)
            Assert.Same(fixture.ReturnFailure, error);
        else if (failure == "cancel")
            Assert.Equal(fixture.Cancellation.Token,
                Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else
            Assert.Same(fixture.CopyFailure, error);
        using var admitted = await waiting.WaitAsync(Limit);
        var retry = await Record.ExceptionAsync(() => fixture.Content.CopyToAsync(Stream.Null));
        Assert.IsType<ObjectDisposedException>(Assert.IsType<HttpRequestException>(retry).InnerException);
        Assert.Equal(1, fixture.Pool.RentCount);
        Assert.Equal(1, fixture.Pool.ReturnCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwningDisposeCleanup_MustSettle_EvenWhenCopyAndRepeatedDisposeHaveFinished(bool disposeThrows)
    {
        await using var fixture = await Fixture.CreateAsync("read", disposeThrows: disposeThrows, blockDispose: true);
        var copy = fixture.StartCopy();
        await fixture.Phase.Entered.Task.WaitAsync(Limit);
        var waiting = fixture.StartWaiter();
        var disposing = fixture.StartDispose();
        await fixture.Disposal.Entered.Task.WaitAsync(Limit);
        var repeated = fixture.StartDispose();
        Assert.Null(await Record.ExceptionAsync(() => repeated.WaitAsync(Limit)));
        fixture.AssertStillReserved(waiting);

        fixture.Phase.Release();
        var copyError = await Record.ExceptionAsync(() => copy.WaitAsync(Limit));
        Assert.IsType<ObjectDisposedException>(Assert.IsType<HttpRequestException>(copyError).InnerException);
        Assert.False(disposing.IsCompleted);
        fixture.AssertStillReserved(waiting);
        fixture.Disposal.Release();
        var disposeError = await Record.ExceptionAsync(() => disposing.WaitAsync(Limit));
        if (disposeThrows)
            Assert.Same(fixture.DisposeFailure, disposeError);
        else
            Assert.Null(disposeError);
        using var admitted = await waiting.WaitAsync(Limit);
        Assert.Equal(0, fixture.Budget.WaitingCount);
    }

    [Fact]
    public async Task SuccessfulCopyWithReturnFailure_ReleasesLeaseAndBecomesTerminal()
    {
        await using var fixture = await Fixture.CreateAsync("return", returnThrows: true);
        var copy = fixture.StartCopy();
        await fixture.Phase.Entered.Task.WaitAsync(Limit);
        var waiting = fixture.StartWaiter();
        fixture.AssertStillReserved(waiting);
        fixture.Phase.Release();
        Assert.Same(fixture.ReturnFailure, await Record.ExceptionAsync(() => copy.WaitAsync(Limit)));
        using var admitted = await waiting.WaitAsync(Limit);
        var retry = await Record.ExceptionAsync(() => fixture.Content.CopyToAsync(Stream.Null));
        Assert.IsType<ObjectDisposedException>(Assert.IsType<HttpRequestException>(retry).InnerException);
        Assert.True(fixture.Source.DisposeCount > 0);
        Assert.Equal(1, fixture.Pool.RentCount);
        Assert.Equal(0, fixture.Pool.NonZeroBytesAtReturn);
    }

    [Fact]
    public async Task SequentialSuccessfulCopies_KeepLeaseUntilOrdinaryDispose_AndNeverOverlapRentals()
    {
        await using var fixture = await Fixture.CreateAsync("none");
        await fixture.StartCopy().WaitAsync(Limit);
        await fixture.StartCopy(Stream.Null).WaitAsync(Limit);
        Assert.Equal(2, fixture.Pool.RentCount);
        Assert.Equal(2, fixture.Pool.ReturnCount);
        var waiting = fixture.StartWaiter();
        fixture.AssertStillReserved(waiting);
        fixture.Content.Dispose();
        fixture.Content.Dispose();
        using var admitted = await waiting.WaitAsync(Limit);
        Assert.Equal(0, fixture.Pool.NonZeroBytesAtReturn);
        Assert.Equal("secret"u8.ToArray(), fixture.Destination.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualHandlerResponse_DisposalDoesNotReleaseAdmissionDuringRead(bool disposeThrows)
    {
        await using var fixture = await Fixture.CreateAsync("read", disposeThrows: disposeThrows, useHandler: true);
        var copy = fixture.StartCopy();
        await fixture.Phase.Entered.Task.WaitAsync(Limit);
        var waiting = fixture.StartWaiter();
        var error = Record.Exception(fixture.Response!.Dispose);
        if (disposeThrows)
            Assert.Same(fixture.DisposeFailure, error);
        else
            Assert.Null(error);
        fixture.AssertStillReserved(waiting);
        fixture.Phase.Release();
        var copyError = await Record.ExceptionAsync(() => copy.WaitAsync(Limit));
        Assert.IsType<ObjectDisposedException>(Assert.IsType<HttpRequestException>(copyError).InnerException);
        using var admitted = await waiting.WaitAsync(Limit);
        Assert.Equal(0, fixture.Budget.WaitingCount);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public Gate Phase { get; } = new();
        public Gate Disposal { get; } = new();
        public CancellationTokenSource Cancellation { get; } = new();
        private CancellationTokenSource WaiterCancellation { get; } = new();
        public InvalidOperationException CopyFailure { get; } = new("controlled physical copy fault");
        public InvalidOperationException DisposeFailure { get; } = new("controlled owning disposal fault");
        public InvalidOperationException ReturnFailure { get; } = new("controlled rental return fault");
        public OpenAIResponseBufferBudget Budget { get; } = new(32, 1, TimeSpan.FromSeconds(60));
        public HttpContent Content { get; private set; } = null!;
        public HttpResponseMessage? Response { get; private set; }
        private HttpMessageInvoker? Invoker { get; set; }
        public Source Source { get; private set; } = null!;
        public Destination Destination { get; private set; } = null!;
        public Pool Pool { get; private set; } = null!;
        private List<Task> Operations { get; } = [];
        private List<Task<OpenAIResponseBufferLease>> Waiters { get; } = [];

        public static async Task<Fixture> CreateAsync(string phase, string outcome = "success",
            bool disposeThrows = false, bool returnThrows = false, bool blockDispose = false, bool useHandler = false)
        {
            var f = new Fixture();
            f.Source = new Source(f, phase, outcome);
            f.Destination = new Destination(f, phase, outcome);
            f.Pool = new Pool(f, phase, returnThrows);
            var inner = new Content(f, phase, outcome, disposeThrows, blockDispose);
            if (useHandler)
            {
                f.Invoker = new HttpMessageInvoker(new OpenAIResponseBodyLimitHandler(
                    new Handler(inner), 32, f.Budget));
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://provider.invalid/response");
                f.Response = await f.Invoker.SendAsync(request, CancellationToken.None).WaitAsync(Limit);
                f.Content = f.Response.Content;
            }
            else
                f.Content = new OpenAIResponseBodyLimitContent(inner, 32,
                    await f.Budget.AcquireAsync(32, CancellationToken.None), f.Pool);
            return f;
        }

        public Task StartCopy(Stream? destination = null)
        {
            var task = Task.Run(() => Content.CopyToAsync(destination ?? Destination, Cancellation.Token));
            Operations.Add(task);
            return task;
        }

        public Task StartDispose()
        {
            var task = Task.Run(Content.Dispose);
            Operations.Add(task);
            return task;
        }

        public Task<OpenAIResponseBufferLease> StartWaiter()
        {
            var task = Budget.AcquireAsync(32, WaiterCancellation.Token).AsTask();
            Waiters.Add(task);
            return task;
        }

        public void AssertStillReserved(Task<OpenAIResponseBufferLease> waiting)
        {
            Assert.False(waiting.IsCompleted);
            Assert.Equal(32, Budget.ReservedBytes);
            Assert.Equal(1, Budget.WaitingCount);
        }

        public void FinishPhase(string outcome, CancellationToken token)
        {
            if (outcome.EndsWith("fault", StringComparison.Ordinal))
                throw CopyFailure;
            if (outcome == "cancel")
            {
                Cancellation.Cancel();
                throw new OperationCanceledException(token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Phase.Release();
            Disposal.Release();
            Cancellation.Cancel();
            WaiterCancellation.Cancel();
            foreach (var operation in Operations)
            {
                await Record.ExceptionAsync(() => operation.WaitAsync(Limit));
                Assert.True(operation.IsCompleted, "physical test operation failed to settle");
            }
            Record.Exception(Content.Dispose);
            foreach (var waiting in Waiters)
            {
                await Record.ExceptionAsync(async () => (await waiting.WaitAsync(Limit)).Dispose());
                Assert.True(waiting.IsCompleted, "admission waiter failed to settle");
            }
            if (Response is not null)
                Record.Exception(Response.Dispose);
            Invoker?.Dispose();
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
        private TaskCompletionSource Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;
        public void Release() => Exit.TrySetResult();
        public async Task HoldAsync()
        {
            if (Interlocked.Increment(ref _entered) != 1)
                return;
            Entered.TrySetResult();
            await Exit.Task.WaitAsync(Limit);
        }
    }

    private sealed class Content(Fixture fixture, string phase, string outcome, bool disposeThrows, bool blockDispose)
        : HttpContent
    {
        private int _disposals;
        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            if (phase == "create")
            {
                await fixture.Phase.HoldAsync();
                fixture.FinishPhase(outcome, cancellationToken);
            }
            return fixture.Source;
        }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("test content must use its actual source stream");
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override void Dispose(bool disposing)
        {
            bool first = disposing && Interlocked.Increment(ref _disposals) == 1;
            if (first && blockDispose)
                fixture.Disposal.HoldAsync().GetAwaiter().GetResult();
            base.Dispose(disposing);
            if (first && disposeThrows)
                throw fixture.DisposeFailure;
        }
    }

    // Deliberately noncooperative physical read: disposal/cancellation is not settlement.
    private sealed class Source(Fixture fixture, string phase, string outcome) : MemoryStream
    {
        private int _reads;
        public int DisposeCount;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _reads) != 1)
                return 0;
            if (phase == "read")
                await fixture.Phase.HoldAsync();
            if (phase == "read" || phase == "return" && outcome is "read-fault" or "cancel")
                fixture.FinishPhase(outcome, cancellationToken);
            "secret"u8.CopyTo(buffer.Span);
            return 6;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Interlocked.Increment(ref DisposeCount);
            base.Dispose(disposing);
        }
    }

    private sealed class Destination(Fixture fixture, string phase, string outcome) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (phase == "write")
                await fixture.Phase.HoldAsync();
            if (phase == "write" || phase == "return" && outcome == "write-fault")
                fixture.FinishPhase(outcome, cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class Pool(Fixture fixture, string phase, bool returnThrows) : ArrayPool<byte>
    {
        public int RentCount;
        public int ReturnCount;
        public int NonZeroBytesAtReturn;
        public override byte[] Rent(int minimumLength)
        {
            Interlocked.Increment(ref RentCount);
            var buffer = new byte[minimumLength * 2];
            Array.Fill(buffer, (byte)0xAD);
            return buffer;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            Interlocked.Increment(ref ReturnCount);
            Interlocked.Add(ref NonZeroBytesAtReturn, array.Count(value => value != 0));
            if (phase == "return")
                fixture.Phase.HoldAsync().GetAwaiter().GetResult();
            if (returnThrows)
                throw fixture.ReturnFailure;
        }
    }

    private sealed class Handler(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}
