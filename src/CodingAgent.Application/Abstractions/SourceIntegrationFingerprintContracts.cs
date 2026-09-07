using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Abstractions;

/// <summary>
/// Deterministic identity for the complete source patch set and the semantic state of every
/// affected path before and after applying it. Tree hashes intentionally cover only affected paths;
/// unrelated source changes are protected by the project integration lock and per-file patch hashes.
/// </summary>
public sealed record SourceIntegrationFingerprint
{
    public required string PatchSetHash { get; init; }
    public required string PreTreeHash { get; init; }
    public required string PostTreeHash { get; init; }
    public required IReadOnlyList<string> AffectedPaths { get; init; }
}

/// <summary>
/// Builds replay-stable source integration fingerprints from immutable patch payloads and observes
/// the current source tree without following links or allowing path traversal.
/// </summary>
public interface ISourceIntegrationFingerprintProvider
{
    SourceIntegrationFingerprint Create(IReadOnlyList<CodePatch> patches);

    Task<string> ObserveTreeHashAsync(
        string projectPath,
        IReadOnlyList<string> affectedPaths,
        CancellationToken cancellationToken = default);
}
