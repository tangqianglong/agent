namespace CodingAgent.Api.Journal;

public interface IActionJournalRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<RunAttemptHandle> PrepareRunAttemptAsync(
        ActionJournalLease lease,
        RunAttemptDefinition definition,
        CancellationToken cancellationToken = default);

    Task<RunAttemptHandle> BeginRunAttemptFinalizationAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        RunAttemptFinalization finalization,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This action journal does not support durable run finalization intents.");

    Task<RunAttemptActionConvergence> ConvergeRunAttemptActionsAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default);

    Task<RunAttemptHandle> TransitionRunAttemptAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        RunAttemptTransition transition,
        CancellationToken cancellationToken = default);

    Task<NodeExecutionHandle> PrepareNodeExecutionAsync(
        ActionJournalLease lease,
        NodeExecutionDefinition definition,
        CancellationToken cancellationToken = default);

    Task<ActionOperationHandle> PrepareActionOperationAsync(
        ActionJournalLease lease,
        ActionOperationDefinition definition,
        CancellationToken cancellationToken = default);

    Task<ActionOperationHandle> TransitionActionOperationAsync(
        ActionJournalLease lease,
        Guid operationId,
        ActionOperationTransition transition,
        CancellationToken cancellationToken = default);

    Task<VerifiedActionOutput?> GetVerifiedOutputAsync(
        Guid operationId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ActionOperationEvent>> GetEventsAsync(
        Guid operationId,
        CancellationToken cancellationToken = default);
}
