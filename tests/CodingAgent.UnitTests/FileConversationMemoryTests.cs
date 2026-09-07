using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class FileConversationMemoryTests
{
    [Fact]
    public async Task AddAsync_PersistsOrderedEntriesAndSupportsIncrementalRead()
    {
        var storagePath = CreateStoragePath();
        try
        {
            var sut = CreateMemory(storagePath);
            var conversationId = Guid.NewGuid();

            var first = await sut.AddAsync(CreateEntry(conversationId, "Architect", "first"), CancellationToken.None);
            var second = await sut.AddAsync(CreateEntry(conversationId, "Developer", "second"), CancellationToken.None);
            var third = await sut.AddAsync(CreateEntry(conversationId, "Reviewer", "third"), CancellationToken.None);

            var incremental = await sut.GetAsync(conversationId, first.Sequence, 1, CancellationToken.None);

            Assert.Equal(1, first.Sequence);
            Assert.Equal(2, second.Sequence);
            Assert.Equal(3, third.Sequence);
            var entry = Assert.Single(incremental);
            Assert.Equal(second.Id, entry.Id);
            Assert.Equal("second", entry.Content);
        }
        finally
        {
            DeleteStoragePath(storagePath);
        }
    }

    [Fact]
    public async Task NewInstance_RestoresConversationFromDiskAndContinuesSequence()
    {
        var storagePath = CreateStoragePath();
        try
        {
            var conversationId = Guid.NewGuid();
            var original = CreateMemory(storagePath);
            var written = await original.AddAsync(
                CreateEntry(conversationId, "Developer", "persisted", "Reviewer"),
                CancellationToken.None);

            var restored = CreateMemory(storagePath);
            var entries = await restored.GetAsync(conversationId, CancellationToken.None);
            var next = await restored.AddAsync(CreateEntry(conversationId, "Reviewer", "restored"), CancellationToken.None);

            var entry = Assert.Single(entries);
            Assert.Equal(written.Id, entry.Id);
            Assert.Equal("persisted", entry.Content);
            Assert.Equal("Reviewer", entry.RecipientRole);
            Assert.Equal(2, next.Sequence);
        }
        finally
        {
            DeleteStoragePath(storagePath);
        }
    }

    [Fact]
    public async Task AddAsync_ReplayAcrossProcessInstance_IsIdempotentAndRejectsDrift()
    {
        var storagePath = CreateStoragePath();
        try
        {
            var conversationId = Guid.NewGuid();
            var runId = Guid.NewGuid();
            var entryId = Guid.NewGuid();
            ConversationEntry Create(string content) => new()
            {
                Id = entryId,
                ConversationId = conversationId,
                RunId = runId,
                Type = ConversationEntryType.Plan,
                Role = "PlannerAgent",
                Content = content
            };

            var first = await CreateMemory(storagePath).AddAsync(Create("stable"), CancellationToken.None);
            var restored = CreateMemory(storagePath);
            var replay = await restored.AddAsync(Create("stable"), CancellationToken.None);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restored.AddAsync(Create("drifted"), CancellationToken.None));

            Assert.Equal(first.Sequence, replay.Sequence);
            Assert.Equal(first.Timestamp, replay.Timestamp);
            Assert.Contains(entryId.ToString(), error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Single(await restored.GetAsync(conversationId, CancellationToken.None));
        }
        finally
        {
            DeleteStoragePath(storagePath);
        }
    }

    [Fact]
    public async Task AddIdempotentAsync_RestartReplaysAuthoritativeEntryAndPersistsOnlyDigests()
    {
        var storagePath = CreateStoragePath();
        const string rawKey = "conversation-secret-idempotency-key";
        try
        {
            var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
            var conversationId = Guid.NewGuid();
            var runId = Guid.NewGuid();
            var keyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey)));
            var idempotency = new ConversationMessageIdempotency(keyHash, new string('c', 64));
            ConversationEntry Create() => new()
            {
                ConversationId = conversationId,
                RunId = runId,
                Type = ConversationEntryType.AgentMessage,
                Role = "Architect",
                Content = "durable replay"
            };

            var first = await CreateMemory(storagePath).AddIdempotentAsync(
                owner,
                Create(),
                idempotency,
                CancellationToken.None);
            var replay = await CreateMemory(storagePath).AddIdempotentAsync(
                owner,
                Create(),
                idempotency,
                CancellationToken.None);

            Assert.False(first.Replayed);
            Assert.True(replay.Replayed);
            Assert.Equal(first.Entry.Id, replay.Entry.Id);
            Assert.Equal(first.Entry.Sequence, replay.Entry.Sequence);
            Assert.Equal(first.Entry.Timestamp, replay.Entry.Timestamp);
            Assert.Single(await CreateMemory(storagePath).GetAsync(owner, conversationId, CancellationToken.None));
            var persisted = string.Join(
                "\n",
                Directory.EnumerateFiles(storagePath, "*", SearchOption.AllDirectories)
                    .Select(File.ReadAllText));
            Assert.DoesNotContain(rawKey, persisted, StringComparison.Ordinal);
            Assert.Contains(keyHash, persisted, StringComparison.Ordinal);
        }
        finally
        {
            DeleteStoragePath(storagePath);
        }
    }

    [Fact]
    public async Task AddIdempotentAsync_SameKeyDifferentRequestConflictsAcrossRestart()
    {
        var storagePath = CreateStoragePath();
        try
        {
            var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
            var keyHash = new string('c', 64);
            var firstConversation = Guid.NewGuid();

            await CreateMemory(storagePath).AddIdempotentAsync(
                owner,
                CreateEntry(firstConversation, "Architect", "original"),
                new ConversationMessageIdempotency(keyHash, new string('d', 64)),
                CancellationToken.None);
            await Assert.ThrowsAsync<ConversationIdempotencyConflictException>(() =>
                CreateMemory(storagePath).AddIdempotentAsync(
                    owner,
                    CreateEntry(Guid.NewGuid(), "Architect", "drifted"),
                    new ConversationMessageIdempotency(keyHash, new string('e', 64)),
                    CancellationToken.None));

            Assert.Single(await CreateMemory(storagePath).GetAsync(owner, firstConversation, CancellationToken.None));
        }
        finally
        {
            DeleteStoragePath(storagePath);
        }
    }

    [Fact]
    public async Task DifferentConversationIds_AreStoredInSeparateFiles()
    {
        var storagePath = CreateStoragePath();
        try
        {
            var sut = CreateMemory(storagePath);
            var firstConversation = Guid.NewGuid();
            var secondConversation = Guid.NewGuid();
            await sut.AddAsync(CreateEntry(firstConversation, "A", "one"), CancellationToken.None);
            await sut.AddAsync(CreateEntry(secondConversation, "B", "two"), CancellationToken.None);

            var firstEntries = await sut.GetAsync(firstConversation, CancellationToken.None);
            var secondEntries = await sut.GetAsync(secondConversation, CancellationToken.None);

            Assert.Equal("one", Assert.Single(firstEntries).Content);
            Assert.Equal("two", Assert.Single(secondEntries).Content);
            Assert.True(File.Exists(Path.Combine(storagePath, $"{firstConversation:N}.json")));
            Assert.True(File.Exists(Path.Combine(storagePath, $"{secondConversation:N}.json")));
        }
        finally
        {
            DeleteStoragePath(storagePath);
        }
    }

    [Fact]
    public async Task SuccessfulWrites_DoNotLeaveTemporaryFiles()
    {
        var storagePath = CreateStoragePath();
        try
        {
            var sut = CreateMemory(storagePath);
            var conversationId = Guid.NewGuid();

            await sut.AddAsync(CreateEntry(conversationId, "Developer", "one"), CancellationToken.None);
            await sut.AddAsync(CreateEntry(conversationId, "Developer", "two"), CancellationToken.None);

            Assert.Empty(Directory.EnumerateFiles(storagePath, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            DeleteStoragePath(storagePath);
        }
    }

    private static FileConversationMemory CreateMemory(string storagePath) =>
        new(storagePath, NullLogger<FileConversationMemory>.Instance);

    private static ConversationEntry CreateEntry(Guid conversationId, string role, string content, string? recipientRole = null) =>
        new()
        {
            ConversationId = conversationId,
            RunId = Guid.NewGuid(),
            Type = ConversationEntryType.AgentMessage,
            Role = role,
            RecipientRole = recipientRole,
            Content = content
        };

    private static string CreateStoragePath() =>
        Path.Combine(Path.GetTempPath(), "CodingAgent.UnitTests", Guid.NewGuid().ToString("N"));

    private static void DeleteStoragePath(string storagePath)
    {
        if (Directory.Exists(storagePath)) Directory.Delete(storagePath, recursive: true);
    }
}
