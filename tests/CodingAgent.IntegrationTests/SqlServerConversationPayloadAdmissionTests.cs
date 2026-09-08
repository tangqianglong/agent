using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Conversations;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerConversationPayloadAdmissionTests
{
    private const string PrivateMarker = "private-conversation-canary-527";
    private static readonly string[] PropertyNames =
        ["id", "conversationId", "runId", "sequence", "type", "role", "recipientRole", "content", "timestamp"];

    public static IEnumerable<object[]> DuplicateCases() =>
        from property in PropertyNames
        from shape in new[] { "literal", "escaped", "case-alias" }
        from conflict in new[] { false, true }
        select new object[] { property, shape, conflict };

    public static IEnumerable<object[]> SingularCases() =>
        from property in PropertyNames
        from shape in new[] { "escaped", "case-alias" }
        select new object[] { property, shape };

    [Theory]
    [MemberData(nameof(DuplicateCases))]
    public async Task ReadStoredEntry_RejectsRepeatedMappedProperty(string property, string shape, bool conflict)
    {
        var entry = Entry();
        var canonical = Serialize(entry);
        using var original = JsonDocument.Parse(canonical);
        Assert.Equal(PropertyNames.Length, original.RootElement.EnumerateObject().Count());
        var firstValue = conflict ? ConflictingValue(property) : original.RootElement.GetProperty(property).GetRawText();
        var payload = "{\"" + Key(property, shape) + "\":" + firstValue + "," + canonical[1..];
        using var duplicate = JsonDocument.Parse(payload);
        var mapped = duplicate.RootElement.EnumerateObject()
            .Where(p => string.Equals(p.Name, property, StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal(2, mapped.Length);
        Assert.Equal(original.RootElement.GetProperty(property).GetRawText(), mapped[1].Value.GetRawText());
        Assert.Equal(conflict, mapped[0].Value.GetRawText() != mapped[1].Value.GetRawText());

        var outcome = await ReadAsync(payload, entry);
        AssertSanitized(outcome.Error, entry);
        Assert.Null(outcome.Value);
    }

    [Theory]
    [MemberData(nameof(SingularCases))]
    public async Task ReadStoredEntry_SingularAliasRetainsHealthyValueAndWriterBytes(string property, string shape)
    {
        var entry = Entry();
        var canonical = Serialize(entry);
        var oldKey = "\"" + property + "\":";
        Assert.Equal(1, canonical.Split(oldKey, StringSplitOptions.None).Length - 1);
        var payload = canonical.Replace(oldKey, "\"" + Key(property, shape) + "\":", StringComparison.Ordinal);
        Assert.NotEqual(canonical, payload);
        using var document = JsonDocument.Parse(payload);
        Assert.Equal(PropertyNames.Length, document.RootElement.EnumerateObject().Count());
        var outcome = await ReadAsync(payload, entry);
        Assert.Null(outcome.Error);
        Assert.Equal(canonical, Serialize(Assert.IsType<ConversationEntry>(outcome.Value)));
        Assert.Equal(canonical, Serialize(entry));
    }

    [Theory]
    [InlineData("canonical")]
    [InlineData("unicode")]
    [InlineData("escaped-content")]
    [InlineData("null-recipient")]
    [InlineData("quoted-sequence")]
    [InlineData("ignored-extension")]
    public async Task ReadStoredEntry_HealthyCompatibilityAndWriterBytesArePreserved(string variant)
    {
        var entry = Entry();
        if (variant == "unicode") entry.Content = "你好é🙂";
        if (variant == "escaped-content") entry.Content = "quoted\"\\\n\0";
        if (variant == "null-recipient") entry.RecipientRole = null;
        var canonical = Serialize(entry);
        var payload = variant switch
        {
            "quoted-sequence" => canonical.Replace("\"sequence\":42", "\"sequence\":\"42\"", StringComparison.Ordinal),
            "ignored-extension" => "{\"future\":{\"content\":1,\"content\":2},\"future\":3," + canonical[1..],
            _ => canonical
        };
        if (variant is "quoted-sequence" or "ignored-extension") Assert.NotEqual(canonical, payload);
        var outcome = await ReadAsync(payload, entry);
        Assert.Null(outcome.Error);
        Assert.Equal(canonical, Serialize(Assert.IsType<ConversationEntry>(outcome.Value)));
        Assert.Equal(canonical, Serialize(entry));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("invalid-type")]
    [InlineData("private-path")]
    [InlineData("depth")]
    public async Task ReadStoredEntry_ParserFailureDoesNotRetainPrivateException(string fault)
    {
        var entry = Entry();
        var canonical = Serialize(entry);
        var payload = fault switch
        {
            "null" => "null",
            "invalid-type" => canonical.Replace("\"type\":\"AgentMessage\"", "\"type\":\"" + PrivateMarker + "\"", StringComparison.Ordinal),
            "private-path" => "{\"" + PrivateMarker + "\":[1,invalid]," + canonical[1..],
            "depth" => "{\"" + PrivateMarker + "\":" + new string('[', 70) + "0" + new string(']', 70) + "," + canonical[1..],
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        Assert.NotEqual(canonical, payload);
        var outcome = await ReadAsync(payload, entry);
        AssertSanitized(outcome.Error, entry);
        Assert.Null(outcome.Value);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("conversationId")]
    [InlineData("sequence")]
    [InlineData("timestamp")]
    public async Task ReadStoredEntry_RelationalMismatchStillFailsClosed(string property)
    {
        var expected = Entry();
        var changed = Entry();
        switch (property)
        {
            case "id": changed.Id = Guid.Parse("00000000-0000-0000-0000-000000000009"); break;
            case "conversationId": changed.ConversationId = Guid.Parse("00000000-0000-0000-0000-000000000009"); break;
            case "sequence": changed.Sequence++; break;
            case "timestamp": changed.Timestamp = changed.Timestamp.ToOffset(TimeSpan.Zero); break;
            default: throw new ArgumentOutOfRangeException(nameof(property));
        }
        var outcome = await ReadAsync(Serialize(changed), expected);
        Assert.Contains("metadata does not match its relational key", Assert.IsType<InvalidOperationException>(outcome.Error).Message, StringComparison.Ordinal);
        Assert.Null(outcome.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadStoredEntry_ReaderFailureIdentityAndDisposalArePreserved(bool cancellation)
    {
        Exception expected = cancellation
            ? new OperationCanceledException(PrivateMarker)
            : new IOException(PrivateMarker);
        var outcome = await ReadAsync(Serialize(Entry()), Entry(), readFailure: expected);
        Assert.Same(expected, outcome.Error);
        Assert.Null(outcome.Value);
    }

    [Fact]
    public async Task ReadStoredEntry_CancelledReadStillDisposesReaderWithoutParsing()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var outcome = await ReadAsync("not-json", Entry(), cancellationToken: cancellation.Token);
        var error = Assert.IsAssignableFrom<OperationCanceledException>(outcome.Error);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Null(outcome.Value);
    }

    private static void AssertSanitized(Exception? error, ConversationEntry entry)
    {
        var rejected = Assert.IsType<InvalidOperationException>(error);
        Assert.Equal($"SQL conversation payload is invalid for {entry.ConversationId}/{entry.Sequence}.", rejected.Message);
        Assert.Null(rejected.InnerException);
        Assert.DoesNotContain(PrivateMarker, rejected.ToString(), StringComparison.Ordinal);
    }

    private static string Key(string property, string shape) => shape switch
    {
        "literal" => property,
        "escaped" => $"\\u{(int)property[0]:x4}" + property[1..],
        "case-alias" => property.ToUpperInvariant(),
        _ => throw new ArgumentOutOfRangeException(nameof(shape))
    };

    private static string ConflictingValue(string property) => property switch
    {
        "id" or "conversationId" or "runId" => "\"00000000-0000-0000-0000-000000000009\"",
        "sequence" => "99",
        "type" => "\"System\"",
        "role" or "recipientRole" or "content" => "\"" + PrivateMarker + "\"",
        "timestamp" => "\"2025-01-01T00:00:00+00:00\"",
        _ => throw new ArgumentOutOfRangeException(nameof(property))
    };

    private static AgentConversationOptions Options() => new()
    {
        MaxContentUtf8Bytes = 2_048,
        MaxPayloadUtf8Bytes = 16_384,
        MaxReadBatchPayloadUtf8Bytes = 32_768,
        MaxInFlightPayloadMemoryBytes = 32_768L * AgentConversationOptions.PayloadMemoryReservationMultiplier
    };

    private static ConversationEntry Entry() => new()
    {
        Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
        ConversationId = Guid.Parse("00000000-0000-0000-0000-000000000002"),
        RunId = Guid.Parse("00000000-0000-0000-0000-000000000003"),
        Sequence = 42,
        Type = ConversationEntryType.AgentMessage,
        Role = "Writer",
        RecipientRole = "Reader",
        Content = "healthy-content",
        Timestamp = new DateTimeOffset(2026, 9, 8, 12, 34, 56, TimeSpan.FromHours(8)).AddTicks(1234)
    };

    private static string Serialize(ConversationEntry entry) => new SqlConversationPayloadCodec(Options()).SerializeForStorage(entry);

    private static async Task<ReadOutcome> ReadAsync(
        string payload,
        ConversationEntry expected,
        Exception? readFailure = null,
        CancellationToken cancellationToken = default)
    {
        var options = Options();
        options.ValidatePayloadLimits();
        Assert.True(Encoding.UTF8.GetByteCount(payload) < options.MaxPayloadUtf8Bytes);
        var connections = 0;
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes);
        var store = new SqlServerConversationMemory(
            "Server=unused-conversation-admission;Database=unused;Integrated Security=true",
            options, gate, NullLogger<SqlServerConversationMemory>.Instance, _ =>
            {
                connections++;
                return Task.FromException<SqlConnection>(new InvalidOperationException("Unexpected SQL access."));
            });
        var record = new PayloadRecord(expected, payload, readFailure);
        ConversationEntry? value = null;
        var error = await Record.ExceptionAsync(async () => value = await store.ReadStoredEntryAsync(
            record, expected.ConversationId, expected.Id,
            sequenceOrdinal: 0, createdAtOrdinal: 1, payloadLengthOrdinal: 2, payloadOrdinal: 3,
            readBudget: new ConversationPayloadReadBudget(options), cancellationToken));

        // Establish construction and ownership before testing the new admission requirement.
        Assert.Equal(0, connections);
        Assert.Equal(1, record.ReaderCalls);
        Assert.True(record.Reader.Disposed);
        using var gateCheck = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var lease = gate.AcquireAsync(gate.CapacityBytes, gateCheck.Token);
        Assert.True(lease.IsCompletedSuccessfully);
        using var released = await lease;
        return new ReadOutcome(value, error);
    }

    private sealed record ReadOutcome(ConversationEntry? Value, Exception? Error);

    private sealed class PayloadRecord(ConversationEntry entry, string payload, Exception? failure) : IConversationPayloadRecord
    {
        public TrackingReader Reader { get; } = new(payload, failure);
        public int ReaderCalls { get; private set; }
        public long GetInt64(int ordinal) => ordinal switch
        {
            0 => entry.Sequence,
            2 => Encoding.Unicode.GetByteCount(payload),
            _ => throw new ArgumentOutOfRangeException(nameof(ordinal))
        };
        public DateTimeOffset GetDateTimeOffset(int ordinal) => ordinal == 1
            ? entry.Timestamp : throw new ArgumentOutOfRangeException(nameof(ordinal));
        public TextReader GetTextReader(int ordinal)
        {
            Assert.Equal(3, ordinal);
            ReaderCalls++;
            return Reader;
        }
    }

    private sealed class TrackingReader(string payload, Exception? failure) : StringReader(payload)
    {
        public bool Disposed { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default) =>
            failure is null ? base.ReadAsync(buffer, cancellationToken) : ValueTask.FromException<int>(failure);
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
