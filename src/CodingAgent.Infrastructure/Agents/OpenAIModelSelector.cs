using System.Globalization;
using System.Text.RegularExpressions;

namespace CodingAgent.Infrastructure.Agents;

internal static partial class OpenAIModelSelector
{
    internal sealed record Selection(string ModelId, string Reason);

    public static Selection Select(OpenAIOptions options, IReadOnlyCollection<string> availableModels)
    {
        var route = OpenAIModelRouter.Route(
            options,
            availableModels,
            new AgentModelRequest(AgentModelPurpose.Coding, 0, "DefaultCodingModel"));
        var selected = route[0];
        var legacyReason = selected.Reason switch
        {
            "autonomous-coding-routing" when selected.ModelId.Contains("codex", StringComparison.OrdinalIgnoreCase) =>
                "highest-version-codex-model",
            "autonomous-coding-routing" => "highest-version-gpt-model",
            "preferred-coding-model" => "preferred-coding-model",
            "autonomous-routing-disabled" => "auto-selection-disabled",
            _ => selected.Reason
        };
        return new Selection(selected.ModelId, legacyReason);
    }

    private static string? Find(IEnumerable<string> models, string requested) =>
        string.IsNullOrWhiteSpace(requested)
            ? null
            : models.FirstOrDefault(model => string.Equals(model, requested.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool IsDeveloperModel(string model) =>
        !model.Contains("auto-review", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("embedding", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("moderation", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("audio", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("image", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("tts", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("transcribe", StringComparison.OrdinalIgnoreCase);

    private static bool IsReducedCapabilityVariant(string model) =>
        model.Contains("mini", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("nano", StringComparison.OrdinalIgnoreCase);

    private static string VersionSortKey(string model)
    {
        var components = NumberRegex().Matches(model)
            .Select(match => long.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value.ToString("D12", CultureInfo.InvariantCulture)
                : "000000000000");
        return string.Join('.', components);
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();
}
