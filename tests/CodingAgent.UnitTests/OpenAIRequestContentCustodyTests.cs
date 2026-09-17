using System.Net;
using System.Reflection;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class OpenAIRequestContentCustodyTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task SourceCleanup_SubstitutedContentCannotDispatchAndDetachedBufferIsReclaimed(
        bool removeContent, bool throwOnSourceDispose, bool cancel)
    {
        await using var f = new Fixture("source", removeContent, false,
            throwOnSourceDispose, cancel ? "cancel" : "success");
        var error = await Record.ExceptionAsync(() => f.StartSend().WaitAsync(Limit));

        Assert.Equal(1, f.Source.DisposeCount);
        Assert.NotNull(f.Owned);
        Assert.Equal(0, f.DispatchCount);
        if (cancel)
            Assert.Equal(f.Cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else
            Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(0, f.Budget.ReservedBytes);
        Assert.Equal(0, f.Budget.WaitingCount);
        Assert.All(f.Storage!, value => Assert.Equal((byte)0, value));
        f.AssertExternalUntouched();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Owned!.CopyToAsync(Stream.Null));
        using var recovery = await f.Budget.AcquireAsync(8, CancellationToken.None);
        Assert.Equal(8, recovery.ReservedBytes);
    }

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
    public async Task DownstreamDetachment_ReleasesOnlyAfterSendAndEveryPhysicalCopySettle(
        string outcome, bool separateCopy, bool removeContent)
    {
        await using var f = new Fixture("send", removeContent, separateCopy, false, outcome);
        var send = f.StartSend();
        await f.SendEntered.Task.WaitAsync(Limit);
        var waiter = f.StartWaiter();
        if (outcome == "cancel") f.Cancellation.Cancel();

        Assert.False(send.IsCompleted);
        f.AssertStillOwned(waiter);
        f.SendRelease.TrySetResult();
        f.AssertOutcome(await Record.ExceptionAsync(() => send.WaitAsync(Limit)));
        Assert.Equal(1, f.DispatchCount);
        f.AssertExternalUntouched();
        if (separateCopy)
        {
            // The detached content must close new copies without erasing a copy still in flight.
            f.AssertStillOwned(waiter);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Owned!.CopyToAsync(Stream.Null));
            f.Destination.Release.TrySetResult();
            await f.Copy!.WaitAsync(Limit);
            Assert.Equal(f.Payload, f.Destination.ToArray());
        }
        else
        {
            Assert.All(f.Storage!, value => Assert.Equal((byte)0, value));
        }
        using var admitted = await waiter.WaitAsync(Limit);
        Assert.Equal(8, f.Budget.ReservedBytes);
        Assert.Equal(0, f.Budget.WaitingCount);
        Assert.All(f.Storage!, value => Assert.Equal((byte)0, value));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Owned!.CopyToAsync(Stream.Null));
    }

    [Theory]
    [InlineData("success", false)]
    [InlineData("success", true)]
    [InlineData("fault", false)]
    [InlineData("fault", true)]
    [InlineData("cancel", false)]
    [InlineData("cancel", true)]
    public async Task Healthy_UnchangedRequestRetainsContentOwnedReservationUntilCallerDisposes(
        string outcome, bool throwOnSourceDispose)
    {
        await using var f = new Fixture("none", false, false, throwOnSourceDispose, outcome);
        var send = f.StartSend();
        await f.SendEntered.Task.WaitAsync(Limit);
        if (outcome == "cancel") f.Cancellation.Cancel();
        f.SendRelease.TrySetResult();
        f.AssertOutcome(await Record.ExceptionAsync(() => send.WaitAsync(Limit)));

        Assert.Equal(1, f.DispatchCount);
        Assert.Same(f.Owned, f.Request.Content);
        Assert.Equal(f.Payload, f.SentBytes);
        Assert.Equal(4, f.Budget.ReservedBytes);
        Assert.Equal(f.Payload, f.Storage);
        Assert.Equal(1, f.Source.DisposeCount);
        Assert.Equal(0, f.External.DisposeCount);
        f.Request.Dispose();
        Assert.Equal(0, f.Budget.ReservedBytes);
        Assert.All(f.Storage!, value => Assert.Equal((byte)0, value));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Stage { get; }
        public bool RemoveContent { get; }
        public bool SeparateCopy { get; }
        public string Outcome { get; }
        public byte[] Payload { get; } = "seed"u8.ToArray();
        public OpenAIRequestBufferBudget Budget { get; } = new(8, 1, TimeSpan.FromSeconds(60));
        public CancellationTokenSource Cancellation { get; } = new();
        private CancellationTokenSource WaiterCancellation { get; } = new();
        public InvalidOperationException Failure { get; } = new("controlled send failure");
        public HttpRequestMessage Request { get; } = new(HttpMethod.Post, "https://provider.invalid/chat");
        public ExternalContent External { get; } = new();
        public SourceContent Source { get; }
        private HttpMessageInvoker Invoker { get; }
        public OpenAIRequestBufferContent? Owned { get; private set; }
        public byte[]? Storage { get; private set; }
        public byte[]? SentBytes { get; set; }
        public int DispatchCount { get; set; }
        public TaskCompletionSource SendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SendRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CopyDestination Destination { get; } = new();
        public Task? Copy { get; set; }
        private Task<HttpResponseMessage>? Send { get; set; }
        private Task<OpenAIRequestBufferLease>? Waiter { get; set; }

        public Fixture(string stage, bool removeContent, bool separateCopy, bool throwOnSourceDispose, string outcome)
        {
            Stage = stage;
            RemoveContent = removeContent;
            SeparateCopy = separateCopy;
            Outcome = outcome;
            Source = new SourceContent(this, throwOnSourceDispose);
            Request.Content = Source;
            Invoker = new HttpMessageInvoker(new OpenAIRequestBodyLimitHandler(new Handler(this), 8, Budget));
        }

        public Task<HttpResponseMessage> StartSend() =>
            Send = Task.Run(() => Invoker.SendAsync(Request, Cancellation.Token));

        public Task<OpenAIRequestBufferLease> StartWaiter() =>
            Waiter = Budget.AcquireAsync(8, WaiterCancellation.Token).AsTask();

        public void CaptureOwned()
        {
            Owned = (OpenAIRequestBufferContent)Request.Content!;
            // Retain the actual admitted array solely to verify pinning and final zeroing.
            Storage = (byte[])typeof(OpenAIRequestBufferContent)
                .GetField("_content", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Owned)!;
        }

        public void Detach() => Request.Content = RemoveContent ? null : External;

        public void AssertStillOwned(Task<OpenAIRequestBufferLease> waiter)
        {
            Assert.Equal(4, Budget.ReservedBytes);
            Assert.Equal(1, Budget.WaitingCount);
            Assert.False(waiter.IsCompleted);
            Assert.Equal(Payload, Storage);
        }

        public void AssertExternalUntouched()
        {
            Assert.Same(RemoveContent ? null : External, Request.Content);
            Assert.Equal(0, External.DisposeCount);
            Assert.Equal(0, External.SerializeCount);
        }

        public void AssertOutcome(Exception? error)
        {
            if (Outcome == "fault") Assert.Same(Failure, error);
            else if (Outcome == "cancel")
                Assert.Equal(Cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            else Assert.Null(error);
        }

        public async ValueTask DisposeAsync()
        {
            SendRelease.TrySetResult();
            Destination.Release.TrySetResult();
            Cancellation.Cancel();
            WaiterCancellation.Cancel();
            if (Send is not null)
            {
                await Record.ExceptionAsync(() => Send.WaitAsync(Limit));
                Assert.True(Send.IsCompleted, "test send must physically settle");
                if (Send.IsCompletedSuccessfully) Send.Result.Dispose();
            }
            if (Copy is not null)
            {
                await Record.ExceptionAsync(() => Copy.WaitAsync(Limit));
                Assert.True(Copy.IsCompleted, "test copy must physically settle");
            }
            // Pristine RED must not retain its deliberately detached content or queued admission.
            Owned?.Dispose();
            Request.Dispose();
            if (External.DisposeCount == 0) External.Dispose();
            if (Waiter is not null)
            {
                await Record.ExceptionAsync(() => Waiter.WaitAsync(Limit));
                Assert.True(Waiter.IsCompleted);
                if (Waiter.IsCompletedSuccessfully) Waiter.Result.Dispose();
            }
            Invoker.Dispose();
            Destination.Dispose();
            Cancellation.Dispose();
            WaiterCancellation.Dispose();
        }
    }

    private sealed class SourceContent(Fixture fixture, bool throwOnDispose) : HttpContent
    {
        public int DisposeCount { get; private set; }
        protected override bool TryComputeLength(out long length) { length = fixture.Payload.Length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(fixture.Payload).AsTask();

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing || ++DisposeCount != 1) return;
            fixture.CaptureOwned();
            if (fixture.Stage == "source")
            {
                fixture.Detach();
                if (fixture.Outcome == "cancel") fixture.Cancellation.Cancel();
            }
            if (throwOnDispose) throw new InvalidOperationException("source cleanup failed");
        }
    }

    private sealed class Handler(Fixture fixture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            fixture.DispatchCount++;
            if (fixture.Stage == "source")
            {
                if (request.Content is not null)
                    fixture.SentBytes = await request.Content.ReadAsByteArrayAsync(token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (fixture.Stage == "send")
            {
                if (fixture.SeparateCopy)
                {
                    fixture.Copy = fixture.Owned!.CopyToAsync(fixture.Destination, CancellationToken.None);
                    await fixture.Destination.Entered.Task.WaitAsync(Limit);
                }
                fixture.Detach();
            }
            else
            {
                fixture.SentBytes = await request.Content!.ReadAsByteArrayAsync(token);
            }
            fixture.SendEntered.TrySetResult();
            await fixture.SendRelease.Task.WaitAsync(Limit);
            if (fixture.Outcome == "fault") throw fixture.Failure;
            if (fixture.Outcome == "cancel") token.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ExternalContent : HttpContent
    {
        public int DisposeCount { get; private set; }
        public int SerializeCount { get; private set; }
        protected override bool TryComputeLength(out long length) { length = 32; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            SerializeCount++;
            return stream.WriteAsync(new byte[32]).AsTask();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCount++;
            base.Dispose(disposing);
        }
    }

    private sealed class CopyDestination : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(Limit);
            await base.WriteAsync(buffer, offset, count, token);
        }
    }
}
