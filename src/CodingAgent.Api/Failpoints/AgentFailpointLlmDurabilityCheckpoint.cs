using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Api.Failpoints;

internal sealed class AgentFailpointLlmDurabilityCheckpoint(IAgentFailpoint failpoint)
    : ILlmDurabilityCheckpoint
{
    public ValueTask AfterProviderResponseBeforeCheckpointAsync(CancellationToken cancellationToken = default) =>
        failpoint.HitAsync(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint, cancellationToken);
}
