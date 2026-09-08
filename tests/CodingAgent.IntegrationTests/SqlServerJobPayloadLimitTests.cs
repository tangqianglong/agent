using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

// Existing store entry points; no database connection or legacy file initialization.
public sealed class SqlServerJobPayloadLimitTests(ITestOutputHelper output)
{
    private const string Canary = "PRIVATE_SQL_PAYLOAD_LIMIT_529";
    private static readonly Guid JobId = Guid.Parse("998a3d86-9b3c-4a5c-8cce-5f7905ed8197");
    private static readonly Guid PayloadId = Guid.Parse("742c5f06-0d2f-46b2-aa5a-3b8d1da41e80");
    private static readonly AgentResourceOwner Owner = new(new string('a', 64), new string('b', 64));
    private static readonly DateTimeOffset Timestamp = DateTimeOffset.Parse("2026-09-08T10:00:00+00:00", CultureInfo.InvariantCulture);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static IEnumerable<object[]> PayloadCases()
    {
        foreach (var route in new[] { "job", "event" })
            foreach (var shape in new[] { "ascii", "unicode", "escaped", "whitespace", "array" })
                yield return [route, shape];
    }

    [Theory]
    [MemberData(nameof(PayloadCases))]
    public void Restore_OneUtf8ByteOverLimit_FailsClosedWithoutPrivateDiagnosticsAndRecovers(string route, string shape)
    {
        var payload = Payload(route, shape);
        var bytes = Encoding.UTF8.GetByteCount(payload);
        var fixture = new Fixture(route, bytes - 1);
        var healthy = Payload(route, "base");
        Assert.True(Encoding.UTF8.GetByteCount(healthy) < bytes - 1);
        var expected = Expected(route, payload); // Independently decode the full valid fixture first.
        Assert.NotNull(expected);
        Assert.Equal(Expected(route, healthy), Serialize(fixture.Restore(route, healthy)));
        Projection("before-" + shape, route, fixture.Restore(route, healthy));
        fixture.Logger.Rows.Clear();

        var exception = Assert.Throws<InvalidOperationException>(() => fixture.Restore(route, payload));

        Assert.Contains("invalid payload", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(exception.InnerException);
        Assert.Empty(exception.Data);
        Assert.DoesNotContain(Canary, exception.ToString(), StringComparison.Ordinal);
        var row = Assert.Single(fixture.Logger.Rows);
        Assert.Equal(LogLevel.Error, row.Level);
        Assert.Null(row.Error);
        Assert.DoesNotContain(Canary, row.Message, StringComparison.Ordinal);
        fixture.Logger.Rows.Clear();
        var restored = fixture.Restore(route, healthy);
        Assert.Equal(Expected(route, healthy), Serialize(restored));
        Assert.Empty(fixture.Logger.Rows);
        Projection("recovered-" + shape, route, restored);
    }

    [Theory]
    [MemberData(nameof(PayloadCases))]
    public void Restore_ExactUtf8BoundaryAndOneByteOfHeadroom_PreserveFullProjection(string route, string shape)
    {
        var payload = Payload(route, shape);
        var bytes = Encoding.UTF8.GetByteCount(payload);
        if (shape == "unicode") Assert.True(bytes > payload.Length);
        foreach (var headroom in new[] { 0, 1 })
        {
            var fixture = new Fixture(route, bytes + headroom);
            var actual = fixture.Restore(route, payload);
            Assert.Equal(Expected(route, payload), Serialize(actual));
            Assert.Empty(fixture.Logger.Rows);
            Projection($"boundary-{shape}-{headroom}", route, actual);
        }
    }

    [Theory]
    [InlineData("ascii")]
    [InlineData("unicode")]
    [InlineData("escaped")]
    public void SnapshotWriter_OneByteOverLimit_FailsBeforeBindingPayloadAndRecovers(string shape)
    {
        var snapshot = Snapshot(shape);
        var wire = StorageWire(snapshot.Job);
        var bytes = Encoding.UTF8.GetByteCount(wire);
        var fixture = new Fixture("job", bytes - 1);
        using var rejected = new SqlCommand();
        var exception = Assert.Throws<InvalidOperationException>(() => fixture.Bind(rejected, snapshot, true));
        Assert.DoesNotContain(Canary, exception.ToString(), StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
        Assert.False(rejected.Parameters.Contains("@Payload"));
        using var healthy = new SqlCommand();
        var small = Snapshot("base");
        fixture.Bind(healthy, small, false);
        Assert.Equal(StorageWire(small.Job), Assert.IsType<string>(healthy.Parameters["@Payload"].Value));
        Assert.False(healthy.Parameters.Contains("@CreatedAt"));
        Assert.Empty(fixture.Logger.Rows);
        Projection("writer-recovered-" + shape, "job", small.Job);
    }

    [Theory]
    [InlineData("ascii")]
    [InlineData("unicode")]
    [InlineData("escaped")]
    public void SnapshotWriter_ExactBoundaryPreservesLegacyBytesAndSqlMetadata(string shape)
    {
        var snapshot = Snapshot(shape);
        var expected = StorageWire(snapshot.Job);
        var fixture = new Fixture("job", Encoding.UTF8.GetByteCount(expected));
        using var command = new SqlCommand();
        fixture.Bind(command, snapshot, true);
        Assert.Equal(expected, Assert.IsType<string>(command.Parameters["@Payload"].Value));
        Assert.Equal(snapshot.Job.JobId, command.Parameters["@JobId"].Value);
        Assert.Equal((int)snapshot.Job.Status, command.Parameters["@Status"].Value);
        Assert.Equal(snapshot.Job.CreatedAt, command.Parameters["@CreatedAt"].Value);
        Assert.Empty(fixture.Logger.Rows);
        Projection("writer-exact-" + shape, "job", snapshot.Job);
    }

    [Theory]
    [InlineData("job")]
    [InlineData("event")]
    public void Constructor_CapturesConfiguredLimitsAndOtherPayloadKindRemainsIndependent(string route)
    {
        var payload = Payload(route, "unicode");
        var bytes = Encoding.UTF8.GetByteCount(payload);
        var fixture = new Fixture(route, bytes - 1);
        fixture.Configuration[Key(route)] = "4000000";
        var otherRoute = route == "job" ? "event" : "job";
        var otherPayload = Payload(otherRoute, "unicode");
        Assert.Equal(Expected(otherRoute, otherPayload), Serialize(fixture.Restore(otherRoute, otherPayload)));
        Assert.Throws<InvalidOperationException>(() => fixture.Restore(route, payload));
        fixture.Configuration[Key(route)] = "1";
        var healthy = Payload(route, "base");
        Assert.Equal(Expected(route, healthy), Serialize(fixture.Restore(route, healthy)));
    }

    [Theory]
    [InlineData("job", "0")]
    [InlineData("job", "-1")]
    [InlineData("job", "32000001")]
    [InlineData("event", "0")]
    [InlineData("event", "-1")]
    [InlineData("event", "8000001")]
    public void Constructor_InvalidPayloadEnvelope_FailsBeforeStorageInitialization(string route, string limit)
    {
        var configuration = Configuration(route, limit);
        var exception = Assert.ThrowsAny<ArgumentException>(() => CreateStore(configuration, new RecordingLogger()));
        Assert.DoesNotContain(Canary, exception.ToString(), StringComparison.Ordinal);
    }

    private void Projection(string shape, string route, object value) => output.WriteLine(
        $"SQLLIMIT529_HEALTHY shape={shape} route={route} sha256={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Serialize(value))))}");

    private static string Key(string route) => "AgentJobs:" + (route == "job" ? "MaxJobPayloadUtf8Bytes" : "MaxEventPayloadUtf8Bytes");
    private static string Serialize(object value) => JsonSerializer.Serialize(value, value.GetType(), Web);
    private static string StorageWire(AgentRunJob value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(Web) { WriteIndented = true });

    private static string Expected(string route, string payload)
    {
        if (route == "job")
        {
            var job = JsonSerializer.Deserialize<AgentRunJob>(payload, Web)!;
            job.JobId = JobId;
            job.Status = AgentJobStatus.Running;
            job.CancellationRequested = true;
            job.NextAttemptAt = Timestamp.AddMinutes(1);
            job.Request.ResourceOwner = Owner;
            if (job.Result is not null) job.Result.ResourceOwner = Owner;
            return Serialize(job);
        }
        var item = JsonSerializer.Deserialize<AgentJobEvent>(payload, Web)!;
        item.JobId = JobId;
        item.Sequence = 42;
        return Serialize(item);
    }

    private static AgentJobSnapshot Snapshot(string shape)
    {
        var content = shape switch
        {
            "base" => "healthy",
            "ascii" => Canary + new string('x', 2_048),
            "unicode" => Canary + string.Concat(Enumerable.Repeat("汉🙂", 512)),
            "escaped" => Canary + new string('\n', 2_048),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        return new AgentJobSnapshot(new AgentRunJob
        {
            JobId = PayloadId,
            Request = new AgentRunRequest { Task = content, ProjectPath = "workspace", SourceIdentity = "source", ResourceOwner = Owner },
            CurrentMessage = "healthy",
            Status = AgentJobStatus.Queued,
            CreatedAt = Timestamp
        }, []);
    }

    private static string Payload(string route, string shape)
    {
        var wire = route == "job" ? Serialize(Snapshot("base").Job) : Serialize(new AgentJobEvent
        {
            JobId = PayloadId,
            Sequence = 7,
            Progress = new AgentRunProgress { Message = "healthy", EventType = "log", Timestamp = Timestamp }
        });
        var extension = shape switch
        {
            "base" => null,
            "ascii" => JsonSerializer.Serialize(Canary + new string('x', 2_048)),
            "unicode" => "\"" + Canary + string.Concat(Enumerable.Repeat("汉🙂", 512)) + "\"",
            "escaped" => "\"" + Canary + string.Concat(Enumerable.Repeat("\\u0061", 512)) + "\"",
            "array" => "[" + string.Join(",", Enumerable.Repeat("{\"key\":\"" + Canary + "\"}", 64)) + "]",
            "whitespace" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        if (shape == "whitespace") return new string(' ', 2_048) + wire + "\r\n\t";
        return extension is null ? wire : "{\"future\":" + extension + "," + wire[1..];
    }

    private static IConfigurationRoot Configuration(string route, string limit) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgent"] = "Server=unopened.invalid;Database=NoDatabaseAccess;Integrated Security=true;Connect Timeout=1",
            ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false",
            ["AgentJobs:MaxJobPayloadUtf8Bytes"] = route == "job" ? limit : "4000000",
            ["AgentJobs:MaxEventPayloadUtf8Bytes"] = route == "event" ? limit : "4000000"
        }).Build();

    private static SqlServerAgentJobStore CreateStore(IConfiguration configuration, RecordingLogger logger) =>
        SqlServerAgentJobStore.CreateReadOnly(configuration,
            new FileAgentJobStore(Path.Combine(Path.GetTempPath(), "sql-payload-529-unopened"), NullLogger<FileAgentJobStore>.Instance), logger);

    private sealed class Fixture
    {
        private delegate AgentRunJob JobReader(Guid jobId, AgentResourceOwner owner, byte status, string payload,
            bool cancelled, DateTimeOffset? nextAttemptAt, Guid? parentJobId);
        private delegate AgentJobEvent EventReader(Guid jobId, long sequence, string payload);
        public RecordingLogger Logger { get; } = new();
        public IConfigurationRoot Configuration { get; }
        private JobReader Job { get; }
        private EventReader Event { get; }
        public Action<SqlCommand, AgentJobSnapshot, bool> Bind { get; }

        public Fixture(string route, int limit)
        {
            Configuration = SqlServerJobPayloadLimitTests.Configuration(route, limit.ToString(CultureInfo.InvariantCulture));
            var store = CreateStore(Configuration, Logger);
            Job = typeof(SqlServerAgentJobStore).GetMethod("DeserializeJob", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<JobReader>(store);
            Event = typeof(SqlServerAgentJobStore).GetMethod("DeserializeEvent", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<EventReader>(store);
            Bind = typeof(SqlServerAgentJobStore).GetMethod("AddSnapshotParameters", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Action<SqlCommand, AgentJobSnapshot, bool>>(store);
        }

        public object Restore(string route, string payload) => route == "job"
            ? Job(JobId, Owner, (byte)AgentJobStatus.Running, payload, true, Timestamp.AddMinutes(1), null)
            : Event(JobId, 42, payload);
    }

    private sealed class RecordingLogger : ILogger<SqlServerAgentJobStore>
    {
        public List<(LogLevel Level, string Message, Exception? Error)> Rows { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Rows.Add((logLevel, formatter(state, exception), exception));
    }
}
