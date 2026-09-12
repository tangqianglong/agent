using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class FileConversationIdempotencyEvidenceTests
{
    private static readonly string[] AuthorityFields = ["schemaVersion", "keyHash", "requestHash", "conversationId", "entryId"];

    public static IEnumerable<object[]> AmbiguousRecords()
    {
        foreach (var field in AuthorityFields)
        foreach (var spelling in new[] { "exact", "case", "escaped" })
        foreach (var tenant in new[] { false, true })
        foreach (var history in new[] { false, true })
            yield return [field, spelling, tenant, history];
    }

    [Theory]
    [MemberData(nameof(AmbiguousRecords))]
    public async Task ConflictingDuplicateAuthority_CannotReplayOrRecoverOrMutateEvidence(
        string field, string spelling, bool tenant, bool history)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history);
        var json = await File.ReadAllTextAsync(fixture.LedgerPath);
        var firstValue = field switch
        {
            "schemaVersion" => "2",
            "keyHash" or "requestHash" => JsonSerializer.Serialize(new string('f', 64)),
            _ => JsonSerializer.Serialize(Guid.NewGuid())
        };
        var firstName = spelling switch
        {
            "case" => field.ToUpperInvariant(),
            "escaped" => "\\u" + ((int)field[0]).ToString("x4") + field[1..],
            _ => field
        };
        // The trailing writer field wins today, hiding an earlier conflicting authority.
        var ambiguous = "{\"" + firstName + "\":" + firstValue + "," + json[1..];
        await fixture.AssertRejectedWithoutMutationAsync(ambiguous);
    }

    public static IEnumerable<object[]> EqualDuplicateRecords()
    {
        foreach (var field in AuthorityFields)
        foreach (var tenant in new[] { false, true })
            yield return [field, tenant];
    }

    [Theory]
    [MemberData(nameof(EqualDuplicateRecords))]
    public async Task EqualDuplicateAuthority_IsStillAmbiguousAndCannotBeNormalized(string field, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history: true);
        var json = await File.ReadAllTextAsync(fixture.LedgerPath);
        var value = JsonNode.Parse(json)![field]!.ToJsonString();
        await fixture.AssertRejectedWithoutMutationAsync("{\"" + field + "\":" + value + "," + json[1..]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrailingDuplicateEntryId_CannotMintSecondMessageUnderOneIdempotencyKey(bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history: true);
        var json = await File.ReadAllTextAsync(fixture.LedgerPath);
        var ambiguous = json[..json.LastIndexOf('}')] + ",\"entryId\":\"" + Guid.NewGuid() + "\"}";
        await fixture.AssertRejectedWithoutMutationAsync(ambiguous);
    }

    public static IEnumerable<object[]> InvalidRecords()
    {
        foreach (var defect in new[] { "null-root", "array-root", "malformed", "unsupported-schema", "null-keyHash",
                     "null-requestHash", "uppercase-keyHash", "uppercase-requestHash", "empty-conversationId", "empty-entryId" }
                 .Concat(AuthorityFields.Select(field => "missing-" + field)))
        foreach (var tenant in new[] { false, true })
            yield return [defect, tenant];
    }

    [Theory]
    [MemberData(nameof(InvalidRecords))]
    public async Task StructurallyInvalidAuthority_RemainsFailClosed(string defect, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history: true);
        var record = JsonNode.Parse(await File.ReadAllTextAsync(fixture.LedgerPath))!.AsObject();
        if (defect.StartsWith("missing-", StringComparison.Ordinal)) record.Remove(defect[8..]);
        else if (defect.StartsWith("null-", StringComparison.Ordinal) && defect != "null-root") record[defect[5..]] = null;
        else if (defect.StartsWith("uppercase-", StringComparison.Ordinal)) record[defect[10..]] = new string('A', 64);
        else if (defect.StartsWith("empty-", StringComparison.Ordinal)) record[defect[6..]] = Guid.Empty;
        else if (defect == "unsupported-schema") record["schemaVersion"] = 2;
        var json = defect switch
        {
            "null-root" => "null",
            "array-root" => "[]",
            "malformed" => "{\"schemaVersion\":",
            _ => record.ToJsonString()
        };
        await fixture.AssertRejectedWithoutMutationAsync(json);
    }

    public static IEnumerable<object[]> CompatibleRecords()
    {
        foreach (var variant in new[] { "writer", "case-insensitive", "reordered", "unknown-field" })
        foreach (var tenant in new[] { false, true })
        foreach (var history in new[] { false, true })
            yield return [variant, tenant, history];
    }

    [Theory]
    [MemberData(nameof(CompatibleRecords))]
    public async Task UnambiguousWriterAuthority_PreservesRestartReplayAndWriteAheadRecovery(
        string variant, bool tenant, bool history)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history);
        var record = JsonNode.Parse(await File.ReadAllTextAsync(fixture.LedgerPath))!.AsObject();
        Assert.Equal(AuthorityFields.Order(), record.Select(property => property.Key).Order());
        if (variant != "writer")
        {
            var changed = new JsonObject();
            foreach (var property in record.Reverse())
                changed[variant == "case-insensitive" ? property.Key.ToUpperInvariant() : property.Key] = property.Value?.DeepClone();
            if (variant == "unknown-field") changed["futureMetadata"] = new JsonObject { ["note"] = "ignored" };
            await File.WriteAllTextAsync(fixture.LedgerPath, changed.ToJsonString());
        }
        var ledgerBefore = await File.ReadAllBytesAsync(fixture.LedgerPath);
        byte[]? historyBefore = history ? await File.ReadAllBytesAsync(fixture.HistoryPath) : null;
        ConversationEntry? first = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await fixture.Open().AddIdempotentAsync(
                fixture.Owner, fixture.Request(), fixture.Idempotency, CancellationToken.None);
            Assert.True(result.Replayed);
            Assert.Equal(fixture.AuthoritativeId, result.Entry.Id);
            Assert.Equal(1, result.Entry.Sequence);
            if (first is not null) Assert.Equal(first.Timestamp, result.Entry.Timestamp);
            first = result.Entry;
            Assert.Single(await fixture.Open().GetAsync(fixture.Owner, fixture.ConversationId, CancellationToken.None));
            Assert.Equal(ledgerBefore, await File.ReadAllBytesAsync(fixture.LedgerPath));
            if (historyBefore is not null) Assert.Equal(historyBefore, await File.ReadAllBytesAsync(fixture.HistoryPath));
            historyBefore = await File.ReadAllBytesAsync(fixture.HistoryPath);
            fixture.AssertNoTemporaryFiles();
        }
    }

    public static IEnumerable<object[]> ConflictingRecords()
    {
        foreach (var field in new[] { "keyHash", "requestHash", "conversationId" })
        foreach (var tenant in new[] { false, true })
            yield return [field, tenant];
    }

    [Theory]
    [MemberData(nameof(ConflictingRecords))]
    public async Task UnambiguousConflictingAuthority_PreservesConflictRatherThanRepairingLedger(string field, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history: true);
        var record = JsonNode.Parse(await File.ReadAllTextAsync(fixture.LedgerPath))!.AsObject();
        record[field] = field == "conversationId" ? JsonValue.Create(Guid.NewGuid()) : JsonValue.Create(new string('f', 64));
        await File.WriteAllTextAsync(fixture.LedgerPath, record.ToJsonString());
        var before = await File.ReadAllBytesAsync(fixture.LedgerPath);
        var historyBefore = await File.ReadAllBytesAsync(fixture.HistoryPath);
        var request = fixture.Request();
        var requestId = request.Id;
        var error = await Record.ExceptionAsync(() => fixture.Open().AddIdempotentAsync(
            fixture.Owner, request, fixture.Idempotency, CancellationToken.None));
        if (field == "conversationId") Assert.IsType<InvalidOperationException>(error);
        else Assert.IsType<ConversationIdempotencyConflictException>(error);
        Assert.Equal(requestId, request.Id);
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.LedgerPath));
        Assert.Equal(historyBefore, await File.ReadAllBytesAsync(fixture.HistoryPath));
        fixture.AssertNoTemporaryFiles();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CodingAgent.UnitTests"));
        private readonly string _directory;
        internal AgentResourceOwner Owner { get; }
        internal Guid ConversationId { get; } = Guid.NewGuid();
        internal Guid AuthoritativeId { get; private set; }
        internal ConversationMessageIdempotency Idempotency { get; } = new(new string('c', 64), new string('d', 64));
        private string OwnerPath => Owner == AgentResourceOwner.LocalDevelopment ? _directory :
            Path.Combine(_directory, "owners", Owner.TenantIdSha256, Owner.PrincipalIdSha256);
        internal string HistoryPath => Path.Combine(OwnerPath, $"{ConversationId:N}.json");
        internal string LedgerPath => Path.Combine(OwnerPath, ".idempotency", Idempotency.KeyHash + ".json");

        internal Fixture(bool tenant)
        {
            Owner = tenant ? new AgentResourceOwner(new string('a', 64), new string('b', 64)) : AgentResourceOwner.LocalDevelopment;
            _directory = Path.GetFullPath(Path.Combine(_parent, "conversation-ledger-evidence-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(_directory);
        }

        internal FileConversationMemory Open() => new(_directory, NullLogger<FileConversationMemory>.Instance);
        internal ConversationEntry Request() => new()
        {
            ConversationId = ConversationId, RunId = ConversationId, Role = "Developer", Content = "stable durable message",
            Type = ConversationEntryType.AgentMessage, Sequence = 73,
            Timestamp = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };

        internal async Task SeedAsync(bool history)
        {
            var request = Request();
            AuthoritativeId = request.Id;
            if (history)
            {
                var result = await Open().AddIdempotentAsync(Owner, request, Idempotency, CancellationToken.None);
                Assert.False(result.Replayed);
            }
            else
            {
                // Induce an actual history-write failure after the real writer persisted its ledger.
                var blocked = Path.GetFullPath(HistoryPath + ".tmp");
                AssertOwnedPath(blocked);
                Directory.CreateDirectory(blocked);
                try
                {
                    var failure = await Record.ExceptionAsync(() => Open().AddIdempotentAsync(
                        Owner, request, Idempotency, CancellationToken.None));
                    Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
                }
                finally { Directory.Delete(blocked, recursive: false); }
                Assert.False(File.Exists(HistoryPath));
            }
            Assert.True(File.Exists(LedgerPath));
            AssertNoTemporaryFiles();
        }

        internal async Task AssertRejectedWithoutMutationAsync(string json)
        {
            await File.WriteAllTextAsync(LedgerPath, json, new UTF8Encoding(false));
            var ledgerBefore = await File.ReadAllBytesAsync(LedgerPath);
            byte[]? historyBefore = File.Exists(HistoryPath) ? await File.ReadAllBytesAsync(HistoryPath) : null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var request = Request();
                var id = request.Id;
                var timestamp = request.Timestamp;
                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => Open().AddIdempotentAsync(
                    Owner, request, Idempotency, CancellationToken.None));
                Assert.IsType<JsonException>(exception.InnerException);
                Assert.Equal(id, request.Id);
                Assert.Equal(73, request.Sequence);
                Assert.Equal(timestamp, request.Timestamp);
                Assert.Equal(ledgerBefore, await File.ReadAllBytesAsync(LedgerPath));
                if (historyBefore is null) Assert.False(File.Exists(HistoryPath));
                else Assert.Equal(historyBefore, await File.ReadAllBytesAsync(HistoryPath));
                AssertNoTemporaryFiles();
            }
        }

        internal void AssertNoTemporaryFiles()
        {
            Assert.False(File.Exists(LedgerPath + ".tmp"));
            Assert.False(File.Exists(HistoryPath + ".tmp"));
        }

        private void AssertOwnedPath(string path)
        {
            var root = Path.GetFullPath(_directory);
            if (!root.StartsWith(_parent + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                !Path.GetFileName(root).StartsWith("conversation-ledger-evidence-", StringComparison.Ordinal) ||
                !(path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                throw new InvalidOperationException("Fixture cleanup escaped its owned scratch directory.");
        }

        public void Dispose()
        {
            var path = Path.GetFullPath(_directory);
            AssertOwnedPath(path);
            Directory.Delete(path, recursive: true);
        }
    }
}
