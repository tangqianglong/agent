using System.Text;

namespace CodingAgent.Infrastructure.Agents;

internal static class AgentPromptBudget
{
    public static string Build(StringBuilder builder, string role, int maxCharacters)
    {
        var limit = Math.Max(1, maxCharacters);
        if (builder.Length > limit)
            throw new InvalidOperationException($"{role} Prompt 为 {builder.Length} 字符，超过硬上限 {limit}。");
        return builder.ToString();
    }

    // Preflight immutable fragments before copying. In particular, do not concatenate an
    // entire indexed file merely to discover that its optional block will be rejected.
    public static bool TryAppendFragments(StringBuilder builder, int maxCharacters, params ReadOnlySpan<string?> fragments)
    {
        if (!TryMeasureFragments(fragments, builder.Length, maxCharacters, out _)) return false;
        AppendFragments(builder, fragments);
        return true;
    }

    // Developer file content has a separate cumulative section budget. Preserve that
    // policy: the final whole-prompt gate is independent and is not replaced by this check.
    public static bool TryAppendSectionFragments(
        StringBuilder builder, ref int sectionCharacters, int maxCharacters, params ReadOnlySpan<string?> fragments)
    {
        if (!TryMeasureFragments(fragments, sectionCharacters, maxCharacters, out var added)) return false;
        AppendFragments(builder, fragments);
        sectionCharacters += added;
        return true;
    }

    private static bool TryMeasureFragments(
        ReadOnlySpan<string?> fragments, int currentCharacters, int maxCharacters, out int addedCharacters)
    {
        addedCharacters = 0;
        var limit = Math.Max(1, maxCharacters);
        long total = currentCharacters;
        if (total > limit) return false;
        foreach (var fragment in fragments)
        {
            total += fragment?.Length ?? 0;
            if (total > limit) return false;
        }
        addedCharacters = checked((int)(total - currentCharacters));
        return true;
    }

    private static void AppendFragments(StringBuilder builder, ReadOnlySpan<string?> fragments)
    {
        foreach (var fragment in fragments) builder.Append(fragment);
    }

    public static bool TryAppend(StringBuilder builder, string value, int maxCharacters)
    {
        if ((long)builder.Length + value.Length > Math.Max(1, maxCharacters)) return false;
        builder.Append(value);
        return true;
    }
}
