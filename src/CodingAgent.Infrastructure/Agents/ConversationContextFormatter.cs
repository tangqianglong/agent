using System.Text;
using System.Text.Json;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Agents;

internal static class ConversationContextFormatter
{
    private const int MaximumMetadataCharacters = 256;

    public static bool TryAppend(
        StringBuilder prompt,
        string heading,
        IReadOnlyList<ConversationEntry>? history,
        int maxEntries,
        int maxMessageCharacters,
        int maxSectionCharacters,
        int maxPromptCharacters)
    {
        var promptLimit = Math.Max(1, maxPromptCharacters);
        var sectionLimit = Math.Min(
            Math.Max(1, maxSectionCharacters),
            Math.Max(0, promptLimit - prompt.Length));
        if (sectionLimit <= 0) return false;

        var prefix = string.Concat(heading, Environment.NewLine);
        if ((long)prefix.Length + 2 > sectionLimit) return false;

        var section = new StringBuilder(Math.Min(sectionLimit, 16_384));
        section.Append(prefix);
        if (history is null || history.Count == 0)
        {
            const string emptyPayload = "[]";
            if ((long)section.Length + emptyPayload.Length > sectionLimit) return false;
            section.Append(emptyPayload);
            AppendLineEndingIfRoom(section, sectionLimit);
            prompt.Append(section);
            return true;
        }

        var selected = SelectLatest(history, Math.Max(1, maxEntries));
        var serializedEntries = new List<string>(selected.Count);
        long serializedCharacters = 0;
        for (var index = selected.Count - 1; index >= 0; index--)
        {
            var separatorCharacters = serializedEntries.Count == 0 ? 0 : 1;
            var remaining = sectionLimit - section.Length - 2 - serializedCharacters - separatorCharacters;
            if (remaining <= 0) break;

            var serialized = SerializeWithin(
                selected[index],
                Math.Max(1, maxMessageCharacters),
                checked((int)Math.Min(int.MaxValue, remaining)));
            if (serialized is null) continue;

            serializedEntries.Add(serialized);
            serializedCharacters += serialized.Length + separatorCharacters;
        }

        section.Append('[');
        for (var index = serializedEntries.Count - 1; index >= 0; index--)
        {
            if (index != serializedEntries.Count - 1) section.Append(',');
            section.Append(serializedEntries[index]);
        }
        section.Append(']');
        AppendLineEndingIfRoom(section, sectionLimit);
        prompt.Append(section);
        return true;
    }

    private static List<ConversationEntry> SelectLatest(
        IReadOnlyList<ConversationEntry> history,
        int maxEntries)
    {
        var queue = new PriorityQueue<ConversationEntry, (long Sequence, int Index)>();
        for (var index = 0; index < history.Count; index++)
        {
            var entry = history[index];
            queue.Enqueue(entry, (entry.Sequence, index));
            if (queue.Count > maxEntries) queue.Dequeue();
        }

        var selected = new List<ConversationEntry>(queue.Count);
        while (queue.TryDequeue(out var entry, out _)) selected.Add(entry);
        return selected;
    }

    private static string? SerializeWithin(
        ConversationEntry entry,
        int maxMessageCharacters,
        int maxSerializedCharacters)
    {
        if (maxSerializedCharacters < 32) return null;

        var metadataCharacters = Math.Min(
            MaximumMetadataCharacters,
            Math.Max(1, maxSerializedCharacters / 64));
        var contentCharacters = Math.Min(
            maxMessageCharacters,
            Math.Max(1, maxSerializedCharacters / 12));
        var payload = new
        {
            entry.Sequence,
            entry.RunId,
            entry.Type,
            Role = BoundedText.TruncateMiddle(entry.Role ?? string.Empty, metadataCharacters),
            RecipientRole = entry.RecipientRole is null
                ? null
                : BoundedText.TruncateMiddle(entry.RecipientRole, metadataCharacters),
            Content = BoundedText.TruncateMiddle(entry.Content ?? string.Empty, contentCharacters),
            entry.Timestamp
        };
        var serialized = JsonSerializer.Serialize(payload);
        return serialized.Length <= maxSerializedCharacters ? serialized : null;
    }

    private static void AppendLineEndingIfRoom(StringBuilder builder, int maximumCharacters)
    {
        if ((long)builder.Length + Environment.NewLine.Length <= maximumCharacters)
            builder.AppendLine();
    }
}
