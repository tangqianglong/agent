using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Memory;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecentWindow_NewPromptsAdvancePastFirstPage(bool durable)
    {
        var conversationId = Guid.NewGuid();
        var memory = new InMemoryConversationMemory();
        for (var index = 1; index <= 200; index++)
            await memory.AddAsync(RecentWindowEntry(conversationId, $"history-{index:D4}"), CancellationToken.None);
        var tools = new RecordingTools { DurableStepsEnabled = durable };
        var client = new RecentWindowClient(async () =>
            await memory.AddAsync(RecentWindowEntry(conversationId, "new-instruction-after-200"), CancellationToken.None));
        var context = (durable ? CreateDurableContext(conversationId) : CreateContext()) with { ConversationId = conversationId };
        var sut = new DeveloperAgent(client, LegacyFinishOptions(), tools, memory);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunSessionAsync(
            context, Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));

        Assert.Contains("recent-window-stop", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, client.Prompts.Count);
        Assert.Contains("history-0171", client.Prompts[0], StringComparison.Ordinal);
        Assert.DoesNotContain("new-instruction-after-200", client.Prompts[0], StringComparison.Ordinal);
        Assert.Contains("new-instruction-after-200", client.Prompts[1], StringComparison.Ordinal);
        Assert.DoesNotContain("history-0171", client.Prompts[1], StringComparison.Ordinal);
        Assert.True(tools.Closed);
    }

    [Fact]
    public async Task RecentWindow_ResumeKeepsPreparedPromptButNextPromptSeesLatestMessages()
    {
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var memory = new InMemoryConversationMemory();
        for (var index = 1; index <= 200; index++)
            await memory.AddAsync(RecentWindowEntry(conversationId, $"frozen-history-{index:D4}"), CancellationToken.None);
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext(conversationId);
        var originalClient = new ScriptedJsonClient([new IOException("provider unavailable")]);
        var original = new DeveloperAgent(originalClient, LegacyFinishOptions(), tools, memory);
        await Assert.ThrowsAsync<IOException>(() => original.RunSessionAsync(
            context, runId, NullAgentRunProgressReporter.Instance, CancellationToken.None));
        await memory.AddAsync(RecentWindowEntry(conversationId, "after-recovery-page-boundary"), CancellationToken.None);
        var hidden = RecentWindowEntry(conversationId, "private-other-recipient");
        hidden.RecipientRole = "OtherDeveloper";
        await memory.AddAsync(hidden, CancellationToken.None);
        var client = new ScriptedJsonClient([new GetDiffAction(), new AbortAction { Message = "recent-window-stop" }]);
        var resumed = new DeveloperAgent(client, LegacyFinishOptions(), tools, memory);

        await Assert.ThrowsAsync<InvalidOperationException>(() => resumed.RunSessionAsync(
            context, runId, NullAgentRunProgressReporter.Instance, CancellationToken.None));

        Assert.Equal(2, client.Prompts.Count);
        Assert.Equal(Assert.Single(originalClient.Prompts), client.Prompts[0]);
        Assert.DoesNotContain("after-recovery-page-boundary", client.Prompts[0], StringComparison.Ordinal);
        Assert.Contains("after-recovery-page-boundary", client.Prompts[1], StringComparison.Ordinal);
        Assert.All(client.Prompts, prompt => Assert.DoesNotContain("private-other-recipient", prompt, StringComparison.Ordinal));
        Assert.True(tools.Closed);
    }

    [Fact]
    public async Task RecentWindow_PromptRetainsOwnerRecipientAndEntryCapBoundaries()
    {
        var conversationId = Guid.NewGuid();
        var memory = new InMemoryConversationMemory();
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var other = new AgentResourceOwner(owner.TenantIdSha256, new string('c', 64));
        for (var index = 1; index <= 205; index++)
        {
            var entry = RecentWindowEntry(conversationId, $"owned-history-{index:D4}");
            if (index == 204) entry.RecipientRole = "OtherDeveloper";
            if (index == 203) entry.RecipientRole = "Developer";
            await memory.AddAsync(owner, entry, CancellationToken.None);
            await memory.AddAsync(other, RecentWindowEntry(conversationId, $"foreign-history-{index:D4}"), CancellationToken.None);
        }
        var options = LegacyFinishOptions();
        options.MaxConversationEntriesInPrompt = 2;
        var expected = new IOException("observed prompt");
        var client = new ScriptedJsonClient([expected]);
        var tools = new RecordingTools();
        var sut = new DeveloperAgent(client, options, tools, memory);
        var error = await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
            CreateContext() with { ConversationId = conversationId, Owner = owner }, Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance, CancellationToken.None));

        Assert.Same(expected, error);
        var prompt = Assert.Single(client.Prompts);
        Assert.Contains("owned-history-0205", prompt, StringComparison.Ordinal);
        Assert.Contains("owned-history-0203", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("owned-history-0204", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("owned-history-0202", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("foreign-history-", prompt, StringComparison.Ordinal);
        Assert.True(tools.Closed);
    }

    [Fact]
    public async Task RecentWindow_VisibilityDoesNotBackfillBeyondBoundedRawHistory()
    {
        var conversationId = Guid.NewGuid();
        var memory = new InMemoryConversationMemory();
        await memory.AddAsync(RecentWindowEntry(conversationId, "old-visible-outside-window"), CancellationToken.None);
        for (var index = 1; index <= 200; index++)
        {
            var hidden = RecentWindowEntry(conversationId, "hidden-in-raw-window");
            hidden.RecipientRole = "OtherDeveloper";
            await memory.AddAsync(hidden, CancellationToken.None);
        }
        var client = new ScriptedJsonClient([new IOException("observed prompt")]);
        var sut = new DeveloperAgent(client, LegacyFinishOptions(), new RecordingTools(), memory);
        await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
            CreateContext() with { ConversationId = conversationId }, Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance, CancellationToken.None));
        var prompt = Assert.Single(client.Prompts);
        Assert.DoesNotContain("old-visible-outside-window", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden-in-raw-window", prompt, StringComparison.Ordinal);
    }

    private static ConversationEntry RecentWindowEntry(Guid conversationId, string content) => new()
    {
        ConversationId = conversationId,
        RunId = Guid.NewGuid(),
        Role = "Reviewer",
        Type = ConversationEntryType.AgentMessage,
        Content = content
    };

    private sealed class RecentWindowClient(Func<Task> append) : IAgentJsonClient
    {
        public List<string> Prompts { get; } = [];
        public async Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Assert.Equal(typeof(DeveloperAction), typeof(T));
            Prompts.Add(userPrompt);
            DeveloperAction result;
            if (Prompts.Count == 1)
            {
                await append();
                result = new GetDiffAction();
            }
            else
                result = new AbortAction { Message = "recent-window-stop" };
            return (T)(object)result;
        }
    }
}
