using System.Text;
using System.Text.Json;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class ConversationContextFormatterTests
{
    [Fact]
    public void TryAppend_BoundsEscapedJsonAndKeepsItValid()
    {
        const int limit = 400;
        var prompt = new StringBuilder();
        var history = new[]
        {
            Entry(1, string.Concat(Enumerable.Repeat("\"\\\u0001", 20_000)))
        };

        var appended = ConversationContextFormatter.TryAppend(
            prompt,
            "history",
            history,
            maxEntries: 1,
            maxMessageCharacters: 100_000,
            maxSectionCharacters: limit,
            maxPromptCharacters: limit);

        Assert.True(appended);
        Assert.InRange(prompt.Length, 1, limit);
        using var document = JsonDocument.Parse(ReadPayload(prompt));
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
    }

    [Fact]
    public void TryAppend_PrioritizesLatestEntriesWithinTheBound()
    {
        const int limit = 300;
        var prompt = new StringBuilder();
        var history = new[]
        {
            Entry(1, new string('a', 2_000)),
            Entry(2, new string('b', 2_000)),
            Entry(3, new string('c', 2_000))
        };

        var appended = ConversationContextFormatter.TryAppend(
            prompt,
            "history",
            history,
            maxEntries: 3,
            maxMessageCharacters: 2_000,
            maxSectionCharacters: limit,
            maxPromptCharacters: limit);

        Assert.True(appended);
        using var document = JsonDocument.Parse(ReadPayload(prompt));
        var entries = document.RootElement.EnumerateArray().ToArray();
        Assert.NotEmpty(entries);
        Assert.Equal(3, entries[^1].GetProperty("Sequence").GetInt64());
        Assert.DoesNotContain(entries, entry => entry.GetProperty("Sequence").GetInt64() == 1);
    }

    [Fact]
    public void TryAppend_RespectsExistingPromptAndSectionBudgets()
    {
        var prompt = new StringBuilder(new string('x', 90));

        var appended = ConversationContextFormatter.TryAppend(
            prompt,
            "history",
            [Entry(1, "message")],
            maxEntries: 1,
            maxMessageCharacters: 200,
            maxSectionCharacters: 100,
            maxPromptCharacters: 100);

        Assert.False(appended);
        Assert.Equal(90, prompt.Length);
    }

    private static ConversationEntry Entry(long sequence, string content) => new()
    {
        Sequence = sequence,
        RunId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Type = ConversationEntryType.AgentMessage,
        Role = "Developer",
        Content = content,
        Timestamp = DateTimeOffset.Parse("2026-08-19T00:00:00Z")
    };

    private static string ReadPayload(StringBuilder prompt)
    {
        var text = prompt.ToString();
        var separator = text.IndexOf(Environment.NewLine, StringComparison.Ordinal);
        Assert.True(separator >= 0);
        return text[(separator + Environment.NewLine.Length)..];
    }
}
