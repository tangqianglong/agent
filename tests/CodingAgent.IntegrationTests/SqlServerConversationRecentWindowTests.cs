using CodingAgent.Api.Configuration;
using CodingAgent.Api.Conversations;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerConversationRecentWindowTests(SqlServerAgentJobStoreDatabase database)
{
    [SqlServerConfiguredFact]
    public async Task RecentWindow_RealSqlSelectsOwnerScopedTailAndPreservesForwardPaging()
    {
        database.RequireAvailable();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgent"] = database.ConnectionString!
        }).Build();
        var options = new AgentConversationOptions();
        IConversationMemory OpenStore() => new SqlServerConversationMemory(configuration, options,
            new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes),
            NullLogger<SqlServerConversationMemory>.Instance);
        var memory = OpenStore();
        var conversationId = Guid.NewGuid();
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var others = new[]
        {
            new AgentResourceOwner(owner.TenantIdSha256, new string('c', 64)),
            new AgentResourceOwner(new string('d', 64), owner.PrincipalIdSha256),
            AgentResourceOwner.LocalDevelopment
        };
        var written = new List<ConversationEntry>();
        for (var index = 1; index <= 205; index++)
            written.Add(await memory.AddAsync(owner, Entry(conversationId, index), CancellationToken.None));
        foreach (var other in others)
            await memory.AddAsync(other, Entry(conversationId, 1), CancellationToken.None);
        var otherConversation = Guid.NewGuid();
        await memory.AddAsync(owner, Entry(otherConversation, 1), CancellationToken.None);

        var restored = OpenStore();
        var recent = await restored.GetAsync(owner, conversationId, CancellationToken.None);
        Assert.Equal(written.TakeLast(200).Select(entry => entry.Id), recent.Select(entry => entry.Id));
        Assert.Equal(Enumerable.Range(6, 200).Select(value => (long)value), recent.Select(entry => entry.Sequence));
        Assert.Equal(written.TakeLast(200).Select(entry => entry.Content), recent.Select(entry => entry.Content));
        var firstPage = await restored.GetAsync(owner, conversationId, 0, 200, CancellationToken.None);
        var nextPage = await restored.GetAsync(owner, conversationId, 200, 500, CancellationToken.None);
        Assert.Equal(written.Select(entry => entry.Id), firstPage.Concat(nextPage).Select(entry => entry.Id));
        foreach (var other in others)
            Assert.Single(await restored.GetAsync(other, conversationId, CancellationToken.None));
        Assert.Single(await restored.GetAsync(conversationId, CancellationToken.None));
        Assert.Single(await restored.GetAsync(owner, otherConversation, CancellationToken.None));
        Assert.Empty(await restored.GetAsync(owner, Guid.NewGuid(), CancellationToken.None));
        var replay = await restored.AddAsync(owner, written[0], CancellationToken.None);
        Assert.Equal(1, replay.Sequence);
        Assert.Equal(recent.Select(entry => entry.Id),
            (await restored.GetAsync(owner, conversationId, CancellationToken.None)).Select(entry => entry.Id));
    }

    private static ConversationEntry Entry(Guid conversationId, int index) => new()
    {
        ConversationId = conversationId,
        RunId = Guid.NewGuid(),
        Type = ConversationEntryType.AgentMessage,
        Role = "Reviewer",
        Content = $"sql-window-entry-{index:D4}"
    };
}
