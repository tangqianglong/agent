using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Projects;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.IntegrationTests;

[Collection(WorkerMetricsCollection.Name)]
public sealed partial class DurableAgentJobManagerTests
{
    [Fact]
    public async Task TwoManagers_AtomicallyClaimAndExecuteJobOnlyOnce()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        await using var services1 = CreateServices(orchestrator);
        await using var services2 = CreateServices(orchestrator);
        using var manager1 = CreateManager(services1, store, "node-a");
        using var manager2 = CreateManager(services2, store, "node-b");
        await manager1.StartAsync(CancellationToken.None);
        await manager2.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager1.CreateAsync(CreateRequest(), null, CancellationToken.None);
            AgentRunJob completed;
            try
            {
                completed = await WaitForAsync(manager1, created.JobId, job => job.IsTerminal, TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException exception)
            {
                var diagnostics = store.GetDiagnostics(created.JobId);
                throw new TimeoutException($"{exception.Message} Orchestrator calls: {orchestrator.CallCount}; completed calls: {orchestrator.CompletedCallCount}; store: {diagnostics}.", exception);
            }

            Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
            Assert.Equal(1, orchestrator.CallCount);
            Assert.True(store.HighestFencingToken >= 1);
        }
        finally
        {
            await manager1.StopAsync(CancellationToken.None);
            await manager2.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CommandApprovalWait_AtomicallyPersistsWaitRequestEventAndLeaseRelease()
    {
        var store = new InMemoryDurableLeaseStore();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var operationId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var binding = CreateCommandApprovalBinding();
        var orchestrator = new CommandApprovalWaitOrchestrator(leaseAccessor, operationId, binding);
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(
            orchestrator,
            executionLeaseAccessor: leaseAccessor);
        using var manager = CreateManager(
            services,
            store,
            "command-approval-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var waiting = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.AwaitingApproval,
                TimeSpan.FromSeconds(5));
            var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);
            var capture = Assert.Single(store.CommandApprovalSuspensions);

            Assert.NotNull(persisted);
            Assert.Equal(AgentRunStatus.AwaitingApproval, waiting.RunStatus);
            Assert.Equal(AgentJobWaitKind.CommandExecution, waiting.WaitState?.Kind);
            Assert.Null(waiting.CompletedAt);
            Assert.Null(waiting.FailureReason);
            Assert.False(waiting.IsTerminal);
            Assert.Equal(AgentJobStatus.AwaitingApproval, persisted.Job.Status);
            Assert.Equal(AgentRunStatus.AwaitingApproval, persisted.Job.RunStatus);
            Assert.Equal(AgentJobWaitKind.CommandExecution, persisted.Job.WaitState?.Kind);
            Assert.Contains(events, item =>
                item.Progress.EventType == "job.command-approval-requested" &&
                item.Progress.RunId == capture.Lease.RunId);
            Assert.Equal(1, store.CommandApprovalSuspensionCalls);
            Assert.Equal(0, store.AwaitingApprovalSaveLeasedCalls);
            Assert.False(store.HasActiveLease(created.JobId));
            Assert.Equal(RunAttemptStatus.Running, journal.Status);
            Assert.Empty(journal.Transitions);
            Assert.Equal(OperationIdentity.CreateCommandApprovalId(operationId), capture.Request.ApprovalId);
            Assert.Equal(operationId, capture.Request.OperationId);
            Assert.Equal(binding, capture.Request.Binding);
            Assert.Equal(
                TimeSpan.FromSeconds(AgentJobOptions.DefaultCommandApprovalTtlSeconds),
                capture.Request.ApprovalDuration);
            Assert.Equal("command.approval.required", capture.Request.RequestReasonCode);
            Assert.Matches("^[0-9a-f]{64}$", capture.Request.ActorSha256);
            Assert.Matches("^[0-9a-f]{64}$", capture.Request.IdempotencyKeySha256);

            var safeMetadata = JsonSerializer.Serialize(capture.Request);
            Assert.DoesNotContain(created.Request.ProjectPath, safeMetadata, StringComparison.Ordinal);
            Assert.DoesNotContain("dotnet", safeMetadata, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret-env-value", safeMetadata, StringComparison.Ordinal);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CommandApprovalWait_WithMismatchedLease_FailsClosedWithoutCreatingRequest()
    {
        var store = new InMemoryDurableLeaseStore();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new CommandApprovalWaitOrchestrator(
            leaseAccessor,
            Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            CreateCommandApprovalBinding(),
            lease => lease with { FencingToken = lease.FencingToken + 1 });
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(
            orchestrator,
            executionLeaseAccessor: leaseAccessor);
        using var manager = CreateManager(
            services,
            store,
            "command-approval-mismatch-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var failed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Contains("ManualRecovery", failed.FailureReason);
            Assert.Equal(0, store.CommandApprovalSuspensionCalls);
            Assert.Empty(store.CommandApprovalSuspensions);
            Assert.DoesNotContain(events, item =>
                item.Progress.EventType == "job.command-approval-requested");
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CommandApprovalWait_WhenAtomicStoreFails_RollsBackUncommittedApprovalEvent()
    {
        var store = new InMemoryDurableLeaseStore();
        store.FailNextCommandApprovalSuspension();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new CommandApprovalWaitOrchestrator(
            leaseAccessor,
            Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            CreateCommandApprovalBinding());
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(
            orchestrator,
            executionLeaseAccessor: leaseAccessor);
        using var manager = CreateManager(
            services,
            store,
            "command-approval-failure-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);

            Assert.NotNull(persisted);
            Assert.Equal(1, store.CommandApprovalSuspensionCalls);
            Assert.Empty(store.CommandApprovalSuspensions);
            Assert.DoesNotContain(persisted.Events, item =>
                item.Progress.EventType == "job.command-approval-requested");
            Assert.Equal(RunAttemptStatus.Failed, journal.Status);
            Assert.False(store.HasActiveLease(created.JobId));
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableCreate_AllowsWorkerClaimBeforeSubmissionCachesPersistedJob()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        store.DelayNextCreateReturnUntil(orchestrator.Started.Task);
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, "create-claim-cache-race-node");
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var createTask = manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var created = await createTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(Guid.Empty, created.JobId);
            Assert.Equal(1, orchestrator.CallCount);

            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            var completed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));

            Assert.Equal(AgentRunStatus.Succeeded, completed.Result?.Status);
            Assert.Equal(1, orchestrator.CallCount);
        }
        finally
        {
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WorkerTelemetryListenerFailure_DoesNotBreakForcedDrainOrCorruptCurrentGauges()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new BlockingOrchestrator();
        var measurements = new ConcurrentQueue<WorkerMetricMeasurement>();

        using var healthyListener = new MeterListener();
        healthyListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is "coding_agent.worker.active_jobs" or "coding_agent.worker.draining")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        healthyListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            string? workerKind = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "worker.kind")
                    workerKind = tag.Value as string;
            }

            measurements.Enqueue(new WorkerMetricMeasurement(instrument.Name, workerKind, measurement));
        });
        healthyListener.Start();

        using var throwingListener = new MeterListener();
        throwingListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is "coding_agent.worker.active_jobs" or
                    "coding_agent.worker.draining" or
                    "coding_agent.worker.drain.forced" or
                    "coding_agent.worker.drain.duration")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        throwingListener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated worker metric listener failure"));
        throwingListener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("simulated worker metric listener failure"));
        throwingListener.Start();

        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "hostile-metric-listener-node",
            shutdownDrainSeconds: 0);
        await manager.StartAsync(CancellationToken.None);

        var job = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
        await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotEqual(Guid.Empty, job.JobId);

        try
        {
            throwingListener.RecordObservableInstruments();
        }
        catch (Exception)
        {
            // A hostile listener may fail its own collection without mutating the source state.
        }

        Assert.Equal(1, ReadWorkerGauge(
            healthyListener,
            measurements,
            "coding_agent.worker.active_jobs",
            "run"));

        await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(0, ReadWorkerGauge(
            healthyListener,
            measurements,
            "coding_agent.worker.active_jobs",
            "run"));
        Assert.Equal(0, ReadWorkerGauge(
            healthyListener,
            measurements,
            "coding_agent.worker.draining",
            workerKind: null));
    }

    [Fact]
    public async Task StopAsync_ActiveRunCompletesWithinDrain_WithoutCancellation()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "graceful-drain-node",
            shutdownDrainSeconds: 3);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var stop = manager.StopAsync(CancellationToken.None);
            await Task.Delay(100);

            Assert.False(stop.IsCompleted);
            Assert.False(orchestrator.CancellationObserved);
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await stop.WaitAsync(TimeSpan.FromSeconds(5));

            var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(AgentJobStatus.Succeeded, persisted.Job.Status);
            Assert.False(orchestrator.CancellationObserved);
        }
        finally
        {
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task StopAsync_DrainDeadlineCancelsAndRequeuesActiveRun()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new BlockingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "forced-drain-node",
            shutdownDrainSeconds: 0);
        await manager.StartAsync(CancellationToken.None);

        var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
        await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(AgentJobStatus.Queued, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.Pending, persisted.Job.RunStatus);
        Assert.Contains(persisted.Events, item => item.Progress.EventType == "job.interrupted");
    }

    [Fact]
    public async Task StopAsync_DrainKeepsLeaseHeartbeatAliveUntilRunCompletes()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "heartbeat-drain-node",
            heartbeatSeconds: 1,
            shutdownDrainSeconds: 3);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var heartbeatBaseline = store.RenewLeaseCalls;

            var stop = manager.StopAsync(CancellationToken.None);
            await WaitUntilAsync(
                () => store.RenewLeaseCalls > heartbeatBaseline,
                TimeSpan.FromSeconds(4));

            Assert.False(orchestrator.CancellationObserved);
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task StopAsync_DoesNotClaimQueuedJobAfterDrainStarts()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "claim-stop-node",
            shutdownDrainSeconds: 3);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var queued = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);

            var stop = manager.StopAsync(CancellationToken.None);
            await Task.Delay(100);
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await stop.WaitAsync(TimeSpan.FromSeconds(5));

            var persisted = await store.LoadJobAsync(queued.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(AgentJobStatus.Queued, persisted.Job.Status);
            Assert.Equal(1, orchestrator.CallCount);
            Assert.Equal(1, store.RunClaimCount);
        }
        finally
        {
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task StopAsync_InFlightRunClaimReturnedAfterDrain_ReleasesLeaseWithoutExecution()
    {
        var store = new InMemoryDurableLeaseStore();
        store.BlockNextRunClaim();
        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "claim-race-node",
            shutdownDrainSeconds: 3);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            await store.RunClaimEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);

            var stop = manager.StopAsync(CancellationToken.None);
            store.ReleaseBlockedRunClaim();
            await stop.WaitAsync(TimeSpan.FromSeconds(5));

            var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(AgentJobStatus.Queued, persisted.Job.Status);
            Assert.Equal(AgentRunStatus.Pending, persisted.Job.RunStatus);
            Assert.Contains(persisted.Events, item => item.Progress.EventType == "job.claim-released");
            Assert.Equal(0, orchestrator.CallCount);
            Assert.Equal(1, store.RunClaimCount);
        }
        finally
        {
            store.ReleaseBlockedRunClaim();
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ApplicationStopping_ClosesAdmissionImmediately_WhileActiveRunKeepsHeartbeat()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        using var lifetime = new TestHostApplicationLifetime();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "application-stopping-node",
            heartbeatSeconds: 1,
            shutdownDrainSeconds: 3,
            applicationLifetime: lifetime);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var active = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var queued = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var heartbeatBaseline = store.RenewLeaseCalls;

            lifetime.StopApplication();

            await WaitUntilAsync(
                () => store.RenewLeaseCalls > heartbeatBaseline,
                TimeSpan.FromSeconds(4));
            Assert.False(orchestrator.CancellationObserved);

            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await WaitForAsync(manager, active.JobId, job => job.IsTerminal, TimeSpan.FromSeconds(3));
            await Task.Delay(100);

            var queuedSnapshot = await store.LoadJobAsync(queued.JobId, CancellationToken.None);
            Assert.NotNull(queuedSnapshot);
            Assert.Equal(AgentJobStatus.Queued, queuedSnapshot.Job.Status);
            Assert.Equal(1, orchestrator.CallCount);
            Assert.Equal(1, store.RunClaimCount);

            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ApplicationStopping_StartsSignalAnchoredDrainBeforeStopAsync()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new BlockingOrchestrator();
        using var lifetime = new TestHostApplicationLifetime();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "application-stopping-signal-anchored-drain-node",
            shutdownDrainSeconds: 1,
            applicationLifetime: lifetime);
        await manager.StartAsync(CancellationToken.None);

        var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
        await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var signalElapsed = Stopwatch.StartNew();
        lifetime.StopApplication();
        await Task.Delay(100);
        Assert.False(orchestrator.CancellationObserved.Task.IsCompleted);

        await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.InRange(signalElapsed.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(2500));

        await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(signalElapsed.Elapsed < TimeSpan.FromSeconds(3));

        var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(AgentJobStatus.Queued, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.Pending, persisted.Job.RunStatus);
        Assert.False(store.HasActiveLease(created.JobId));
        Assert.Contains(persisted.Events, item => item.Progress.EventType == "job.interrupted");
    }

    [Fact]
    public async Task ApplicationStopping_FinalizationHardDeadlineReturnsWhileUncooperativeExecutionRemainsFenced()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new UncooperativeOrchestrator();
        using var lifetime = new TestHostApplicationLifetime();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "application-stopping-hard-deadline-node",
            heartbeatSeconds: 1,
            shutdownDrainSeconds: 1,
            shutdownFinalizationReserveSeconds: 1,
            applicationLifetime: lifetime);
        await manager.StartAsync(CancellationToken.None);

        var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
        await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => store.RenewLeaseCalls > 0, TimeSpan.FromSeconds(3));

        var signalElapsed = Stopwatch.StartNew();
        lifetime.StopApplication();
        var stop = manager.StopAsync(CancellationToken.None);

        await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await stop.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.InRange(signalElapsed.Elapsed, TimeSpan.FromMilliseconds(1400), TimeSpan.FromMilliseconds(3500));

        var renewalsAtHardDeadline = store.RenewLeaseCalls;
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        Assert.Equal(renewalsAtHardDeadline, store.RenewLeaseCalls);

        var unfinished = await store.LoadJobAsync(created.JobId, CancellationToken.None);
        Assert.NotNull(unfinished);
        Assert.Equal(AgentJobStatus.Running, unfinished.Job.Status);
        Assert.False(unfinished.Job.IsTerminal);
        Assert.True(store.HasActiveLease(created.JobId));
        Assert.DoesNotContain(unfinished.Events, item => item.Progress.EventType == "job.interrupted");

        store.ExpireLease(created.JobId);
        var winner = store.ForceTakeover(created.JobId, "hard-deadline-winner", TimeSpan.FromSeconds(10));
        winner.Snapshot.Job.Status = AgentJobStatus.Succeeded;
        winner.Snapshot.Job.RunStatus = AgentRunStatus.Succeeded;
        winner.Snapshot.Job.CompletedAt = DateTimeOffset.UtcNow;
        winner.Snapshot.Job.CurrentMessage = "replacement worker completed";
        winner.Snapshot.Job.Result = new AgentRunResult
        {
            Status = AgentRunStatus.Succeeded,
            CompletedAt = winner.Snapshot.Job.CompletedAt
        };
        Assert.True(await store.SaveLeasedAsync(
            winner.Snapshot,
            winner.LeaseOwner,
            winner.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        var failedWritesBeforeRelease = store.FailedSaveLeasedCalls;
        orchestrator.Release(new AgentRunResult
        {
            Status = AgentRunStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow
        });
        await WaitUntilAsync(
            () => store.FailedSaveLeasedCalls > failedWritesBeforeRelease,
            TimeSpan.FromSeconds(3));

        var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(AgentJobStatus.Succeeded, persisted.Job.Status);
        Assert.Equal("replacement worker completed", persisted.Job.CurrentMessage);
        Assert.False(store.HasActiveLease(created.JobId));
    }

    [Fact]
    public async Task StopAsync_CancelledCallerCannotDisarmSignalAnchoredCoordinator()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new UncooperativeOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "cancelled-stop-caller-node",
            shutdownDrainSeconds: 1,
            shutdownFinalizationReserveSeconds: 1);
        await manager.StartAsync(CancellationToken.None);

        var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
        await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var signalElapsed = Stopwatch.StartNew();
        using var abandonedCaller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await manager.StopAsync(abandonedCaller.Token).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(orchestrator.CancellationObserved.Task.IsCompleted);

        var joinedStop = manager.StopAsync(CancellationToken.None);
        await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await joinedStop.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.InRange(signalElapsed.Elapsed, TimeSpan.FromMilliseconds(1400), TimeSpan.FromMilliseconds(3500));

        orchestrator.Release(new AgentRunResult
        {
            Status = AgentRunStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow
        });
        await WaitUntilAsync(
            () => store.HasEvent(created.JobId, "job.interrupted"),
            TimeSpan.FromSeconds(3));

        var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(AgentJobStatus.Queued, persisted.Job.Status);
        Assert.False(store.HasActiveLease(created.JobId));
    }

    [Fact]
    public async Task Dispose_ApiOnlyManagerDoesNotEnterWorkerShutdownState()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        var manager = CreateManager(
            services,
            store,
            "api-only-dispose-node",
            role: AgentHostRole.Api,
            shutdownDrainSeconds: 30,
            shutdownFinalizationReserveSeconds: 30);

        await manager.StartAsync(CancellationToken.None);
        manager.Dispose();

        Assert.Equal(0, ReadPrivateInt(manager, "_executionAdmissionClosed"));
        Assert.Equal(0, ReadPrivateInt(manager, "_drainingMetricActive"));
        Assert.Null(ReadPrivateFieldValue(manager, "_shutdownCoordinatorTask"));
    }

    [Fact]
    public async Task Dispose_AfterCompletedShutdownCoordinatorDoesNotManufactureDeadlineExpiry()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        var manager = CreateManager(
            services,
            store,
            "completed-coordinator-dispose-node",
            shutdownDrainSeconds: 30,
            shutdownFinalizationReserveSeconds: 30);
        var disposed = false;

        try
        {
            await manager.StartAsync(CancellationToken.None);
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, ReadPrivateInt(manager, "_drainDeadlineExpired"));
            Assert.Equal(0, ReadPrivateInt(manager, "_finalizationDeadlineExpired"));

            manager.Dispose();
            disposed = true;

            Assert.Equal(0, ReadPrivateInt(manager, "_drainDeadlineExpired"));
            Assert.Equal(0, ReadPrivateInt(manager, "_finalizationDeadlineExpired"));
        }
        finally
        {
            if (!disposed)
                manager.Dispose();
        }
    }

    [Fact]
    public async Task Dispose_WhileShutdownCoordinatorIsActiveReleasesItsDeadlineWaits()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new UncooperativeOrchestrator();
        await using var services = CreateServices(orchestrator);
        var manager = CreateManager(
            services,
            store,
            "active-coordinator-dispose-node",
            shutdownDrainSeconds: 30,
            shutdownFinalizationReserveSeconds: 30);
        await manager.StartAsync(CancellationToken.None);

        var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
        await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var stop = manager.StopAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.False(stop.IsCompleted);

        manager.Dispose();
        await stop.WaitAsync(TimeSpan.FromSeconds(3));
        await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, ReadPrivateInt(manager, "_drainDeadlineExpired"));
        Assert.Equal(1, ReadPrivateInt(manager, "_finalizationDeadlineExpired"));

        orchestrator.Release(new AgentRunResult
        {
            Status = AgentRunStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow
        });
        await WaitUntilAsync(
            () => store.HasEvent(created.JobId, "job.interrupted"),
            TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task ApplicationStopping_DeadlineSchedulingIsLinearizedBeforeAdmissionLockReleases()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        using var lifetime = new TestHostApplicationLifetime();
        await using var services = CreateServices(orchestrator);
        var manager = CreateManager(
            services,
            store,
            "deadline-scheduling-linearization-node",
            shutdownDrainSeconds: 30,
            shutdownFinalizationReserveSeconds: 30,
            applicationLifetime: lifetime);
        var callbackRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration cancellationRegistration = default;
        Task? signal = null;

        try
        {
            await manager.StartAsync(CancellationToken.None);
            var admissionSync = ReadPrivateField<object>(manager, "_executionAdmissionSync");
            var executionCancellation = ReadPrivateField<CancellationTokenSource>(
                manager,
                "_executionCancellation");
            var callbackEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationRegistration = executionCancellation.Token.Register(() =>
            {
                callbackEntered.TrySetResult();
                callbackRelease.Task.GetAwaiter().GetResult();
            });

            // Fault injection makes deadline scheduling synchronously enter forced cancellation.
            // The cancellation callback then holds the scheduling call open so another thread can
            // prove that the admission linearization lock has not been released prematurely.
            ReadPrivateField<CancellationTokenSource>(manager, "_drainDeadlineCancellation").Dispose();
            signal = Task.Run(lifetime.StopApplication);
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, ReadPrivateInt(manager, "_drainingMetricActive"));

            var contenderEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var contender = Task.Run(() =>
            {
                lock (admissionSync)
                    contenderEntered.TrySetResult();
            });

            await Task.Delay(100);
            Assert.False(contenderEntered.Task.IsCompleted);

            callbackRelease.TrySetResult();
            await Task.WhenAll(signal, contender).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(contenderEntered.Task.IsCompletedSuccessfully);
            Assert.Equal(1, ReadPrivateInt(manager, "_executionAdmissionClosed"));
        }
        finally
        {
            callbackRelease.TrySetResult();
            if (signal is not null)
                await signal.WaitAsync(TimeSpan.FromSeconds(3));
            cancellationRegistration.Dispose();
            manager.Dispose();
        }
    }

    [Fact]
    public async Task GenericHost_StopOrderStillUsesApplicationStoppingAsGlobalDrainAnchor()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new BlockingOrchestrator();
        var stopBlocker = new BlockingStopHostedService();
        var agentOptions = new AgentOptions();
        using var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.Configure<HostOptions>(options =>
                {
                    options.ServicesStopConcurrently = false;
                    options.ShutdownTimeout = TimeSpan.FromSeconds(10);
                });
                services.AddSingleton<IAgentJobStore>(store);
                services.AddSingleton<IAgentOrchestrator>(orchestrator);
                services.AddSingleton<IAgentExecutionLeaseAccessor, AgentExecutionLeaseAccessor>();
                services.AddSingleton(agentOptions);
                services.AddSingleton<ISourceIntegrationFingerprintProvider>(
                    new SourceIntegrationFingerprintProvider(
                        new ProjectPathValidator(new AgentSecurityOptions
                        {
                            AllowedWorkspaceRoots = [Path.GetTempPath()]
                        }),
                        agentOptions));
                services.AddSingleton<IWorkspaceManager>(new CountingWorkspaceManager());
                services.AddSingleton(new AgentJobOptions
                {
                    MaxConcurrentJobs = 1,
                    MaxQueueDepth = 10,
                    MaxEventsPerJob = 100,
                    LeaseDurationSeconds = 10,
                    LeaseHeartbeatSeconds = 1,
                    DurablePollIntervalMilliseconds = 10,
                    ShutdownDrainSeconds = 2,
                    ShutdownFinalizationReserveSeconds = 1,
                    WorkerId = "generic-host-stop-order-node"
                });
                services.AddSingleton(new AgentHostOptions { Role = AgentHostRole.Worker });
                services.AddSingleton<IAgentSubmissionAdmissionGate>(TestAdmissionGates.OpenSubmission);
                services.AddSingleton<IWorkerExecutionAdmissionGate>(TestAdmissionGates.OpenWorker);
                services.AddSingleton<AgentJobManager>();
                services.AddHostedService<AgentJobManager>(
                    provider => provider.GetRequiredService<AgentJobManager>());
                services.AddSingleton(stopBlocker);
                services.AddHostedService<BlockingStopHostedService>(
                    provider => provider.GetRequiredService<BlockingStopHostedService>());
            })
            .Build();

        await host.StartAsync();
        var hostStopped = false;
        try
        {
            var manager = host.Services.GetRequiredService<AgentJobManager>();
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitUntilAsync(() => store.RenewLeaseCalls > 0, TimeSpan.FromSeconds(3));

            var signalElapsed = Stopwatch.StartNew();
            var hostStop = host.StopAsync();
            await stopBlocker.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            await Task.Delay(100);
            Assert.False(orchestrator.CancellationObserved.Task.IsCompleted);
            var renewalsAtSignal = store.RenewLeaseCalls;
            await WaitUntilAsync(
                () => store.RenewLeaseCalls > renewalsAtSignal,
                TimeSpan.FromMilliseconds(1800));

            await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.InRange(signalElapsed.Elapsed, TimeSpan.FromMilliseconds(1200), TimeSpan.FromMilliseconds(3500));
            Assert.False(hostStop.IsCompleted);

            var renewalsAtDrainDeadline = store.RenewLeaseCalls;
            await Task.Delay(TimeSpan.FromMilliseconds(1200));
            Assert.Equal(renewalsAtDrainDeadline, store.RenewLeaseCalls);

            stopBlocker.Release();
            await hostStop.WaitAsync(TimeSpan.FromSeconds(5));
            hostStopped = true;

            var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(AgentJobStatus.Queued, persisted.Job.Status);
            Assert.Equal(AgentRunStatus.Pending, persisted.Job.RunStatus);
            Assert.False(store.HasActiveLease(created.JobId));
            Assert.Contains(persisted.Events, item => item.Progress.EventType == "job.interrupted");
        }
        finally
        {
            stopBlocker.Release();
            if (!hostStopped)
                await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ApplicationStopping_InFlightRunClaim_ReleasesLeaseWithoutStartingSideEffects()
    {
        var store = new InMemoryDurableLeaseStore();
        store.BlockNextRunClaim();
        var orchestrator = new CountingOrchestrator();
        using var lifetime = new TestHostApplicationLifetime();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "application-stopping-run-claim-node",
            shutdownDrainSeconds: 3,
            applicationLifetime: lifetime);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            await store.RunClaimEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);

            lifetime.StopApplication();
            await store.RunClaimCancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
            store.ReleaseBlockedRunClaim();

            await WaitUntilAsync(
                () => store.HasEvent(created.JobId, "job.claim-released"),
                TimeSpan.FromSeconds(3));

            var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(AgentJobStatus.Queued, persisted.Job.Status);
            Assert.Equal(AgentRunStatus.Pending, persisted.Job.RunStatus);
            Assert.False(store.HasActiveLease(created.JobId));
            Assert.Equal(0, orchestrator.CallCount);
            Assert.Equal(1, store.RunClaimCount);
        }
        finally
        {
            store.ReleaseBlockedRunClaim();
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ApplicationStopping_InFlightDecisionClaim_ReleasesLeaseWithoutStartingSideEffects()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var job = CreateAwaitingApprovalJob();
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var apiServices = CreateServices(orchestrator, git, workspaces);
        await using var workerServices = CreateServices(orchestrator, git, workspaces);
        using var api = CreateManager(apiServices, store, "application-stopping-decision-api", role: AgentHostRole.Api);
        using var lifetime = new TestHostApplicationLifetime();
        using var worker = CreateManager(
            workerServices,
            store,
            "application-stopping-decision-worker",
            role: AgentHostRole.Worker,
            shutdownDrainSeconds: 3,
            applicationLifetime: lifetime);
        await api.StartAsync(CancellationToken.None);
        try
        {
            var accepted = await api.ApproveAsync(
                job.JobId,
                ApprovalIntegrationMode.CherryPick,
                CancellationToken.None);
            Assert.NotNull(accepted);
            Assert.Equal(AgentJobStatus.ApprovalIntegrating, accepted.Status);

            store.BlockNextDecisionClaim();
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await store.DecisionClaimEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                lifetime.StopApplication();
                await store.DecisionClaimCancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
                store.ReleaseBlockedDecisionClaim();

                await WaitUntilAsync(
                    () => store.DecisionClaimCount == 1 && !store.HasActiveLease(job.JobId),
                    TimeSpan.FromSeconds(3));

                var persisted = await store.LoadJobAsync(job.JobId, CancellationToken.None);
                Assert.NotNull(persisted);
                Assert.Equal(AgentJobStatus.ApprovalIntegrating, persisted.Job.Status);
                Assert.Equal(AgentRunStatus.Integrating, persisted.Job.RunStatus);
                Assert.Equal(0, git.CherryPickCalls);
                Assert.Equal(0, workspaces.DeleteCalls);
            }
            finally
            {
                store.ReleaseBlockedDecisionClaim();
                await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            await api.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ApplicationStopping_CombinedInlineDecisionRejectsBeforeClaimOrSideEffects()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var job = CreateAwaitingApprovalJob();
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        using var lifetime = new TestHostApplicationLifetime();
        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "application-stopping-combined-inline-rejected",
            role: AgentHostRole.Combined,
            shutdownDrainSeconds: 3,
            applicationLifetime: lifetime);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            lifetime.StopApplication();

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
                job.JobId,
                ApprovalIntegrationMode.CherryPick,
                CancellationToken.None));

            Assert.Contains("停止接纳", error.Message, StringComparison.Ordinal);
            var persisted = await store.LoadJobAsync(job.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(AgentJobStatus.AwaitingApproval, persisted.Job.Status);
            Assert.Equal(AgentRunStatus.AwaitingApproval, persisted.Job.RunStatus);
            Assert.False(store.HasActiveLease(job.JobId));
            Assert.Equal(0, store.HighestFencingToken);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ApplicationStopping_CombinedInlineDecisionRemainsInDrainAndForcedCancellationPreservesIntent()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool { BlockCherryPickUntilCancellation = true };
        var workspaces = new CountingWorkspaceManager();
        var job = CreateAwaitingApprovalJob();
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        using var lifetime = new TestHostApplicationLifetime();
        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "application-stopping-combined-inline-drain",
            role: AgentHostRole.Combined,
            shutdownDrainSeconds: 1,
            applicationLifetime: lifetime);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var approval = manager.ApproveAsync(
                job.JobId,
                ApprovalIntegrationMode.CherryPick,
                CancellationToken.None);
            await git.CherryPickStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var signalElapsed = Stopwatch.StartNew();
            lifetime.StopApplication();
            await Task.Delay(100);
            Assert.False(git.CherryPickCancellationObserved.Task.IsCompleted);

            await git.CherryPickCancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.InRange(signalElapsed.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(2500));
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(signalElapsed.Elapsed < TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await approval);

            var persisted = await store.LoadJobAsync(job.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(AgentJobStatus.ApprovalIntegrating, persisted.Job.Status);
            Assert.Equal(AgentRunStatus.Integrating, persisted.Job.RunStatus);
            Assert.False(persisted.Job.IsTerminal);
            Assert.NotNull(persisted.Job.Result?.Approval?.DecisionExecutionStartedAt);
            Assert.Contains(persisted.Events, item => item.Progress.EventType == "approval.recovery-scheduled");
            Assert.False(store.HasActiveLease(job.JobId));
            Assert.Equal(1, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task HostShutdownAfterDurableSourceTerminal_PersistsSucceededRunAttemptAndJob()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new TerminalThenShutdownOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "terminal-shutdown-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        var stopped = false;
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.TerminalReached.Task.WaitAsync(TimeSpan.FromSeconds(3));

            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            stopped = true;

            var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.Equal(AgentJobStatus.Succeeded, persisted.Job.Status);
            Assert.Equal(AgentRunStatus.Succeeded, persisted.Job.Result?.Status);
            Assert.True(persisted.Job.Result?.DurableSourceIntegrationTerminal);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
            Assert.Contains(journal.Transitions, transition =>
                transition.Transition.TargetStatus == RunAttemptStatus.Succeeded);
        }
        finally
        {
            if (!stopped)
                await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SuccessfulRunWithPreparedAction_FailsClosedBeforeWorkspaceQuarantine()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        ActionOperationStatus? statusAtQuarantine = null;
        var workspaces = new CountingWorkspaceManager
        {
            QuarantineObserver = () => statusAtQuarantine = journal.ActionHandle?.Status
        };
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateManager(
            services,
            store,
            "prepared-action-finalization-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            journal.SeedActionOperation(ActionOperationStatus.Prepared);
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });

            var failed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Contains("ManualRecovery", failed.FailureReason);
            Assert.Equal(ActionOperationStatus.Failed, journal.ActionHandle?.Status);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.FinalizationTarget);
            Assert.Contains(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.Succeeded);
            Assert.Contains(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.ManualRecovery);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(1, workspaces.QuarantineCalls);
            Assert.Equal(ActionOperationStatus.Failed, statusAtQuarantine);
            Assert.Equal("run-finalization-action-convergence", Assert.Single(workspaces.Quarantines).ReasonCode);
            Assert.Contains(events, item =>
                item.Progress.EventType == "job.manual-recovery-required");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(LlmOperationStatus.Prepared, LlmOperationStatus.Failed)]
    [InlineData(LlmOperationStatus.Dispatched, LlmOperationStatus.ManualRecovery)]
    [InlineData(LlmOperationStatus.RawObserved, LlmOperationStatus.ManualRecovery)]
    public async Task SuccessfulRunWithUnfinishedLlm_FailsClosedBeforeWorkspaceQuarantine(
        LlmOperationStatus initialStatus,
        LlmOperationStatus expectedTerminalStatus)
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        var callbackSequence = 0;
        var convergenceSequence = 0;
        var quarantineSequence = 0;
        IReadOnlyList<LlmOperationStatus> statusesAtQuarantine = [];
        var llm = new RecordingLlmRunFinalizationStore
        {
            ConvergenceObserver = () =>
                convergenceSequence = Interlocked.Increment(ref callbackSequence)
        };
        var workspaces = new CountingWorkspaceManager
        {
            QuarantineObserver = () =>
            {
                statusesAtQuarantine = llm.Statuses;
                quarantineSequence = Interlocked.Increment(ref callbackSequence);
            }
        };
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateManager(
            services,
            store,
            $"{initialStatus.ToString().ToLowerInvariant()}-llm-finalization-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            llmRunFinalizationStore: llm);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            llm.SeedOperation(initialStatus);
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });

            var failed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Contains("ManualRecovery", failed.FailureReason);
            Assert.Equal(expectedTerminalStatus, Assert.Single(llm.Statuses));
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.FinalizationTarget);
            Assert.Contains(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.Succeeded);
            Assert.Contains(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.ManualRecovery);
            Assert.Equal(1, llm.ConvergenceCalls);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(1, workspaces.QuarantineCalls);
            Assert.Equal(expectedTerminalStatus, Assert.Single(statusesAtQuarantine));
            Assert.True(convergenceSequence > 0);
            Assert.True(quarantineSequence > convergenceSequence);
            Assert.Equal("run-finalization-llm-convergence", Assert.Single(workspaces.Quarantines).ReasonCode);
            Assert.Contains(events, item =>
                item.Progress.EventType == "job.manual-recovery-required");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(DeveloperSessionCheckpointState.Prepared, DeveloperSessionCheckpointState.Aborted)]
    [InlineData(DeveloperSessionCheckpointState.Materialized, DeveloperSessionCheckpointState.ManualRecovery)]
    public async Task SuccessfulRunWithUnfinishedDeveloperSession_FailsClosedBeforeWorkspaceQuarantine(
        DeveloperSessionCheckpointState initialState,
        DeveloperSessionCheckpointState expectedTerminalState)
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        var callbackSequence = 0;
        var convergenceSequence = 0;
        var quarantineSequence = 0;
        RunAttemptStatus? targetAtConvergence = null;
        IReadOnlyList<DeveloperSessionCheckpointState> statesAtQuarantine = [];
        var developerSessions = new RecordingDeveloperSessionRunFinalizationStore
        {
            ConvergenceObserver = () =>
            {
                targetAtConvergence = journal.FinalizationTarget;
                convergenceSequence = Interlocked.Increment(ref callbackSequence);
            }
        };
        var workspaces = new CountingWorkspaceManager
        {
            QuarantineObserver = () =>
            {
                statesAtQuarantine = developerSessions.States;
                quarantineSequence = Interlocked.Increment(ref callbackSequence);
            }
        };
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateManager(
            services,
            store,
            $"{initialState.ToString().ToLowerInvariant()}-developer-session-finalization-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            developerSessionRunFinalizationStore: developerSessions);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            developerSessions.SeedSession(initialState);
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });

            var failed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Contains("ManualRecovery", failed.FailureReason);
            Assert.Equal(expectedTerminalState, Assert.Single(developerSessions.States));
            Assert.Equal(RunAttemptStatus.Succeeded, targetAtConvergence);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.FinalizationTarget);
            Assert.Contains(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.Succeeded);
            Assert.Contains(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.ManualRecovery);
            Assert.Equal(1, developerSessions.ConvergenceCalls);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(1, workspaces.QuarantineCalls);
            Assert.Equal(expectedTerminalState, Assert.Single(statesAtQuarantine));
            Assert.True(convergenceSequence > 0);
            Assert.True(quarantineSequence > convergenceSequence);
            Assert.Equal(
                "run-finalization-developer-session-convergence",
                Assert.Single(workspaces.Quarantines).ReasonCode);
            Assert.Contains(events, item =>
                item.Progress.EventType == "job.manual-recovery-required");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(AgentRunStatus.Failed, AgentJobStatus.Failed, RunAttemptStatus.Failed)]
    [InlineData(AgentRunStatus.Cancelled, AgentJobStatus.Cancelled, RunAttemptStatus.Cancelled)]
    public async Task NonSuccessfulRunWithPreparedDeveloperSession_PreservesRequestedTerminalStatus(
        AgentRunStatus runStatus,
        AgentJobStatus expectedJobStatus,
        RunAttemptStatus expectedRunAttemptStatus)
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        RunAttemptStatus? targetAtConvergence = null;
        var developerSessions = new RecordingDeveloperSessionRunFinalizationStore
        {
            ConvergenceObserver = () => targetAtConvergence = journal.FinalizationTarget
        };
        var workspaces = new CountingWorkspaceManager();
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateManager(
            services,
            store,
            $"{runStatus.ToString().ToLowerInvariant()}-prepared-developer-session-finalization-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            developerSessionRunFinalizationStore: developerSessions);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            developerSessions.SeedSession(DeveloperSessionCheckpointState.Prepared);
            orchestrator.Complete(new AgentRunResult
            {
                Status = runStatus,
                FailureReason = $"Injected {runStatus} outcome.",
                CompletedAt = DateTimeOffset.UtcNow
            });

            var completed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == expectedJobStatus,
                TimeSpan.FromSeconds(5));

            Assert.Equal(runStatus, completed.RunStatus);
            Assert.Equal(
                DeveloperSessionCheckpointState.Aborted,
                Assert.Single(developerSessions.States));
            Assert.Equal(expectedRunAttemptStatus, targetAtConvergence);
            Assert.Equal(expectedRunAttemptStatus, journal.Status);
            Assert.Equal(expectedRunAttemptStatus, journal.FinalizationTarget);
            Assert.DoesNotContain(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.ManualRecovery);
            Assert.Equal(1, developerSessions.ConvergenceCalls);
            Assert.Equal(1, workspaces.FinalizationCalls);
            Assert.Equal(0, workspaces.QuarantineCalls);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }
    [Fact]
    public async Task SuccessfulRunWithUnfinishedActionAndLlm_ConvergesBothBeforeWorkspaceQuarantine()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        var llm = new RecordingLlmRunFinalizationStore();
        ActionOperationStatus? actionStatusAtQuarantine = null;
        IReadOnlyList<LlmOperationStatus> llmStatusesAtQuarantine = [];
        var workspaces = new CountingWorkspaceManager
        {
            QuarantineObserver = () =>
            {
                actionStatusAtQuarantine = journal.ActionHandle?.Status;
                llmStatusesAtQuarantine = llm.Statuses;
            }
        };
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateManager(
            services,
            store,
            "unfinished-children-finalization-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            llmRunFinalizationStore: llm);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            journal.SeedActionOperation(ActionOperationStatus.Prepared);
            llm.SeedOperation(LlmOperationStatus.Prepared);
            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });

            var failed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));

            Assert.Contains("ManualRecovery", failed.FailureReason);
            Assert.Equal(ActionOperationStatus.Failed, journal.ActionHandle?.Status);
            Assert.Equal(LlmOperationStatus.Failed, Assert.Single(llm.Statuses));
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.FinalizationTarget);
            Assert.Equal(1, llm.ConvergenceCalls);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(1, workspaces.QuarantineCalls);
            Assert.Equal(ActionOperationStatus.Failed, actionStatusAtQuarantine);
            Assert.Equal(LlmOperationStatus.Failed, Assert.Single(llmStatusesAtQuarantine));
            Assert.Equal("run-finalization-child-convergence", Assert.Single(workspaces.Quarantines).ReasonCode);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableDeveloperReceiptSigningUnavailable_ReleasesLeaseAndResumesSameRunAttempt()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ReceiptSigningUnavailableThenSuccessOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "developer-receipt-signing-recovery-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var scheduled = await WaitForStoredAsync(
                store,
                created.JobId,
                snapshot => snapshot.Job.NextAttemptAt is not null &&
                    snapshot.Events.Any(item =>
                        item.Progress.EventType == "job.developer-receipt-signing-recovery-scheduled"),
                TimeSpan.FromSeconds(3));

            Assert.Equal(AgentJobStatus.Running, scheduled.Job.Status);
            Assert.Equal(AgentRunStatus.Planning, scheduled.Job.RunStatus);
            Assert.NotNull(scheduled.Job.NextAttemptAt);
            Assert.Null(scheduled.Job.CompletedAt);
            Assert.Null(scheduled.Job.Result);
            Assert.Null(scheduled.Job.FailureReason);
            Assert.Null(scheduled.Job.FailureCode);
            Assert.Null(scheduled.Job.RetryAfterSeconds);
            Assert.False(store.HasActiveLease(created.JobId));
            Assert.Equal(RunAttemptStatus.Running, journal.Status);
            Assert.Null(journal.FinalizationTarget);
            Assert.Empty(journal.Transitions);
            Assert.DoesNotContain(scheduled.Events, item =>
                item.Progress.EventType is "job.failed" or "job.manual-recovery-required");
            Assert.Equal(1, orchestrator.CallCount);
            Assert.Equal(1, scheduled.Job.DeveloperReceiptSigningRecoveryCount);
            var scheduledEvent = Assert.Single(scheduled.Events, item =>
                item.Progress.EventType == "job.developer-receipt-signing-recovery-scheduled");
            Assert.Equal(1, scheduledEvent.Progress.Attempt);
            var nextAttemptAt = Assert.IsType<DateTimeOffset>(scheduled.Job.NextAttemptAt);
            Assert.True(nextAttemptAt > DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20));
            await Task.Delay(250);
            Assert.Equal(1, orchestrator.CallCount);

            store.MakeNextAttemptDue(created.JobId);
            var completed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Equal(2, orchestrator.CallCount);
            Assert.Equal(2, orchestrator.ExecutionContexts.Count);
            Assert.Equal(
                orchestrator.ExecutionContexts[0].RunAttemptId,
                orchestrator.ExecutionContexts[1].RunAttemptId);
            Assert.Equal(
                orchestrator.ExecutionContexts[0].RunId,
                orchestrator.ExecutionContexts[1].RunId);
            Assert.Equal(
                orchestrator.ExecutionContexts[0].AttemptNo,
                orchestrator.ExecutionContexts[1].AttemptNo);
            Assert.True(store.HighestFencingToken >= 2);
            Assert.Equal(AgentRunStatus.Succeeded, completed.Result?.Status);
            Assert.Equal(1, completed.DeveloperReceiptSigningRecoveryCount);
            Assert.Null(completed.NextAttemptAt);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
            Assert.Contains(events, item =>
                item.Progress.EventType == "job.developer-receipt-signing-recovery-scheduled");
            Assert.DoesNotContain(events, item =>
                item.Progress.EventType is "job.failed" or "job.manual-recovery-required");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableDeveloperReceiptSigningRecovery_UsesPersistedExponentialBackoff()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ReceiptSigningUnavailableThenSuccessOrchestrator(unavailableCount: 2);
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "developer-receipt-signing-backoff-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            developerReceiptSigningRecoveryInitialBackoffSeconds: 30,
            developerReceiptSigningRecoveryMaxBackoffSeconds: 60,
            developerReceiptSigningRecoveryJitterRatio: 0);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var first = await WaitForStoredAsync(
                store,
                created.JobId,
                snapshot => snapshot.Job.DeveloperReceiptSigningRecoveryCount == 1 &&
                    snapshot.Job.NextAttemptAt is not null,
                TimeSpan.FromSeconds(3));
            var firstNotBefore = Assert.IsType<DateTimeOffset>(first.Job.NextAttemptAt);
            Assert.True(firstNotBefore > DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20));

            store.MakeNextAttemptDue(created.JobId);
            var second = await WaitForStoredAsync(
                store,
                created.JobId,
                snapshot => snapshot.Job.DeveloperReceiptSigningRecoveryCount == 2 &&
                    snapshot.Job.NextAttemptAt is not null,
                TimeSpan.FromSeconds(3));
            var secondNotBefore = Assert.IsType<DateTimeOffset>(second.Job.NextAttemptAt);
            Assert.True(secondNotBefore > DateTimeOffset.UtcNow + TimeSpan.FromSeconds(50));
            Assert.Equal(2, second.Events.Count(item =>
                item.Progress.EventType == "job.developer-receipt-signing-recovery-scheduled"));

            store.MakeNextAttemptDue(created.JobId);
            var completed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));

            Assert.Equal(3, orchestrator.CallCount);
            Assert.Equal(2, completed.DeveloperReceiptSigningRecoveryCount);
            Assert.Null(completed.NextAttemptAt);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableDeveloperReceiptSigningRecovery_ExhaustionFailsClosedExactlyOnce()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ReceiptSigningUnavailableThenSuccessOrchestrator(
            unavailableCount: int.MaxValue);
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "developer-receipt-signing-exhaustion-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            developerReceiptSigningRecoveryInitialBackoffSeconds: 30,
            developerReceiptSigningRecoveryMaxBackoffSeconds: 30,
            developerReceiptSigningRecoveryMaxAttempts: 1,
            developerReceiptSigningRecoveryJitterRatio: 0);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await WaitForStoredAsync(
                store,
                created.JobId,
                snapshot => snapshot.Job.DeveloperReceiptSigningRecoveryCount == 1 &&
                    snapshot.Job.NextAttemptAt is not null,
                TimeSpan.FromSeconds(3));
            store.MakeNextAttemptDue(created.JobId);

            var failed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Equal(2, orchestrator.CallCount);
            Assert.Equal(2, failed.DeveloperReceiptSigningRecoveryCount);
            Assert.Null(failed.NextAttemptAt);
            Assert.Contains("ManualRecovery", failed.FailureReason);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Single(events, item =>
                item.Progress.EventType == "job.developer-receipt-signing-recovery-scheduled");
            var exhausted = Assert.Single(events, item =>
                item.Progress.EventType == "job.developer-receipt-signing-recovery-exhausted");
            Assert.Equal(2, exhausted.Progress.Attempt);
            Assert.Single(events, item =>
                item.Progress.EventType == "job.manual-recovery-required");

            await Task.Delay(1_200);
            Assert.Equal(2, orchestrator.CallCount);
            Assert.Equal(2, store.RunClaimCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableSourceLeaseLoss_ReleasesJobLeaseAndResumesSameRunAttempt()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new LeaseLossThenSuccessOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "source-lease-recovery-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker());
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var completed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Equal(2, orchestrator.CallCount);
            Assert.Equal(2, orchestrator.ExecutionContexts.Count);
            Assert.Equal(
                orchestrator.ExecutionContexts[0].RunAttemptId,
                orchestrator.ExecutionContexts[1].RunAttemptId);
            Assert.Equal(orchestrator.ExecutionContexts[0].RunId, orchestrator.ExecutionContexts[1].RunId);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
            Assert.True(store.HighestFencingToken >= 2);
            Assert.Contains(events, item =>
                item.Progress.EventType == "job.source-lease-recovery-scheduled");
            Assert.DoesNotContain(events, item =>
                item.Progress.EventType == "job.manual-recovery-required");
            Assert.Equal(AgentRunStatus.Succeeded, completed.Result?.Status);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableSourceLeaseRecovery_PersistsNotBeforeAndDoesNotReplayEarly()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new LeaseLossThenSuccessOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "source-retry-delay-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker(),
            sourceLeaseRecoveryInitialBackoffSeconds: 2,
            sourceLeaseRecoveryMaxBackoffSeconds: 2);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var scheduled = await WaitForStoredAsync(
                store,
                created.JobId,
                snapshot => snapshot.Job.SourceLeaseRecoveryCount == 1 &&
                    snapshot.Job.NextAttemptAt is not null,
                TimeSpan.FromSeconds(3));
            var notBefore = Assert.IsType<DateTimeOffset>(scheduled.Job.NextAttemptAt);

            Assert.Equal(1, orchestrator.CallCount);
            Assert.False(store.HasActiveLease(created.JobId));
            Assert.True(notBefore > DateTimeOffset.UtcNow);
            await Task.Delay(500);
            Assert.True(DateTimeOffset.UtcNow < notBefore);
            Assert.Equal(1, orchestrator.CallCount);

            var completed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));
            Assert.Equal(2, orchestrator.CallCount);
            Assert.Equal(1, completed.SourceLeaseRecoveryCount);
            Assert.Null(completed.NextAttemptAt);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableSourceLeaseRecovery_UsesIncreasingPersistedBackoff()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new LeaseLossThenSuccessOrchestrator(leaseLossCount: 2);
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "source-retry-progression-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker(),
            sourceLeaseRecoveryInitialBackoffSeconds: 1,
            sourceLeaseRecoveryMaxBackoffSeconds: 2);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var first = await WaitForStoredAsync(
                store,
                created.JobId,
                snapshot => snapshot.Job.SourceLeaseRecoveryCount == 1 &&
                    snapshot.Job.NextAttemptAt is not null,
                TimeSpan.FromSeconds(3));
            var firstNotBefore = Assert.IsType<DateTimeOffset>(first.Job.NextAttemptAt);
            var second = await WaitForStoredAsync(
                store,
                created.JobId,
                snapshot => snapshot.Job.SourceLeaseRecoveryCount == 2 &&
                    snapshot.Job.NextAttemptAt is not null,
                TimeSpan.FromSeconds(4));
            var secondNotBefore = Assert.IsType<DateTimeOffset>(second.Job.NextAttemptAt);

            Assert.Equal(2, orchestrator.CallCount);
            Assert.True(secondNotBefore >= firstNotBefore + TimeSpan.FromSeconds(1));
            Assert.True(secondNotBefore > DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1));
            await Task.Delay(500);
            Assert.Equal(2, orchestrator.CallCount);

            await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);
            Assert.Equal(3, orchestrator.CallCount);
            Assert.Equal(
                [1, 2],
                events
                    .Where(item => item.Progress.EventType == "job.source-lease-recovery-scheduled")
                    .Select(item => item.Progress.Attempt)
                    .ToArray());
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableSourceLeaseRecovery_NewWorkerHonorsPersistedScheduleBeforeTakeover()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new LeaseLossThenSuccessOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        await using var services1 = CreateServices(orchestrator);
        await using var services2 = CreateServices(orchestrator);
        using var manager1 = CreateManager(
            services1,
            store,
            "source-restart-node-a",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker(),
            sourceLeaseRecoveryInitialBackoffSeconds: 2,
            sourceLeaseRecoveryMaxBackoffSeconds: 2);
        using var manager2 = CreateManager(
            services2,
            store,
            "source-restart-node-b",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker(),
            sourceLeaseRecoveryInitialBackoffSeconds: 2,
            sourceLeaseRecoveryMaxBackoffSeconds: 2);

        await manager1.StartAsync(CancellationToken.None);
        var created = await manager1.CreateAsync(CreateRequest(), null, CancellationToken.None);
        var scheduled = await WaitForStoredAsync(
            store,
            created.JobId,
            snapshot => snapshot.Job.NextAttemptAt is not null,
            TimeSpan.FromSeconds(3));
        var notBefore = Assert.IsType<DateTimeOffset>(scheduled.Job.NextAttemptAt);
        await manager1.StopAsync(CancellationToken.None);

        await manager2.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(500);
            Assert.True(DateTimeOffset.UtcNow < notBefore);
            Assert.Equal(1, orchestrator.CallCount);

            var completed = await WaitForAsync(
                manager2,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));
            Assert.Equal(2, orchestrator.CallCount);
            Assert.Null(completed.NextAttemptAt);
            Assert.True(store.HighestFencingToken >= 2);
            Assert.Equal(
                orchestrator.ExecutionContexts[0].RunAttemptId,
                orchestrator.ExecutionContexts[1].RunAttemptId);
        }
        finally
        {
            await manager2.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableSourceLeaseRecovery_ExhaustionFailsClosedExactlyOnce()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new LeaseLossThenSuccessOrchestrator(leaseLossCount: int.MaxValue);
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "source-retry-exhaustion-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker(),
            sourceLeaseRecoveryInitialBackoffSeconds: 1,
            sourceLeaseRecoveryMaxBackoffSeconds: 1,
            sourceLeaseRecoveryMaxAttempts: 1);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var failed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Equal(2, orchestrator.CallCount);
            Assert.Equal(2, failed.SourceLeaseRecoveryCount);
            Assert.Null(failed.NextAttemptAt);
            Assert.Contains("ManualRecovery", failed.FailureReason);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Single(events, item =>
                item.Progress.EventType == "job.source-lease-recovery-scheduled");
            Assert.Single(events, item =>
                item.Progress.EventType == "job.source-lease-recovery-exhausted");
            Assert.Single(events, item =>
                item.Progress.EventType == "job.manual-recovery-required");

            await Task.Delay(1_200);
            Assert.Equal(2, orchestrator.CallCount);
            Assert.Equal(2, store.RunClaimCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExhaustedSourceRecovery_FinalizationLeaseLossDoesNotFaultWorkerOrReplayOrchestrator()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new LeaseLossThenSuccessOrchestrator(leaseLossCount: int.MaxValue);
        var journal = new RecordingApprovalJournalRepository();
        var workspaces = new CountingWorkspaceManager
        {
            QuarantineFailureFactory = call => call <= 2
                ? new ProjectLockLeaseLostException("Injected quarantine source lease loss.")
                : null
        };
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateManager(
            services,
            store,
            "source-exhaustion-finalization-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker(),
            sourceLeaseRecoveryInitialBackoffSeconds: 1,
            sourceLeaseRecoveryMaxBackoffSeconds: 1,
            sourceLeaseRecoveryMaxAttempts: 0);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var pending = await WaitForStoredAsync(
                store,
                created.JobId,
                snapshot => snapshot.Events.Any(item =>
                    item.Progress.EventType == "job.run-finalization-recovery-scheduled"),
                TimeSpan.FromSeconds(3));

            Assert.Equal(AgentJobStatus.Running, pending.Job.Status);
            Assert.Equal(AgentRunStatus.Integrating, pending.Job.RunStatus);
            Assert.Equal(1, orchestrator.CallCount);
            Assert.Equal(2, workspaces.QuarantineCalls);
            Assert.Equal(1, store.RunClaimCount);
            await Task.Delay(300);
            Assert.Equal(1, store.RunClaimCount);
            Assert.Equal(1, orchestrator.CallCount);

            store.ExpireLease(created.JobId);
            var failed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Equal(1, orchestrator.CallCount);
            Assert.Equal(3, workspaces.QuarantineCalls);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Contains("ManualRecovery", failed.FailureReason);
            Assert.Null(failed.NextAttemptAt);
            Assert.Contains(events, item =>
                item.Progress.EventType == "job.source-lease-recovery-exhausted");
            Assert.Contains(events, item =>
                item.Progress.EventType == "job.run-finalization-recovery-scheduled");
            Assert.Single(events, item =>
                item.Progress.EventType == "job.manual-recovery-required");
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableSourceLeaseRecovery_PreservesPersistedCancellationAcrossTakeover()
    {
        var store = new InMemoryDurableLeaseStore();
        store.LimitRunClaims(1);
        var orchestrator = new LeaseLossThenCancellationProbeOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "source-cancellation-takeover-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker(),
            sourceLeaseRecoveryInitialBackoffSeconds: 2,
            sourceLeaseRecoveryMaxBackoffSeconds: 2);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var scheduled = await WaitForStoredAsync(
                store,
                created.JobId,
                snapshot => orchestrator.CallCount == 1 &&
                    snapshot.Job.Status == AgentJobStatus.Running &&
                    snapshot.Job.RunStatus == AgentRunStatus.Integrating &&
                    snapshot.Job.NextAttemptAt is not null,
                TimeSpan.FromSeconds(5));
            var notBefore = Assert.IsType<DateTimeOffset>(scheduled.Job.NextAttemptAt);

            var cancellation = await manager.CancelAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(cancellation);
            Assert.True(cancellation.CancellationRequested);

            store.ResumeRunClaims();
            await orchestrator.RecoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.True(DateTimeOffset.UtcNow < notBefore);
            orchestrator.AllowRecoveryToComplete.TrySetResult();

            var completed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Cancelled,
                TimeSpan.FromSeconds(5));
            var persisted = await store.LoadJobAsync(created.JobId, CancellationToken.None);

            Assert.Equal(2, orchestrator.CallCount);
            Assert.True(orchestrator.RecoveryContext?.DeferCancellationUntilSourceIntegration);
            Assert.True(orchestrator.SourceIntegrationCancellationRequested);
            Assert.False(orchestrator.OrchestrationCancellationRequested);
            Assert.True(completed.CancellationRequested);
            Assert.True(persisted?.Job.CancellationRequested);
            Assert.Equal(RunAttemptStatus.Cancelled, journal.Status);
        }
        finally
        {
            orchestrator.AllowRecoveryToComplete.TrySetResult();
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableSourceLeaseRecovery_CancellationDuringReplayIsDeferredToSourceSettlement()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new LeaseLossThenCancellationProbeOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "source-cancellation-replay-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker());
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.RecoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var cancellation = await manager.CancelAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(cancellation);
            Assert.True(cancellation.CancellationRequested);
            orchestrator.AllowRecoveryToComplete.TrySetResult();

            var completed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Cancelled,
                TimeSpan.FromSeconds(5));

            Assert.Equal(2, orchestrator.CallCount);
            Assert.True(orchestrator.RecoveryContext?.DeferCancellationUntilSourceIntegration);
            Assert.True(orchestrator.SourceIntegrationCancellationRequested);
            Assert.False(orchestrator.OrchestrationCancellationRequested);
            Assert.True(completed.CancellationRequested);
            Assert.Equal(RunAttemptStatus.Cancelled, journal.Status);
        }
        finally
        {
            orchestrator.AllowRecoveryToComplete.TrySetResult();
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SourceLeaseLoss_WithoutDurableSourceJournal_FailsClosedToManualRecovery()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new LeaseLossThenSuccessOrchestrator();
        var journal = new RecordingApprovalJournalRepository();
        var workspaces = new CountingWorkspaceManager();
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateManager(
            services,
            store,
            "source-lease-fail-closed-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var failed = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));
            var events = await manager.GetEventsAsync(created.JobId, 0, CancellationToken.None);

            Assert.Equal(1, orchestrator.CallCount);
            Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
            Assert.Contains("ManualRecovery", failed.FailureReason);
            Assert.Contains(events, item =>
                item.Progress.EventType == "job.manual-recovery-required");
            Assert.DoesNotContain(events, item =>
                item.Progress.EventType == "job.source-lease-recovery-scheduled");
            Assert.Equal(1, workspaces.QuarantineCalls);
            Assert.Equal("run-finalization-manual-recovery", Assert.Single(workspaces.Quarantines).ReasonCode);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }
    [Fact]
    public async Task FencedOutWorker_RefreshesTerminalWinnerSnapshotInsteadOfServingStaleRunningState()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new ControllableOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, "fenced-node");
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var winner = store.ForceTakeover(created.JobId, "winner-node", TimeSpan.FromSeconds(10));
            winner.Snapshot.Job.Status = AgentJobStatus.Succeeded;
            winner.Snapshot.Job.RunStatus = AgentRunStatus.Succeeded;
            winner.Snapshot.Job.CompletedAt = DateTimeOffset.UtcNow;
            winner.Snapshot.Job.CurrentMessage = "winner completed";
            winner.Snapshot.Job.LastEventSequence++;
            Assert.True(await store.SaveLeasedAsync(
                winner.Snapshot,
                winner.LeaseOwner,
                winner.FencingToken,
                releaseLease: true,
                CancellationToken.None));

            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });

            var completed = await WaitForAsync(manager, created.JobId,
                job => job.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));

            Assert.Equal("winner completed", completed.CurrentMessage);
            Assert.True(store.FailedSaveLeasedCalls >= 1);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }
    [Fact]
    public async Task LocalTerminalProjection_IsHiddenUntilFencedPersistenceCommits()
    {
        var store = new InMemoryDurableLeaseStore();
        store.BlockNextTerminalLeasedSave();
        var orchestrator = new ControllableOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, "terminal-commit-visibility-node");
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await store.TerminalSaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var duringCommit = await manager.GetAsync(created.JobId, CancellationToken.None);

            Assert.NotNull(duringCommit);
            Assert.Equal(AgentJobStatus.Running, duringCommit.Status);
            Assert.False(duringCommit.IsTerminal);

            store.ReleaseBlockedTerminalSave();
            var completed = await WaitForAsync(
                manager,
                created.JobId,
                job => job.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));

            Assert.True(completed.IsTerminal);
            Assert.Equal(0, store.FailedSaveLeasedCalls);
        }
        finally
        {
            store.ReleaseBlockedTerminalSave();
            await manager.StopAsync(CancellationToken.None);
        }
    }


    [Fact]
    public async Task IdempotentReplay_HidesLocalTerminalProjectionUntilFencedPersistenceCommits()
    {
        var store = new InMemoryDurableLeaseStore();
        store.BlockNextTerminalLeasedSave();
        var orchestrator = new ControllableOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, "terminal-replay-visibility-node");
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var request = CreateRequest();
            const string idempotencyKey = "terminal-replay-visibility";
            var created = await manager.CreateAsync(
                request,
                parentJobId: null,
                idempotencyKey,
                CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

            orchestrator.Complete(new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
            await store.TerminalSaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var replay = await manager.CreateAsync(
                request,
                parentJobId: null,
                idempotencyKey,
                CancellationToken.None);

            Assert.True(replay.Replayed);
            Assert.Equal(created.Job.JobId, replay.Job.JobId);
            Assert.Equal(AgentJobStatus.Running, replay.Job.Status);
            Assert.False(replay.Job.IsTerminal);

            store.ReleaseBlockedTerminalSave();
            var completed = await WaitForAsync(
                manager,
                created.Job.JobId,
                job => job.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));

            Assert.True(completed.IsTerminal);
            Assert.Equal(0, store.FailedSaveLeasedCalls);
        }
        finally
        {
            store.ReleaseBlockedTerminalSave();
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RetryIdempotency_DurableConcurrentManagers_CreateOneChildAndReplayIt()
    {
        var store = new InMemoryDurableLeaseStore();
        var parent = CreateTerminalRetryParent();
        await store.SaveAsync(new AgentJobSnapshot(parent, []), CancellationToken.None);
        await using var services1 = CreateServices(new CountingOrchestrator());
        await using var services2 = CreateServices(new CountingOrchestrator());
        using var manager1 = CreateManager(services1, store, "retry-idempotency-node-a", role: AgentHostRole.Api);
        using var manager2 = CreateManager(services2, store, "retry-idempotency-node-b", role: AgentHostRole.Api);

        const string idempotencyKey = "durable-concurrent-retry";
        var results = await Task.WhenAll(
            manager1.RetryAsync(parent.JobId, idempotencyKey, CancellationToken.None),
            manager2.RetryAsync(parent.JobId, idempotencyKey, CancellationToken.None));
        var submissions = results.Select(Assert.IsType<AgentJobSubmissionResult>).ToArray();

        Assert.Single(submissions.Select(result => result.Job.JobId).Distinct());
        Assert.Equal([false, true], submissions.Select(result => result.Replayed).Order().ToArray());
        Assert.All(submissions, result =>
        {
            Assert.Equal(parent.JobId, result.Job.ParentJobId);
            Assert.Equal(2, result.Job.Attempt);
        });
        Assert.Equal(1, store.SubmissionIdempotencyLedgerCount);
        Assert.Equal(2, (await store.LoadAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task RetryIdempotency_DurableSameKeyForDifferentParents_ConflictsAtomically()
    {
        var store = new InMemoryDurableLeaseStore();
        var request = CreateRequest();
        var firstParent = CreateTerminalRetryParent(request);
        var secondParent = CreateTerminalRetryParent(request);
        await store.SaveAsync(new AgentJobSnapshot(firstParent, []), CancellationToken.None);
        await store.SaveAsync(new AgentJobSnapshot(secondParent, []), CancellationToken.None);
        await using var services1 = CreateServices(new CountingOrchestrator());
        await using var services2 = CreateServices(new CountingOrchestrator());
        using var manager1 = CreateManager(services1, store, "retry-conflict-node-a", role: AgentHostRole.Api);
        using var manager2 = CreateManager(services2, store, "retry-conflict-node-b", role: AgentHostRole.Api);

        const string idempotencyKey = "durable-retry-parent-binding";
        var accepted = await manager1.RetryAsync(firstParent.JobId, idempotencyKey, CancellationToken.None);
        await Assert.ThrowsAsync<AgentJobIdempotencyConflictException>(() =>
            manager2.RetryAsync(secondParent.JobId, idempotencyKey, CancellationToken.None));

        Assert.NotNull(accepted);
        Assert.False(accepted.Replayed);
        Assert.Equal(firstParent.JobId, accepted.Job.ParentJobId);
        Assert.Equal(2, accepted.Job.Attempt);
        Assert.Equal(1, store.SubmissionIdempotencyLedgerCount);
        Assert.Equal(3, (await store.LoadAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task RetryIdempotency_DurableStoreFailure_DoesNotLeaveReplayLedgerOrChildCache()
    {
        var store = new InMemoryDurableLeaseStore();
        var parent = CreateTerminalRetryParent();
        await store.SaveAsync(new AgentJobSnapshot(parent, []), CancellationToken.None);
        store.FailNextCreate();
        await using var services = CreateServices(new CountingOrchestrator());
        using var manager = CreateManager(services, store, "retry-store-failure-node", role: AgentHostRole.Api);

        const string idempotencyKey = "durable-retry-store-failure";
        await Assert.ThrowsAsync<IOException>(() =>
            manager.RetryAsync(parent.JobId, idempotencyKey, CancellationToken.None));

        Assert.Equal(0, store.SubmissionIdempotencyLedgerCount);
        Assert.Single(await store.LoadAsync(CancellationToken.None));

        var accepted = await manager.RetryAsync(parent.JobId, idempotencyKey, CancellationToken.None);

        Assert.NotNull(accepted);
        Assert.False(accepted.Replayed);
        Assert.Equal(parent.JobId, accepted.Job.ParentJobId);
        Assert.Equal(2, accepted.Job.Attempt);
        Assert.Equal(1, store.SubmissionIdempotencyLedgerCount);
        Assert.Equal(2, (await store.LoadAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task RetryIdempotency_AdmissionFailure_DoesNotCreateReplayLedgerOrChild()
    {
        var store = new InMemoryDurableLeaseStore();
        var parent = CreateTerminalRetryParent();
        await store.SaveAsync(new AgentJobSnapshot(parent, []), CancellationToken.None);
        var gate = new MutableSubmissionAdmissionGate(AgentSubmissionAdmissionOutcome.Frozen);
        await using var services = CreateServices(new CountingOrchestrator());
        using var manager = CreateManager(
            services,
            store,
            "retry-admission-failure-node",
            role: AgentHostRole.Api,
            submissionAdmissionGate: gate);

        const string idempotencyKey = "durable-retry-admission-failure";
        await Assert.ThrowsAsync<AgentJobSubmissionUnavailableException>(() =>
            manager.RetryAsync(parent.JobId, idempotencyKey, CancellationToken.None));

        Assert.Equal(0, store.SubmissionIdempotencyLedgerCount);
        Assert.Single(await store.LoadAsync(CancellationToken.None));

        gate.Outcome = AgentSubmissionAdmissionOutcome.Open;
        var accepted = await manager.RetryAsync(parent.JobId, idempotencyKey, CancellationToken.None);

        Assert.NotNull(accepted);
        Assert.False(accepted.Replayed);
        Assert.Equal(1, store.SubmissionIdempotencyLedgerCount);
        Assert.Equal(2, (await store.LoadAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task ExpiredLease_IsReclaimedAndOldFencingTokenCannotWrite()
    {
        var store = new InMemoryDurableLeaseStore();
        var job = new AgentRunJob { Request = CreateRequest() };
        Assert.True(await store.TryCreateAsync(new AgentJobSnapshot(job, []), 10, CancellationToken.None));

        var first = await store.TryClaimNextAsync("worker-one", TimeSpan.FromMilliseconds(40), CancellationToken.None);
        Assert.NotNull(first);
        await Task.Delay(80);
        var second = await store.TryClaimNextAsync("worker-two", TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.NotNull(second);

        Assert.True(second!.FencingToken > first!.FencingToken);
        first.Snapshot.Job.Status = AgentJobStatus.Succeeded;
        second.Snapshot.Job.Status = AgentJobStatus.Succeeded;
        Assert.False(await store.SaveLeasedAsync(first.Snapshot, first.LeaseOwner, first.FencingToken, true, CancellationToken.None));
        Assert.True(await store.SaveLeasedAsync(second.Snapshot, second.LeaseOwner, second.FencingToken, true, CancellationToken.None));
    }

    [Fact]
    public async Task TerminalCancellationReplay_BypassesLocalTerminalCacheAndReloadsAuthoritativeSnapshot()
    {
        var store = new InMemoryDurableLeaseStore();
        var completedAt = DateTimeOffset.UtcNow.AddMilliseconds(-10);
        var job = new AgentRunJob
        {
            Request = CreateRequest(),
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            CurrentMessage = "cached terminal snapshot",
            Result = new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = completedAt
            },
            CompletedAt = completedAt,
            LastEventSequence = 1
        };
        var terminalEvent = new AgentJobEvent
        {
            JobId = job.JobId,
            Sequence = 1,
            Progress = new AgentRunProgress
            {
                Status = AgentRunStatus.Succeeded,
                EventType = "job.completed",
                Message = job.CurrentMessage,
                Timestamp = DateTimeOffset.UtcNow
            }
        };
        await store.SaveAsync(new AgentJobSnapshot(job, [terminalEvent]), CancellationToken.None);
        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "terminal-cancellation-replay-node",
            role: AgentHostRole.Api);

        var cached = await manager.GetAsync(job.JobId, CancellationToken.None);
        Assert.Equal("cached terminal snapshot", cached?.CurrentMessage);

        job.CurrentMessage = "authoritative terminal snapshot";
        terminalEvent.Progress.Message = job.CurrentMessage;
        await store.SaveAsync(new AgentJobSnapshot(job, [terminalEvent]), CancellationToken.None);

        var replay = await manager.CancelAsync(job.JobId, CancellationToken.None);

        Assert.NotNull(replay);
        Assert.Equal(AgentJobStatus.Succeeded, replay.Status);
        Assert.Equal("authoritative terminal snapshot", replay.CurrentMessage);
        Assert.Equal(
            "authoritative terminal snapshot",
            (await manager.GetAsync(job.JobId, CancellationToken.None))?.CurrentMessage);
        Assert.False(replay.CancellationRequested);
    }

    [Fact]
    public async Task KeyedCancellation_UsesCanonicalDigestsAndReplaysExactly()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "keyed-cancellation-node",
            role: AgentHostRole.Api);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            const string idempotencyKey = "cancel-key-生产";

            var accepted = await manager.CancelAsync(
                created.JobId,
                idempotencyKey,
                CancellationToken.None);
            var replay = await manager.CancelAsync(
                created.JobId,
                idempotencyKey,
                CancellationToken.None);

            Assert.Equal(AgentJobCancellationDisposition.Accepted, accepted.Disposition);
            Assert.False(accepted.Replayed);
            Assert.True(accepted.Job?.CancellationRequested);
            Assert.Equal(AgentJobCancellationDisposition.ExactReplay, replay.Disposition);
            Assert.True(replay.Replayed);
            Assert.True(replay.Job?.CancellationRequested);
            Assert.Equal(1, store.CancellationIdempotencyLedgerCount);
            Assert.Equal(2, store.CancellationRequestCalls);

            var captures = store.CancellationIdempotencyRequests;
            Assert.Equal(2, captures.Count);
            Assert.All(captures, capture => Assert.Equal(created.JobId, capture.JobId));
            Assert.All(captures, capture => Assert.Equal(created.Request.ResourceOwner, capture.Owner));
            Assert.All(captures, capture => Assert.Matches("^[0-9a-f]{64}$", capture.Request.KeyHash));
            Assert.All(captures, capture => Assert.Matches("^[0-9a-f]{64}$", capture.Request.RequestHash));
            Assert.All(captures, capture => Assert.Equal(captures[0].Request, capture.Request));

            var owner = created.Request.ResourceOwner;
            var expectedKeyHash = Digest(System.Text.Encoding.UTF8.GetBytes(
                "agent-api-idempotency-key/v2\n" +
                owner.TenantIdSha256 + "\n" +
                owner.PrincipalIdSha256 + "\n" +
                idempotencyKey));
            var expectedRequestHash = Digest(JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    schemaVersion = 1,
                    jobId = created.JobId,
                    reasonCode = "job.cancellation-requested",
                    actor = "system"
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert.Equal(expectedKeyHash, captures[0].Request.KeyHash);
            Assert.Equal(expectedRequestHash, captures[0].Request.RequestHash);
            Assert.DoesNotContain(
                idempotencyKey,
                JsonSerializer.Serialize(captures),
                StringComparison.Ordinal);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }

        static string Digest(byte[] value) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(value)).ToLowerInvariant();
    }

    [Fact]
    public async Task KeyedCancellation_SameKeyDifferentJobFailsWithoutMutatingSecondJob()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "keyed-cancellation-conflict-node",
            role: AgentHostRole.Api);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var first = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var second = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            const string idempotencyKey = "shared-cancellation-key";
            Assert.Equal(
                AgentJobCancellationDisposition.Accepted,
                (await manager.CancelAsync(first.JobId, idempotencyKey, CancellationToken.None)).Disposition);

            var conflict = await Assert.ThrowsAsync<AgentJobCancellationIdempotencyConflictException>(() =>
                manager.CancelAsync(second.JobId, idempotencyKey, CancellationToken.None));

            Assert.Equal(second.JobId, conflict.JobId);
            Assert.Equal(1, store.CancellationIdempotencyLedgerCount);
            Assert.False((await manager.GetAsync(second.JobId, CancellationToken.None))?.CancellationRequested);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task KeyedCancellation_CrossOwnerIsDurableNotFoundAndDoesNotMutateRealOwnerJob()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "keyed-cancellation-cross-owner-node",
            role: AgentHostRole.Api);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            var realOwner = created.Request.ResourceOwner;
            var crossOwner = new AgentResourceOwner(realOwner.TenantIdSha256, new string('c', 64));

            var first = await manager.CancelAsync(
                created.JobId,
                "cross-owner-key",
                crossOwner,
                CancellationToken.None);
            var replay = await manager.CancelAsync(
                created.JobId,
                "cross-owner-key",
                crossOwner,
                CancellationToken.None);

            Assert.Null(first.Job);
            Assert.Equal(AgentJobCancellationDisposition.NotFound, first.Disposition);
            Assert.Null(replay.Job);
            Assert.Equal(AgentJobCancellationDisposition.ExactReplay, replay.Disposition);
            Assert.True(replay.Replayed);
            Assert.Equal(1, store.CancellationIdempotencyLedgerCount);
            Assert.Equal(2, store.CancellationRequestCalls);
            Assert.All(store.CancellationIdempotencyRequests, capture =>
            {
                Assert.Equal(created.JobId, capture.JobId);
                Assert.Equal(crossOwner, capture.Owner);
            });
            var persisted = Assert.IsType<AgentRunJob>(
                await manager.GetAsync(created.JobId, realOwner, CancellationToken.None));
            Assert.False(persisted.CancellationRequested);
            Assert.Equal(AgentJobStatus.Queued, persisted.Status);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task KeyedCancellation_NotFoundIsDurableAndReplaysExactly()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "keyed-cancellation-not-found-node",
            role: AgentHostRole.Api);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var jobId = Guid.NewGuid();
            var first = await manager.CancelAsync(jobId, "not-found-key", CancellationToken.None);
            var replay = await manager.CancelAsync(jobId, "not-found-key", CancellationToken.None);

            Assert.Null(first.Job);
            Assert.Equal(AgentJobCancellationDisposition.NotFound, first.Disposition);
            Assert.Null(replay.Job);
            Assert.Equal(AgentJobCancellationDisposition.ExactReplay, replay.Disposition);
            Assert.True(replay.Replayed);
            Assert.Equal(1, store.CancellationIdempotencyLedgerCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task KeyedCancellation_UnsupportedDurableStoreFailsBeforeMutation()
    {
        var store = new InMemoryDurableLeaseStore
        {
            SupportsDurableCancellationIdempotency = false
        };
        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "keyed-cancellation-unsupported-node",
            role: AgentHostRole.Api);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);

            await Assert.ThrowsAsync<AgentJobCancellationIdempotencyUnavailableException>(() =>
                manager.CancelAsync(created.JobId, "unsupported-key", CancellationToken.None));

            Assert.Equal(0, store.CancellationRequestCalls);
            Assert.Equal(0, store.CancellationIdempotencyLedgerCount);
            Assert.False((await manager.GetAsync(created.JobId, CancellationToken.None))?.CancellationRequested);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableCancellationRequestFailure_DoesNotLeakOptimisticCancellationIntoCache()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            "cancellation-failure-node",
            role: AgentHostRole.Api);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            Assert.False(created.CancellationRequested);
            Assert.False((await manager.GetAsync(created.JobId, CancellationToken.None))?.CancellationRequested);

            store.FailNextCancellationRequest();

            await Assert.ThrowsAsync<IOException>(() =>
                manager.CancelAsync(created.JobId, CancellationToken.None));

            Assert.False((await manager.GetAsync(created.JobId, CancellationToken.None))?.CancellationRequested);
            var durable = await store.LoadJobAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(durable);
            Assert.False(durable.Job.CancellationRequested);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(AgentJobStatus.ApprovalIntegrating)]
    [InlineData(AgentJobStatus.Rejecting)]
    public async Task CancelAsync_ActiveDecisionPropagatesConflictWithoutMutatingCachedOrDurableState(
        AgentJobStatus decisionStatus)
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var job = CreateAwaitingApprovalJob();
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(
            services,
            store,
            $"active-decision-cancellation-{decisionStatus}",
            role: AgentHostRole.Api);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var active = decisionStatus switch
            {
                AgentJobStatus.ApprovalIntegrating => await manager.ApproveAsync(
                    job.JobId,
                    ApprovalIntegrationMode.CherryPick,
                    CancellationToken.None),
                AgentJobStatus.Rejecting => await manager.RejectAsync(job.JobId, CancellationToken.None),
                _ => throw new ArgumentOutOfRangeException(nameof(decisionStatus), decisionStatus, null)
            };
            Assert.NotNull(active);
            Assert.Equal(decisionStatus, active.Status);
            Assert.Equal(AgentRunStatus.Integrating, active.RunStatus);
            Assert.False(active.CancellationRequested);
            Assert.NotNull(active.Result?.Approval?.DecisionOperationId);
            var activeMessage = active.CurrentMessage;

            var exception = await Assert.ThrowsAsync<AgentJobCancellationConflictException>(() =>
                manager.CancelAsync(job.JobId, "active-decision-cancellation-key", CancellationToken.None));

            Assert.Equal(job.JobId, exception.JobId);
            var durable = Assert.IsType<AgentJobSnapshot>(
                await store.LoadJobAsync(job.JobId, CancellationToken.None));
            Assert.Equal(decisionStatus, durable.Job.Status);
            Assert.Equal(AgentRunStatus.Integrating, durable.Job.RunStatus);
            Assert.False(durable.Job.CancellationRequested);
            Assert.Equal(activeMessage, durable.Job.CurrentMessage);
            Assert.False(store.HasActiveLease(job.JobId));

            var cached = Assert.IsType<AgentRunJob>(
                await manager.GetAsync(job.JobId, CancellationToken.None));
            Assert.Equal(decisionStatus, cached.Status);
            Assert.Equal(AgentRunStatus.Integrating, cached.RunStatus);
            Assert.False(cached.CancellationRequested);
            Assert.Equal(activeMessage, cached.CurrentMessage);
            Assert.Equal(0, store.CancellationIdempotencyLedgerCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CancellationConflict_ForceReloadsDurableTerminalSnapshotAndInvalidatesStaleLease()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new BlockingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, "cancellation-conflict-node");
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var running = await WaitForAsync(
                manager,
                created.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Running,
                TimeSpan.FromSeconds(3));
            Assert.False(running.CancellationRequested);
            Assert.True(store.HasActiveLease(created.JobId));

            store.CompleteBeforeNextCancellationRequest();

            var cancellation = await manager.CancelAsync(created.JobId, CancellationToken.None);

            Assert.NotNull(cancellation);
            Assert.Equal(AgentJobStatus.Succeeded, cancellation.Status);
            Assert.Equal(AgentRunStatus.Succeeded, cancellation.RunStatus);
            Assert.False(cancellation.CancellationRequested);
            var cached = await manager.GetAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(cached);
            Assert.Equal(AgentJobStatus.Succeeded, cached.Status);
            Assert.False(cached.CancellationRequested);
            Assert.False(store.HasActiveLease(created.JobId));
            await orchestrator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RemoteCancellation_IsObservedByLeaseHeartbeat()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new BlockingOrchestrator();
        await using var submitServices = new ServiceCollection().BuildServiceProvider();
        await using var workerServices = CreateServices(orchestrator);
        using var submitManager = CreateManager(submitServices, store, "submit-node", heartbeatSeconds: 1);
        using var workerManager = CreateManager(workerServices, store, "worker-node", heartbeatSeconds: 1);

        var created = await submitManager.CreateAsync(CreateRequest(), null, CancellationToken.None);
        await workerManager.StartAsync(CancellationToken.None);
        try
        {
            await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var cancellation = await submitManager.CancelAsync(created.JobId, CancellationToken.None);
            Assert.True(cancellation?.CancellationRequested);

            var completed = await WaitForAsync(submitManager, created.JobId,
                job => job.Status == AgentJobStatus.Cancelled,
                TimeSpan.FromSeconds(5));
            Assert.Equal(AgentRunStatus.Cancelled, completed.RunStatus);
            Assert.Equal(1, orchestrator.CallCount);
        }
        finally
        {
            await workerManager.StopAsync(CancellationToken.None);
        }
    }


    [Fact]
    public async Task ManagerSnapshotClone_PreservesCommandWaitStateWithoutAliasing()
    {
        var store = new InMemoryDurableLeaseStore();
        var job = CreateAwaitingApprovalJob();
        job.WaitState = new AgentJobWaitState { Kind = AgentJobWaitKind.CommandExecution };
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        var orchestrator = new CountingOrchestrator();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateManager(services, store, "wait-state-clone-node", role: AgentHostRole.Api);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var first = await manager.GetAsync(job.JobId, CancellationToken.None);
            Assert.Equal(AgentJobWaitKind.CommandExecution, first?.WaitState?.Kind);

            first!.WaitState!.Kind = AgentJobWaitKind.SourceIntegration;

            var second = await manager.GetAsync(job.JobId, CancellationToken.None);
            Assert.Equal(AgentJobWaitKind.CommandExecution, second?.WaitState?.Kind);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ApiOnly_SubmitsDecisionIntent_AndWorkerExecutesSideEffects()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var job = CreateAwaitingApprovalJob();
        Assert.Null(job.WaitState);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var apiServices = CreateServices(orchestrator, git, workspaces);
        await using var workerServices = CreateServices(orchestrator, git, workspaces);
        using var api = CreateManager(apiServices, store, "api-node", role: AgentHostRole.Api);
        using var worker = CreateManager(workerServices, store, "worker-node", role: AgentHostRole.Worker);
        await api.StartAsync(CancellationToken.None);
        try
        {
            var accepted = await api.ApproveAsync(
                job.JobId,
                ApprovalIntegrationMode.CherryPick,
                CancellationToken.None);

            Assert.NotNull(accepted);
            Assert.Equal(AgentJobStatus.ApprovalIntegrating, accepted.Status);
            Assert.Null(accepted.WaitState);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Null(accepted.Result?.Approval?.DecisionExecutionStartedAt);

            await worker.StartAsync(CancellationToken.None);
            try
            {
                var completed = await WaitForAsync(
                    api,
                    job.JobId,
                    snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                    TimeSpan.FromSeconds(5));

                Assert.Equal("approved", completed.Result?.Approval?.Decision);
                Assert.Null(completed.WaitState);
                Assert.NotNull(completed.Result?.Approval?.DecisionExecutionStartedAt);
                Assert.Equal(1, git.CherryPickCalls);
                Assert.Equal(1, workspaces.DeleteCalls);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            await api.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StopAsync_ForcedDrainPreservesApprovalIntentForRecovery()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var interruptedGit = new CountingApprovalGitTool { BlockCherryPickUntilCancellation = true };
        var interruptedWorkspaces = new CountingWorkspaceManager();
        var job = CreateAwaitingApprovalJob();
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var apiServices = CreateServices(orchestrator, interruptedGit, interruptedWorkspaces);
        await using var interruptedWorkerServices = CreateServices(orchestrator, interruptedGit, interruptedWorkspaces);
        using var api = CreateManager(apiServices, store, "drain-api-node", role: AgentHostRole.Api);
        using var interruptedWorker = CreateManager(
            interruptedWorkerServices,
            store,
            "drain-decision-node",
            role: AgentHostRole.Worker,
            shutdownDrainSeconds: 0);
        await api.StartAsync(CancellationToken.None);
        try
        {
            var accepted = await api.ApproveAsync(
                job.JobId,
                ApprovalIntegrationMode.CherryPick,
                CancellationToken.None);
            Assert.NotNull(accepted);
            Assert.Equal(AgentJobStatus.ApprovalIntegrating, accepted.Status);

            await interruptedWorker.StartAsync(CancellationToken.None);
            try
            {
                await interruptedGit.CherryPickStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await interruptedWorker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                await interruptedGit.CherryPickCancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));

                var interrupted = await store.LoadJobAsync(job.JobId, CancellationToken.None);
                Assert.NotNull(interrupted);
                Assert.Equal(AgentJobStatus.ApprovalIntegrating, interrupted.Job.Status);
                Assert.Equal(AgentRunStatus.Integrating, interrupted.Job.RunStatus);
                Assert.False(interrupted.Job.IsTerminal);
                Assert.NotNull(interrupted.Job.Result?.Approval?.DecisionExecutionStartedAt);
                Assert.Contains(interrupted.Events, item => item.Progress.EventType == "approval.recovery-scheduled");
            }
            finally
            {
                await interruptedWorker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }

            var recoveryGit = new CountingApprovalGitTool();
            var recoveryWorkspaces = new CountingWorkspaceManager();
            await using var recoveryServices = CreateServices(orchestrator, recoveryGit, recoveryWorkspaces);
            using var recoveryWorker = CreateManager(
                recoveryServices,
                store,
                "decision-recovery-node",
                role: AgentHostRole.Worker,
                shutdownDrainSeconds: 3);
            await recoveryWorker.StartAsync(CancellationToken.None);
            try
            {
                var completed = await WaitForAsync(
                    api,
                    job.JobId,
                    snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                    TimeSpan.FromSeconds(5));

                Assert.Equal("approved", completed.Result?.Approval?.Decision);
                Assert.Equal(1, recoveryGit.CherryPickCalls);
                Assert.Equal(1, recoveryWorkspaces.DeleteCalls);
            }
            finally
            {
                await recoveryWorker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            await api.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ApiOnly_SubmitsRejectIntent_AndWorkerCleansWorkspaceExactlyOnce()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var job = CreateAwaitingApprovalJob();
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var apiServices = CreateServices(orchestrator, git, workspaces);
        await using var workerServices = CreateServices(orchestrator, git, workspaces);
        using var api = CreateManager(apiServices, store, "api-reject-node", role: AgentHostRole.Api);
        using var worker = CreateManager(workerServices, store, "worker-reject-node", role: AgentHostRole.Worker);
        await api.StartAsync(CancellationToken.None);
        try
        {
            var accepted = await api.RejectAsync(job.JobId, CancellationToken.None);

            Assert.NotNull(accepted);
            Assert.Equal(AgentJobStatus.Rejecting, accepted.Status);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Null(accepted.Result?.Approval?.DecisionExecutionStartedAt);

            var duplicate = await api.RejectAsync(job.JobId, CancellationToken.None);
            Assert.Equal(AgentJobStatus.Rejecting, duplicate?.Status);

            await worker.StartAsync(CancellationToken.None);
            try
            {
                var completed = await WaitForAsync(
                    api,
                    job.JobId,
                    snapshot => snapshot.Status == AgentJobStatus.Cancelled,
                    TimeSpan.FromSeconds(5));

                Assert.Equal("rejected", completed.Result?.Approval?.Decision);
                Assert.NotNull(completed.Result?.Approval?.DecisionExecutionStartedAt);
                Assert.Equal(0, git.CherryPickCalls);
                Assert.Equal(1, workspaces.DeleteCalls);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            await api.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlDurableApproval_SafeFailureAdvancesRetryGenerationAndClearsAttemptIntent()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool { RepositorySafetyFailure = "unsafe checkout" };
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-safe-retry-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None));
        var persisted = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(job.JobId, CancellationToken.None));
        var checkpoint = Assert.IsType<ApprovalCheckpoint>(persisted.Job.Result?.Approval);

        Assert.Contains("unsafe checkout", error.Message, StringComparison.Ordinal);
        Assert.Equal(AgentJobStatus.AwaitingApproval, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.AwaitingApproval, persisted.Job.RunStatus);
        Assert.Equal(1, checkpoint.DecisionRetryGeneration);
        Assert.Null(checkpoint.DecisionOperationId);
        Assert.Null(checkpoint.DecisionStartedAt);
        Assert.Null(checkpoint.DecisionExecutionStartedAt);
        Assert.Null(checkpoint.DecisionPhase);
        Assert.Null(checkpoint.Decision);
        Assert.Equal("approval.retryable-failure", persisted.Events[^1].Progress.EventType);
        Assert.Equal(0, git.CherryPickCalls);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Empty(journal.Transitions);
    }

    [Fact]
    public async Task SqlDurableApproval_CompleteWorkspaceIdentity_UsesCurrentDecisionFenceForCleanup()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var completed = await manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None);

        Assert.NotNull(completed);
        Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
        Assert.Equal(0, workspaces.UnfencedDeleteCalls);
        var cleanup = Assert.Single(workspaces.FencedDeletes);
        var checkpoint = completed.Result!.Approval!;
        Assert.Equal(job.JobId, cleanup.Lease.JobId);
        Assert.Equal(checkpoint.WorkspaceRunId, cleanup.Lease.RunId);
        Assert.Equal(checkpoint.WorkspaceRunAttemptId, cleanup.Lease.RunAttemptId);
        Assert.Equal(checkpoint.WorkspaceAttemptNo, cleanup.Lease.AttemptNo);
        Assert.Equal(store.HighestFencingToken, cleanup.Lease.FencingToken);
        Assert.False(string.IsNullOrWhiteSpace(cleanup.Lease.LeaseOwner));
        Assert.Equal(checkpoint.WorkspaceId, cleanup.Workspace.WorkspaceId);
        Assert.Equal(checkpoint.WorkspaceGeneration, cleanup.Workspace.Generation);
        Assert.True(cleanup.Workspace.CheckpointManaged);
        Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
        Assert.Equal(cleanup.Lease.FencingToken, Assert.Single(journal.Transitions).Lease.FencingToken);
    }

    [Fact]
    public async Task SqlDurableApproval_V2RecordsPreparedDispatchedObservedVerifiedReceipt()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        PopulateApprovalEvidenceV2(job);
        var sourceIdentity = job.Result!.Approval!.SourceLockIdentity!;
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-v2-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var completed = await manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None);

        Assert.NotNull(completed);
        Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
        Assert.Equal(1, git.CherryPickCalls);
        Assert.Equal(1, workspaces.DeleteCalls);
        Assert.Equal(ActionOperationStatus.Verified, journal.ActionHandle?.Status);
        Assert.Equal(1, journal.ActionHandle?.DispatchCount);
        Assert.Equal(
            [ActionOperationStatus.Dispatched, ActionOperationStatus.Observed, ActionOperationStatus.Verified],
            journal.ActionTransitions.Select(item => item.Transition.TargetStatus));
        Assert.NotNull(journal.OutputHash);
        Assert.NotNull(journal.VerificationHash);
        Assert.StartsWith("git-cherry-pick://", journal.ExternalIdentity, StringComparison.Ordinal);
        Assert.DoesNotContain(sourceIdentity, journal.ExternalIdentity!, StringComparison.Ordinal);
        Assert.DoesNotContain(job.Request.ProjectPath, journal.ExternalIdentity!, StringComparison.OrdinalIgnoreCase);
        var operation = Assert.Single(journal.PreparedOperations).Definition;
        Assert.Equal(ApprovalGitOperationContract.ActionType, operation.ActionType);
        Assert.Equal(ActionReplayClass.VerifyThenRetry, operation.ReplayClass);
    }

    [Fact]
    public async Task SqlDurableApproval_V2VerifiedJournalRecoversMissingRepositoryIntegratedCheckpointWithoutRedispatch()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        PopulateApprovalEvidenceV2(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);
        store.FailNextLeasedSave(snapshot =>
            snapshot.Job.Result?.Approval?.DecisionPhase == ApprovalDecisionPhase.RepositoryIntegrated &&
            snapshot.Events.LastOrDefault()?.Progress.EventType == "approval.repository-integrated");

        await using (var firstServices = CreateServices(orchestrator, git, workspaces))
        using (var firstManager = CreateManager(
                   firstServices,
                   store,
                   "sql-approval-v2-interrupted-node",
                   actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
                   actionJournalRepository: journal))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => firstManager.ApproveAsync(
                job.JobId,
                ApprovalIntegrationMode.CherryPick,
                CancellationToken.None));
        }

        var interrupted = await store.LoadJobAsync(job.JobId, CancellationToken.None);
        Assert.NotNull(interrupted);
        Assert.Equal(ApprovalDecisionPhase.Prepared, interrupted.Job.Result?.Approval?.DecisionPhase);
        Assert.Equal(1, store.InjectedSaveFailures);
        Assert.Equal(1, git.CherryPickCalls);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Equal(ActionOperationStatus.Verified, journal.ActionHandle?.Status);
        Assert.Equal(1, journal.ActionHandle?.DispatchCount);

        await using var recoveryServices = CreateServices(orchestrator, git, workspaces);
        using var recoveryManager = CreateManager(
            recoveryServices,
            store,
            "sql-approval-v2-recovery-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var completed = await recoveryManager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None);

        Assert.NotNull(completed);
        Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
        Assert.Equal(ApprovalDecisionPhase.WorkspaceCleaned, completed.Result?.Approval?.DecisionPhase);
        Assert.Equal(1, git.CherryPickCalls);
        Assert.Equal(1, workspaces.DeleteCalls);
        Assert.Equal(ActionOperationStatus.Verified, journal.ActionHandle?.Status);
        Assert.Equal(1, journal.ActionHandle?.DispatchCount);
        Assert.Single(journal.ActionTransitions, item =>
            item.Transition.TargetStatus == ActionOperationStatus.Dispatched);
    }

    [Fact]
    public async Task SqlDurableApproval_V2VerifiedJournalWithExternalBaseResetFailsClosedWithoutCherryPick()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        PopulateApprovalEvidenceV2(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);
        store.FailNextLeasedSave(snapshot =>
            snapshot.Job.Result?.Approval?.DecisionPhase == ApprovalDecisionPhase.RepositoryIntegrated);

        await using (var firstServices = CreateServices(orchestrator, git, workspaces))
        using (var firstManager = CreateManager(
                   firstServices,
                   store,
                   "sql-approval-v2-reset-first-node",
                   actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
                   actionJournalRepository: journal))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => firstManager.ApproveAsync(
                job.JobId,
                ApprovalIntegrationMode.CherryPick,
                CancellationToken.None));
        }
        Assert.Equal(ActionOperationStatus.Verified, journal.ActionHandle?.Status);
        git.Head = CountingApprovalGitTool.BaseHead;

        await using var recoveryServices = CreateServices(orchestrator, git, workspaces);
        using var recoveryManager = CreateManager(
            recoveryServices,
            store,
            "sql-approval-v2-reset-recovery-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => recoveryManager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None));
        var failed = await store.LoadJobAsync(job.JobId, CancellationToken.None);

        Assert.Contains("拒绝重新执行", exception.Message, StringComparison.Ordinal);
        Assert.NotNull(failed);
        Assert.Equal(AgentJobStatus.Failed, failed.Job.Status);
        Assert.Equal("recovery-required", failed.Job.Result?.Approval?.Decision);
        Assert.Equal(1, git.CherryPickCalls);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Equal(ActionOperationStatus.ManualRecovery, journal.ActionHandle?.Status);
        Assert.Contains(journal.ActionTransitions, item =>
            item.Transition.TargetStatus == ActionOperationStatus.ManualRecovery &&
            item.Transition.ErrorCode == "approval-git-evidence-conflict");
    }

    [Fact]
    public async Task SqlDurableApproval_V2VerifiedReceiptMismatchFailsClosed()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        PopulateApprovalEvidenceV2(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);
        store.FailNextLeasedSave(snapshot =>
            snapshot.Job.Result?.Approval?.DecisionPhase == ApprovalDecisionPhase.RepositoryIntegrated);

        await using (var firstServices = CreateServices(orchestrator, git, workspaces))
        using (var firstManager = CreateManager(
                   firstServices,
                   store,
                   "sql-approval-v2-receipt-first-node",
                   actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
                   actionJournalRepository: journal))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => firstManager.ApproveAsync(
                job.JobId,
                ApprovalIntegrationMode.CherryPick,
                CancellationToken.None));
        }
        var action = Assert.IsType<ActionOperationHandle>(journal.ActionHandle);
        journal.OverrideVerifiedOutput(new VerifiedActionOutput(
            action.OperationId,
            new string('9', 64),
            $"git://commit/{CountingApprovalGitTool.IntegratedHead}",
            journal.VerificationHash!,
            $"contract://{ApprovalGitOperationContract.VerificationContractVersion}"));

        await using var recoveryServices = CreateServices(orchestrator, git, workspaces);
        using var recoveryManager = CreateManager(
            recoveryServices,
            store,
            "sql-approval-v2-receipt-recovery-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => recoveryManager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None));
        var failed = await store.LoadJobAsync(job.JobId, CancellationToken.None);

        Assert.Contains("receipt", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(failed);
        Assert.Equal(AgentJobStatus.Failed, failed.Job.Status);
        Assert.Equal(1, git.CherryPickCalls);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Equal(ActionOperationStatus.ManualRecovery, journal.ActionHandle?.Status);
    }

    [Fact]
    public async Task SqlDurableApproval_V2DispatchedWithBaseHeadFailsClosedWithoutRetry()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var interruptedGit = new CountingApprovalGitTool { BlockCherryPickUntilCancellation = true };
        var recoveryGit = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        PopulateApprovalEvidenceV2(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var apiServices = CreateServices(orchestrator, interruptedGit, workspaces);
        using var api = CreateManager(
            apiServices,
            store,
            "sql-approval-v2-dispatch-api",
            role: AgentHostRole.Api,
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        var accepted = await api.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None);
        Assert.Equal(AgentJobStatus.ApprovalIntegrating, accepted?.Status);

        await using (var interruptedServices = CreateServices(orchestrator, interruptedGit, workspaces))
        using (var interruptedWorker = CreateManager(
                   interruptedServices,
                   store,
                   "sql-approval-v2-dispatch-worker",
                   role: AgentHostRole.Worker,
                   actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
                   actionJournalRepository: journal,
                   shutdownDrainSeconds: 0))
        {
            await interruptedWorker.StartAsync(CancellationToken.None);
            await interruptedGit.CherryPickStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await interruptedWorker.StopAsync(CancellationToken.None);
            await interruptedGit.CherryPickCancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }

        Assert.Equal(1, interruptedGit.CherryPickCalls);
        Assert.Equal(CountingApprovalGitTool.BaseHead, interruptedGit.Head);
        Assert.Equal(ActionOperationStatus.Dispatched, journal.ActionHandle?.Status);
        Assert.Equal(1, journal.ActionHandle?.DispatchCount);

        await using var recoveryServices = CreateServices(orchestrator, recoveryGit, workspaces);
        using var recoveryWorker = CreateManager(
            recoveryServices,
            store,
            "sql-approval-v2-dispatch-recovery",
            role: AgentHostRole.Worker,
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await recoveryWorker.StartAsync(CancellationToken.None);
        try
        {
            var failed = await WaitForStoredAsync(
                store,
                job.JobId,
                snapshot => snapshot.Job.Status == AgentJobStatus.Failed,
                TimeSpan.FromSeconds(5));

            Assert.Contains("outcome", failed.Job.FailureReason, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, recoveryGit.CherryPickCalls);
            Assert.Equal(0, recoveryGit.AbortCherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(ActionOperationStatus.ManualRecovery, journal.ActionHandle?.Status);
            Assert.Equal(1, journal.ActionHandle?.DispatchCount);
            var manualRecovery = Assert.Single(journal.ActionTransitions, item =>
                item.Transition.TargetStatus == ActionOperationStatus.ManualRecovery);
            Assert.Equal("approval-git-dispatch-outcome-unknown", manualRecovery.Transition.ErrorCode);
            Assert.Single(journal.ActionTransitions, item =>
                item.Transition.TargetStatus == ActionOperationStatus.Dispatched);
        }
        finally
        {
            await recoveryWorker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlDurableApproval_V2ExpiredPreparedDispatchDoesNotStartCherryPick()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository
        {
            RejectNextInitialDispatchWithDeadlineExceeded = true
        };
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        PopulateApprovalEvidenceV2(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-v2-deadline-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None));
        var failed = await store.LoadJobAsync(job.JobId, CancellationToken.None);

        Assert.Contains("deadline", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(failed);
        Assert.Equal(AgentJobStatus.Failed, failed.Job.Status);
        Assert.Equal(0, git.CherryPickCalls);
        Assert.Equal(0, git.AbortCherryPickCalls);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Equal(ActionOperationStatus.ManualRecovery, journal.ActionHandle?.Status);
        Assert.Equal(0, journal.ActionHandle?.DispatchCount);
        var manualRecovery = Assert.Single(journal.ActionTransitions, item =>
            item.Transition.TargetStatus == ActionOperationStatus.ManualRecovery);
        Assert.Equal("approval-git-deadline-exceeded", manualRecovery.Transition.ErrorCode);
        Assert.DoesNotContain(journal.ActionTransitions, item =>
            item.Transition.TargetStatus == ActionOperationStatus.Dispatched);
    }

    [Fact]
    public async Task SqlDurableApproval_V2IndeterminateHostGitProcessDoesNotAbortOrRetry()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool { ThrowIndeterminateOnCherryPick = true };
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        PopulateApprovalEvidenceV2(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-v2-indeterminate-host-git",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None));
        var failed = await store.LoadJobAsync(job.JobId, CancellationToken.None);

        Assert.Contains("indeterminate", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(failed);
        Assert.Equal(AgentJobStatus.Failed, failed.Job.Status);
        Assert.Equal(1, git.CherryPickCalls);
        Assert.Equal(0, git.AbortCherryPickCalls);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Equal(ActionOperationStatus.ManualRecovery, journal.ActionHandle?.Status);
        Assert.Equal(1, journal.ActionHandle?.DispatchCount);
        var manualRecovery = Assert.Single(journal.ActionTransitions, item =>
            item.Transition.TargetStatus == ActionOperationStatus.ManualRecovery);
        Assert.Equal(
            "approval-git-process-outcome-indeterminate",
            manualRecovery.Transition.ErrorCode);
    }

    [Fact]
    public async Task SqlDurableApproval_V2ActionJournalLeaseRejectionPreventsGitSideEffect()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository
        {
            RejectNextActionTransitionTarget = ActionOperationStatus.Dispatched
        };
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        PopulateApprovalEvidenceV2(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-v2-fenced-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        await Assert.ThrowsAsync<AgentJobLeaseLostException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None));

        Assert.Equal(0, git.CherryPickCalls);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Equal(ActionOperationStatus.Prepared, journal.ActionHandle?.Status);
        Assert.Empty(journal.ActionTransitions);
    }

    [Fact]
    public async Task SqlDurableApproval_TransientTerminalTransition_PreservesFrozenSucceededTargetForTakeover()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository { TransientTransitionFailuresRemaining = 1 };
        var job = CreateAwaitingApprovalJob();
        var checkpoint = job.Result!.Approval!;
        var now = DateTimeOffset.UtcNow;
        job.Status = AgentJobStatus.ApprovalIntegrating;
        job.RunStatus = AgentRunStatus.Integrating;
        job.Attempt = Math.Max(1, job.Attempt);
        checkpoint.DecisionJournalVersion = 1;
        checkpoint.DecisionOperationId = Guid.NewGuid();
        checkpoint.DecisionStartedAt = now;
        checkpoint.DecisionExecutionStartedAt = now;
        checkpoint.DecisionPhase = ApprovalDecisionPhase.WorkspaceCleaned;
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-transition-recovery-node",
            role: AgentHostRole.Worker,
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            await journal.TransientTransitionFailureObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(RunAttemptStatus.Running, journal.Status);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.FinalizationTarget);
            Assert.DoesNotContain(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.ManualRecovery);

            store.ExpireLease(job.JobId);
            var completed = await WaitForAsync(
                manager,
                job.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));

            Assert.Equal("approved", completed.Result?.Approval?.Decision);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.FinalizationTarget);
            Assert.Equal(2, journal.Transitions.Count);
            Assert.All(journal.Transitions, item => Assert.Equal(RunAttemptStatus.Succeeded, item.Transition.TargetStatus));
            Assert.DoesNotContain(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.ManualRecovery);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(0, orchestrator.CallCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlDurableApproval_TerminalJobSnapshotFailure_TakeoverCompletesWithoutRepeatingSideEffects()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        var checkpoint = job.Result!.Approval!;
        var now = DateTimeOffset.UtcNow;
        job.Status = AgentJobStatus.ApprovalIntegrating;
        job.RunStatus = AgentRunStatus.Integrating;
        job.Attempt = Math.Max(1, job.Attempt);
        checkpoint.DecisionJournalVersion = 1;
        checkpoint.DecisionOperationId = Guid.NewGuid();
        checkpoint.DecisionStartedAt = now;
        checkpoint.DecisionExecutionStartedAt = now;
        checkpoint.DecisionPhase = ApprovalDecisionPhase.WorkspaceCleaned;
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);
        store.FailNextLeasedSave(snapshot =>
            snapshot.Job.Status == AgentJobStatus.Succeeded &&
            snapshot.Events.LastOrDefault()?.Progress.EventType == "approval.approved");

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-snapshot-recovery-node",
            role: AgentHostRole.Worker,
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var persisted = await WaitForStoredAsync(
                store,
                job.JobId,
                snapshot => snapshot.Job.Status == AgentJobStatus.Succeeded &&
                            snapshot.Job.Result?.Approval?.Decision == "approved",
                TimeSpan.FromSeconds(5));

            Assert.Equal(1, store.InjectedSaveFailures);
            Assert.Equal("approved", persisted.Job.Result?.Approval?.Decision);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
            Assert.Equal(RunAttemptStatus.Succeeded, journal.FinalizationTarget);
            Assert.True(journal.Transitions.Count >= 2);
            Assert.All(journal.Transitions, item =>
                Assert.Equal(RunAttemptStatus.Succeeded, item.Transition.TargetStatus));
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(0, orchestrator.CallCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlDurableRejection_TerminalJobSnapshotFailure_TakeoverCompletesWithoutRepeatingSideEffects()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        var checkpoint = job.Result!.Approval!;
        var now = DateTimeOffset.UtcNow;
        job.Status = AgentJobStatus.Rejecting;
        job.RunStatus = AgentRunStatus.Integrating;
        job.Attempt = Math.Max(1, job.Attempt);
        checkpoint.DecisionJournalVersion = 1;
        checkpoint.DecisionOperationId = Guid.NewGuid();
        checkpoint.DecisionStartedAt = now;
        checkpoint.DecisionExecutionStartedAt = now;
        checkpoint.DecisionPhase = ApprovalDecisionPhase.WorkspaceCleaned;
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);
        store.FailNextLeasedSave(snapshot =>
            snapshot.Job.Status == AgentJobStatus.Cancelled &&
            snapshot.Events.LastOrDefault()?.Progress.EventType == "approval.rejected");

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-rejection-snapshot-recovery-node",
            role: AgentHostRole.Worker,
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var persisted = await WaitForStoredAsync(
                store,
                job.JobId,
                snapshot => snapshot.Job.Status == AgentJobStatus.Cancelled &&
                            snapshot.Job.Result?.Approval?.Decision == "rejected",
                TimeSpan.FromSeconds(5));

            Assert.Equal(1, store.InjectedSaveFailures);
            Assert.Equal("rejected", persisted.Job.Result?.Approval?.Decision);
            Assert.Equal(RunAttemptStatus.Cancelled, journal.Status);
            Assert.Equal(RunAttemptStatus.Cancelled, journal.FinalizationTarget);
            Assert.True(journal.Transitions.Count >= 2);
            Assert.All(journal.Transitions, item =>
                Assert.Equal(RunAttemptStatus.Cancelled, item.Transition.TargetStatus));
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(0, orchestrator.CallCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlDurableRejection_TransientTerminalTransition_PreservesFrozenCancelledTargetForTakeover()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository { TransientTransitionFailuresRemaining = 1 };
        var job = CreateAwaitingApprovalJob();
        var checkpoint = job.Result!.Approval!;
        var now = DateTimeOffset.UtcNow;
        job.Status = AgentJobStatus.Rejecting;
        job.RunStatus = AgentRunStatus.Integrating;
        job.Attempt = Math.Max(1, job.Attempt);
        checkpoint.DecisionJournalVersion = 1;
        checkpoint.DecisionOperationId = Guid.NewGuid();
        checkpoint.DecisionStartedAt = now;
        checkpoint.DecisionExecutionStartedAt = now;
        checkpoint.DecisionPhase = ApprovalDecisionPhase.WorkspaceCleaned;
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-rejection-transition-recovery-node",
            role: AgentHostRole.Worker,
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            await journal.TransientTransitionFailureObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(RunAttemptStatus.Running, journal.Status);
            Assert.Equal(RunAttemptStatus.Cancelled, journal.FinalizationTarget);
            Assert.DoesNotContain(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.ManualRecovery);

            store.ExpireLease(job.JobId);
            var persisted = await WaitForStoredAsync(
                store,
                job.JobId,
                snapshot => snapshot.Job.Status == AgentJobStatus.Cancelled &&
                            snapshot.Job.Result?.Approval?.Decision == "rejected",
                TimeSpan.FromSeconds(5));

            Assert.Equal("rejected", persisted.Job.Result?.Approval?.Decision);
            Assert.Equal(RunAttemptStatus.Cancelled, journal.Status);
            Assert.Equal(RunAttemptStatus.Cancelled, journal.FinalizationTarget);
            Assert.Equal(2, journal.Transitions.Count);
            Assert.All(journal.Transitions, item =>
                Assert.Equal(RunAttemptStatus.Cancelled, item.Transition.TargetStatus));
            Assert.DoesNotContain(journal.Finalizations, item =>
                item.Finalization.TargetStatus == RunAttemptStatus.ManualRecovery);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(0, orchestrator.CallCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlDurableCommitOnly_ArchivesWithCurrentFenceAndPreservesIntegrationArtifact()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        job.Request.ApprovalMode = ApprovalIntegrationMode.CommitOnly;
        job.Result!.Approval!.IntegrationMode = ApprovalIntegrationMode.CommitOnly;
        PopulateDurableWorkspaceIdentity(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-commit-only-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var completed = await manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None);

        Assert.NotNull(completed);
        Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
        Assert.Equal(ApprovalDecisionPhase.WorkspaceArchived, completed.Result?.Approval?.DecisionPhase);
        Assert.Equal(0, git.CherryPickCalls);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Equal(1, workspaces.ArchiveCalls);
        Assert.Equal(0, workspaces.UnfencedArchiveCalls);
        var archive = Assert.Single(workspaces.FencedArchives);
        Assert.Equal(job.JobId, archive.Lease.JobId);
        Assert.Equal(store.HighestFencingToken, archive.Lease.FencingToken);
        Assert.Equal(completed.Result?.Approval?.WorkspaceId, archive.Workspace.WorkspaceId);
        Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
        Assert.All(journal.Transitions, transition =>
            Assert.Equal(archive.Lease.FencingToken, transition.Lease.FencingToken));
    }

    [Fact]
    public async Task SqlDurableCommitOnly_StaleArchiveFenceIsLeaseLossWithoutUnfencedFallback()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager
        {
            FencedArchiveFailure = new WorkspaceCheckpointConcurrencyException("stale archive fence")
        };
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        job.Request.ApprovalMode = ApprovalIntegrationMode.CommitOnly;
        job.Result!.Approval!.IntegrationMode = ApprovalIntegrationMode.CommitOnly;
        PopulateDurableWorkspaceIdentity(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-commit-only-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        await Assert.ThrowsAsync<AgentJobLeaseLostException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CommitOnly,
            CancellationToken.None));

        Assert.Equal(0, workspaces.UnfencedArchiveCalls);
        Assert.Single(workspaces.FencedArchives);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Empty(journal.Transitions);
    }
    [Fact]
    public async Task SqlDurableApproval_MissingWorkspaceIdentity_FailsClosedWithoutPathCleanup()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        job.Result!.RunId = OperationIdentity.CreateRunId(job.JobId, job.Attempt);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None));
        var failed = await manager.GetAsync(job.JobId, CancellationToken.None);

        Assert.Contains("durable approval checkpoint", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(failed);
        Assert.Equal(AgentJobStatus.Failed, failed.Status);
        Assert.Equal("recovery-required", failed.Result?.Approval?.Decision);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
    }

    [Fact]
    public async Task SqlDurableApproval_StaleWorkspaceFence_IsReportedAsLeaseLossWithoutFallbackDelete()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager
        {
            FencedDeleteFailure = new WorkspaceCheckpointConcurrencyException("stale fence")
        };
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        await Assert.ThrowsAsync<AgentJobLeaseLostException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None));

        Assert.Equal(0, workspaces.UnfencedDeleteCalls);
        Assert.Single(workspaces.FencedDeletes);
        Assert.Empty(journal.Transitions);
    }

    [Fact]
    public async Task SqlDurableApproval_MarkerIntegrityFailure_RequiresManualRecovery()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager
        {
            FencedDeleteFailure = new WorkspaceIntegrityException("marker mismatch")
        };
        var journal = new RecordingApprovalJournalRepository();
        var job = CreateAwaitingApprovalJob();
        PopulateDurableWorkspaceIdentity(job);
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services = CreateServices(orchestrator, git, workspaces);
        using var manager = CreateManager(
            services,
            store,
            "sql-approval-node",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApproveAsync(
            job.JobId,
            ApprovalIntegrationMode.CherryPick,
            CancellationToken.None));
        var failed = await manager.GetAsync(job.JobId, CancellationToken.None);

        Assert.Contains("marker", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AgentJobStatus.Failed, failed?.Status);
        Assert.Equal("recovery-required", failed?.Result?.Approval?.Decision);
        Assert.Equal(0, workspaces.UnfencedDeleteCalls);
        Assert.Single(workspaces.FencedDeletes);
        Assert.Equal(RunAttemptStatus.ManualRecovery, journal.Status);
    }

    [Fact]
    public async Task TwoManagers_CompetingApprovalDecision_IntegratesExactlyOnce()
    {
        var store = new InMemoryDurableLeaseStore();
        var orchestrator = new CountingOrchestrator();
        var git = new CountingApprovalGitTool();
        var workspaces = new CountingWorkspaceManager();
        var job = CreateAwaitingApprovalJob();
        await store.SaveAsync(new AgentJobSnapshot(job, []), CancellationToken.None);

        await using var services1 = CreateServices(orchestrator, git, workspaces);
        await using var services2 = CreateServices(orchestrator, git, workspaces);
        using var manager1 = CreateManager(services1, store, "approval-node-a");
        using var manager2 = CreateManager(services2, store, "approval-node-b");
        await manager1.StartAsync(CancellationToken.None);
        await manager2.StartAsync(CancellationToken.None);
        try
        {
            var attempts = new[]
            {
                TryApproveAsync(manager1, job.JobId),
                TryApproveAsync(manager2, job.JobId)
            };
            await Task.WhenAll(attempts);

            var completed = await WaitForAsync(manager1, job.JobId,
                snapshot => snapshot.Status == AgentJobStatus.Succeeded,
                TimeSpan.FromSeconds(5));

            Assert.Equal("approved", completed.Result?.Approval?.Decision);
            Assert.Equal(1, git.CherryPickCalls);
            Assert.Equal(1, workspaces.DeleteCalls);
            Assert.True(store.HighestFencingToken >= 1);
            Assert.Contains(attempts, task => task.Result is not null);
        }
        finally
        {
            await manager1.StopAsync(CancellationToken.None);
            await manager2.StopAsync(CancellationToken.None);
        }
    }

    private static long ReadWorkerGauge(
        MeterListener listener,
        ConcurrentQueue<WorkerMetricMeasurement> measurements,
        string instrumentName,
        string? workerKind)
    {
        while (measurements.TryDequeue(out _))
        {
        }

        listener.RecordObservableInstruments();
        return measurements
            .Last(measurement =>
                measurement.InstrumentName == instrumentName &&
                measurement.WorkerKind == workerKind)
            .Value;
    }

    private static int ReadPrivateInt(AgentJobManager manager, string fieldName) =>
        ReadPrivateField<int>(manager, fieldName);

    private static T ReadPrivateField<T>(AgentJobManager manager, string fieldName) =>
        Assert.IsType<T>(ReadPrivateFieldValue(manager, fieldName));

    private static object? ReadPrivateFieldValue(AgentJobManager manager, string fieldName)
    {
        var field = typeof(AgentJobManager).GetField(
            fieldName,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field.GetValue(manager);
    }

    private static AgentJobManager CreateManager(
        ServiceProvider services,
        IAgentJobStore store,
        string workerId,
        int heartbeatSeconds = 1,
        AgentHostRole role = AgentHostRole.Combined,
        AgentActionJournalOptions? actionJournalOptions = null,
        IActionJournalRepository? actionJournalRepository = null,
        ISourceIntegrationJournal? sourceIntegrationJournal = null,
        int shutdownDrainSeconds = 0,
        int shutdownFinalizationReserveSeconds = AgentJobOptions.DefaultShutdownFinalizationReserveSeconds,
        IHostApplicationLifetime? applicationLifetime = null,
        ILlmRunFinalizationStore? llmRunFinalizationStore = null,
        IDeveloperSessionRunFinalizationStore? developerSessionRunFinalizationStore = null,
        int developerReceiptSigningRecoveryInitialBackoffSeconds = 30,
        int developerReceiptSigningRecoveryMaxBackoffSeconds = 300,
        int developerReceiptSigningRecoveryMaxAttempts = 5,
        double developerReceiptSigningRecoveryJitterRatio = 0,
        int sourceLeaseRecoveryInitialBackoffSeconds = 1,
        int sourceLeaseRecoveryMaxBackoffSeconds = 2,
        int sourceLeaseRecoveryMaxAttempts = 5,
        double sourceLeaseRecoveryJitterRatio = 0,
        int maxQueueDepth = 10,
        IAgentSubmissionAdmissionGate? submissionAdmissionGate = null,
        TimeProvider? timeProvider = null,
        AgentCommitRetentionOptions? commitRetentionOptions = null) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions
            {
                MaxConcurrentJobs = 1,
                MaxQueueDepth = maxQueueDepth,
                MaxEventsPerJob = 100,
                LeaseDurationSeconds = 10,
                LeaseHeartbeatSeconds = heartbeatSeconds,
                DurablePollIntervalMilliseconds = 10,
                ShutdownDrainSeconds = shutdownDrainSeconds,
                ShutdownFinalizationReserveSeconds = shutdownFinalizationReserveSeconds,
                DeveloperReceiptSigningRecoveryInitialBackoffSeconds =
                    developerReceiptSigningRecoveryInitialBackoffSeconds,
                DeveloperReceiptSigningRecoveryMaxBackoffSeconds =
                    developerReceiptSigningRecoveryMaxBackoffSeconds,
                DeveloperReceiptSigningRecoveryMaxAttempts =
                    developerReceiptSigningRecoveryMaxAttempts,
                DeveloperReceiptSigningRecoveryJitterRatio =
                    developerReceiptSigningRecoveryJitterRatio,
                SourceLeaseRecoveryInitialBackoffSeconds = sourceLeaseRecoveryInitialBackoffSeconds,
                SourceLeaseRecoveryMaxBackoffSeconds = sourceLeaseRecoveryMaxBackoffSeconds,
                SourceLeaseRecoveryMaxAttempts = sourceLeaseRecoveryMaxAttempts,
                SourceLeaseRecoveryJitterRatio = sourceLeaseRecoveryJitterRatio,
                WorkerId = workerId
            },
            workerExecutionAdmissionGate: role == AgentHostRole.Api
                ? DisabledWorkerExecutionAdmissionGate.Instance
                : TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: submissionAdmissionGate ?? TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = role },
            actionJournalOptions: actionJournalOptions,
            actionJournalRepository: actionJournalRepository,
            sourceIntegrationJournal: sourceIntegrationJournal,
            applicationLifetime: applicationLifetime,
            llmRunFinalizationStore: llmRunFinalizationStore ?? new RecordingLlmRunFinalizationStore(),
            developerSessionRunFinalizationStore: developerSessionRunFinalizationStore ??
                NoopDeveloperSessionRunFinalizationStore.Instance,
            timeProvider: timeProvider,
            commitRetentionOptions: commitRetentionOptions);

    private static ServiceProvider CreateServices(
        IAgentOrchestrator orchestrator,
        IGitTool? git = null,
        IWorkspaceManager? workspaces = null,
        IAgentExecutionLeaseAccessor? executionLeaseAccessor = null,
        IRetainedGitReferenceStore? retainedGitReferenceStore = null)
    {
        var agentOptions = new AgentOptions();
        var services = new ServiceCollection()
            .AddSingleton(orchestrator)
            .AddSingleton<IAgentOrchestrator>(orchestrator)
            .AddSingleton<IAgentExecutionLeaseAccessor>(
                executionLeaseAccessor ?? new AgentExecutionLeaseAccessor())
            .AddSingleton(agentOptions)
            .AddSingleton<ISourceIntegrationFingerprintProvider>(
                new SourceIntegrationFingerprintProvider(
                    new ProjectPathValidator(new AgentSecurityOptions
                    {
                        AllowedWorkspaceRoots = [Path.GetTempPath()]
                    }),
                    agentOptions));
        if (git is not null)
        {
            services.AddSingleton(git).AddSingleton<IGitTool>(git);
            services.AddSingleton<IProjectLockProvider>(new ProjectLockProvider(git));
        }
        services.AddSingleton<IWorkspaceManager>(workspaces ?? new CountingWorkspaceManager());
        if (retainedGitReferenceStore is not null)
            services.AddSingleton(retainedGitReferenceStore).AddSingleton<IRetainedGitReferenceStore>(retainedGitReferenceStore);
        return services.BuildServiceProvider();
    }

    private static async Task<AgentRunJob?> TryApproveAsync(AgentJobManager manager, Guid jobId)
    {
        try
        {
            return await manager.ApproveAsync(jobId, ApprovalIntegrationMode.CherryPick, CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static AgentRunJob CreateAwaitingApprovalJob()
    {
        var request = CreateRequest();
        request.RequireHumanApproval = true;
        request.ApprovalMode = ApprovalIntegrationMode.CherryPick;
        var result = new AgentRunResult
        {
            Status = AgentRunStatus.AwaitingApproval,
            CommitSha = new string('c', 40),
            Approval = new ApprovalCheckpoint
            {
                RepositoryRoot = request.ProjectPath,
                SourcePath = request.ProjectPath,
                WorktreePath = Path.Combine(Path.GetTempPath(), "durable-approval-worktree", Guid.NewGuid().ToString("N")),
                TemporaryBranch = "coding-agent/test",
                BaseHeadSha = new string('a', 40),
                SourceStatus = "clean",
                CommitSha = new string('c', 40),
                IntegrationMode = ApprovalIntegrationMode.CherryPick
            }
        };
        return new AgentRunJob
        {
            Request = request,
            Status = AgentJobStatus.AwaitingApproval,
            RunStatus = AgentRunStatus.AwaitingApproval,
            Result = result,
            CurrentMessage = "Awaiting approval."
        };
    }

    private static void PopulateDurableWorkspaceIdentity(AgentRunJob job)
    {
        var checkpoint = job.Result?.Approval ?? throw new InvalidOperationException("Missing approval checkpoint.");
        var runId = OperationIdentity.CreateRunId(job.JobId, job.Attempt);
        var runAttemptId = OperationIdentity.CreateRunAttemptId(job.JobId, job.Attempt);
        job.Result!.RunId = runId;
        checkpoint.WorkspaceCheckpointManaged = true;
        checkpoint.WorkspaceJobId = job.JobId;
        checkpoint.WorkspaceRunId = runId;
        checkpoint.WorkspaceRunAttemptId = runAttemptId;
        checkpoint.WorkspaceAttemptNo = job.Attempt;
        checkpoint.WorkspaceId = Guid.NewGuid();
        checkpoint.WorkspaceGeneration = Guid.NewGuid();
        checkpoint.WorkspaceMarkerRoot = checkpoint.WorktreePath;
        checkpoint.WorkspaceMarkerHash = new string('b', 64);
        checkpoint.WorkspaceSourceIdentity = "source-sha256:" + new string('1', 64);
        checkpoint.WorkspaceRepositoryIdentity = "repository-sha256:" + new string('2', 64);
        checkpoint.WorkspaceProjectRelativePath = ".";
    }

    private static void PopulateApprovalEvidenceV2(AgentRunJob job)
    {
        const string candidateMessage = "candidate approval commit";
        var checkpoint = job.Result?.Approval ?? throw new InvalidOperationException("Missing approval checkpoint.");
        var patch = new CodePatch
        {
            WorkItemId = "approval-git-v2",
            AuthorRole = "DeveloperAgent",
            Summary = "Add A.cs",
            BaseCommitSha = checkpoint.BaseHeadSha,
            Changes =
            [
                new FilePatch
                {
                    FilePath = "A.cs",
                    Operation = PatchOperation.Create,
                    NewContent = "public sealed class A {}"
                }
            ]
        };
        job.Result!.Changes = [patch];
        var fingerprint = new SourceIntegrationFingerprintProvider(
            new ProjectPathValidator(new AgentSecurityOptions
            {
                AllowedWorkspaceRoots = [Path.GetTempPath()]
            }),
            new AgentOptions()).Create(job.Result.Changes);
        var sourceIdentity = "source-sha256:" + new string('1', 64);
        job.Request.SourceIdentity = sourceIdentity;
        checkpoint.SourceLockIdentity = sourceIdentity;
        checkpoint.ChangedFiles = ["A.cs"];
        checkpoint.CandidateCommitEvidenceVersion = ApprovalGitEvidence.CandidateVersion;
        checkpoint.CandidateCommitParentSha = checkpoint.BaseHeadSha;
        checkpoint.CandidateCommitTreeSha = new string('2', 40);
        checkpoint.CandidateCommitMessageHash = ApprovalGitEvidence.HashMessage(candidateMessage);
        checkpoint.CandidateCommitPatchSetHash = fingerprint.PatchSetHash;
        checkpoint.CandidateCommitPostTreeHash = fingerprint.PostTreeHash;
        checkpoint.CandidateCommitAffectedPathsHash = ApprovalGitEvidence.HashPaths(["A.cs"]);
    }

    private static DurableCommandApprovalBinding CreateCommandApprovalBinding() =>
        new(
            DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion,
            DurableCommandApprovalFlowContractProtocol.CommandFingerprintSchemaVersion,
            new string('1', 64),
            DurableCommandApprovalFlowContractProtocol.WorkspaceFingerprintSchemaVersion,
            new string('2', 64),
            1,
            new string('3', 64),
            1,
            new string('4', 64),
            1,
            new string('5', 64),
            5,
            new string('6', 64),
            1,
            new string('7', 64),
            new string('8', 64));

    private static AgentRunRequest CreateRequest() => new()
    {
        ConversationId = Guid.NewGuid(),
        Task = "durable queue test",
        ProjectPath = Path.GetTempPath(),
        SourceIdentity = "source-sha256:" + new string('1', 64)
    };

    private static AgentRunJob CreateTerminalRetryParent(AgentRunRequest? request = null)
    {
        var completedAt = DateTimeOffset.UtcNow;
        return new AgentRunJob
        {
            Request = request ?? CreateRequest(),
            Attempt = 1,
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            CurrentMessage = "completed retry parent",
            CompletedAt = completedAt,
            Result = new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = completedAt
            }
        };
    }

    private static async Task<AgentRunJob> WaitForAsync(
        AgentJobManager manager,
        Guid jobId,
        Func<AgentRunJob, bool> predicate,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        AgentRunJob? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            last = await manager.GetAsync(jobId, CancellationToken.None);
            if (last is not null && predicate(last)) return last;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Job {jobId} did not reach the expected state; last status was {last?.Status}: {last?.FailureReason ?? last?.CurrentMessage}.");
    }

    private static async Task<AgentJobSnapshot> WaitForStoredAsync(
        IAgentJobStore store,
        Guid jobId,
        Func<AgentJobSnapshot, bool> predicate,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        AgentJobSnapshot? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            last = await store.LoadJobAsync(jobId, CancellationToken.None);
            if (last is not null && predicate(last)) return last;
            await Task.Delay(20);
        }

        throw new TimeoutException(
            $"Stored job {jobId} did not reach the expected state; last status was " +
            $"{last?.Job.Status}/{last?.Job.RunStatus}: {last?.Job.FailureReason ?? last?.Job.CurrentMessage}.");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Condition did not become true before the timeout.");
    }

    private sealed class MutableSubmissionAdmissionGate(AgentSubmissionAdmissionOutcome outcome)
        : IAgentSubmissionAdmissionGate
    {
        public AgentSubmissionAdmissionOutcome Outcome { get; set; } = outcome;
        public TimeSpan RetryAfter => TimeSpan.FromSeconds(30);

        public Task<AgentSubmissionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new AgentSubmissionAdmissionDecision(Outcome, RetryAfter));
        }
    }

    private sealed class CountingOrchestrator : IAgentOrchestrator
    {
        private int _callCount;
        private int _completedCallCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public int CompletedCallCount => Volatile.Read(ref _completedCallCount);

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            await Task.Delay(50, cancellationToken);
            Interlocked.Increment(ref _completedCallCount);
            return new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            };
        }

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(executionContext);
            var result = await RunAsync(request, progressReporter, cancellationToken);
            result.RunId = executionContext.RunId;
            return result;
        }
    }

    private sealed class CommandApprovalWaitOrchestrator(
        IAgentExecutionLeaseAccessor leaseAccessor,
        Guid operationId,
        DurableCommandApprovalBinding binding,
        Func<AgentJournalExecutionLease, AgentJournalExecutionLease>? mutateLease = null) : IAgentOrchestrator
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(
                new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(
                new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            var lease = leaseAccessor.Current
                ?? throw new InvalidOperationException("The durable execution lease was not installed.");
            var exceptionLease = mutateLease?.Invoke(lease) ?? lease;
            return Task.FromException<AgentRunResult>(new DurableCommandApprovalWaitException(
                DurableCommandApprovalResolutionStatus.Missing,
                exceptionLease,
                operationId,
                binding));
        }
    }

    private sealed class ReceiptSigningUnavailableThenSuccessOrchestrator(
        int unavailableCount = 1) : IAgentOrchestrator
    {
        private readonly object _sync = new();
        private readonly List<AgentRunExecutionContext> _executionContexts = [];
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);
        public IReadOnlyList<AgentRunExecutionContext> ExecutionContexts
        {
            get
            {
                lock (_sync) return [.. _executionContexts];
            }
        }

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(
                new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(
                new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            lock (_sync) _executionContexts.Add(executionContext);
            if (Interlocked.Increment(ref _callCount) <= unavailableCount)
            {
                return Task.FromException<AgentRunResult>(
                    new DeveloperReceiptSigningUnavailableException());
            }

            return Task.FromResult(new AgentRunResult
            {
                RunId = executionContext.RunId,
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private sealed class LeaseLossThenSuccessOrchestrator(int leaseLossCount = 1) : IAgentOrchestrator
    {
        private readonly object _sync = new();
        private readonly List<AgentRunExecutionContext> _executionContexts = [];
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);
        public IReadOnlyList<AgentRunExecutionContext> ExecutionContexts
        {
            get
            {
                lock (_sync) return [.. _executionContexts];
            }
        }

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(
                new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(
                new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            lock (_sync) _executionContexts.Add(executionContext);
            if (Interlocked.Increment(ref _callCount) <= leaseLossCount)
            {
                return Task.FromException<AgentRunResult>(
                    new ProjectLockLeaseLostException("Injected source mutation lease loss."));
            }

            return Task.FromResult(new AgentRunResult
            {
                RunId = executionContext.RunId,
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private sealed class LeaseLossThenCancellationProbeOrchestrator : IAgentOrchestrator
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);
        public TaskCompletionSource RecoveryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowRecoveryToComplete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AgentRunExecutionContext? RecoveryContext { get; private set; }
        public bool OrchestrationCancellationRequested { get; private set; }
        public bool SourceIntegrationCancellationRequested { get; private set; }

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(
                new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(
                new InvalidOperationException("Durable execution context was required."));

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _callCount) == 1)
                throw new ProjectLockLeaseLostException("Injected source mutation lease loss.");

            RecoveryContext = executionContext;
            RecoveryStarted.TrySetResult();
            await AllowRecoveryToComplete.Task.WaitAsync(TimeSpan.FromSeconds(5));
            OrchestrationCancellationRequested = cancellationToken.IsCancellationRequested;
            SourceIntegrationCancellationRequested =
                executionContext.SourceIntegrationCancellationToken.IsCancellationRequested;
            return new AgentRunResult
            {
                RunId = executionContext.RunId,
                Status = SourceIntegrationCancellationRequested
                    ? AgentRunStatus.Cancelled
                    : AgentRunStatus.Succeeded,
                FailureReason = SourceIntegrationCancellationRequested ? "Recovered source integration cancellation." : null,
                CompletedAt = DateTimeOffset.UtcNow
            };
        }
    }

    private sealed class DurableSourceIntegrationJournalMarker : ISourceIntegrationJournal
    {
        public bool IsDurable => true;

        public Task<SourceIntegrationSnapshot> GetOrCreateAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationDefinition definition,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SourceIntegrationSnapshot> AcquireAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationDefinition definition,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SourceIntegrationSnapshot> TransitionAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationTransition transition,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SourceIntegrationSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationTransition transition,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
    private sealed class TerminalThenShutdownOrchestrator : IAgentOrchestrator
    {
        public TaskCompletionSource TerminalReached { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            TerminalReached.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Simulates the Orchestrator settling cancellation after the source journal already
                // reached Completed/Committed and returning the immutable success fact.
            }

            return new AgentRunResult
            {
                Status = AgentRunStatus.Succeeded,
                DurableSourceIntegrationTerminal = true,
                CompletedAt = DateTimeOffset.UtcNow
            };
        }

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            var result = await RunAsync(request, progressReporter, cancellationToken);
            result.RunId = executionContext.RunId;
            return result;
        }
    }

    private sealed class TestHostApplicationLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        // These existing shutdown tests model an already-started host, not host startup.
        public TestHostApplicationLifetime() => _started.Cancel();

        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;

        public void StopApplication() => _stopping.Cancel();

        public void Dispose()
        {
            _stopping.Cancel();
            _stopped.Cancel();
            _started.Dispose();
            _stopping.Dispose();
            _stopped.Dispose();
        }
    }

    private sealed record WorkerMetricMeasurement(
        string InstrumentName,
        string? WorkerKind,
        long Value);

    private sealed class ControllableOrchestrator : IAgentOrchestrator
    {
        private readonly TaskCompletionSource<AgentRunResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;
        private int _cancellationObserved;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CallCount => Volatile.Read(ref _callCount);
        public bool CancellationObserved => Volatile.Read(ref _cancellationObserved) == 1;

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            Started.TrySetResult();
            using var registration = cancellationToken.Register(
                () => Interlocked.Exchange(ref _cancellationObserved, 1));
            return await _completion.Task.WaitAsync(cancellationToken);
        }

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(executionContext);
            var result = await RunAsync(request, progressReporter, cancellationToken);
            result.RunId = executionContext.RunId;
            return result;
        }

        public void Complete(AgentRunResult result) => _completion.TrySetResult(result);
    }
    private sealed class BlockingOrchestrator : IAgentOrchestrator
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            Started.TrySetResult();
            using var registration = cancellationToken.Register(() => CancellationObserved.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new UnreachableException();
        }

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(executionContext);
            return RunAsync(request, progressReporter, cancellationToken);
        }
    }

    private sealed class UncooperativeOrchestrator : IAgentOrchestrator
    {
        private readonly TaskCompletionSource<AgentRunResult> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            using var registration = cancellationToken.Register(
                () => CancellationObserved.TrySetResult());
            return await _release.Task;
        }

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            var result = await RunAsync(request, progressReporter, cancellationToken);
            result.RunId = executionContext.RunId;
            return result;
        }

        public void Release(AgentRunResult result) => _release.TrySetResult(result);
    }

    private sealed class BlockingStopHostedService : IHostedService
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            StopEntered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
        }

        public void Release() => _release.TrySetResult();
    }

    private sealed class CountingApprovalGitTool : IGitTool
    {
        public static readonly string BaseHead = new('a', 40);
        public static readonly string CandidateCommit = new('c', 40);
        public static readonly string IntegratedHead = new('d', 40);
        public const string CandidateMessage = "candidate approval commit";

        private readonly object _sync = new();
        private string _head = BaseHead;
        private int _cherryPickCalls;
        private int _abortCherryPickCalls;
        public int CherryPickCalls => Volatile.Read(ref _cherryPickCalls);
        public int AbortCherryPickCalls => Volatile.Read(ref _abortCherryPickCalls);
        public bool BlockCherryPickUntilCancellation { get; init; }
        public bool ThrowIndeterminateOnCherryPick { get; init; }
        public string? RepositorySafetyFailure { get; init; }
        public string CandidateParent { get; set; } = BaseHead;
        public string CandidateTree { get; set; } = new('2', 40);
        public string ObservedCandidateMessage { get; set; } = CandidateMessage;
        public IReadOnlyList<string>? CandidateChangedFiles { get; set; } = ["A.cs"];
        public string IntegratedParent { get; set; } = BaseHead;
        public string IntegratedTree { get; set; } = new('2', 40);
        public string IntegratedMessage { get; set; } =
            ApprovalGitEvidence.BuildCherryPickMessage(CandidateMessage, CandidateCommit);
        public bool IntegratedHeadIsAncestor { get; set; } = true;
        public TaskCompletionSource CherryPickStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CherryPickCancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Head
        {
            get { lock (_sync) return _head; }
            set { lock (_sync) _head = value; }
        }

        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<CommandResult> ValidateRepositorySafetyAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(RepositorySafetyFailure is null
                ? Success("safety")
                : new CommandResult
                {
                    Status = CommandExecutionStatus.Failed,
                    FileName = "git",
                    Arguments = "safety",
                    ExitCode = 1,
                    StandardError = RepositorySafetyFailure
                });
        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(Head);
        public Task<string?> GetCommitParentShaAsync(string repositoryRoot, string revision, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(string.Equals(revision, IntegratedHead, StringComparison.OrdinalIgnoreCase)
                ? IntegratedParent
                : CandidateParent);
        public Task<string?> GetCommitMessageAsync(string repositoryRoot, string revision, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(string.Equals(revision, IntegratedHead, StringComparison.OrdinalIgnoreCase)
                ? IntegratedMessage
                : ObservedCandidateMessage);
        public Task<IReadOnlyList<string>?> GetChangedFilesBetweenAsync(
            string repositoryRoot,
            string baseRevision,
            string targetRevision,
            CancellationToken cancellationToken) => Task.FromResult(CandidateChangedFiles);
        public Task<string?> GetTreeShaAsync(string repositoryRoot, string revision, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(revision switch
            {
                var value when string.Equals(value, CandidateCommit, StringComparison.OrdinalIgnoreCase) => CandidateTree,
                var value when string.Equals(value, IntegratedHead, StringComparison.OrdinalIgnoreCase) => IntegratedTree,
                _ => new string('1', 40)
            });
        public Task<bool> IsAncestorAsync(string repositoryRoot, string ancestorSha, string descendantSha, CancellationToken cancellationToken) =>
            Task.FromResult(IntegratedHeadIsAncestor &&
                            string.Equals(ancestorSha, IntegratedHead, StringComparison.OrdinalIgnoreCase));
        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success("diff"));
        public Task<CommandResult> CommitAsync(string projectPath, string message, IReadOnlyCollection<string> relativePaths, CancellationToken cancellationToken) => Task.FromResult(Success("commit"));
        public Task<CommandResult> StatusAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(new CommandResult
        {
            Status = CommandExecutionStatus.Succeeded,
            StandardOutput = "clean",
            ExitCode = 0
        });
        public async Task<CommandResult> CherryPickAsync(string repositoryRoot, string commitSha, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _cherryPickCalls);
            CherryPickStarted.TrySetResult();
            if (ThrowIndeterminateOnCherryPick)
            {
                throw new CommandProcessOutcomeIndeterminateException(
                    "Injected host Git process termination uncertainty.");
            }
            if (BlockCherryPickUntilCancellation)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    CherryPickCancellationObserved.TrySetResult();
                    throw;
                }
            }
            else
            {
                await Task.Delay(50, cancellationToken);
            }
            Head = IntegratedHead;
            return Success("cherry-pick");
        }
        public Task<CommandResult> AbortCherryPickAsync(string repositoryRoot, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _abortCherryPickCalls);
            return Task.FromResult(Success("abort"));
        }
        private static CommandResult Success(string arguments) => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "git",
            Arguments = arguments,
            ExitCode = 0
        };
    }

    private sealed class CountingWorkspaceManager : IWorkspaceManager
    {
        private readonly object _sync = new();
        private int _deleteCalls;
        private int _unfencedDeleteCalls;
        private int _archiveCalls;
        private int _unfencedArchiveCalls;
        private int _finalizationCalls;
        private int _quarantineCalls;
        private readonly List<(WorkspaceHandle Workspace, AgentJournalExecutionLease Lease)> _fencedDeletes = [];
        private readonly List<(WorkspaceHandle Workspace, AgentJournalExecutionLease Lease)> _fencedArchives = [];
        private readonly List<(AgentRunExecutionContext Context, AgentJournalExecutionLease Lease)> _finalizations = [];
        private readonly List<(AgentRunExecutionContext Context, AgentJournalExecutionLease Lease, string ReasonCode)> _quarantines = [];

        public int DeleteCalls => Volatile.Read(ref _deleteCalls);
        public int UnfencedDeleteCalls => Volatile.Read(ref _unfencedDeleteCalls);
        public int ArchiveCalls => Volatile.Read(ref _archiveCalls);
        public int UnfencedArchiveCalls => Volatile.Read(ref _unfencedArchiveCalls);
        public int FinalizationCalls => Volatile.Read(ref _finalizationCalls);
        public int QuarantineCalls => Volatile.Read(ref _quarantineCalls);
        public Exception? FencedDeleteFailure { get; init; }
        public Exception? FencedArchiveFailure { get; init; }
        public Exception? FinalizationFailure { get; init; }
        public Exception? QuarantineFailure { get; init; }
        public Func<int, Exception?>? QuarantineFailureFactory { get; init; }
        public Action? QuarantineObserver { get; init; }
        public WorkspaceRunFinalizationResult FinalizationResult { get; init; } = WorkspaceRunFinalizationResult.NoWorkspace;
        public WorkspaceRunFinalizationResult QuarantineResult { get; init; } = WorkspaceRunFinalizationResult.NoWorkspace;
        public IReadOnlyList<(WorkspaceHandle Workspace, AgentJournalExecutionLease Lease)> FencedDeletes
        {
            get
            {
                lock (_sync) return _fencedDeletes.ToArray();
            }
        }
        public IReadOnlyList<(WorkspaceHandle Workspace, AgentJournalExecutionLease Lease)> FencedArchives
        {
            get
            {
                lock (_sync) return _fencedArchives.ToArray();
            }
        }
        public IReadOnlyList<(AgentRunExecutionContext Context, AgentJournalExecutionLease Lease)> Finalizations
        {
            get
            {
                lock (_sync) return _finalizations.ToArray();
            }
        }
        public IReadOnlyList<(AgentRunExecutionContext Context, AgentJournalExecutionLease Lease, string ReasonCode)> Quarantines
        {
            get
            {
                lock (_sync) return _quarantines.ToArray();
            }
        }

        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(Guid runId, string sourcePath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _deleteCalls);
            Interlocked.Increment(ref _unfencedDeleteCalls);
            return Task.CompletedTask;
        }

        public Task DeleteWorkspaceAsync(
            WorkspaceHandle workspace,
            AgentJournalExecutionLease lease,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _deleteCalls);
            lock (_sync) _fencedDeletes.Add((workspace, lease));
            return FencedDeleteFailure is null
                ? Task.CompletedTask
                : Task.FromException(FencedDeleteFailure);
        }
        public Task ArchiveWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _archiveCalls);
            Interlocked.Increment(ref _unfencedArchiveCalls);
            return Task.CompletedTask;
        }

        public Task ArchiveWorkspaceAsync(
            WorkspaceHandle workspace,
            AgentJournalExecutionLease lease,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _archiveCalls);
            lock (_sync) _fencedArchives.Add((workspace, lease));
            return FencedArchiveFailure is null
                ? Task.CompletedTask
                : Task.FromException(FencedArchiveFailure);
        }

        public Task<WorkspaceRunFinalizationResult> FinalizeRunWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            AgentJournalExecutionLease lease,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _finalizationCalls);
            lock (_sync) _finalizations.Add((executionContext, lease));
            return FinalizationFailure is null
                ? Task.FromResult(FinalizationResult)
                : Task.FromException<WorkspaceRunFinalizationResult>(FinalizationFailure);
        }

        public Task<WorkspaceRunFinalizationResult> QuarantineRunWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            AgentJournalExecutionLease lease,
            string reasonCode,
            CancellationToken cancellationToken)
        {
            QuarantineObserver?.Invoke();
            var call = Interlocked.Increment(ref _quarantineCalls);
            lock (_sync) _quarantines.Add((executionContext, lease, reasonCode));
            var failure = QuarantineFailureFactory?.Invoke(call) ?? QuarantineFailure;
            return failure is null
                ? Task.FromResult(QuarantineResult)
                : Task.FromException<WorkspaceRunFinalizationResult>(failure);
        }
    }

    private sealed class RecordingLlmRunFinalizationStore : ILlmRunFinalizationStore
    {
        private readonly object _sync = new();
        private readonly List<LlmEntry> _operations = [];
        private int _convergenceCalls;

        public Action? ConvergenceObserver { get; init; }
        public int ConvergenceCalls => Volatile.Read(ref _convergenceCalls);

        public IReadOnlyList<LlmOperationStatus> Statuses
        {
            get
            {
                lock (_sync)
                    return _operations.Select(operation => operation.Status).ToArray();
            }
        }

        public void SeedOperation(LlmOperationStatus status)
        {
            if (status is not (LlmOperationStatus.Prepared or LlmOperationStatus.Dispatched or LlmOperationStatus.RawObserved))
                throw new ArgumentOutOfRangeException(nameof(status), "Only unfinished LLM operations can be seeded.");
            lock (_sync)
                _operations.Add(new LlmEntry(status));
        }

        public Task<RunAttemptLlmOperationConvergence> ConvergeRunAttemptLlmOperationsAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(lease);
            if (runAttemptId == Guid.Empty)
                throw new ArgumentException("RunAttemptId must not be empty.", nameof(runAttemptId));

            RunAttemptLlmOperationConvergence result;
            lock (_sync)
            {
                var preparedFailed = 0;
                var dispatchedManual = 0;
                var rawObservedManual = 0;
                var existingFinalizationFailure = 0;
                var existingManual = 0;
                foreach (var operation in _operations)
                {
                    switch (operation.Status)
                    {
                        case LlmOperationStatus.Prepared:
                            operation.Status = LlmOperationStatus.Failed;
                            operation.FinalizationFailure = true;
                            preparedFailed++;
                            break;
                        case LlmOperationStatus.Dispatched:
                            operation.Status = LlmOperationStatus.ManualRecovery;
                            dispatchedManual++;
                            break;
                        case LlmOperationStatus.RawObserved:
                            operation.Status = LlmOperationStatus.ManualRecovery;
                            rawObservedManual++;
                            break;
                        case LlmOperationStatus.Failed when operation.FinalizationFailure:
                            existingFinalizationFailure++;
                            break;
                        case LlmOperationStatus.ManualRecovery:
                            existingManual++;
                            break;
                    }
                }

                result = new RunAttemptLlmOperationConvergence(
                    preparedFailed,
                    dispatchedManual,
                    rawObservedManual,
                    existingFinalizationFailure,
                    existingManual);
            }

            Interlocked.Increment(ref _convergenceCalls);
            ConvergenceObserver?.Invoke();
            return Task.FromResult(result);
        }

        private sealed class LlmEntry(LlmOperationStatus status)
        {
            public LlmOperationStatus Status { get; set; } = status;
            public bool FinalizationFailure { get; set; }
        }
    }

    private sealed class RecordingDeveloperSessionRunFinalizationStore : IDeveloperSessionRunFinalizationStore
    {
        private readonly object _sync = new();
        private readonly List<DeveloperSessionEntry> _sessions = [];
        private int _convergenceCalls;

        public Action? ConvergenceObserver { get; init; }
        public int ConvergenceCalls => Volatile.Read(ref _convergenceCalls);

        public IReadOnlyList<DeveloperSessionCheckpointState> States
        {
            get
            {
                lock (_sync)
                    return _sessions.Select(session => session.State).ToArray();
            }
        }

        public void SeedSession(DeveloperSessionCheckpointState state)
        {
            if (state is not (DeveloperSessionCheckpointState.Prepared or
                DeveloperSessionCheckpointState.Materialized))
                throw new ArgumentOutOfRangeException(
                    nameof(state),
                    "Only unfinished Developer sessions can be seeded.");
            lock (_sync)
                _sessions.Add(new DeveloperSessionEntry(state));
        }

        public Task<RunAttemptDeveloperSessionConvergence> ConvergeRunAttemptDeveloperSessionsAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(lease);
            if (runAttemptId == Guid.Empty)
                throw new ArgumentException("RunAttemptId must not be empty.", nameof(runAttemptId));

            RunAttemptDeveloperSessionConvergence result;
            lock (_sync)
            {
                var preparedAborted = 0;
                var materializedManual = 0;
                var existingFinalizationAbort = 0;
                var existingManual = 0;
                foreach (var session in _sessions)
                {
                    switch (session.State)
                    {
                        case DeveloperSessionCheckpointState.Prepared:
                            session.State = DeveloperSessionCheckpointState.Aborted;
                            session.FinalizationAbort = true;
                            preparedAborted++;
                            break;
                        case DeveloperSessionCheckpointState.Materialized:
                            session.State = DeveloperSessionCheckpointState.ManualRecovery;
                            materializedManual++;
                            break;
                        case DeveloperSessionCheckpointState.Aborted when session.FinalizationAbort:
                            existingFinalizationAbort++;
                            break;
                        case DeveloperSessionCheckpointState.ManualRecovery:
                            existingManual++;
                            break;
                    }
                }

                result = new RunAttemptDeveloperSessionConvergence(
                    preparedAborted,
                    materializedManual,
                    existingFinalizationAbort,
                    existingManual);
            }

            Interlocked.Increment(ref _convergenceCalls);
            ConvergenceObserver?.Invoke();
            return Task.FromResult(result);
        }

        private sealed class DeveloperSessionEntry(DeveloperSessionCheckpointState state)
        {
            public DeveloperSessionCheckpointState State { get; set; } = state;
            public bool FinalizationAbort { get; set; }
        }
    }
    private sealed class RecordingApprovalJournalRepository : IActionJournalRepository
    {
        private readonly object _sync = new();
        private readonly Dictionary<Guid, NodeExecutionDefinition> _nodes = [];
        private readonly Dictionary<Guid, OperationEntry> _operations = [];
        private RunAttemptDefinition? _definition;
        private RunAttemptStatus _status = RunAttemptStatus.Running;
        private RunAttemptStatus? _finalizationTarget;
        private DateTimeOffset? _startedAt;
        private DateTimeOffset? _deadlineAt;
        private VerifiedActionOutput? _verifiedOutputOverride;
        public RunAttemptStatus Status { get { lock (_sync) return _status; } }
        public RunAttemptStatus? FinalizationTarget { get { lock (_sync) return _finalizationTarget; } }
        public int TransientTransitionFailuresRemaining { get; set; }
        public ActionOperationStatus? RejectNextActionTransitionTarget { get; set; }
        public bool RejectNextInitialDispatchWithDeadlineExceeded { get; set; }
        public bool RejectNextIdempotentDispatchWithDeadlineExceeded { get; set; }
        public TaskCompletionSource TransientTransitionFailureObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ActionTransitionRejected { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(ActionJournalLease Lease, Guid RunAttemptId, RunAttemptFinalization Finalization)> Finalizations { get; } = [];
        public List<(ActionJournalLease Lease, Guid RunAttemptId, RunAttemptTransition Transition)> Transitions { get; } = [];
        public List<(ActionJournalLease Lease, NodeExecutionDefinition Definition)> PreparedNodes { get; } = [];
        public List<(ActionJournalLease Lease, ActionOperationDefinition Definition)> PreparedOperations { get; } = [];
        public List<(ActionJournalLease Lease, Guid OperationId, ActionOperationStatus FromStatus, ActionOperationTransition Transition)> ActionTransitions { get; } = [];

        public ActionOperationHandle? ActionHandle
        {
            get
            {
                lock (_sync)
                {
                    var entry = _operations.Values.SingleOrDefault();
                    return entry is null ? null : entry.ToHandle();
                }
            }
        }

        public string? ExternalIdentity
        {
            get { lock (_sync) return _operations.Values.SingleOrDefault()?.ExternalIdentity; }
        }

        public string? OutputHash
        {
            get { lock (_sync) return _operations.Values.SingleOrDefault()?.OutputHash; }
        }

        public string? VerificationHash
        {
            get { lock (_sync) return _operations.Values.SingleOrDefault()?.VerificationHash; }
        }

        public Guid SeedActionOperation(ActionOperationStatus status)
        {
            lock (_sync)
            {
                if (_definition is null)
                    throw new InvalidOperationException("The run attempt must be prepared before seeding an action operation.");
                var nodeExecutionId = Guid.NewGuid();
                var node = new NodeExecutionDefinition(
                    nodeExecutionId,
                    _definition.RunAttemptId,
                    "test/seeded-node",
                    "command",
                    new string('1', 64),
                    "test-handler/v1");
                _nodes.Add(nodeExecutionId, node);
                var definition = new ActionOperationDefinition(
                    Guid.NewGuid(),
                    nodeExecutionId,
                    "test/seeded-action",
                    "command.dotnet",
                    ActionReplayClass.VerifyThenRetry,
                    new string('2', 64),
                    "test-handler/v1");
                var operation = new OperationEntry(definition)
                {
                    Status = status,
                    EventSequence = status switch
                    {
                        ActionOperationStatus.Prepared => 1,
                        ActionOperationStatus.Dispatched => 2,
                        ActionOperationStatus.Observed => 3,
                        ActionOperationStatus.Verified => 4,
                        _ => 2
                    },
                    DispatchCount = status is ActionOperationStatus.Prepared ? 0 : 1,
                    ExternalIdentity = status is ActionOperationStatus.Prepared ? null : "test:seeded-external-identity",
                    OutputHash = status is ActionOperationStatus.Observed or ActionOperationStatus.Verified
                        ? new string('3', 64)
                        : null,
                    VerificationHash = status is ActionOperationStatus.Verified
                        ? new string('4', 64)
                        : null
                };
                _operations.Add(definition.OperationId, operation);
                return definition.OperationId;
            }
        }

        public void OverrideVerifiedOutput(VerifiedActionOutput output)
        {
            ArgumentNullException.ThrowIfNull(output);
            lock (_sync) _verifiedOutputOverride = output;
        }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<RunAttemptHandle> BeginRunAttemptFinalizationAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            RunAttemptFinalization finalization,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                EnsureKnownRunAttempt(lease, runAttemptId);
                Finalizations.Add((lease, runAttemptId, finalization));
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
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                EnsureKnownRunAttempt(lease, runAttemptId);
                if (_finalizationTarget is null)
                    throw new ActionJournalTransitionException(
                        "Cannot converge action operations before finalization is frozen.");

                var preparedFailed = 0;
                var dispatchedManual = 0;
                var observedManual = 0;
                var existingFinalizationFailure = 0;
                var existingManual = 0;
                foreach (var operation in _operations.Values)
                {
                    switch (operation.Status)
                    {
                        case ActionOperationStatus.Prepared:
                            operation.Status = ActionOperationStatus.Failed;
                            operation.EventSequence++;
                            operation.FailureClass = "run_finalization";
                            operation.RetryDisposition = "not_dispatched";
                            operation.ErrorCode = "run_attempt_finalized_before_dispatch";
                            preparedFailed++;
                            break;
                        case ActionOperationStatus.Dispatched:
                            operation.Status = ActionOperationStatus.ManualRecovery;
                            operation.EventSequence++;
                            operation.FailureClass = "unknown_dispatch";
                            operation.RetryDisposition = "manual_recovery";
                            operation.ErrorCode = "run_finalization_missing_observation";
                            dispatchedManual++;
                            break;
                        case ActionOperationStatus.Observed:
                            operation.Status = ActionOperationStatus.ManualRecovery;
                            operation.EventSequence++;
                            operation.FailureClass = "unverified_observation";
                            operation.RetryDisposition = "manual_recovery";
                            operation.ErrorCode = "run_finalization_observation_unverified";
                            observedManual++;
                            break;
                        case ActionOperationStatus.Failed
                            when string.Equals(operation.FailureClass, "run_finalization", StringComparison.Ordinal) &&
                                 string.Equals(operation.ErrorCode, "run_attempt_finalized_before_dispatch", StringComparison.Ordinal):
                            existingFinalizationFailure++;
                            break;
                        case ActionOperationStatus.ManualRecovery:
                            existingManual++;
                            break;
                    }
                }

                return Task.FromResult(new RunAttemptActionConvergence(
                    preparedFailed,
                    dispatchedManual,
                    observedManual,
                    existingFinalizationFailure,
                    existingManual));
            }
        }

        public Task<RunAttemptHandle> TransitionRunAttemptAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            RunAttemptTransition transition,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                EnsureKnownRunAttempt(lease, runAttemptId);
                Transitions.Add((lease, runAttemptId, transition));
                if (TransientTransitionFailuresRemaining > 0)
                {
                    TransientTransitionFailuresRemaining--;
                    TransientTransitionFailureObserved.TrySetResult();
                    throw new IOException("Injected transient RunAttempt terminal transition failure.");
                }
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

        public Task<RunAttemptHandle> PrepareRunAttemptAsync(
            ActionJournalLease lease,
            RunAttemptDefinition definition,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                _definition ??= definition;
                if (_definition != definition)
                    throw new ActionJournalDeterminismException("RunAttempt definition drifted in the test journal.");
                return Task.FromResult(ToHandle(lease));
            }
        }

        public Task<NodeExecutionHandle> PrepareNodeExecutionAsync(
            ActionJournalLease lease,
            NodeExecutionDefinition definition,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                EnsureKnownRunAttempt(lease, definition.RunAttemptId);
                if (_nodes.TryGetValue(definition.NodeExecutionId, out var existing))
                {
                    if (existing != definition)
                        throw new ActionJournalDeterminismException("NodeExecution definition drifted in the test journal.");
                }
                else
                {
                    if (_nodes.Values.Any(node =>
                            node.RunAttemptId == definition.RunAttemptId &&
                            string.Equals(node.NodeKey, definition.NodeKey, StringComparison.Ordinal)))
                        throw new ActionJournalIntegrityException("Stable NodeKey mapped to a different NodeExecutionId.");
                    _nodes.Add(definition.NodeExecutionId, definition);
                }
                PreparedNodes.Add((lease, definition));
                return Task.FromResult(new NodeExecutionHandle(
                    definition.NodeExecutionId, definition.RunAttemptId, definition.NodeKey, NodeExecutionStatus.Prepared));
            }
        }

        public Task<ActionOperationHandle> PrepareActionOperationAsync(
            ActionJournalLease lease,
            ActionOperationDefinition definition,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (!_nodes.ContainsKey(definition.NodeExecutionId))
                    throw new ActionJournalIntegrityException("Unknown NodeExecution in the test journal.");
                if (_operations.TryGetValue(definition.OperationId, out var existing))
                {
                    if (existing.Definition != definition)
                        throw new ActionJournalDeterminismException("ActionOperation definition drifted in the test journal.");
                }
                else
                {
                    if (_operations.Values.Any(operation =>
                            operation.Definition.NodeExecutionId == definition.NodeExecutionId &&
                            string.Equals(operation.Definition.ActionKey, definition.ActionKey, StringComparison.Ordinal)))
                        throw new ActionJournalIntegrityException("Stable ActionKey mapped to a different OperationId.");
                    existing = new OperationEntry(definition);
                    _operations.Add(definition.OperationId, existing);
                }
                PreparedOperations.Add((lease, definition));
                return Task.FromResult(existing.ToHandle());
            }
        }

        public Task<ActionOperationHandle> TransitionActionOperationAsync(
            ActionJournalLease lease,
            Guid operationId,
            ActionOperationTransition transition,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (!_operations.TryGetValue(operationId, out var current))
                    throw new ActionJournalIntegrityException("Unknown ActionOperation in the test journal.");
                if (RejectNextActionTransitionTarget == transition.TargetStatus)
                {
                    RejectNextActionTransitionTarget = null;
                    ActionTransitionRejected.TrySetResult();
                    throw new ActionJournalLeaseRejectedException("Injected approval ActionOperation lease rejection.");
                }
                if (current.Status == ActionOperationStatus.Prepared &&
                    transition.TargetStatus == ActionOperationStatus.Dispatched &&
                    RejectNextInitialDispatchWithDeadlineExceeded)
                {
                    RejectNextInitialDispatchWithDeadlineExceeded = false;
                    throw new ActionJournalDeadlineExceededException(
                        "Injected durable run-attempt deadline expiry before physical approval Git dispatch.");
                }
                if (current.Status == transition.TargetStatus)
                {
                    if (current.Status == ActionOperationStatus.Dispatched &&
                        RejectNextIdempotentDispatchWithDeadlineExceeded)
                    {
                        RejectNextIdempotentDispatchWithDeadlineExceeded = false;
                        throw new ActionJournalDeadlineExceededException(
                            "Injected durable run-attempt deadline expiry before physical approval Git dispatch.");
                    }
                    EnsureSameIfSpecified(transition.ExternalIdentity, current.ExternalIdentity, nameof(transition.ExternalIdentity));
                    EnsureSameIfSpecified(transition.OutputHash, current.OutputHash, nameof(transition.OutputHash));
                    EnsureSameIfSpecified(transition.OutputRef, current.OutputRef, nameof(transition.OutputRef));
                    EnsureSameIfSpecified(transition.VerificationHash, current.VerificationHash, nameof(transition.VerificationHash));
                    EnsureSameIfSpecified(transition.VerificationRef, current.VerificationRef, nameof(transition.VerificationRef));
                    EnsureSameIfSpecified(transition.FailureClass, current.FailureClass, nameof(transition.FailureClass));
                    EnsureSameIfSpecified(transition.RetryDisposition, current.RetryDisposition, nameof(transition.RetryDisposition));
                    EnsureSameIfSpecified(transition.ErrorCode, current.ErrorCode, nameof(transition.ErrorCode));
                    return Task.FromResult(current.ToHandle());
                }
                if (!IsAllowedActionTransition(current.Status, transition.TargetStatus))
                    throw new ActionJournalTransitionException(
                        $"Cannot transition ActionOperation from {current.Status} to {transition.TargetStatus}.");
                if (transition.TargetStatus == ActionOperationStatus.Observed &&
                    string.IsNullOrWhiteSpace(transition.OutputHash))
                    throw new ArgumentException("Observed transition requires OutputHash.", nameof(transition));
                if (transition.TargetStatus == ActionOperationStatus.Verified)
                {
                    if (string.IsNullOrWhiteSpace(current.OutputHash))
                        throw new ActionJournalTransitionException("Verified transition requires Observed output.");
                    if (string.IsNullOrWhiteSpace(transition.VerificationHash))
                        throw new ArgumentException("Verified transition requires VerificationHash.", nameof(transition));
                }

                var fromStatus = current.Status;
                current.Status = transition.TargetStatus;
                current.EventSequence++;
                if (transition.TargetStatus == ActionOperationStatus.Dispatched)
                {
                    current.DispatchCount++;
                    current.ExternalIdentity = transition.ExternalIdentity ?? current.ExternalIdentity;
                }
                else if (transition.TargetStatus == ActionOperationStatus.Observed)
                {
                    current.OutputHash = transition.OutputHash;
                    current.OutputRef = transition.OutputRef;
                }
                else if (transition.TargetStatus == ActionOperationStatus.Verified)
                {
                    current.VerificationHash = transition.VerificationHash;
                    current.VerificationRef = transition.VerificationRef;
                }
                else if (transition.TargetStatus is ActionOperationStatus.Failed or ActionOperationStatus.ManualRecovery)
                {
                    current.FailureClass = transition.FailureClass;
                    current.RetryDisposition = transition.RetryDisposition;
                    current.ErrorCode = transition.ErrorCode;
                }
                ActionTransitions.Add((lease, operationId, fromStatus, transition));
                return Task.FromResult(current.ToHandle());
            }
        }

        public Task<VerifiedActionOutput?> GetVerifiedOutputAsync(
            Guid operationId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_verifiedOutputOverride is not null)
                    return Task.FromResult<VerifiedActionOutput?>(_verifiedOutputOverride);
                if (!_operations.TryGetValue(operationId, out var operation) ||
                    operation.Status != ActionOperationStatus.Verified ||
                    operation.OutputHash is null ||
                    operation.VerificationHash is null)
                    return Task.FromResult<VerifiedActionOutput?>(null);
                return Task.FromResult<VerifiedActionOutput?>(new VerifiedActionOutput(
                    operationId,
                    operation.OutputHash,
                    operation.OutputRef,
                    operation.VerificationHash,
                    operation.VerificationRef));
            }
        }

        public Task<IReadOnlyList<ActionOperationEvent>> GetEventsAsync(
            Guid operationId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ActionOperationEvent>>([]);

        private static bool IsAllowedActionTransition(ActionOperationStatus current, ActionOperationStatus target) =>
            current switch
            {
                ActionOperationStatus.Prepared => target is ActionOperationStatus.Dispatched or ActionOperationStatus.Failed or ActionOperationStatus.ManualRecovery,
                ActionOperationStatus.Dispatched => target is ActionOperationStatus.Observed or ActionOperationStatus.Failed or ActionOperationStatus.ManualRecovery,
                ActionOperationStatus.Observed => target is ActionOperationStatus.Verified or ActionOperationStatus.Failed or ActionOperationStatus.ManualRecovery,
                ActionOperationStatus.Verified => target == ActionOperationStatus.ManualRecovery,
                _ => false
            };

        private static void EnsureSameIfSpecified(string? requested, string? persisted, string field)
        {
            if (requested is not null && !string.Equals(requested, persisted, StringComparison.Ordinal))
                throw new ActionJournalDeterminismException(
                    $"Idempotent transition changed {field} in the test journal.");
        }

        private void EnsureKnownRunAttempt(ActionJournalLease lease, Guid runAttemptId)
        {
            _definition ??= new RunAttemptDefinition(
                runAttemptId,
                1,
                OperationIdentity.CreateRunId(lease.JobId, 1),
                "approval-test",
                "agent-orchestrator/v1",
                "coding-agent-worker/v1",
            WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
            WriterArtifactSha256: TestWriterArtifactIdentity.Sha256);
            if (_definition.RunAttemptId != runAttemptId)
                throw new ActionJournalIntegrityException("Unknown RunAttempt in the test journal.");
        }

        private RunAttemptHandle ToHandle(ActionJournalLease lease)
        {
            _startedAt ??= DateTimeOffset.UtcNow;
            _deadlineAt ??= _startedAt.Value.AddSeconds(_definition!.MaxRunDurationSeconds);
            return new RunAttemptHandle(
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
                ServerNow = DateTimeOffset.UtcNow
            };
        }

        private sealed class OperationEntry(ActionOperationDefinition definition)
        {
            public ActionOperationDefinition Definition { get; } = definition;
            public ActionOperationStatus Status { get; set; } = ActionOperationStatus.Prepared;
            public int DispatchCount { get; set; }
            public int EventSequence { get; set; }
            public string? ExternalIdentity { get; set; }
            public string? OutputHash { get; set; }
            public string? OutputRef { get; set; }
            public string? VerificationHash { get; set; }
            public string? VerificationRef { get; set; }
            public string? FailureClass { get; set; }
            public string? RetryDisposition { get; set; }
            public string? ErrorCode { get; set; }

            public ActionOperationHandle ToHandle() => new(
                Definition.OperationId,
                Definition.NodeExecutionId,
                Status,
                DispatchCount,
                EventSequence);
        }
    }

    private sealed record CommandApprovalSuspensionCapture(
        AgentJobSnapshot Snapshot,
        AgentJournalExecutionLease Lease,
        AgentCommandApprovalSuspension Request,
        AgentCommandApprovalSuspensionResult Result);

    private sealed record CancellationIdempotencyCapture(
        Guid JobId,
        AgentResourceOwner Owner,
        AgentJobCancellationIdempotency Request);

    private sealed class InMemoryDurableLeaseStore : IAgentJobStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        };
        private readonly object _sync = new();
        private readonly Dictionary<Guid, Entry> _entries = [];
        private readonly Dictionary<string, SubmissionIdempotencyLedgerEntry> _submissionIdempotencyLedger = [];
        private readonly Dictionary<string, CancellationIdempotencyLedgerEntry> _cancellationIdempotencyLedger = [];
        private readonly List<CancellationIdempotencyCapture> _cancellationIdempotencyRequests = [];
        private int _runClaimCount;
        private int _runClaimLimit = int.MaxValue;
        private int _blockNextRunClaim;
        private int _decisionClaimCount;
        private int _blockNextDecisionClaim;
        private readonly TaskCompletionSource _releaseBlockedRunClaim = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseBlockedDecisionClaim = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _nextCreateReturnGate;
        private int _failNextCreate;
        private int _blockNextTerminalLeasedSave;
        private readonly TaskCompletionSource _terminalSaveEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseBlockedTerminalSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SupportsDistributedLeases => true;
        public bool SupportsDurableCancellationIdempotency { get; set; } = true;
        public long HighestFencingToken { get; private set; }
        public int SaveLeasedCalls { get; private set; }
        public int FailedSaveLeasedCalls { get; private set; }
        public TaskCompletionSource TerminalSaveEntered => _terminalSaveEntered;
        private int _renewLeaseCalls;
        public int RenewLeaseCalls => Volatile.Read(ref _renewLeaseCalls);
        public int RunClaimCount
        {
            get
            {
                lock (_sync) return _runClaimCount;
            }
        }
        public TaskCompletionSource RunClaimEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RunClaimCancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DecisionClaimEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DecisionClaimCancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DecisionClaimCount => Volatile.Read(ref _decisionClaimCount);
        private readonly List<string> _saveHistory = [];
        private Func<AgentJobSnapshot, bool>? _failNextLeasedSave;
        private int _injectedSaveFailures;
        private int _failNextCommandApprovalSuspension;
        private int _commandApprovalSuspensionCalls;
        private int _awaitingApprovalSaveLeasedCalls;
        private int _failNextCancellationRequest;
        private int _completeBeforeNextCancellationRequest;
        private int _cancellationRequestCalls;
        private readonly List<CommandApprovalSuspensionCapture> _commandApprovalSuspensions = [];
        public int InjectedSaveFailures => Volatile.Read(ref _injectedSaveFailures);
        public int CommandApprovalSuspensionCalls => Volatile.Read(ref _commandApprovalSuspensionCalls);
        public int AwaitingApprovalSaveLeasedCalls => Volatile.Read(ref _awaitingApprovalSaveLeasedCalls);
        public int CancellationRequestCalls => Volatile.Read(ref _cancellationRequestCalls);
        public int SubmissionIdempotencyLedgerCount
        {
            get
            {
                lock (_sync) return _submissionIdempotencyLedger.Count;
            }
        }
        public int CancellationIdempotencyLedgerCount
        {
            get
            {
                lock (_sync) return _cancellationIdempotencyLedger.Count;
            }
        }
        public IReadOnlyList<CancellationIdempotencyCapture> CancellationIdempotencyRequests
        {
            get
            {
                lock (_sync) return _cancellationIdempotencyRequests.ToArray();
            }
        }
        public IReadOnlyList<CommandApprovalSuspensionCapture> CommandApprovalSuspensions
        {
            get
            {
                lock (_sync) return _commandApprovalSuspensions.ToArray();
            }
        }

        public void FailNextLeasedSave(Func<AgentJobSnapshot, bool> predicate)
        {
            ArgumentNullException.ThrowIfNull(predicate);
            lock (_sync) _failNextLeasedSave = predicate;
        }

        public void FailNextCommandApprovalSuspension() =>
            Volatile.Write(ref _failNextCommandApprovalSuspension, 1);

        public void FailNextCancellationRequest() =>
            Volatile.Write(ref _failNextCancellationRequest, 1);

        public void CompleteBeforeNextCancellationRequest() =>
            Volatile.Write(ref _completeBeforeNextCancellationRequest, 1);

        public void FailNextCreate() => Volatile.Write(ref _failNextCreate, 1);
        public void LimitRunClaims(int maximum) => Volatile.Write(ref _runClaimLimit, maximum);
        public void ResumeRunClaims() => Volatile.Write(ref _runClaimLimit, int.MaxValue);
        public void DelayNextCreateReturnUntil(Task gate)
        {
            ArgumentNullException.ThrowIfNull(gate);
            if (Interlocked.CompareExchange(ref _nextCreateReturnGate, gate, null) is not null)
                throw new InvalidOperationException("A create-return gate is already configured.");
        }
        public void BlockNextRunClaim() => Volatile.Write(ref _blockNextRunClaim, 1);
        public void ReleaseBlockedRunClaim() => _releaseBlockedRunClaim.TrySetResult();
        public void BlockNextDecisionClaim() => Volatile.Write(ref _blockNextDecisionClaim, 1);
        public void ReleaseBlockedDecisionClaim() => _releaseBlockedDecisionClaim.TrySetResult();

        public bool HasActiveLease(Guid jobId)
        {
            lock (_sync)
                return _entries.TryGetValue(jobId, out var entry) && entry.LeaseOwner is not null;
        }

        public void MakeNextAttemptDue(Guid jobId)
        {
            lock (_sync)
            {
                if (!_entries.TryGetValue(jobId, out var entry))
                    throw new InvalidOperationException($"Unknown job {jobId}.");
                if (entry.Snapshot.Job.NextAttemptAt is null)
                    throw new InvalidOperationException($"Job {jobId} does not have a delayed next attempt.");
                entry.Snapshot.Job.NextAttemptAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1);
            }
        }

        public bool HasEvent(Guid jobId, string eventType)
        {
            lock (_sync)
                return _entries.TryGetValue(jobId, out var entry) &&
                       entry.Snapshot.Events.Any(item => item.Progress.EventType == eventType);
        }

        public string GetDiagnostics(Guid jobId)
        {
            lock (_sync)
            {
                if (!_entries.TryGetValue(jobId, out var entry))
                    return $"missing; save calls={SaveLeasedCalls}; history=[{string.Join(" | ", _saveHistory)}]";

                return $"status={entry.Snapshot.Job.Status}; sequence={entry.Snapshot.Job.LastEventSequence}; " +
                       $"lease={entry.LeaseOwner ?? "<none>"}/{entry.FencingToken}; expires={entry.LeaseExpiresAt:O}; " +
                       $"save calls={SaveLeasedCalls}; history=[{string.Join(" | ", _saveHistory)}]";
            }
        }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken)
        {
            lock (_sync)
                return Task.FromResult<IReadOnlyList<AgentJobSnapshot>>(_entries.Values.Select(ToSnapshot).ToArray());
        }

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            lock (_sync)
                return Task.FromResult(_entries.TryGetValue(jobId, out var entry) ? ToSnapshot(entry) : null);
        }

        public Task<IReadOnlyList<AgentJobEvent>> LoadEventsAsync(Guid jobId, long afterSequence, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (!_entries.TryGetValue(jobId, out var entry))
                    return Task.FromResult<IReadOnlyList<AgentJobEvent>>([]);
                return Task.FromResult<IReadOnlyList<AgentJobEvent>>(
                    entry.Snapshot.Events.Where(item => item.Sequence > afterSequence).Select(Clone).ToArray());
            }
        }

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (_entries.TryGetValue(snapshot.Job.JobId, out var existing) &&
                    existing.LeaseOwner is not null && existing.LeaseExpiresAt > DateTimeOffset.UtcNow)
                    throw new InvalidOperationException("Cannot overwrite an actively leased job without its fencing token.");
                _entries[snapshot.Job.JobId] = new Entry(Clone(snapshot));
            }
            return Task.CompletedTask;
        }

        public Task<bool> TryCreateAsync(AgentJobSnapshot snapshot, int maxActiveJobs, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                var active = _entries.Values.Count(entry => entry.Snapshot.Job.Status is AgentJobStatus.Queued or AgentJobStatus.Running);
                if (active >= maxActiveJobs || _entries.ContainsKey(snapshot.Job.JobId)) return Task.FromResult(false);
                _entries.Add(snapshot.Job.JobId, new Entry(Clone(snapshot)));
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

        public async Task<AgentJobCreateResult> TryCreateIdempotentAsync(
            AgentJobSnapshot snapshot,
            int maxActiveJobs,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref _failNextCreate, 0) == 1)
                throw new IOException("Injected durable create failure before transaction commit.");

            AgentJobCreateResult result;
            lock (_sync)
            {
                if (snapshot.Idempotency is { } idempotency &&
                    _submissionIdempotencyLedger.TryGetValue(idempotency.KeyHash, out var existing))
                {
                    if (!string.Equals(existing.RequestHash, idempotency.RequestHash, StringComparison.Ordinal))
                        return AgentJobCreateResult.Conflict();
                    if (!_entries.TryGetValue(existing.JobId, out var replayedEntry))
                        throw new InvalidOperationException("Submission idempotency ledger references a missing job.");
                    return AgentJobCreateResult.Replayed(ToSnapshot(replayedEntry));
                }

                if (snapshot.Job.ParentJobId is { } parentJobId)
                {
                    var successors = _entries.Values
                        .Where(entry => entry.Snapshot.Job.ParentJobId == parentJobId)
                        .ToArray();
                    if (successors.Length > 1)
                    {
                        throw new InvalidOperationException(
                            "Persisted retry lineage contains multiple direct successors.");
                    }
                    if (successors.Length == 1)
                        return AgentJobCreateResult.SuccessorExists(ToSnapshot(successors[0]));
                }

                var active = _entries.Values.Count(entry =>
                    entry.Snapshot.Job.Status is AgentJobStatus.Queued or AgentJobStatus.Running);
                if (active >= maxActiveJobs || _entries.ContainsKey(snapshot.Job.JobId))
                    return AgentJobCreateResult.CapacityExceeded();

                var createdEntry = new Entry(Clone(snapshot));
                _entries.Add(snapshot.Job.JobId, createdEntry);
                if (snapshot.Idempotency is { } createdIdempotency)
                {
                    _submissionIdempotencyLedger.Add(
                        createdIdempotency.KeyHash,
                        new SubmissionIdempotencyLedgerEntry(
                            createdIdempotency.RequestHash,
                            snapshot.Job.JobId));
                }
                result = AgentJobCreateResult.Created(ToSnapshot(createdEntry));
            }

            var gate = Interlocked.Exchange(ref _nextCreateReturnGate, null);
            if (gate is not null)
                await gate.WaitAsync(cancellationToken);
            return result;
        }

        public async Task<AgentJobLease?> TryClaimNextAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _blockNextRunClaim, 0) == 1)
            {
                RunClaimEntered.TrySetResult();
                using var registration = cancellationToken.Register(
                    () => RunClaimCancellationObserved.TrySetResult());
                // Deliberately ignore cancellation to model a SQL command that completes after host drain begins.
                await _releaseBlockedRunClaim.Task;
            }

            lock (_sync)
            {
                if (_runClaimCount >= Volatile.Read(ref _runClaimLimit))
                    return null;

                var now = DateTimeOffset.UtcNow;
                var entry = _entries.Values
                    .Where(candidate =>
                        (candidate.LeaseOwner is null || candidate.LeaseExpiresAt <= now) &&
                        candidate.Snapshot.Job.Status is AgentJobStatus.Queued or AgentJobStatus.Running &&
                        (candidate.CancellationRequested ||
                         candidate.Snapshot.Job.NextAttemptAt is null ||
                         candidate.Snapshot.Job.NextAttemptAt <= now))
                    .OrderBy(candidate => candidate.Snapshot.Job.CreatedAt)
                    .FirstOrDefault();
                if (entry is null) return null;

                _runClaimCount++;
                entry.LeaseOwner = leaseOwner;
                entry.LeaseExpiresAt = now + leaseDuration;
                entry.FencingToken++;
                entry.Snapshot.Job.NextAttemptAt = null;
                HighestFencingToken = Math.Max(HighestFencingToken, entry.FencingToken);
                return new AgentJobLease(
                    ToSnapshot(entry), leaseOwner, entry.FencingToken, entry.LeaseExpiresAt, entry.CancellationRequested);
            }
        }

        public Task<bool> TrySubmitDecisionAsync(
            AgentJobSnapshot snapshot,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                var now = DateTimeOffset.UtcNow;
                if (!_entries.TryGetValue(snapshot.Job.JobId, out var entry) ||
                    entry.Snapshot.Job.Status != AgentJobStatus.AwaitingApproval ||
                    (entry.LeaseOwner is not null && entry.LeaseExpiresAt > now) ||
                    snapshot.Job.Status is not (AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting))
                    return Task.FromResult(false);

                entry.Snapshot = Clone(snapshot);
                entry.LeaseOwner = null;
                entry.LeaseExpiresAt = DateTimeOffset.MinValue;
                return Task.FromResult(true);
            }
        }

        public Task<AgentJobLease?> TryBeginDecisionAsync(
            AgentJobSnapshot snapshot,
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                var now = DateTimeOffset.UtcNow;
                if (!_entries.TryGetValue(snapshot.Job.JobId, out var entry) ||
                    entry.Snapshot.Job.Status != AgentJobStatus.AwaitingApproval ||
                    (entry.LeaseOwner is not null && entry.LeaseExpiresAt > now) ||
                    snapshot.Job.Status is not (AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting))
                    return Task.FromResult<AgentJobLease?>(null);

                entry.Snapshot = Clone(snapshot);
                return Task.FromResult<AgentJobLease?>(Claim(entry, leaseOwner, leaseDuration, now));
            }
        }

        public Task<AgentJobLease?> TryClaimDecisionAsync(
            Guid jobId,
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                var now = DateTimeOffset.UtcNow;
                if (!_entries.TryGetValue(jobId, out var entry) || !CanClaimDecision(entry, now))
                    return Task.FromResult<AgentJobLease?>(null);
                return Task.FromResult<AgentJobLease?>(Claim(entry, leaseOwner, leaseDuration, now));
            }
        }

        public async Task<AgentJobLease?> TryClaimNextDecisionAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _blockNextDecisionClaim, 0) == 1)
            {
                DecisionClaimEntered.TrySetResult();
                using var registration = cancellationToken.Register(
                    () => DecisionClaimCancellationObserved.TrySetResult());
                // Deliberately ignore cancellation to model a SQL command that completes after host admission closes.
                await _releaseBlockedDecisionClaim.Task;
            }

            lock (_sync)
            {
                var now = DateTimeOffset.UtcNow;
                var entry = _entries.Values
                    .Where(candidate => CanClaimDecision(candidate, now))
                    .OrderBy(candidate => candidate.Snapshot.Job.CreatedAt)
                    .FirstOrDefault();
                if (entry is null)
                    return null;
                Interlocked.Increment(ref _decisionClaimCount);
                return Claim(entry, leaseOwner, leaseDuration, now);
            }
        }

        private bool CanClaimDecision(Entry entry, DateTimeOffset now) =>
            entry.Snapshot.Job.Status is AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting &&
            (entry.LeaseOwner is null || entry.LeaseExpiresAt <= now);

        private AgentJobLease Claim(Entry entry, string leaseOwner, TimeSpan leaseDuration, DateTimeOffset now)
        {
            entry.LeaseOwner = leaseOwner;
            entry.LeaseExpiresAt = now + leaseDuration;
            entry.FencingToken++;
            HighestFencingToken = Math.Max(HighestFencingToken, entry.FencingToken);
            return new AgentJobLease(ToSnapshot(entry), leaseOwner, entry.FencingToken, entry.LeaseExpiresAt, entry.CancellationRequested);
        }

        public AgentJobLease ForceTakeover(Guid jobId, string leaseOwner, TimeSpan leaseDuration)
        {
            lock (_sync)
            {
                if (!_entries.TryGetValue(jobId, out var entry))
                    throw new InvalidOperationException($"Unknown job {jobId}.");

                return Claim(entry, leaseOwner, leaseDuration, DateTimeOffset.UtcNow);
            }
        }

        public void ExpireLease(Guid jobId)
        {
            lock (_sync)
            {
                if (!_entries.TryGetValue(jobId, out var entry))
                    throw new InvalidOperationException($"Unknown job {jobId}.");
                entry.LeaseOwner = null;
                entry.LeaseExpiresAt = DateTimeOffset.MinValue;
            }
        }
        public Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(
            Guid jobId,
            string leaseOwner,
            long fencingToken,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _renewLeaseCalls);
            lock (_sync)
            {
                var now = DateTimeOffset.UtcNow;
                if (!_entries.TryGetValue(jobId, out var entry) ||
                    entry.LeaseOwner != leaseOwner || entry.FencingToken != fencingToken || entry.LeaseExpiresAt <= now)
                    return Task.FromResult(AgentJobLeaseRenewalStatus.Lost);
                entry.LeaseExpiresAt = now + leaseDuration;
                return Task.FromResult(entry.CancellationRequested
                    ? AgentJobLeaseRenewalStatus.CancellationRequested
                    : AgentJobLeaseRenewalStatus.Renewed);
            }
        }

        public void BlockNextTerminalLeasedSave() =>
            Interlocked.Exchange(ref _blockNextTerminalLeasedSave, 1);

        public void ReleaseBlockedTerminalSave() =>
            _releaseBlockedTerminalSave.TrySetResult();

        public async Task<bool> SaveLeasedAsync(
            AgentJobSnapshot snapshot,
            string leaseOwner,
            long fencingToken,
            bool releaseLease,
            CancellationToken cancellationToken)
        {
            if (snapshot.Job.IsTerminal &&
                Interlocked.Exchange(ref _blockNextTerminalLeasedSave, 0) == 1)
            {
                _terminalSaveEntered.TrySetResult();
                await _releaseBlockedTerminalSave.Task.WaitAsync(cancellationToken);
            }

            lock (_sync)
            {
                SaveLeasedCalls++;
                if (snapshot.Job.Status == AgentJobStatus.AwaitingApproval)
                    Interlocked.Increment(ref _awaitingApprovalSaveLeasedCalls);
                var now = DateTimeOffset.UtcNow;
                if (!_entries.TryGetValue(snapshot.Job.JobId, out var entry) ||
                    entry.LeaseOwner != leaseOwner || entry.FencingToken != fencingToken || entry.LeaseExpiresAt <= now)
                {
                    FailedSaveLeasedCalls++;
                    _saveHistory.Add($"FAIL:{snapshot.Job.Status}/seq={snapshot.Job.LastEventSequence}/release={releaseLease}/owner={leaseOwner}/token={fencingToken}");
                    return false;
                }

                if (_failNextLeasedSave?.Invoke(snapshot) == true)
                {
                    _failNextLeasedSave = null;
                    entry.LeaseOwner = null;
                    entry.LeaseExpiresAt = DateTimeOffset.MinValue;
                    Interlocked.Increment(ref _injectedSaveFailures);
                    _saveHistory.Add($"THROW:{snapshot.Job.Status}/seq={snapshot.Job.LastEventSequence}/release={releaseLease}/owner={leaseOwner}/token={fencingToken}");
                    throw new IOException("Injected durable Job snapshot persistence failure after RunAttempt became terminal.");
                }

                entry.Snapshot = Clone(snapshot);
                _saveHistory.Add($"OK:{snapshot.Job.Status}/seq={snapshot.Job.LastEventSequence}/release={releaseLease}/owner={leaseOwner}/token={fencingToken}");
                entry.CancellationRequested |= snapshot.Job.CancellationRequested;
                entry.Snapshot.Job.CancellationRequested = entry.CancellationRequested;
                if (releaseLease)
                {
                    entry.LeaseOwner = null;
                    entry.LeaseExpiresAt = DateTimeOffset.MinValue;
                }
                return true;
            }
        }

        public Task<AgentCommandApprovalSuspensionResult> SuspendForCommandApprovalAsync(
            AgentJobSnapshot snapshot,
            AgentJournalExecutionLease lease,
            AgentCommandApprovalSuspension request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _commandApprovalSuspensionCalls);
            if (Interlocked.Exchange(ref _failNextCommandApprovalSuspension, 0) == 1)
                throw new IOException("Injected atomic command approval suspension failure.");

            lock (_sync)
            {
                var now = DateTimeOffset.UtcNow;
                if (!_entries.TryGetValue(snapshot.Job.JobId, out var entry) ||
                    entry.LeaseOwner != lease.LeaseOwner ||
                    entry.FencingToken != lease.FencingToken ||
                    entry.LeaseExpiresAt <= now)
                {
                    throw new AgentJobLeaseLostException(snapshot.Job.JobId, lease.FencingToken);
                }
                if (snapshot.Job.Status != AgentJobStatus.AwaitingApproval ||
                    snapshot.Job.RunStatus != AgentRunStatus.AwaitingApproval ||
                    snapshot.Job.WaitState?.Kind != AgentJobWaitKind.CommandExecution ||
                    snapshot.Job.IsTerminal ||
                    lease.JobId != snapshot.Job.JobId ||
                    lease.AttemptNo != snapshot.Job.Attempt ||
                    lease.RunId != OperationIdentity.CreateRunId(lease.JobId, lease.AttemptNo) ||
                    lease.RunAttemptId != OperationIdentity.CreateRunAttemptId(lease.JobId, lease.AttemptNo))
                {
                    throw new ActionJournalIntegrityException(
                        "The command approval suspension did not match the active test Job/RunAttempt identity.");
                }

                var result = new AgentCommandApprovalSuspensionResult(
                    request.ApprovalId,
                    request.OperationId,
                    now,
                    now + request.ApprovalDuration,
                    IdempotentReplay: false);
                entry.Snapshot = Clone(snapshot);
                entry.CancellationRequested |= snapshot.Job.CancellationRequested;
                entry.Snapshot.Job.CancellationRequested = entry.CancellationRequested;
                entry.LeaseOwner = null;
                entry.LeaseExpiresAt = DateTimeOffset.MinValue;
                _commandApprovalSuspensions.Add(new CommandApprovalSuspensionCapture(
                    Clone(snapshot),
                    lease,
                    request,
                    result));
                return Task.FromResult(result);
            }
        }

        public async Task<bool> RequestCancellationAsync(Guid jobId, CancellationToken cancellationToken) =>
            (await RequestCancellationAsync(
                jobId,
                AgentResourceOwner.LocalDevelopment,
                null,
                cancellationToken)).WasAccepted;

        public Task<AgentJobCancellationResult> RequestCancellationAsync(
            Guid jobId,
            AgentJobCancellationIdempotency? idempotency,
            CancellationToken cancellationToken) =>
            RequestCancellationAsync(
                jobId,
                AgentResourceOwner.LocalDevelopment,
                idempotency,
                cancellationToken);

        public Task<AgentJobCancellationResult> RequestCancellationAsync(
            Guid jobId,
            AgentResourceOwner owner,
            AgentJobCancellationIdempotency? idempotency,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _cancellationRequestCalls);
            if (Interlocked.Exchange(ref _failNextCancellationRequest, 0) == 1)
                throw new IOException("Injected durable cancellation request failure.");

            var completeBeforeRequest =
                Interlocked.Exchange(ref _completeBeforeNextCancellationRequest, 0) == 1;
            lock (_sync)
            {
                if (idempotency is not null)
                {
                    _cancellationIdempotencyRequests.Add(new CancellationIdempotencyCapture(
                        jobId,
                        owner,
                        idempotency));
                    if (_cancellationIdempotencyLedger.TryGetValue(idempotency.KeyHash, out var existing))
                    {
                        if (existing.JobId != jobId ||
                            !string.Equals(existing.RequestHash, idempotency.RequestHash, StringComparison.Ordinal))
                        {
                            throw new AgentJobCancellationIdempotencyConflictException(jobId);
                        }

                        return Task.FromResult(AgentJobCancellationResult.ExactReplay(
                            existing.InitialResult.RequestId,
                            existing.InitialResult.JobStatus,
                            existing.InitialResult.JobUpdatedAt));
                    }
                }

                AgentJobCancellationResult result;
                if (!_entries.TryGetValue(jobId, out var entry) || entry.Snapshot.Owner != owner)
                {
                    result = AgentJobCancellationResult.NotFound();
                }
                else
                {
                    if (entry.Snapshot.Job.Status is
                        AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting)
                    {
                        throw new AgentJobCancellationConflictException(jobId);
                    }

                    if (entry.Snapshot.Job.IsTerminal)
                    {
                        result = AgentJobCancellationResult.TerminalReplay(
                            jobStatus: entry.Snapshot.Job.Status);
                    }
                    else if (completeBeforeRequest)
                    {
                        var completedAt = DateTimeOffset.UtcNow;
                        var sequence = entry.Snapshot.Job.LastEventSequence + 1;
                        entry.Snapshot.Job.Status = AgentJobStatus.Succeeded;
                        entry.Snapshot.Job.RunStatus = AgentRunStatus.Succeeded;
                        entry.Snapshot.Job.CurrentMessage = "replacement worker completed before cancellation";
                        entry.Snapshot.Job.Result = new AgentRunResult
                        {
                            Status = AgentRunStatus.Succeeded,
                            CompletedAt = completedAt
                        };
                        entry.Snapshot.Job.CompletedAt = completedAt;
                        entry.Snapshot.Job.LastEventSequence = sequence;
                        entry.Snapshot.Job.CancellationRequested = false;
                        entry.Snapshot.Events.Add(new AgentJobEvent
                        {
                            Sequence = sequence,
                            JobId = jobId,
                            Progress = new AgentRunProgress
                            {
                                Status = AgentRunStatus.Succeeded,
                                EventType = "job.succeeded",
                                Message = entry.Snapshot.Job.CurrentMessage,
                                Timestamp = completedAt
                            }
                        });
                        entry.CancellationRequested = false;
                        entry.LeaseOwner = null;
                        entry.LeaseExpiresAt = DateTimeOffset.MinValue;
                        result = AgentJobCancellationResult.TerminalReplay(
                            jobStatus: AgentJobStatus.Succeeded);
                    }
                    else
                    {
                        entry.CancellationRequested = true;
                        entry.Snapshot.Job.CancellationRequested = true;
                        result = AgentJobCancellationResult.Accepted(
                            Guid.NewGuid(),
                            entry.Snapshot.Job.Status);
                    }
                }

                if (idempotency is not null)
                {
                    _cancellationIdempotencyLedger.Add(
                        idempotency.KeyHash,
                        new CancellationIdempotencyLedgerEntry(
                            jobId,
                            idempotency.RequestHash,
                            result));
                }

                return Task.FromResult(result);
            }
        }

        private static AgentJobSnapshot ToSnapshot(Entry entry)
        {
            var snapshot = Clone(entry.Snapshot);
            snapshot.Job.CancellationRequested = entry.CancellationRequested;
            return snapshot;
        }

        private static T Clone<T>(T value) =>
            JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonOptions), JsonOptions)!;

        private sealed record CancellationIdempotencyLedgerEntry(
            Guid JobId,
            string RequestHash,
            AgentJobCancellationResult InitialResult);

        private sealed record SubmissionIdempotencyLedgerEntry(
            string RequestHash,
            Guid JobId);

        private sealed class Entry(AgentJobSnapshot snapshot)
        {
            public AgentJobSnapshot Snapshot { get; set; } = snapshot;
            public string? LeaseOwner { get; set; }
            public DateTimeOffset LeaseExpiresAt { get; set; }
            public long FencingToken { get; set; }
            public bool CancellationRequested { get; set; } = snapshot.Job.CancellationRequested;
        }
    }
}








