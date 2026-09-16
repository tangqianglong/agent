using System.Collections;
using System.Reflection;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class FileConversationAdmissionSnapshotTests
{
    private static readonly string[] Fields = ["Id", "ConversationId", "RunId", "Type", "Role", "RecipientRole", "Content"];
    private static readonly string[] Operations = ["write", "without-key", "new-key", "replay-key"];

    public static IEnumerable<object[]> QueuedCases()
    {
        foreach (var tenant in new[] { false, true })
        foreach (var field in Fields)
        {
            foreach (var operation in Operations) yield return [tenant, "history", operation, field];
            yield return [tenant, "ledger", "replay-key", field];
        }
    }

    [Theory]
    [MemberData(nameof(QueuedCases))]
    public async Task MutationAfterYieldCannotRedirectValidatedWriteOrReplay(
        bool tenant, string gate, string operation, string field)
    {
        using var fixture = new Fixture(tenant);
        var input = fixture.Request();
        var expected = Copy(input);
        var prior = await fixture.SeedAsync(operation, expected);
        var heldPath = gate == "ledger" ? fixture.LedgerPath : fixture.HistoryPath;
        var original = await File.ReadAllBytesAsync(heldPath);
        await File.WriteAllTextAsync(heldPath, "{invalid");
        fixture.Logger.Arm();
        Task? holder = null;
        Task<ConversationWriteResult>? pending = null;
        try
        {
            holder = Task.Run(async () =>
            {
                if (gate == "ledger") await fixture.InvokeAsync("replay-key", Copy(expected));
                else await fixture.Memory.GetAsync(fixture.Owner, fixture.ConversationId, default);
            });
            await fixture.Logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The failed reader has disposed its stream but still holds the public-operation gate.
            // Restore only this fixture's exact evidence file before admitting the waiter.
            await File.WriteAllBytesAsync(heldPath, original);
            pending = fixture.InvokeAsync(operation, input);
            Assert.False(pending.IsCompleted);
            Mutate(input, field, fixture.OtherConversationId);
            var callerAfterMutation = Copy(input);
            fixture.Logger.Release();
            await Assert.ThrowsAsync<InvalidOperationException>(() => holder);
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            AssertLogical(expected, result.Entry, operation == "replay-key" ? prior.Id : expected.Id);
            Assert.Equal(operation == "replay-key", result.Replayed);
            Assert.Equal(operation == "replay-key" ? 1 : 2, result.Entry.Sequence);
            if (operation == "replay-key") Assert.Equal(prior.Timestamp, result.Entry.Timestamp);
            AssertEntry(callerAfterMutation, input);
            Assert.NotSame(input, result.Entry);

            var restarted = fixture.Restart();
            var history = await restarted.GetAsync(fixture.Owner, fixture.ConversationId, default);
            Assert.Equal(operation == "replay-key" ? 1 : 2, history.Count);
            AssertEntry(result.Entry, history[^1]);
            Assert.Empty(await restarted.GetAsync(fixture.Owner, fixture.OtherConversationId, default));
            if (operation is "new-key" or "replay-key")
            {
                var replay = await restarted.AddIdempotentAsync(fixture.Owner, Copy(expected), fixture.Key, default);
                Assert.True(replay.Replayed);
                AssertEntry(result.Entry, replay.Entry);
                var conflict = Copy(expected);
                conflict.Content = "different logical content";
                await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.AddIdempotentAsync(
                    fixture.Owner, conflict, fixture.Key, default));
            }
        }
        finally
        {
            fixture.Logger.Release();
            if (holder is not null) await Record.ExceptionAsync(() => holder).WaitAsync(TimeSpan.FromSeconds(10));
            if (pending is not null) await Record.ExceptionAsync(() => pending).WaitAsync(TimeSpan.FromSeconds(10));
        }
        fixture.AssertRetired();
    }

    [Theory]
    [InlineData(false, "write")] [InlineData(true, "write")]
    [InlineData(false, "without-key")] [InlineData(true, "without-key")]
    [InlineData(false, "new-key")] [InlineData(true, "new-key")]
    [InlineData(false, "replay-key")] [InlineData(true, "replay-key")]
    public async Task NormalizedAdmissionAndAssignedMetadataDoNotMutateCaller(bool tenant, string operation)
    {
        using var fixture = new Fixture(tenant);
        var input = fixture.Request();
        input.ConversationId = Guid.Empty;
        input.RunId = fixture.ConversationId;
        input.RecipientRole = null;
        input.Sequence = -99;
        input.Timestamp = DateTimeOffset.Parse("2001-02-03T04:05:06+07:00", System.Globalization.CultureInfo.InvariantCulture);
        var before = Copy(input);
        if (operation == "replay-key") await fixture.InvokeAsync("new-key", Copy(input));
        var result = await fixture.InvokeAsync(operation, input);
        Assert.Equal(fixture.ConversationId, result.Entry.ConversationId);
        Assert.Equal(1, result.Entry.Sequence);
        Assert.NotEqual(before.Timestamp, result.Entry.Timestamp);
        Assert.Null(result.Entry.RecipientRole);
        Assert.Equal(operation == "replay-key", result.Replayed);
        AssertEntry(before, input);
        Assert.NotSame(input, result.Entry);
        result.Entry.Content = "edit published result";
        Assert.Equal(before.Content, Assert.Single(await fixture.Restart().GetAsync(
            fixture.Owner, fixture.ConversationId, default)).Content);
        fixture.AssertRetired();
    }

    [Theory]
    [InlineData(false, "write")] [InlineData(true, "write")]
    [InlineData(false, "without-key")] [InlineData(true, "without-key")]
    [InlineData(false, "new-key")] [InlineData(true, "new-key")]
    public async Task CancelledWaiterKeepsCallerTokenAndOriginalEvidence(bool tenant, string operation)
    {
        using var fixture = new Fixture(tenant);
        var input = fixture.Request();
        await fixture.SeedAsync("write", input);
        var original = await File.ReadAllBytesAsync(fixture.HistoryPath);
        await File.WriteAllTextAsync(fixture.HistoryPath, "{invalid");
        fixture.Logger.Arm();
        var holder = Task.Run(() => fixture.Memory.GetAsync(fixture.Owner, fixture.ConversationId, default));
        using var cancellation = new CancellationTokenSource();
        Task<ConversationWriteResult>? pending = null;
        try
        {
            await fixture.Logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await File.WriteAllBytesAsync(fixture.HistoryPath, original);
            pending = fixture.InvokeAsync(operation, input, cancellation.Token);
            Assert.False(pending.IsCompleted);
            cancellation.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Assert.Equal(original, await File.ReadAllBytesAsync(fixture.HistoryPath));
        }
        finally
        {
            fixture.Logger.Release();
            await Assert.ThrowsAsync<InvalidOperationException>(() => holder);
            if (pending is not null) await Record.ExceptionAsync(() => pending).WaitAsync(TimeSpan.FromSeconds(10));
        }
        // A write-ahead idempotency record may already exist; cancellation is not a rollback claim.
        fixture.AssertRetired();
    }

    public static IEnumerable<object[]> InvalidCases()
    {
        foreach (var tenant in new[] { false, true })
        foreach (var operation in new[] { "write", "without-key", "new-key" })
        foreach (var field in new[] { "Id", "ConversationId", "Type", "Role", "Content" })
            yield return [tenant, operation, field];
    }

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public async Task InvalidAdmissionStillFailsBeforeCreatingEvidence(bool tenant, string operation, string field)
    {
        using var fixture = new Fixture(tenant);
        var input = fixture.Request();
        Mutate(input, field, Guid.Empty);
        if (field == "ConversationId") input.RunId = Guid.Empty;
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.InvokeAsync(operation, input));
        Assert.False(File.Exists(fixture.HistoryPath));
        Assert.False(File.Exists(fixture.LedgerPath));
        fixture.AssertRetired();
    }

    private static void Mutate(ConversationEntry entry, string field, Guid otherConversation)
    {
        switch (field)
        {
            case "Id": entry.Id = Guid.Empty; break;
            case "ConversationId": entry.ConversationId = otherConversation; break;
            case "RunId": entry.RunId = Guid.Empty; break;
            case "Type": entry.Type = (ConversationEntryType)int.MaxValue; break;
            case "Role": entry.Role = " "; break;
            case "RecipientRole": entry.RecipientRole = "unrelated-recipient"; break;
            case "Content": entry.Content = null!; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    private static ConversationEntry Copy(ConversationEntry entry) => new()
    {
        Id = entry.Id, ConversationId = entry.ConversationId, RunId = entry.RunId,
        Sequence = entry.Sequence, Type = entry.Type, Role = entry.Role,
        RecipientRole = entry.RecipientRole, Content = entry.Content, Timestamp = entry.Timestamp
    };

    private static void AssertLogical(ConversationEntry expected, ConversationEntry actual, Guid expectedId)
    {
        Assert.Equal(expectedId, actual.Id);
        Assert.Equal(expected.ConversationId, actual.ConversationId);
        Assert.Equal(expected.RunId, actual.RunId);
        Assert.Equal(expected.Type, actual.Type);
        Assert.Equal(expected.Role, actual.Role);
        Assert.Equal(expected.RecipientRole, actual.RecipientRole);
        Assert.Equal(expected.Content, actual.Content);
    }

    private static void AssertEntry(ConversationEntry expected, ConversationEntry actual)
    {
        AssertLogical(expected, actual, expected.Id);
        Assert.Equal(expected.Sequence, actual.Sequence);
        Assert.True(expected.Timestamp.EqualsExact(actual.Timestamp));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.GetTempPath());
        private readonly string _root;
        private readonly string _ownerPath;
        private readonly HashSet<string> _files = new(StringComparer.Ordinal);
        internal Guid ConversationId { get; } = Guid.NewGuid();
        internal Guid OtherConversationId { get; } = Guid.NewGuid();
        internal AgentResourceOwner Owner { get; }
        internal ConversationMessageIdempotency Key { get; } = new(new string('c', 64), new string('d', 64));
        internal BlockingLogger Logger { get; } = new();
        internal FileConversationMemory Memory { get; }
        internal string HistoryPath => Path.Combine(_ownerPath, $"{ConversationId:N}.json");
        internal string LedgerPath => Path.Combine(_ownerPath, ".idempotency", Key.KeyHash + ".json");

        internal Fixture(bool tenant)
        {
            _root = Path.Combine(_parent, "conversation-admission-730-" + Guid.NewGuid().ToString("N"));
            Assert.False(Directory.Exists(_root));
            Owner = tenant ? new(new string('a', 64), new string('b', 64)) : AgentResourceOwner.LocalDevelopment;
            _ownerPath = tenant ? Path.Combine(_root, "owners", Owner.TenantIdSha256, Owner.PrincipalIdSha256) : _root;
            Directory.CreateDirectory(_ownerPath);
            foreach (var file in new[] { HistoryPath, Path.Combine(_ownerPath, $"{OtherConversationId:N}.json"), LedgerPath })
            {
                _files.Add(file);
                _files.Add(file + ".tmp");
            }
            Memory = new FileConversationMemory(_root, Logger);
        }

        internal ConversationEntry Request() => new()
        {
            ConversationId = ConversationId, RunId = Guid.Parse("d89a7c23-fc58-43b9-9a45-c8e90e94ad03"),
            Type = ConversationEntryType.AgentMessage, Role = "Developer", RecipientRole = "Reviewer",
            Content = "admitted message: 中 e\u0301 \U0001F600", Sequence = -7,
            Timestamp = DateTimeOffset.Parse("2001-02-03T04:05:06Z", System.Globalization.CultureInfo.InvariantCulture)
        };

        internal FileConversationMemory Restart() => new(_root, NullLogger<FileConversationMemory>.Instance);

        internal async Task<ConversationEntry> SeedAsync(string operation, ConversationEntry expected)
        {
            if (operation == "replay-key") return (await InvokeAsync("new-key", Copy(expected))).Entry;
            var seed = Request();
            seed.Content = "prior history";
            return await Memory.AddAsync(Owner, seed, default);
        }

        internal async Task<ConversationWriteResult> InvokeAsync(string operation, ConversationEntry entry, CancellationToken token = default) =>
            operation == "write" ? new(await Memory.AddAsync(Owner, entry, token), false) :
                await Memory.AddIdempotentAsync(Owner, entry, operation == "without-key" ? null : Key, token);

        internal void AssertRetired()
        {
            foreach (var name in new[] { "_locks", "_idempotencyLocks" })
                Assert.Empty(Assert.IsAssignableFrom<ICollection>(typeof(FileConversationMemory)
                    .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Memory)));
        }

        public void Dispose()
        {
            Logger.Release();
            var root = Path.GetFullPath(_root);
            if (!string.Equals(Path.GetDirectoryName(root), Path.TrimEndingDirectorySeparator(_parent), StringComparison.Ordinal) ||
                !Path.GetFileName(root).StartsWith("conversation-admission-730-", StringComparison.Ordinal))
                throw new InvalidOperationException("Fixture cleanup escaped its explicitly owned child.");
            foreach (var file in _files)
            {
                if (!Path.GetFullPath(file).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new InvalidOperationException("Fixture file escaped its owned child.");
                if (File.Exists(file)) File.Delete(file);
            }
            var ledgerDirectory = Path.Combine(_ownerPath, ".idempotency");
            if (Directory.Exists(ledgerDirectory)) Directory.Delete(ledgerDirectory, recursive: false);
            var directory = _ownerPath;
            while (!string.Equals(directory, root, StringComparison.Ordinal))
            {
                Directory.Delete(directory, recursive: false);
                directory = Path.GetDirectoryName(directory)!;
            }
            Directory.Delete(root, recursive: false);
            Logger.Dispose();
        }
    }

    private sealed class BlockingLogger : ILogger<FileConversationMemory>, IDisposable
    {
        private readonly ManualResetEventSlim _released = new();
        private int _armed;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Arm() => Volatile.Write(ref _armed, 1);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Interlocked.Exchange(ref _armed, 0) != 1) return;
            Entered.TrySetResult();
            if (!_released.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Controlled holder was not released.");
        }
        internal void Release() => _released.Set();
        public void Dispose() => _released.Dispose();
    }
}
