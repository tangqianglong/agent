using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Api.Configuration;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Conversations;

// Capture an owned, validated envelope before constructing any reservation or codec.
// The bound options object remains mutable and must not be consulted by active operations.
internal sealed class SqlConversationPayloadLimits
{
    private SqlConversationPayloadLimits(AgentConversationOptions snapshot)
    {
        MaxContentUtf8Bytes = snapshot.MaxContentUtf8Bytes;
        MaxPayloadUtf8Bytes = snapshot.MaxPayloadUtf8Bytes;
        MaxReadBatchPayloadUtf8Bytes = snapshot.MaxReadBatchPayloadUtf8Bytes;
        MaxInFlightPayloadMemoryBytes = snapshot.MaxInFlightPayloadMemoryBytes;
        MaxQueuedPayloadOperations = snapshot.MaxQueuedPayloadOperations;
        MaxPayloadQueueWaitMilliseconds = snapshot.MaxPayloadQueueWaitMilliseconds;
        WritePayloadMemoryReservationBytes = snapshot.WritePayloadMemoryReservationBytes;
        ReadPayloadMemoryReservationBytes = snapshot.ReadPayloadMemoryReservationBytes;
    }

    public int MaxContentUtf8Bytes { get; }
    public int MaxPayloadUtf8Bytes { get; }
    public int MaxReadBatchPayloadUtf8Bytes { get; }
    public long MaxInFlightPayloadMemoryBytes { get; }
    public int MaxQueuedPayloadOperations { get; }
    public int MaxPayloadQueueWaitMilliseconds { get; }
    public long WritePayloadMemoryReservationBytes { get; }
    public long ReadPayloadMemoryReservationBytes { get; }

    public static SqlConversationPayloadLimits Capture(AgentConversationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var snapshot = new AgentConversationOptions
        {
            MaxContentUtf8Bytes = options.MaxContentUtf8Bytes,
            MaxPayloadUtf8Bytes = options.MaxPayloadUtf8Bytes,
            MaxReadBatchPayloadUtf8Bytes = options.MaxReadBatchPayloadUtf8Bytes,
            MaxInFlightPayloadMemoryBytes = options.MaxInFlightPayloadMemoryBytes,
            MaxQueuedPayloadOperations = options.MaxQueuedPayloadOperations,
            MaxPayloadQueueWaitMilliseconds = options.MaxPayloadQueueWaitMilliseconds
        };
        snapshot.ValidatePayloadLimits();
        return new SqlConversationPayloadLimits(snapshot);
    }
}

internal sealed class SqlConversationPayloadCodec
{
    private const int CharacterBufferLength = 4_096;
    private const int Utf8BufferLength = CharacterBufferLength * 3;
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);
    private static readonly DateTimeOffset MaximumSerializedTimestamp =
        new DateTimeOffset(9999, 12, 31, 23, 59, 59, 999, TimeSpan.FromHours(14)).AddTicks(9_999);

    internal static JsonSerializerOptions SerializerOptions { get; } = CreateSerializerOptions();
    internal static int MinimumRequiredPayloadUtf8Bytes { get; } = CalculateMinimumRequiredPayloadUtf8Bytes();

    private readonly SqlConversationPayloadLimits _limits;

    public SqlConversationPayloadCodec(AgentConversationOptions options)
        : this(SqlConversationPayloadLimits.Capture(options))
    {
    }

    internal SqlConversationPayloadCodec(SqlConversationPayloadLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        _limits = limits;
    }

    public void ValidateEntryStringLimits(ConversationEntry entry, string operation)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Enum.IsDefined(entry.Type))
            throw new InvalidOperationException(
                $"SQL conversation Type contains undefined value {(int)entry.Type} during {operation}.");

        var contentBytes = GetUtf8ByteCount(entry.Content, "Content", operation);
        if (contentBytes > _limits.MaxContentUtf8Bytes)
            throw new InvalidOperationException(
                $"SQL conversation Content exceeds the configured UTF-8 byte limit during {operation}: " +
                $"{contentBytes} > {_limits.MaxContentUtf8Bytes} bytes.");

        var rawPayloadStringBytes = checked(
            (long)contentBytes +
            GetUtf8ByteCount(entry.Role, "Role", operation) +
            GetUtf8ByteCount(entry.RecipientRole, "RecipientRole", operation));
        if (rawPayloadStringBytes > _limits.MaxPayloadUtf8Bytes)
            throw new InvalidOperationException(
                $"SQL conversation payload string fields exceed the configured UTF-8 byte limit during {operation}: " +
                $"{rawPayloadStringBytes} > {_limits.MaxPayloadUtf8Bytes} bytes.");
    }

    public void PreflightInsert(ConversationEntry source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var probe = Clone(source);
        probe.Sequence = long.MinValue;
        probe.Timestamp = MaximumSerializedTimestamp;
        SerializeBounded(probe, materialize: false, "insert preflight");
    }

    public string SerializeForStorage(ConversationEntry entry) =>
        SerializeBounded(entry, materialize: true, "database write");

    public ValueTask<Utf8ConversationPayload> ReadPersistedPayloadAsync(
        TextReader reader,
        int maximumPayloadUtf8Bytes,
        ConversationPayloadReadBudget readBudget,
        Guid conversationId,
        long sequence,
        CancellationToken cancellationToken) =>
        ReadPersistedPayloadAsync(reader, maximumPayloadUtf8Bytes, readBudget, conversationId, sequence,
            cancellationToken, ArrayPool<char>.Shared, ArrayPool<byte>.Shared);

    internal async ValueTask<Utf8ConversationPayload> ReadPersistedPayloadAsync(
        TextReader reader,
        int maximumPayloadUtf8Bytes,
        ConversationPayloadReadBudget readBudget,
        Guid conversationId,
        long sequence,
        CancellationToken cancellationToken,
        ArrayPool<char> characterPool,
        ArrayPool<byte> bytePool)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(readBudget);
        if (maximumPayloadUtf8Bytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumPayloadUtf8Bytes));

        var initialCapacity = Math.Min(maximumPayloadUtf8Bytes, 4_096);
        using var stream = new PayloadLimitedMemoryStream(
            maximumPayloadUtf8Bytes,
            $"database read for {conversationId}/{sequence}",
            initialCapacity);
        var encoder = StrictUtf8.GetEncoder();
        using var buffers = new SqlPayloadReadBufferLease(
            characterPool, bytePool, CharacterBufferLength, Utf8BufferLength);
        var characters = buffers.Characters;
        var utf8Bytes = buffers.Bytes;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remainingBytes = maximumPayloadUtf8Bytes - stream.Length;
                var maximumCharactersForNextRead = Math.Max(1L, remainingBytes / 3L + 1L);
                var charactersToRead = (int)Math.Min(CharacterBufferLength, maximumCharactersForNextRead);
                var charactersRead = await reader.ReadAsync(
                    characters.AsMemory(0, charactersToRead),
                    cancellationToken);
                if (charactersRead == 0) break;

                EncodeAndAppend(
                    encoder,
                    characters.AsSpan(0, charactersRead),
                    flush: false,
                    utf8Bytes,
                    stream,
                    readBudget,
                    conversationId,
                    sequence);
            }

            EncodeAndAppend(
                encoder,
                ReadOnlySpan<char>.Empty,
                flush: true,
                utf8Bytes,
                stream,
                readBudget,
                conversationId,
                sequence);

            var payloadUtf8Bytes = checked((int)stream.Length);
            readBudget.RecordMaterializedPayload(payloadUtf8Bytes, conversationId, sequence);
            if (!stream.TryGetBuffer(out var payloadBuffer) || payloadBuffer.Array is null)
                throw new InvalidOperationException(
                    $"SQL conversation payload buffer is unavailable for {conversationId}/{sequence}.");

            return new Utf8ConversationPayload(
                payloadBuffer.Array,
                payloadBuffer.Offset,
                payloadUtf8Bytes);
        }
        catch (EncoderFallbackException exception)
        {
            throw new InvalidOperationException(
                $"SQL conversation Payload contains invalid UTF-16 data during database read for " +
                $"{conversationId}/{sequence}.",
                exception);
        }
    }

    internal static ConversationEntry CreateMinimumPayloadValidationEntry() => new()
    {
        Id = new Guid("00000000-0000-0000-0000-000000000001"),
        ConversationId = new Guid("00000000-0000-0000-0000-000000000001"),
        RunId = Guid.Empty,
        Sequence = long.MinValue,
        Type = ConversationEntryType.Plan,
        Role = "x",
        RecipientRole = null,
        Content = "x",
        Timestamp = MaximumSerializedTimestamp
    };

    private static JsonSerializerOptions CreateSerializerOptions() => new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private static int CalculateMinimumRequiredPayloadUtf8Bytes() =>
        JsonSerializer.SerializeToUtf8Bytes(
            CreateMinimumPayloadValidationEntry(),
            SerializerOptions).Length;

    private string SerializeBounded(
        ConversationEntry entry,
        bool materialize,
        string operation)
    {
        ValidateEntryStringLimits(entry, operation);
        using var stream = new PayloadLimitedMemoryStream(
            _limits.MaxPayloadUtf8Bytes,
            operation,
            initialCapacity: Math.Min(_limits.MaxPayloadUtf8Bytes, 4_096));
        using var writer = new Utf8JsonWriter(stream);
        JsonSerializer.Serialize(writer, entry, SerializerOptions);
        writer.Flush();

        if (!materialize) return string.Empty;
        if (!stream.TryGetBuffer(out var utf8Payload) || utf8Payload.Array is null)
            throw new InvalidOperationException(
                $"SQL conversation serialized payload buffer is unavailable during {operation}.");

        return StrictUtf8.GetString(
            utf8Payload.Array,
            utf8Payload.Offset,
            checked((int)stream.Length));
    }

    private static void EncodeAndAppend(
        Encoder encoder,
        ReadOnlySpan<char> characters,
        bool flush,
        byte[] utf8Buffer,
        PayloadLimitedMemoryStream stream,
        ConversationPayloadReadBudget readBudget,
        Guid conversationId,
        long sequence)
    {
        var consumedCharacters = 0;
        do
        {
            encoder.Convert(
                characters[consumedCharacters..],
                utf8Buffer,
                flush,
                out var charactersUsed,
                out var bytesUsed,
                out var completed);
            if (bytesUsed > 0)
            {
                var candidatePayloadBytes = checked(stream.Length + bytesUsed);
                readBudget.ValidateMaterializedCandidate(
                    candidatePayloadBytes,
                    conversationId,
                    sequence);
                stream.Write(utf8Buffer.AsSpan(0, bytesUsed));
            }

            consumedCharacters += charactersUsed;
            if (completed) return;
            if (charactersUsed == 0 && bytesUsed == 0)
                throw new InvalidOperationException(
                    $"SQL conversation UTF-8 encoder made no progress for {conversationId}/{sequence}.");
        }
        while (consumedCharacters < characters.Length || flush);
    }

    private static int GetUtf8ByteCount(string? value, string field, string operation)
    {
        if (value is null) return 0;
        try
        {
            return StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException exception)
        {
            throw new InvalidOperationException(
                $"SQL conversation {field} contains invalid UTF-16 data during {operation}.",
                exception);
        }
    }

    private static ConversationEntry Clone(ConversationEntry entry) => new()
    {
        Id = entry.Id,
        ConversationId = entry.ConversationId,
        RunId = entry.RunId,
        Sequence = entry.Sequence,
        Type = entry.Type,
        Role = entry.Role,
        RecipientRole = entry.RecipientRole,
        Content = entry.Content,
        Timestamp = entry.Timestamp
    };

    private sealed class PayloadLimitedMemoryStream : MemoryStream
    {
        private readonly int _maximumBytes;
        private readonly string _operation;

        public PayloadLimitedMemoryStream(int maximumBytes, string operation, int initialCapacity)
            : base(initialCapacity)
        {
            _maximumBytes = maximumBytes;
            _operation = operation;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureWithinLimit(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureWithinLimit(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            EnsureWithinLimit(1);
            base.WriteByte(value);
        }

        private void EnsureWithinLimit(int additionalBytes)
        {
            if (additionalBytes < 0 || Position > _maximumBytes - (long)additionalBytes)
                throw new InvalidOperationException(
                    $"SQL conversation serialized payload exceeds the configured UTF-8 byte limit during {_operation}: " +
                    $"maximum {_maximumBytes} bytes.");
        }
    }
}

internal sealed class ConversationPayloadReadBudget
{
    private readonly int _maximumPayloadUtf8Bytes;
    private readonly int _maximumBatchUtf8Bytes;
    private long _materializedUtf8Bytes;

    public ConversationPayloadReadBudget(AgentConversationOptions options, bool singlePayload = false)
        : this(SqlConversationPayloadLimits.Capture(options), singlePayload)
    {
    }

    internal ConversationPayloadReadBudget(SqlConversationPayloadLimits limits, bool singlePayload = false)
    {
        ArgumentNullException.ThrowIfNull(limits);
        _maximumPayloadUtf8Bytes = limits.MaxPayloadUtf8Bytes;
        _maximumBatchUtf8Bytes = singlePayload
            ? limits.MaxPayloadUtf8Bytes
            : limits.MaxReadBatchPayloadUtf8Bytes;
    }

    public long MaterializedUtf8Bytes => _materializedUtf8Bytes;

    public void ValidateBeforeMaterialization(
        long payloadNVarCharBytes,
        Guid conversationId,
        long sequence)
    {
        if (payloadNVarCharBytes < 0 || (payloadNVarCharBytes & 1) != 0)
            throw new InvalidOperationException(
                $"SQL conversation payload length metadata is invalid for {conversationId}/{sequence}: " +
                $"DATALENGTH={payloadNVarCharBytes}.");

        // DATALENGTH(nvarchar) is UTF-16 bytes. Every valid UTF-8 representation requires at least
        // half that count, so this lower bound rejects impossible rows before opening the LOB reader.
        var minimumPossibleUtf8Bytes = payloadNVarCharBytes / 2;
        if (minimumPossibleUtf8Bytes > _maximumPayloadUtf8Bytes)
            throw new InvalidOperationException(
                $"SQL conversation payload exceeds the configured per-entry byte limit for " +
                $"{conversationId}/{sequence} before materialization: DATALENGTH={payloadNVarCharBytes}, " +
                $"minimum UTF-8 bytes={minimumPossibleUtf8Bytes}, maximum={_maximumPayloadUtf8Bytes}.");

        var remainingBatchBytes = _maximumBatchUtf8Bytes - _materializedUtf8Bytes;
        if (minimumPossibleUtf8Bytes > remainingBatchBytes)
            throw new InvalidOperationException(
                $"SQL conversation read batch exceeds the configured byte limit before materializing " +
                $"{conversationId}/{sequence}: minimum additional UTF-8 bytes={minimumPossibleUtf8Bytes}, " +
                $"remaining={remainingBatchBytes}.");
    }

    public int GetMaximumMaterializablePayloadBytes()
    {
        var remainingBatchBytes = _maximumBatchUtf8Bytes - _materializedUtf8Bytes;
        return checked((int)Math.Min(_maximumPayloadUtf8Bytes, remainingBatchBytes));
    }

    public void ValidateMaterializedCandidate(
        long payloadUtf8Bytes,
        Guid conversationId,
        long sequence)
    {
        if (payloadUtf8Bytes > _maximumPayloadUtf8Bytes)
            throw new InvalidOperationException(
                $"SQL conversation payload exceeds the configured UTF-8 byte limit for " +
                $"{conversationId}/{sequence}: {payloadUtf8Bytes} > {_maximumPayloadUtf8Bytes} bytes.");

        var remainingBatchBytes = _maximumBatchUtf8Bytes - _materializedUtf8Bytes;
        if (payloadUtf8Bytes > remainingBatchBytes)
            throw new InvalidOperationException(
                $"SQL conversation read batch exceeds the configured UTF-8 byte limit while streaming " +
                $"{conversationId}/{sequence}: additional {payloadUtf8Bytes} > remaining {remainingBatchBytes} bytes.");
    }

    public void RecordMaterializedPayload(
        int payloadUtf8Bytes,
        Guid conversationId,
        long sequence)
    {
        ValidateMaterializedCandidate(payloadUtf8Bytes, conversationId, sequence);
        _materializedUtf8Bytes = checked(_materializedUtf8Bytes + payloadUtf8Bytes);
    }
}

internal sealed class Utf8ConversationPayload(byte[] buffer, int offset, int length)
{
    public ReadOnlySpan<byte> Span => buffer.AsSpan(offset, length);
}

internal interface IConversationPayloadRecord
{
    long GetInt64(int ordinal);
    DateTimeOffset GetDateTimeOffset(int ordinal);
    TextReader GetTextReader(int ordinal);
}

internal readonly struct SqlConversationPayloadRecord(SqlDataReader reader) : IConversationPayloadRecord
{
    public long GetInt64(int ordinal) => reader.GetInt64(ordinal);
    public DateTimeOffset GetDateTimeOffset(int ordinal) => reader.GetDateTimeOffset(ordinal);
    public TextReader GetTextReader(int ordinal) => reader.GetTextReader(ordinal);
}
