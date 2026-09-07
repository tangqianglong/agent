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

    public static bool TryAppend(StringBuilder builder, string value, int maxCharacters)
    {
        if ((long)builder.Length + value.Length > Math.Max(1, maxCharacters)) return false;
        builder.Append(value);
        return true;
    }
}
