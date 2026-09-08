using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Conversations;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerConversationPayloadSnapshotTests(ITestOutputHelper output)
{
    public static TheoryData<string, bool, bool> ReservationCases
    {
        get
        {
            var cases = new TheoryData<string, bool, bool>();
            foreach (var mutation in Mutations)
                foreach (var read in new[] { false, true })
                    foreach (var blocked in new[] { false, true })
                        cases.Add(mutation, read, blocked);
            return cases;
        }
    }

    public static TheoryData<string, bool> BoundaryCases
    {
        get
        {
            var cases = new TheoryData<string, bool>();
            foreach (var mutation in Mutations)
                foreach (var over in new[] { false, true })
                    cases.Add(mutation, over);
            return cases;
        }
    }

    public static TheoryData<string> MutationCases => new(Mutations);

    private static string[] Mutations => ["unchanged", "widen", "narrow", "invalid"];

    [Theory]
    [MemberData(nameof(ReservationCases))]
    public async Task Store_ReservationsRemainCaptured(string mutation, bool read, bool blocked)
    {
        var options = Options(32, 1_024, 2_048);
        options.MaxInFlightPayloadMemoryBytes += options.WritePayloadMemoryReservationBytes;
        var capacity = options.MaxInFlightPayloadMemoryBytes;
        var weight = read ? options.ReadPayloadMemoryReservationBytes : options.WritePayloadMemoryReservationBytes;
        var gate = new ConversationPayloadAdmissionGate(capacity);
        var attempts = 0;
        var expected = new ConnectionAttemptException();
        var store = Store(options, gate, _ =>
        {
            attempts++;
            return Task.FromException<SqlConnection>(expected);
        });
        Mutate(options, mutation);
        using var blocker = await gate.AcquireAsync(capacity - weight + (blocked ? 1 : 0), CancellationToken.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task operation = read
            ? store.GetAsync(Entry("x").ConversationId, cancellation.Token)
            : store.AddAsync(Entry("x"), cancellation.Token);
        var completedBeforeCancellation = operation.IsCompleted;
        cancellation.Cancel();
        var error = await Record.ExceptionAsync(async () => await operation);
        blocker.Dispose();
        await AssertGateFullyReleasedAsync(gate);

        Assert.Equal(!blocked, completedBeforeCancellation);
        Assert.Equal(blocked ? 0 : 1, attempts);
        if (blocked)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.Same(expected, error);
        Control(mutation, $"reservation:{read}:{blocked}:{weight}");
    }

    [Theory]
    [MemberData(nameof(BoundaryCases))]
    public void Codec_ContentEnvelopeRemainsCaptured(string mutation, bool over)
    {
        var options = Options(8, 1_024, 2_048);
        var codec = new SqlConversationPayloadCodec(options);
        var entry = Entry(over ? "ééééa" : "éééé");
        var expected = JsonSerializer.Serialize(entry, SqlConversationPayloadCodec.SerializerOptions);
        Mutate(options, mutation);

        if (over)
        {
            var error = Assert.Throws<InvalidOperationException>(() => codec.SerializeForStorage(entry));
            Assert.Contains("9 > 8 bytes", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(expected, codec.SerializeForStorage(entry));
        }
        Control(mutation, $"content:{over}:{Digest(expected)}");
    }

    [Theory]
    [MemberData(nameof(BoundaryCases))]
    public void Codec_SerializedEnvelopeRemainsCaptured(string mutation, bool over)
    {
        var entry = Entry("x");
        entry.Role = new string('\0', 100);
        var expected = JsonSerializer.Serialize(entry, SqlConversationPayloadCodec.SerializerOptions);
        var limit = Encoding.UTF8.GetByteCount(expected);
        Assert.True(limit > SqlConversationPayloadCodec.MinimumRequiredPayloadUtf8Bytes);
        var options = Options(32, limit, limit * 2);
        var codec = new SqlConversationPayloadCodec(options);
        if (over) entry.Role += "a";
        Assert.Equal(limit + (over ? 1 : 0), Encoding.UTF8.GetByteCount(
            JsonSerializer.Serialize(entry, SqlConversationPayloadCodec.SerializerOptions)));
        Mutate(options, mutation);

        if (over)
        {
            var error = Assert.Throws<InvalidOperationException>(() => codec.SerializeForStorage(entry));
            Assert.Contains("serialized payload exceeds", error.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(expected, codec.SerializeForStorage(entry));
        }
        Control(mutation, $"serialized:{over}:{Digest(expected)}");
    }

    [Theory]
    [MemberData(nameof(MutationCases))]
    public async Task QueuedWrite_CannotWidenEnvelopeAfterReservation(string mutation)
    {
        var limit = SqlConversationPayloadCodec.MinimumRequiredPayloadUtf8Bytes;
        var options = Options(32, limit, limit);
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes);
        var attempts = 0;
        var store = Store(options, gate, _ =>
        {
            attempts++;
            return Task.FromException<SqlConnection>(new ConnectionAttemptException());
        });
        var entry = Entry("x");
        entry.Role = new string('\0', 80);
        Assert.True(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(
            entry, SqlConversationPayloadCodec.SerializerOptions)) > limit);
        using var blocker = await gate.AcquireAsync(gate.CapacityBytes, CancellationToken.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var operation = store.AddAsync(entry, cancellation.Token);
        var wasQueued = !operation.IsCompleted;
        Mutate(options, mutation);
        blocker.Dispose();
        var error = await Record.ExceptionAsync(async () => await operation);
        cancellation.Cancel();
        await AssertGateFullyReleasedAsync(gate);

        Assert.True(wasQueued);
        Assert.Equal(0, attempts);
        Assert.Contains("serialized payload exceeds",
            Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Control(mutation, $"queued-write:{limit}");
    }

    [Theory]
    [MemberData(nameof(BoundaryCases))]
    public async Task ReadStoredEntry_ContentEnvelopeRemainsCaptured(string mutation, bool over)
    {
        var options = Options(8, 1_024, 2_048);
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes);
        var store = Store(options, gate, _ => throw new InvalidOperationException("Unexpected SQL access."));
        var budget = new ConversationPayloadReadBudget(options);
        var entry = Entry(over ? "ééééa" : "éééé");
        var payload = JsonSerializer.Serialize(entry, SqlConversationPayloadCodec.SerializerOptions);
        var record = new PayloadRecord(entry, payload);
        Mutate(options, mutation);
        var operation = store.ReadStoredEntryAsync(record, entry.ConversationId, entry.Id,
            sequenceOrdinal: 0, createdAtOrdinal: 1, payloadLengthOrdinal: 2, payloadOrdinal: 3,
            readBudget: budget, cancellationToken: CancellationToken.None);
        if (over)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
            Assert.Contains("9 > 8 bytes", error.Message, StringComparison.Ordinal);
        }
        else
        {
            var restored = await operation;
            Assert.Equal(payload, JsonSerializer.Serialize(restored, SqlConversationPayloadCodec.SerializerOptions));
        }
        Assert.Equal(1, record.ReaderCalls);
        Assert.Equal(Encoding.UTF8.GetByteCount(payload), budget.MaterializedUtf8Bytes);
        Control(mutation, $"read:{over}:{Digest(payload)}");
    }

    [Theory]
    [MemberData(nameof(MutationCases))]
    public void ReadBudget_PerEntryAndBatchRemainCaptured(string mutation)
    {
        var options = Options(32, 1_024, 2_048);
        var budget = new ConversationPayloadReadBudget(options);
        var single = new ConversationPayloadReadBudget(options, singlePayload: true);
        Mutate(options, mutation);
        var id = Entry("x").ConversationId;
        Assert.Equal(1_024, budget.GetMaximumMaterializablePayloadBytes());
        budget.ValidateBeforeMaterialization(2_048, id, 1);
        Assert.Throws<InvalidOperationException>(() => budget.ValidateBeforeMaterialization(2_050, id, 1));
        budget.RecordMaterializedPayload(1_024, id, 1);
        budget.RecordMaterializedPayload(1_024, id, 2);
        Assert.Equal(2_048, budget.MaterializedUtf8Bytes);
        Assert.Throws<InvalidOperationException>(() => budget.RecordMaterializedPayload(1, id, 3));
        single.RecordMaterializedPayload(1_024, id, 1);
        Assert.Throws<InvalidOperationException>(() => single.RecordMaterializedPayload(1, id, 2));
        output.WriteLine($"CONVERSATION522_CONTROL budget:{mutation}:2048:1024");
    }

    private void Control(string mutation, string value)
    {
        if (mutation == "unchanged") output.WriteLine($"CONVERSATION522_CONTROL {value}");
    }

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static AgentConversationOptions Options(int content, int payload, int batch) => new()
    {
        Provider = "SqlServer",
        MaxContentUtf8Bytes = content,
        MaxPayloadUtf8Bytes = payload,
        MaxReadBatchPayloadUtf8Bytes = batch,
        MaxInFlightPayloadMemoryBytes = (long)batch * AgentConversationOptions.PayloadMemoryReservationMultiplier
    };

    private static void Mutate(AgentConversationOptions options, string mutation)
    {
        switch (mutation)
        {
            case "unchanged": return;
            case "widen":
                options.MaxContentUtf8Bytes = 4_096;
                options.MaxPayloadUtf8Bytes = 8_192;
                options.MaxReadBatchPayloadUtf8Bytes = 8_192;
                options.MaxInFlightPayloadMemoryBytes = 49_152;
                options.ValidatePayloadLimits();
                return;
            case "narrow":
                options.MaxContentUtf8Bytes = 1;
                options.MaxPayloadUtf8Bytes = SqlConversationPayloadCodec.MinimumRequiredPayloadUtf8Bytes;
                options.MaxReadBatchPayloadUtf8Bytes = options.MaxPayloadUtf8Bytes;
                options.MaxInFlightPayloadMemoryBytes = options.ReadPayloadMemoryReservationBytes;
                options.ValidatePayloadLimits();
                return;
            case "invalid":
                options.MaxContentUtf8Bytes = 0;
                options.MaxPayloadUtf8Bytes = 0;
                options.MaxReadBatchPayloadUtf8Bytes = 0;
                options.MaxInFlightPayloadMemoryBytes = 0;
                return;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
    }

    private static SqlServerConversationMemory Store(
        AgentConversationOptions options,
        ConversationPayloadAdmissionGate gate,
        Func<CancellationToken, Task<SqlConnection>> openConnectionAsync) => new(
            "Server=unopened-snapshot-fixture;Database=unopened-snapshot-fixture;Integrated Security=true;Encrypt=true;TrustServerCertificate=false",
            options, gate, NullLogger<SqlServerConversationMemory>.Instance, openConnectionAsync);

    private static ConversationEntry Entry(string content) => new()
    {
        Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
        ConversationId = Guid.Parse("00000000-0000-0000-0000-000000000002"),
        RunId = Guid.Empty,
        Sequence = 1,
        Type = ConversationEntryType.Plan,
        Role = "x",
        RecipientRole = null,
        Content = content,
        Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
    };

    private static async Task AssertGateFullyReleasedAsync(ConversationPayloadAdmissionGate gate)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lease = gate.AcquireAsync(gate.CapacityBytes, cancellation.Token);
        var completedSynchronously = lease.IsCompletedSuccessfully;
        cancellation.Cancel();
        using var released = await lease;
        Assert.True(completedSynchronously);
    }

    private sealed class ConnectionAttemptException : Exception;

    private sealed class PayloadRecord(ConversationEntry entry, string payload) : IConversationPayloadRecord
    {
        public int ReaderCalls { get; private set; }
        public long GetInt64(int ordinal) => ordinal switch
        {
            0 => entry.Sequence,
            2 => payload.Length * 2L,
            _ => throw new ArgumentOutOfRangeException(nameof(ordinal))
        };

        public DateTimeOffset GetDateTimeOffset(int ordinal) => ordinal == 1
            ? entry.Timestamp
            : throw new ArgumentOutOfRangeException(nameof(ordinal));

        public TextReader GetTextReader(int ordinal)
        {
            Assert.Equal(3, ordinal);
            ReaderCalls++;
            return new StringReader(payload);
        }
    }
}
