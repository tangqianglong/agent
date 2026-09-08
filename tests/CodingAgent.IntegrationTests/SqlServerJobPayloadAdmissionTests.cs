using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

// Actual SQL-store restoration entry points, exercised without opening a database connection.
public sealed class SqlServerJobPayloadAdmissionTests(ITestOutputHelper output)
{
    private const string Canary = "PRIVATE_SQL_PAYLOAD_521";
    private static readonly Guid JobId = Guid.Parse("23924b8a-1ee2-43a4-a806-7c3abc8a4613");
    private static readonly Guid ParentId = Guid.Parse("8ab3e1d8-9479-4c0d-a52f-160c58e7e50d");
    private static readonly DateTimeOffset Timestamp = DateTimeOffset.Parse("2026-09-08T05:00:00+00:00");
    private static readonly AgentResourceOwner Owner = new(new string('a', 64), new string('b', 64));
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static IEnumerable<object[]> RejectedCases()
    {
        foreach (var mode in new[]
        {
            "root-object", "root-scalar", "root-alias", "root-escaped", "nested-scalar", "nested-alias",
            "nested-escaped", "unknown-root", "unknown-nested", "unknown-array", "unknown-escaped",
            "readonly-or-ignored", "null-container", "wrong-container", "null-root", "array-root", "malformed"
        })
            foreach (var route in new[] { "job", "event" }) yield return [mode, route];
    }

    [Theory]
    [MemberData(nameof(RejectedCases))]
    public void AmbiguousOrInvalidPayloadCannotRestoreOrLeakParserDetails(string mode, string route)
    {
        var fixture = new RestoreFixture();
        var payload = RejectedPayload(mode, route);
        var original = payload;
        var error = Record.Exception(() => fixture.Restore(route, payload));
        output.WriteLine($"SQLPAYLOAD521_REJECT mode={mode} route={route} error={error?.GetType().Name ?? "none"}");
        Assert.Equal(original, payload);
        var invalid = Assert.IsType<InvalidOperationException>(error);
        Assert.Null(invalid.InnerException);
        Assert.Empty(invalid.Data);
        Assert.DoesNotContain(Canary, invalid.ToString(), StringComparison.Ordinal);
        var log = Assert.Single(fixture.Logger.Rows);
        Assert.Equal(LogLevel.Error, log.Level);
        Assert.Null(log.Error);
        Assert.DoesNotContain(Canary, log.Message, StringComparison.Ordinal);
        Assert.Contains("invalid payload", invalid.Message, StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<object[]> HealthyCases()
    {
        foreach (var mode in new[]
        {
            "canonical", "whitespace", "reverse", "single-alias", "unknown-extension", "optional-missing",
            "nullable-optionals", "quoted-numbers", "numeric-enums", "escaped-string", "deep-extension"
        })
            foreach (var route in new[] { "job", "event" }) yield return [mode, route];
    }

    [Theory]
    [MemberData(nameof(HealthyCases))]
    public void UnambiguousLegacyWebPayloadPreservesRestoredAuthorityAndProjection(string mode, string route)
    {
        var fixture = new RestoreFixture();
        var payload = HealthyPayload(mode, route);
        var actual = fixture.Restore(route, payload);
        object expected;
        if (route == "job")
        {
            var job = JsonSerializer.Deserialize<AgentRunJob>(payload, Web)!;
            ApplyAuthority(job, AgentJobStatus.Running, true);
            expected = job;
            var restored = Assert.IsType<AgentRunJob>(actual);
            Assert.Equal(JobId, restored.JobId);
            Assert.Equal(Owner, restored.Request.ResourceOwner);
            Assert.Equal(AgentJobStatus.Running, restored.Status);
            Assert.True(restored.CancellationRequested);
            Assert.Equal(Timestamp.AddMinutes(1), restored.NextAttemptAt);
        }
        else
        {
            var item = JsonSerializer.Deserialize<AgentJobEvent>(payload, Web)!;
            item.JobId = JobId;
            item.Sequence = 42;
            expected = item;
            var restored = Assert.IsType<AgentJobEvent>(actual);
            Assert.Equal(JobId, restored.JobId);
            Assert.Equal(42, restored.Sequence);
            Assert.NotNull(restored.Progress);
        }
        Assert.Equal(Serialize(expected), Serialize(actual));
        Assert.Empty(fixture.Logger.Rows);
        Projection(mode, route, actual);
    }

    public static IEnumerable<object[]> StatusCases()
    {
        foreach (var status in Enum.GetValues<AgentJobStatus>())
            foreach (var cancelled in new[] { false, true }) yield return [status, cancelled];
    }

    [Theory]
    [MemberData(nameof(StatusCases))]
    public void StructuredStatusAndCancellationRemainAuthoritative(AgentJobStatus status, bool cancelled)
    {
        var fixture = new RestoreFixture();
        var payload = BasePayload("job");
        var actual = fixture.Job(JobId, Owner, (byte)status, payload, cancelled, Timestamp.AddMinutes(1), null);
        var expected = JsonSerializer.Deserialize<AgentRunJob>(payload, Web)!;
        ApplyAuthority(expected, status, cancelled);
        Assert.Equal(Serialize(expected), Serialize(actual));
        Assert.Equal(status, actual.Status);
        Assert.Equal(cancelled, actual.CancellationRequested);
        Assert.Empty(fixture.Logger.Rows);
        Projection($"status-{status}-{cancelled}", "job", actual);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(30)]
    public void ValidRetryLineageRemainsAccepted(int attempt)
    {
        var fixture = new RestoreFixture();
        var root = JsonNode.Parse(BasePayload("job"))!.AsObject();
        root["parentJobId"] = ParentId;
        root["attempt"] = attempt;
        var payload = root.ToJsonString(Web);
        var actual = fixture.Job(JobId, Owner, (byte)AgentJobStatus.Running, payload, true, Timestamp.AddMinutes(1), ParentId);
        Assert.Equal(ParentId, actual.ParentJobId);
        Assert.Equal(attempt, actual.Attempt);
        Assert.Equal(Owner, actual.Request.ResourceOwner);
        Assert.Empty(fixture.Logger.Rows);
        Projection($"lineage-{attempt}", "job", actual);
    }

    private void Projection(string mode, string route, object value) => output.WriteLine(
        $"SQLPAYLOAD521_HEALTHY mode={mode} route={route} sha256={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Serialize(value))))}");

    private static void ApplyAuthority(AgentRunJob job, AgentJobStatus status, bool cancelled)
    {
        job.JobId = JobId;
        job.Status = status;
        job.CancellationRequested = cancelled;
        job.NextAttemptAt = Timestamp.AddMinutes(1);
        job.Request.ResourceOwner = Owner;
        if (job.Result is not null) job.Result.ResourceOwner = Owner;
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value, value.GetType(), Web);

    private static string BasePayload(string route) => route == "job"
        ? Serialize(new AgentRunJob
        {
            JobId = ParentId,
            Request = new AgentRunRequest { Task = "healthy", ProjectPath = "workspace", SourceIdentity = "source" },
            Status = AgentJobStatus.Queued,
            CurrentMessage = "healthy",
            CreatedAt = Timestamp,
            NextAttemptAt = Timestamp.AddDays(1)
        })
        : Serialize(new AgentJobEvent
        {
            JobId = ParentId,
            Sequence = 7,
            Progress = new AgentRunProgress { Message = "healthy", EventType = "log", Timestamp = Timestamp }
        });

    private static string Prepend(string json, string member) => "{" + member + "," + json[1..];

    private static string RejectedPayload(string mode, string route)
    {
        var payload = BasePayload(route);
        var root = JsonNode.Parse(payload)!.AsObject();
        var container = route == "job" ? "request" : "progress";
        var scalar = route == "job" ? "attempt" : "sequence";
        var nested = route == "job" ? "task" : "message";
        // Normalize both representations: DateTimeOffset emits a literal '+' but a
        // parsed JSON string can re-encode it as an escape. Never accept a no-op splice.
        payload = root.ToJsonString(Web);
        var objectJson = root[container]!.ToJsonString(Web);
        Assert.Contains(objectJson, payload, StringComparison.Ordinal);
        var scalarJson = root[scalar]!.ToJsonString(Web);
        var escapedScalar = scalar[..^1] + "\\u" + ((int)scalar[^1]).ToString("x4");
        var escapedNested = nested[..^1] + "\\u" + ((int)nested[^1]).ToString("x4");
        var rejected = mode switch
        {
            "root-object" => Prepend(payload, $"\"{container}\":{objectJson}"),
            "root-scalar" => Prepend(payload, $"\"{scalar}\":{scalarJson}"),
            "root-alias" => Prepend(payload, $"\"{scalar.ToUpperInvariant()}\":{scalarJson}"),
            "root-escaped" => Prepend(payload, $"\"{escapedScalar}\":{scalarJson}"),
            "nested-scalar" => payload.Replace(objectJson, Prepend(objectJson, $"\"{nested}\":\"{Canary}\""), StringComparison.Ordinal),
            "nested-alias" => payload.Replace(objectJson, Prepend(objectJson, $"\"{nested.ToUpperInvariant()}\":\"{Canary}\""), StringComparison.Ordinal),
            "nested-escaped" => payload.Replace(objectJson, Prepend(objectJson, $"\"{escapedNested}\":\"{Canary}\""), StringComparison.Ordinal),
            "unknown-root" => Prepend(payload, $"\"{Canary}\":1,\"{Canary}\":2"),
            "unknown-nested" => payload.Replace(objectJson, Prepend(objectJson, $"\"{Canary}\":1,\"{Canary}\":2"), StringComparison.Ordinal),
            "unknown-array" => Prepend(payload, $"\"extension\":[{{\"{Canary}\":1,\"{Canary}\":2}}]"),
            "unknown-escaped" => Prepend(payload, $"\"{Canary}\":1,\"PRIVATE_SQL_PAYLOAD_52\\u0031\":2"),
            "readonly-or-ignored" => Prepend(payload, "\"isTerminal\":false,\"isTerminal\":true"),
            "null-container" => payload.Replace(objectJson, "null", StringComparison.Ordinal),
            "wrong-container" => payload.Replace(objectJson, $"[\"{Canary}\"]", StringComparison.Ordinal),
            "null-root" => "null",
            "array-root" => $"[\"{Canary}\"]",
            "malformed" => $"{{\"{Canary}\":?}}",
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        Assert.NotEqual(payload, rejected);
        return rejected;
    }

    private static string HealthyPayload(string mode, string route)
    {
        var root = JsonNode.Parse(BasePayload(route))!.AsObject();
        var container = root[route == "job" ? "request" : "progress"]!.AsObject();
        switch (mode)
        {
            case "canonical": break;
            case "whitespace": return " \r\n" + root.ToJsonString(new JsonSerializerOptions(Web) { WriteIndented = true }) + "\t";
            case "reverse": return new JsonObject(root.Reverse().Select(p => new KeyValuePair<string, JsonNode?>(p.Key, p.Value?.DeepClone()))).ToJsonString(Web);
            case "single-alias":
                var name = route == "job" ? "request" : "progress";
                root.Remove(name);
                root[name.ToUpperInvariant()] = container;
                break;
            case "unknown-extension": root["extension"] = JsonNode.Parse("{\"alpha\":1,\"ALPHA\":2}"); break;
            case "optional-missing":
                if (route == "job") { root.Remove("retryAfterSeconds"); root.Remove("waitState"); }
                else { container.Remove("role"); container.Remove("approved"); }
                break;
            case "nullable-optionals":
                if (route == "job") { container["sourceIdentity"] = null; container["maxParallelism"] = null; }
                else { container["role"] = null; container["approved"] = null; }
                break;
            case "quoted-numbers": root[route == "job" ? "attempt" : "sequence"] = route == "job" ? "1" : "7"; break;
            case "numeric-enums":
                if (route == "job") root["status"] = 0;
                else container["status"] = 0;
                break;
            case "escaped-string": container[route == "job" ? "task" : "message"] = "café🙂\r\n\\quoted\""; break;
            case "deep-extension": root["extension"] = JsonNode.Parse("[{\"a\":[{\"b\":{\"c\":true}}]}]"); break;
            default: throw new ArgumentOutOfRangeException(nameof(mode));
        }
        return root.ToJsonString(Web);
    }

    private sealed class RestoreFixture
    {
        internal delegate AgentRunJob JobReader(Guid jobId, AgentResourceOwner owner, byte status, string payload,
            bool cancelled, DateTimeOffset? nextAttemptAt, Guid? parentJobId);
        internal delegate AgentJobEvent EventReader(Guid jobId, long sequence, string payload);
        public RecordingLogger Logger { get; } = new();
        public JobReader Job { get; }
        private EventReader Event { get; }

        public RestoreFixture()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = "Server=unopened.invalid;Database=NoDatabaseAccess;Integrated Security=true;Connect Timeout=1",
                ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
            }).Build();
            // Neither constructor initializes storage or opens SQL; this fixture creates no files.
            var legacy = new FileAgentJobStore(Path.Combine(Path.GetTempPath(), "sql-payload-521-unopened"), NullLogger<FileAgentJobStore>.Instance);
            var store = SqlServerAgentJobStore.CreateReadOnly(configuration, legacy, Logger, new AgentJobOptions { MaxEventsPerJob = 100 });
            Job = typeof(SqlServerAgentJobStore).GetMethod("DeserializeJob", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<JobReader>(store);
            Event = typeof(SqlServerAgentJobStore).GetMethod("DeserializeEvent", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<EventReader>(store);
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
