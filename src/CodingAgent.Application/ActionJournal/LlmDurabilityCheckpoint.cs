namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Process-boundary hook invoked after an LLM provider response is observed in memory but before the
/// raw response is durably checkpointed. Production uses a no-op implementation; fault-injection
/// hosts can stop or fail the worker at this exact recovery boundary.
/// </summary>
public interface ILlmDurabilityCheckpoint
{
    ValueTask AfterProviderResponseBeforeCheckpointAsync(CancellationToken cancellationToken = default);
}

public sealed class NoopLlmDurabilityCheckpoint : ILlmDurabilityCheckpoint
{
    public static NoopLlmDurabilityCheckpoint Instance { get; } = new();

    private NoopLlmDurabilityCheckpoint()
    {
    }

    public ValueTask AfterProviderResponseBeforeCheckpointAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }
}
