using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Api.Jobs;

/// <summary>
/// API-host binding for the shared content-tree identity calculator. The production identity is
/// computed once from the exact files beside the API entry assembly and never accepted from
/// configuration, a mutable tag, or an environment variable.
/// </summary>
public static class AgentWriterArtifactIdentityProvider
{
    private static readonly Lazy<AgentWriterArtifactIdentity> SharedIdentity = new(
        () => AgentWriterArtifactIdentityCalculator.Compute(AppContext.BaseDirectory),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static AgentWriterArtifactIdentity Shared => SharedIdentity.Value;

    public static AgentWriterArtifactIdentity Compute(string artifactRoot) =>
        AgentWriterArtifactIdentityCalculator.Compute(artifactRoot);
}
