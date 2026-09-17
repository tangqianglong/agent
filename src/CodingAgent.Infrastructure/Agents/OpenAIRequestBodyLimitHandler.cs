using System.Net;
using System.Security.Cryptography;
using CodingAgent.Application.Observability;

namespace CodingAgent.Infrastructure.Agents;

internal sealed class OpenAIRequestBodyLimitExceededException : HttpRequestException
{
    public OpenAIRequestBodyLimitExceededException(long maximumBytes, long observedBytes)
        : base(
            $"OpenAI-compatible provider request body exceeded the frozen {maximumBytes} byte limit " +
            $"(observed at least {observedBytes} bytes) before network dispatch.")
    {
        MaximumBytes = maximumBytes;
        ObservedBytes = observedBytes;
    }

    public long MaximumBytes { get; }
    public long ObservedBytes { get; }
}

/// <summary>
/// Materializes every OpenAI-compatible request body behind a hard byte limit and a shared process
/// buffer budget before invoking the physical transport. The replacement content has an exact
/// Content-Length, so rejected bodies cannot partially reach the provider even when the source omits
/// or misreports its declared length.
/// </summary>
internal sealed class OpenAIRequestBodyLimitHandler : DelegatingHandler
{
    private const int DefaultInitialBufferBytes = 64 * 1024;
    private const int DefaultMaximumWaiters = 64;
    private static readonly TimeSpan DefaultAdmissionTimeout = TimeSpan.FromSeconds(5);
    private readonly OpenAIRequestBufferBudget _requestBufferBudget;

    public OpenAIRequestBodyLimitHandler(HttpMessageHandler innerHandler, int maximumRequestBodyBytes)
        : this(
            innerHandler,
            maximumRequestBodyBytes,
            new OpenAIRequestBufferBudget(
                checked((long)maximumRequestBodyBytes * 4),
                DefaultMaximumWaiters,
                DefaultAdmissionTimeout))
    {
    }

    internal OpenAIRequestBodyLimitHandler(
        HttpMessageHandler innerHandler,
        int maximumRequestBodyBytes,
        OpenAIRequestBufferBudget requestBufferBudget)
        : base(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)))
    {
        if (maximumRequestBodyBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumRequestBodyBytes));
        ArgumentNullException.ThrowIfNull(requestBufferBudget);
        if (requestBufferBudget.CapacityBytes < maximumRequestBodyBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requestBufferBudget),
                requestBufferBudget.CapacityBytes,
                "The process request buffer budget must admit at least one maximum-sized request body.");
        }

        MaximumRequestBodyBytes = maximumRequestBodyBytes;
        _requestBufferBudget = requestBufferBudget;
    }

    public int MaximumRequestBodyBytes { get; }
    public long MaximumBufferedRequestBytes => _requestBufferBudget.CapacityBytes;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sourceContent = request.Content;
        if (sourceContent is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        OpenAIRequestBufferContent? bufferedContent = null;
        OpenAIRequestBufferContent? sendingContent = null;
        try
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (sourceContent.Headers.ContentLength is long declaredLength &&
                    declaredLength > MaximumRequestBodyBytes)
                {
                    var exception = new OpenAIRequestBodyLimitExceededException(
                        MaximumRequestBodyBytes,
                        declaredLength);
                    OpenAIRequestBodyLimitTelemetry.RecordContentLengthRejection();
                    throw exception;
                }

                bufferedContent = await BufferContentAsync(
                    sourceContent,
                    MaximumRequestBodyBytes,
                    _requestBufferBudget,
                    cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                // Pin before publishing the content or invoking external source cleanup.
                bufferedContent.BeginSend();
                sendingContent = bufferedContent;
                request.Content = bufferedContent;
                bufferedContent = null;
                request.Headers.TransferEncoding.Clear();
            }
            finally
            {
                OpenAIRequestBodyLimitResourceCleanup.TryDispose(bufferedContent);
                OpenAIRequestBodyLimitResourceCleanup.TryDispose(sourceContent);
            }

            // Source cleanup can block, cancel, or dispose the now-published replacement.
            cancellationToken.ThrowIfCancellationRequested();
            sendingContent.ThrowIfDisposalRequested();
            if (!ReferenceEquals(request.Content, sendingContent))
            {
                throw new InvalidOperationException(
                    "The bounded OpenAI request content was replaced before network dispatch.");
            }
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A source cleanup callback or downstream handler can detach the admitted content.
            // The request can no longer dispose it; close only our owned content, never its substitute.
            // Existing send/copy pins still prevent erasure or budget release before physical settlement.
            if (sendingContent is not null && !ReferenceEquals(request.Content, sendingContent))
                OpenAIRequestBodyLimitResourceCleanup.TryDispose(sendingContent);
            // Cancellation is not physical settlement of downstream send or serialization.
            sendingContent?.CompleteSend();
        }
    }

    private static async Task<OpenAIRequestBufferContent> BufferContentAsync(
        HttpContent sourceContent,
        int maximumRequestBodyBytes,
        OpenAIRequestBufferBudget requestBufferBudget,
        CancellationToken cancellationToken)
    {
        var initialCapacity = sourceContent.Headers.ContentLength is long declaredLength
            ? (int)declaredLength
            : Math.Min(DefaultInitialBufferBytes, maximumRequestBodyBytes);
        OpenAIRequestBufferLease? bufferLease = await requestBufferBudget
            .AcquireAsync(initialCapacity, cancellationToken)
            .ConfigureAwait(false);
        MemoryStream? buffer = null;
        OpenAIRequestBodyLimitWriteStream? boundedStream = null;

        try
        {
            buffer = new MemoryStream(initialCapacity);
            boundedStream = new OpenAIRequestBodyLimitWriteStream(
                buffer,
                maximumRequestBodyBytes,
                bufferLease);

            await sourceContent.CopyToAsync(boundedStream, cancellationToken).ConfigureAwait(false);
            boundedStream.Seal();
            boundedStream.ThrowIfRejected();
            cancellationToken.ThrowIfCancellationRequested();

            if (!buffer.TryGetBuffer(out var segment) || segment.Array is null)
                throw new InvalidOperationException("The bounded OpenAI request buffer is not publicly visible.");

            var replacement = new OpenAIRequestBufferContent(
                segment.Array,
                segment.Offset,
                segment.Count,
                bufferLease);
            bufferLease = null;
            try
            {
                foreach (var header in sourceContent.Headers)
                {
                    if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                        replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                replacement.Headers.ContentLength = segment.Count;
                return replacement;
            }
            catch
            {
                OpenAIRequestBodyLimitResourceCleanup.TryDispose(replacement);
                throw;
            }
        }
        finally
        {
            boundedStream?.Seal();
            // A transferred lease makes the replacement content responsible for erasure.
            // Otherwise, sealing has settled all admitted writes before clearing owned storage.
            if (bufferLease is not null && buffer is not null)
                CryptographicOperations.ZeroMemory(buffer.GetBuffer());
            OpenAIRequestBodyLimitResourceCleanup.TryDispose(buffer);
            OpenAIRequestBodyLimitResourceCleanup.TryDispose(bufferLease);
        }
    }
}

internal sealed class OpenAIRequestBodyLimitWriteStream : Stream
{
    private readonly MemoryStream _inner;
    private readonly long _maximumBytes;
    private readonly OpenAIRequestBufferLease _bufferLease;
    private readonly object _sync = new();
    private long _writtenBytes;
    private OpenAIRequestBodyLimitExceededException? _limitException;
    private OpenAIRequestBufferAdmissionRejectedException? _admissionException;
    private bool _sealed;

    public OpenAIRequestBodyLimitWriteStream(
        MemoryStream inner,
        long maximumBytes,
        OpenAIRequestBufferLease bufferLease)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!inner.CanWrite)
            throw new ArgumentException("The destination stream must be writable.", nameof(inner));
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        ArgumentNullException.ThrowIfNull(bufferLease);

        _inner = inner;
        _maximumBytes = maximumBytes;
        _bufferLease = bufferLease;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        var bodyLimitRejected = false;
        var growthRejected = false;
        Action? notifyAdmissionWaits = null;
        try
        {
            lock (_sync)
            {
                ThrowIfRejectedLocked();
                if (_sealed)
                    throw new InvalidOperationException("The OpenAI request buffer is sealed.");

                var observedBytes = checked(_writtenBytes + buffer.Length);
                if (observedBytes > _maximumBytes)
                {
                    _limitException = new OpenAIRequestBodyLimitExceededException(
                        _maximumBytes,
                        observedBytes);
                    bodyLimitRejected = true;
                    throw _limitException;
                }

                EnsureCapacityLocked(checked((int)observedBytes), ref growthRejected, ref notifyAdmissionWaits);
                _inner.Write(buffer);
                _writtenBytes = observedBytes;
            }
        }
        finally
        {
            // Observers may synchronously reenter this writer or wait for another thread to
            // inspect/seal it. Publish only after bytes/count or terminal poison are committed.
            if (bodyLimitRejected)
                OpenAIRequestBodyLimitTelemetry.RecordBufferedCopyRejection();
            if (growthRejected)
                OpenAIRequestBufferTelemetry.RecordAdmissionRejection(OpenAIRequestBufferAdmissionFailure.CapacityGrowth);
            notifyAdmissionWaits?.Invoke();
        }
    }

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public void Seal()
    {
        lock (_sync)
            _sealed = true;
    }

    public void ThrowIfRejected()
    {
        lock (_sync)
            ThrowIfRejectedLocked();
    }

    private void EnsureCapacityLocked(
        int requiredCapacity,
        ref bool growthRejected,
        ref Action? notifyAdmissionWaits)
    {
        var currentCapacity = _inner.Capacity;
        if (requiredCapacity <= currentCapacity)
            return;

        var doubledCapacity = Math.Max(256L, checked((long)currentCapacity * 2));
        var nextCapacity = checked((int)Math.Min(
            _maximumBytes,
            Math.Max(doubledCapacity, requiredCapacity)));

        // MemoryStream retains the previous array while allocating and copying the replacement.
        // Reserve the complete new array first, then release the old array only after the swap.
        if (!_bufferLease.Owner.TryReserveAdditionalWithoutNotification(_bufferLease, nextCapacity))
        {
            _admissionException = new OpenAIRequestBufferAdmissionRejectedException(
                OpenAIRequestBufferAdmissionFailure.CapacityGrowth,
                nextCapacity,
                _bufferLease.Owner.CapacityBytes);
            growthRejected = true;
            throw _admissionException;
        }

        byte[] previousBuffer;
        try
        {
            previousBuffer = _inner.GetBuffer();
            _inner.Capacity = nextCapacity;
        }
        catch
        {
            TryReleaseTransientReservation(nextCapacity, ref notifyAdmissionWaits);
            throw;
        }

        // The owned MemoryStream has copied live bytes into its replacement. Erase the full
        // retired array, including unused capacity, before that capacity can admit another body.
        if (!ReferenceEquals(previousBuffer, _inner.GetBuffer()))
            CryptographicOperations.ZeroMemory(previousBuffer);
        if (currentCapacity > 0)
            notifyAdmissionWaits = _bufferLease.Owner.ReleaseBytesWithoutNotification(_bufferLease, currentCapacity);
    }

    private void TryReleaseTransientReservation(long reservedBytes, ref Action? notifyAdmissionWaits)
    {
        try
        {
            notifyAdmissionWaits = _bufferLease.Owner.ReleaseBytesWithoutNotification(_bufferLease, reservedBytes);
        }
        catch
        {
            // Preserve the allocation failure. The enclosing buffer lease still releases all owned bytes.
        }
    }

    private void ThrowIfRejectedLocked()
    {
        if (_limitException is not null)
            throw _limitException;
        if (_admissionException is not null)
            throw _admissionException;
    }
}

internal sealed class OpenAIRequestBufferContent : ByteArrayContent
{
    private readonly byte[] _content;
    private readonly int _offset;
    private readonly int _count;
    private readonly object _lifetimeSync = new();
    private OpenAIRequestBufferLease? _bufferLease;
    private bool _sendActive;
    private int _activeSerializations;
    private bool _disposeRequested;
    private bool _disposeCompleted;

    public OpenAIRequestBufferContent(
        byte[] content,
        int offset,
        int count,
        OpenAIRequestBufferLease bufferLease) : base(content, offset, count)
    {
        ArgumentNullException.ThrowIfNull(bufferLease);
        _content = content;
        _offset = offset;
        _count = count;
        _bufferLease = bufferLease;
    }

    internal void BeginSend()
    {
        lock (_lifetimeSync)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            if (_sendActive)
                throw new InvalidOperationException("The request content already has an active send.");
            _sendActive = true;
        }
    }

    internal void ThrowIfDisposalRequested()
    {
        lock (_lifetimeSync)
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
    }

    internal void CompleteSend()
    {
        OpenAIRequestBufferLease? releasedLease;
        lock (_lifetimeSync)
        {
            _sendActive = false;
            releasedLease = DetachLeaseIfSettledLocked();
        }
        ClearAndRelease(releasedLease);
    }

    protected override void SerializeToStream(
        Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        BeginSerialization(cancellationToken);
        try
        {
            stream.Write(_content, _offset, _count);
        }
        finally
        {
            CompleteSerialization();
        }
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(
        Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        BeginSerialization(cancellationToken);
        try
        {
            // ByteArrayContent's derived-type fallback can drop this token. Forward it explicitly.
            await stream.WriteAsync(_content, _offset, _count, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CompleteSerialization();
        }
    }

    private void BeginSerialization(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lifetimeSync)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            // Immutable request bytes may be copied concurrently; every physical copy owns a pin.
            _activeSerializations = checked(_activeSerializations + 1);
        }
    }

    private void CompleteSerialization()
    {
        OpenAIRequestBufferLease? releasedLease;
        lock (_lifetimeSync)
        {
            _activeSerializations--;
            releasedLease = DetachLeaseIfSettledLocked();
        }
        ClearAndRelease(releasedLease);
    }

    // Call only under _lifetimeSync. The caller performs external lease cleanup outside the lock.
    private OpenAIRequestBufferLease? DetachLeaseIfSettledLocked()
    {
        if (!_disposeCompleted || _sendActive || _activeSerializations != 0)
            return null;
        var releasedLease = _bufferLease;
        _bufferLease = null;
        return releasedLease;
    }

    private void ClearAndRelease(OpenAIRequestBufferLease? releasedLease)
    {
        if (releasedLease is null)
            return;

        // Detaching is possible only after disposal closes admission and every lifetime pin
        // settles. Clear outside the lifetime lock, but before any lease-release callbacks.
        CryptographicOperations.ZeroMemory(_content);
        OpenAIRequestBodyLimitResourceCleanup.TryDispose(releasedLease);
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
            base.Dispose(true);
        }
        finally
        {
            OpenAIRequestBufferLease? releasedLease;
            lock (_lifetimeSync)
            {
                // Only the first explicit Dispose owns completion of base cleanup.
                _disposeCompleted = true;
                releasedLease = DetachLeaseIfSettledLocked();
            }
            ClearAndRelease(releasedLease);
        }
    }
}

internal static class OpenAIRequestBodyLimitTelemetry
{
    public const string DetectionTagName = "detection";
    public const string ContentLengthDetection = "content-length";
    public const string BufferedCopyDetection = "buffered-copy";

    public static void RecordContentLengthRejection() => RecordRejection(ContentLengthDetection);

    public static void RecordBufferedCopyRejection() => RecordRejection(BufferedCopyDetection);

    private static void RecordRejection(string detection)
    {
        try
        {
            AgentDiagnostics.OpenAIRequestBodyLimitRejections.Add(
                1,
                new KeyValuePair<string, object?>(DetectionTagName, detection));
        }
        catch
        {
            // A hostile in-process telemetry observer must never change transport rejection semantics.
        }
    }
}

internal static class OpenAIRequestBodyLimitResourceCleanup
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
            // Cleanup is best effort and must not mask the original pre-dispatch decision.
        }
    }
}
