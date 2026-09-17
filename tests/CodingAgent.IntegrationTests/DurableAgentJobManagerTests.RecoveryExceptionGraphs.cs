using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    [Fact]
    public Task RecoveryExceptionGraphs_DeepSentinelKeepsWorkerAliveAndQuarantines() =>
        AssertRecoveryExceptionGraphAsync("deep", "process", cancel: false);

    public static IEnumerable<object[]> RecoveryExceptionGraphCases()
    {
        foreach (var shape in new[] { "aggregate-second", "deep", "shared", "identity-first", "identity-last" })
        foreach (var kind in new[] { "process", "durable", "workspace-checkpoint", "workspace-integrity",
            "determinism", "integrity", "version", "unknown-dispatch", "transition", "ordinary",
            "denied", "expired", "rejected-sibling-signal", "signal-sibling-rejected" })
        foreach (var cancel in new[] { false, true })
            yield return [shape, kind, cancel];
    }

    [Theory]
    [MemberData(nameof(RecoveryExceptionGraphCases))]
    public Task RecoveryExceptionGraphs_PublicHostRetainsTypedDispositionAndRetryBoundary(
        string shape, string kind, bool cancel) => AssertRecoveryExceptionGraphAsync(shape, kind, cancel);

    private async Task AssertRecoveryExceptionGraphAsync(string shape, string kind, bool cancel)
    {
        var manual = kind is not ("ordinary" or "denied" or "expired");
        var failure = CreateRecoveryExceptionGraph(shape, CreateRecoveryExceptionLeaf(kind));
        var store = new InMemoryDurableLeaseStore();
        var journal = new RecordingApprovalJournalRepository();
        var workspaces = new CountingWorkspaceManager();
        var orchestrator = new ProcessUncertaintyOrchestrator(failure);
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateManager(services, store, "recovery-graph-node",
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
            Assert.Contains("Recovery graph boundary.", stored.Job.FailureReason);
            Assert.DoesNotContain("private-graph-leaf", stored.Job.FailureReason);
            Assert.Single(stored.Events, e => e.Progress.EventType == (manual ? "job.manual-recovery-required" : "job.failed"));
            Assert.DoesNotContain(stored.Events, e => e.Progress.EventType == (manual ? "job.failed" : "job.manual-recovery-required"));
            Assert.DoesNotContain(stored.Events, e => e.Progress.EventType is "job.completed" or "job.cancelled" or "job.source-lease-recovery-scheduled");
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
                var denied = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RetryAsync(jobId, CancellationToken.None));
                Assert.Contains("ManualRecovery", denied.Message);
            }
        }
        finally
        {
            orchestrator.Release.TrySetResult();
            await manager.StopAsync(CancellationToken.None);
        }

        // Reload the persisted snapshot through a fresh manager, not the first manager's event cache.
        using var reloaded = CreateManager(services, store, "recovery-graph-reload-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" }, actionJournalRepository: journal);
        var recovered = await reloaded.GetAsync(jobId, CancellationToken.None);
        Assert.Equal(AgentJobStatus.Failed, recovered?.Status);
        Assert.Contains("Recovery graph boundary.", recovered?.FailureReason);
        if (manual)
        {
            var denied = await Assert.ThrowsAsync<InvalidOperationException>(() => reloaded.RetryAsync(jobId, CancellationToken.None));
            Assert.Contains("ManualRecovery", denied.Message);
        }
        Assert.Equal(1, orchestrator.CallCount);
        Assert.Equal(manual ? 1 : 0, workspaces.QuarantineCalls);
        Assert.Equal(manual ? 0 : 1, workspaces.FinalizationCalls);
    }

    private static Exception CreateRecoveryExceptionGraph(string shape, Exception candidate)
    {
        Exception graph;
        if (shape == "deep")
        {
            graph = candidate;
            for (var i = 0; i < 32768; i++)
                graph = new InvalidOperationException("Deep adapter.", new AggregateException(graph));
        }
        else if (shape == "shared")
        {
            Exception shared = new InvalidOperationException("Shared ordinary leaf.");
            for (var i = 0; i < 48; i++)
                shared = new InvalidOperationException("Shared adapter.", new AggregateException(shared, shared));
            // The iterative stack encounters the complete ordinary shared branch before the candidate.
            graph = new AggregateException(candidate, shared);
        }
        else if (shape is "identity-first" or "identity-last")
        {
            var ordinary = new RecoveryGraphIdentityException(new InvalidOperationException("Ordinary identity leaf."));
            var signal = new RecoveryGraphIdentityException(candidate);
            graph = shape == "identity-first" ? new AggregateException(signal, ordinary) : new AggregateException(ordinary, signal);
        }
        else
        {
            graph = new AggregateException(new InvalidOperationException("Ordinary first cause."), candidate);
        }
        // Keep Message/ToString behavior outside this classifier contract. NullLogger is intentional:
        // this proves host classification/finalization, not arbitrary logger formatting safety.
        return new InvalidOperationException("Recovery graph boundary.", graph);
    }

    private static Exception CreateRecoveryExceptionLeaf(string kind) => kind switch
    {
        "process" => new CommandProcessOutcomeIndeterminateException("private-graph-leaf"),
        "durable" => new DurableOperationIntegrityException("private-graph-leaf"),
        "workspace-checkpoint" => new WorkspaceCheckpointException("private-graph-leaf"),
        "workspace-integrity" => new WorkspaceIntegrityException("private-graph-leaf"),
        "determinism" => new ActionJournalDeterminismException("private-graph-leaf"),
        "integrity" => new ActionJournalIntegrityException("private-graph-leaf"),
        "version" => new ActionJournalVersionIncompatibilityException("private-graph-leaf"),
        "unknown-dispatch" => new ActionJournalUnknownDispatchException("private-graph-leaf"),
        "transition" => new ActionJournalTransitionException("private-graph-leaf"),
        "denied" => CreateRecoveryGraphRejection(DurableCommandApprovalResolutionStatus.Denied),
        "expired" => CreateRecoveryGraphRejection(DurableCommandApprovalResolutionStatus.Expired),
        "rejected-sibling-signal" => new AggregateException(CreateRecoveryGraphRejection(DurableCommandApprovalResolutionStatus.Denied),
            new CommandProcessOutcomeIndeterminateException("private-graph-leaf")),
        "signal-sibling-rejected" => new AggregateException(new CommandProcessOutcomeIndeterminateException("private-graph-leaf"),
            CreateRecoveryGraphRejection(DurableCommandApprovalResolutionStatus.Denied)),
        "ordinary" => new InvalidOperationException("private-graph-leaf"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static DurableCommandApprovalRejectedException CreateRecoveryGraphRejection(DurableCommandApprovalResolutionStatus status)
    {
        var hash = new string('1', 64);
        var binding = new DurableCommandApprovalBinding(DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion,
            1, hash, 1, hash, 1, hash, 1, hash, 1, hash, 1, hash, 1, hash, hash);
        return new DurableCommandApprovalRejectedException(status, Guid.NewGuid(), binding);
    }

    private sealed class RecoveryGraphIdentityException(Exception innerException) : Exception("Identity-sensitive adapter.", innerException)
    {
        public override bool Equals(object? obj) => throw new InvalidOperationException("Do not use producer exception equality.");
        public override int GetHashCode() => throw new InvalidOperationException("Do not use producer exception hashing.");
    }
}
