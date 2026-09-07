namespace CodingAgent.Api.Journal;

/// <summary>
/// Fenced SQL boundary that converges durable LLM operations before their RunAttempt becomes
/// terminal. Implementations must lock the RunAttempt and all child operation/dispatch rows and
/// commit every state change atomically.
/// </summary>
public interface ILlmRunFinalizationStore
{
    Task<RunAttemptLlmOperationConvergence> ConvergeRunAttemptLlmOperationsAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default);
}
