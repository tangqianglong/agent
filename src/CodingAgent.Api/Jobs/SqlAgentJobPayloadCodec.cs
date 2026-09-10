using System.Buffers;
using System.Text;
using System.Text.Json;

namespace CodingAgent.Api.Jobs;

// A per-value wire-byte envelope, not a total process/driver/serializer allocation budget.
internal static class SqlAgentJobPayloadCodec
{
    private const int CharacterBufferLength = 4_096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static void Validate(string payload, int maximumBytes)
    {
        ValidateLimit(maximumBytes);
        try
        {
            // A valid UTF-8 encoding cannot use fewer bytes than UTF-16 code units.
            if (payload is null || payload.Length > maximumBytes || StrictUtf8.GetByteCount(payload) > maximumBytes)
                throw new JsonException("SQL payload exceeds its UTF-8 byte limit.");
        }
        catch (EncoderFallbackException)
        {
            throw new JsonException("SQL payload contains invalid UTF-16.");
        }
    }

    internal static ValueTask<string> ReadAsync(TextReader reader, int maximumBytes, CancellationToken cancellationToken) =>
        ReadAsync(reader, maximumBytes, cancellationToken, ArrayPool<char>.Shared, ArrayPool<byte>.Shared);

    internal static async ValueTask<string> ReadAsync(
        TextReader reader, int maximumBytes, CancellationToken cancellationToken,
        ArrayPool<char> characterPool, ArrayPool<byte> bytePool)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ValidateLimit(maximumBytes);
        cancellationToken.ThrowIfCancellationRequested();
        using var buffers = new SqlPayloadReadBufferLease(
            characterPool, bytePool, CharacterBufferLength, CharacterBufferLength * 3 + 4);
        var characters = buffers.Characters;
        var bytes = buffers.Bytes;
        try
        {
            var result = new StringBuilder(Math.Min(maximumBytes, CharacterBufferLength), maximumBytes + 1);
            var encoder = StrictUtf8.GetEncoder();
            var totalBytes = 0;
            while (true)
            {
                // Read at most one character beyond the remaining ASCII byte envelope.
                // An incomplete surrogate is carried by Encoder across chunk boundaries.
                var requested = Math.Min(CharacterBufferLength, maximumBytes - totalBytes + 1);
                var count = await reader.ReadAsync(characters.AsMemory(0, requested), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                encoder.Convert(characters.AsSpan(0, count), bytes, flush: count == 0,
                    out var charsUsed, out var bytesUsed, out var completed);
                if (!completed || charsUsed != count || bytesUsed > maximumBytes - totalBytes)
                    throw new JsonException("SQL payload exceeds its UTF-8 byte limit.");
                totalBytes += bytesUsed;
                if (count == 0) return result.ToString();
                result.Append(characters, 0, count);
            }
        }
        catch (EncoderFallbackException)
        {
            throw new JsonException("SQL payload contains invalid UTF-16.");
        }
    }

    internal static string Serialize<T>(T value, JsonSerializerOptions options, int maximumBytes)
    {
        ValidateLimit(maximumBytes);
        try
        {
            using var stream = new LimitedPayloadStream(maximumBytes);
            // The stream overload can flush between values. A single large JSON token may
            // still require serializer scratch beyond the stored-byte limit; no RSS claim.
            JsonSerializer.Serialize(stream, value, options);
            return StrictUtf8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length));
        }
        catch (JsonException)
        {
            // Do not attach serializer paths, private persisted values or an inner exception.
            throw new InvalidOperationException(
                "SQL agent job-store payload exceeds its configured UTF-8 byte limit or cannot be serialized.");
        }
    }

    private static void ValidateLimit(int maximumBytes)
    {
        if (maximumBytes <= 0 || maximumBytes > AgentJobOptions.MaximumConfiguredJobPayloadUtf8Bytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
    }

    private sealed class LimitedPayloadStream(int maximumBytes) : MemoryStream(Math.Min(maximumBytes, 4_096))
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureCapacityFor(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureCapacityFor(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            EnsureCapacityFor(1);
            base.WriteByte(value);
        }

        private void EnsureCapacityFor(int count)
        {
            if (count < 0 || Position > maximumBytes - (long)count)
                throw new JsonException("SQL payload exceeds its UTF-8 byte limit.");
            var required = checked((int)(Position + count));
            if (required > Capacity)
                Capacity = (int)Math.Min(maximumBytes, Math.Max(required, Capacity * 2L));
        }
    }
}
