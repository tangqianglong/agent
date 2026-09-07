using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Conversations;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerConversationPayloadLimitTests
{
    [Fact]
    public async Task AddAsync_ContentAtUtf8Boundary_ReachesConnection()
    {
        var options = CreateOptions(maxContentUtf8Bytes: 8, maxPayloadUtf8Bytes: 1_024, maxBatchUtf8Bytes: 1_024);
        var connectionAttempts = 0;
        var expected = new ConnectionAttemptException();
        var store = CreateStore(options, openConnectionAsync: _ =>
        {
            connectionAttempts++;
            return Task.FromException<SqlConnection>(expected);
        });
        var entry = CreateEntry("éééé");

        var exception = await Assert.ThrowsAsync<ConnectionAttemptException>(
            () => store.AddAsync(entry, CancellationToken.None));

        Assert.Same(expected, exception);
        Assert.Equal(1, connectionAttempts);
    }

    [Fact]
    public async Task AddAsync_ContentOneUtf8ByteOverLimit_FailsBeforeConnection()
    {
        var options = CreateOptions(maxContentUtf8Bytes: 8, maxPayloadUtf8Bytes: 1_024, maxBatchUtf8Bytes: 1_024);
        var connectionAttempts = 0;
        var store = CreateStore(options, openConnectionAsync: _ =>
        {
            connectionAttempts++;
            return Task.FromException<SqlConnection>(new ConnectionAttemptException());
        });
        var entry = CreateEntry("ééééa");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.AddAsync(entry, CancellationToken.None));

        Assert.Contains("Content", exception.Message, StringComparison.Ordinal);
        Assert.Contains("9 > 8 bytes", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, connectionAttempts);
    }

    [Fact]
    public async Task AddAsync_EscapedPayloadOverLimit_FailsBeforeConnection()
    {
        var minimumPayloadBytes = SqlConversationPayloadCodec.MinimumRequiredPayloadUtf8Bytes;
        var options = CreateOptions(
            maxContentUtf8Bytes: 32,
            maxPayloadUtf8Bytes: minimumPayloadBytes,
            maxBatchUtf8Bytes: minimumPayloadBytes);
        var connectionAttempts = 0;
        var store = CreateStore(options, openConnectionAsync: _ =>
        {
            connectionAttempts++;
            return Task.FromException<SqlConnection>(new ConnectionAttemptException());
        });
        var entry = CreateEntry("x");
        entry.Role = new string('\0', 80);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.AddAsync(entry, CancellationToken.None));

        Assert.Contains("serialized payload exceeds", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, connectionAttempts);
    }

    [Fact]
    public async Task AddAsync_SerializationWaitIsCancellationSafeAndDoesNotReachConnection()
    {
        var options = CreateOptions(32, 1_024, 1_024);
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes);
        using var blocker = await gate.AcquireAsync(
            options.MaxInFlightPayloadMemoryBytes,
            CancellationToken.None);
        var connectionAttempts = 0;
        var store = CreateStore(options, gate, _ =>
        {
            connectionAttempts++;
            return Task.FromException<SqlConnection>(new ConnectionAttemptException());
        });
        using var cancellation = new CancellationTokenSource();
        var addTask = store.AddAsync(CreateEntry("x"), cancellation.Token);

        Assert.False(addTask.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => addTask);
        Assert.Equal(0, connectionAttempts);
    }

    [Fact]
    public async Task AddAsync_UndefinedEntryType_FailsBeforeConnection()
    {
        var options = CreateOptions(32, 1_024, 1_024);
        var connectionAttempts = 0;
        var store = CreateStore(options, openConnectionAsync: _ =>
        {
            connectionAttempts++;
            return Task.FromException<SqlConnection>(new ConnectionAttemptException());
        });
        var entry = CreateEntry("x");
        entry.Type = (ConversationEntryType)999;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.AddAsync(entry, CancellationToken.None));

        Assert.Contains("undefined value 999", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, connectionAttempts);
    }

    [Fact]
    public void SerializeForStorage_EnforcesExactPayloadBoundaryAndOneByteOver()
    {
        var entry = CreateEntry(new string('x', 512));
        entry.Sequence = 123;
        entry.Timestamp = DateTimeOffset.Parse("2026-08-19T12:34:56.1234567+08:00");
        var sizingCodec = new SqlConversationPayloadCodec(
            CreateOptions(maxContentUtf8Bytes: 1_024, maxPayloadUtf8Bytes: 4_096, maxBatchUtf8Bytes: 4_096));
        var payload = sizingCodec.SerializeForStorage(entry);
        var payloadUtf8Bytes = Encoding.UTF8.GetByteCount(payload);

        var exactCodec = new SqlConversationPayloadCodec(
            CreateOptions(512, payloadUtf8Bytes, payloadUtf8Bytes));
        var exactPayload = exactCodec.SerializeForStorage(entry);
        var oneByteUnderCodec = new SqlConversationPayloadCodec(
            CreateOptions(512, payloadUtf8Bytes - 1, payloadUtf8Bytes));

        Assert.Equal(payloadUtf8Bytes, Encoding.UTF8.GetByteCount(exactPayload));
        var exception = Assert.Throws<InvalidOperationException>(
            () => oneByteUnderCodec.SerializeForStorage(entry));
        Assert.Contains("serialized payload exceeds", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadStoredEntry_DatalengthOverPerEntryLimit_RejectsBeforeOpeningTextReader()
    {
        var options = CreateOptions(128, 512, 1_024);
        var store = CreateStore(options);
        var record = new TrackingPayloadRecord(
            sequence: 7,
            createdAt: DateTimeOffset.UtcNow,
            payloadNVarCharBytes: 1_026,
            payload: "must-not-be-read");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadEntryAsync(
            store,
            record,
            Guid.NewGuid(),
            Guid.NewGuid(),
            new ConversationPayloadReadBudget(options)));

        Assert.Contains("before materialization", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, record.GetTextReaderCalls);
    }

    [Fact]
    public async Task ReadStoredEntry_DatalengthWouldExceedBatch_RejectsBeforeOpeningTextReader()
    {
        var options = CreateOptions(128, 512, 512);
        var store = CreateStore(options);
        var budget = new ConversationPayloadReadBudget(options);
        budget.RecordMaterializedPayload(496, Guid.NewGuid(), sequence: 1);
        var record = new TrackingPayloadRecord(
            sequence: 2,
            createdAt: DateTimeOffset.UtcNow,
            payloadNVarCharBytes: 34,
            payload: "must-not-be-read");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadEntryAsync(
            store,
            record,
            Guid.NewGuid(),
            Guid.NewGuid(),
            budget));

        Assert.Contains("read batch", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, record.GetTextReaderCalls);
        Assert.Equal(496, budget.MaterializedUtf8Bytes);
    }

    [Fact]
    public async Task ReadStoredEntry_BatchLowerBoundPassesButActualUtf8Exceeds_StopsStreamingEarly()
    {
        var options = CreateOptions(128, 512, 512);
        var store = CreateStore(options);
        var budget = new ConversationPayloadReadBudget(options);
        budget.RecordMaterializedPayload(496, Guid.NewGuid(), sequence: 1);
        var payload = new string('界', 16);
        var record = new TrackingPayloadRecord(
            sequence: 2,
            createdAt: DateTimeOffset.UtcNow,
            payloadNVarCharBytes: Encoding.Unicode.GetByteCount(payload),
            payload);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadEntryAsync(
            store,
            record,
            Guid.NewGuid(),
            Guid.NewGuid(),
            budget));

        Assert.Contains("read batch", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, record.GetTextReaderCalls);
        Assert.InRange(record.CharactersRead, 1, 6);
        Assert.True(record.CharactersRead < payload.Length);
        Assert.Equal(496, budget.MaterializedUtf8Bytes);
    }

    [Fact]
    public async Task ReadStoredEntry_ExactUtf8CountRejectsMultibytePayloadBeforeFullLobRead()
    {
        var options = CreateOptions(128, 512, 1_024);
        var store = CreateStore(options);
        var payload = new string('界', 512);
        var record = new TrackingPayloadRecord(
            sequence: 9,
            createdAt: DateTimeOffset.UtcNow,
            payloadNVarCharBytes: Encoding.Unicode.GetByteCount(payload),
            payload);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadEntryAsync(
            store,
            record,
            Guid.NewGuid(),
            Guid.NewGuid(),
            new ConversationPayloadReadBudget(options)));

        Assert.Contains("> 512 bytes", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, record.GetTextReaderCalls);
        Assert.InRange(record.CharactersRead, 1, 171);
        Assert.True(record.CharactersRead < payload.Length);
    }

    [Fact]
    public async Task ReadStoredEntry_SameInstantWithDifferentOffset_IsRejected()
    {
        var options = CreateOptions(1_024, 4_096, 4_096);
        var store = CreateStore(options);
        var entry = CreateEntry("payload");
        entry.Sequence = 7;
        entry.Timestamp = DateTimeOffset.Parse("2026-08-19T12:34:56.1234567+08:00");
        var payload = new SqlConversationPayloadCodec(options).SerializeForStorage(entry);
        var record = new TrackingPayloadRecord(
            entry.Sequence,
            entry.Timestamp.ToUniversalTime(),
            Encoding.Unicode.GetByteCount(payload),
            payload);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadEntryAsync(
            store,
            record,
            entry.ConversationId,
            entry.Id,
            new ConversationPayloadReadBudget(options)));

        Assert.Contains("metadata does not match", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("6")]
    [InlineData("\"UnknownConversationType\"")]
    public async Task ReadStoredEntry_IntegerOrUnknownEnum_IsRejected(string serializedType)
    {
        var options = CreateOptions(1_024, 4_096, 4_096);
        var store = CreateStore(options);
        var entry = CreateEntry("payload");
        entry.Sequence = 11;
        entry.Timestamp = DateTimeOffset.Parse("2026-08-19T12:34:56.1234567+08:00");
        var payload = new SqlConversationPayloadCodec(options).SerializeForStorage(entry);
        var invalidPayload = payload.Replace(
            "\"type\":\"AgentMessage\"",
            $"\"type\":{serializedType}",
            StringComparison.Ordinal);
        Assert.NotEqual(payload, invalidPayload);
        var record = new TrackingPayloadRecord(
            entry.Sequence,
            entry.Timestamp,
            Encoding.Unicode.GetByteCount(invalidPayload),
            invalidPayload);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadEntryAsync(
            store,
            record,
            entry.ConversationId,
            entry.Id,
            new ConversationPayloadReadBudget(options)));

        Assert.Contains("payload is invalid", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadStoredEntry_CancellationInterruptsStreamingLobRead()
    {
        var options = CreateOptions(1_024, 4_096, 4_096);
        var store = CreateStore(options);
        var record = new BlockingPayloadRecord(sequence: 5, createdAt: DateTimeOffset.UtcNow);
        using var cancellation = new CancellationTokenSource();
        var readTask = ReadEntryAsync(
            store,
            record,
            Guid.NewGuid(),
            Guid.NewGuid(),
            new ConversationPayloadReadBudget(options),
            cancellation.Token);

        await record.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask);
    }

    [Fact]
    public void OptionsValidation_MinimumPayloadUsesActualProductionCodec()
    {
        var minimumPayloadBytes = SqlConversationPayloadCodec.MinimumRequiredPayloadUtf8Bytes;
        var exactOptions = CreateOptions(1, minimumPayloadBytes, minimumPayloadBytes);
        exactOptions.ValidatePayloadLimits();
        var codec = new SqlConversationPayloadCodec(exactOptions);
        codec.PreflightInsert(SqlConversationPayloadCodec.CreateMinimumPayloadValidationEntry());

        var tooSmall = CreateOptions(1, minimumPayloadBytes - 1, minimumPayloadBytes);
        var exception = Assert.Throws<InvalidOperationException>(tooSmall.ValidatePayloadLimits);

        Assert.Contains("MaxPayloadUtf8Bytes", exception.Message, StringComparison.Ordinal);
        Assert.Contains(minimumPayloadBytes.ToString(), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsValidation_RejectsInsufficientProcessMemoryEnvelope()
    {
        var options = CreateOptions(1_024, 4_096, 8_192);
        options.MaxInFlightPayloadMemoryBytes = options.ReadPayloadMemoryReservationBytes - 1;

        var exception = Assert.Throws<InvalidOperationException>(options.ValidatePayloadLimits);

        Assert.Contains("MaxInFlightPayloadMemoryBytes", exception.Message, StringComparison.Ordinal);
        Assert.Contains("read-batch", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProgramStartup_RejectsInvalidConversationPayloadLimitRelationship()
    {
        using var baseFactory = new TestWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentConversations:MaxContentUtf8Bytes"] = "1024",
                    ["AgentConversations:MaxPayloadUtf8Bytes"] = "256",
                    ["AgentConversations:MaxReadBatchPayloadUtf8Bytes"] = "1024"
                }));
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "AgentConversations payload byte limits are invalid",
            FlattenExceptionMessages(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProgramDi_RegistersOneProcessWideConversationPayloadGate()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        var first = factory.Services.GetRequiredService<ConversationPayloadAdmissionGate>();
        var second = factory.Services.GetRequiredService<ConversationPayloadAdmissionGate>();
        var options = factory.Services.GetRequiredService<AgentConversationOptions>();

        Assert.Same(first, second);
        Assert.Equal(options.MaxInFlightPayloadMemoryBytes, first.CapacityBytes);
    }

    [Fact]
    public void OptionsValidation_RejectsConfiguredSafetyEnvelopePlusOne()
    {
        var options = CreateOptions(
            AgentConversationOptions.MaximumConfiguredContentUtf8Bytes,
            AgentConversationOptions.MaximumConfiguredPayloadUtf8Bytes,
            AgentConversationOptions.MaximumConfiguredReadBatchPayloadUtf8Bytes);
        options.ValidatePayloadLimits();
        options.MaxReadBatchPayloadUtf8Bytes++;

        var exception = Assert.Throws<InvalidOperationException>(options.ValidatePayloadLimits);

        Assert.Contains("MaxReadBatchPayloadUtf8Bytes", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConversationPayloadAdmissionGate_IsStrictFifo()
    {
        var gate = new ConversationPayloadAdmissionGate(10);
        using var first = await gate.AcquireAsync(10, CancellationToken.None);
        var secondTask = gate.AcquireAsync(9, CancellationToken.None).AsTask();
        var thirdTask = gate.AcquireAsync(2, CancellationToken.None).AsTask();

        Assert.False(secondTask.IsCompleted);
        Assert.False(thirdTask.IsCompleted);
        first.Dispose();

        using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(thirdTask.IsCompleted);
        second.Dispose();

        using var third = await thirdTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ConversationPayloadAdmissionGate_CancelledHeadDispatchesNextWaiter()
    {
        var gate = new ConversationPayloadAdmissionGate(10);
        using var held = await gate.AcquireAsync(8, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var cancelledHead = gate.AcquireAsync(5, cancellation.Token).AsTask();
        var next = gate.AcquireAsync(2, CancellationToken.None).AsTask();

        Assert.False(next.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledHead);
        using var nextLease = await next.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ConversationPayloadAdmissionGate_RejectsWeightBeyondCapacity()
    {
        var gate = new ConversationPayloadAdmissionGate(10);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => gate.AcquireAsync(11, CancellationToken.None).AsTask());
    }

    private static AgentConversationOptions CreateOptions(
        int maxContentUtf8Bytes,
        int maxPayloadUtf8Bytes,
        int maxBatchUtf8Bytes) => new()
        {
            Provider = "SqlServer",
            MaxContentUtf8Bytes = maxContentUtf8Bytes,
            MaxPayloadUtf8Bytes = maxPayloadUtf8Bytes,
            MaxReadBatchPayloadUtf8Bytes = maxBatchUtf8Bytes,
            MaxInFlightPayloadMemoryBytes = checked(
                (long)maxBatchUtf8Bytes * AgentConversationOptions.PayloadMemoryReservationMultiplier)
        };

    private static SqlServerConversationMemory CreateStore(
        AgentConversationOptions options,
        ConversationPayloadAdmissionGate? payloadAdmissionGate = null,
        Func<CancellationToken, Task<SqlConnection>>? openConnectionAsync = null) =>
        new(
            "Server=payload-limit-test;Database=payload-limit-test;Integrated Security=true;TrustServerCertificate=true",
            options,
            payloadAdmissionGate ?? new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes),
            NullLogger<SqlServerConversationMemory>.Instance,
            openConnectionAsync ?? (_ => Task.FromException<SqlConnection>(new ConnectionAttemptException())));

    private static Task<ConversationEntry> ReadEntryAsync(
        SqlServerConversationMemory store,
        IConversationPayloadRecord record,
        Guid conversationId,
        Guid entryId,
        ConversationPayloadReadBudget readBudget,
        CancellationToken cancellationToken = default) =>
        store.ReadStoredEntryAsync(
            record,
            conversationId,
            entryId,
            sequenceOrdinal: 0,
            createdAtOrdinal: 1,
            payloadLengthOrdinal: 2,
            payloadOrdinal: 3,
            readBudget,
            cancellationToken);

    private static ConversationEntry CreateEntry(string content) => new()
    {
        Id = Guid.NewGuid(),
        ConversationId = Guid.NewGuid(),
        RunId = Guid.NewGuid(),
        Type = ConversationEntryType.AgentMessage,
        Role = "Writer",
        RecipientRole = "Reader",
        Content = content
    };

    private static string FlattenExceptionMessages(Exception exception)
    {
        var messages = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
            messages.Add(current.Message);
        return string.Join(" | ", messages);
    }

    private sealed class TrackingPayloadRecord(
        long sequence,
        DateTimeOffset createdAt,
        long payloadNVarCharBytes,
        string payload) : IConversationPayloadRecord
    {
        public int GetTextReaderCalls { get; private set; }
        public int CharactersRead { get; private set; }

        public long GetInt64(int ordinal) => ordinal switch
        {
            0 => sequence,
            2 => payloadNVarCharBytes,
            _ => throw new InvalidOperationException($"Unexpected Int64 ordinal {ordinal}.")
        };

        public DateTimeOffset GetDateTimeOffset(int ordinal) => ordinal == 1
            ? createdAt
            : throw new InvalidOperationException($"Unexpected DateTimeOffset ordinal {ordinal}.");

        public TextReader GetTextReader(int ordinal)
        {
            if (ordinal != 3)
                throw new InvalidOperationException($"Unexpected text ordinal {ordinal}.");
            GetTextReaderCalls++;
            return new TrackingTextReader(payload, this);
        }

        private sealed class TrackingTextReader(
            string value,
            TrackingPayloadRecord owner) : StringReader(value)
        {
            public override async ValueTask<int> ReadAsync(
                Memory<char> buffer,
                CancellationToken cancellationToken = default)
            {
                var count = await base.ReadAsync(buffer, cancellationToken);
                owner.CharactersRead += count;
                return count;
            }
        }
    }

    private sealed class BlockingPayloadRecord(
        long sequence,
        DateTimeOffset createdAt) : IConversationPayloadRecord
    {
        public TaskCompletionSource ReadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long GetInt64(int ordinal) => ordinal switch
        {
            0 => sequence,
            2 => 2,
            _ => throw new InvalidOperationException($"Unexpected Int64 ordinal {ordinal}.")
        };

        public DateTimeOffset GetDateTimeOffset(int ordinal) => ordinal == 1
            ? createdAt
            : throw new InvalidOperationException($"Unexpected DateTimeOffset ordinal {ordinal}.");

        public TextReader GetTextReader(int ordinal)
        {
            if (ordinal != 3)
                throw new InvalidOperationException($"Unexpected text ordinal {ordinal}.");
            return new BlockingTextReader(ReadStarted);
        }

        private sealed class BlockingTextReader(TaskCompletionSource readStarted) : TextReader
        {
            public override async ValueTask<int> ReadAsync(
                Memory<char> buffer,
                CancellationToken cancellationToken = default)
            {
                readStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
        }
    }

    private sealed class ConnectionAttemptException : Exception;
}
