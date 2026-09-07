using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class OpenAIRequestBufferZeroingTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("known", "success", false)]
    [InlineData("known", "success", true)]
    [InlineData("known", "fault", false)]
    [InlineData("known", "fault", true)]
    [InlineData("known", "cancel", false)]
    [InlineData("known", "cancel", true)]
    [InlineData("unknown", "success", false)]
    [InlineData("unknown", "success", true)]
    [InlineData("unknown", "fault", false)]
    [InlineData("unknown", "fault", true)]
    [InlineData("unknown", "cancel", false)]
    [InlineData("unknown", "cancel", true)]
    [InlineData("growth", "success", false)]
    [InlineData("growth", "success", true)]
    [InlineData("growth", "fault", false)]
    [InlineData("growth", "fault", true)]
    [InlineData("growth", "cancel", false)]
    [InlineData("growth", "cancel", true)]
    public async Task ActualHandler_RetiresEveryOldArray_AndClearsCurrentOnlyAfterPhysicalSend(
        string shape, string outcome, bool contentOnly)
    {
        await using var f = new HandlerFixture(shape, outcome);
        var send = f.StartSend();
        await f.SendGate.Entered.Task.WaitAsync(Limit);
        Assert.Equal(f.Payload, f.SentBody);
        Assert.Equal(f.Payload.Length, f.Request.Content!.Headers.ContentLength);
        Assert.Equal("application/json", f.Request.Content.Headers.ContentType!.MediaType);
        Assert.Empty(f.Request.Headers.TransferEncoding);
        Assert.Equal(shape == "growth" ? 3 : 0, f.Retirements.Count);
        Assert.All(f.Retirements, r => Assert.True(r.ClearedAtSwap, "retired storage still held bytes after growth"));
        var liveSnapshot = f.Current.ToArray();
        var waiting = f.StartWaiter();
        if (outcome == "cancel") f.Cancellation.Cancel();
        if (contentOnly) f.Request.Content.Dispose(); else f.Request.Dispose();
        Assert.Equal(liveSnapshot, f.Current);
        Assert.False(waiting.IsCompleted);
        Assert.False(send.IsCompleted);
        f.SendGate.Release();
        f.AssertOutcome(outcome, await Record.ExceptionAsync(() => send.WaitAsync(Limit)));
        using var admitted = await waiting.WaitAsync(Limit);
        Assert.All(f.Arrays, AssertCleared);
        Assert.Equal(f.OriginalPayload, f.Payload);
        Assert.Equal(1, f.DispatchCount);
    }

    [Theory]
    [InlineData("source-fault", false)]
    [InlineData("source-fault", true)]
    [InlineData("source-cancel", false)]
    [InlineData("source-cancel", true)]
    [InlineData("limit", false)]
    [InlineData("limit", true)]
    [InlineData("swallowed-limit", false)]
    [InlineData("swallowed-limit", true)]
    [InlineData("admission", false)]
    [InlineData("admission", true)]
    [InlineData("swallowed-admission", false)]
    [InlineData("swallowed-admission", true)]
    public async Task ActualHandler_PreTransferFailureErasesOwnedStorageBeforeReturning(
        string failure, bool sourceDisposeThrows)
    {
        await using var f = new HandlerFixture("growth", failure: failure, sourceDisposeThrows: sourceDisposeThrows);
        var error = await Record.ExceptionAsync(() => f.StartSend().WaitAsync(Limit));
        if (failure == "source-fault") Assert.Same(f.Failure, error);
        else if (failure == "source-cancel")
            Assert.Equal(f.Cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else if (failure.Contains("admission", StringComparison.Ordinal))
        {
            var rejection = Assert.IsType<OpenAIRequestBufferAdmissionRejectedException>(error);
            Assert.Equal(OpenAIRequestBufferAdmissionFailure.CapacityGrowth, rejection.Failure);
            Assert.Same(f.Rejection, rejection);
        }
        else
        {
            var rejection = Assert.IsType<OpenAIRequestBodyLimitExceededException>(error);
            Assert.Equal(128, rejection.MaximumBytes);
            Assert.Equal(145, rejection.ObservedBytes);
            Assert.Same(f.Rejection, rejection);
        }
        Assert.Equal(0, f.DispatchCount);
        Assert.Equal(1, f.SourceDisposals);
        Assert.NotEmpty(f.Arrays);
        Assert.All(f.Arrays, AssertCleared);
        Assert.Equal(0, f.Budget.ReservedBytes);
        Assert.Equal(0, f.Budget.WaitingCount);
        Assert.Equal(f.OriginalPayload, f.Payload);
    }

    [Theory]
    [InlineData(false, "success")]
    [InlineData(true, "success")]
    [InlineData(false, "fault")]
    [InlineData(true, "fault")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    public async Task DirectCopy_DoesNotEraseBytesUntilPhysicalWriteSettles(bool synchronous, string outcome)
    {
        await using var f = await CopyFixture.CreateAsync();
        var destination = f.Destination(outcome);
        var copy = f.Copy(destination, synchronous);
        await destination.Gate.Entered.Task.WaitAsync(Limit);
        if (outcome == "cancel") f.Cancellation.Cancel();
        f.Content.Dispose();
        f.Content.Dispose();
        Assert.Equal(f.OriginalStorage, f.Storage);
        Assert.Equal(32, f.Budget.ReservedBytes);
        destination.Gate.Release();
        f.AssertOutcome(outcome, await Record.ExceptionAsync(() => copy.WaitAsync(Limit)));
        if (outcome == "success") Assert.Equal(f.Payload, destination.ToArray());
        AssertCleared(f.Storage);
        Assert.Equal(0, f.Budget.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParallelCopies_DoNotEraseAfterOnlyOneCopySettles(bool firstFaults)
    {
        await using var f = await CopyFixture.CreateAsync();
        var firstDestination = f.Destination(firstFaults ? "fault" : "success");
        var secondDestination = f.Destination("success");
        var first = f.Copy(firstDestination, false);
        var second = f.Copy(secondDestination, false);
        await Task.WhenAll(firstDestination.Gate.Entered.Task, secondDestination.Gate.Entered.Task).WaitAsync(Limit);
        f.Content.Dispose();
        firstDestination.Gate.Release();
        f.AssertOutcome(firstFaults ? "fault" : "success", await Record.ExceptionAsync(() => first.WaitAsync(Limit)));
        Assert.Equal(f.OriginalStorage, f.Storage);
        Assert.False(second.IsCompleted);
        secondDestination.Gate.Release();
        await second.WaitAsync(Limit);
        Assert.Equal(f.Payload, secondDestination.ToArray());
        AssertCleared(f.Storage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyFailureRetainsRetryBytesUntilExplicitDispose(bool synchronous)
    {
        await using var f = await CopyFixture.CreateAsync();
        var failedDestination = f.Destination("fault");
        failedDestination.Gate.Release();
        Assert.Same(f.Failure, await Record.ExceptionAsync(() => f.Copy(failedDestination, synchronous).WaitAsync(Limit)));
        Assert.Equal(f.OriginalStorage, f.Storage);
        Assert.Equal(32, f.Budget.ReservedBytes);
        using var retry = new MemoryStream();
        await f.Content.CopyToAsync(retry).WaitAsync(Limit);
        Assert.Equal(f.Payload, retry.ToArray());
        Assert.Equal(f.OriginalStorage, f.Storage);
        f.Content.Dispose();
        AssertCleared(f.Storage);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task OrdinaryDisposeClearsWholeCapacityIncludingUnusedPrefixAndSuffix(int count)
    {
        await using var f = await CopyFixture.CreateAsync(count);
        using var output = new MemoryStream();
        await f.Content.CopyToAsync(output).WaitAsync(Limit);
        Assert.Equal(f.Payload, output.ToArray());
        Assert.Equal(f.OriginalStorage, f.Storage);
        f.Content.Dispose();
        f.Content.Dispose();
        AssertCleared(f.Storage);
        Assert.Equal(0, f.Budget.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeaseReleaseObserverSeesZeroedBytesAndCanReenterDispose(bool observerThrows)
    {
        await using var f = await CopyFixture.CreateAsync();
        using var waiterCancellation = new CancellationTokenSource();
        var waiting = f.Budget.AcquireAsync(32, waiterCancellation.Token).AsTask();
        bool? observedZero = null;
        bool? reentered = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.OpenAIRequestBufferAdmissionWaitMetricName)
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            bool granted = false;
            foreach (var tag in tags)
                if (tag.Key == OpenAIRequestBufferTelemetry.OutcomeTagName &&
                    Equals(tag.Value, OpenAIRequestBufferTelemetry.GrantedOutcome)) granted = true;
            if (!granted) return;
            observedZero = f.Storage.All(b => b == 0);
            reentered = Task.Run(f.Content.Dispose).Wait(Limit);
            if (observerThrows) throw new InvalidOperationException("controlled release observer failure");
        });
        listener.Start();
        try
        {
            f.Content.Dispose();
            using var lease = await waiting.WaitAsync(Limit);
            Assert.True(observedZero);
            Assert.True(reentered);
            AssertCleared(f.Storage);
        }
        finally
        {
            waiterCancellation.Cancel();
            await Record.ExceptionAsync(async () => (await waiting.WaitAsync(Limit)).Dispose());
            Assert.True(waiting.IsCompleted);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreDispatchRejectionDoesNotAllocateOrEraseCallerStorage(bool preCancelled)
    {
        await using var f = new HandlerFixture("known");
        if (preCancelled) f.Cancellation.Cancel();
        else f.Request.Content!.Headers.ContentLength = 1025;
        var error = await Record.ExceptionAsync(() => f.StartSend().WaitAsync(Limit));
        if (preCancelled)
            Assert.Equal(f.Cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else Assert.IsType<OpenAIRequestBodyLimitExceededException>(error);
        Assert.Empty(f.Arrays);
        Assert.Equal(0, f.DispatchCount);
        Assert.Equal(0, f.Budget.ReservedBytes);
        Assert.Equal(f.OriginalPayload, f.Payload);
    }

    private static void AssertCleared(byte[] bytes) => Assert.All(bytes, b => Assert.Equal((byte)0, b));

    private sealed class Gate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => Exit.TrySetResult();
        public async Task HoldAsync() { Entered.TrySetResult(); await Exit.Task.WaitAsync(Limit); }
    }

    private sealed class HandlerFixture : IAsyncDisposable
    {
        public byte[] Payload { get; } = Enumerable.Range(0, 709).Select(i => (byte)(1 + i % 251)).ToArray();
        public byte[] OriginalPayload { get; }
        public OpenAIRequestBufferBudget Budget { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        private CancellationTokenSource WaiterCancellation { get; } = new();
        public HttpRequestMessage Request { get; }
        private HttpMessageInvoker Invoker { get; }
        public Gate SendGate { get; } = new();
        public List<byte[]> Arrays { get; } = [];
        public List<(byte[] Storage, bool ClearedAtSwap)> Retirements { get; } = [];
        public byte[] Current => Arrays[^1];
        public byte[]? SentBody;
        public int DispatchCount;
        public int SourceDisposals;
        public Exception? Rejection;
        public InvalidOperationException Failure { get; } = new("controlled source/send failure");
        private Task<HttpResponseMessage>? Send { get; set; }
        private List<Task<OpenAIRequestBufferLease>> Waiters { get; } = [];

        public HandlerFixture(string shape, string outcome = "success", string? failure = null, bool sourceDisposeThrows = false)
        {
            OriginalPayload = Payload.ToArray();
            Budget = new(failure is null ? 2048 : failure.Contains("admission", StringComparison.Ordinal) ? 128 : 256,
                1, TimeSpan.FromSeconds(60));
            Request = new(HttpMethod.Post, "https://provider.invalid/chat")
            {
                Content = new Source(this, shape, failure, sourceDisposeThrows)
            };
            Request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            Request.Headers.TransferEncodingChunked = true;
            Invoker = new(new OpenAIRequestBodyLimitHandler(new Primary(this, outcome), failure is null ? 1024 : 128, Budget));
        }
        public Task<HttpResponseMessage> StartSend() => Send = Task.Run(() => Invoker.SendAsync(Request, Cancellation.Token));
        public Task<OpenAIRequestBufferLease> StartWaiter()
        {
            var task = Budget.AcquireAsync(Budget.CapacityBytes, WaiterCancellation.Token).AsTask();
            Waiters.Add(task); return task;
        }
        public void Finish(string outcome, CancellationToken token)
        {
            if (outcome == "fault") throw Failure;
            if (outcome == "cancel") token.ThrowIfCancellationRequested();
        }
        public void AssertOutcome(string outcome, Exception? error)
        {
            if (outcome == "fault") Assert.Same(Failure, error);
            else if (outcome == "cancel") Assert.Equal(Cancellation.Token,
                Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            else Assert.Null(error);
        }
        public async ValueTask DisposeAsync()
        {
            SendGate.Release(); Cancellation.Cancel(); WaiterCancellation.Cancel();
            if (Send is not null)
            {
                await Record.ExceptionAsync(() => Send.WaitAsync(Limit));
                Assert.True(Send.IsCompleted);
                if (Send.IsCompletedSuccessfully) Send.Result.Dispose();
            }
            Request.Dispose();
            foreach (var waiter in Waiters)
            {
                await Record.ExceptionAsync(async () => (await waiter.WaitAsync(Limit)).Dispose());
                Assert.True(waiter.IsCompleted);
            }
            Invoker.Dispose(); Cancellation.Dispose(); WaiterCancellation.Dispose();
            Assert.Equal(0, Budget.ReservedBytes); Assert.Equal(0, Budget.WaitingCount);
        }
    }

    private sealed class Source(HandlerFixture f, string shape, string? failure, bool disposeThrows) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = shape == "known" ? f.Payload.Length : 4;
            return shape != "unknown";
        }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            Assert.IsType<OpenAIRequestBodyLimitWriteStream>(stream);
            // Retain exact arrays only for erasure assertions; no production accessor or replacement buffer.
            var field = typeof(OpenAIRequestBodyLimitWriteStream).GetField("_inner", BindingFlags.Instance | BindingFlags.NonPublic);
            var inner = Assert.IsType<MemoryStream>(field!.GetValue(stream));
            Capture(inner);
            int offset = 0;
            int[] chunks = failure is null ? [4, 5, 300, 400] : [4, 12];
            foreach (var count in chunks)
            {
                try { WriteAndCapture(count); }
                catch (OpenAIRequestBufferAdmissionRejectedException e)
                {
                    f.Rejection = e;
                    if (failure == "swallowed-admission") return Task.CompletedTask;
                    throw;
                }
            }
            if (failure is "limit" or "swallowed-limit")
            {
                try { WriteAndCapture(129); }
                catch (OpenAIRequestBodyLimitExceededException e)
                {
                    f.Rejection = e;
                    if (failure == "swallowed-limit") return Task.CompletedTask;
                    throw;
                }
            }
            if (failure == "source-fault") throw f.Failure;
            if (failure == "source-cancel") { f.Cancellation.Cancel(); token.ThrowIfCancellationRequested(); }
            return Task.CompletedTask;

            void WriteAndCapture(int count)
            {
                var old = inner.GetBuffer();
                stream.Write(f.Payload, offset, count);
                offset += count;
                var current = inner.GetBuffer();
                if (!ReferenceEquals(old, current)) f.Retirements.Add((old, old.All(b => b == 0)));
                Capture(inner);
            }
        }
        private void Capture(MemoryStream inner)
        {
            var bytes = inner.GetBuffer();
            if (!f.Arrays.Contains(bytes)) f.Arrays.Add(bytes);
            Array.Fill(bytes, (byte)0xAD, checked((int)inner.Length), bytes.Length - checked((int)inner.Length));
        }
        protected override void Dispose(bool disposing)
        {
            bool first = disposing && Interlocked.Increment(ref f.SourceDisposals) == 1;
            base.Dispose(disposing);
            if (first && disposeThrows) throw new InvalidOperationException("controlled source cleanup failure");
        }
    }

    private sealed class Primary(HandlerFixture f, string outcome) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref f.DispatchCount);
            using var destination = new MemoryStream();
            await request.Content!.CopyToAsync(destination, token);
            f.SentBody = destination.ToArray();
            await f.SendGate.HoldAsync();
            f.Finish(outcome, token);
            return new(HttpStatusCode.OK);
        }
    }

    private sealed class CopyFixture : IAsyncDisposable
    {
        public byte[] Storage { get; } = Enumerable.Repeat((byte)0xAD, 32).ToArray();
        public byte[] OriginalStorage { get; private set; } = [];
        public byte[] Payload { get; private set; } = [];
        public OpenAIRequestBufferBudget Budget { get; } = new(32, 1, TimeSpan.FromSeconds(60));
        public OpenAIRequestBufferContent Content { get; private set; } = null!;
        public CancellationTokenSource Cancellation { get; } = new();
        public InvalidOperationException Failure { get; } = new("controlled copy failure");
        private List<Task> Operations { get; } = [];
        private List<DestinationStream> Destinations { get; } = [];
        public static async Task<CopyFixture> CreateAsync(int count = 6)
        {
            var f = new CopyFixture { Payload = "secret"u8[..count].ToArray() };
            f.Payload.CopyTo(f.Storage, 5); f.OriginalStorage = f.Storage.ToArray();
            f.Content = new(f.Storage, 5, count, await f.Budget.AcquireAsync(32, CancellationToken.None));
            return f;
        }
        public DestinationStream Destination(string outcome)
        {
            var d = new DestinationStream(this, outcome); Destinations.Add(d); return d;
        }
        public Task Copy(DestinationStream destination, bool synchronous)
        {
            var task = synchronous
                ? Task.Run(() => Content.CopyTo(destination, null, Cancellation.Token))
                : Task.Run(() => Content.CopyToAsync(destination, Cancellation.Token));
            Operations.Add(task); return task;
        }
        public void Finish(string outcome)
        {
            if (outcome == "fault") throw Failure;
            if (outcome == "cancel") Cancellation.Token.ThrowIfCancellationRequested();
        }
        public void AssertOutcome(string outcome, Exception? error)
        {
            if (outcome == "fault") Assert.Same(Failure, error);
            else if (outcome == "cancel") Assert.Equal(Cancellation.Token,
                Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            else Assert.Null(error);
        }
        public async ValueTask DisposeAsync()
        {
            foreach (var d in Destinations) d.Gate.Release();
            Cancellation.Cancel();
            foreach (var task in Operations)
            {
                await Record.ExceptionAsync(() => task.WaitAsync(Limit)); Assert.True(task.IsCompleted);
            }
            Content.Dispose();
            foreach (var d in Destinations) d.Dispose();
            Cancellation.Dispose();
            Assert.Equal(0, Budget.ReservedBytes); Assert.Equal(0, Budget.WaitingCount);
        }
    }

    private sealed class DestinationStream(CopyFixture f, string outcome) : MemoryStream
    {
        public Gate Gate { get; } = new();
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            Assert.Equal(f.Cancellation.Token, token);
            await Gate.HoldAsync(); f.Finish(outcome); base.Write(buffer, offset, count);
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            Gate.HoldAsync().GetAwaiter().GetResult(); f.Finish(outcome); base.Write(buffer, offset, count);
        }
    }
}
