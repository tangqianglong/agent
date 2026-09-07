using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class OpenAIRequestSendCopyLifetimeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("success", false, false)]
    [InlineData("success", false, true)]
    [InlineData("success", true, false)]
    [InlineData("success", true, true)]
    [InlineData("fault", false, false)]
    [InlineData("fault", false, true)]
    [InlineData("fault", true, false)]
    [InlineData("fault", true, true)]
    [InlineData("cancel", false, false)]
    [InlineData("cancel", false, true)]
    [InlineData("cancel", true, false)]
    [InlineData("cancel", true, true)]
    public async Task ActualSend_DisposeDoesNotGrantAdmissionUntilDownstreamSettles(
        string outcome, bool disposeContentOnly, bool cachedBody)
    {
        await using var fixture = await Fixture.CreateAsync(false, outcome, cachedBody: cachedBody);
        var send = fixture.StartSend();
        await fixture.SendGate.Entered.Task.WaitAsync(Limit);
        Assert.Equal(fixture.Payload, fixture.SentBody);
        Assert.Equal(fixture.Cancellation.Token, fixture.SendToken);
        Assert.Equal(6, fixture.Content.Headers.ContentLength);
        Assert.Equal("application/json", fixture.Content.Headers.ContentType!.MediaType);
        Assert.Empty(fixture.Request!.Headers.TransferEncoding);
        var waiting = fixture.StartWaiter();
        if (outcome == "cancel") fixture.Cancellation.Cancel();
        fixture.AssertReserved(waiting);
        if (disposeContentOnly) fixture.Content.Dispose(); else fixture.Request.Dispose();
        fixture.AssertReserved(waiting);
        Assert.False(send.IsCompleted);
        fixture.SendGate.Release();
        var error = await Record.ExceptionAsync(() => send.WaitAsync(Limit));
        fixture.AssertOutcome(outcome, error);
        using var admitted = await waiting.WaitAsync(Limit);
        Assert.Equal(1, fixture.DispatchCount);
        Assert.Equal(0, fixture.Budget.WaitingCount);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task ReplacementIsPinnedBeforeSourceCleanup_AndClosedOrCancelledRequestNeverDispatches(
        bool disposeRequest, bool cancel, bool sourceDisposeThrows)
    {
        await using var fixture = await Fixture.CreateAsync(false, blockSourceDispose: true,
            sourceDisposeThrows: sourceDisposeThrows);
        var send = fixture.StartSend();
        await fixture.SourceGate.Entered.Task.WaitAsync(Limit);
        Assert.IsType<OpenAIRequestBufferContent>(fixture.Content);
        var waiting = fixture.StartWaiter();
        if (disposeRequest) fixture.Request!.Dispose();
        if (cancel) fixture.Cancellation.Cancel();
        fixture.AssertReserved(waiting);
        fixture.SourceGate.Release();
        var error = await Record.ExceptionAsync(() => send.WaitAsync(Limit));
        if (cancel)
            Assert.Equal(fixture.Cancellation.Token,
                Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else
            Assert.IsType<ObjectDisposedException>(error);
        Assert.Equal(0, fixture.DispatchCount);
        fixture.Request!.Dispose();
        using var admitted = await waiting.WaitAsync(Limit);
    }

    [Theory]
    [InlineData(false, "success")]
    [InlineData(true, "success")]
    [InlineData(false, "fault")]
    [InlineData(true, "fault")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    public async Task Copy_DisposeDoesNotReleaseWhileDestinationStillUsesOwnedBytes(bool synchronous, string outcome)
    {
        await using var fixture = await Fixture.CreateAsync(true);
        var destination = fixture.NewDestination(outcome);
        var copy = fixture.StartCopy(destination, synchronous);
        await destination.Gate.Entered.Task.WaitAsync(Limit);
        var waiting = fixture.StartWaiter();
        if (outcome == "cancel") fixture.Cancellation.Cancel();
        fixture.Content.Dispose();
        fixture.Content.Dispose();
        fixture.AssertReserved(waiting);
        if (!synchronous) Assert.Equal(fixture.Cancellation.Token, destination.Token);
        destination.Gate.Release();
        var error = await Record.ExceptionAsync(() => copy.WaitAsync(Limit));
        fixture.AssertOutcome(outcome, error);
        if (outcome == "success") Assert.Equal(fixture.Payload, destination.ToArray());
        using var admitted = await waiting.WaitAsync(Limit);
    }

    [Theory]
    [InlineData(false, "success")]
    [InlineData(true, "success")]
    [InlineData(false, "fault")]
    [InlineData(true, "fault")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    public async Task SendCompletionDoesNotSettleSeparatelyActiveSerialization(bool synchronous, string outcome)
    {
        await using var fixture = await Fixture.CreateAsync(false, outcome,
            detachedCopy: true, synchronousCopy: synchronous);
        var send = fixture.StartSend();
        using var response = await send.WaitAsync(Limit);
        var destination = fixture.DetachedDestination!;
        Assert.False(fixture.DetachedCopy!.IsCompleted);
        var waiting = fixture.StartWaiter();
        if (outcome == "cancel") fixture.Cancellation.Cancel();
        fixture.Request!.Dispose();
        fixture.AssertReserved(waiting);
        destination.Gate.Release();
        var error = await Record.ExceptionAsync(() => fixture.DetachedCopy.WaitAsync(Limit));
        fixture.AssertOutcome(outcome, error);
        if (outcome == "success") Assert.Equal(fixture.Payload, destination.ToArray());
        using var admitted = await waiting.WaitAsync(Limit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParallelImmutableCopies_AreCountedUntilBothPhysicallySettle(bool firstFaults)
    {
        await using var fixture = await Fixture.CreateAsync(true);
        var firstDestination = fixture.NewDestination(firstFaults ? "fault" : "success");
        var secondDestination = fixture.NewDestination("success");
        var first = fixture.StartCopy(firstDestination, false);
        var second = fixture.StartCopy(secondDestination, false);
        await Task.WhenAll(firstDestination.Gate.Entered.Task, secondDestination.Gate.Entered.Task).WaitAsync(Limit);
        var waiting = fixture.StartWaiter();
        fixture.Content.Dispose();
        fixture.AssertReserved(waiting);
        firstDestination.Gate.Release();
        var error = await Record.ExceptionAsync(() => first.WaitAsync(Limit));
        fixture.AssertOutcome(firstFaults ? "fault" : "success", error);
        Assert.False(second.IsCompleted);
        fixture.AssertReserved(waiting);
        secondDestination.Gate.Release();
        await second.WaitAsync(Limit);
        Assert.Equal(fixture.Payload, secondDestination.ToArray());
        using var admitted = await waiting.WaitAsync(Limit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AsynchronousSerialization_PropagatesToken_AndPreCancellationDoesNotEnterDestination(bool preCancelled)
    {
        await using var fixture = await Fixture.CreateAsync(true);
        var destination = fixture.NewDestination("success");
        destination.Gate.Release();
        if (preCancelled) fixture.Cancellation.Cancel();
        var copy = fixture.StartCopy(destination, false);
        var error = await Record.ExceptionAsync(() => copy.WaitAsync(Limit));
        if (preCancelled)
        {
            Assert.Equal(fixture.Cancellation.Token,
                Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            Assert.Equal(0, destination.WriteCount);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(fixture.Cancellation.Token, destination.Token);
            Assert.Equal(fixture.Payload, destination.ToArray());
        }
        Assert.Equal(fixture.ExpectedReservation, fixture.Budget.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulOperationRetainsContentOwnedReservationUntilOrdinaryDispose(bool directContent)
    {
        await using var fixture = await Fixture.CreateAsync(directContent);
        if (directContent)
        {
            var destination = fixture.NewDestination("success");
            destination.Gate.Release();
            await fixture.StartCopy(destination, false).WaitAsync(Limit);
            Assert.Equal(fixture.Payload, destination.ToArray());
        }
        else
        {
            fixture.SendGate.Release();
            using var response = await fixture.StartSend().WaitAsync(Limit);
            Assert.Equal(fixture.Payload, fixture.SentBody);
        }
        var waiting = fixture.StartWaiter();
        fixture.AssertReserved(waiting);
        fixture.Content.Dispose();
        fixture.Content.Dispose();
        using var admitted = await waiting.WaitAsync(Limit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyFailureWithoutDisposal_PreservesRetryAndContentOwnedReservation(bool synchronous)
    {
        await using var fixture = await Fixture.CreateAsync(true);
        var destination = fixture.NewDestination("fault");
        destination.Gate.Release();
        var copy = fixture.StartCopy(destination, synchronous);
        Assert.Same(fixture.Failure, await Record.ExceptionAsync(() => copy.WaitAsync(Limit)));
        Assert.Equal(fixture.ExpectedReservation, fixture.Budget.ReservedBytes);
        using var retry = new MemoryStream();
        await fixture.Content.CopyToAsync(retry).WaitAsync(Limit);
        Assert.Equal(fixture.Payload, retry.ToArray());
        Assert.Equal(fixture.ExpectedReservation, fixture.Budget.ReservedBytes);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public byte[] Payload { get; } = "secret"u8.ToArray();
        public OpenAIRequestBufferBudget Budget { get; } = new(32, 1, TimeSpan.FromSeconds(60));
        public Gate SendGate { get; } = new();
        public Gate SourceGate { get; } = new();
        public CancellationTokenSource Cancellation { get; } = new();
        private CancellationTokenSource WaiterCancellation { get; } = new();
        public InvalidOperationException Failure { get; } = new("controlled physical send/copy failure");
        public int ExpectedReservation { get; private set; }
        private HttpContent? DirectContent { get; set; }
        public HttpRequestMessage? Request { get; private set; }
        private HttpMessageInvoker? Invoker { get; set; }
        public HttpContent Content => DirectContent ?? Request!.Content!;
        public byte[]? SentBody { get; set; }
        public CancellationToken SendToken { get; set; }
        public int DispatchCount;
        public Task? DetachedCopy { get; set; }
        public Destination? DetachedDestination { get; set; }
        private ConcurrentBag<Task> Operations { get; } = [];
        private ConcurrentBag<Destination> Destinations { get; } = [];
        private List<Task<OpenAIRequestBufferLease>> Waiters { get; } = [];

        public static async Task<Fixture> CreateAsync(bool directContent, string outcome = "success",
            bool cachedBody = false, bool blockSourceDispose = false, bool sourceDisposeThrows = false,
            bool detachedCopy = false, bool synchronousCopy = false)
        {
            var f = new Fixture { ExpectedReservation = directContent ? 32 : 6 };
            if (directContent)
            {
                var storage = new byte[32];
                Array.Fill(storage, (byte)0xAD);
                f.Payload.CopyTo(storage, 5);
                f.DirectContent = new OpenAIRequestBufferContent(storage, 5, 6,
                    await f.Budget.AcquireAsync(32, CancellationToken.None));
            }
            else
            {
                f.Request = new HttpRequestMessage(HttpMethod.Post, "https://provider.invalid/chat");
                f.Request.Content = new SourceContent(f, blockSourceDispose, sourceDisposeThrows);
                f.Request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                f.Request.Headers.TransferEncodingChunked = true;
                f.Invoker = new HttpMessageInvoker(new OpenAIRequestBodyLimitHandler(
                    new Handler(f, outcome, cachedBody, detachedCopy, synchronousCopy), 32, f.Budget));
            }
            return f;
        }

        public Task<HttpResponseMessage> StartSend()
        {
            var task = Task.Run(() => Invoker!.SendAsync(Request!, Cancellation.Token));
            Operations.Add(task);
            return task;
        }

        public Destination NewDestination(string outcome)
        {
            var destination = new Destination(this, outcome);
            Destinations.Add(destination);
            return destination;
        }

        public Task StartCopy(Destination destination, bool synchronous)
        {
            var task = synchronous
                ? Task.Run(() => Content.CopyTo(destination, null, Cancellation.Token))
                : Task.Run(() => Content.CopyToAsync(destination, Cancellation.Token));
            Operations.Add(task);
            return task;
        }

        public Task<OpenAIRequestBufferLease> StartWaiter()
        {
            var task = Budget.AcquireAsync(32, WaiterCancellation.Token).AsTask();
            Waiters.Add(task);
            return task;
        }

        public void AssertReserved(Task<OpenAIRequestBufferLease> waiting)
        {
            Assert.False(waiting.IsCompleted);
            Assert.Equal(ExpectedReservation, Budget.ReservedBytes);
            Assert.Equal(1, Budget.WaitingCount);
        }

        public void AssertOutcome(string outcome, Exception? error)
        {
            if (outcome == "fault") Assert.Same(Failure, error);
            else if (outcome == "cancel")
                Assert.Equal(Cancellation.Token,
                    Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            else Assert.Null(error);
        }

        public void Finish(string outcome, CancellationToken token)
        {
            if (outcome == "fault") throw Failure;
            if (outcome == "cancel") token.ThrowIfCancellationRequested();
        }

        public async ValueTask DisposeAsync()
        {
            SendGate.Release();
            SourceGate.Release();
            foreach (var destination in Destinations) destination.Gate.Release();
            Cancellation.Cancel();
            WaiterCancellation.Cancel();
            // A handler may publish a detached-copy task immediately before its own send task ends.
            foreach (var operation in Operations)
            {
                await Record.ExceptionAsync(() => operation.WaitAsync(Limit));
                Assert.True(operation.IsCompleted, "physical operation did not settle");
                if (operation is Task<HttpResponseMessage> { IsCompletedSuccessfully: true } send)
                    send.Result.Dispose();
            }
            if (DetachedCopy is not null)
            {
                DetachedDestination!.Gate.Release();
                await Record.ExceptionAsync(() => DetachedCopy.WaitAsync(Limit));
                Assert.True(DetachedCopy.IsCompleted);
            }
            Content.Dispose();
            Request?.Dispose();
            foreach (var waiting in Waiters)
            {
                await Record.ExceptionAsync(async () => (await waiting.WaitAsync(Limit)).Dispose());
                Assert.True(waiting.IsCompleted, "waiter did not settle");
            }
            Invoker?.Dispose();
            foreach (var destination in Destinations) destination.Dispose();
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

    private sealed class SourceContent(Fixture fixture, bool blockDispose, bool disposeThrows) : HttpContent
    {
        private int _disposals;
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(fixture.Payload, 0, fixture.Payload.Length);
        protected override bool TryComputeLength(out long length) { length = fixture.Payload.Length; return true; }
        protected override void Dispose(bool disposing)
        {
            bool first = disposing && Interlocked.Increment(ref _disposals) == 1;
            if (first && blockDispose) fixture.SourceGate.HoldAsync().GetAwaiter().GetResult();
            base.Dispose(disposing);
            if (first && disposeThrows) throw new InvalidOperationException("controlled source cleanup failure");
        }
    }

    private sealed class Handler(Fixture fixture, string outcome, bool cachedBody, bool detachedCopy, bool synchronousCopy)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref fixture.DispatchCount);
            fixture.SendToken = cancellationToken;
            if (detachedCopy)
            {
                fixture.DetachedDestination = fixture.NewDestination(outcome);
                fixture.DetachedCopy = fixture.StartCopy(fixture.DetachedDestination, synchronousCopy);
                await fixture.DetachedDestination.Gate.Entered.Task.WaitAsync(Limit);
            }
            else
            {
                if (cachedBody)
                    fixture.SentBody = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                else
                {
                    using var destination = new MemoryStream();
                    await request.Content!.CopyToAsync(destination, cancellationToken);
                    fixture.SentBody = destination.ToArray();
                }
                await fixture.SendGate.HoldAsync();
                fixture.Finish(outcome, cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    // Keep the input array in use until this physical write, not a cancellation request, settles.
    private sealed class Destination(Fixture fixture, string outcome) : MemoryStream
    {
        public Gate Gate { get; } = new();
        public CancellationToken Token { get; private set; }
        public int WriteCount;
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref WriteCount);
            Token = cancellationToken;
            await Gate.HoldAsync();
            fixture.Finish(outcome, cancellationToken);
            base.Write(buffer, offset, count);
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref WriteCount);
            Gate.HoldAsync().GetAwaiter().GetResult();
            fixture.Finish(outcome, fixture.Cancellation.Token);
            base.Write(buffer, offset, count);
        }
    }
}
