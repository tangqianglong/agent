using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class FileConversationLockReclamationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingConversationReadsDoNotRetainHistoricalIdentities(bool tenant)
    {
        using var fixture = new Fixture(tenant);
        for (var index = 0; index < 512; index++)
            Assert.Empty(await fixture.Memory.GetAsync(fixture.Owner, Guid.NewGuid(), CancellationToken.None));
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.DirectoryPath));
        fixture.AssertRetired();
    }

    [Theory]
    [InlineData("read", false)]
    [InlineData("read", true)]
    [InlineData("write", false)]
    [InlineData("write", true)]
    [InlineData("idempotent", false)]
    [InlineData("idempotent", true)]
    public async Task PrecancelledAdmissionDoesNotRetainIdentityOrWriteEvidence(string operation, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        for (var index = 0; index < 32; index++)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                fixture.Invoke(operation, Guid.NewGuid(), cancellation.Token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.DirectoryPath));
        fixture.AssertRetired();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SuccessfulWritesAndReplaysRetireBothRegistries(bool idempotent, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        for (var index = 0; index < 16; index++)
        {
            var id = Guid.NewGuid();
            var entry = Fixture.Entry(id);
            if (idempotent)
            {
                var first = await fixture.Memory.AddIdempotentAsync(fixture.Owner, entry, Fixture.Idempotency(id), CancellationToken.None);
                var replay = await fixture.Memory.AddIdempotentAsync(fixture.Owner, Fixture.Entry(id), Fixture.Idempotency(id), CancellationToken.None);
                Assert.False(first.Replayed);
                Assert.True(replay.Replayed);
                Assert.Equal(first.Entry.Id, replay.Entry.Id);
                Assert.Equal(first.Entry.Timestamp, replay.Entry.Timestamp);
            }
            else
            {
                await fixture.Memory.AddAsync(fixture.Owner, entry, CancellationToken.None);
                await fixture.Memory.AddAsync(fixture.Owner, entry, CancellationToken.None);
            }
            var restored = Assert.Single(await fixture.Memory.GetAsync(fixture.Owner, id, CancellationToken.None));
            Assert.Equal(entry.Id, restored.Id);
            Assert.Equal(1, restored.Sequence);
        }
        fixture.AssertRetired();
    }

    [Theory]
    [InlineData("read", false)]
    [InlineData("read", true)]
    [InlineData("write", false)]
    [InlineData("write", true)]
    [InlineData("idempotent", false)]
    [InlineData("idempotent", true)]
    public async Task CorruptEvidenceFailsClosedWithoutRetainingGate(string operation, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        var id = Guid.NewGuid();
        var path = fixture.Corrupt(operation, id);
        var original = await File.ReadAllBytesAsync(path);
        for (var attempt = 0; attempt < 3; attempt++)
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Invoke(operation, id, CancellationToken.None));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        fixture.AssertRetired();
    }

    [Theory]
    [InlineData("write", false)]
    [InlineData("write", true)]
    [InlineData("idempotent", false)]
    [InlineData("idempotent", true)]
    public async Task FailedTemporaryWriteReleasesEveryAcquiredReference(string operation, bool tenant)
    {
        using var fixture = new Fixture(tenant);
        var id = Guid.NewGuid();
        var target = operation == "idempotent" ? fixture.LedgerPath(id) : fixture.HistoryPath(id);
        Directory.CreateDirectory(target + ".tmp");
        var error = await Record.ExceptionAsync(() => fixture.Invoke(operation, id, CancellationToken.None));
        Assert.True(error is IOException or UnauthorizedAccessException, error?.GetType().FullName);
        Assert.False(File.Exists(target));
        fixture.AssertRetired();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdempotencyConflictReleasesLocksWithoutRewritingAuthority(bool tenant)
    {
        using var fixture = new Fixture(tenant);
        var id = Guid.NewGuid();
        var token = Fixture.Idempotency(id);
        var first = await fixture.Memory.AddIdempotentAsync(fixture.Owner, Fixture.Entry(id), token, CancellationToken.None);
        var ledger = await File.ReadAllBytesAsync(fixture.LedgerPath(id));
        var history = await File.ReadAllBytesAsync(fixture.HistoryPath(id));
        await Assert.ThrowsAsync<ConversationIdempotencyConflictException>(() => fixture.Memory.AddIdempotentAsync(
            fixture.Owner, Fixture.Entry(id), new(token.KeyHash, new string('f', 64)), CancellationToken.None));
        Assert.Equal(ledger, await File.ReadAllBytesAsync(fixture.LedgerPath(id)));
        Assert.Equal(history, await File.ReadAllBytesAsync(fixture.HistoryPath(id)));
        var replay = await fixture.Memory.AddIdempotentAsync(fixture.Owner, Fixture.Entry(id), token, CancellationToken.None);
        Assert.True(replay.Replayed);
        Assert.Equal(first.Entry.Id, replay.Entry.Id);
        fixture.AssertRetired();
    }

    [Theory]
    [InlineData("read", false)]
    [InlineData("read", true)]
    [InlineData("write", false)]
    [InlineData("write", true)]
    [InlineData("idempotent", false)]
    [InlineData("idempotent", true)]
    public async Task CancelledWaitersCannotRetireGateStillOwnedByHolderAndSurvivors(string operation, bool tenant)
    {
        using var logger = new BlockingLogger();
        using var fixture = new Fixture(tenant, logger);
        using var cancellation = new CancellationTokenSource();
        var id = Guid.NewGuid();
        var path = fixture.Corrupt(operation, id);
        var original = await File.ReadAllBytesAsync(path);
        var operations = new List<Task>();
        try
        {
            var holder = Task.Run(() => fixture.Invoke(operation, id, CancellationToken.None));
            operations.Add(holder);
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var waiters = Enumerable.Range(0, 12).Select(index => fixture.Invoke(operation, id,
                index % 3 == (tenant ? 2 : 0) ? cancellation.Token : CancellationToken.None)).ToArray();
            operations.AddRange(waiters);
            Assert.All(waiters, task => Assert.False(task.IsCompleted));

            // Distinct keys and equal conversation/key identities belonging to a different owner
            // remain independent while this gate is held. No sleeps or semaphore-internal hooks.
            await fixture.Invoke(operation, Guid.NewGuid(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            await fixture.Invoke(operation, id, CancellationToken.None, fixture.OtherOwner).WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            for (var index = 0; index < waiters.Length; index++)
            {
                if (index % 3 == (tenant ? 2 : 0))
                {
                    var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiters[index]);
                    Assert.Equal(cancellation.Token, error.CancellationToken);
                }
                else
                    Assert.False(waiters[index].IsCompleted);
            }
            var late = fixture.Invoke(operation, id, CancellationToken.None);
            operations.Add(late);
            Assert.False(late.IsCompleted);
            logger.Release();
            await Assert.ThrowsAsync<InvalidOperationException>(() => holder);
            await Assert.ThrowsAsync<InvalidOperationException>(() => late);
            for (var index = 0; index < waiters.Length; index++)
                if (index % 3 != (tenant ? 2 : 0))
                    await Assert.ThrowsAsync<InvalidOperationException>(() => waiters[index]);
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            fixture.AssertRetired();
        }
        finally
        {
            logger.Release();
            // Every task settles before the fixture can remove its own scratch directory.
            await Task.WhenAll(operations.Select(task => Record.ExceptionAsync(() => task)))
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContendedReentryPreservesEveryWriteAndContiguousSequence(bool tenant)
    {
        using var fixture = new Fixture(tenant);
        var id = Guid.NewGuid();
        var written = await Task.WhenAll(Enumerable.Range(0, 12).Select(async worker =>
        {
            var entries = new List<ConversationEntry>();
            for (var index = 0; index < 12; index++)
            {
                var entry = Fixture.Entry(id);
                entry.Content = $"worker-{worker}-entry-{index}";
                entries.Add(await fixture.Memory.AddAsync(fixture.Owner, entry, CancellationToken.None));
            }
            return entries;
        }));
        var stored = await fixture.Memory.GetAsync(fixture.Owner, id, 0, 500, CancellationToken.None);
        Assert.Equal(144, stored.Count);
        Assert.Equal(Enumerable.Range(1, 144).Select(value => (long)value), stored.Select(entry => entry.Sequence));
        Assert.Equal(written.SelectMany(entries => entries).Select(entry => entry.Id).Order(), stored.Select(entry => entry.Id).Order());
        Assert.Equal(144, stored.Select(entry => entry.Content).Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContendedIdempotentReentryPublishesOneAuthorityPerKey(bool tenant)
    {
        using var fixture = new Fixture(tenant);
        var ids = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
        await Task.WhenAll(ids.Select(async id =>
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => fixture.Memory.AddIdempotentAsync(
                fixture.Owner, Fixture.Entry(id), Fixture.Idempotency(id), CancellationToken.None)));
            Assert.Single(results, result => !result.Replayed);
            Assert.Single(results.Select(result => result.Entry.Id).Distinct());
            Assert.Single(results.Select(result => result.Entry.Timestamp).Distinct());
            var entry = Assert.Single(await fixture.Memory.GetAsync(fixture.Owner, id, CancellationToken.None));
            Assert.Equal(results[0].Entry.Id, entry.Id);
            Assert.Equal(1, entry.Sequence);
        }));
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly AgentResourceOwner Tenant = new(new string('a', 64), new string('b', 64));
        private readonly string _scratchParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CodingAgent.UnitTests"));
        internal string DirectoryPath { get; }
        internal FileConversationMemory Memory { get; }
        internal AgentResourceOwner Owner { get; }
        internal AgentResourceOwner OtherOwner => Owner == Tenant ? AgentResourceOwner.LocalDevelopment : Tenant;

        internal Fixture(bool tenant, ILogger<FileConversationMemory>? logger = null)
        {
            Owner = tenant ? Tenant : AgentResourceOwner.LocalDevelopment;
            DirectoryPath = Path.Combine(_scratchParent, "conversation-lock-reclamation-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DirectoryPath);
            Memory = new FileConversationMemory(DirectoryPath, logger ?? NullLogger<FileConversationMemory>.Instance);
        }

        internal static ConversationEntry Entry(Guid id) => new()
        {
            ConversationId = id,
            RunId = id,
            Type = ConversationEntryType.AgentMessage,
            Role = "Developer",
            Content = "stable message"
        };

        internal static ConversationMessageIdempotency Idempotency(Guid id) => new(
            Convert.ToHexStringLower(SHA256.HashData(id.ToByteArray())), new string('c', 64));

        internal Task Invoke(string operation, Guid id, CancellationToken token, AgentResourceOwner? owner = null) => operation switch
        {
            "read" => Memory.GetAsync(owner ?? Owner, id, token),
            "write" => Memory.AddAsync(owner ?? Owner, Entry(id), token),
            "idempotent" => Memory.AddIdempotentAsync(owner ?? Owner, Entry(id), Idempotency(id), token),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        private string OwnerPath => Owner == AgentResourceOwner.LocalDevelopment ? DirectoryPath :
            Path.Combine(DirectoryPath, "owners", Owner.TenantIdSha256, Owner.PrincipalIdSha256);
        internal string HistoryPath(Guid id) => Path.Combine(OwnerPath, $"{id:N}.json");
        internal string LedgerPath(Guid id) => Path.Combine(OwnerPath, ".idempotency", Idempotency(id).KeyHash + ".json");

        internal string Corrupt(string operation, Guid id)
        {
            var path = operation == "idempotent" ? LedgerPath(id) : HistoryPath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{corrupt evidence", new UTF8Encoding(false));
            return path;
        }

        // Observe only existing registry cardinalities after all operations settle.
        // No new production API and no dependency on SemaphoreSlim's internal waiter layout.
        internal void AssertRetired()
        {
            foreach (var name in new[] { "_locks", "_idempotencyLocks" })
                Assert.Empty(Assert.IsAssignableFrom<ICollection>(typeof(FileConversationMemory)
                    .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Memory)));
        }

        public void Dispose()
        {
            var resolved = Path.GetFullPath(DirectoryPath);
            if (!resolved.StartsWith(_scratchParent + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                !Path.GetFileName(resolved).StartsWith("conversation-lock-reclamation-", StringComparison.Ordinal))
                throw new InvalidOperationException("Fixture cleanup escaped its owned scratch directory.");
            Directory.Delete(resolved, recursive: true);
        }
    }

    private sealed class BlockingLogger : ILogger<FileConversationMemory>, IDisposable
    {
        private readonly ManualResetEventSlim _released = new();
        private int _entered;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Interlocked.Exchange(ref _entered, 1) != 0) return;
            Entered.TrySetResult();
            if (!_released.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Test did not release its controlled log callback.");
        }
        internal void Release() => _released.Set();
        public void Dispose() => _released.Dispose();
    }
}
