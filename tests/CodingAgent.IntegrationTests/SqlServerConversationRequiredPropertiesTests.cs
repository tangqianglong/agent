using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Conversations;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerConversationRequiredPropertiesTests
{
    private const string PrivateMarker = "private-required-envelope-canary";
    private static readonly string[] PropertyNames =
        ["id", "conversationId", "runId", "sequence", "type", "role", "recipientRole", "content", "timestamp"];

    public static IEnumerable<object[]> MissingCases() =>
        from property in PropertyNames
        from shape in new[] { "absent", "nested-decoy", "near-miss" }
        from explicitDefault in property is "runId" or "type" or "recipientRole" ? new[] { false, true } : new[] { false }
        select new object[] { property, shape, explicitDefault };

    public static IEnumerable<object[]> DefinedTypes() =>
        Enum.GetValues<ConversationEntryType>().Select(type => new object[] { type });

    [Theory]
    [MemberData(nameof(MissingCases))]
    public async Task MissingMappedEvidenceIsRejected(string property, string shape, bool explicitDefault)
    {
        var entry = Entry();
        if (explicitDefault)
        {
            if (property == "runId") entry.RunId = Guid.Empty;
            if (property == "type") entry.Type = ConversationEntryType.UserRequirement;
            if (property == "recipientRole") entry.RecipientRole = null;
        }
        var canonical = Serialize(entry);
        using var original = JsonDocument.Parse(canonical);
        Assert.Equal(PropertyNames.Length, original.RootElement.EnumerateObject().Count());
        var kept = original.RootElement.EnumerateObject().Where(p => p.Name != property)
            .Select(p => JsonSerializer.Serialize(p.Name) + ":" + p.Value.GetRawText());
        var decoy = shape switch
        {
            "nested-decoy" => "\"future\":" + canonical + ",",
            "near-miss" => JsonSerializer.Serialize(property + " ") + ":" + original.RootElement.GetProperty(property).GetRawText() + ",",
            _ => string.Empty
        };
        var payload = "{" + decoy + string.Join(",", kept) + "}";
        using var missing = JsonDocument.Parse(payload);
        Assert.False(missing.RootElement.TryGetProperty(property, out _));
        Assert.All(PropertyNames.Where(p => p != property), p =>
            Assert.Equal(original.RootElement.GetProperty(p).GetRawText(), missing.RootElement.GetProperty(p).GetRawText()));

        var outcome = await ReadAsync(payload, entry);
        var error = Assert.IsType<InvalidOperationException>(outcome.Error);
        Assert.Null(outcome.Value);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(PrivateMarker, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(canonical, Serialize(entry));
    }

    [Theory]
    [MemberData(nameof(DefinedTypes))]
    public async Task CompleteExplicitDefaultsRemainValid(ConversationEntryType type)
    {
        var entry = Entry();
        entry.Type = type;
        entry.RunId = Guid.Empty;
        entry.RecipientRole = null;
        var canonical = Serialize(entry);
        using var document = JsonDocument.Parse(canonical);
        Assert.Equal(Guid.Empty, document.RootElement.GetProperty("runId").GetGuid());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("recipientRole").ValueKind);
        var outcome = await ReadAsync(canonical, entry);
        Assert.Null(outcome.Error);
        Assert.Equal(canonical, Serialize(Assert.IsType<ConversationEntry>(outcome.Value)));
        Assert.Equal(canonical, Serialize(entry));
    }

    [Theory]
    [InlineData("case-aliases")]
    [InlineData("escaped-aliases")]
    [InlineData("reordered")]
    [InlineData("quoted-sequence")]
    [InlineData("unknown-extension")]
    public async Task CompleteEnvelopeCompatibilityAndWriterBytesArePreserved(string variant)
    {
        var entry = Entry();
        var canonical = Serialize(entry);
        using var document = JsonDocument.Parse(canonical);
        var properties = document.RootElement.EnumerateObject().Reverse().Select(p =>
        {
            var key = variant switch
            {
                "case-aliases" => JsonSerializer.Serialize(p.Name.ToUpperInvariant()),
                "escaped-aliases" => "\"\\u" + ((int)p.Name[0]).ToString("x4") + p.Name[1..] + "\"",
                _ => JsonSerializer.Serialize(p.Name)
            };
            var value = variant == "quoted-sequence" && p.Name == "sequence"
                ? "\"42\"" : p.Value.GetRawText();
            return key + ":" + value;
        });
        var prefix = variant == "unknown-extension" ? "\"future\":{\"type\":1,\"type\":2},\"future\":3," : string.Empty;
        var payload = "{" + prefix + string.Join(",", properties) + "}";
        Assert.NotEqual(canonical, payload);
        var outcome = await ReadAsync(payload, entry);
        Assert.Null(outcome.Error);
        Assert.Equal(canonical, Serialize(Assert.IsType<ConversationEntry>(outcome.Value)));
        Assert.Equal(canonical, Serialize(entry));
    }

    private static AgentConversationOptions Options() => new()
    {
        MaxContentUtf8Bytes = 2_048,
        MaxPayloadUtf8Bytes = 16_384,
        MaxReadBatchPayloadUtf8Bytes = 32_768,
        MaxInFlightPayloadMemoryBytes = 32_768L * AgentConversationOptions.PayloadMemoryReservationMultiplier
    };

    private static ConversationEntry Entry() => new()
    {
        Id = Guid.Parse("00000000-0000-0000-0000-000000000011"),
        ConversationId = Guid.Parse("00000000-0000-0000-0000-000000000012"),
        RunId = Guid.Parse("00000000-0000-0000-0000-000000000013"),
        Sequence = 42,
        Type = ConversationEntryType.AgentMessage,
        Role = "Writer",
        RecipientRole = "Reader",
        Content = PrivateMarker + "你好é🙂",
        Timestamp = new DateTimeOffset(2026, 9, 1, 12, 34, 56, TimeSpan.FromHours(8)).AddTicks(1234)
    };

    private static string Serialize(ConversationEntry entry) => new SqlConversationPayloadCodec(Options()).SerializeForStorage(entry);

    private static async Task<ReadOutcome> ReadAsync(string payload, ConversationEntry expected)
    {
        var options = Options();
        options.ValidatePayloadLimits();
        Assert.True(Encoding.UTF8.GetByteCount(payload) < options.MaxPayloadUtf8Bytes);
        var connections = 0;
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes);
        var store = new SqlServerConversationMemory(
            "Server=unused-required-envelope;Database=unused;Integrated Security=true",
            options, gate, NullLogger<SqlServerConversationMemory>.Instance, _ =>
            {
                connections++;
                return Task.FromException<SqlConnection>(new InvalidOperationException("Unexpected SQL access."));
            });
        var record = new PayloadRecord(expected, payload);
        var budget = new ConversationPayloadReadBudget(options);
        ConversationEntry? value = null;
        var error = await Record.ExceptionAsync(async () => value = await store.ReadStoredEntryAsync(
            record, expected.ConversationId, expected.Id,
            sequenceOrdinal: 0, createdAtOrdinal: 1, payloadLengthOrdinal: 2, payloadOrdinal: 3,
            readBudget: budget, CancellationToken.None));
        Assert.Equal(0, connections);
        Assert.Equal(1, record.ReaderCalls);
        Assert.True(record.Reader.Disposed);
        Assert.Equal(Encoding.UTF8.GetByteCount(payload), budget.MaterializedUtf8Bytes);
        return new ReadOutcome(value, error);
    }

    private sealed record ReadOutcome(ConversationEntry? Value, Exception? Error);

    private sealed class PayloadRecord(ConversationEntry entry, string payload) : IConversationPayloadRecord
    {
        public TrackingReader Reader { get; } = new(payload);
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

    private sealed class TrackingReader(string payload) : StringReader(payload)
    {
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
