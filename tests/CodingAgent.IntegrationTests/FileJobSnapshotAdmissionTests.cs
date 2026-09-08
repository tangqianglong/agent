using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class FileJobSnapshotAdmissionTests(ITestOutputHelper output)
{
    private const string Canary = "file-snapshot-secret-canary-525";
    private static readonly Guid JobId = Guid.Parse("52500000-0000-4000-8000-000000000001");
    private static readonly Guid CandidateId = Guid.Parse("52500000-0000-4000-8000-000000000002");
    private static readonly DateTimeOffset Timestamp = DateTimeOffset.Parse("2026-01-02T03:04:05Z");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly JsonSerializerOptions Compact = new(Web) { WriteIndented = false };

    public static TheoryData<string> RejectedPayloads => new()
    {
        "root-job", "root-events", "job-status", "job-id-alias", "request-task",
        "request-escaped", "owner-principal", "idempotency-key", "decision-key",
        "event-sequence", "event-progress", "progress-message", "root-alias",
        "event-alias", "ignored-object", "ignored-array", "escaped-unknown",
        "malformed-canary", "typed-canary", "duplicate-canary", "null-root",
        "null-job", "array-root", "depth-overflow"
    };

    public static TheoryData<string, string> RejectedOperations
    {
        get
        {
            var rows = new TheoryData<string, string>();
            foreach (var route in new[] { "startup", "job", "events", "save-new", "save-existing", "create", "capacity", "replay", "decision" })
                foreach (var mode in new[] { "job-status", "root-alias", "ignored-array" })
                    rows.Add(route, mode);
            return rows;
        }
    }

    public static TheoryData<string> HealthyPayloads => new()
    {
        "canonical", "root-alias", "job-alias", "event-alias", "unknown-casing",
        "quoted-numbers", "numeric-enums", "optional-members", "null-events",
        "missing-events", "whitespace", "ignored-extension", "missing-idempotency"
    };

    [Theory]
    [MemberData(nameof(RejectedPayloads))]
    public async Task Load_RejectsAmbiguityAndSanitizesParserDiagnostics(string mode)
    {
        using var fixture = new FileFixture();
        await fixture.SeedAsync(RejectedPayload(mode));
        var before = await fixture.InventoryAsync();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Store.LoadAsync(CancellationToken.None));
        AssertSanitized(fixture, exception);
        Assert.Equal(before, await fixture.InventoryAsync());

        // A rejection must release the store semaphore and leave recovery possible.
        await fixture.SeedAsync(Serialize(Snapshot(JobId)));
        var recovered = Assert.Single(await fixture.Store.LoadAsync(CancellationToken.None));
        Assert.Equal(JobId, recovered.Job.JobId);
        Assert.Single(fixture.Logger.Rows);
    }

    [Theory]
    [MemberData(nameof(RejectedOperations))]
    public async Task EntryPoints_RejectBeforeReadReplayCapacityOrWrite(string route, string mode)
    {
        using var fixture = new FileFixture();
        await fixture.SeedAsync(RejectedPayload(mode));
        var before = await fixture.InventoryAsync();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvokeAsync(fixture.Store, route));
        AssertSanitized(fixture, exception);
        Assert.Equal(before, await fixture.InventoryAsync());
        Assert.False(File.Exists(Path.Combine(fixture.StoragePath, $"{CandidateId:N}.json")));
        Assert.Empty(Directory.EnumerateFiles(fixture.StoragePath, "*.tmp"));
    }

    [Theory]
    [MemberData(nameof(HealthyPayloads))]
    public async Task HealthyLegacySnapshots_RestoreAndKeepCanonicalWriterBytes(string mode)
    {
        using var fixture = new FileFixture();
        var payload = HealthyPayload(mode);
        var expected = JsonSerializer.Deserialize<AgentJobSnapshot>(payload, Web)!;
        expected = expected with { Events = expected.Events ?? [] };
        await fixture.SeedAsync(payload);
        var before = await fixture.InventoryAsync();
        var restored = Assert.Single(await fixture.Store.LoadAsync(CancellationToken.None));
        Assert.Equal(Serialize(expected), Serialize(restored));
        Assert.Equal(JobId, restored.Job.JobId);
        Assert.Equal("synthetic-local-task", restored.Job.Request.Task);
        Assert.Equal(AgentResourceOwner.LocalDevelopment, restored.Owner);
        Assert.Equal(before, await fixture.InventoryAsync());
        Assert.Empty(fixture.Logger.Rows);
        output.WriteLine($"FILEPAYLOAD525_HEALTHY mode={mode} sha256={Hash(Encoding.UTF8.GetBytes(Serialize(restored)))}");

        await fixture.Store.SaveAsync(restored, CancellationToken.None);
        Assert.Equal(Encoding.UTF8.GetBytes(Serialize(expected)), await File.ReadAllBytesAsync(fixture.SnapshotPath));
        Assert.Empty(Directory.EnumerateFiles(fixture.StoragePath, "*.tmp"));
        var reopened = new FileAgentJobStore(fixture.StoragePath, fixture.Logger);
        Assert.Equal(Serialize(expected), Serialize(Assert.Single(await reopened.LoadAsync(CancellationToken.None))));
    }

    [Fact]
    public async Task HealthyStore_PreservesReplayCapacityAndDecisionResults()
    {
        using var fixture = new FileFixture();
        await fixture.Store.SaveAsync(Snapshot(JobId), CancellationToken.None);
        Assert.Equal(Encoding.UTF8.GetBytes(Serialize(Snapshot(JobId))), await File.ReadAllBytesAsync(fixture.SnapshotPath));
        var before = await fixture.InventoryAsync();
        var candidate = Snapshot(CandidateId) with { DecisionIdempotency = null };
        var replay = await fixture.Store.TryCreateIdempotentAsync(candidate, 1, CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.Replayed, replay.Disposition);
        var capacity = await fixture.Store.TryCreateIdempotentAsync(candidate with { Idempotency = null }, 1, CancellationToken.None);
        Assert.Equal(AgentJobCreateDisposition.CapacityExceeded, capacity.Disposition);
        var decision = await fixture.Store.SubmitDecisionAsync(Decision(), CancellationToken.None);
        Assert.Equal(AgentJobDecisionDisposition.ExactReplay, decision.Disposition);
        Assert.Equal(before, await fixture.InventoryAsync());
        Assert.Empty(fixture.Logger.Rows);
    }

    private static async Task InvokeAsync(FileAgentJobStore store, string route)
    {
        IAgentJobStore boundary = store;
        var candidate = Snapshot(CandidateId) with { Idempotency = null, DecisionIdempotency = null };
        switch (route)
        {
            case "startup": await boundary.LoadStartupAsync(CancellationToken.None); break;
            case "job": await boundary.LoadJobAsync(JobId, CancellationToken.None); break;
            case "events": await boundary.LoadEventPageAsync(JobId, 0, 1, CancellationToken.None); break;
            case "save-new": await store.SaveAsync(candidate, CancellationToken.None); break;
            case "save-existing": await store.SaveAsync(Snapshot(JobId), CancellationToken.None); break;
            case "create": await store.TryCreateAsync(candidate, 10, CancellationToken.None); break;
            case "capacity": await store.TryCreateIdempotentAsync(candidate, 1, CancellationToken.None); break;
            case "replay": await store.TryCreateIdempotentAsync(candidate with { Idempotency = Snapshot(JobId).Idempotency }, 1, CancellationToken.None); break;
            case "decision": await store.SubmitDecisionAsync(Decision(), CancellationToken.None); break;
            default: throw new ArgumentOutOfRangeException(nameof(route));
        }
    }

    private static AgentJobDecisionSubmission Decision() => new(
        JobId, AgentResourceOwner.LocalDevelopment, Snapshot(JobId).DecisionIdempotency!, null);

    private static AgentJobSnapshot Snapshot(Guid id) => new(new AgentRunJob
    {
        JobId = id,
        Request = new AgentRunRequest { Task = "synthetic-local-task" },
        Status = AgentJobStatus.Running,
        RunStatus = AgentRunStatus.Pending,
        CurrentMessage = "synthetic-local-message",
        CreatedAt = Timestamp,
        LastEventSequence = 1
    }, [new AgentJobEvent
    {
        JobId = id,
        Sequence = 1,
        Progress = new AgentRunProgress { Message = "synthetic-event", Timestamp = Timestamp }
    }])
    {
        Idempotency = new AgentJobIdempotency(new string('a', 64), new string('b', 64)),
        DecisionIdempotency = new AgentJobDecisionIdempotency(new string('c', 64), new string('d', 64))
    };

    private static string RejectedPayload(string mode)
    {
        var root = JsonNode.Parse(Serialize(Snapshot(JobId)))!.AsObject();
        var job = root["job"]!.AsObject();
        var request = job["request"]!.AsObject();
        var item = root["events"]![0]!.AsObject();
        switch (mode)
        {
            case "root-job": return Duplicate(root, root, "job");
            case "root-events": return Duplicate(root, root, "events");
            case "job-status": return Duplicate(root, job, "status", replacement: "\"Succeeded\"");
            case "job-id-alias": return Duplicate(root, job, "jobId", "JobId");
            case "request-task": return Duplicate(root, request, "task", replacement: "\"other-task\"");
            case "request-escaped": return Duplicate(root, request, "task", @"t\u0061sk");
            case "owner-principal": return Duplicate(root, root["owner"]!.AsObject(), "principalIdSha256");
            case "idempotency-key": return Duplicate(root, root["idempotency"]!.AsObject(), "keyHash");
            case "decision-key": return Duplicate(root, root["decisionIdempotency"]!.AsObject(), "keyHash");
            case "event-sequence": return Duplicate(root, item, "sequence", replacement: "2");
            case "event-progress": return Duplicate(root, item, "progress");
            case "progress-message": return Duplicate(root, item["progress"]!.AsObject(), "message");
            case "root-alias": return Duplicate(root, root, "job", "Job");
            case "event-alias": return Duplicate(root, item, "sequence", "Sequence");
            case "ignored-object": return Append(root, "\"extension\":{\"key\":1,\"key\":2}");
            case "ignored-array": return Append(root, "\"extension\":[{\"key\":1,\"key\":2}]");
            case "escaped-unknown": return Append(root, "\"extension\":{\"key\":1,\"k\\u0065y\":2}");
            case "duplicate-canary": return Append(root, $"\"{Canary}\":1,\"{Canary}\":2");
            case "malformed-canary": return Append(root, $"\"{Canary}\": [!");
            case "typed-canary": return Duplicate(root, job, "status", replacement: $"{{\"{Canary}\":1}}");
            case "null-root": return "null";
            case "null-job": root["job"] = null; break;
            case "array-root": return "[]";
            case "depth-overflow": return Append(root, "\"extension\":" + new string('[', 65) + "0" + new string(']', 65));
            default: throw new ArgumentOutOfRangeException(nameof(mode));
        }
        return root.ToJsonString(Compact);
    }

    private static string HealthyPayload(string mode)
    {
        var root = JsonNode.Parse(Serialize(Snapshot(JobId)))!.AsObject();
        var job = root["job"]!.AsObject();
        var item = root["events"]![0]!.AsObject();
        switch (mode)
        {
            case "canonical": break;
            case "root-alias": Rename(root, "job", "Job"); break;
            case "job-alias": Rename(job, "jobId", "JobId"); break;
            case "event-alias": Rename(item, "sequence", "Sequence"); break;
            case "unknown-casing": return Append(root, "\"extension\":{\"alpha\":1,\"ALPHA\":2}");
            case "quoted-numbers": job["attempt"] = "1"; item["sequence"] = "1"; break;
            case "numeric-enums": job["status"] = (int)AgentJobStatus.Running; break;
            case "optional-members": job.Remove("failureReason"); job.Remove("waitState"); break;
            case "null-events": root["events"] = null; break;
            case "missing-events": root.Remove("events"); break;
            case "whitespace": return " \r\n" + root.ToJsonString(Web) + "\t";
            case "ignored-extension": return Append(root, "\"extension\":[{\"nested\":[1,null,{\"value\":true}]}]");
            case "missing-idempotency": root.Remove("idempotency"); root.Remove("decisionIdempotency"); break;
            default: throw new ArgumentOutOfRangeException(nameof(mode));
        }
        return root.ToJsonString(Compact);
    }

    private static void Rename(JsonObject value, string oldName, string newName)
    {
        Assert.True(value.Remove(oldName, out var node));
        value.Add(newName, node);
    }

    private static string Duplicate(JsonObject root, JsonObject container, string property, string? rawName = null, string? replacement = null)
    {
        Assert.True(container.ContainsKey(property));
        var original = root.ToJsonString(Compact);
        var part = container.ToJsonString(Compact);
        Assert.Equal(1, original.Split(part, StringSplitOptions.None).Length - 1);
        var changed = part[..^1] + $",\"{rawName ?? property}\":" + (replacement ?? container[property]?.ToJsonString(Compact) ?? "null") + "}";
        var result = original.Replace(part, changed, StringComparison.Ordinal);
        Assert.NotEqual(original, result);
        return result;
    }

    private static string Append(JsonObject root, string member) => root.ToJsonString(Compact)[..^1] + "," + member + "}";
    private static string Serialize(AgentJobSnapshot snapshot) => JsonSerializer.Serialize(snapshot, Web);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void AssertSanitized(FileFixture fixture, InvalidOperationException exception)
    {
        var name = Path.GetFileName(fixture.SnapshotPath);
        Assert.Equal($"Invalid persisted job file '{name}' prevents safe startup.", exception.Message);
        Assert.Null(exception.InnerException);
        Assert.Empty(exception.Data);
        Assert.DoesNotContain(Canary, exception.ToString(), StringComparison.Ordinal);
        var row = Assert.Single(fixture.Logger.Rows);
        Assert.Equal(LogLevel.Error, row.Level);
        Assert.Equal($"Persisted agent job file {name} could not be loaded safely.", row.Message);
        Assert.Null(row.Error);
    }

    private sealed class FileFixture : IDisposable
    {
        private readonly string _root = Path.GetFullPath(Path.GetTempPath());
        public FileFixture()
        {
            StoragePath = Path.Combine(_root, "coding-agent-file-admission-525-" + Guid.NewGuid().ToString("N"));
            Assert.False(Directory.Exists(StoragePath));
            Directory.CreateDirectory(StoragePath);
            Store = new FileAgentJobStore(StoragePath, Logger);
        }
        public string StoragePath { get; }
        public string SnapshotPath => Path.Combine(StoragePath, $"{JobId:N}.json");
        public RecordingLogger Logger { get; } = new();
        public FileAgentJobStore Store { get; }
        public Task SeedAsync(string payload) => File.WriteAllTextAsync(SnapshotPath, payload);
        public async Task<string[]> InventoryAsync()
        {
            var result = new List<string>();
            foreach (var path in Directory.EnumerateFiles(StoragePath).Order(StringComparer.Ordinal))
                result.Add(Path.GetFileName(path) + ":" + Hash(await File.ReadAllBytesAsync(path)));
            return result.ToArray();
        }
        public void Dispose()
        {
            var resolved = Path.GetFullPath(StoragePath);
            Assert.Equal(StoragePath, resolved);
            Assert.Equal(_root.TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(resolved));
            Assert.StartsWith("coding-agent-file-admission-525-", Path.GetFileName(resolved), StringComparison.Ordinal);
            Assert.False(File.GetAttributes(resolved).HasFlag(FileAttributes.ReparsePoint));
            Directory.Delete(resolved, recursive: true);
        }
    }

    private sealed class RecordingLogger : ILogger<FileAgentJobStore>
    {
        public List<(LogLevel Level, string Message, Exception? Error)> Rows { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Rows.Add((logLevel, formatter(state, exception), exception));
    }
}
