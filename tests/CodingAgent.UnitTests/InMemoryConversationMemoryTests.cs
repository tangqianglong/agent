using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Memory;

namespace CodingAgent.UnitTests;

public sealed class InMemoryConversationMemoryTests
{
    [Fact]
    public async Task SharedConversation_AssignsOrderedSequencesAndSupportsIncrementalRead()
    {
        var sut = new InMemoryConversationMemory();
        var conversationId = Guid.NewGuid();

        var first = await sut.AddAsync(new ConversationEntry
        {
            ConversationId = conversationId,
            RunId = Guid.NewGuid(),
            Type = ConversationEntryType.AgentMessage,
            Role = "Architect",
            Content = "Use IClock abstraction."
        }, CancellationToken.None);
        var second = await sut.AddAsync(new ConversationEntry
        {
            ConversationId = conversationId,
            RunId = Guid.NewGuid(),
            Type = ConversationEntryType.AgentMessage,
            Role = "TestEngineer",
            RecipientRole = "BackendDeveloper",
            Content = "Please keep constructor compatible."
        }, CancellationToken.None);

        var incremental = await sut.GetAsync(conversationId, first.Sequence, 10, CancellationToken.None);

        Assert.Equal(1, first.Sequence);
        Assert.Equal(2, second.Sequence);
        var message = Assert.Single(incremental);
        Assert.Equal(second.Id, message.Id);
        Assert.Equal("BackendDeveloper", message.RecipientRole);
    }

    [Fact]
    public async Task AddAsync_ReplayWithSameEntryId_IsIdempotentAndRejectsDrift()
    {
        var sut = new InMemoryConversationMemory();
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

        var first = await sut.AddAsync(Create("stable"), CancellationToken.None);
        var replay = await sut.AddAsync(Create("stable"), CancellationToken.None);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.AddAsync(Create("drifted"), CancellationToken.None));

        Assert.Equal(first.Sequence, replay.Sequence);
        Assert.Equal(first.Timestamp, replay.Timestamp);
        Assert.Contains(entryId.ToString(), error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await sut.GetAsync(conversationId, CancellationToken.None));
    }

    [Fact]
    public async Task AddIdempotentAsync_ConcurrentEquivalentRequests_CreateOneEntryAndReplayIt()
    {
        var sut = new InMemoryConversationMemory();
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var idempotency = new ConversationMessageIdempotency(new string('c', 64), new string('d', 64));

        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
            sut.AddIdempotentAsync(owner, new ConversationEntry
            {
                ConversationId = conversationId,
                RunId = runId,
                Type = ConversationEntryType.AgentMessage,
                Role = "Architect",
                Content = "same canonical request"
            }, idempotency, CancellationToken.None)));

        Assert.Single(results.Select(result => result.Entry.Id).Distinct());
        Assert.Single(results.Select(result => result.Entry.Sequence).Distinct());
        Assert.Single(results.Select(result => result.Entry.Timestamp).Distinct());
        Assert.Single(results, result => !result.Replayed);
        Assert.Equal(31, results.Count(result => result.Replayed));
        Assert.Single(await sut.GetAsync(owner, conversationId, CancellationToken.None));
    }

    [Fact]
    public async Task AddIdempotentAsync_RejectsRequestDriftAndIsolatesPrincipalScope()
    {
        var sut = new InMemoryConversationMemory();
        var ownerA = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var ownerB = new AgentResourceOwner(new string('a', 64), new string('e', 64));
        var conversationId = Guid.NewGuid();
        var keyHash = new string('c', 64);

        var first = await sut.AddIdempotentAsync(
            ownerA,
            CreateIdempotentEntry(conversationId, "owner A"),
            new ConversationMessageIdempotency(keyHash, new string('d', 64)),
            CancellationToken.None);
        var secondOwner = await sut.AddIdempotentAsync(
            ownerB,
            CreateIdempotentEntry(conversationId, "owner B"),
            new ConversationMessageIdempotency(keyHash, new string('f', 64)),
            CancellationToken.None);
        await Assert.ThrowsAsync<ConversationIdempotencyConflictException>(() =>
            sut.AddIdempotentAsync(
                ownerA,
                CreateIdempotentEntry(Guid.NewGuid(), "drifted"),
                new ConversationMessageIdempotency(keyHash, new string('0', 64)),
                CancellationToken.None));

        Assert.False(first.Replayed);
        Assert.False(secondOwner.Replayed);
        Assert.Equal(1, first.Entry.Sequence);
        Assert.Equal(1, secondOwner.Entry.Sequence);
        Assert.Equal("owner A", Assert.Single(await sut.GetAsync(ownerA, conversationId, CancellationToken.None)).Content);
        Assert.Equal("owner B", Assert.Single(await sut.GetAsync(ownerB, conversationId, CancellationToken.None)).Content);
    }

    [Fact]
    public async Task SharedConversation_IsolatesDifferentConversationIds()
    {
        var sut = new InMemoryConversationMemory();
        var firstConversation = Guid.NewGuid();
        var secondConversation = Guid.NewGuid();
        await sut.AddAsync(new ConversationEntry { ConversationId = firstConversation, Role = "A", Content = "one" }, CancellationToken.None);
        await sut.AddAsync(new ConversationEntry { ConversationId = secondConversation, Role = "B", Content = "two" }, CancellationToken.None);

        var values = await sut.GetAsync(firstConversation, CancellationToken.None);

        var value = Assert.Single(values);
        Assert.Equal("one", value.Content);
    }
    private static ConversationEntry CreateIdempotentEntry(Guid conversationId, string content) => new()
    {
        ConversationId = conversationId,
        RunId = Guid.NewGuid(),
        Type = ConversationEntryType.AgentMessage,
        Role = "Architect",
        Content = content
    };
}
