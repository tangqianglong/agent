namespace CodingAgent.Infrastructure.Agents;

internal interface IOpenAIModelRoutingSnapshotSource
{
    OpenAIModelRoutingSnapshot RoutingSnapshot { get; }
}

/// <summary>Owned routing policy shared by selection and durable evidence, never caller-owned lists.</summary>
internal sealed class OpenAIModelRoutingSnapshot
{
    // Only the unchanged router and default selector see this private representation. No reference escapes.
    private readonly OpenAIOptions _routing;

    private OpenAIModelRoutingSnapshot(OpenAIOptions routing)
    {
        _routing = routing;
        PreferredPlanningModels = routing.PreferredPlanningModels.AsReadOnly();
        PreferredCodingModels = routing.PreferredCodingModels.AsReadOnly();
        PreferredReviewModels = routing.PreferredReviewModels.AsReadOnly();
        AdditionalAutonomousModels = routing.AdditionalAutonomousModels.AsReadOnly();
    }

    internal string ModelId => _routing.ModelId;
    internal bool AutoSelectModel => _routing.AutoSelectModel;
    internal bool AutonomousModelRouting => _routing.AutonomousModelRouting;
    internal string MinimumAutonomousModelVersion => _routing.MinimumAutonomousModelVersion;
    internal IReadOnlyList<string> PreferredPlanningModels { get; }
    internal IReadOnlyList<string> PreferredCodingModels { get; }
    internal IReadOnlyList<string> PreferredReviewModels { get; }
    internal IReadOnlyList<string> AdditionalAutonomousModels { get; }

    internal static OpenAIModelRoutingSnapshot Capture(OpenAIOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var owned = new OpenAIOptions
        {
            ModelId = options.ModelId,
            AutoSelectModel = options.AutoSelectModel,
            AutonomousModelRouting = options.AutonomousModelRouting,
            MinimumAutonomousModelVersion = options.MinimumAutonomousModelVersion,
            PreferredPlanningModels = Copy(options.PreferredPlanningModels, nameof(options.PreferredPlanningModels)),
            PreferredCodingModels = Copy(options.PreferredCodingModels, nameof(options.PreferredCodingModels)),
            PreferredReviewModels = Copy(options.PreferredReviewModels, nameof(options.PreferredReviewModels)),
            AdditionalAutonomousModels = Copy(options.AdditionalAutonomousModels, nameof(options.AdditionalAutonomousModels))
        };
        // Validate the detached preferred lists with the existing uniqueness/identity rules.
        // Additional allowlist duplicates remain allowed; no normalization changes durable hashes.
        owned.ValidateProductionRanges();
        return new(owned);
    }

    internal IReadOnlyList<OpenAIModelRouter.Candidate> Route(
        IReadOnlyCollection<string> models, AgentModelRequest request) =>
        OpenAIModelRouter.Route(_routing, models, request);

    internal OpenAIModelSelector.Selection SelectDefault(IReadOnlyCollection<string> models) =>
        OpenAIModelSelector.Select(_routing, models);

    internal bool Matches(OpenAIModelRoutingSnapshot other) =>
        string.Equals(ModelId, other.ModelId, StringComparison.Ordinal) &&
        AutoSelectModel == other.AutoSelectModel &&
        AutonomousModelRouting == other.AutonomousModelRouting &&
        string.Equals(MinimumAutonomousModelVersion, other.MinimumAutonomousModelVersion, StringComparison.Ordinal) &&
        PreferredPlanningModels.SequenceEqual(other.PreferredPlanningModels, StringComparer.Ordinal) &&
        PreferredCodingModels.SequenceEqual(other.PreferredCodingModels, StringComparer.Ordinal) &&
        PreferredReviewModels.SequenceEqual(other.PreferredReviewModels, StringComparer.Ordinal) &&
        AdditionalAutonomousModels.SequenceEqual(other.AdditionalAutonomousModels, StringComparer.Ordinal);

    private static List<string> Copy(List<string>? source, string propertyName)
    {
        if (source is null)
            throw new ArgumentException($"OpenAI:{propertyName} must be a non-null list.", propertyName);
        var count = source.Count;
        if (count > OpenAIOptions.MaximumModelCatalogEntries)
            throw new ArgumentException(
                $"OpenAI:{propertyName} must contain at most {OpenAIOptions.MaximumModelCatalogEntries} entries.", propertyName);
        var owned = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            string model;
            try { model = source[index]; }
            catch (ArgumentOutOfRangeException)
            {
                throw new ArgumentException($"OpenAI:{propertyName} changed during capture.", propertyName);
            }
            if (string.IsNullOrWhiteSpace(model) || model.Length > OpenAIOptions.MaximumModelIdCharacters)
                throw new ArgumentException(
                    $"OpenAI:{propertyName} entries must be nonblank and at most {OpenAIOptions.MaximumModelIdCharacters} characters.", propertyName);
            owned.Add(model);
        }
        // Initial capture is not transactional with concurrent caller writes; validation and use
        // operate on the same detached observed values after this bounded copy.
        return owned;
    }
}
