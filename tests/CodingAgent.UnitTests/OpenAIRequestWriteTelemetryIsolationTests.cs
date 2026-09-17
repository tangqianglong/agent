using System.Diagnostics.Metrics;
using System.Net;
using System.Reflection;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class OpenAIRequestWriteTelemetryIsolationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static readonly string[] Forms = ["array", "span", "array-async", "memory-async"];

    public static IEnumerable<object[]> GrowthCases()
    {
        foreach (var form in Forms)
        foreach (var mode in new[] { "inspect", "overflow", "append" })
        foreach (var throws in new[] { false, true })
            yield return [form, mode, throws];
    }

    public static IEnumerable<object[]> RejectionCases()
    {
        foreach (var form in Forms)
        foreach (var boundary in new[] { "body-limit", "capacity-growth" })
        foreach (var throws in new[] { false, true })
            yield return [form, boundary, throws];
    }

    [Theory]
    [MemberData(nameof(GrowthCases))]
    public async Task GrowthObserver_SeesCommittedBytes_AndCannotBypassDispatchLimit(
        string form, string mode, bool observerThrows)
    {
        await using var f = new GrowthFixture(form, mode, observerThrows);
        HttpResponseMessage? response = null;
        try
        {
            var error = await Record.ExceptionAsync(async () =>
                response = await f.Invoker.SendAsync(f.Request, CancellationToken.None).WaitAsync(Limit));
            Assert.False(f.FactoryTimedOut);
            Assert.Equal(1, f.CallbackCount);
            if (mode == "overflow")
            {
                Assert.True(error is OpenAIRequestBodyLimitExceededException,
                    $"Expected terminal body-limit rejection; actual={error?.GetType().Name ?? "success"}, dispatches={f.DispatchCount}, bodyBytes={f.DispatchedBody?.Length}, reservedAtDispatch={f.ReservedAtDispatch}");
                var limit = Assert.IsType<OpenAIRequestBodyLimitExceededException>(error);
                Assert.Same(limit, f.ReentrantError);
                Assert.Equal(4, limit.MaximumBytes);
                Assert.Equal(5, limit.ObservedBytes);
                Assert.Equal(0, f.DispatchCount);
                Assert.Null(response);
                Assert.Equal(0, f.Budget.ReservedBytes);
            }
            else
            {
                Assert.Null(error);
                Assert.Null(f.ReentrantError);
                Assert.NotNull(response);
                Assert.Equal(1, f.DispatchCount);
                Assert.Equal(mode == "append" ? new byte[] { 1, 2, 3, 9 } : new byte[] { 1, 2, 3, 4 }, f.DispatchedBody);
                Assert.Equal(4, f.ReservedAtDispatch);
                Assert.Equal(4, f.Budget.ReservedBytes);
                Assert.Equal(4, f.Request.Content!.Headers.ContentLength);
                f.Request.Dispose();
                Assert.Equal(0, f.Budget.ReservedBytes);
            }
            Assert.Equal(0, f.Budget.WaitingCount);
            using var recovered = await f.Budget.AcquireAsync(8, CancellationToken.None);
            Assert.Equal(8, recovered.ReservedBytes);
        }
        finally
        {
            response?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(RejectionCases))]
    public async Task RejectionObserver_DoesNotOwnWriterMonitor_AndCannotReopenPoisonedWrite(
        string form, string boundary, bool observerThrows)
    {
        var budget = new OpenAIRequestBufferBudget(8, 2, TimeSpan.FromSeconds(60));
        using var lease = await budget.AcquireAsync(2, CancellationToken.None);
        using var blocker = boundary == "capacity-growth" ? await budget.AcquireAsync(6, CancellationToken.None) : null;
        using var buffer = new MemoryStream(2);
        using var writer = new OpenAIRequestBodyLimitWriteStream(buffer, 4, lease);
        Write(writer, [1, 2], form);
        var sync = typeof(OpenAIRequestBodyLimitWriteStream).GetField("_sync", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(writer)!;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool ownsMonitor = false, callbackTimedOut = false;
        var count = 0;
        var observedTags = new List<KeyValuePair<string, object?>>();
        using var listener = new MeterListener();
        var metricName = boundary == "body-limit" ? AgentDiagnostics.OpenAIRequestBodyLimitRejections.Name : AgentDiagnostics.OpenAIRequestBufferAdmissionRejections.Name;
        listener.InstrumentPublished = (instrument, target) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == metricName)
                target.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            Interlocked.Increment(ref count);
            Assert.Equal(1, value);
            foreach (var tag in tags) observedTags.Add(tag);
            ownsMonitor = Monitor.IsEntered(sync);
            entered.TrySetResult();
            if (!release.Wait(Limit)) callbackTimedOut = true;
            if (observerThrows) throw new InvalidOperationException("observer sentinel");
        });
        listener.Start();
        Task<Exception?>? rejected = null;
        Task<Exception?>? independent = null;
        try
        {
            rejected = Task.Run<Exception?>(() => Record.Exception(() => Write(writer, boundary == "body-limit" ? new byte[] { 3, 4, 5 } : new byte[] { 3 }, form)));
            await entered.Task.WaitAsync(Limit);
            independent = Task.Factory.StartNew<Exception?>(() =>
            {
                writer.Seal();
                return Record.Exception(writer.ThrowIfRejected);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.False(ownsMonitor, "rejection observer owns the request writer monitor");
            var poison = await independent.WaitAsync(Limit);
            Assert.False(rejected.IsCompleted);
            Assert.Equal(new byte[] { 1, 2 }, buffer.ToArray());
            Assert.Equal(boundary == "capacity-growth" ? 8 : 2, budget.ReservedBytes);
            release.Set();
            var failure = await rejected.WaitAsync(Limit);
            Assert.Same(poison, failure);
            if (boundary == "body-limit")
            {
                var limit = Assert.IsType<OpenAIRequestBodyLimitExceededException>(failure);
                Assert.Equal(4, limit.MaximumBytes);
                Assert.Equal(5, limit.ObservedBytes);
            }
            else
            {
                var admission = Assert.IsType<OpenAIRequestBufferAdmissionRejectedException>(failure);
                Assert.Equal(OpenAIRequestBufferAdmissionFailure.CapacityGrowth, admission.Failure);
                Assert.Equal(4, admission.RequestedBytes);
                Assert.Equal(8, admission.CapacityBytes);
            }
            Assert.Same(failure, Record.Exception(() => Write(writer, [9], form)));
            Assert.Equal(1, count);
            var tag = Assert.Single(observedTags);
            Assert.Equal(boundary == "body-limit" ? "detection" : "reason", tag.Key);
            Assert.Equal(boundary == "body-limit" ? "buffered-copy" : "capacity-growth", tag.Value);
            Assert.False(callbackTimedOut);
            blocker?.Dispose();
            lease.Dispose();
            Assert.Equal(0, budget.ReservedBytes);
            using var recovered = await budget.AcquireAsync(8, CancellationToken.None);
            Assert.Equal(8, recovered.ReservedBytes);
        }
        finally
        {
            release.Set();
            if (rejected is not null) _ = await rejected.WaitAsync(Limit);
            if (independent is not null) _ = await independent.WaitAsync(Limit);
        }
    }

    private static void Write(Stream stream, byte[] bytes, string form)
    {
        switch (form)
        {
            case "array": stream.Write(bytes, 0, bytes.Length); break;
            case "span": stream.Write(bytes.AsSpan()); break;
            case "array-async": stream.WriteAsync(bytes, 0, bytes.Length, CancellationToken.None).GetAwaiter().GetResult(); break;
            case "memory-async": stream.WriteAsync(bytes.AsMemory(), CancellationToken.None).GetAwaiter().GetResult(); break;
            default: throw new ArgumentOutOfRangeException(nameof(form));
        }
    }

    private sealed class GrowthFixture : IAsyncDisposable
    {
        private readonly string _form, _mode;
        private readonly MeterListener _listener = new();
        private readonly CancellationTokenSource _headCancellation = new();
        private readonly ManualResetEventSlim _factoryRelease = new();
        private readonly TaskCompletionSource _factoryEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<OpenAIRequestBufferLease>? _head;
        private Stream? _writer;
        public OpenAIRequestBufferBudget Budget { get; }
        public HttpMessageInvoker Invoker { get; }
        public HttpRequestMessage Request { get; }
        public Exception? ReentrantError { get; private set; }
        public int CallbackCount { get; private set; }
        public int DispatchCount { get; private set; }
        public byte[]? DispatchedBody { get; private set; }
        public long ReservedAtDispatch { get; private set; }
        public bool FactoryTimedOut { get; private set; }

        public GrowthFixture(string form, string mode, bool observerThrows)
        {
            _form = form;
            _mode = mode;
            Budget = new OpenAIRequestBufferBudget(8, 2, TimeSpan.FromSeconds(60), _ =>
            {
                _factoryEntered.TrySetResult();
                if (!_factoryRelease.Wait(Limit)) FactoryTimedOut = true;
                return new CancellationTokenSource();
            });
            Request = new HttpRequestMessage(HttpMethod.Post, "https://provider.invalid/chat") { Content = new Source(this) };
            Invoker = new HttpMessageInvoker(new OpenAIRequestBodyLimitHandler(new Transport(this), 4, Budget));
            _listener.InstrumentPublished = (instrument, target) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == AgentDiagnostics.OpenAIRequestBufferAdmissionWaitMetricName)
                    target.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key != "outcome" || !Equals(tag.Value, "cancelled")) continue;
                    CallbackCount++;
                    if (_mode != "inspect") ReentrantError = Record.Exception(() => Write(_writer!, [9], _form));
                    if (observerThrows) throw new InvalidOperationException("observer sentinel");
                }
            });
            _listener.Start();
        }

        private sealed class Source(GrowthFixture owner) : HttpContent
        {
            protected override bool TryComputeLength(out long length) { length = 2; return true; }
            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                owner._writer = stream;
                Write(stream, [1, 2], owner._form);
                // The normal registration factory seam pauses before installing caller cancellation.
                // Retiring this cancelled oversized head during array growth emits a real synchronous metric.
                owner._head = Task.Run(async () => await owner.Budget.AcquireAsync(8, owner._headCancellation.Token));
                await owner._factoryEntered.Task.WaitAsync(Limit);
                owner._headCancellation.Cancel();
                Write(stream, owner._mode == "append" ? new byte[] { 3 } : new byte[] { 3, 4 }, owner._form);
            }
        }

        private sealed class Transport(GrowthFixture owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                owner.DispatchCount++;
                owner.ReservedAtDispatch = owner.Budget.ReservedBytes;
                owner.DispatchedBody = await request.Content!.ReadAsByteArrayAsync(token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _factoryRelease.Set();
            if (_head is not null)
            {
                var error = await Record.ExceptionAsync(async () =>
                {
                    using var unexpected = await _head.WaitAsync(Limit);
                });
                Assert.Equal(_headCancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            }
            Request.Dispose();
            Invoker.Dispose();
            _listener.Dispose();
            _headCancellation.Dispose();
            _factoryRelease.Dispose();
        }
    }
}
