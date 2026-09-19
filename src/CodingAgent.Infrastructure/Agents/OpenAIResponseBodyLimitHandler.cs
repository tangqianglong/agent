using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using CodingAgent.Application.Observability;

namespace CodingAgent.Infrastructure.Agents;

internal sealed class OpenAIResponseBodyLimitExceededException : HttpRequestException
{
    public OpenAIResponseBodyLimitExceededException(long maximumBytes, long observedBytes)
        : base(
            $"OpenAI-compatible provider response body exceeded the frozen {maximumBytes} byte limit " +
            $"(observed at least {observedBytes} bytes).")
    {
        MaximumBytes = maximumBytes;
        ObservedBytes = observedBytes;
    }

    public long MaximumBytes { get; }
    public long ObservedBytes { get; }
}

/// <summary>
/// Enforces a hard byte limit before an OpenAI-compatible response body can be buffered by the SDK.
/// Content-Length is rejected immediately and unknown/chunked lengths are bounded while copied.
/// </summary>
internal sealed class OpenAIResponseBodyLimitHandler : DelegatingHandler
{
    private const int DefaultMaximumWaiters = 64;
    private static readonly TimeSpan DefaultAdmissionTimeout = TimeSpan.FromSeconds(5);
    private readonly OpenAIResponseBufferBudget _responseBufferBudget;

    public OpenAIResponseBodyLimitHandler(HttpMessageHandler innerHandler, int maximumResponseBodyBytes)
        : this(
            innerHandler,
            maximumResponseBodyBytes,
            new OpenAIResponseBufferBudget(
                checked((long)maximumResponseBodyBytes * 4),
                DefaultMaximumWaiters,
                DefaultAdmissionTimeout))
    {
    }

    internal OpenAIResponseBodyLimitHandler(
        HttpMessageHandler innerHandler,
        int maximumResponseBodyBytes,
        OpenAIResponseBufferBudget responseBufferBudget)
        : base(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)))
    {
        if (maximumResponseBodyBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumResponseBodyBytes));
        ArgumentNullException.ThrowIfNull(responseBufferBudget);
        if (responseBufferBudget.CapacityBytes < maximumResponseBodyBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(responseBufferBudget),
                responseBufferBudget.CapacityBytes,
                "The process response buffer budget must admit one full maximum-sized response body.");
        }

        MaximumResponseBodyBytes = maximumResponseBodyBytes;
        _responseBufferBudget = responseBufferBudget;
    }

    public int MaximumResponseBodyBytes { get; }
    public long MaximumBufferedResponseBytes => _responseBufferBudget.CapacityBytes;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        OpenAIResponseBufferLease? bufferLease = null;
        try
        {
            // Reading Content-Length may invoke provider content code. Own the received response
            // through header evaluation too, until a fully wrapped response transfers to the caller.
            var content = response.Content;
            if (content.Headers.ContentLength is long declaredLength &&
                declaredLength > MaximumResponseBodyBytes)
            {
                var exception = new OpenAIResponseBodyLimitExceededException(
                    MaximumResponseBodyBytes,
                    declaredLength);
                OpenAIResponseBodyLimitTelemetry.RecordContentLengthRejection();
                throw exception;
            }

            // Content-Length is not trusted. Reserve the full per-response limit so missing or
            // understated lengths cannot bypass the process-wide buffering budget.
            bufferLease = await _responseBufferBudget.AcquireAsync(
                MaximumResponseBodyBytes,
                cancellationToken).ConfigureAwait(false);
            // Admission may finish synchronous observers or registration cleanup after its own
            // token check. Re-observe cancellation before transferring the received response.
            cancellationToken.ThrowIfCancellationRequested();
            response.Content = new OpenAIResponseBodyLimitContent(
                content,
                MaximumResponseBodyBytes,
                bufferLease);
            bufferLease = null;
            return response;
        }
        catch
        {
            OpenAIResponseBodyLimitResourceCleanup.TryDispose(bufferLease);
            OpenAIResponseBodyLimitResourceCleanup.TryDispose(response);
            throw;
        }
    }
}

internal sealed class OpenAIResponseBodyLimitContent : HttpContent
{
    private const int CopyBufferBytes = 64 * 1024;
    private readonly HttpContent _innerContent;
    private readonly ArrayPool<byte> _copyBufferPool;
    private readonly int _maximumResponseBodyBytes;
    private OpenAIResponseBufferLease? _bufferLease;
    private readonly object _lifetimeSync = new();
    private bool _readFailed;
    private bool _copyActive;
    private bool _disposeRequested;
    private bool _disposeCompleted;
    private int _rejectionRecorded;

    public OpenAIResponseBodyLimitContent(
        HttpContent innerContent,
        int maximumResponseBodyBytes,
        OpenAIResponseBufferLease? bufferLease = null)
        : this(innerContent, maximumResponseBodyBytes, bufferLease, ArrayPool<byte>.Shared)
    {
    }

    internal OpenAIResponseBodyLimitContent(
        HttpContent innerContent,
        int maximumResponseBodyBytes,
        OpenAIResponseBufferLease? bufferLease,
        ArrayPool<byte> copyBufferPool)
    {
        ArgumentNullException.ThrowIfNull(innerContent);
        ArgumentNullException.ThrowIfNull(copyBufferPool);
        if (maximumResponseBodyBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumResponseBodyBytes));

        _innerContent = innerContent;
        _copyBufferPool = copyBufferPool;
        _maximumResponseBodyBytes = maximumResponseBodyBytes;
        _bufferLease = bufferLease;
        foreach (var header in innerContent.Headers)
            Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override Stream CreateContentReadStream(CancellationToken cancellationToken) =>
        CreateContentReadStreamAsync(cancellationToken).GetAwaiter().GetResult();

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        CreateContentReadStreamAsync(CancellationToken.None);

    protected override async Task<Stream> CreateContentReadStreamAsync(
        CancellationToken cancellationToken)
    {
        var initialCapacity = Headers.ContentLength is long declaredLength
            ? checked((int)Math.Min(declaredLength, _maximumResponseBodyBytes))
            : 0;
        var buffer = initialCapacity > 0 ? new MemoryStream(initialCapacity) : new MemoryStream();
        try
        {
            await SerializeToStreamAsync(buffer, context: null, cancellationToken).ConfigureAwait(false);
            buffer.Position = 0;
            return new OpenAIResponseBodyLimitReadStream(buffer, this);
        }
        catch
        {
            OpenAIResponseBodyLimitReadStream.ClearAndDispose(buffer);
            throw;
        }
    }

    protected override async Task SerializeToStreamAsync(
        Stream stream,
        TransportContext? context,
        CancellationToken cancellationToken)
    {
        BeginCopy();
        Stream? source = null;
        byte[]? buffer = null;
        try
        {
            try
            {
                // Forwarding a token is not proof that an external operation observed it.
                cancellationToken.ThrowIfCancellationRequested();
                source = await _innerContent.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                ThrowIfDisposalRequested();
                cancellationToken.ThrowIfCancellationRequested();
                buffer = _copyBufferPool.Rent(CopyBufferBytes);
                long observedBytes = 0;
                while (true)
                {
                    ThrowIfDisposalRequested();
                    cancellationToken.ThrowIfCancellationRequested();
                    var remainingWithProbe = _maximumResponseBodyBytes - observedBytes + 1;
                    var requestedBytes = (int)Math.Min(buffer.Length, remainingWithProbe);
                    var read = await source.ReadAsync(
                        buffer.AsMemory(0, requestedBytes),
                        cancellationToken).ConfigureAwait(false);
                    ThrowIfDisposalRequested();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (read == 0)
                        break;

                    observedBytes += read;
                    if (observedBytes > _maximumResponseBodyBytes)
                    {
                        RecordBoundedCopyRejectionOnce();
                        throw new OpenAIResponseBodyLimitExceededException(
                            _maximumResponseBodyBytes,
                            observedBytes);
                    }

                    await stream.WriteAsync(
                        buffer.AsMemory(0, read),
                        cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                if (buffer is not null)
                {
                    // Erase the entire rental before ownership transfers, even if the pool discards it.
                    CryptographicOperations.ZeroMemory(buffer);
                    _copyBufferPool.Return(buffer);
                }
            }
            // Pool return can block too. Do not publish success until cleanup has settled,
            // and do not release byte ownership merely because cancellation was requested.
            cancellationToken.ThrowIfCancellationRequested();
            // EOF does not settle the copy: disposal can win while the pooled rental is returned.
            // Reject that late success through the same terminal cleanup path, after cancellation.
            ThrowIfDisposalRequested();
        }
        catch
        {
            lock (_lifetimeSync)
                _readFailed = true;
            // A source may materialize after HttpContent.Dispose has already inspected its pending task.
            OpenAIResponseBodyLimitResourceCleanup.TryDispose(source);
            OpenAIResponseBodyLimitResourceCleanup.TryDispose(_innerContent);
            throw;
        }
        finally
        {
            OpenAIResponseBufferLease? lease;
            lock (_lifetimeSync)
            {
                _copyActive = false;
                lease = DetachSettledLease();
            }
            OpenAIResponseBodyLimitResourceCleanup.TryDispose(lease);
        }
    }

    private void BeginCopy()
    {
        lock (_lifetimeSync)
        {
            if (_readFailed || _disposeRequested)
                throw new ObjectDisposedException(nameof(OpenAIResponseBodyLimitContent));
            if (_copyActive)
                throw new InvalidOperationException("This response content is already being serialized.");
            _copyActive = true;
        }
    }

    private void ThrowIfDisposalRequested()
    {
        lock (_lifetimeSync)
        {
            if (_disposeRequested)
                throw new ObjectDisposedException(nameof(OpenAIResponseBodyLimitContent));
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        if (_innerContent.Headers.ContentLength is long contentLength)
        {
            length = contentLength;
            return true;
        }

        length = 0;
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(false);
            return;
        }

        lock (_lifetimeSync)
        {
            if (_disposeRequested)
                return;
            _disposeRequested = true;
        }

        try
        {
            _innerContent.Dispose();
        }
        finally
        {
            try
            {
                base.Dispose(true);
            }
            finally
            {
                OpenAIResponseBufferLease? lease;
                lock (_lifetimeSync)
                {
                    // Only this owning Dispose call may declare its external cleanup settled.
                    _disposeCompleted = true;
                    lease = DetachSettledLease();
                }
                OpenAIResponseBodyLimitResourceCleanup.TryDispose(lease);
            }
        }
    }

    // Caller holds _lifetimeSync. No external operation or lease disposal runs under this lock.
    private OpenAIResponseBufferLease? DetachSettledLease()
    {
        if (_copyActive || (!_readFailed && !_disposeRequested) || (_disposeRequested && !_disposeCompleted))
            return null;
        var lease = _bufferLease;
        _bufferLease = null;
        return lease;
    }

    private void RecordBoundedCopyRejectionOnce()
    {
        if (Interlocked.Exchange(ref _rejectionRecorded, 1) == 0)
            OpenAIResponseBodyLimitTelemetry.RecordBoundedCopyRejection();
    }
}

internal sealed class OpenAIResponseBodyLimitReadStream : Stream
{
    private readonly MemoryStream _buffer;
    private readonly OpenAIResponseBodyLimitContent _owner;
    private int _disposed;

    public OpenAIResponseBodyLimitReadStream(
        MemoryStream buffer,
        OpenAIResponseBodyLimitContent owner)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(owner);
        _buffer = buffer;
        _owner = owner;
    }

    public override bool CanRead => _buffer.CanRead;
    public override bool CanSeek => _buffer.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _buffer.Length;
    public override long Position
    {
        get => _buffer.Position;
        set => _buffer.Position = value;
    }

    public override void Flush() => _buffer.Flush();
    public override int Read(byte[] buffer, int offset, int count) =>
        _buffer.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => _buffer.Read(buffer);
    public override int ReadByte() => _buffer.ReadByte();
    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) =>
        _buffer.ReadAsync(buffer, offset, count, cancellationToken);
    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default) =>
        _buffer.ReadAsync(buffer, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => _buffer.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!disposing || Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            base.Dispose(disposing);
            return;
        }

        try
        {
            ClearAndDispose(_buffer);
        }
        finally
        {
            try
            {
                // EOF alone does not release process-wide capacity. The SDK/raw-response owner must
                // dispose this stream after typed materialization, which then settles content ownership.
                _owner.Dispose();
            }
            finally
            {
                base.Dispose(true);
            }
        }
    }

    internal static void ClearAndDispose(MemoryStream buffer)
    {
        try
        {
            if (buffer.TryGetBuffer(out var segment) && segment.Array is not null)
                CryptographicOperations.ZeroMemory(segment.Array);
        }
        finally
        {
            buffer.Dispose();
        }
    }
}

internal static class OpenAIResponseBodyLimitTelemetry
{
    public const string DetectionTagName = "detection";
    public const string ContentLengthDetection = "content-length";
    public const string BoundedCopyDetection = "bounded-copy";

    public static void RecordContentLengthRejection() => RecordRejection(ContentLengthDetection);

    public static void RecordBoundedCopyRejection() => RecordRejection(BoundedCopyDetection);

    private static void RecordRejection(string detection)
    {
        try
        {
            AgentDiagnostics.OpenAIResponseBodyLimitRejections.Add(
                1,
                new KeyValuePair<string, object?>(DetectionTagName, detection));
        }
        catch
        {
            // A hostile in-process telemetry observer must never change transport rejection semantics.
        }
    }
}

internal static class OpenAIResponseBodyLimitResourceCleanup
{
    public static void TryDispose(IDisposable? disposable)
    {
        if (disposable is null)
            return;

        try
        {
            disposable.Dispose();
        }
        catch
        {
            // Cleanup is best effort and must not mask the original transport failure.
        }
    }
}
