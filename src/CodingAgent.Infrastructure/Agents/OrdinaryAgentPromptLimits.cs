using CodingAgent.Application.Configuration;

namespace CodingAgent.Infrastructure.Agents;

// Capture before admission: a queued invocation must not materialize a prompt using
// different limits from its reservation. These scalar values retain the existing
// per-use clamps; this is not an atomic snapshot of concurrent configuration writes.
internal readonly record struct OrdinaryAgentPromptLimits(
    int MaxAgentPromptCharacters,
    int MaxConversationEntriesInPrompt,
    int MaxConversationMessageCharacters,
    int MaxConversationPromptCharacters,
    int MaxPlannerFileEntries,
    int MaxDeveloperContextCharacters,
    int MaxPatchJudgeInputCharacters)
{
    public static OrdinaryAgentPromptLimits Capture(AgentOptions options) => new(
        options.MaxAgentPromptCharacters,
        options.MaxConversationEntriesInPrompt,
        options.MaxConversationMessageCharacters,
        options.MaxConversationPromptCharacters,
        options.MaxPlannerFileEntries,
        options.MaxDeveloperContextCharacters,
        options.MaxPatchJudgeInputCharacters);
}
