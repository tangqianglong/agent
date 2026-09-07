namespace CodingAgent.Api.Journal;

/// <summary>
/// Fenced SQL boundary that converges durable Developer-session checkpoints before their
/// RunAttempt becomes terminal. Implementations must lock the job lease, RunAttempt,
/// checkpoints, and child step/result rows in a single serializable transaction.
/// </summary>
public interface IDeveloperSessionRunFinalizationStore
{
    Task<RunAttemptDeveloperSessionConvergence> ConvergeRunAttemptDeveloperSessionsAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default);
}

internal static class DeveloperSessionRunFinalizationProtocol
{
    public const string PreparedTerminationCode = "run_finalization_not_materialized";
    public const string MaterializedManualRecoveryCode = "materialized_session_unfinished";
}
