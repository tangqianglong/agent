using System.Data;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Projects;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerAgentJobManagerRecoveryTests(SqlServerAgentJobStoreDatabase database)
{
    [SqlServerConfiguredFact]
    public async Task IntegratingRun_TakeoverPreservesCancellationAndFencesStaleWorker()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var connectionString = database.ConnectionString!;
        var apiStore = CreateStore(connectionString);
        var firstStore = CreateStore(connectionString);
        var recoveryStore = CreateStore(connectionString);
        await apiStore.InitializeAsync(CancellationToken.None);
        await firstStore.InitializeAsync(CancellationToken.None);
        await recoveryStore.InitializeAsync(CancellationToken.None);

        var actionJournal = new SqlServerActionJournalRepository(
            connectionString,
            TestWriterArtifactIdentity.Identity);
        await actionJournal.InitializeAsync(CancellationToken.None);
        var sourceJournal = new SqlServerSourceIntegrationJournal(connectionString);
        var llmFinalizationStore = new SqlServerLlmOperationStore(connectionString);
        var developerSessionFinalizationStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var probe = new TakeoverProbe();
        var recoveryLogger = new CapturingLogger<AgentJobManager>();

        var apiAccessor = new AgentExecutionLeaseAccessor();
        var firstAccessor = new AgentExecutionLeaseAccessor();
        var recoveryAccessor = new AgentExecutionLeaseAccessor();
        await using var apiServices = CreateServices(
            new UnexpectedOrchestrator(),
            apiAccessor);
        await using var firstServices = CreateServices(
            new LeaseLossWorkerOrchestrator(probe, firstAccessor),
            firstAccessor);
        await using var recoveryServices = CreateServices(
            new RecoveryWorkerOrchestrator(probe, recoveryAccessor),
            recoveryAccessor);
        using var apiManager = CreateManager(
            apiServices,
            apiStore,
            "sql-source-api",
            AgentHostRole.Api,
            actionJournal,
            sourceJournal,
            llmFinalizationStore,
            developerSessionFinalizationStore,
            durablePollIntervalMilliseconds: 60_000);
        using var firstManager = CreateManager(
            firstServices,
            firstStore,
            "sql-source-worker-a",
            AgentHostRole.Worker,
            actionJournal,
            sourceJournal,
            llmFinalizationStore,
            developerSessionFinalizationStore,
            durablePollIntervalMilliseconds: 5_000);
        using var recoveryManager = CreateManager(
            recoveryServices,
            recoveryStore,
            "sql-source-worker-b",
            AgentHostRole.Worker,
            actionJournal,
            sourceJournal,
            llmFinalizationStore,
            developerSessionFinalizationStore,
            durablePollIntervalMilliseconds: 10,
            logger: recoveryLogger);

        await apiManager.StartAsync(CancellationToken.None);
        try
        {
            var created = await apiManager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await firstManager.StartAsync(CancellationToken.None);
            var integrating = await WaitForJobAsync(
                firstStore,
                created.JobId,
                snapshot =>
                    probe.FirstExecutionLease is not null &&
                    snapshot.Job.Status == AgentJobStatus.Running &&
                    snapshot.Job.RunStatus == AgentRunStatus.Integrating &&
                    snapshot.Events.Any(item =>
                        item.Progress.EventType == "job.source-lease-recovery-scheduled"),
                TimeSpan.FromSeconds(15));
            var firstLease = Assert.IsType<AgentJournalExecutionLease>(probe.FirstExecutionLease);
            var firstContext = Assert.IsType<AgentRunExecutionContext>(probe.FirstExecutionContext);

            Assert.False(integrating.Job.CancellationRequested);
            Assert.NotNull(integrating.Job.NextAttemptAt);
            Assert.Equal(firstContext.RunId, firstLease.RunId);
            Assert.Equal(firstContext.RunAttemptId, firstLease.RunAttemptId);
            Assert.Equal(firstContext.AttemptNo, firstLease.AttemptNo);

            Assert.True(await recoveryStore.RequestCancellationAsync(created.JobId, CancellationToken.None));

            var cancelledBeforeTakeover = Assert.IsType<AgentJobSnapshot>(
                await recoveryStore.LoadJobAsync(created.JobId, CancellationToken.None));
            Assert.Equal(AgentJobStatus.Running, cancelledBeforeTakeover.Job.Status);
            Assert.Equal(AgentRunStatus.Integrating, cancelledBeforeTakeover.Job.RunStatus);
            Assert.True(cancelledBeforeTakeover.Job.CancellationRequested);

            await recoveryManager.StartAsync(CancellationToken.None);
            await WaitForJobAsync(
                recoveryStore,
                created.JobId,
                _ => probe.RecoveryStarted.Task.IsCompleted,
                TimeSpan.FromSeconds(10));
            var recoveryLease = Assert.IsType<AgentJournalExecutionLease>(probe.RecoveryExecutionLease);
            var recoveryContext = Assert.IsType<AgentRunExecutionContext>(probe.RecoveryExecutionContext);

            Assert.Equal(firstLease.JobId, recoveryLease.JobId);
            Assert.Equal(firstLease.RunId, recoveryLease.RunId);
            Assert.Equal(firstLease.RunAttemptId, recoveryLease.RunAttemptId);
            Assert.Equal(firstLease.AttemptNo, recoveryLease.AttemptNo);
            Assert.True(recoveryLease.FencingToken > firstLease.FencingToken);
            Assert.True(recoveryContext.DeferCancellationUntilSourceIntegration);
            Assert.True(probe.SourceIntegrationCancellationRequested);
            Assert.False(probe.OrchestrationCancellationRequested);

            await firstManager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(
                AgentJobLeaseRenewalStatus.Lost,
                await firstStore.RenewLeaseAsync(
                    firstLease.JobId,
                    firstLease.LeaseOwner,
                    firstLease.FencingToken,
                    TimeSpan.FromSeconds(30),
                    CancellationToken.None));
            var staleActionLease = new ActionJournalLease(
                firstLease.JobId,
                firstLease.LeaseOwner,
                firstLease.FencingToken,
                firstLease.WorkerVersion,
                firstLease.OrchestratorVersion);
            await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
                actionJournal.BeginRunAttemptFinalizationAsync(
                    staleActionLease,
                    firstLease.RunAttemptId,
                    new RunAttemptFinalization(RunAttemptStatus.Cancelled),
                    CancellationToken.None));

            probe.AllowRecoveryToSettle.TrySetResult();
            AgentJobSnapshot terminal;
            try
            {
                terminal = await WaitForJobAsync(
                    recoveryStore,
                    created.JobId,
                    snapshot => snapshot.Job.Status == AgentJobStatus.Cancelled,
                    TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException(
                    exception.Message + Environment.NewLine + "Worker B logs:" + Environment.NewLine + recoveryLogger,
                    exception);
            }
            var events = await recoveryStore.LoadEventsAsync(created.JobId, 0, CancellationToken.None);
            var persisted = await ReadTerminalStateAsync(connectionString, created.JobId);

            Assert.Equal(AgentRunStatus.Cancelled, terminal.Job.RunStatus);
            Assert.Null(terminal.Job.Result);
            Assert.True(terminal.Job.CancellationRequested);
            Assert.Single(events, item =>
                item.Progress.EventType == "job.source-lease-recovery-scheduled");
            Assert.Equal("job.cancelled", events[^1].Progress.EventType);
            Assert.Equal(terminal.Job.LastEventSequence, events[^1].Sequence);
            Assert.Equal(1, persisted.RunAttemptCount);
            Assert.Equal(RunAttemptStatus.Cancelled, persisted.RunAttemptStatus);
            Assert.Equal(RunAttemptStatus.Cancelled, persisted.FinalizationTargetStatus);
            Assert.NotNull(persisted.RunAttemptCompletedAt);
            Assert.Equal(AgentJobStatus.Cancelled, persisted.JobStatus);
            Assert.True(persisted.CancellationRequested);
            Assert.Null(persisted.LeaseOwner);
            Assert.True(persisted.FencingToken >= recoveryLease.FencingToken);
        }
        finally
        {
            probe.AllowRecoveryToSettle.TrySetResult();
            await recoveryManager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            await apiManager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [SqlServerConfiguredFact]
    public async Task CancelledResult_LateDurableCancellationDuringWorkspaceFinalizationSettlesCanonicalReceipt()
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var connectionString = database.ConnectionString!;
        var apiStore = CreateStore(connectionString);
        var workerStore = CreateStore(connectionString);
        await apiStore.InitializeAsync(CancellationToken.None);
        await workerStore.InitializeAsync(CancellationToken.None);

        var actionJournal = new SqlServerActionJournalRepository(
            connectionString,
            TestWriterArtifactIdentity.Identity);
        await actionJournal.InitializeAsync(CancellationToken.None);
        var sourceJournal = new SqlServerSourceIntegrationJournal(connectionString);
        var llmFinalizationStore = new SqlServerLlmOperationStore(connectionString);
        var developerSessionFinalizationStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var probe = new LateCancellationFinalizationProbe();
        var workspaceManager = new BlockingFinalizationWorkspaceManager(probe);
        var workerLogger = new CapturingLogger<AgentJobManager>();
        var apiAccessor = new AgentExecutionLeaseAccessor();
        var workerAccessor = new AgentExecutionLeaseAccessor();

        await using var apiServices = CreateServices(
            new UnexpectedOrchestrator(),
            apiAccessor);
        await using var workerServices = CreateServices(
            new CancelledBeforeRequestOrchestrator(probe, workerAccessor),
            workerAccessor,
            workspaceManager);
        using var apiManager = CreateManager(
            apiServices,
            apiStore,
            "sql-finalization-api",
            AgentHostRole.Api,
            actionJournal,
            sourceJournal,
            llmFinalizationStore,
            developerSessionFinalizationStore,
            durablePollIntervalMilliseconds: 60_000);
        using var workerManager = CreateManager(
            workerServices,
            workerStore,
            "sql-finalization-worker",
            AgentHostRole.Worker,
            actionJournal,
            sourceJournal,
            llmFinalizationStore,
            developerSessionFinalizationStore,
            durablePollIntervalMilliseconds: 10,
            logger: workerLogger);

        await apiManager.StartAsync(CancellationToken.None);
        try
        {
            var created = await apiManager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await workerManager.StartAsync(CancellationToken.None);
            await probe.WorkspaceFinalizationStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));

            var intermediate = await WaitForJobAsync(
                workerStore,
                created.JobId,
                snapshot =>
                    snapshot.Job.Status == AgentJobStatus.Running &&
                    snapshot.Job.RunStatus == AgentRunStatus.Integrating &&
                    snapshot.Job.Result?.Status == AgentRunStatus.Cancelled &&
                    snapshot.Events.Any(item => item.Progress.EventType == "job.run-finalization-started"),
                TimeSpan.FromSeconds(10));
            var executionLease = Assert.IsType<AgentJournalExecutionLease>(probe.ExecutionLease);
            Assert.False(intermediate.Job.CancellationRequested);
            Assert.Equal(1, probe.OrchestratorInvocations);
            Assert.Equal(executionLease.RunId, intermediate.Job.Result!.RunId);

            var cancellation = await apiManager.CancelAsync(created.JobId, CancellationToken.None);
            Assert.NotNull(cancellation);
            Assert.True(cancellation.CancellationRequested);
            await probe.OrchestrationCancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var afterRequest = Assert.IsType<AgentJobSnapshot>(await workerStore.LoadJobAsync(
                created.JobId,
                CancellationToken.None));
            Assert.True(afterRequest.Job.CancellationRequested);
            Assert.Equal(AgentJobStatus.Running, afterRequest.Job.Status);
            Assert.Equal(AgentRunStatus.Integrating, afterRequest.Job.RunStatus);
            Assert.Equal(AgentRunStatus.Cancelled, Assert.IsType<AgentRunResult>(afterRequest.Job.Result).Status);

            probe.AllowWorkspaceFinalization.TrySetResult();
            AgentJobSnapshot terminal;
            try
            {
                terminal = await WaitForJobAsync(
                    workerStore,
                    created.JobId,
                    snapshot => snapshot.Job.Status == AgentJobStatus.Cancelled,
                    TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException(
                    exception.Message + Environment.NewLine + "Worker logs:" + Environment.NewLine + workerLogger,
                    exception);
            }

            var events = await workerStore.LoadEventsAsync(created.JobId, 0, CancellationToken.None);
            var persisted = await ReadTerminalStateAsync(connectionString, created.JobId);
            Assert.Equal(AgentRunStatus.Cancelled, terminal.Job.RunStatus);
            Assert.True(terminal.Job.CancellationRequested);
            Assert.Null(terminal.Job.Result);
            Assert.Null(terminal.Job.WaitState);
            Assert.Single(events, item => item.Progress.EventType == "job.run-finalization-started");
            Assert.Single(events, item => item.Progress.EventType == "job.cancelled");
            Assert.DoesNotContain(events, item => item.Progress.EventType == "job.completed");
            Assert.Equal("job.cancelled", events[^1].Progress.EventType);
            Assert.Equal(1, probe.OrchestratorInvocations);
            Assert.Equal(1L, await ReadCancellationReceiptCountAsync(
                connectionString,
                created.JobId));
            Assert.Equal(RunAttemptStatus.Cancelled, persisted.RunAttemptStatus);
            Assert.Equal(RunAttemptStatus.Cancelled, persisted.FinalizationTargetStatus);
            Assert.NotNull(persisted.RunAttemptCompletedAt);
            Assert.Equal(AgentJobStatus.Cancelled, persisted.JobStatus);
            Assert.True(persisted.CancellationRequested);
            Assert.Null(persisted.LeaseOwner);
            Assert.Equal(
                AgentJobLeaseRenewalStatus.Lost,
                await workerStore.RenewLeaseAsync(
                    executionLease.JobId,
                    executionLease.LeaseOwner,
                    executionLease.FencingToken,
                    TimeSpan.FromSeconds(30),
                    CancellationToken.None));
        }
        finally
        {
            probe.AllowWorkspaceFinalization.TrySetResult();
            await workerManager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            await apiManager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
    private static AgentJobManager CreateManager(
        ServiceProvider services,
        IAgentJobStore store,
        string workerId,
        AgentHostRole role,
        IActionJournalRepository actionJournal,
        ISourceIntegrationJournal sourceJournal,
        ILlmRunFinalizationStore llmFinalizationStore,
        IDeveloperSessionRunFinalizationStore developerSessionRunFinalizationStore,
        int durablePollIntervalMilliseconds,
        ILogger<AgentJobManager>? logger = null) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            logger ?? NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions
            {
                MaxConcurrentJobs = 1,
                MaxQueueDepth = 10,
                MaxEventsPerJob = 100,
                LeaseDurationSeconds = 30,
                LeaseHeartbeatSeconds = 1,
                DurablePollIntervalMilliseconds = durablePollIntervalMilliseconds,
                WorkerId = workerId
            },
            workerExecutionAdmissionGate: role == AgentHostRole.Api
                ? DisabledWorkerExecutionAdmissionGate.Instance
                : TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = role },
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: actionJournal,
            sourceIntegrationJournal: sourceJournal,
            writerArtifactIdentity: TestWriterArtifactIdentity.Identity,
            llmRunFinalizationStore: llmFinalizationStore,
            developerSessionRunFinalizationStore: developerSessionRunFinalizationStore);

    private static ServiceProvider CreateServices(
        IAgentOrchestrator orchestrator,
        IAgentExecutionLeaseAccessor executionLeaseAccessor,
        IWorkspaceManager? workspaceManager = null)
    {
        var agentOptions = new AgentOptions { MaxLlmCallsPerRun = 5 };
        return new ServiceCollection()
            .AddSingleton(orchestrator)
            .AddSingleton<IAgentOrchestrator>(orchestrator)
            .AddSingleton(executionLeaseAccessor)
            .AddSingleton<IAgentExecutionLeaseAccessor>(executionLeaseAccessor)
            .AddSingleton(agentOptions)
            .AddSingleton<ISourceIntegrationFingerprintProvider>(
                new SourceIntegrationFingerprintProvider(
                    new ProjectPathValidator(new AgentSecurityOptions
                    {
                        AllowedWorkspaceRoots = [Path.GetTempPath()]
                    }),
                    agentOptions))
            .AddSingleton<IWorkspaceManager>(workspaceManager ?? new NoWorkspaceManager())
            .BuildServiceProvider();
    }

    private static SqlServerAgentJobStore CreateStore(string connectionString)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = connectionString,
                ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
            })
            .Build();
        var legacy = new FileAgentJobStore(
            Path.Combine(Path.GetTempPath(), "CodingAgent", "sql-manager-recovery-tests", Guid.NewGuid().ToString("N")),
            NullLogger<FileAgentJobStore>.Instance);
        return new SqlServerAgentJobStore(
            configuration,
            legacy,
            NullLogger<SqlServerAgentJobStore>.Instance,
            new AgentDeploymentRouteIdentity(
                AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
                new string('a', 64)),
            new AgentJobOptions { MaxEventsPerJob = 100 });
    }

    private static AgentRunRequest CreateRequest() => new()
    {
        ConversationId = Guid.NewGuid(),
        Task = "durable SQL source-integration takeover cancellation test",
        ProjectPath = Path.GetTempPath()
    };

    private static async Task<AgentJobSnapshot> WaitForJobAsync(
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

        var events = await store.LoadEventsAsync(jobId, 0, CancellationToken.None);
        var eventSummary = string.Join(
            ", ",
            events.TakeLast(8).Select(item => $"{item.Sequence}:{item.Progress.EventType}"));
        throw new TimeoutException(
            $"Job {jobId} did not reach the expected state. Last status={last?.Job.Status}, run status={last?.Job.RunStatus}, cancellation={last?.Job.CancellationRequested}, message={last?.Job.CurrentMessage}, events=[{eventSummary}].");
    }

    private static async Task<long> ReadCancellationReceiptCountAsync(
        string connectionString,
        Guid jobId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT_BIG(*) FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;";
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(),
            System.Globalization.CultureInfo.InvariantCulture);
    }
    private static async Task<PersistedTerminalState> ReadTerminalStateAsync(
        string connectionString,
        Guid jobId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                j.Status,
                j.CancellationRequested,
                j.LeaseOwner,
                j.FencingToken,
                COUNT(r.RunAttemptId) OVER () AS RunAttemptCount,
                r.Status,
                r.FinalizationTargetStatus,
                r.CompletedAt
            FROM agent.AgentJobs AS j
            INNER JOIN agent.AgentRunAttempts AS r ON r.JobId = j.JobId
            WHERE j.JobId = @JobId;
            """;
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = new PersistedTerminalState(
            (AgentJobStatus)reader.GetByte(0),
            reader.GetBoolean(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetInt64(3),
            reader.GetInt32(4),
            (RunAttemptStatus)reader.GetByte(5),
            reader.IsDBNull(6) ? null : (RunAttemptStatus)reader.GetByte(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7));
        Assert.False(await reader.ReadAsync());
        return result;
    }

    private sealed class UnexpectedOrchestrator : IAgentOrchestrator
    {
        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(new InvalidOperationException("API-only host must not execute orchestration."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(new InvalidOperationException("API-only host must not execute orchestration."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(new InvalidOperationException("API-only host must not execute orchestration."));
    }

    private sealed class LeaseLossWorkerOrchestrator(
        TakeoverProbe probe,
        IAgentExecutionLeaseAccessor executionLeaseAccessor) : IAgentOrchestrator
    {
        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            probe.RecordFirstExecution(
                executionContext,
                executionLeaseAccessor.Current ??
                    throw new InvalidOperationException("Worker A did not receive a durable execution lease."));
            throw new ProjectLockLeaseLostException("Injected source-mutation lease loss on Worker A.");
        }
    }

    private sealed class RecoveryWorkerOrchestrator(
        TakeoverProbe probe,
        IAgentExecutionLeaseAccessor executionLeaseAccessor) : IAgentOrchestrator
    {
        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(new InvalidOperationException("Durable execution context was required."));

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            probe.RecoveryExecutionContext = executionContext;
            probe.RecoveryExecutionLease = executionLeaseAccessor.Current ??
                throw new InvalidOperationException("Worker B did not receive a durable execution lease.");
            probe.OrchestrationCancellationRequested = cancellationToken.IsCancellationRequested;
            probe.SourceIntegrationCancellationRequested =
                executionContext.SourceIntegrationCancellationToken.IsCancellationRequested;
            probe.RecoveryStarted.TrySetResult();
            await probe.AllowRecoveryToSettle.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return new AgentRunResult
            {
                RunId = executionContext.RunId,
                Status = executionContext.SourceIntegrationCancellationToken.IsCancellationRequested
                    ? AgentRunStatus.Cancelled
                    : AgentRunStatus.Succeeded,
                FailureReason = executionContext.SourceIntegrationCancellationToken.IsCancellationRequested
                    ? "Recovered source integration observed durable cancellation."
                    : null,
                CompletedAt = DateTimeOffset.UtcNow
            };
        }
    }

    private sealed class CancelledBeforeRequestOrchestrator(
        LateCancellationFinalizationProbe probe,
        IAgentExecutionLeaseAccessor executionLeaseAccessor) : IAgentOrchestrator
    {
        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromException<AgentRunResult>(new InvalidOperationException("Durable execution context was required."));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref probe.OrchestratorInvocations);
            probe.ExecutionLease = executionLeaseAccessor.Current ??
                throw new InvalidOperationException("Worker did not receive a durable execution lease.");
            cancellationToken.Register(static state =>
                ((TaskCompletionSource)state!).TrySetResult(),
                probe.OrchestrationCancellationObserved);
            return Task.FromResult(new AgentRunResult
            {
                RunId = executionContext.RunId,
                ConversationId = request.ConversationId ?? Guid.Empty,
                Status = AgentRunStatus.Cancelled,
                FailureReason = "Orchestrator observed cancellation before the durable request was submitted.",
                CompletedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private sealed class BlockingFinalizationWorkspaceManager(LateCancellationFinalizationProbe probe) : IWorkspaceManager
    {
        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DeleteWorkspaceAsync(
            WorkspaceHandle workspace,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public async Task<WorkspaceRunFinalizationResult> FinalizeRunWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            AgentJournalExecutionLease lease,
            CancellationToken cancellationToken)
        {
            probe.WorkspaceFinalizationStarted.TrySetResult();
            await probe.AllowWorkspaceFinalization.Task.WaitAsync(cancellationToken);
            return WorkspaceRunFinalizationResult.NoWorkspace;
        }

        public Task<WorkspaceRunFinalizationResult> QuarantineRunWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            AgentJournalExecutionLease lease,
            string reasonCode,
            CancellationToken cancellationToken) =>
            Task.FromResult(WorkspaceRunFinalizationResult.NoWorkspace);
    }
    private sealed class NoWorkspaceManager : IWorkspaceManager
    {
        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DeleteWorkspaceAsync(
            WorkspaceHandle workspace,
            CancellationToken cancellationToken) =>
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

    private sealed class LateCancellationFinalizationProbe
    {
        public AgentJournalExecutionLease? ExecutionLease { get; set; }
        public int OrchestratorInvocations;
        public TaskCompletionSource WorkspaceFinalizationStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OrchestrationCancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowWorkspaceFinalization { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class TakeoverProbe
    {
        private readonly object _firstExecutionSync = new();

        public AgentRunExecutionContext? FirstExecutionContext { get; private set; }
        public AgentJournalExecutionLease? FirstExecutionLease { get; private set; }
        public AgentRunExecutionContext? RecoveryExecutionContext { get; set; }
        public AgentJournalExecutionLease? RecoveryExecutionLease { get; set; }
        public bool OrchestrationCancellationRequested { get; set; }
        public bool SourceIntegrationCancellationRequested { get; set; }
        public TaskCompletionSource RecoveryStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowRecoveryToSettle { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void RecordFirstExecution(
            AgentRunExecutionContext executionContext,
            AgentJournalExecutionLease executionLease)
        {
            lock (_firstExecutionSync)
            {
                FirstExecutionContext ??= executionContext;
                FirstExecutionLease ??= executionLease;
            }
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (exception is not null) message += Environment.NewLine + exception;
            _messages.Enqueue($"{logLevel}: {message}");
        }

        public override string ToString() => string.Join(Environment.NewLine, _messages);

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();
            public void Dispose() { }
        }
    }

    private sealed record PersistedTerminalState(
        AgentJobStatus JobStatus,
        bool CancellationRequested,
        string? LeaseOwner,
        long FencingToken,
        int RunAttemptCount,
        RunAttemptStatus RunAttemptStatus,
        RunAttemptStatus? FinalizationTargetStatus,
        DateTimeOffset? RunAttemptCompletedAt);
}
