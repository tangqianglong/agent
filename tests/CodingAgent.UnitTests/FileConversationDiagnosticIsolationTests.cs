using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Memory;
using Microsoft.Extensions.Logging;

namespace CodingAgent.UnitTests;

public sealed class FileConversationDiagnosticIsolationTests
{
    private const string PrivateKey = "private-payload-key-canary-677";
    private const string PrivateValue = "private-payload-value-canary-677";
    private static readonly string[] Corruptions = ["bad-value", "bad-escape", "duplicate", "missing", "null", "invalid"];

    public static IEnumerable<object[]> HistoryCases()
    {
        foreach (var shape in Corruptions)
        foreach (var operation in new[] { "recent", "empty-page", "append", "replay" })
        foreach (var tenant in new[] { false, true })
            yield return [shape, operation, tenant];
    }

    public static IEnumerable<object[]> LedgerCases()
    {
        foreach (var shape in Corruptions)
        foreach (var history in new[] { false, true })
        foreach (var tenant in new[] { false, true })
            yield return [shape, history, tenant];
    }

    public static IEnumerable<object[]> PublicParserCases()
    {
        foreach (var shape in new[] { "bad-value", "bad-escape" })
        foreach (var ledger in new[] { false, true })
        foreach (var tenant in new[] { false, true })
            yield return [shape, ledger, tenant];
    }

    public static IEnumerable<object[]> RecordKinds()
    {
        foreach (var ledger in new[] { false, true })
        foreach (var tenant in new[] { false, true })
            yield return [ledger, tenant];
    }

    [Theory]
    [MemberData(nameof(HistoryCases))]
    public async Task CorruptHistory_SanitizesEveryDiagnosticBeforeRejectingWithoutMutation(
        string shape, string operation, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history: true);
        var original = await File.ReadAllBytesAsync(fixture.HistoryPath);
        var corrupt = Corrupt(Encoding.UTF8.GetString(original), shape, ledger: false);
        await fixture.WriteAsync(fixture.HistoryPath, corrupt);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            fixture.Logger.Events.Clear();
            var request = fixture.Request(operation == "replay");
            var before = await fixture.SnapshotAsync(request);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                InvokeHistoryAsync(fixture.Open(), fixture, operation, request));
            AssertSafeLog(fixture, exception, ledger: false);
            AssertSafeException(exception, ledger: false, fixture.ConversationId, corrupt, shape);
            await fixture.AssertUnchangedAsync(before, request);
        }
        // Only the test restores its own known-good bytes; the provider must never repair corruption.
        await File.WriteAllBytesAsync(fixture.HistoryPath, original);
        fixture.Logger.Events.Clear();
        Assert.Single(await fixture.Open().GetAsync(fixture.Owner, fixture.ConversationId, CancellationToken.None));
        Assert.Empty(fixture.Logger.Events);
    }

    [Theory]
    [MemberData(nameof(LedgerCases))]
    public async Task CorruptLedger_SanitizesReplayAndWriteAheadDiagnosticsWithoutChangingAuthority(
        string shape, bool history, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history);
        var original = await File.ReadAllBytesAsync(fixture.LedgerPath);
        var corrupt = Corrupt(Encoding.UTF8.GetString(original), shape, ledger: true);
        await fixture.WriteAsync(fixture.LedgerPath, corrupt);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            fixture.Logger.Events.Clear();
            var request = fixture.Request();
            var before = await fixture.SnapshotAsync(request);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Open().AddIdempotentAsync(fixture.Owner, request, fixture.Idempotency, CancellationToken.None));
            AssertSafeLog(fixture, exception, ledger: true);
            AssertSafeException(exception, ledger: true, fixture.ConversationId, corrupt, shape);
            await fixture.AssertUnchangedAsync(before, request);
        }
        await File.WriteAllBytesAsync(fixture.LedgerPath, original);
        fixture.Logger.Events.Clear();
        var recovered = await fixture.Open().AddIdempotentAsync(
            fixture.Owner, fixture.Request(), fixture.Idempotency, CancellationToken.None);
        Assert.True(recovered.Replayed);
        Assert.Equal(fixture.AuthoritativeId, recovered.Entry.Id);
        Assert.Single(await fixture.Open().GetAsync(fixture.Owner, fixture.ConversationId, CancellationToken.None));
        Assert.Empty(fixture.Logger.Events);
    }

    [Theory]
    [MemberData(nameof(PublicParserCases))]
    public async Task RawParserDetails_CannotEscapeThroughPublicExceptionEvenWithoutInspectingLogs(
        string shape, bool ledger, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history: true);
        var path = ledger ? fixture.LedgerPath : fixture.HistoryPath;
        var corrupt = Corrupt(await File.ReadAllTextAsync(path), shape, ledger);
        await fixture.WriteAsync(path, corrupt);
        var request = fixture.Request();
        var before = await fixture.SnapshotAsync(request);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeKindAsync(fixture, ledger, request));
        AssertSafeException(exception, ledger, fixture.ConversationId, corrupt, shape);
        AssertSafeLog(fixture, exception, ledger);
        await fixture.AssertUnchangedAsync(before, request);
    }

    [Theory]
    [MemberData(nameof(RecordKinds))]
    public async Task ValidUnknownPrivateMetadata_RemainsReadableAndReplayableWithoutLogging(bool ledger, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history: true);
        var path = ledger ? fixture.LedgerPath : fixture.HistoryPath;
        var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var record = ledger ? root.AsObject() : root[0]!.AsObject();
        record[PrivateKey] = new JsonObject { [PrivateKey] = PrivateValue };
        await fixture.WriteAsync(path, root.ToJsonString());
        var before = await File.ReadAllBytesAsync(path);
        await InvokeKindAsync(fixture, ledger, fixture.Request());
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.Equal(fixture.AuthoritativeId, (await fixture.Open().AddIdempotentAsync(
            fixture.Owner, fixture.Request(), fixture.Idempotency, CancellationToken.None)).Entry.Id);
        Assert.Empty(fixture.Logger.Events);
        fixture.AssertNoTemporaryFiles();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingHistory_RemainsEmptyWithoutDiagnosticOrCreation(bool tenant)
    {
        using var fixture = new Fixture(tenant);
        Assert.Empty(await fixture.Open().GetAsync(fixture.Owner, fixture.ConversationId, CancellationToken.None));
        Assert.Empty(await fixture.Open().GetAsync(fixture.Owner, fixture.ConversationId, long.MaxValue, 1, CancellationToken.None));
        Assert.False(File.Exists(fixture.HistoryPath));
        Assert.False(File.Exists(fixture.LedgerPath));
        Assert.Empty(fixture.Logger.Events);
    }

    [Theory]
    [MemberData(nameof(RecordKinds))]
    public async Task PreCancelledRequest_DoesNotReadCorruptionOrLog(bool ledger, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history: true);
        await fixture.WriteAsync(ledger ? fixture.LedgerPath : fixture.HistoryPath, "null");
        var request = fixture.Request();
        var before = await fixture.SnapshotAsync(request);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InvokeKindAsync(fixture, ledger, request, cancellation.Token));
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Empty(fixture.Logger.Events);
        await fixture.AssertUnchangedAsync(before, request);
    }

    [Theory]
    [MemberData(nameof(RecordKinds))]
    public async Task RealReadSharingViolation_RemainsIOExceptionAndIsNotMisreportedAsCorruption(bool ledger, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history: true);
        var path = ledger ? fixture.LedgerPath : fixture.HistoryPath;
        var request = fixture.Request();
        var before = await fixture.SnapshotAsync(request);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => InvokeKindAsync(fixture, ledger, request));
            Assert.Empty(fixture.Logger.Events);
        }
        await fixture.AssertUnchangedAsync(before, request);
        await InvokeKindAsync(fixture, ledger, request);
        Assert.Empty(fixture.Logger.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidCallerInput_IsRejectedBeforeCorruptionDiagnostic(bool tenant)
    {
        using var fixture = new Fixture(tenant);
        await fixture.SeedAsync(history: true);
        await fixture.WriteAsync(fixture.LedgerPath, "null");
        var request = fixture.Request();
        request.Content = " ";
        var before = await fixture.SnapshotAsync(request);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Open().AddIdempotentAsync(
            fixture.Owner, request, fixture.Idempotency, CancellationToken.None));
        await fixture.AssertUnchangedAsync(before, request);
        Assert.Empty(fixture.Logger.Events);
    }

    private static async Task InvokeHistoryAsync(FileConversationMemory memory, Fixture fixture, string operation, ConversationEntry request)
    {
        switch (operation)
        {
            case "recent":
                await memory.GetAsync(fixture.Owner, fixture.ConversationId, CancellationToken.None);
                break;
            case "empty-page":
                await memory.GetAsync(fixture.Owner, fixture.ConversationId, long.MaxValue, 1, CancellationToken.None);
                break;
            case "append":
            case "replay":
                await memory.AddAsync(fixture.Owner, request, CancellationToken.None);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static async Task InvokeKindAsync(Fixture fixture, bool ledger, ConversationEntry request, CancellationToken cancellationToken = default)
    {
        if (ledger) await fixture.Open().AddIdempotentAsync(fixture.Owner, request, fixture.Idempotency, cancellationToken);
        else await fixture.Open().GetAsync(fixture.Owner, fixture.ConversationId, cancellationToken);
    }

    private static string Corrupt(string json, string shape, bool ledger)
    {
        if (shape is "bad-value" or "bad-escape")
        {
            var invalid = shape == "bad-value" ? "!" : "\"\\q\"";
            return json.Insert(json.IndexOf('{') + 1, "\n\"" + PrivateKey + "\":" + invalid + ",");
        }
        if (shape == "null") return ledger ? "null" : "[null]";
        var root = JsonNode.Parse(json)!;
        var record = ledger ? root.AsObject() : root[0]!.AsObject();
        var field = ledger ? "schemaVersion" : "role";
        switch (shape)
        {
            case "duplicate": record[field.ToUpperInvariant()] = record[field]!.DeepClone(); break;
            case "missing": Assert.True(record.Remove(field)); break;
            case "invalid":
                if (ledger) record[field] = -1;
                else record[field] = " ";
                break;
            default: throw new ArgumentOutOfRangeException(nameof(shape));
        }
        return root.ToJsonString();
    }

    private static void AssertSafeException(InvalidOperationException exception, bool ledger, Guid conversationId, string corrupt, string shape)
    {
        Assert.DoesNotContain(PrivateKey, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateValue, exception.ToString(), StringComparison.Ordinal);
        Assert.Equal(ledger ? "共享会话幂等账本无法解析。" : $"共享会话文件无法解析：{conversationId}", exception.Message);
        var inner = Assert.IsType<JsonException>(exception.InnerException);
        Assert.Null(inner.Path);
        Assert.Null(inner.InnerException);
        Assert.Empty(inner.Data);
        Assert.Equal(ledger ? "Conversation idempotency JSON is invalid." : "Conversation history JSON is invalid.", inner.Message);
        if (shape is "bad-value" or "bad-escape")
        {
            var parser = Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(corrupt));
            Assert.NotNull(parser.LineNumber);
            Assert.NotNull(parser.BytePositionInLine);
            Assert.Equal(parser.LineNumber, inner.LineNumber);
            Assert.Equal(parser.BytePositionInLine, inner.BytePositionInLine);
        }
    }

    private static void AssertSafeLog(Fixture fixture, InvalidOperationException exception, bool ledger)
    {
        var logged = Assert.Single(fixture.Logger.Events);
        Assert.Equal(LogLevel.Error, logged.Level);
        var rendered = logged.Message + "\n" + logged.Exception + "\n" +
            string.Join("\n", logged.State.Select(item => item.Key + "=" + item.Value));
        foreach (var forbidden in new[] { "sensitive-root-canary", fixture.StoragePath, fixture.Owner.TenantIdSha256,
                     fixture.Owner.PrincipalIdSha256, fixture.Idempotency.KeyHash, fixture.Idempotency.RequestHash, PrivateKey, PrivateValue })
            Assert.DoesNotContain(forbidden, rendered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(logged.State, item => item.Key is "ConversationPath" or "IdempotencyPath");
        Assert.Same(exception.InnerException, logged.Exception);
        Assert.IsType<JsonException>(logged.Exception);
        if (ledger)
        {
            Assert.Single(logged.State);
            Assert.Equal("共享会话幂等账本损坏。", logged.Message);
        }
        else
        {
            Assert.Equal(2, logged.State.Count);
            Assert.Equal(fixture.ConversationId, Assert.Single(logged.State, item => item.Key == "ConversationId").Value);
        }
    }

    private sealed record Event(LogLevel Level, string Message, Exception? Exception, IReadOnlyList<KeyValuePair<string, object?>> State);
    private sealed class RecordingLogger : ILogger<FileConversationMemory>
    {
        internal List<Event> Events { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Events.Add(new Event(logLevel, formatter(state, exception), exception,
                Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state).ToArray()));
    }

    private sealed record Snapshot(byte[]? History, byte[]? Ledger, Guid Id, long Sequence, DateTimeOffset Timestamp);
    private sealed class Fixture : IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CodingAgent.UnitTests"));
        private readonly string _name = "conversation-diagnostic-" + Guid.NewGuid().ToString("N");
        private readonly string _root;
        internal string StoragePath { get; }
        internal AgentResourceOwner Owner { get; }
        internal Guid ConversationId { get; } = Guid.NewGuid();
        internal Guid AuthoritativeId { get; private set; }
        internal RecordingLogger Logger { get; } = new();
        internal ConversationMessageIdempotency Idempotency { get; } = new(new string('c', 64), new string('d', 64));
        private string OwnerPath => Owner == AgentResourceOwner.LocalDevelopment ? StoragePath :
            Path.Combine(StoragePath, "owners", Owner.TenantIdSha256, Owner.PrincipalIdSha256);
        internal string HistoryPath => Path.Combine(OwnerPath, $"{ConversationId:N}.json");
        internal string LedgerPath => Path.Combine(OwnerPath, ".idempotency", Idempotency.KeyHash + ".json");

        internal Fixture(bool tenant)
        {
            Owner = tenant ? new AgentResourceOwner(new string('a', 64), new string('b', 64)) : AgentResourceOwner.LocalDevelopment;
            _root = Path.GetFullPath(Path.Combine(_parent, _name));
            StoragePath = Path.Combine(_root, "sensitive-root-canary");
            AssertOwnedPath(StoragePath);
            AssertNoReparseAncestors(StoragePath);
            if (Directory.Exists(_root) || File.Exists(_root)) throw new InvalidOperationException("Fixture root already exists.");
            Directory.CreateDirectory(StoragePath);
        }

        internal FileConversationMemory Open() => new(StoragePath, Logger);
        internal ConversationEntry Request(bool replay = false) => new()
        {
            Id = replay ? AuthoritativeId : Guid.NewGuid(), ConversationId = ConversationId, RunId = ConversationId,
            Role = "Developer", Content = "stable durable message", Type = ConversationEntryType.AgentMessage,
            Sequence = 73, Timestamp = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };

        internal async Task SeedAsync(bool history)
        {
            var request = Request();
            AuthoritativeId = request.Id;
            if (history)
                Assert.False((await Open().AddIdempotentAsync(Owner, request, Idempotency, CancellationToken.None)).Replayed);
            else
            {
                var blocked = Path.GetFullPath(HistoryPath + ".tmp");
                AssertOwnedPath(blocked);
                Directory.CreateDirectory(blocked);
                try
                {
                    var error = await Record.ExceptionAsync(() => Open().AddIdempotentAsync(Owner, request, Idempotency, CancellationToken.None));
                    Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
                }
                finally
                {
                    AssertOwnedPath(blocked);
                    AssertNoReparseAncestors(blocked);
                    Directory.Delete(blocked, recursive: false);
                }
                Assert.False(File.Exists(HistoryPath));
            }
            Assert.True(File.Exists(LedgerPath));
            Assert.Empty(Logger.Events);
            AssertNoTemporaryFiles();
        }

        internal async Task WriteAsync(string path, string value)
        {
            AssertOwnedPath(path);
            await File.WriteAllTextAsync(path, value, new UTF8Encoding(false));
        }
        internal async Task<Snapshot> SnapshotAsync(ConversationEntry request) => new(
            File.Exists(HistoryPath) ? await File.ReadAllBytesAsync(HistoryPath) : null,
            File.Exists(LedgerPath) ? await File.ReadAllBytesAsync(LedgerPath) : null,
            request.Id, request.Sequence, request.Timestamp);
        internal async Task AssertUnchangedAsync(Snapshot before, ConversationEntry request)
        {
            Assert.Equal(before.Id, request.Id);
            Assert.Equal(before.Sequence, request.Sequence);
            Assert.Equal(before.Timestamp, request.Timestamp);
            if (before.History is null) Assert.False(File.Exists(HistoryPath));
            else Assert.Equal(before.History, await File.ReadAllBytesAsync(HistoryPath));
            if (before.Ledger is null) Assert.False(File.Exists(LedgerPath));
            else Assert.Equal(before.Ledger, await File.ReadAllBytesAsync(LedgerPath));
            AssertNoTemporaryFiles();
        }
        internal void AssertNoTemporaryFiles()
        {
            Assert.False(Path.Exists(HistoryPath + ".tmp"));
            Assert.False(Path.Exists(LedgerPath + ".tmp"));
        }
        private void AssertOwnedPath(string path)
        {
            var full = Path.GetFullPath(path);
            if (Path.GetDirectoryName(_root) != _parent || Path.GetFileName(_root) != _name ||
                !Guid.TryParseExact(_name["conversation-diagnostic-".Length..], "N", out _) ||
                !(full == _root || full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                throw new InvalidOperationException("Fixture path escaped its GUID-owned scratch root.");
        }
        private static void AssertNoReparseAncestors(string path)
        {
            for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Fixture path crosses a reparse point.");
        }
        private void AssertNoReparseTree(string path)
        {
            AssertOwnedPath(path);
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                AssertOwnedPath(entry.FullName);
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Fixture cleanup encountered a reparse point.");
                if ((entry.Attributes & FileAttributes.Directory) != 0) AssertNoReparseTree(entry.FullName);
            }
        }
        public void Dispose()
        {
            var target = Path.GetFullPath(_root);
            AssertOwnedPath(target);
            AssertNoReparseAncestors(target);
            AssertNoReparseTree(target);
            Directory.Delete(target, recursive: true);
        }
    }
}
