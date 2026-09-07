namespace CodingAgent.Application.Abstractions;

/// <summary>OpenAI-compatible provider model discovery and deterministic selection result. API keys are never included.</summary>
public sealed record OpenAIModelCatalog(
    string Endpoint,
    string ConfiguredModelId,
    bool ConfiguredModelAvailable,
    string SelectedModelId,
    bool SelectedModelAvailable,
    string SelectionReason,
    IReadOnlyList<string> Models,
    DateTimeOffset RetrievedAt)
{
    public IReadOnlyDictionary<string, string> RoleSelections { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

public interface IOpenAIModelCatalog
{
    Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken);
}
