using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    public static IEnumerable<object[]> ProcessUncertaintyHostCases()
    {
        foreach (var kind in new[] { "raw", "wrapped", "aggregate", "durable-control", "ordinary-control" })
        foreach (var cancel in new[] { false, true })
            yield return [kind, cancel];
    }

    [Theory]
    [MemberData(nameof(ProcessUncertaintyHostCases))]
    public async Task ProcessUncertainty_HostQuarantinesAndBlocksRetryInsteadOfFinalizingUnknownProcess(string kind, bool cancel)
    {
        var uncertain = new CommandProcessOutcomeIndeterminateException("Process terminal state is not proven.");
        Exception failure = kind switch
        {
            "raw" => uncertain,
            "wrapped" => new InvalidOperationException("Command adapter failed.", uncertain),
            "aggregate" => new AggregateException(new InvalidOperationException("Other settled failure."), uncertain),
            "durable-control" => new DurableOperationIntegrityException("Existing durable integrity contract."),
            _ => new InvalidOperationException("Ordinary failure without a dispatched-process uncertainty signal.")
        };
        var manual = kind != "ordinary-control";
        var store = new InMemoryDurableLeaseStore();
        var journal = new RecordingApprovalJournalRepository();
        var workspaces = new CountingWorkspaceManager();
        var orchestrator = new ProcessUncertaintyOrchestrator(failure);
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateManager(services, store, "process-uncertainty-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" }, actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        Guid jobId = default;
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            jobId = created.JobId;
            await orchestrator.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(orchestrator.Release.Task.IsCompleted);
            Assert.Equal(1, orchestrator.CallCount);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(0, workspaces.QuarantineCalls);
            if (cancel)
            {
                var cancellation = await manager.CancelAsync(jobId, CancellationToken.None);
                Assert.True(cancellation?.CancellationRequested);
            }
            orchestrator.Release.TrySetResult();
            var stored = await WaitForStoredAsync(store, jobId, snapshot => snapshot.Job.IsTerminal &&
                snapshot.Events.Any(e => e.Progress.EventType is "job.failed" or "job.manual-recovery-required"), TimeSpan.FromSeconds(10));
            Assert.Equal(AgentJobStatus.Failed, stored.Job.Status);
            Assert.Equal(cancel, stored.Job.CancellationRequested);
            Assert.Equal(manual ? RunAttemptStatus.ManualRecovery : RunAttemptStatus.Failed, journal.Status);
            Assert.Equal(manual ? RunAttemptStatus.ManualRecovery : RunAttemptStatus.Failed, journal.FinalizationTarget);
            Assert.Equal(manual ? 1 : 0, workspaces.QuarantineCalls);
            Assert.Equal(manual ? 0 : 1, workspaces.FinalizationCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.ArchiveCalls);
            var terminalType = manual ? "job.manual-recovery-required" : "job.failed";
            Assert.Single(stored.Events, e => e.Progress.EventType == terminalType);
            Assert.DoesNotContain(stored.Events, e => e.Progress.EventType == (manual ? "job.failed" : "job.manual-recovery-required"));
            Assert.DoesNotContain(stored.Events, e => e.Progress.EventType is "job.source-lease-recovery-scheduled" or "job.completed");
            Assert.Equal(1, orchestrator.CallCount);
            Assert.NotNull(orchestrator.Context);
            Assert.True(orchestrator.Context.DeferWorkspaceCleanupToHost);
            if (manual)
            {
                var quarantine = Assert.Single(workspaces.Quarantines);
                Assert.Equal("run-finalization-manual-recovery", quarantine.ReasonCode);
                Assert.Equal(orchestrator.Context.RunAttemptId, quarantine.Context.RunAttemptId);
                Assert.Equal(orchestrator.Context.RunAttemptId, quarantine.Lease.RunAttemptId);
                Assert.Contains("ManualRecovery", stored.Job.FailureReason);
                var retry = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RetryAsync(jobId, CancellationToken.None));
                Assert.Contains("ManualRecovery", retry.Message);
            }
        }
        finally
        {
            orchestrator.Release.TrySetResult();
            await manager.StopAsync(CancellationToken.None);
        }
        // Reload the persisted terminal snapshot through a fresh manager; quarantine/retry denial
        // must not be an artifact of the first manager's in-memory event cache.
        if (manual)
        {
            using var reloaded = CreateManager(services, store, "process-uncertainty-reload-node",
                actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" }, actionJournalRepository: journal);
            var recovered = await reloaded.GetAsync(jobId, CancellationToken.None);
            Assert.Equal(AgentJobStatus.Failed, recovered?.Status);
            var retry = await Assert.ThrowsAsync<InvalidOperationException>(() => reloaded.RetryAsync(jobId, CancellationToken.None));
            Assert.Contains("ManualRecovery", retry.Message);
            Assert.Equal(1, orchestrator.CallCount);
            Assert.Equal(0, workspaces.FinalizationCalls);
        }
    }

    private sealed class ProcessUncertaintyOrchestrator(Exception failure) : IAgentOrchestrator
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AgentRunExecutionContext? Context { get; private set; }
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Durable context required.");
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, IAgentRunProgressReporter reporter, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Durable context required.");
        public async Task<AgentRunResult> RunAsync(AgentRunRequest request, AgentRunExecutionContext context,
            IAgentRunProgressReporter reporter, CancellationToken cancellationToken)
        {
            Context = context; Interlocked.Increment(ref _callCount);
            Entered.TrySetResult();
            await Release.Task;
            throw failure;
        }
    }
}
