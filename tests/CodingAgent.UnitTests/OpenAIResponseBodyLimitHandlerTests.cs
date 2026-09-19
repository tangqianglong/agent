using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class OpenAIResponseBodyLimitHandlerTests
{
    [Fact]
    public async Task ContentLengthAboveLimit_IsRejectedBeforeBodyReadAndDisposed()
    {
        var content = new TrackingContent(new byte[9], declaredLength: 9);
        using var client = CreateClient(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content
        }, maximumBytes: 8);

        var exception = await Assert.ThrowsAsync<OpenAIResponseBodyLimitExceededException>(() =>
            client.GetAsync("https://provider.example/v1/chat/completions", HttpCompletionOption.ResponseHeadersRead));

        Assert.Equal(8, exception.MaximumBytes);
        Assert.Equal(9, exception.ObservedBytes);
        Assert.False(content.SerializeStarted);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task ContentLengthAboveLimit_DisposeFailureDoesNotMaskLimitDecision()
    {
        var content = new TrackingContent(new byte[9], declaredLength: 9, throwOnDispose: true);
        using var client = CreateClient(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content
        }, maximumBytes: 8);

        var exception = await Assert.ThrowsAsync<OpenAIResponseBodyLimitExceededException>(() =>
            client.GetAsync("https://provider.example/v1/chat/completions", HttpCompletionOption.ResponseHeadersRead));

        Assert.Equal(8, exception.MaximumBytes);
        Assert.Equal(9, exception.ObservedBytes);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task UnknownLengthAboveLimit_IsRejectedAndSourceIsDisposedImmediately()
    {
        var source = new NonSeekableReadStream(new byte[9]);
        var content = new StreamContent(source);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var client = CreateClient(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content
        }, maximumBytes: 8);
        using var response = await client.GetAsync(
            "https://provider.example/v1/chat/completions",
            HttpCompletionOption.ResponseHeadersRead);

        var exception = await Assert.ThrowsAsync<OpenAIResponseBodyLimitExceededException>(() =>
            response.Content.ReadAsByteArrayAsync());

        Assert.Equal(8, exception.MaximumBytes);
        Assert.Equal(9, exception.ObservedBytes);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task UnknownLengthReadFailure_DisposesSourceImmediately()
    {
        var source = new ThrowingReadStream();
        using var client = CreateClient(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(source)
        }, maximumBytes: 8);
        using var response = await client.GetAsync(
            "https://provider.example/v1/chat/completions",
            HttpCompletionOption.ResponseHeadersRead);

        await Assert.ThrowsAsync<InvalidDataException>(() => response.Content.ReadAsByteArrayAsync());

        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task ExactUnknownLength_PreservesPayloadAndContentHeaders()
    {
        var payload = "12345678"u8.ToArray();
        var content = new StreamContent(new NonSeekableReadStream(payload));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        content.Headers.TryAddWithoutValidation("X-Provider-Trace", "trace-1");
        using var client = CreateClient(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content
        }, maximumBytes: payload.Length);
        using var response = await client.GetAsync(
            "https://provider.example/v1/chat/completions",
            HttpCompletionOption.ResponseHeadersRead);

        var observed = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(payload, observed);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("trace-1", Assert.Single(response.Content.Headers.GetValues("X-Provider-Trace")));
    }

    [Fact]
    public async Task Rejections_EmitOneLowCardinalityMetricPerResponse()
    {
        var measurements = new ConcurrentQueue<ResponseBodyLimitMeasurement>();
        using var listener = ListenForRejections(measurements);
        using (var client = CreateClient(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new TrackingContent(new byte[9], declaredLength: 9)
        }, maximumBytes: 8))
        {
            await Assert.ThrowsAsync<OpenAIResponseBodyLimitExceededException>(() =>
                client.GetAsync("https://provider.example/v1/chat/completions", HttpCompletionOption.ResponseHeadersRead));
        }

        var source = new NonSeekableReadStream(new byte[9]);
        using var boundedContent = new OpenAIResponseBodyLimitContent(new StreamContent(source), maximumResponseBodyBytes: 8);
        await Assert.ThrowsAsync<OpenAIResponseBodyLimitExceededException>(() =>
            boundedContent.CopyToAsync(Stream.Null));
        var repeatedRead = await Assert.ThrowsAsync<HttpRequestException>(() =>
            boundedContent.CopyToAsync(Stream.Null));
        Assert.IsType<ObjectDisposedException>(repeatedRead.InnerException);

        Assert.Collection(
            measurements,
            measurement =>
            {
                Assert.Equal(1, measurement.Value);
                Assert.Equal(OpenAIResponseBodyLimitTelemetry.ContentLengthDetection, measurement.Detection);
                Assert.Equal(1, measurement.TagCount);
            },
            measurement =>
            {
                Assert.Equal(1, measurement.Value);
                Assert.Equal(OpenAIResponseBodyLimitTelemetry.BoundedCopyDetection, measurement.Detection);
                Assert.Equal(1, measurement.TagCount);
            });
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task HostileMeterListener_DoesNotChangeBoundedCopyRejectionOrCleanup()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.OpenAIResponseBodyLimitRejectionMetricName,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated hostile metric listener"));
        listener.Start();

        var source = new NonSeekableReadStream(new byte[9]);
        using var client = CreateClient(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(source)
        }, maximumBytes: 8);
        using var response = await client.GetAsync(
            "https://provider.example/v1/chat/completions",
            HttpCompletionOption.ResponseHeadersRead);

        var exception = await Assert.ThrowsAsync<OpenAIResponseBodyLimitExceededException>(() =>
            response.Content.ReadAsByteArrayAsync());

        Assert.Equal(8, exception.MaximumBytes);
        Assert.Equal(9, exception.ObservedBytes);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task BufferedReadStream_EndOfFileRetainsBudgetUntilStreamDisposal()
    {
        const int maximumBytes = 8;
        var payload = "12345678"u8.ToArray();
        var budget = new OpenAIResponseBufferBudget(
            capacityBytes: maximumBytes,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(1));
        using var invoker = new HttpMessageInvoker(
            new OpenAIResponseBodyLimitHandler(
                new StaticResponseHandler(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                }),
                maximumBytes,
                budget));
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://provider.example/v1/chat/completions");
        using var response = await invoker.SendAsync(request, CancellationToken.None);
        using var stream = await response.Content.ReadAsStreamAsync();
        var observed = new byte[payload.Length];

        await stream.ReadExactlyAsync(observed);
        Assert.Equal(-1, stream.ReadByte());
        Assert.Equal(payload, observed);
        Assert.Equal(maximumBytes, budget.ReservedBytes);

        stream.Dispose();

        Assert.Equal(0, budget.ReservedBytes);
    }

    private static HttpClient CreateClient(HttpResponseMessage response, int maximumBytes) =>
        new(
            new OpenAIResponseBodyLimitHandler(
                new StaticResponseHandler(response),
                maximumBytes),
            disposeHandler: true);

    private static MeterListener ListenForRejections(
        ConcurrentQueue<ResponseBodyLimitMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.OpenAIResponseBodyLimitRejectionMetricName,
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
                        OpenAIResponseBodyLimitTelemetry.DetectionTagName,
                        StringComparison.Ordinal))
                {
                    detection = tag.Value as string;
                }
            }

            measurements.Enqueue(new ResponseBodyLimitMeasurement(value, detection, tags.Length));
        });
        listener.Start();
        return listener;
    }

    private sealed class StaticResponseHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(response);
    }

    private sealed class TrackingContent : HttpContent
    {
        private readonly byte[] _payload;
        private readonly bool _throwOnDispose;

        public TrackingContent(byte[] payload, long declaredLength, bool throwOnDispose = false)
        {
            _payload = payload;
            _throwOnDispose = throwOnDispose;
            Headers.ContentLength = declaredLength;
        }

        public bool SerializeStarted { get; private set; }
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            SerializeStarted = true;
            return stream.WriteAsync(_payload).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = Headers.ContentLength ?? _payload.Length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposed = true;
                if (_throwOnDispose)
                    throw new InvalidOperationException("simulated content dispose failure");
            }

            base.Dispose(disposing);
        }
    }

    private sealed class NonSeekableReadStream(byte[] payload) : Stream
    {
        private readonly MemoryStream _inner = new(payload, writable: false);
        private int _disposed;

        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            _inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => _inner.Read(buffer);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Exchange(ref _disposed, 1);
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingReadStream : Stream
    {
        private int _disposed;

        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new InvalidDataException("simulated provider read failure");

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new InvalidDataException("simulated provider read failure"));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Interlocked.Exchange(ref _disposed, 1);
            base.Dispose(disposing);
        }
    }

    private sealed record ResponseBodyLimitMeasurement(long Value, string? Detection, int TagCount);
}
