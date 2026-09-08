using System.Data;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerJobPayloadStreamingTests
{
    private const string Canary = "PRIVATE_SQL_STREAM_529";
    private static readonly AgentResourceOwner Owner = new(new string('a', 64), new string('b', 64));
    private static readonly JsonSerializerOptions WriterOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static IEnumerable<object[]> ChunkCases()
    {
        foreach (var token in new[] { "x", "é", "汉", "🙂", "汉🙂xé" })
            foreach (var chunk in new[] { 1, 2, 7, 4_096 }) yield return [token, chunk];
    }

    [Theory]
    [MemberData(nameof(ChunkCases))]
    public async Task Reader_ExactUtf8Boundary_PreservesEveryCodeUnitAcrossChunks(string token, int chunk)
    {
        var payload = string.Concat(Enumerable.Repeat(token, 2_048));
        var bytes = Encoding.UTF8.GetByteCount(payload);
        using var reader = new TrackingReader(payload, chunk);
        var actual = await SqlAgentJobPayloadCodec.ReadAsync(reader, bytes, CancellationToken.None);
        Assert.Equal(payload, actual);
        Assert.Equal(payload.Length, reader.CharactersRead);
        Assert.Equal(0, reader.DisposeCalls); // The codec does not own a caller-provided reader.
        SqlAgentJobPayloadCodec.Validate(actual, bytes);
        Assert.Throws<JsonException>(() => SqlAgentJobPayloadCodec.Validate(actual, bytes - 1));
    }

    [Theory]
    [MemberData(nameof(ChunkCases))]
    public async Task Reader_OverLimit_StopsBeforeConsumingTheLobAndDoesNotLeakText(string token, int chunk)
    {
        var payload = Canary + string.Concat(Enumerable.Repeat(token, 20_000));
        using var reader = new TrackingReader(payload, chunk);
        var exception = await Assert.ThrowsAsync<JsonException>(async () =>
            await SqlAgentJobPayloadCodec.ReadAsync(reader, 64, CancellationToken.None));
        Assert.True(reader.CharactersRead <= 66, $"Unexpectedly consumed {reader.CharactersRead} characters.");
        Assert.True(reader.CharactersRead < payload.Length);
        Assert.DoesNotContain(Canary, exception.ToString(), StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
        Assert.Empty(exception.Data);
        Assert.Equal(0, reader.DisposeCalls);
    }

    [Theory]
    [InlineData("lone-high")]
    [InlineData("lone-low")]
    [InlineData("interior-high")]
    [InlineData("trailing-high")]
    public async Task Reader_InvalidUtf16_IsNotSilentlyReplaced(string shape)
    {
        // Keep malformed UTF-16 out of discovery/serialization; construct it at runtime.
        var invalid = shape switch
        {
            "lone-high" => new string((char)0xD800, 1),
            "lone-low" => new string((char)0xDC00, 1),
            "interior-high" => "a" + (char)0xD800 + "x",
            "trailing-high" => "a" + (char)0xD800,
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        Assert.Throws<EncoderFallbackException>(() => new UTF8Encoding(false, true).GetByteCount(invalid));
        using var reader = new TrackingReader(Canary + invalid, 1);
        var error = await Assert.ThrowsAsync<JsonException>(async () =>
            await SqlAgentJobPayloadCodec.ReadAsync(reader, 1_024, CancellationToken.None));
        Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
        Assert.Throws<JsonException>(() => SqlAgentJobPayloadCodec.Validate(Canary + invalid, 1_024));
        using var healthy = new TrackingReader("healthy🙂", 1);
        Assert.Equal("healthy🙂", await SqlAgentJobPayloadCodec.ReadAsync(healthy, 64, CancellationToken.None));
    }

    [Fact]
    public async Task Reader_PreCancelledToken_DoesNotRead()
    {
        using var reader = new TrackingReader("not-read", 1);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await SqlAgentJobPayloadCodec.ReadAsync(reader, 64, cancellation.Token));
        Assert.Equal(0, reader.ReadCalls);
    }

    [Fact]
    public async Task Reader_CancellationInterruptsPendingRead()
    {
        using var cancellation = new CancellationTokenSource();
        using var reader = new BlockingReader();
        var pending = SqlAgentJobPayloadCodec.ReadAsync(reader, 64, cancellation.Token).AsTask();
        Assert.True(reader.Entered);
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        using var healthy = new TrackingReader("recovery", 1);
        Assert.Equal("recovery", await SqlAgentJobPayloadCodec.ReadAsync(healthy, 64, CancellationToken.None));
    }

    [Theory]
    [InlineData("job", "ascii")]
    [InlineData("job", "unicode")]
    [InlineData("job", "escaped")]
    [InlineData("event", "ascii")]
    [InlineData("event", "unicode")]
    [InlineData("event", "escaped")]
    public void StoreWriter_ExactLimitAndOneOverUseUnchangedStorageBytes(string route, string shape)
    {
        var value = Value(route, shape);
        var wire = JsonSerializer.Serialize(value, value.GetType(), WriterOptions);
        var bytes = Encoding.UTF8.GetByteCount(wire);
        var options = Options(route, bytes);
        var exact = Store(options);
        Assert.Equal(wire, StoreWire(exact, route, value));
        // The options object is caller-owned and mutable; active stores own captured values.
        if (route == "job") options.MaxJobPayloadUtf8Bytes = 1;
        else options.MaxEventPayloadUtf8Bytes = 1;
        Assert.Equal(wire, StoreWire(exact, route, value));
        var limited = Store(Options(route, bytes - 1));
        var error = Assert.Throws<InvalidOperationException>(() => StoreWire(limited, route, value));
        Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
        var healthy = Value(route, "base");
        Assert.Equal(JsonSerializer.Serialize(healthy, healthy.GetType(), WriterOptions), StoreWire(limited, route, healthy));
        if (value is AgentRunJob job)
        {
            var snapshot = new AgentJobSnapshot(job, []) { Owner = Owner };
            typeof(SqlServerAgentJobStore).GetMethod("ValidateSnapshot", BindingFlags.Static | BindingFlags.NonPublic)!
                .CreateDelegate<Action<AgentJobSnapshot>>()(snapshot);
            using var command = new SqlCommand();
            typeof(SqlServerAgentJobStore).GetMethod("AddSnapshotParameters", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<Action<SqlCommand, AgentJobSnapshot, bool>>(exact)(command, snapshot, true);
            Assert.Equal(wire, command.Parameters["@Payload"].Value);
            Assert.Equal(Owner.TenantIdSha256, command.Parameters["@TenantIdSha256"].Value);
            Assert.Equal(Owner.PrincipalIdSha256, command.Parameters["@PrincipalIdSha256"].Value);
        }
    }

    [Theory]
    [InlineData("job")]
    [InlineData("event")]
    public void Store_DoesNotObserveInvalidCallerOptionMutation(string route)
    {
        var options = Options(route, 4_096);
        var store = Store(options);
        if (route == "job") options.MaxJobPayloadUtf8Bytes = -1;
        else options.MaxEventPayloadUtf8Bytes = -1;
        var small = Value(route, "base");
        Assert.Equal(JsonSerializer.Serialize(small, small.GetType(), WriterOptions), StoreWire(store, route, small));
        Assert.Throws<ArgumentOutOfRangeException>(() => Store(options));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeaseClaimReader_UsesTheSuppliedByteEnvelopeWithoutChangingResponseProtocol(bool over)
    {
        var payload = "{\"private\":\"" + Canary + string.Concat(Enumerable.Repeat("汉🙂", 300)) + "\"}";
        var bytes = Encoding.UTF8.GetByteCount(payload);
        using var table = ClaimTable(payload);
        using var reader = table.CreateDataReader();
        if (over)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(reader, CancellationToken.None, bytes - 1));
            Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
            Assert.Null(error.InnerException);
        }
        else
        {
            var result = await SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(reader, CancellationToken.None, bytes);
            Assert.NotNull(result);
            Assert.Equal(payload, result.Payload);
            Assert.Equal(Owner, result.Owner);
            Assert.Equal(5, result.FencingToken);
            Assert.Equal(4, result.PreviousFencingToken);
            Assert.Equal("worker-529", result.LeaseOwner);
            Assert.Null(result.DecisionIdempotency);
        }
    }

    private static AgentJobOptions Options(string route, int bytes) => new()
    {
        MaxJobPayloadUtf8Bytes = route == "job" ? bytes : 4_000_000,
        MaxEventPayloadUtf8Bytes = route == "event" ? bytes : 4_000_000
    };

    private static SqlServerAgentJobStore Store(AgentJobOptions options) => SqlServerAgentJobStore.CreateReadOnly(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgent"] = "Server=unopened.invalid;Database=NoDatabaseAccess;Integrated Security=true;Connect Timeout=1",
            ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
        }).Build(),
        new FileAgentJobStore(Path.Combine(Path.GetTempPath(), "sql-stream-529-unopened"), NullLogger<FileAgentJobStore>.Instance),
        NullLogger<SqlServerAgentJobStore>.Instance, options);

    private static string StoreWire(SqlServerAgentJobStore store, string route, object value) => route == "job"
        ? typeof(SqlServerAgentJobStore).GetMethod("SerializeJobPayload", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<AgentRunJob, string>>(store)((AgentRunJob)value)
        : typeof(SqlServerAgentJobStore).GetMethod("SerializeEventPayload", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<AgentJobEvent, string>>(store)((AgentJobEvent)value);

    private static object Value(string route, string shape)
    {
        var content = shape switch
        {
            "base" => "healthy",
            "ascii" => Canary + new string('x', 2_048),
            "unicode" => Canary + string.Concat(Enumerable.Repeat("汉🙂", 512)),
            "escaped" => Canary + new string('\n', 2_048),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        var timestamp = new DateTimeOffset(2026, 9, 8, 10, 0, 0, TimeSpan.Zero);
        var jobId = Guid.Parse("1c2a854c-3be2-42ee-bc5a-46900c9fd7d1");
        return route == "job" ? new AgentRunJob
        {
            JobId = jobId,
            Request = new AgentRunRequest { Task = content, ProjectPath = "workspace", SourceIdentity = "source", ResourceOwner = Owner },
            Status = AgentJobStatus.Queued,
            CreatedAt = timestamp
        } : new AgentJobEvent
        {
            JobId = jobId,
            Sequence = 7,
            Progress = new AgentRunProgress { Message = content, EventType = "log", Timestamp = timestamp }
        };
    }

    private static DataTable ClaimTable(string payload)
    {
        var table = new DataTable();
        foreach (var (name, type) in new (string, Type)[]
        {
            ("JobId", typeof(Guid)), ("TenantIdSha256", typeof(string)), ("PrincipalIdSha256", typeof(string)),
            ("Status", typeof(byte)), ("Payload", typeof(string)), ("LeaseOwner", typeof(string)),
            ("PreviousFencingToken", typeof(long)), ("FencingToken", typeof(long)),
            ("LeaseIssuedAt", typeof(DateTimeOffset)), ("LeaseExpiresAt", typeof(DateTimeOffset)),
            ("CancellationRequested", typeof(bool)), ("ParentJobId", typeof(Guid)),
            ("DecisionIdempotencyKeyHash", typeof(string)), ("DecisionIdempotencyRequestHash", typeof(string))
        }) table.Columns.Add(name, type);
        var timestamp = new DateTimeOffset(2026, 9, 8, 10, 0, 0, TimeSpan.Zero);
        table.Rows.Add(Guid.Parse("1c2a854c-3be2-42ee-bc5a-46900c9fd7d1"), Owner.TenantIdSha256, Owner.PrincipalIdSha256,
            (byte)AgentJobStatus.Running, payload, "worker-529", 4L, 5L, timestamp, timestamp.AddMinutes(1), false,
            DBNull.Value, DBNull.Value, DBNull.Value);
        return table;
    }

    private sealed class TrackingReader(string text, int chunk) : TextReader
    {
        public int CharactersRead { get; private set; }
        public int ReadCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCalls++;
            var count = Math.Min(Math.Min(chunk, buffer.Length), text.Length - CharactersRead);
            text.AsMemory(CharactersRead, count).CopyTo(buffer);
            CharactersRead += count;
            return ValueTask.FromResult(count);
        }
        protected override void Dispose(bool disposing) { if (disposing) DisposeCalls++; base.Dispose(disposing); }
    }

    private sealed class BlockingReader : TextReader
    {
        public bool Entered { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            Entered = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
