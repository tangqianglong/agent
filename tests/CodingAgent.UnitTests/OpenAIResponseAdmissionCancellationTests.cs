using System.Diagnostics.Metrics;
using System.Net;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class OpenAIResponseAdmissionCancellationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("immediate-observer", "declared", false)]
    [InlineData("immediate-observer", "declared", true)]
    [InlineData("immediate-observer", "computed", false)]
    [InlineData("immediate-observer", "computed", true)]
    [InlineData("immediate-observer", "unknown", false)]
    [InlineData("immediate-observer", "unknown", true)]
    [InlineData("queued-cleanup", "declared", false)]
    [InlineData("queued-cleanup", "declared", true)]
    [InlineData("queued-cleanup", "computed", false)]
    [InlineData("queued-cleanup", "computed", true)]
    [InlineData("queued-cleanup", "unknown", false)]
    [InlineData("queued-cleanup", "unknown", true)]
    public Task Healthy_ResponseTransferRetainsCallerOwnedReservation(
        string boundary, string lengthKind, bool throwOnContentDispose) =>
        AssertResponseTransfer(boundary, lengthKind, throwOnContentDispose, false);

    [Theory]
    [InlineData("immediate-observer", "declared", false)]
    [InlineData("immediate-observer", "declared", true)]
    [InlineData("immediate-observer", "computed", false)]
    [InlineData("immediate-observer", "computed", true)]
    [InlineData("immediate-observer", "unknown", false)]
    [InlineData("immediate-observer", "unknown", true)]
    [InlineData("queued-cleanup", "declared", false)]
    [InlineData("queued-cleanup", "declared", true)]
    [InlineData("queued-cleanup", "computed", false)]
    [InlineData("queued-cleanup", "computed", true)]
    [InlineData("queued-cleanup", "unknown", false)]
    [InlineData("queued-cleanup", "unknown", true)]
    public Task CancellationDuringAdmissionSettlementRejectsResponseTransfer(
        string boundary, string lengthKind, bool throwOnContentDispose) =>
        AssertResponseTransfer(boundary, lengthKind, throwOnContentDispose, true);

    private static async Task AssertResponseTransfer(
        string boundary, string lengthKind, bool throwOnContentDispose, bool cancelBeforeTransfer)
    {
        await using var f = new Fixture(boundary, lengthKind, throwOnContentDispose);
        await f.ReachBoundary();

        Assert.Equal(1, f.DispatchCount);
        Assert.Equal(0, f.Budget.WaitingCount);
        Assert.Equal(f.HeldBytes + 4, f.Budget.ReservedBytes);
        Assert.Equal(0, f.Received.DisposeCount);
        Assert.Equal(0, f.Content.DisposeCount);
        Assert.Equal(0, f.Content.SerializeCount);
        Assert.False(f.Send!.IsCompleted);
        if (cancelBeforeTransfer) f.Cancellation.Cancel();
        // Neither token cancellation nor a completed grant settles external admission cleanup.
        Assert.False(f.Send.IsCompleted);
        Assert.Equal(f.HeldBytes + 4, f.Budget.ReservedBytes);
        Assert.Equal(0, f.Received.DisposeCount);
        f.BoundaryRelease.Set();
        var error = await Record.ExceptionAsync(() => f.Send.WaitAsync(Limit));
        Assert.False(f.BoundaryTimedOut);
        Assert.Equal(1, f.BoundaryCount);
        Assert.Equal(0, f.Budget.WaitingCount);

        if (cancelBeforeTransfer)
        {
            var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(error);
            Assert.Equal(f.Cancellation.Token, cancelled.CancellationToken);
            Assert.Equal(f.HeldBytes, f.Budget.ReservedBytes);
            Assert.Equal(1, f.Received.DisposeCount);
            Assert.Equal(1, f.Content.DisposeCount);
            Assert.Equal(0, f.Content.SerializeCount);
        }
        else
        {
            Assert.Null(error);
            Assert.Same(f.Received, f.Send.Result);
            Assert.IsType<OpenAIResponseBodyLimitContent>(f.Received.Content);
            Assert.Equal(f.HeldBytes + 4, f.Budget.ReservedBytes);
            Assert.Equal(0, f.Received.DisposeCount);
            Assert.Equal(0, f.Content.DisposeCount);
            Assert.Equal("application/json", f.Received.Content.Headers.ContentType!.MediaType);
            Assert.Equal("preserved", Assert.Single(f.Received.Content.Headers.GetValues("X-Test-Header")));
            // Cancellation after transfer does not revoke a caller-owned response or its lease.
            f.Cancellation.Cancel();
            Assert.Equal(f.HeldBytes + 4, f.Budget.ReservedBytes);
            Assert.Equal(f.Content.Payload, await f.Received.Content.ReadAsByteArrayAsync(CancellationToken.None));
            var disposalError = Record.Exception(() => f.Received.Dispose());
            if (throwOnContentDispose) Assert.Same(f.Content.DisposalFailure, disposalError);
            else Assert.Null(disposalError);
            Assert.Equal(f.HeldBytes, f.Budget.ReservedBytes);
            Assert.Equal(1, f.Received.DisposeCount);
            Assert.Equal(1, f.Content.DisposeCount);
        }

        await f.SettleHead();
        f.ReleaseHolder();
        Assert.Equal(0, f.Budget.ReservedBytes);
        Assert.Equal(0, f.Budget.WaitingCount);
        using var recovery = await f.Budget.AcquireAsync(8, CancellationToken.None);
        Assert.Equal(8, recovery.ReservedBytes);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _boundary;
        private readonly MeterListener _listener = new();
        private readonly CancellationTokenSource _headCancellation = new();
        private readonly ManualResetEventSlim _factoryRelease = new();
        private readonly TaskCompletionSource _factoryEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _boundaryEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HttpMessageInvoker _invoker;
        private readonly HttpRequestMessage _request = new(HttpMethod.Get, "https://provider.invalid/chat");
        private OpenAIResponseBufferLease? _holder;
        private Task<OpenAIResponseBufferLease>? _head;
        private int _boundaryCount;
        public OpenAIResponseBufferBudget Budget { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public ProbeContent Content { get; }
        public ProbeResponse Received { get; }
        public ManualResetEventSlim BoundaryRelease { get; } = new();
        public bool BoundaryTimedOut { get; private set; }
        public int BoundaryCount => Volatile.Read(ref _boundaryCount);
        public int DispatchCount { get; set; }
        public long HeldBytes => _holder?.ReservedBytes ?? 0;
        public Task<HttpResponseMessage>? Send { get; private set; }

        public Fixture(string boundary, string lengthKind, bool throwOnDispose)
        {
            _boundary = boundary;
            Budget = new OpenAIResponseBufferBudget(8, 2, TimeSpan.FromSeconds(60), CreateTimeout);
            Content = new ProbeContent(lengthKind, throwOnDispose);
            Received = new ProbeResponse(Content);
            _invoker = new HttpMessageInvoker(new OpenAIResponseBodyLimitHandler(new Handler(this), 4, Budget));
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                    instrument.Name == AgentDiagnostics.OpenAIResponseBufferAdmissionWaitMetricName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            {
                if (_boundary != "immediate-observer") return;
                foreach (var tag in tags)
                {
                    if (tag.Key == OpenAIResponseBufferTelemetry.OutcomeTagName &&
                        Equals(tag.Value, OpenAIResponseBufferTelemetry.CancelledOutcome))
                    {
                        HoldBoundary();
                        break;
                    }
                }
            });
            _listener.Start();
        }

        private CancellationTokenSource CreateTimeout(TimeSpan ignored)
        {
            _factoryEntered.TrySetResult();
            if (_boundary == "queued-cleanup") return new CleanupSource(this);
            if (!_factoryRelease.Wait(Limit)) throw new TimeoutException("head registration setup did not settle");
            return new CancellationTokenSource();
        }

        public async Task ReachBoundary()
        {
            _holder = await Budget.AcquireAsync(_boundary == "immediate-observer" ? 4 : 8, CancellationToken.None);
            if (_boundary == "immediate-observer")
            {
                _head = Task.Run(async () => await Budget.AcquireAsync(8, _headCancellation.Token));
                await _factoryEntered.Task.WaitAsync(Limit);
                // No budget callback is installed yet; the next arrival must retire this head.
                _headCancellation.Cancel();
            }
            Send = Task.Run(() => _invoker.SendAsync(_request, Cancellation.Token));
            if (_boundary == "queued-cleanup")
            {
                await _factoryEntered.Task.WaitAsync(Limit);
                ReleaseHolder();
            }
            await _boundaryEntered.Task.WaitAsync(Limit);
        }

        private void HoldBoundary()
        {
            if (Interlocked.Increment(ref _boundaryCount) != 1) return;
            _boundaryEntered.TrySetResult();
            if (!BoundaryRelease.Wait(Limit)) BoundaryTimedOut = true;
        }

        public void ReleaseHolder()
        {
            _holder?.Dispose();
            _holder = null;
        }

        public async Task SettleHead()
        {
            _factoryRelease.Set();
            if (_head is not null)
            {
                var error = await Record.ExceptionAsync(() => _head.WaitAsync(Limit));
                Assert.True(_head.IsCompleted, "predecessor acquisition must physically settle");
                Assert.Equal(_headCancellation.Token,
                    Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            // Even pristine RED must release every barrier and dispose its incorrectly returned response.
            BoundaryRelease.Set();
            _factoryRelease.Set();
            Cancellation.Cancel();
            _headCancellation.Cancel();
            if (Send is not null)
            {
                _ = await Record.ExceptionAsync(() => Send.WaitAsync(Limit));
                Assert.True(Send.IsCompleted, "handler send must physically settle");
            }
            if (Received.DisposeCount == 0) _ = Record.Exception(() => Received.Dispose());
            await SettleHead();
            ReleaseHolder();
            Assert.Equal(0, Budget.ReservedBytes);
            Assert.Equal(0, Budget.WaitingCount);
            _listener.Dispose();
            _invoker.Dispose();
            _request.Dispose();
            Cancellation.Dispose();
            _headCancellation.Dispose();
            BoundaryRelease.Dispose();
            _factoryRelease.Dispose();
        }

        private sealed class CleanupSource(Fixture fixture) : CancellationTokenSource
        {
            protected override void Dispose(bool disposing)
            {
                if (disposing) fixture.HoldBoundary();
                base.Dispose(disposing);
            }
        }
    }

    private sealed class ProbeContent : HttpContent
    {
        private readonly string _lengthKind;
        private readonly bool _throwOnDispose;
        public byte[] Payload { get; } = [0x41, 0x42];
        public int DisposeCount { get; private set; }
        public int SerializeCount { get; private set; }
        public InvalidOperationException DisposalFailure { get; } = new("controlled content disposal failure");

        public ProbeContent(string lengthKind, bool throwOnDispose)
        {
            _lengthKind = lengthKind;
            _throwOnDispose = throwOnDispose;
            if (lengthKind == "declared") Headers.ContentLength = Payload.Length;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            Headers.TryAddWithoutValidation("X-Test-Header", "preserved");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = Payload.Length;
            return _lengthKind == "computed";
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            SerializeCount++;
            return stream.WriteAsync(Payload).AsTask();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCount++;
            base.Dispose(disposing);
            if (disposing && _throwOnDispose) throw DisposalFailure;
        }
    }

    private sealed class ProbeResponse : HttpResponseMessage
    {
        public int DisposeCount { get; private set; }

        public ProbeResponse(HttpContent content) : base(HttpStatusCode.OK) => Content = content;

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCount++;
            base.Dispose(disposing);
        }
    }

    private sealed class Handler(Fixture fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            fixture.DispatchCount++;
            return Task.FromResult<HttpResponseMessage>(fixture.Received);
        }
    }
}
