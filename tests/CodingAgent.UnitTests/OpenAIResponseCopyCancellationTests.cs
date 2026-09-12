using System.Buffers;
using System.Net;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class OpenAIResponseCopyCancellationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("pre", false)]
    [InlineData("pre", true)]
    [InlineData("create", false)]
    [InlineData("create", true)]
    [InlineData("read", false)]
    [InlineData("read", true)]
    [InlineData("eof", false)]
    [InlineData("eof", true)]
    [InlineData("write", false)]
    [InlineData("write", true)]
    [InlineData("return", false)]
    [InlineData("return", true)]
    public async Task NonCooperativeOperation_CannotPublishCancelledCopy(string phase, bool disposeThrows)
    {
        await using var f = await Fixture.CreateAsync(phase, disposeThrows: disposeThrows);
        await AssertCancelledCopyAsync(f, phase, inspectPool: true);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("read")]
    [InlineData("eof")]
    [InlineData("write")]
    public async Task HandlerInstalledContent_EnforcesCancellationBoundary(string phase)
    {
        await using var f = await Fixture.CreateAsync(phase, useHandler: true);
        await AssertCancelledCopyAsync(f, phase, inspectPool: false);
    }

    private static async Task AssertCancelledCopyAsync(Fixture f, string phase, bool inspectPool)
    {
        var waiting = f.StartWaiter();
        if (phase == "pre")
            f.Cancellation.Cancel();
        var copying = f.StartCopy();
        if (phase != "pre")
        {
            await f.Gate.Entered.Task.WaitAsync(Limit);
            f.Cancellation.Cancel();
            // Cancellation is a request, not physical settlement or permission to reuse capacity.
            Assert.False(copying.IsCompleted);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(32, f.Budget.ReservedBytes);
            Assert.Equal(1, f.Budget.WaitingCount);
            f.Gate.Release();
        }

        var error = await Record.ExceptionAsync(() => copying.WaitAsync(Limit));
        Assert.Equal(f.Cancellation.Token,
            Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.Equal(phase is "pre" ? 0 : 1, f.Inner.CreateCalls);
        Assert.Equal(phase is "pre" or "create" ? 0 : phase is "eof" or "return" ? 2 : 1,
            f.Source.ReadCalls);
        Assert.Equal(phase is "write" or "eof" or "return" ? 1 : 0, f.Destination.WriteCalls);
        if (inspectPool)
        {
            Assert.Equal(phase is "pre" or "create" ? 0 : 1, f.Pool.RentCount);
            Assert.Equal(f.Pool.RentCount, f.Pool.ReturnCount);
            Assert.Equal(0, f.Pool.NonZeroAtReturn);
        }
        Assert.True(f.Inner.DisposeCount > 0);
        Assert.True(f.Source.DisposeCount > 0);
        using var admitted = await waiting.WaitAsync(Limit);
        Assert.Equal(0, f.Budget.WaitingCount);
        var retry = await Record.ExceptionAsync(() => f.Content.CopyToAsync(Stream.Null));
        Assert.IsType<ObjectDisposedException>(Assert.IsType<HttpRequestException>(retry).InnerException);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("create")]
    [InlineData("read")]
    [InlineData("eof")]
    [InlineData("write")]
    [InlineData("return")]
    public async Task SuccessfulCopy_PreservesPayloadAndRetainsResponseReservation(string phase)
    {
        await using var f = await Fixture.CreateAsync(phase);
        var waiting = f.StartWaiter();
        var copying = f.StartCopy();
        if (phase != "none")
        {
            await f.Gate.Entered.Task.WaitAsync(Limit);
            using var unrelatedCancellation = new CancellationTokenSource();
            unrelatedCancellation.Cancel();
            Assert.False(copying.IsCompleted);
            Assert.False(waiting.IsCompleted);
            f.Gate.Release();
        }
        await copying.WaitAsync(Limit);
        Assert.Equal("secret"u8.ToArray(), f.Destination.ToArray());
        Assert.Equal(2, f.Source.ReadCalls);
        Assert.Equal(1, f.Destination.WriteCalls);
        Assert.Equal(1, f.Pool.RentCount);
        Assert.Equal(1, f.Pool.ReturnCount);
        Assert.Equal(0, f.Pool.NonZeroAtReturn);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(32, f.Budget.ReservedBytes);
        f.Content.Dispose();
        using var admitted = await waiting.WaitAsync(Limit);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("read")]
    [InlineData("eof")]
    [InlineData("write")]
    [InlineData("return")]
    public async Task PhysicalFailure_IsNotReplacedByConcurrentCancellation(string phase)
    {
        await using var f = await Fixture.CreateAsync(phase, fail: true, disposeThrows: true);
        var waiting = f.StartWaiter();
        var copying = f.StartCopy();
        await f.Gate.Entered.Task.WaitAsync(Limit);
        f.Cancellation.Cancel();
        Assert.False(copying.IsCompleted);
        Assert.False(waiting.IsCompleted);
        f.Gate.Release();
        Assert.Same(f.Failure, await Record.ExceptionAsync(() => copying.WaitAsync(Limit)));
        Assert.Equal(phase == "create" ? 0 : 1, f.Pool.RentCount);
        Assert.Equal(f.Pool.RentCount, f.Pool.ReturnCount);
        Assert.Equal(0, f.Pool.NonZeroAtReturn);
        using var admitted = await waiting.WaitAsync(Limit);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public Gate Gate { get; } = new();
        public CancellationTokenSource Cancellation { get; } = new();
        private CancellationTokenSource WaiterCancellation { get; } = new();
        public InvalidOperationException Failure { get; } = new("controlled physical failure");
        public OpenAIResponseBufferBudget Budget { get; } = new(32, 1, TimeSpan.FromSeconds(60));
        public Source Source { get; private set; } = null!;
        public Destination Destination { get; private set; } = null!;
        public ContentSource Inner { get; private set; } = null!;
        public Pool Pool { get; private set; } = null!;
        public HttpContent Content { get; private set; } = null!;
        private HttpResponseMessage? Response { get; set; }
        private HttpMessageInvoker? Invoker { get; set; }
        private List<Task> Operations { get; } = [];
        private List<Task<OpenAIResponseBufferLease>> Waiters { get; } = [];

        public static async Task<Fixture> CreateAsync(string phase, bool fail = false,
            bool disposeThrows = false, bool useHandler = false)
        {
            var f = new Fixture();
            f.Source = new Source(f, phase, fail);
            f.Destination = new Destination(f, phase, fail);
            f.Inner = new ContentSource(f, phase, fail, disposeThrows);
            f.Pool = new Pool(f, phase, fail);
            if (useHandler)
            {
                f.Invoker = new HttpMessageInvoker(new OpenAIResponseBodyLimitHandler(
                    new Handler(f.Inner), 32, f.Budget));
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://provider.invalid/response");
                f.Response = await f.Invoker.SendAsync(request, CancellationToken.None).WaitAsync(Limit);
                f.Content = f.Response.Content;
            }
            else
                f.Content = new OpenAIResponseBodyLimitContent(f.Inner, 32,
                    await f.Budget.AcquireAsync(32, CancellationToken.None), f.Pool);
            return f;
        }

        public Task StartCopy()
        {
            var task = Task.Run(() => Content.CopyToAsync(Destination, Cancellation.Token));
            Operations.Add(task);
            return task;
        }

        public Task<OpenAIResponseBufferLease> StartWaiter()
        {
            var task = Budget.AcquireAsync(32, WaiterCancellation.Token).AsTask();
            Waiters.Add(task);
            return task;
        }

        public async ValueTask DisposeAsync()
        {
            Gate.Release();
            WaiterCancellation.Cancel();
            foreach (var operation in Operations)
            {
                await Record.ExceptionAsync(() => operation.WaitAsync(Limit));
                Assert.True(operation.IsCompleted, "physical copy failed to settle");
            }
            Record.Exception(Content.Dispose);
            foreach (var waiter in Waiters)
            {
                await Record.ExceptionAsync(async () => (await waiter.WaitAsync(Limit)).Dispose());
                Assert.True(waiter.IsCompleted, "admission waiter failed to settle");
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
        public void Release() => Exit.TrySetResult();
        public async Task HoldAsync()
        {
            Entered.TrySetResult();
            await Exit.Task.WaitAsync(Limit);
        }
    }

    private sealed class Handler(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = content });
    }

    // Deliberately non-cooperative dependencies: they return normally after caller cancellation.
    private sealed class ContentSource(Fixture f, string phase, bool fail, bool disposeThrows) : HttpContent
    {
        public int CreateCalls { get; private set; }
        public int DisposeCount { get; private set; }
        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            CreateCalls++;
            if (phase == "create")
            {
                await f.Gate.HoldAsync();
                if (fail) throw f.Failure;
            }
            return f.Source;
        }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCount++;
                f.Source.Dispose();
            }
            base.Dispose(disposing);
            if (disposing && disposeThrows) throw new InvalidOperationException("controlled cleanup failure");
        }
    }

    private sealed class Source(Fixture f, string phase, bool fail) : MemoryStream("secret"u8.ToArray(), false)
    {
        public int ReadCalls { get; private set; }
        public int DisposeCount { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            if (phase == (Position == Length ? "eof" : "read"))
            {
                await f.Gate.HoldAsync();
                if (fail) throw f.Failure;
            }
            return Read(buffer.Span);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCount++;
            base.Dispose(disposing);
        }
    }

    private sealed class Destination(Fixture f, string phase, bool fail) : MemoryStream
    {
        public int WriteCalls { get; private set; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            if (phase == "write")
            {
                await f.Gate.HoldAsync();
                if (fail) throw f.Failure;
            }
            Write(buffer.Span);
        }
    }

    private sealed class Pool(Fixture f, string phase, bool fail) : ArrayPool<byte>
    {
        public int RentCount { get; private set; }
        public int ReturnCount { get; private set; }
        public int NonZeroAtReturn { get; private set; }
        public override byte[] Rent(int minimumLength)
        {
            RentCount++;
            var bytes = new byte[minimumLength + 17];
            Array.Fill(bytes, (byte)0x5a);
            return bytes;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            ReturnCount++;
            NonZeroAtReturn += array.Count(value => value != 0);
            if (phase != "return") return;
            f.Gate.HoldAsync().GetAwaiter().GetResult();
            if (fail) throw f.Failure;
        }
    }
}
