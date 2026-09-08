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

// Real private SQL restore boundaries. No SQL connection or legacy-store initialization.
public sealed class SqlServerExecutionStateAdmissionTests(ITestOutputHelper output)
{
    private const string Canary = "PRIVATE_SQL_STATE_528";
    private static readonly Guid JobId = Guid.Parse("3f12f820-8930-40fd-aad0-dfb03dc442af");
    private static readonly Guid PayloadJobId = Guid.Parse("a0d62f07-17df-4cb5-8ef7-3b434e230d8d");
    private static readonly Guid RunId = Guid.Parse("06281485-94e9-4fb8-b64f-254d2a8939c1");
    private static readonly DateTimeOffset Timestamp = new(2026, 9, 8, 10, 0, 0, TimeSpan.Zero);
    private static readonly AgentResourceOwner Owner = new(new string('c', 64), new string('d', 64));
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly string[] Fields =
    [
        "run-status", "request-mode", "wait-kind", "result-status", "checkpoint-mode", "checkpoint-phase", "event-status"
    ];

    public static IEnumerable<object[]> UndefinedCodes()
    {
        foreach (var field in Fields)
        {
            foreach (var value in new[] { -1, 999, int.MinValue, int.MaxValue })
                foreach (var form in new[] { "number", "quoted-number" })
                    yield return [field, value, form];
            if (field == "wait-kind")
                foreach (var form in new[] { "number", "quoted-number" })
                    yield return [field, 0, form];
        }
    }

    [Theory]
    [MemberData(nameof(UndefinedCodes))]
    public void UndefinedControlCodeRejectsWithoutLeakingOrPoisoningNextRestore(string field, int value, string form)
    {
        Assert.False(Enum.IsDefined(FieldType(field), value));
        var fixture = new RestoreFixture();
        var payload = Payload(field, value, form);
        var source = payload;
        var error = Record.Exception(() => fixture.Restore(field, payload));
        // Exercise recovery even on unchanged production that accepts the invalid value.
        var healthy = BasePayload(field);
        AssertProjection(field, healthy, fixture.Restore(field, healthy), "recovery-" + field);
        Assert.Equal(source, payload);
        AssertSanitizedRejection(fixture, error, field);
    }

    public static IEnumerable<object[]> DefinedCodes()
    {
        foreach (var field in Fields)
            foreach (var value in Enum.GetValues(FieldType(field)))
                foreach (var form in new[] { "number", "quoted-number", "name", "lowercase-name" })
                    yield return [field, Convert.ToInt32(value), form];
    }

    [Theory]
    [MemberData(nameof(DefinedCodes))]
    public void EveryDefinedControlCodeRetainsLegacyEncodings(string field, int value, string form)
    {
        Assert.True(Enum.IsDefined(FieldType(field), value));
        var fixture = new RestoreFixture();
        var payload = Payload(field, value, form);
        AssertProjection(field, payload, fixture.Restore(field, payload), $"defined-{field}-{value}-{form}");
        Assert.Empty(fixture.Logger.Rows);
    }

    [Theory]
    [InlineData("run-status")]
    [InlineData("request-mode")]
    [InlineData("wait-kind")]
    [InlineData("result-status")]
    [InlineData("checkpoint-mode")]
    [InlineData("checkpoint-phase")]
    [InlineData("event-status")]
    public void ExistingUnknownNamedCodeRejectionRemainsSanitized(string field)
    {
        var fixture = new RestoreFixture();
        var root = JsonNode.Parse(BasePayload(field))!.AsObject();
        SetField(root, field, JsonValue.Create(Canary)!);
        AssertSanitizedRejection(fixture, Record.Exception(() => fixture.Restore(field, root.ToJsonString(Web))), field);
    }

    [Theory]
    [InlineData("wait-missing")]
    [InlineData("wait-null")]
    [InlineData("result-missing")]
    [InlineData("result-null")]
    [InlineData("checkpoint-missing")]
    [InlineData("checkpoint-null")]
    [InlineData("phase-missing")]
    [InlineData("phase-null")]
    [InlineData("default-fields-missing")]
    [InlineData("extension-unknown-codes")]
    [InlineData("cross-field-states-differ")]
    public void OptionalLegacyShapeAndUnrelatedExtensionsRemainCompatible(string mode)
    {
        var fixture = new RestoreFixture();
        var root = JsonNode.Parse(BasePayload("run-status"))!.AsObject();
        switch (mode)
        {
            case "wait-missing": root.Remove("waitState"); break;
            case "wait-null": root["waitState"] = null; break;
            case "result-missing": root.Remove("result"); break;
            case "result-null": root["result"] = null; break;
            case "checkpoint-missing": root["result"]!.AsObject().Remove("approval"); break;
            case "checkpoint-null": root["result"]!["approval"] = null; break;
            case "phase-missing": root["result"]!["approval"]!.AsObject().Remove("decisionPhase"); break;
            case "phase-null": root["result"]!["approval"]!["decisionPhase"] = null; break;
            case "default-fields-missing":
                root.Remove("runStatus");
                root.Remove("waitState");
                root["request"]!.AsObject().Remove("approvalMode");
                root["result"]!.AsObject().Remove("status");
                root["result"]!["approval"]!.AsObject().Remove("integrationMode");
                root["result"]!["approval"]!.AsObject().Remove("decisionPhase");
                break;
            case "extension-unknown-codes":
                root["extension"] = JsonNode.Parse("{\"status\":-1,\"approvalMode\":999,\"future\":[{\"kind\":0,\"decisionPhase\":-1}]}");
                break;
            case "cross-field-states-differ":
                root["runStatus"] = "Succeeded";
                root["result"]!["status"] = "Pending";
                root["waitState"]!["kind"] = "CommandExecution";
                break;
            default: throw new ArgumentOutOfRangeException(nameof(mode));
        }
        var payload = root.ToJsonString(Web);
        AssertProjection("run-status", payload, fixture.Restore("run-status", payload), mode);
        Assert.Empty(fixture.Logger.Rows);
    }

    public static IEnumerable<object[]> StructuredStatuses() =>
        Enum.GetValues<AgentJobStatus>().Select(status => new object[] { status });

    [Theory]
    [MemberData(nameof(StructuredStatuses))]
    public void StructuredStatusAndIdentityStillOverridePayloadIncludingUndefinedPayloadJobStatus(AgentJobStatus status)
    {
        var fixture = new RestoreFixture();
        var root = JsonNode.Parse(BasePayload("run-status"))!.AsObject();
        root["status"] = int.MaxValue;
        var payload = root.ToJsonString(Web);
        var actual = fixture.Job(JobId, Owner, (byte)status, payload, true, Timestamp.AddMinutes(3), null);
        AssertProjection("run-status", payload, actual, "row-" + status, status);
        Assert.Empty(fixture.Logger.Rows);
    }

    [Fact]
    public void EventWithoutStatusKeepsDefinedPendingDefaultAndRowIdentity()
    {
        var fixture = new RestoreFixture();
        var root = JsonNode.Parse(BasePayload("event-status"))!.AsObject();
        root["progress"]!.AsObject().Remove("status");
        root["future"] = JsonNode.Parse("{\"status\":999}");
        var payload = root.ToJsonString(Web);
        AssertProjection("event-status", payload, fixture.Restore("event-status", payload), "event-default-status");
        Assert.Empty(fixture.Logger.Rows);
    }

    private static Type FieldType(string field) => field switch
    {
        "run-status" or "result-status" or "event-status" => typeof(AgentRunStatus),
        "request-mode" or "checkpoint-mode" => typeof(ApprovalIntegrationMode),
        "wait-kind" => typeof(AgentJobWaitKind),
        "checkpoint-phase" => typeof(ApprovalDecisionPhase),
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    private static string Payload(string field, int value, string form)
    {
        var root = JsonNode.Parse(BasePayload(field))!.AsObject();
        JsonNode node = form switch
        {
            "number" => JsonValue.Create(value)!,
            "quoted-number" => JsonValue.Create(value.ToString(System.Globalization.CultureInfo.InvariantCulture))!,
            "name" => JsonValue.Create(Enum.GetName(FieldType(field), value))!,
            "lowercase-name" => JsonValue.Create(Enum.GetName(FieldType(field), value)!.ToLowerInvariant())!,
            _ => throw new ArgumentOutOfRangeException(nameof(form))
        };
        SetField(root, field, node);
        var payload = root.ToJsonString(Web);
        if (!Enum.IsDefined(FieldType(field), value)) Assert.NotEqual(BasePayload(field), payload);
        // Verify the independent existing Web converter really reads this exact field/value.
        var decoded = field == "event-status"
            ? (object)JsonSerializer.Deserialize<AgentJobEvent>(payload, Web)!
            : JsonSerializer.Deserialize<AgentRunJob>(payload, Web)!;
        Assert.Equal(value, ReadCode(decoded, field));
        return payload;
    }

    private static void SetField(JsonObject root, string field, JsonNode value)
    {
        switch (field)
        {
            case "run-status": root["runStatus"] = value; break;
            case "request-mode": root["request"]!["approvalMode"] = value; break;
            case "wait-kind": root["waitState"]!["kind"] = value; break;
            case "result-status": root["result"]!["status"] = value; break;
            case "checkpoint-mode": root["result"]!["approval"]!["integrationMode"] = value; break;
            case "checkpoint-phase": root["result"]!["approval"]!["decisionPhase"] = value; break;
            case "event-status": root["progress"]!["status"] = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    private static int ReadCode(object model, string field) => field switch
    {
        "run-status" => (int)((AgentRunJob)model).RunStatus,
        "request-mode" => (int)((AgentRunJob)model).Request.ApprovalMode,
        "wait-kind" => (int)((AgentRunJob)model).WaitState!.Kind,
        "result-status" => (int)((AgentRunJob)model).Result!.Status,
        "checkpoint-mode" => (int)((AgentRunJob)model).Result!.Approval!.IntegrationMode,
        "checkpoint-phase" => (int)((AgentRunJob)model).Result!.Approval!.DecisionPhase!.Value,
        "event-status" => (int)((AgentJobEvent)model).Progress.Status,
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    private static string BasePayload(string field) => field == "event-status"
        ? JsonSerializer.Serialize(new AgentJobEvent
        {
            JobId = PayloadJobId,
            Sequence = 999,
            Progress = new AgentRunProgress { RunId = RunId, Status = AgentRunStatus.Developing, Message = Canary, Timestamp = Timestamp }
        }, Web)
        : JsonSerializer.Serialize(new AgentRunJob
        {
            JobId = PayloadJobId,
            Status = AgentJobStatus.Queued,
            RunStatus = AgentRunStatus.AwaitingApproval,
            Request = new AgentRunRequest { Task = Canary, ApprovalMode = ApprovalIntegrationMode.CherryPick },
            WaitState = new AgentJobWaitState { Kind = AgentJobWaitKind.SourceIntegration },
            CurrentMessage = Canary,
            CreatedAt = Timestamp,
            Result = new AgentRunResult
            {
                RunId = RunId,
                CorrelationId = "fixed-state-528",
                Status = AgentRunStatus.AwaitingApproval,
                StartedAt = Timestamp,
                Approval = new ApprovalCheckpoint
                {
                    IntegrationMode = ApprovalIntegrationMode.CherryPick,
                    DecisionPhase = ApprovalDecisionPhase.Prepared,
                    CreatedAt = Timestamp,
                    RepositoryRoot = Canary
                }
            }
        }, Web);

    private void AssertProjection(string field, string payload, object actual, string label, AgentJobStatus status = AgentJobStatus.Running)
    {
        object expected;
        if (field == "event-status")
        {
            var value = JsonSerializer.Deserialize<AgentJobEvent>(payload, Web)!;
            value.JobId = JobId;
            value.Sequence = 42;
            expected = value;
        }
        else
        {
            var value = JsonSerializer.Deserialize<AgentRunJob>(payload, Web)!;
            value.JobId = JobId;
            value.Status = status;
            value.CancellationRequested = true;
            value.NextAttemptAt = Timestamp.AddMinutes(3);
            value.Request.ResourceOwner = Owner;
            if (value.Result is not null) value.Result.ResourceOwner = Owner;
            var restored = Assert.IsType<AgentRunJob>(actual);
            Assert.Equal(Owner, restored.Request.ResourceOwner);
            if (restored.Result is not null) Assert.Equal(Owner, restored.Result.ResourceOwner);
            expected = value;
        }
        var serialized = JsonSerializer.Serialize(actual, actual.GetType(), Web);
        Assert.Equal(JsonSerializer.Serialize(expected, expected.GetType(), Web), serialized);
        output.WriteLine($"SQLSTATE528_HEALTHY label={label} sha256={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)))}");
    }

    private static void AssertSanitizedRejection(RestoreFixture fixture, Exception? error, string field)
    {
        var invalid = Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(field == "event-status"
            ? $"SQL agent job event {JobId}/42 contains an invalid payload."
            : $"SQL agent job {JobId} contains an invalid payload.", invalid.Message);
        Assert.Null(invalid.InnerException);
        Assert.Empty(invalid.Data);
        Assert.DoesNotContain(Canary, invalid.ToString(), StringComparison.Ordinal);
        var row = Assert.Single(fixture.Logger.Rows);
        Assert.Equal(LogLevel.Error, row.Level);
        Assert.Null(row.Error);
        Assert.DoesNotContain(Canary, row.Message, StringComparison.Ordinal);
    }

    private sealed class RestoreFixture
    {
        internal delegate AgentRunJob JobReader(Guid jobId, AgentResourceOwner owner, byte status, string payload,
            bool cancelled, DateTimeOffset? nextAttemptAt, Guid? parentJobId);
        private delegate AgentJobEvent EventReader(Guid jobId, long sequence, string payload);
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
            var legacy = new FileAgentJobStore(Path.Combine(Path.GetTempPath(), "sql-state-528-unopened"), NullLogger<FileAgentJobStore>.Instance);
            var store = SqlServerAgentJobStore.CreateReadOnly(configuration, legacy, Logger, new AgentJobOptions { MaxEventsPerJob = 100 });
            Job = typeof(SqlServerAgentJobStore).GetMethod("DeserializeJob", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<JobReader>(store);
            Event = typeof(SqlServerAgentJobStore).GetMethod("DeserializeEvent", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<EventReader>(store);
        }

        public object Restore(string field, string payload) => field == "event-status"
            ? Event(JobId, 42, payload)
            : Job(JobId, Owner, (byte)AgentJobStatus.Running, payload, true, Timestamp.AddMinutes(3), null);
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
