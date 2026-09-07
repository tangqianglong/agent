using System.Globalization;
using System.Security.Cryptography;
using Azure.Core;
using Azure.Core.Pipeline;

namespace CodingAgent.Infrastructure.Security;

/// <summary>Bounds credential response bytes before Azure.Core/MSAL response buffering.</summary>
internal sealed class BoundedAzureCredentialTransport(HttpPipelineTransport inner) : HttpPipelineTransport
{
    internal const int MaximumResponseBytes = 64 * 1024;
    internal const string LimitMessage = "Azure credential response exceeded its byte limit.";

    public override Request CreateRequest() => inner.CreateRequest();

    public override void Process(HttpMessage message)
    {
        message.CancellationToken.ThrowIfCancellationRequested();
        inner.Process(message);
        // The synchronous branch performs only synchronous reads, never sync-over-async I/O.
        BufferResponseAsync(message, async: false).GetAwaiter().GetResult();
    }

    public override async ValueTask ProcessAsync(HttpMessage message)
    {
        message.CancellationToken.ThrowIfCancellationRequested();
        await inner.ProcessAsync(message).ConfigureAwait(false);
        await BufferResponseAsync(message, async: true).ConfigureAwait(false);
    }

    private static async ValueTask BufferResponseAsync(HttpMessage message, bool async)
    {
        var response = message.Response;
        var token = message.CancellationToken;
        byte[]? buffer = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (response.Headers.TryGetValue("Content-Length", out var value) &&
                (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var declared) ||
                    declared > MaximumResponseBytes))
                throw new InvalidOperationException(LimitMessage);

            var source = response.ContentStream;
            if (source is null)
                return;

            // At most one extra byte distinguishes an exact-limit body from an oversized one.
            // The same cap applies to success, metadata, throttling and other error responses.
            buffer = new byte[MaximumResponseBytes + 1];
            var count = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = async
                    ? await source.ReadAsync(buffer.AsMemory(count), token).ConfigureAwait(false)
                    : source.Read(buffer, count, buffer.Length - count);
                token.ThrowIfCancellationRequested();
                count += read;
                if (count > MaximumResponseBytes)
                    throw new InvalidOperationException(LimitMessage);
                if (read == 0)
                    break;
            }

            // Settle the network body before publishing a bounded in-memory response to the SDK.
            source.Dispose();
            token.ThrowIfCancellationRequested();
            response.ContentStream = new ClearingResponseStream(buffer, count);
            token.ThrowIfCancellationRequested();
            buffer = null; // Ownership transfers to the response stream.
        }
        catch
        {
            // Preserve the original sanitized failure/cancellation if cleanup itself fails.
            try { response.Dispose(); } catch { }
            throw;
        }
        finally
        {
            if (buffer is not null)
                CryptographicOperations.ZeroMemory(buffer);
        }
    }

    // Azure.Core intentionally keeps MemoryStream subclasses readable after response.Dispose().
    // Composition makes ownership explicit: the transport disposes this stream unless ownership
    // is released through HttpMessage.ExtractResponseContent(), in which case the caller owns it.
    private sealed class ClearingResponseStream : Stream
    {
        private readonly byte[] _buffer;
        private readonly MemoryStream _memory;
        internal ClearingResponseStream(byte[] buffer, int count)
        {
            _buffer = buffer;
            _memory = new MemoryStream(buffer, 0, count, writable: false, publiclyVisible: false);
        }

        public override bool CanRead => _memory.CanRead;
        public override bool CanSeek => _memory.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _memory.Length;
        public override long Position { get => _memory.Position; set => _memory.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => _memory.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _memory.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => _memory.ReadAsync(buffer, token);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => _memory.ReadAsync(buffer, offset, count, token);
        public override long Seek(long offset, SeekOrigin origin) => _memory.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => _memory.Flush();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CryptographicOperations.ZeroMemory(_buffer);
                _memory.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
