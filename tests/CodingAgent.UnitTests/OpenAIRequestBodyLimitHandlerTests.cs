using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class OpenAIRequestBodyLimitHandlerTests
{
    [Fact]
    public async Task ContentLengthAboveLimit_IsRejectedBeforeSerializationOrInnerDispatch()
    {
        var content = new TrackingRequestContent(new byte[9], declaredLength: 9);
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: 8);
        using var request = CreateRequest(content);

        var exception = await Assert.ThrowsAsync<OpenAIRequestBodyLimitExceededException>(() =>
            invoker.SendAsync(request, CancellationToken.None));

        Assert.Equal(8, exception.MaximumBytes);
        Assert.Equal(9, exception.ObservedBytes);
        Assert.False(content.SerializeStarted);
        Assert.True(content.Disposed);
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public async Task ContentLengthAboveLimit_DisposeFailureDoesNotMaskPreDispatchDecision()
    {
        var content = new TrackingRequestContent(
            new byte[9],
            declaredLength: 9,
            throwOnDispose: true);
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: 8);
        var request = CreateRequest(content);

        var exception = await Assert.ThrowsAsync<OpenAIRequestBodyLimitExceededException>(() =>
            invoker.SendAsync(request, CancellationToken.None));

        Assert.Equal(8, exception.MaximumBytes);
        Assert.Equal(9, exception.ObservedBytes);
        Assert.True(content.Disposed);
        Assert.Equal(0, inner.CallCount);
        request.Content = null;
        request.Dispose();
    }

    [Fact]
    public async Task ExactKnownLength_IsBufferedWithExactLengthAndPreservesSafeHeaders()
    {
        var payload = "12345678"u8.ToArray();
        var content = new TrackingRequestContent(payload, declaredLength: payload.Length);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add("identity");
        content.Headers.TryAddWithoutValidation("X-Body-Contract", "body-1");
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: payload.Length);
        using var request = CreateRequest(content);
        request.Headers.TryAddWithoutValidation("X-Request-Contract", "request-1");
        request.Headers.TransferEncodingChunked = true;

        using var response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(1, inner.CallCount);
        Assert.Equal(payload, inner.Body);
        Assert.Equal(payload.LongLength, inner.ContentLength);
        Assert.Empty(inner.TransferEncodings);
        Assert.Equal("application/json", inner.ContentType);
        Assert.Equal("identity", Assert.Single(inner.ContentEncodings));
        Assert.Equal("body-1", Assert.Single(inner.BodyContractHeaders));
        Assert.Equal("request-1", Assert.Single(inner.RequestContractHeaders));
        Assert.True(content.SerializeStarted);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task ExactUnknownLength_IsBufferedAndDispatchedOnce()
    {
        var payload = "12345678"u8.ToArray();
        var content = new TrackingRequestContent(payload, declaredLength: null);
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: payload.Length);
        using var request = CreateRequest(content);

        using var response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(1, inner.CallCount);
        Assert.Equal(payload, inner.Body);
        Assert.Equal(payload.LongLength, inner.ContentLength);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task DetachedWriteAfterSerialization_IsRejectedAndCannotMutateReplacementBody()
    {
        var payload = "initial"u8.ToArray();
        var content = new DetachedWriteRequestContent(payload, "late"u8.ToArray());
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: 32);
        using var request = CreateRequest(content);

        using var response = await invoker.SendAsync(request, CancellationToken.None);
        content.ReleaseDetachedWrite();
        var detachedFailure = await content.DetachedWriteFailure.WaitAsync(TimeSpan.FromSeconds(5));

        var exception = Assert.IsType<InvalidOperationException>(detachedFailure);
        Assert.Contains("sealed", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(payload, inner.Body);
        Assert.Equal(payload.LongLength, inner.ContentLength);
        Assert.True(content.Disposed);
        Assert.Equal(1, inner.CallCount);
    }

    [Fact]
    public async Task UnknownLengthAboveLimit_IsRejectedBeforeInnerDispatch()
    {
        var content = new TrackingRequestContent(new byte[9], declaredLength: null);
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: 8);
        using var request = CreateRequest(content);

        var exception = await Assert.ThrowsAsync<OpenAIRequestBodyLimitExceededException>(() =>
            invoker.SendAsync(request, CancellationToken.None));

        Assert.Equal(8, exception.MaximumBytes);
        Assert.Equal(9, exception.ObservedBytes);
        Assert.True(content.SerializeStarted);
        Assert.True(content.Disposed);
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public async Task UnderreportedContentLength_CannotBypassBufferedLimit()
    {
        var content = new TrackingRequestContent(new byte[9], declaredLength: 1);
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: 8);
        using var request = CreateRequest(content);

        var exception = await Assert.ThrowsAsync<OpenAIRequestBodyLimitExceededException>(() =>
            invoker.SendAsync(request, CancellationToken.None));

        Assert.Equal(8, exception.MaximumBytes);
        Assert.Equal(9, exception.ObservedBytes);
        Assert.True(content.Disposed);
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public async Task ContentCannotCatchOverflowAndDispatchTruncatedBody()
    {
        var content = new TrackingRequestContent(
            new byte[9],
            declaredLength: null,
            catchLimitException: true);
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: 8);
        using var request = CreateRequest(content);

        var exception = await Assert.ThrowsAsync<OpenAIRequestBodyLimitExceededException>(() =>
            invoker.SendAsync(request, CancellationToken.None));

        Assert.Equal(8, exception.MaximumBytes);
        Assert.Equal(9, exception.ObservedBytes);
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public async Task SerializationFailure_DisposesSourceAndNeverInvokesInnerHandler()
    {
        var content = new TrackingRequestContent(
            new byte[1],
            declaredLength: null,
            throwOnSerialize: true);
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: 8);
        using var request = CreateRequest(content);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            invoker.SendAsync(request, CancellationToken.None));

        Assert.True(content.Disposed);
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public async Task CancellationDuringSerialization_DisposesSourceAndNeverInvokesInnerHandler()
    {
        using var cancellation = new CancellationTokenSource();
        var content = new TrackingRequestContent(
            new byte[1],
            declaredLength: null,
            cancelBeforeWrite: cancellation.Cancel);
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: 8);
        using var request = CreateRequest(content);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            invoker.SendAsync(request, cancellation.Token));

        Assert.True(content.Disposed);
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public async Task PreCancelledToken_DisposesSourceWithoutSerializationOrInnerDispatch()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var content = new TrackingRequestContent(
            new byte[1],
            declaredLength: null,
            throwOnDispose: true);
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: 8);
        var request = CreateRequest(content);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            invoker.SendAsync(request, cancellation.Token));

        Assert.False(content.SerializeStarted);
        Assert.True(content.Disposed);
        Assert.Equal(0, inner.CallCount);
        request.Content = null;
        request.Dispose();
    }

    [Fact]
    public async Task Rejections_EmitOneLowCardinalityMetricPerRequest()
    {
        var measurements = new ConcurrentQueue<RequestBodyLimitMeasurement>();
        using var listener = ListenForRejections(measurements);

        var declaredInner = new CapturingHandler();
        using (var invoker = CreateInvoker(declaredInner, maximumBytes: 8))
        using (var request = CreateRequest(new TrackingRequestContent(new byte[9], declaredLength: 9)))
        {
            await Assert.ThrowsAsync<OpenAIRequestBodyLimitExceededException>(() =>
                invoker.SendAsync(request, CancellationToken.None));
        }

        var bufferedInner = new CapturingHandler();
        using (var invoker = CreateInvoker(bufferedInner, maximumBytes: 8))
        using (var request = CreateRequest(new TrackingRequestContent(
                   new byte[9],
                   declaredLength: null,
                   catchLimitException: true,
                   repeatCaughtLimitWrite: true)))
        {
            await Assert.ThrowsAsync<OpenAIRequestBodyLimitExceededException>(() =>
                invoker.SendAsync(request, CancellationToken.None));
        }

        Assert.Collection(
            measurements,
            measurement =>
            {
                Assert.Equal(1, measurement.Value);
                Assert.Equal(OpenAIRequestBodyLimitTelemetry.ContentLengthDetection, measurement.Detection);
                Assert.Equal(1, measurement.TagCount);
            },
            measurement =>
            {
                Assert.Equal(1, measurement.Value);
                Assert.Equal(OpenAIRequestBodyLimitTelemetry.BufferedCopyDetection, measurement.Detection);
                Assert.Equal(1, measurement.TagCount);
            });
        Assert.Equal(0, declaredInner.CallCount);
        Assert.Equal(0, bufferedInner.CallCount);
    }

    [Fact]
    public async Task HostileMeterListener_DoesNotChangeBufferedRejectionOrCleanup()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.OpenAIRequestBodyLimitRejectionMetricName,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated hostile metric listener"));
        listener.Start();

        var content = new TrackingRequestContent(new byte[9], declaredLength: null);
        var inner = new CapturingHandler();
        using var invoker = CreateInvoker(inner, maximumBytes: 8);
        using var request = CreateRequest(content);

        var exception = await Assert.ThrowsAsync<OpenAIRequestBodyLimitExceededException>(() =>
            invoker.SendAsync(request, CancellationToken.None));

        Assert.Equal(8, exception.MaximumBytes);
        Assert.Equal(9, exception.ObservedBytes);
        Assert.True(content.Disposed);
        Assert.Equal(0, inner.CallCount);
    }

    private static HttpMessageInvoker CreateInvoker(HttpMessageHandler innerHandler, int maximumBytes) =>
        new(
            new OpenAIRequestBodyLimitHandler(innerHandler, maximumBytes),
            disposeHandler: true);

    private static HttpRequestMessage CreateRequest(HttpContent content) =>
        new(HttpMethod.Post, "https://provider.example/v1/chat/completions")
        {
            Content = content
        };

    private static MeterListener ListenForRejections(
        ConcurrentQueue<RequestBodyLimitMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.OpenAIRequestBodyLimitRejectionMetricName,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            string? detection = null;
            foreach (var tag in tags)
            {
                if (string.Equals(
                        tag.Key,
                        OpenAIRequestBodyLimitTelemetry.DetectionTagName,
                        StringComparison.Ordinal))
                {
                    detection = tag.Value as string;
                }
            }

            measurements.Enqueue(new RequestBodyLimitMeasurement(value, detection, tags.Length));
        });
        listener.Start();
        return listener;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);
        public byte[]? Body { get; private set; }
        public long? ContentLength { get; private set; }
        public string? ContentType { get; private set; }
        public IReadOnlyList<string> ContentEncodings { get; private set; } = [];
        public IReadOnlyList<string> BodyContractHeaders { get; private set; } = [];
        public IReadOnlyList<string> RequestContractHeaders { get; private set; } = [];
        public IReadOnlyList<TransferCodingHeaderValue> TransferEncodings { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            Assert.NotNull(request.Content);
            Body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            ContentLength = request.Content.Headers.ContentLength;
            ContentType = request.Content.Headers.ContentType?.MediaType;
            ContentEncodings = request.Content.Headers.ContentEncoding.ToArray();
            BodyContractHeaders = request.Content.Headers.TryGetValues("X-Body-Contract", out var bodyHeaders)
                ? bodyHeaders.ToArray()
                : [];
            RequestContractHeaders = request.Headers.TryGetValues("X-Request-Contract", out var requestHeaders)
                ? requestHeaders.ToArray()
                : [];
            TransferEncodings = request.Headers.TransferEncoding.ToArray();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        }
    }

    private sealed class DetachedWriteRequestContent : HttpContent
    {
        private readonly byte[] _initialPayload;
        private readonly byte[] _detachedPayload;
        private readonly TaskCompletionSource _releaseDetachedWrite =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception?> _detachedWriteFailure =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DetachedWriteRequestContent(byte[] initialPayload, byte[] detachedPayload)
        {
            _initialPayload = initialPayload;
            _detachedPayload = detachedPayload;
        }

        public Task<Exception?> DetachedWriteFailure => _detachedWriteFailure.Task;
        public bool Disposed { get; private set; }

        public void ReleaseDetachedWrite() => _releaseDetachedWrite.TrySetResult();

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            await stream.WriteAsync(_initialPayload, cancellationToken);
            _ = RunDetachedWriteAsync(stream);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Disposed = true;
            base.Dispose(disposing);
        }

        private async Task RunDetachedWriteAsync(Stream stream)
        {
            await _releaseDetachedWrite.Task;
            try
            {
                await stream.WriteAsync(_detachedPayload, CancellationToken.None);
                _detachedWriteFailure.TrySetResult(null);
            }
            catch (Exception exception)
            {
                _detachedWriteFailure.TrySetResult(exception);
            }
        }
    }

    private sealed class TrackingRequestContent : HttpContent
    {
        private readonly byte[] _payload;
        private readonly long? _declaredLength;
        private readonly bool _throwOnSerialize;
        private readonly bool _throwOnDispose;
        private readonly bool _catchLimitException;
        private readonly bool _repeatCaughtLimitWrite;
        private readonly Action? _cancelBeforeWrite;

        public TrackingRequestContent(
            byte[] payload,
            long? declaredLength,
            bool throwOnSerialize = false,
            bool throwOnDispose = false,
            bool catchLimitException = false,
            bool repeatCaughtLimitWrite = false,
            Action? cancelBeforeWrite = null)
        {
            _payload = payload;
            _declaredLength = declaredLength;
            _throwOnSerialize = throwOnSerialize;
            _throwOnDispose = throwOnDispose;
            _catchLimitException = catchLimitException;
            _repeatCaughtLimitWrite = repeatCaughtLimitWrite;
            _cancelBeforeWrite = cancelBeforeWrite;
            if (declaredLength is not null)
                Headers.ContentLength = declaredLength.Value;
        }

        public bool SerializeStarted { get; private set; }
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            SerializeStarted = true;
            if (_throwOnSerialize)
                throw new InvalidDataException("simulated request serialization failure");

            _cancelBeforeWrite?.Invoke();
            if (!_catchLimitException)
            {
                await stream.WriteAsync(_payload, cancellationToken);
                return;
            }

            try
            {
                await stream.WriteAsync(_payload, cancellationToken);
            }
            catch (OpenAIRequestBodyLimitExceededException)
            {
                if (_repeatCaughtLimitWrite)
                {
                    try
                    {
                        await stream.WriteAsync(_payload, cancellationToken);
                    }
                    catch (OpenAIRequestBodyLimitExceededException)
                    {
                    }
                }
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _declaredLength ?? 0;
            return _declaredLength is not null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposed = true;
                if (_throwOnDispose)
                    throw new InvalidOperationException("simulated request content dispose failure");
            }

            base.Dispose(disposing);
        }
    }

    private sealed record RequestBodyLimitMeasurement(long Value, string? Detection, int TagCount);
}
