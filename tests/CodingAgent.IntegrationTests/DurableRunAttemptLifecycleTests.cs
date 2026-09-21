using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(JobRunCompletionTelemetryCollection.Name)]
public sealed class DurableRunAttemptLifecycleTests
{
    [Theory]
    [InlineData(AgentRunStatus.Succeeded, AgentJobStatus.Succeeded, RunAttemptStatus.Succeeded)]
    [InlineData(AgentRunStatus.Failed, AgentJobStatus.Failed, RunAttemptStatus.Failed)]
    [InlineData(AgentRunStatus.TimedOut, AgentJobStatus.Failed, RunAttemptStatus.Failed)]
    [InlineData(AgentRunStatus.MaxIterationsExceeded, AgentJobStatus.Failed, RunAttemptStatus.Failed)]
    [InlineData(AgentRunStatus.Cancelled, AgentJobStatus.Cancelled, RunAttemptStatus.Cancelled)]
    [InlineData(AgentRunStatus.AwaitingApproval, AgentJobStatus.AwaitingApproval, RunAttemptStatus.Running)]
    public async Task OrchestratorOutcome_MapsToDurableRunAttemptTerminalLifecycle(
        AgentRunStatus runStatus,
        AgentJobStatus expectedJobStatus,
        RunAttemptStatus expectedAttemptStatus)
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        var journal = new RecordingRunAttemptJournal();
        var orchestrator = new ScenarioOrchestrator((context, _) => Task.FromResult(new AgentRunResult
        {
            RunId = context.RunId,
            ConversationId = initial.Job.Request.ConversationId!.Value,
            Status = runStatus,
            FailureReason = runStatus is AgentRunStatus.Failed or AgentRunStatus.TimedOut or AgentRunStatus.MaxIterationsExceeded
                ? $"terminal {runStatus}"
                : null,
            CompletedAt = runStatus == AgentRunStatus.AwaitingApproval ? null : DateTimeOffset.UtcNow,
            Approval = runStatus == AgentRunStatus.AwaitingApproval ? new ApprovalCheckpoint() : null
        }));

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var saved = await store.WaitForAsync(initial.Job.JobId, job => job.Status == expectedJobStatus);

            Assert.Equal(expectedJobStatus, saved.Job.Status);
            Assert.Equal(runStatus, saved.Job.RunStatus);
            Assert.Equal(expectedAttemptStatus, journal.Status);
            Assert.Equal(1, orchestrator.DurableCalls);
            Assert.Equal(0, orchestrator.LegacyCalls);
            Assert.Equal(1, Assert.Single(journal.PrepareCalls).Definition.AttemptNo);
            Assert.Equal("agent-orchestrator/v1", journal.PrepareCalls[0].Definition.OrchestratorVersion);
            Assert.Equal("coding-agent-worker/v1", journal.PrepareCalls[0].Definition.MinimumWorkerVersion);
            Assert.Equal("agent-orchestrator/v1", journal.PrepareCalls[0].Lease.OrchestratorVersion);
            Assert.Equal("coding-agent-worker/v1", journal.PrepareCalls[0].Lease.WorkerVersion);

            if (expectedAttemptStatus == RunAttemptStatus.Running)
                Assert.Empty(journal.TransitionCalls);
            else
                Assert.Equal(expectedAttemptStatus, Assert.Single(journal.TransitionCalls).Transition.TargetStatus);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task OrdinaryExecutionException_TransitionsRunAttemptToFailed()
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        var journal = new RecordingRunAttemptJournal();
        var orchestrator = new ScenarioOrchestrator((_, _) =>
            Task.FromException<AgentRunResult>(new InvalidOperationException("ordinary failure")));

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var saved = await store.WaitForAsync(initial.Job.JobId, job => job.Status == AgentJobStatus.Failed);

            Assert.Equal(RunAttemptStatus.Failed, journal.Status);
            Assert.Equal(RunAttemptStatus.Failed, Assert.Single(journal.TransitionCalls).Transition.TargetStatus);
            Assert.Contains(saved.Events, item => item.Progress.EventType == "job.failed");
            Assert.DoesNotContain(saved.Events, item => item.Progress.EventType == "job.manual-recovery-required");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FrozenSucceededTarget_IntermediateSnapshotFailure_TakeoverFinalizesWithoutOrchestratorReplay()
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        store.FailNextLeasedSave(snapshot =>
            snapshot.Events.LastOrDefault()?.Progress.EventType == "job.run-finalization-started");
        var journal = new RecordingRunAttemptJournal();
        var orchestrator = new ScenarioOrchestrator((context, _) =>
            Task.FromResult(Succeeded(context.RunId, initial.Job)));

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var saved = await store.WaitForAsync(initial.Job.JobId, job => job.Status == AgentJobStatus.Succeeded);

            Assert.Equal(1, store.InjectedSaveFailures);
            Assert.Equal(2, journal.PrepareCalls.Count);
            Assert.Equal(1, orchestrator.DurableCalls);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.FinalizationTarget);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
            Assert.Single(journal.TransitionCalls);
            Assert.Contains(saved.Events, item => item.Progress.EventType == "job.run-attempt-reconciled");
            Assert.DoesNotContain(saved.Events, item => item.Progress.EventType == "job.failed");
            Assert.DoesNotContain(saved.Events, item => item.Progress.EventType == "job.manual-recovery-required");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FrozenSucceededTarget_HostileRecoveryObserversCannotBlockTakeoverOrReplayOrchestrator()
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        store.FailNextLeasedSave(snapshot =>
            snapshot.Events.LastOrDefault()?.Progress.EventType == "job.run-finalization-started");
        var journal = new RecordingRunAttemptJournal();
        var orchestrator = new ScenarioOrchestrator((context, _) =>
            Task.FromResult(Succeeded(context.RunId, initial.Job)));
        var persistenceFailureObservations = 0;
        var recoveryObservations = 0;
        var reconciliationObservations = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is
                    AgentDiagnostics.RunFinalizationRecoveryMetricName or
                    AgentDiagnostics.RunAttemptSnapshotReconciliationMetricName or
                    AgentDiagnostics.RunAttemptSnapshotPersistenceFailureMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) =>
        {
            if (instrument.Name == AgentDiagnostics.RunFinalizationRecoveryMetricName)
                Interlocked.Increment(ref recoveryObservations);
            else if (instrument.Name == AgentDiagnostics.RunAttemptSnapshotReconciliationMetricName)
                Interlocked.Increment(ref reconciliationObservations);
            else if (instrument.Name == AgentDiagnostics.RunAttemptSnapshotPersistenceFailureMetricName)
                Interlocked.Increment(ref persistenceFailureObservations);
            throw new InvalidOperationException($"hostile observer: {instrument.Name}");
        });
        listener.Start();

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var saved = await store.WaitForAsync(initial.Job.JobId, job => job.Status == AgentJobStatus.Succeeded);

            Assert.Equal(1, store.InjectedSaveFailures);
            Assert.Equal(2, journal.PrepareCalls.Count);
            Assert.Equal(1, orchestrator.DurableCalls);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.FinalizationTarget);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
            Assert.Contains(saved.Events, item => item.Progress.EventType == "job.run-attempt-reconciled");
            Assert.Equal(1, Volatile.Read(ref persistenceFailureObservations));
            Assert.Equal(1, Volatile.Read(ref recoveryObservations));
            Assert.Equal(1, Volatile.Read(ref reconciliationObservations));
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(AgentRunStatus.Failed, AgentJobStatus.Failed, RunAttemptStatus.Failed)]
    [InlineData(AgentRunStatus.Cancelled, AgentJobStatus.Cancelled, RunAttemptStatus.Cancelled)]
    public async Task FrozenNonSuccessTarget_IntermediateSnapshotFailure_TakeoverPreservesDecisionWithoutOrchestratorReplay(
        AgentRunStatus runStatus,
        AgentJobStatus expectedJobStatus,
        RunAttemptStatus expectedAttemptStatus)
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        store.FailNextLeasedSave(snapshot =>
            snapshot.Events.LastOrDefault()?.Progress.EventType == "job.run-finalization-started");
        var journal = new RecordingRunAttemptJournal();
        var orchestrator = new ScenarioOrchestrator((context, _) =>
            Task.FromResult(new AgentRunResult
            {
                RunId = context.RunId,
                ConversationId = initial.Job.Request.ConversationId!.Value,
                Status = runStatus,
                FailureReason = runStatus == AgentRunStatus.Failed ? "terminal failed" : null,
                CompletedAt = DateTimeOffset.UtcNow
            }));

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var saved = await store.WaitForAsync(initial.Job.JobId, job => job.Status == expectedJobStatus);

            Assert.Equal(1, store.InjectedSaveFailures);
            Assert.Equal(2, journal.PrepareCalls.Count);
            Assert.Equal(1, orchestrator.DurableCalls);
            Assert.Equal(expectedAttemptStatus, journal.FinalizationTarget);
            Assert.Equal(expectedAttemptStatus, journal.Status);
            Assert.Equal(expectedAttemptStatus, Assert.Single(journal.TransitionCalls).Transition.TargetStatus);
            Assert.Contains(saved.Events, item => item.Progress.EventType == "job.run-attempt-reconciled");
            Assert.DoesNotContain(saved.Events, item => item.Progress.EventType == "job.manual-recovery-required");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TerminalRunAttempt_SnapshotFailure_TakeoverOnlyReconcilesJobSnapshot()
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        store.FailNextLeasedSave(snapshot =>
            snapshot.Job.Status == AgentJobStatus.Succeeded &&
            snapshot.Events.LastOrDefault()?.Progress.EventType == "job.completed");
        var journal = new RecordingRunAttemptJournal();
        var orchestrator = new ScenarioOrchestrator((context, _) =>
            Task.FromResult(Succeeded(context.RunId, initial.Job)));

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var saved = await store.WaitForAsync(
                initial.Job.JobId,
                job => job.Status == AgentJobStatus.Succeeded &&
                       job.CurrentMessage.Contains("对账", StringComparison.Ordinal));

            Assert.Equal(1, store.InjectedSaveFailures);
            Assert.Equal(2, journal.PrepareCalls.Count);
            Assert.Equal(1, orchestrator.DurableCalls);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
            Assert.Single(journal.TransitionCalls);
            Assert.Contains(saved.Events, item => item.Progress.EventType == "job.run-attempt-reconciled");
            Assert.DoesNotContain(saved.Events, item => item.Progress.EventType == "job.failed");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WorkspaceFinalizationFailure_HostileRecoveryObserverCannotBlockPersistedRecoverySnapshot()
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        var journal = new RecordingRunAttemptJournal();
        var workspaces = new ScriptedWorkspaceManager
        {
            FinalizationFailuresRemaining = 1,
            FinalizationFailure = new IOException("transient workspace cleanup outage"),
            FinalizationResult = WorkspaceRunFinalizationResult.Cleaned
        };
        var orchestrator = new ScenarioOrchestrator((context, _) =>
            Task.FromResult(Succeeded(context.RunId, initial.Job)));
        var observations = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.RunFinalizationRecoveryMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            Interlocked.Increment(ref observations);
            throw new InvalidOperationException("hostile recovery observer");
        });
        listener.Start();

        await using var services = CreateServices(orchestrator, workspaces);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var recovering = await store.WaitForAsync(
                initial.Job.JobId,
                job => job.Status == AgentJobStatus.Running &&
                       job.CurrentMessage.Contains("将在新 fencing lease", StringComparison.Ordinal));

            Assert.Equal(AgentRunStatus.Integrating, recovering.Job.RunStatus);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.FinalizationTarget);
            Assert.Equal(1, Volatile.Read(ref observations));

            store.ExpireLease(initial.Job.JobId);
            var completed = await store.WaitForAsync(initial.Job.JobId, job => job.Status == AgentJobStatus.Succeeded);

            Assert.Equal(2, workspaces.FinalizationCalls);
            Assert.Equal(1, orchestrator.DurableCalls);
            Assert.Contains(completed.Events, item => item.Progress.EventType == "job.run-attempt-reconciled");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WorkspaceFinalizationTransientFailure_PreservesFrozenTargetUntilTakeoverCleanupSucceeds()
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        var journal = new RecordingRunAttemptJournal();
        var workspaces = new ScriptedWorkspaceManager
        {
            FinalizationFailuresRemaining = 1,
            FinalizationFailure = new IOException("transient workspace cleanup outage"),
            FinalizationResult = WorkspaceRunFinalizationResult.Cleaned
        };
        var orchestrator = new ScenarioOrchestrator((context, _) =>
            Task.FromResult(Succeeded(context.RunId, initial.Job)));

        await using var services = CreateServices(orchestrator, workspaces);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var recovering = await store.WaitForAsync(
                initial.Job.JobId,
                job => job.Status == AgentJobStatus.Running &&
                       job.CurrentMessage.Contains("将在新 fencing lease", StringComparison.Ordinal));

            Assert.Equal(AgentRunStatus.Integrating, recovering.Job.RunStatus);
            Assert.Equal(RunAttemptStatus.Running, journal.Status);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.FinalizationTarget);
            Assert.Empty(journal.TransitionCalls);
            Assert.Equal(1, workspaces.FinalizationCalls);

            store.ExpireLease(initial.Job.JobId);
            var completed = await store.WaitForAsync(initial.Job.JobId, job => job.Status == AgentJobStatus.Succeeded);

            Assert.Equal(2, workspaces.FinalizationCalls);
            Assert.Equal(0, workspaces.QuarantineCalls);
            Assert.Equal(1, orchestrator.DurableCalls);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
            Assert.Contains(completed.Events, item => item.Progress.EventType == "job.run-attempt-reconciled");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task IntegrityFailure_FreezesManualRecoveryBeforeQuarantine_AndRetriesQuarantineOnTakeover()
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        var journal = new RecordingRunAttemptJournal();
        var workspaces = new ScriptedWorkspaceManager
        {
            FinalizationFailuresRemaining = 1,
            FinalizationFailure = new WorkspaceIntegrityException("workspace marker identity mismatch"),
            QuarantineFailuresRemaining = 1,
            QuarantineFailure = new IOException("transient checkpoint write outage"),
            QuarantineResult = WorkspaceRunFinalizationResult.ManualRecovery
        };
        var orchestrator = new ScenarioOrchestrator((context, _) =>
            Task.FromResult(Succeeded(context.RunId, initial.Job)));

        await using var services = CreateServices(orchestrator, workspaces);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var recovering = await store.WaitForAsync(
                initial.Job.JobId,
                job => job.Status == AgentJobStatus.Running &&
                       job.CurrentMessage.Contains("ManualRecovery", StringComparison.Ordinal));

            Assert.Equal(AgentRunStatus.Integrating, recovering.Job.RunStatus);
            Assert.Equal(RunAttemptStatus.Running, journal.Status);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.FinalizationTarget);
            Assert.Empty(journal.TransitionCalls);
            Assert.Equal(1, workspaces.FinalizationCalls);
            Assert.Equal(1, workspaces.QuarantineCalls);

            store.ExpireLease(initial.Job.JobId);
            var completed = await store.WaitForAsync(initial.Job.JobId, job => job.Status == AgentJobStatus.Failed);

            Assert.Equal(1, workspaces.FinalizationCalls);
            Assert.Equal(2, workspaces.QuarantineCalls);
            Assert.Equal(1, orchestrator.DurableCalls);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Equal(
                RunAttemptStatus.ManualRecovery,
                Assert.Single(journal.TransitionCalls).Transition.TargetStatus);
            Assert.Contains(completed.Events, item => item.Progress.EventType == "job.manual-recovery-required");
            Assert.DoesNotContain(journal.TransitionCalls, item =>
                item.Transition.TargetStatus == RunAttemptStatus.Succeeded);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task QuarantineConsecutiveTransientFailures_KeepManualRecoveryFrozenUntilCleanupCanCommit()
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        var journal = new RecordingRunAttemptJournal();
        var workspaces = new ScriptedWorkspaceManager
        {
            FinalizationFailuresRemaining = 1,
            FinalizationFailure = new WorkspaceIntegrityException("workspace marker identity mismatch"),
            QuarantineFailuresRemaining = 2,
            QuarantineFailure = new IOException("transient quarantine checkpoint outage"),
            QuarantineResult = WorkspaceRunFinalizationResult.ManualRecovery
        };
        var orchestrator = new ScenarioOrchestrator((context, _) =>
            Task.FromResult(Succeeded(context.RunId, initial.Job)));

        await using var services = CreateServices(orchestrator, workspaces);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            await store.WaitForAsync(
                initial.Job.JobId,
                job => job.Status == AgentJobStatus.Running &&
                       job.CurrentMessage.Contains("ManualRecovery", StringComparison.Ordinal));

            Assert.Equal(RunAttemptStatus.Running, journal.Status);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.FinalizationTarget);
            Assert.Empty(journal.TransitionCalls);
            Assert.Equal(1, workspaces.QuarantineCalls);

            store.ExpireLease(initial.Job.JobId);
            await WaitUntilAsync(() => workspaces.QuarantineCalls >= 2, TimeSpan.FromSeconds(5));

            Assert.Equal(RunAttemptStatus.Running, journal.Status);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.FinalizationTarget);
            Assert.Empty(journal.TransitionCalls);
            Assert.DoesNotContain(journal.TransitionCalls, item =>
                item.Transition.TargetStatus is RunAttemptStatus.Succeeded or RunAttemptStatus.Failed);

            store.ExpireLease(initial.Job.JobId);
            var completed = await store.WaitForAsync(
                initial.Job.JobId,
                job => job.Status == AgentJobStatus.Failed);

            Assert.Equal(3, workspaces.QuarantineCalls);
            Assert.Equal(1, workspaces.FinalizationCalls);
            Assert.Equal(1, orchestrator.DurableCalls);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Equal(
                RunAttemptStatus.ManualRecovery,
                Assert.Single(journal.TransitionCalls).Transition.TargetStatus);
            Assert.Contains(completed.Events, item =>
                item.Progress.EventType == "job.manual-recovery-required");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WorkspaceCleanup_CompletesBeforeRunAttemptTerminalTransition()
    {
        var order = new ConcurrentQueue<string>();
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        var journal = new RecordingRunAttemptJournal { CallObserver = order.Enqueue };
        var workspaces = new ScriptedWorkspaceManager
        {
            FinalizationResult = WorkspaceRunFinalizationResult.Cleaned,
            CallObserver = order.Enqueue
        };
        var orchestrator = new ScenarioOrchestrator((context, _) =>
            Task.FromResult(Succeeded(context.RunId, initial.Job)));

        await using var services = CreateServices(orchestrator, workspaces);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            await store.WaitForAsync(initial.Job.JobId, job => job.Status == AgentJobStatus.Succeeded);

            Assert.Equal(
                ["workspace.finalized", "run-attempt.transition"],
                order.Where(item => item is "workspace.finalized" or "run-attempt.transition").ToArray());
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("determinism")]
    [InlineData("integrity")]
    [InlineData("unknown-dispatch")]
    [InlineData("version")]
    [InlineData("durable-operation")]
    public async Task AmbiguousOrIncompatibleExecution_IsQuarantinedAndCannotOrdinaryRetry(string failureKind)
    {
        var initial = CreateSnapshot(attempt: 1);
        var store = new DurableLifecycleStore(initial);
        var failure = CreateJournalFailure(failureKind);
        var journal = failureKind == "version"
            ? new RecordingRunAttemptJournal(prepareFailure: failure)
            : new RecordingRunAttemptJournal();
        var orchestrator = new ScenarioOrchestrator((_, _) => Task.FromException<AgentRunResult>(failure));

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var saved = await store.WaitForAsync(initial.Job.JobId, job => job.Status == AgentJobStatus.Failed);

            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Equal(RunAttemptStatus.ManualRecovery, Assert.Single(journal.TransitionCalls).Transition.TargetStatus);
            Assert.Contains(saved.Events, item => item.Progress.EventType == "job.manual-recovery-required");
            Assert.Contains("ManualRecovery", saved.Job.FailureReason, StringComparison.Ordinal);
            Assert.Equal(failureKind == "version" ? 0 : 1, orchestrator.DurableCalls);

            var retryFailure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => manager.RetryAsync(initial.Job.JobId, CancellationToken.None));
            Assert.Contains("ManualRecovery", retryFailure.Message, StringComparison.Ordinal);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task LegacyOrCorruptAttemptZero_FailsClosedBeforeOrchestratorAndRequiresManualRecovery()
    {
        var initial = CreateSnapshot(attempt: 0);
        var store = new DurableLifecycleStore(initial);
        var journal = new RecordingRunAttemptJournal();
        var orchestrator = new ScenarioOrchestrator((context, _) => Task.FromResult(Succeeded(context.RunId, initial.Job)));

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var saved = await store.WaitForAsync(initial.Job.JobId, job => job.Status == AgentJobStatus.Failed);

            Assert.Equal(0, orchestrator.DurableCalls);
            Assert.Equal(0, orchestrator.LegacyCalls);
            Assert.Empty(journal.PrepareCalls);
            Assert.Empty(journal.TransitionCalls);
            Assert.Contains("Attempt=0", saved.Job.FailureReason, StringComparison.Ordinal);
            Assert.Contains(saved.Events, item => item.Progress.EventType == "job.manual-recovery-required");
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => manager.RetryAsync(initial.Job.JobId, CancellationToken.None));
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(RunAttemptStatus.Succeeded, AgentJobStatus.Succeeded, AgentRunStatus.Succeeded, "job.run-attempt-reconciled")]
    [InlineData(RunAttemptStatus.Failed, AgentJobStatus.Failed, AgentRunStatus.Failed, "job.run-attempt-reconciled")]
    [InlineData(RunAttemptStatus.Cancelled, AgentJobStatus.Cancelled, AgentRunStatus.Cancelled, "job.run-attempt-reconciled")]
    [InlineData(RunAttemptStatus.ManualRecovery, AgentJobStatus.Failed, AgentRunStatus.Failed, "job.manual-recovery-required")]
    public async Task ExistingTerminalRunAttempt_IsReconciledWithoutReexecutingOrchestrator(
        RunAttemptStatus attemptStatus,
        AgentJobStatus expectedJobStatus,
        AgentRunStatus expectedRunStatus,
        string expectedEventType)
    {
        var initial = CreateSnapshot(attempt: 1, status: AgentJobStatus.Running);
        var store = new DurableLifecycleStore(initial);
        var journal = new RecordingRunAttemptJournal(initialStatus: attemptStatus);
        var orchestrator = new ScenarioOrchestrator((context, _) => Task.FromResult(Succeeded(context.RunId, initial.Job)));

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var saved = await store.WaitForAsync(initial.Job.JobId, job => job.Status == expectedJobStatus);

            Assert.Equal(expectedRunStatus, saved.Job.RunStatus);
            Assert.Equal(0, orchestrator.DurableCalls);
            Assert.Empty(journal.TransitionCalls);
            Assert.Contains(saved.Events, item => item.Progress.EventType == expectedEventType);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExistingTerminalRunAttempt_HostileReconciliationObserverCannotBlockCommittedSnapshot()
    {
        var initial = CreateSnapshot(attempt: 1, status: AgentJobStatus.Running);
        var store = new DurableLifecycleStore(initial);
        var journal = new RecordingRunAttemptJournal(initialStatus: RunAttemptStatus.Succeeded);
        var orchestrator = new ScenarioOrchestrator((context, _) => Task.FromResult(Succeeded(context.RunId, initial.Job)));
        var observations = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.RunAttemptSnapshotReconciliationMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            Interlocked.Increment(ref observations);
            throw new InvalidOperationException("hostile reconciliation observer");
        });
        listener.Start();

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Worker);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var saved = await store.WaitForAsync(initial.Job.JobId, job => job.Status == AgentJobStatus.Succeeded);

            Assert.Equal(AgentRunStatus.Succeeded, saved.Job.RunStatus);
            Assert.Equal(0, orchestrator.DurableCalls);
            Assert.Empty(journal.TransitionCalls);
            Assert.Contains(saved.Events, item => item.Progress.EventType == "job.run-attempt-reconciled");
            Assert.Equal(1, Volatile.Read(ref observations));
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RetryAsync_ChainedExplicitRetriesIncrementAttemptStably()
    {
        var original = CreateSnapshot(attempt: 1, status: AgentJobStatus.Failed);
        original.Job.RunStatus = AgentRunStatus.Failed;
        original.Job.CompletedAt = DateTimeOffset.UtcNow;
        original.Events.Add(new AgentJobEvent
        {
            Sequence = 1,
            JobId = original.Job.JobId,
            Progress = new AgentRunProgress { Status = AgentRunStatus.Failed, EventType = "job.failed", Message = "failed" }
        });
        original.Job.LastEventSequence = 1;

        var store = new DurableLifecycleStore(original);
        var journal = new RecordingRunAttemptJournal();
        var orchestrator = new ScenarioOrchestrator((context, _) => Task.FromResult(Succeeded(context.RunId, original.Job)));
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Api);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var second = await manager.RetryAsync(original.Job.JobId, CancellationToken.None);
            Assert.NotNull(second);
            Assert.Equal(2, second.Attempt);
            Assert.Equal(original.Job.JobId, second.ParentJobId);

            store.MarkTerminal(second.JobId, AgentJobStatus.Failed, AgentRunStatus.Failed);
            var third = await manager.RetryAsync(second.JobId, CancellationToken.None);
            Assert.NotNull(third);
            Assert.Equal(3, third.Attempt);
            Assert.Equal(second.JobId, third.ParentJobId);

            var persistedSecond = await store.LoadJobAsync(second.JobId, CancellationToken.None);
            var persistedThird = await store.LoadJobAsync(third.JobId, CancellationToken.None);
            Assert.Equal(2, persistedSecond!.Job.Attempt);
            Assert.Equal(3, persistedThird!.Job.Attempt);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RetryAsync_ApprovalManualRecoveryEventAlsoBlocksOrdinaryRetry()
    {
        var original = CreateSnapshot(attempt: 1, status: AgentJobStatus.Failed);
        original.Job.RunStatus = AgentRunStatus.Failed;
        original.Job.CompletedAt = DateTimeOffset.UtcNow;
        original.Events.Add(new AgentJobEvent
        {
            Sequence = 1,
            JobId = original.Job.JobId,
            Progress = new AgentRunProgress
            {
                Status = AgentRunStatus.Failed,
                EventType = "approval.manual-recovery-required",
                Message = "approval side effects are ambiguous"
            }
        });
        original.Job.LastEventSequence = 1;

        var store = new DurableLifecycleStore(original);
        var journal = new RecordingRunAttemptJournal();
        var orchestrator = new ScenarioOrchestrator((context, _) => Task.FromResult(Succeeded(context.RunId, original.Job)));
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, journal, AgentHostRole.Api);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => manager.RetryAsync(original.Job.JobId, CancellationToken.None));
            Assert.Contains("ManualRecovery", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(10);
        }

        throw new TimeoutException("Timed out waiting for the expected test condition.");
    }

    private static Exception CreateJournalFailure(string kind) => kind switch
    {
        "determinism" => new ActionJournalDeterminismException("determinism mismatch"),
        "integrity" => new ActionJournalIntegrityException("journal integrity failure"),
        "unknown-dispatch" => new ActionJournalUnknownDispatchException("dispatch outcome is unknown"),
        "version" => new ActionJournalVersionIncompatibilityException("worker/orchestrator protocol is too old"),
        "durable-operation" => new DurableOperationUnknownDispatchException("provider outcome cannot be proven"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static AgentRunResult Succeeded(Guid runId, AgentRunJob job) => new()
    {
        RunId = runId,
        ConversationId = job.Request.ConversationId!.Value,
        Status = AgentRunStatus.Succeeded,
        CompletedAt = DateTimeOffset.UtcNow
    };

    private static AgentJobSnapshot CreateSnapshot(
        int attempt,
        AgentJobStatus status = AgentJobStatus.Queued)
    {
        var jobId = Guid.NewGuid();
        return new AgentJobSnapshot(new AgentRunJob
        {
            JobId = jobId,
            Request = new AgentRunRequest
            {
                ConversationId = Guid.NewGuid(),
                Task = "exercise durable RunAttempt lifecycle",
                ProjectPath = Path.GetTempPath()
            },
            Status = status,
            RunStatus = status == AgentJobStatus.Running ? AgentRunStatus.Planning : AgentRunStatus.Pending,
            Attempt = attempt,
            CurrentMessage = "ready",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            StartedAt = status == AgentJobStatus.Running ? DateTimeOffset.UtcNow.AddSeconds(-10) : null
        }, []);
    }

    private static ServiceProvider CreateServices(
        IAgentOrchestrator orchestrator,
        IWorkspaceManager? workspaces = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAgentExecutionLeaseAccessor, AgentExecutionLeaseAccessor>()
            .AddSingleton(new AgentOptions { MaxLlmCallsPerRun = 29 })
            .AddSingleton(orchestrator)
            .AddSingleton<IAgentOrchestrator>(orchestrator);
        services.AddSingleton<IWorkspaceManager>(workspaces ?? new NoWorkspaceManager());
        return services.BuildServiceProvider();
    }

    private static AgentJobManager CreateManager(
        ServiceProvider services,
        IAgentJobStore store,
        IActionJournalRepository journal,
        AgentHostRole role) => new(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions
            {
                MaxConcurrentJobs = 1,
                MaxQueueDepth = 16,
                DurablePollIntervalMilliseconds = 5,
                LeaseDurationSeconds = 60,
                LeaseHeartbeatSeconds = 30
            },
            workerExecutionAdmissionGate: role == AgentHostRole.Api
                ? DisabledWorkerExecutionAdmissionGate.Instance
                : TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = role },
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            llmRunFinalizationStore: NoopLlmRunFinalizationStore.Instance,
            developerSessionRunFinalizationStore: NoopDeveloperSessionRunFinalizationStore.Instance);

    private sealed class NoopLlmRunFinalizationStore : ILlmRunFinalizationStore
    {
        public static readonly NoopLlmRunFinalizationStore Instance = new();

        private NoopLlmRunFinalizationStore()
        {
        }

        public Task<RunAttemptLlmOperationConvergence> ConvergeRunAttemptLlmOperationsAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RunAttemptLlmOperationConvergence(0, 0, 0, 0, 0));
    }

    private sealed class ScenarioOrchestrator(
        Func<AgentRunExecutionContext, CancellationToken, Task<AgentRunResult>> durableRun) : IAgentOrchestrator
    {
        private int _durableCalls;
        private int _legacyCalls;

        public int DurableCalls => Volatile.Read(ref _durableCalls);
        public int LegacyCalls => Volatile.Read(ref _legacyCalls);

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _legacyCalls);
            throw new InvalidOperationException("Legacy orchestrator path was not expected.");
        }

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _durableCalls);
            return durableRun(executionContext, cancellationToken);
        }
    }

    private sealed class RecordingRunAttemptJournal(
        RunAttemptStatus initialStatus = RunAttemptStatus.Running,
        Exception? prepareFailure = null) : IActionJournalRepository
    {
        private readonly object _sync = new();
        private RunAttemptDefinition? _definition;
        private RunAttemptStatus _status = initialStatus;
        private RunAttemptStatus? _finalizationTarget;
        private DateTimeOffset? _startedAt;
        private DateTimeOffset? _deadlineAt;
        private DateTimeOffset? _serverNow;

        public List<(ActionJournalLease Lease, RunAttemptDefinition Definition)> PrepareCalls { get; } = [];
        public List<(ActionJournalLease Lease, RunAttemptFinalization Finalization)> FinalizationCalls { get; } = [];
        public List<(ActionJournalLease Lease, RunAttemptTransition Transition)> TransitionCalls { get; } = [];
        public RunAttemptStatus Status { get { lock (_sync) return _status; } }
        public RunAttemptStatus? FinalizationTarget { get { lock (_sync) return _finalizationTarget; } }
        public Action<string>? CallObserver { get; init; }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<RunAttemptHandle> PrepareRunAttemptAsync(
            ActionJournalLease lease,
            RunAttemptDefinition definition,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                if (_definition is null)
                {
                    _definition = definition;
                    _startedAt = DateTimeOffset.UtcNow;
                    _deadlineAt = _startedAt.Value.AddSeconds(definition.MaxRunDurationSeconds);
                }
                PrepareCalls.Add((lease, definition));
                if (_definition != definition)
                    throw new ActionJournalDeterminismException("RunAttempt definition drifted in the test journal.");
                if (prepareFailure is not null) throw prepareFailure;
                _serverNow = DateTimeOffset.UtcNow;
                return Task.FromResult(ToHandle(lease));
            }
        }

        public Task<RunAttemptHandle> BeginRunAttemptFinalizationAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            RunAttemptFinalization finalization,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                EnsureKnownRunAttempt(runAttemptId);
                FinalizationCalls.Add((lease, finalization));
                if (_status != RunAttemptStatus.Running)
                {
                    if (_status == finalization.TargetStatus) return Task.FromResult(ToHandle(lease));
                    throw new ActionJournalTransitionException(
                        $"Cannot begin {finalization.TargetStatus} finalization from {_status}.");
                }
                if (_finalizationTarget == finalization.TargetStatus) return Task.FromResult(ToHandle(lease));
                if (_finalizationTarget is not null && finalization.TargetStatus != RunAttemptStatus.ManualRecovery)
                    throw new ActionJournalTransitionException(
                        $"Cannot change frozen target {_finalizationTarget} to {finalization.TargetStatus}.");
                _finalizationTarget = finalization.TargetStatus;
                return Task.FromResult(ToHandle(lease));
            }
        }

        public Task<RunAttemptActionConvergence> ConvergeRunAttemptActionsAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                return Task.FromResult(new RunAttemptActionConvergence(0, 0, 0, 0, 0));
            }
        }

        public Task<RunAttemptHandle> TransitionRunAttemptAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            RunAttemptTransition transition,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                EnsureKnownRunAttempt(runAttemptId);
                CallObserver?.Invoke("run-attempt.transition");
                TransitionCalls.Add((lease, transition));
                if (_status == transition.TargetStatus) return Task.FromResult(ToHandle(lease));
                if (_status != RunAttemptStatus.Running)
                    throw new ActionJournalTransitionException($"Cannot transition {_status} to {transition.TargetStatus}.");
                if (_finalizationTarget is not null &&
                    _finalizationTarget != transition.TargetStatus &&
                    transition.TargetStatus != RunAttemptStatus.ManualRecovery)
                    throw new ActionJournalTransitionException(
                        $"Cannot transition frozen target {_finalizationTarget} to {transition.TargetStatus}.");
                _finalizationTarget = transition.TargetStatus;
                _status = transition.TargetStatus;
                return Task.FromResult(ToHandle(lease));
            }
        }

        private void EnsureKnownRunAttempt(Guid runAttemptId)
        {
            if (_definition is null || _definition.RunAttemptId != runAttemptId)
                throw new ActionJournalIntegrityException("Unknown RunAttempt in the test journal.");
        }

        private RunAttemptHandle ToHandle(ActionJournalLease lease) => new(
            _definition!.RunAttemptId,
            lease.JobId,
            _definition.AttemptNo,
            _definition.RunId,
            _status,
            _finalizationTarget)
        {
            StartedAt = _startedAt,
            DeadlineAt = _deadlineAt,
            MaxRunDurationSeconds = _definition.MaxRunDurationSeconds,
            ServerNow = _serverNow ?? _startedAt
        };

        public Task<NodeExecutionHandle> PrepareNodeExecutionAsync(ActionJournalLease lease, NodeExecutionDefinition definition, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ActionOperationHandle> PrepareActionOperationAsync(ActionJournalLease lease, ActionOperationDefinition definition, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ActionOperationHandle> TransitionActionOperationAsync(ActionJournalLease lease, Guid operationId, ActionOperationTransition transition, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<VerifiedActionOutput?> GetVerifiedOutputAsync(Guid operationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<VerifiedActionOutput?>(null);
        public Task<IReadOnlyList<ActionOperationEvent>> GetEventsAsync(Guid operationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ActionOperationEvent>>([]);
    }

    private sealed class NoWorkspaceManager : IWorkspaceManager
    {
        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<WorkspaceRunFinalizationResult> FinalizeRunWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            AgentJournalExecutionLease lease,
            CancellationToken cancellationToken) =>
            Task.FromResult(WorkspaceRunFinalizationResult.NoWorkspace);

        public Task<WorkspaceRunFinalizationResult> QuarantineRunWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            AgentJournalExecutionLease lease,
            string reasonCode,
            CancellationToken cancellationToken) =>
            Task.FromResult(WorkspaceRunFinalizationResult.NoWorkspace);
    }

    private sealed class ScriptedWorkspaceManager : IWorkspaceManager
    {
        private readonly object _sync = new();
        private int _finalizationCalls;
        private int _quarantineCalls;

        public int FinalizationFailuresRemaining { get; init; }
        public Exception? FinalizationFailure { get; init; }
        public WorkspaceRunFinalizationResult FinalizationResult { get; init; } = WorkspaceRunFinalizationResult.NoWorkspace;
        public int QuarantineFailuresRemaining { get; init; }
        public Exception? QuarantineFailure { get; init; }
        public WorkspaceRunFinalizationResult QuarantineResult { get; init; } = WorkspaceRunFinalizationResult.NoWorkspace;
        public int FinalizationCalls => Volatile.Read(ref _finalizationCalls);
        public int QuarantineCalls => Volatile.Read(ref _quarantineCalls);
        public Action<string>? CallObserver { get; init; }

        private int _remainingFinalizationFailures;
        private int _remainingQuarantineFailures;
        private bool _initialized;

        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<WorkspaceRunFinalizationResult> FinalizeRunWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            AgentJournalExecutionLease lease,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _finalizationCalls);
            lock (_sync)
            {
                EnsureInitialized();
                if (_remainingFinalizationFailures > 0)
                {
                    _remainingFinalizationFailures--;
                    return Task.FromException<WorkspaceRunFinalizationResult>(
                        FinalizationFailure ?? new IOException("Injected workspace finalization failure."));
                }
            }
            CallObserver?.Invoke("workspace.finalized");
            return Task.FromResult(FinalizationResult);
        }

        public Task<WorkspaceRunFinalizationResult> QuarantineRunWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            AgentJournalExecutionLease lease,
            string reasonCode,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _quarantineCalls);
            lock (_sync)
            {
                EnsureInitialized();
                if (_remainingQuarantineFailures > 0)
                {
                    _remainingQuarantineFailures--;
                    return Task.FromException<WorkspaceRunFinalizationResult>(
                        QuarantineFailure ?? new IOException("Injected workspace quarantine failure."));
                }
            }
            return Task.FromResult(QuarantineResult);
        }

        private void EnsureInitialized()
        {
            if (_initialized) return;
            _remainingFinalizationFailures = FinalizationFailuresRemaining;
            _remainingQuarantineFailures = QuarantineFailuresRemaining;
            _initialized = true;
        }
    }

    private sealed class DurableLifecycleStore(params AgentJobSnapshot[] initialSnapshots) : IAgentJobStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private readonly object _sync = new();
        private readonly Dictionary<Guid, AgentJobSnapshot> _snapshots = initialSnapshots
            .ToDictionary(item => item.Job.JobId, Clone);
        private readonly Dictionary<Guid, (string Owner, long Fence)> _leases = [];
        private long _nextFence = 100;
        private Func<AgentJobSnapshot, bool>? _failNextLeasedSave;
        private int _injectedSaveFailures;

        public bool SupportsDistributedLeases => true;
        public int InjectedSaveFailures => Volatile.Read(ref _injectedSaveFailures);

        public void FailNextLeasedSave(Func<AgentJobSnapshot, bool> predicate)
        {
            lock (_sync) _failNextLeasedSave = predicate;
        }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken)
        {
            lock (_sync)
                return Task.FromResult<IReadOnlyList<AgentJobSnapshot>>(_snapshots.Values.Select(Clone).ToArray());
        }

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            lock (_sync)
                return Task.FromResult(_snapshots.TryGetValue(jobId, out var snapshot) ? Clone(snapshot) : null);
        }

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            lock (_sync) _snapshots[snapshot.Job.JobId] = Clone(snapshot);
            return Task.CompletedTask;
        }

        public Task<bool> TryCreateAsync(
            AgentJobSnapshot snapshot,
            int maxActiveJobs,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (_snapshots.ContainsKey(snapshot.Job.JobId)) return Task.FromResult(false);
                _snapshots.Add(snapshot.Job.JobId, Clone(snapshot));
                return Task.FromResult(true);
            }
        }

        public Task<AgentJobCreateResult> TryCreateIdempotentAsync(
            AgentJobSnapshot snapshot,
            int maxActiveJobs,
            int maxAttemptsPerLineage,
            CancellationToken cancellationToken)
        {
            if (maxAttemptsPerLineage <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxAttemptsPerLineage));
            return TryCreateIdempotentAsync(snapshot, maxActiveJobs, cancellationToken);
        }

        public Task<AgentJobCreateResult> TryCreateIdempotentAsync(
            AgentJobSnapshot snapshot,
            int maxActiveJobs,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (snapshot.Idempotency is not null)
                {
                    var keyed = _snapshots.Values
                        .Where(item => string.Equals(
                            item.Idempotency?.KeyHash,
                            snapshot.Idempotency.KeyHash,
                            StringComparison.Ordinal))
                        .ToArray();
                    if (keyed.Length > 1)
                        throw new InvalidOperationException("Duplicate durable idempotency ledger entries were detected.");
                    if (keyed.Length == 1)
                    {
                        return Task.FromResult(string.Equals(
                            keyed[0].Idempotency!.RequestHash,
                            snapshot.Idempotency.RequestHash,
                            StringComparison.Ordinal)
                                ? AgentJobCreateResult.Replayed(Clone(keyed[0]))
                                : AgentJobCreateResult.Conflict());
                    }
                }

                if (snapshot.Job.ParentJobId is Guid parentJobId)
                {
                    var successors = _snapshots.Values
                        .Where(item => item.Job.ParentJobId == parentJobId)
                        .ToArray();
                    if (successors.Length > 1)
                        throw new InvalidOperationException("Duplicate durable retry successors were detected.");
                    if (successors.Length == 1)
                        return Task.FromResult(AgentJobCreateResult.SuccessorExists(Clone(successors[0])));
                }

                var activeJobs = _snapshots.Values.Count(item => !item.Job.IsTerminal);
                if (activeJobs >= maxActiveJobs)
                    return Task.FromResult(AgentJobCreateResult.CapacityExceeded());
                if (_snapshots.ContainsKey(snapshot.Job.JobId))
                    return Task.FromResult(AgentJobCreateResult.Conflict());

                var created = Clone(snapshot);
                _snapshots.Add(created.Job.JobId, created);
                return Task.FromResult(AgentJobCreateResult.Created(Clone(created)));
            }
        }

        public Task<AgentJobLease?> TryClaimNextAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                var candidate = _snapshots.Values
                    .OrderBy(item => item.Job.CreatedAt)
                    .FirstOrDefault(item =>
                        item.Job.Status is AgentJobStatus.Queued or AgentJobStatus.Running &&
                        !_leases.ContainsKey(item.Job.JobId));
                if (candidate is null) return Task.FromResult<AgentJobLease?>(null);

                var fence = ++_nextFence;
                _leases[candidate.Job.JobId] = (leaseOwner, fence);
                return Task.FromResult<AgentJobLease?>(new AgentJobLease(
                    Clone(candidate),
                    leaseOwner,
                    fence,
                    DateTimeOffset.UtcNow.Add(leaseDuration),
                    candidate.Job.CancellationRequested));
            }
        }

        public Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(
            Guid jobId,
            string leaseOwner,
            long fencingToken,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                return Task.FromResult(
                    _leases.TryGetValue(jobId, out var lease) &&
                    lease.Owner == leaseOwner && lease.Fence == fencingToken
                        ? AgentJobLeaseRenewalStatus.Renewed
                        : AgentJobLeaseRenewalStatus.Lost);
            }
        }

        public Task<bool> SaveLeasedAsync(
            AgentJobSnapshot snapshot,
            string leaseOwner,
            long fencingToken,
            bool releaseLease,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (!_leases.TryGetValue(snapshot.Job.JobId, out var lease) ||
                    lease.Owner != leaseOwner || lease.Fence != fencingToken)
                    return Task.FromResult(false);

                if (_failNextLeasedSave?.Invoke(snapshot) == true)
                {
                    _failNextLeasedSave = null;
                    _leases.Remove(snapshot.Job.JobId);
                    Interlocked.Increment(ref _injectedSaveFailures);
                    throw new IOException("Injected durable Job snapshot persistence failure after RunAttempt finalization began.");
                }

                _snapshots[snapshot.Job.JobId] = Clone(snapshot);
                if (releaseLease) _leases.Remove(snapshot.Job.JobId);
                return Task.FromResult(true);
            }
        }

        public void ExpireLease(Guid jobId)
        {
            lock (_sync) _leases.Remove(jobId);
        }

        public void MarkTerminal(Guid jobId, AgentJobStatus jobStatus, AgentRunStatus runStatus)
        {
            lock (_sync)
            {
                var snapshot = _snapshots[jobId];
                snapshot.Job.Status = jobStatus;
                snapshot.Job.RunStatus = runStatus;
                snapshot.Job.CompletedAt = DateTimeOffset.UtcNow;
                snapshot.Job.FailureReason = runStatus == AgentRunStatus.Succeeded ? null : "marked terminal by test";
                snapshot.Job.CurrentMessage = snapshot.Job.FailureReason ?? "completed";
                snapshot.Job.Result = new AgentRunResult
                {
                    RunId = Guid.NewGuid(),
                    ConversationId = snapshot.Job.Request.ConversationId!.Value,
                    Status = runStatus,
                    FailureReason = snapshot.Job.FailureReason,
                    CompletedAt = snapshot.Job.CompletedAt
                };
                snapshot.Job.LastEventSequence++;
                snapshot.Events.Add(new AgentJobEvent
                {
                    Sequence = snapshot.Job.LastEventSequence,
                    JobId = jobId,
                    Progress = new AgentRunProgress
                    {
                        Status = runStatus,
                        EventType = "job.failed",
                        Message = snapshot.Job.CurrentMessage
                    }
                });
                _leases.Remove(jobId);
            }
        }

        public async Task<AgentJobSnapshot> WaitForAsync(
            Guid jobId,
            Func<AgentRunJob, bool> predicate,
            int timeoutMilliseconds = 10000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
            while (DateTime.UtcNow < deadline)
            {
                lock (_sync)
                {
                    if (_snapshots.TryGetValue(jobId, out var snapshot) && predicate(snapshot.Job))
                        return Clone(snapshot);
                }
                await Task.Delay(10);
            }

            AgentJobSnapshot? last;
            lock (_sync) last = _snapshots.TryGetValue(jobId, out var snapshot) ? Clone(snapshot) : null;
            throw new TimeoutException(
                $"Timed out waiting for job {jobId}. Last status: {last?.Job.Status}/{last?.Job.RunStatus}; " +
                $"message: {last?.Job.CurrentMessage}");
        }

        private static AgentJobSnapshot Clone(AgentJobSnapshot snapshot) =>
            JsonSerializer.Deserialize<AgentJobSnapshot>(JsonSerializer.Serialize(snapshot, JsonOptions), JsonOptions)
            ?? throw new InvalidOperationException("Failed to clone test job snapshot.");
    }
}
