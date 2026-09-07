using CodingAgent.Api.Journal;

namespace CodingAgent.IntegrationTests;

internal sealed class NoopDeveloperSessionRunFinalizationStore : IDeveloperSessionRunFinalizationStore
{
    public static readonly NoopDeveloperSessionRunFinalizationStore Instance = new();

    private NoopDeveloperSessionRunFinalizationStore()
    {
    }

    public Task<RunAttemptDeveloperSessionConvergence> ConvergeRunAttemptDeveloperSessionsAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new RunAttemptDeveloperSessionConvergence(0, 0, 0, 0));
}
