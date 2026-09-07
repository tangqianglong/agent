using System.Globalization;
using System.Text.RegularExpressions;

namespace CodingAgent.Infrastructure.Agents;

internal static partial class OpenAIModelRouter
{
    internal sealed record Candidate(string ModelId, string Reason, int RoleScore, string VersionKey);

    public static IReadOnlyList<Candidate> Route(
        OpenAIOptions options,
        IReadOnlyCollection<string> availableModels,
        AgentModelRequest request)
    {
        var models = availableModels
            .Where(model => !string.IsNullOrWhiteSpace(model))
            .Select(model => model.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(IsChatModel)
            .ToArray();

        if (models.Length == 0)
            throw new InvalidOperationException("The configured provider returned no usable chat models.");

        var configured = Find(models, options.ModelId);
        if (!options.AutoSelectModel || !options.AutonomousModelRouting)
        {
            if (configured is null)
                throw new InvalidOperationException($"Configured model '{options.ModelId}' is not exposed by the provider.");
            return [new Candidate(configured, "autonomous-routing-disabled", int.MaxValue, VersionSortKey(configured))];
        }

        var autonomousModels = models
            .Where(model => IsRecommendedAutonomousModel(options, model))
            .ToArray();

        var preferred = PreferredFor(options, request.Purpose)
            .Select((model, index) => new { Model = Find(autonomousModels, model), Index = index })
            .Where(item => item.Model is not null && IsAllowedForPurpose(item.Model, request.Purpose))
            .ToDictionary(item => item.Model!, item => item.Index, StringComparer.OrdinalIgnoreCase);

        var routed = autonomousModels
            .Where(model => IsAllowedForPurpose(model, request.Purpose))
            .Select(model =>
            {
                var preferredScore = preferred.TryGetValue(model, out var index) ? 100_000 - index : 0;
                var roleScore = preferredScore + ScoreForPurpose(model, request.Purpose);
                return new Candidate(
                    model,
                    preferredScore > 0
                        ? $"preferred-{PurposeName(request.Purpose)}-model"
                        : $"autonomous-{PurposeName(request.Purpose)}-routing",
                    roleScore,
                    VersionSortKey(model));
            })
            .OrderByDescending(candidate => candidate.RoleScore)
            .ThenByDescending(candidate => candidate.VersionKey, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.ModelId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (configured is not null
            && IsRecommendedAutonomousModel(options, configured)
            && IsAllowedForPurpose(configured, request.Purpose)
            && routed.All(candidate => !candidate.ModelId.Equals(configured, StringComparison.OrdinalIgnoreCase)))
        {
            routed.Add(new Candidate(
                configured,
                "configured-model-last-resort",
                int.MinValue,
                VersionSortKey(configured)));
        }

        if (routed.Count == 0)
        {
            throw new InvalidOperationException(
                $"No provider model can serve the {request.Purpose} agent purpose under the autonomous policy " +
                $"(minimum version {options.MinimumAutonomousModelVersion}; additional models: " +
                $"{string.Join(", ", options.AdditionalAutonomousModels)}).");
        }

        return routed;
    }

    private static IReadOnlyList<string> PreferredFor(OpenAIOptions options, AgentModelPurpose purpose) =>
        purpose switch
        {
            AgentModelPurpose.Planning => options.PreferredPlanningModels,
            AgentModelPurpose.Coding => options.PreferredCodingModels,
            AgentModelPurpose.PatchSelection or AgentModelPurpose.Reviewing => options.PreferredReviewModels,
            _ => options.PreferredCodingModels
        };

    private static int ScoreForPurpose(string model, AgentModelPurpose purpose)
    {
        var codex = model.Contains("codex", StringComparison.OrdinalIgnoreCase);
        var review = IsReviewOnlyModel(model);
        var gpt = model.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase);
        var reduced = IsReducedCapabilityVariant(model);

        return purpose switch
        {
            AgentModelPurpose.Planning =>
                (gpt && !codex ? 4_000 : codex ? 2_700 : 1_000) - (reduced ? 1_500 : 0) - (review ? 5_000 : 0),
            AgentModelPurpose.Coding =>
                (codex ? 5_000 : gpt ? 2_500 : 1_000) - (reduced ? 1_500 : 0) - (review ? 10_000 : 0),
            AgentModelPurpose.PatchSelection =>
                (review ? 5_500 : gpt && !codex ? 4_000 : codex ? 3_500 : 1_000) - (reduced ? 1_000 : 0),
            AgentModelPurpose.Reviewing =>
                (review ? 6_000 : codex ? 4_500 : gpt ? 3_500 : 1_000) - (reduced ? 1_000 : 0),
            _ =>
                (codex ? 4_500 : gpt ? 3_500 : 1_000) - (reduced ? 1_000 : 0) - (review ? 5_000 : 0)
        };
    }

    private static bool IsRecommendedAutonomousModel(OpenAIOptions options, string model)
    {
        if (options.AdditionalAutonomousModels.Contains(model, StringComparer.OrdinalIgnoreCase))
            return true;

        if (!Version.TryParse(options.MinimumAutonomousModelVersion, out var minimumVersion))
        {
            throw new InvalidOperationException(
                $"OpenAI:MinimumAutonomousModelVersion '{options.MinimumAutonomousModelVersion}' is invalid.");
        }

        var match = ModelVersionRegex().Match(model);
        return match.Success
            && Version.TryParse(match.Value, out var modelVersion)
            && modelVersion >= minimumVersion;
    }

    private static bool IsAllowedForPurpose(string model, AgentModelPurpose purpose) =>
        purpose is AgentModelPurpose.PatchSelection or AgentModelPurpose.Reviewing || !IsReviewOnlyModel(model);

    private static bool IsChatModel(string model) =>
        !model.Contains("embedding", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("moderation", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("audio", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("image", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("tts", StringComparison.OrdinalIgnoreCase) &&
        !model.Contains("transcribe", StringComparison.OrdinalIgnoreCase);

    private static bool IsReviewOnlyModel(string model) =>
        model.Contains("auto-review", StringComparison.OrdinalIgnoreCase);

    private static bool IsReducedCapabilityVariant(string model) =>
        model.Contains("mini", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("nano", StringComparison.OrdinalIgnoreCase);

    private static string? Find(IEnumerable<string> models, string requested) =>
        string.IsNullOrWhiteSpace(requested)
            ? null
            : models.FirstOrDefault(model => string.Equals(model, requested.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string PurposeName(AgentModelPurpose purpose) => purpose.ToString().ToLowerInvariant();

    private static string VersionSortKey(string model)
    {
        var components = NumberRegex().Matches(model)
            .Select(match => long.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value.ToString("D12", CultureInfo.InvariantCulture)
                : "000000000000");
        return string.Join('.', components);
    }

    [GeneratedRegex(@"(?<!\d)\d+\.\d+(?:\.\d+)*(?!\d)")]
    private static partial Regex ModelVersionRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();
}
