using System.Text.Json.Nodes;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class FileConversationEvidenceAdmissionTests
{
    public static IEnumerable<object[]> CorruptEvidence()
    {
        string[] defects =
        [
            "null-root", "object-root", "null-entry", "empty-entry", "malformed",
            "empty-id", "wrong-conversation", "empty-conversation", "zero-sequence", "negative-sequence",
            "duplicate-id", "duplicate-sequence", "undefined-type", "unknown-type",
            "null-role", "blank-role", "null-content", "blank-content", "default-timestamp",
            "duplicate-id-property", "duplicate-case-id-property", "duplicate-sequence-property",
            "invalid-guid", "invalid-timestamp", "fractional-sequence"
        ];
        foreach (var defect in defects.Concat(new[]
                 { "id", "conversationId", "runId", "sequence", "type", "role", "content", "timestamp" }
                 .Select(property => "missing-" + property)))
        foreach (var operation in new[] { "read", "page-past-end", "append" })
            yield return [defect, operation];
    }

    [Theory]
    [MemberData(nameof(CorruptEvidence))]
    public async Task CorruptHistory_FailsClosedAcrossRestartWithoutRewritingOrPublishingEntries(
        string defect, string operation)
    {
        using var fixture = new HistoryFixture();
        await fixture.SeedAsync();
        var corrupt = fixture.Corrupt(defect);
        await File.WriteAllTextAsync(fixture.FilePath, corrupt);
        var before = await File.ReadAllBytesAsync(fixture.FilePath);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var memory = fixture.Open();
            var requested = fixture.NewEntry();
            var originalTimestamp = requested.Timestamp;
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                if (operation == "append")
                    await memory.AddAsync(requested, CancellationToken.None);
                else if (operation == "page-past-end")
                    await memory.GetAsync(fixture.ConversationId, long.MaxValue, 1, CancellationToken.None);
                else
                    await memory.GetAsync(fixture.ConversationId, CancellationToken.None);
            });
            Assert.NotNull(exception.InnerException);
            Assert.Equal(before, await File.ReadAllBytesAsync(fixture.FilePath));
            Assert.Equal(77, requested.Sequence);
            Assert.Equal(originalTimestamp, requested.Timestamp);
            Assert.False(File.Exists(fixture.FilePath + ".tmp"));
        }
    }

    [Fact]
    public async Task EntireHistory_IsValidatedBeforePageSelectionOrReplayShortCircuit()
    {
        using var fixture = new HistoryFixture();
        await fixture.SeedAsync();
        var records = fixture.ReadRecords();
        var invalid = records[0]!.DeepClone().AsObject();
        invalid["id"] = Guid.NewGuid();
        invalid["sequence"] = 2;
        invalid["conversationId"] = Guid.NewGuid();
        records.Add(invalid);
        await File.WriteAllTextAsync(fixture.FilePath, records.ToJsonString());
        var before = await File.ReadAllBytesAsync(fixture.FilePath);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Open().GetAsync(fixture.ConversationId, 0, 1, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Open().AddAsync(fixture.Seed!, CancellationToken.None));
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.FilePath));
    }

    [Fact]
    public async Task ExhaustedSequence_RemainsReadableAndReplayableButAppendCannotWrapOrRewrite()
    {
        using var fixture = new HistoryFixture();
        await fixture.SeedAsync();
        var records = fixture.ReadRecords();
        records[0]!["sequence"] = long.MaxValue;
        await File.WriteAllTextAsync(fixture.FilePath, records.ToJsonString());
        var before = await File.ReadAllBytesAsync(fixture.FilePath);
        Assert.Equal(long.MaxValue, Assert.Single(await fixture.Open().GetAsync(
            fixture.ConversationId, CancellationToken.None)).Sequence);
        Assert.Equal(long.MaxValue, (await fixture.Open().AddAsync(fixture.Seed!, CancellationToken.None)).Sequence);
        var requested = fixture.NewEntry();
        var timestamp = requested.Timestamp;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Open().AddAsync(requested, CancellationToken.None));
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.FilePath));
        Assert.Equal(77, requested.Sequence);
        Assert.Equal(timestamp, requested.Timestamp);
    }

    [Fact]
    public async Task LastAvailableSequence_CanBeCommittedOnceThenFurtherAppendFails()
    {
        using var fixture = new HistoryFixture();
        await fixture.SeedAsync();
        var records = fixture.ReadRecords();
        records[0]!["sequence"] = long.MaxValue - 1;
        await File.WriteAllTextAsync(fixture.FilePath, records.ToJsonString());
        var stored = await fixture.Open().AddAsync(fixture.NewEntry(), CancellationToken.None);
        Assert.Equal(long.MaxValue, stored.Sequence);
        var before = await File.ReadAllBytesAsync(fixture.FilePath);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Open().AddAsync(fixture.NewEntry(), CancellationToken.None));
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.FilePath));
        Assert.Equal(new[] { long.MaxValue - 1, long.MaxValue },
            (await fixture.Open().GetAsync(fixture.ConversationId, CancellationToken.None)).Select(x => x.Sequence));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(9)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public async Task UndefinedInputType_IsRejectedBeforeCreatingUnreadableHistory(int value)
    {
        using var fixture = new HistoryFixture();
        var requested = fixture.NewEntry();
        requested.Type = (ConversationEntryType)value;
        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Open().AddAsync(requested, CancellationToken.None));
        Assert.False(File.Exists(fixture.FilePath));
        Assert.False(File.Exists(fixture.FilePath + ".tmp"));
    }

    [Theory]
    [InlineData("missing-file")]
    [InlineData("empty-array")]
    public async Task TrulyEmptyHistory_IsStillSupported(string kind)
    {
        using var fixture = new HistoryFixture();
        if (kind == "empty-array") await File.WriteAllTextAsync(fixture.FilePath, "[]");
        Assert.Empty(await fixture.Open().GetAsync(fixture.ConversationId, CancellationToken.None));
        var added = await fixture.Open().AddAsync(fixture.NewEntry(), CancellationToken.None);
        Assert.Equal(1, added.Sequence);
        Assert.Equal(added.Id, Assert.Single(await fixture.Open().GetAsync(
            fixture.ConversationId, CancellationToken.None)).Id);
    }

    [Theory]
    [InlineData("optional-recipient")]
    [InlineData("case-insensitive")]
    [InlineData("unknown-metadata")]
    [InlineData("numeric-defined-type")]
    [InlineData("empty-run-id")]
    [InlineData("nonzero-timestamp-offset")]
    public async Task ValidExistingRepresentation_RestoresWithoutRegeneratingAuthority(string variant)
    {
        using var fixture = new HistoryFixture();
        await fixture.SeedAsync();
        var records = fixture.ReadRecords();
        var record = records[0]!.AsObject();
        if (variant == "optional-recipient") record.Remove("recipientRole");
        if (variant == "unknown-metadata") record["futureMetadata"] = "ignored-as-before";
        if (variant == "numeric-defined-type") record["type"] = (int)ConversationEntryType.AgentMessage;
        if (variant == "empty-run-id") record["runId"] = Guid.Empty;
        if (variant == "nonzero-timestamp-offset") record["timestamp"] = fixture.Seed!.Timestamp.ToOffset(TimeSpan.FromHours(8));
        if (variant == "case-insensitive")
        {
            var cased = new JsonObject();
            foreach (var property in record) cased[property.Key.ToUpperInvariant()] = property.Value?.DeepClone();
            records[0] = cased;
        }
        await File.WriteAllTextAsync(fixture.FilePath, records.ToJsonString());
        var restored = Assert.Single(await fixture.Open().GetAsync(fixture.ConversationId, CancellationToken.None));
        Assert.Equal(fixture.Seed!.Id, restored.Id);
        Assert.Equal(fixture.Seed.Timestamp, restored.Timestamp);
        Assert.Equal(fixture.Seed.Content, restored.Content);
        Assert.Equal(1, restored.Sequence);
        Assert.Equal(2, (await fixture.Open().AddAsync(fixture.NewEntry(), CancellationToken.None)).Sequence);
    }

    [Fact]
    public async Task UniquePositiveSequenceGapsAndPhysicalOrder_PreserveExistingSortedReadContract()
    {
        using var fixture = new HistoryFixture();
        await fixture.SeedAsync();
        var records = fixture.ReadRecords();
        var later = records[0]!.DeepClone().AsObject();
        later["id"] = Guid.NewGuid();
        later["sequence"] = 8;
        records.Insert(0, later);
        await File.WriteAllTextAsync(fixture.FilePath, records.ToJsonString());
        Assert.Equal(new long[] { 1, 8 }, (await fixture.Open().GetAsync(
            fixture.ConversationId, CancellationToken.None)).Select(x => x.Sequence));
        Assert.Equal(9, (await fixture.Open().AddAsync(fixture.NewEntry(), CancellationToken.None)).Sequence);
    }

    private sealed class HistoryFixture : IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CodingAgent.FileEvidenceTests"));
        private readonly string _directory;
        public Guid ConversationId { get; } = Guid.NewGuid();
        public ConversationEntry? Seed { get; private set; }
        public string FilePath => Path.Combine(_directory, $"{ConversationId:N}.json");

        public HistoryFixture()
        {
            _directory = Path.GetFullPath(Path.Combine(_parent, Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(_directory);
        }

        public FileConversationMemory Open() => new(_directory, NullLogger<FileConversationMemory>.Instance);
        public ConversationEntry NewEntry() => new()
        {
            ConversationId = ConversationId, RunId = Guid.NewGuid(), Role = "Developer", Content = "evidence",
            Type = ConversationEntryType.AgentMessage, Sequence = 77,
            Timestamp = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };
        public async Task SeedAsync() => Seed = await Open().AddAsync(NewEntry(), CancellationToken.None);
        public JsonArray ReadRecords() => JsonNode.Parse(File.ReadAllText(FilePath))!.AsArray();

        public string Corrupt(string defect)
        {
            if (defect == "null-root") return "null";
            if (defect == "object-root") return "{}";
            if (defect == "null-entry") return "[null]";
            if (defect == "empty-entry") return "[{}]";
            if (defect == "malformed") return "[{";
            var records = ReadRecords();
            var record = records[0]!.AsObject();
            if (defect.StartsWith("missing-", StringComparison.Ordinal)) record.Remove(defect[8..]);
            else switch (defect)
            {
                case "empty-id": record["id"] = Guid.Empty; break;
                case "wrong-conversation": record["conversationId"] = Guid.NewGuid(); break;
                case "empty-conversation": record["conversationId"] = Guid.Empty; break;
                case "zero-sequence": record["sequence"] = 0; break;
                case "negative-sequence": record["sequence"] = -1; break;
                case "undefined-type": record["type"] = 12345; break;
                case "unknown-type": record["type"] = "future-type"; break;
                case "null-role": record["role"] = null; break;
                case "blank-role": record["role"] = " \t"; break;
                case "null-content": record["content"] = null; break;
                case "blank-content": record["content"] = " \t"; break;
                case "default-timestamp": record["timestamp"] = DateTimeOffset.MinValue; break;
                case "invalid-guid": record["id"] = "not-a-guid"; break;
                case "invalid-timestamp": record["timestamp"] = "not-a-time"; break;
                case "fractional-sequence": record["sequence"] = 1.5; break;
                case "duplicate-id":
                case "duplicate-sequence":
                    var duplicate = record.DeepClone();
                    if (defect == "duplicate-id") duplicate["sequence"] = 2;
                    else duplicate["id"] = Guid.NewGuid();
                    records.Add(duplicate);
                    break;
                case "duplicate-id-property":
                case "duplicate-case-id-property":
                    var key = defect == "duplicate-id-property" ? "id" : "ID";
                    return "[{\"" + key + "\":\"" + Guid.Empty + "\"," + record.ToJsonString()[1..] + "]";
                case "duplicate-sequence-property":
                    return "[{\"sequence\":0," + record.ToJsonString()[1..] + "]";
                default: throw new ArgumentException("Unknown defect.", nameof(defect));
            }
            return records.ToJsonString();
        }

        public void Dispose()
        {
            var resolved = Path.GetFullPath(_directory);
            Assert.StartsWith(_parent + Path.DirectorySeparatorChar, resolved, StringComparison.OrdinalIgnoreCase);
            Assert.True(Guid.TryParseExact(Path.GetFileName(resolved), "N", out _));
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
