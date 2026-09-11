using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Infrastructure.Agents;

public sealed class OpenAIOptions
{
    public const string SectionName = "OpenAI";
    public const int MinimumJsonRetryCount = 0;
    public const int MaximumJsonRetryCount = 5;
    public const int MinimumRequestTimeoutSeconds = 1;
    public const int MaximumRequestTimeoutSeconds = 3_600;
    public const int MinimumRetryBaseDelayMilliseconds = 0;
    public const int MaximumRetryBaseDelayMilliseconds = 60_000;
    public const int MinimumRetryMaxDelaySeconds = 1;
    public const int MaximumRetryMaxDelaySeconds = 300;
    public const int MinimumModelCatalogCacheSeconds = 1;
    public const int MaximumModelCatalogCacheSeconds = 86_400;
    public const int MinimumCachedModelClients = 1;
    public const int MaximumCachedModelClients = 128;
    public const int MinimumInputTokensPerCall = 1;
    public const int MaximumInputTokensPerCall = 32_000_000;
    public const int MinimumOutputTokensPerCall = 1;
    public const int MaximumOutputTokensPerCall = 1_048_576;
    public const int MaximumModelCatalogEntries = 1_024;
    public const int MaximumModelIdCharacters = 256;
    public const int MaximumModelSelectionReasonCharacters = 256;

    public string ApiKey { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public bool AutoSelectModel { get; set; } = true;
    public bool AutonomousModelRouting { get; set; } = true;
    public string MinimumAutonomousModelVersion { get; set; } = "5.5";
    public List<string> AdditionalAutonomousModels { get; set; } = ["codex-auto-review"];
    public List<string> PreferredPlanningModels { get; set; } = [];
    public List<string> PreferredCodingModels { get; set; } = [];
    public List<string> PreferredReviewModels { get; set; } = [];
    public string? Endpoint { get; set; }
    public string? EgressProxyEndpoint { get; set; }
    public bool RequireEgressProxy { get; set; }
    public int JsonRetryCount { get; set; } = 2;
    public int RequestTimeoutSeconds { get; set; } = 120;
    public int RetryBaseDelayMilliseconds { get; set; } = 500;
    public int RetryMaxDelaySeconds { get; set; } = 8;
    public int MaxResponseCharacters { get; set; } = DurableLlmPayloadLimits.MaximumRawResponseCharacters;
    public int MaxInputTokensPerCall { get; set; } = 1_000_000;
    public int MaxOutputTokensPerCall { get; set; } = 32_768;
    public int ModelCatalogCacheSeconds { get; set; } = 300;
    public int MaxCachedModelClients { get; set; } = 32;

    public void ValidateProductionRanges()
    {
        ValidateIntegerRange(
            JsonRetryCount,
            MinimumJsonRetryCount,
            MaximumJsonRetryCount,
            nameof(JsonRetryCount));
        ValidateIntegerRange(
            RequestTimeoutSeconds,
            MinimumRequestTimeoutSeconds,
            MaximumRequestTimeoutSeconds,
            nameof(RequestTimeoutSeconds));
        ValidateIntegerRange(
            RetryBaseDelayMilliseconds,
            MinimumRetryBaseDelayMilliseconds,
            MaximumRetryBaseDelayMilliseconds,
            nameof(RetryBaseDelayMilliseconds));
        ValidateIntegerRange(
            RetryMaxDelaySeconds,
            MinimumRetryMaxDelaySeconds,
            MaximumRetryMaxDelaySeconds,
            nameof(RetryMaxDelaySeconds));
        ValidateIntegerRange(
            MaxInputTokensPerCall,
            MinimumInputTokensPerCall,
            MaximumInputTokensPerCall,
            nameof(MaxInputTokensPerCall));
        ValidateIntegerRange(
            MaxOutputTokensPerCall,
            MinimumOutputTokensPerCall,
            MaximumOutputTokensPerCall,
            nameof(MaxOutputTokensPerCall));
        ValidateIntegerRange(
            ModelCatalogCacheSeconds,
            MinimumModelCatalogCacheSeconds,
            MaximumModelCatalogCacheSeconds,
            nameof(ModelCatalogCacheSeconds));
        ValidateIntegerRange(
            MaxCachedModelClients,
            MinimumCachedModelClients,
            MaximumCachedModelClients,
            nameof(MaxCachedModelClients));

        if ((long)RetryBaseDelayMilliseconds > (long)RetryMaxDelaySeconds * 1000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RetryMaxDelaySeconds),
                RetryMaxDelaySeconds,
                $"OpenAI:{nameof(RetryMaxDelaySeconds)} must provide at least as much delay as " +
                $"OpenAI:{nameof(RetryBaseDelayMilliseconds)}.");
        }

        ValidatePreferredModels(PreferredPlanningModels, nameof(PreferredPlanningModels));
        ValidatePreferredModels(PreferredCodingModels, nameof(PreferredCodingModels));
        ValidatePreferredModels(PreferredReviewModels, nameof(PreferredReviewModels));
    }

    private static void ValidatePreferredModels(IReadOnlyList<string>? models, string propertyName)
    {
        if (models is null)
        {
            throw new ArgumentException($"OpenAI:{propertyName} must be a non-null list.", propertyName);
        }

        if (models.Count > MaximumModelCatalogEntries)
        {
            throw new ArgumentException(
                $"OpenAI:{propertyName} must contain at most {MaximumModelCatalogEntries} entries.", propertyName);
        }

        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in models)
        {
            if (string.IsNullOrWhiteSpace(model) || model.Length > MaximumModelIdCharacters)
            {
                throw new ArgumentException(
                    $"OpenAI:{propertyName} entries must be nonblank and at most {MaximumModelIdCharacters} characters.",
                    propertyName);
            }

            // Match router lookup identity without rewriting caller-owned preferences.
            if (!identities.Add(model.Trim()))
            {
                throw new ArgumentException(
                    $"OpenAI:{propertyName} entries must be unique after trimming, ignoring case.", propertyName);
            }
        }
    }

    public void ValidateEndpoint() => OpenAIEndpointPolicy.Resolve(Endpoint);

    public void ValidateDurablePayloadLimits()
    {
        if (MaxResponseCharacters is < 1 or > DurableLlmPayloadLimits.MaximumRawResponseCharacters)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxResponseCharacters),
                MaxResponseCharacters,
                $"OpenAI:{nameof(MaxResponseCharacters)} must be between 1 and " +
                $"{DurableLlmPayloadLimits.MaximumRawResponseCharacters} characters so provider responses fit the durable journal.");
        }
    }

    private static void ValidateIntegerRange(int value, int minimum, int maximum, string propertyName)
    {
        if (value < minimum || value > maximum)
        {
            throw new ArgumentOutOfRangeException(
                propertyName,
                value,
                $"OpenAI:{propertyName} must be between {minimum} and {maximum}, inclusive.");
        }
    }
}

public enum AgentModelPurpose
{
    General,
    Planning,
    Coding,
    PatchSelection,
    Reviewing
}

public sealed record AgentModelRequest(
    AgentModelPurpose Purpose,
    int PromptCharacters,
    string ResponseType);

public interface IAgentJsonClient
{
    Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken);

    Task<T> CompleteAsync<T>(
        AgentModelPurpose purpose,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken) =>
        CompleteAsync<T>(systemPrompt, userPrompt, cancellationToken);

    Task<T> CompleteAsync<T>(
        LlmOperationContext operation,
        AgentModelPurpose purpose,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken) =>
        CompleteAsync<T>(purpose, systemPrompt, userPrompt, cancellationToken);
}
