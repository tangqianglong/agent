using System.Collections.Concurrent;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class DurableRunAttemptWiringTests
{
    [Fact]
    public async Task SqlJournal_TakeoverAttachesSameRunAttemptAndPersistsOnlyNewFenceWinner()
    {
        var jobId = Guid.NewGuid();
        var request = CreateRequest();
        var store = new TakeoverLeaseStore(jobId, request, takeover: true);
        var journal = new RecordingActionJournalRepository(rejectedTransitionFence: 101);
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new RecordingOrchestrator(leaseAccessor);
        var workspaces = new RecordingWorkspaceManager();
        await using var services = new ServiceCollection()
            .AddSingleton<IAgentExecutionLeaseAccessor>(leaseAccessor)
            .AddSingleton(new AgentOptions
            {
                MaxLlmCallsPerRun = 37,
                MaxRunDurationSeconds = 60,
                MaxInputTokensPerRun = 9_000,
                MaxOutputTokensPerRun = 701,
                MaxTotalTokensPerRun = 9_701
            })
            .AddSingleton<IWorkspaceManager>(workspaces)
            .AddSingleton<IAgentOrchestrator>(orchestrator)
            .BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            CreateOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = AgentHostRole.Worker },
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            writerArtifactIdentity: TestWriterArtifactIdentity.Identity,
            llmRunFinalizationStore: NoopLlmRunFinalizationStore.Instance,
            developerSessionRunFinalizationStore: NoopDeveloperSessionRunFinalizationStore.Instance);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            var winner = await store.Winner.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(2, journal.PrepareCalls.Count);
            var firstDefinition = journal.PrepareCalls[0].Definition;
            var takeoverDefinition = journal.PrepareCalls[1].Definition;
            Assert.Equal(firstDefinition, takeoverDefinition);
            Assert.Equal(OperationIdentity.CreateRunAttemptId(jobId, 1), firstDefinition.RunAttemptId);
            Assert.Equal(OperationIdentity.CreateRunId(jobId, 1), firstDefinition.RunId);
            Assert.Equal(TestWriterArtifactIdentity.SchemaVersion, firstDefinition.WriterArtifactSchemaVersion);
            Assert.Equal(TestWriterArtifactIdentity.Sha256, firstDefinition.WriterArtifactSha256);
            Assert.Equal(60, firstDefinition.MaxRunDurationSeconds);
            var preparedHandles = journal.PreparedHandles;
            Assert.Equal(2, preparedHandles.Count);
            Assert.Equal(preparedHandles[0].StartedAt, preparedHandles[1].StartedAt);
            Assert.Equal(preparedHandles[0].DeadlineAt, preparedHandles[1].DeadlineAt);
            Assert.True(
                preparedHandles[1].DeadlineAt - preparedHandles[1].ServerNow <
                preparedHandles[0].DeadlineAt - preparedHandles[0].ServerNow);

            var durableContext = Assert.Single(orchestrator.DurableContexts);
            Assert.All(orchestrator.DurableContexts, context =>
            {
                Assert.Equal(firstDefinition.RunAttemptId, context.RunAttemptId);
                Assert.Equal(firstDefinition.RunId, context.RunId);
                Assert.Equal(1, context.AttemptNo);
            });
            Assert.Equal(0, orchestrator.LegacyCalls);
            Assert.Equal(firstDefinition.RunAttemptId, durableContext.RunAttemptId);
            var executionLeases = orchestrator.ExecutionLeases;
            Assert.Equal(101, Assert.Single(executionLeases).FencingToken);
            Assert.All(executionLeases, lease =>
            {
                Assert.Equal(jobId, lease.JobId);
                Assert.Equal(firstDefinition.RunId, lease.RunId);
                Assert.Equal(firstDefinition.RunAttemptId, lease.RunAttemptId);
                Assert.Equal(1, lease.AttemptNo);
                Assert.False(string.IsNullOrWhiteSpace(lease.LeaseOwner));
                Assert.Equal("coding-agent-worker/v1", lease.WorkerVersion);
                Assert.Equal("agent-orchestrator/v1", lease.OrchestratorVersion);
                Assert.Equal(37, lease.MaxLlmDispatches);
                Assert.Equal(9_000, lease.MaxLlmInputTokens);
                Assert.Equal(701, lease.MaxLlmOutputTokens);
                Assert.Equal(9_701, lease.MaxLlmTotalTokens);
            });
            Assert.Equal(2, workspaces.FinalizationLeases.Count);
            Assert.All(workspaces.FinalizationLeases, lease =>
            {
                Assert.Equal(37, lease.MaxLlmDispatches);
                Assert.Equal(9_000, lease.MaxLlmInputTokens);
                Assert.Equal(701, lease.MaxLlmOutputTokens);
                Assert.Equal(9_701, lease.MaxLlmTotalTokens);
            });
            Assert.Empty(workspaces.QuarantineLeases);

            Assert.Equal(firstDefinition.RunId, winner.Result?.RunId);
            Assert.Equal(102, store.PersistedWinnerFence);
            Assert.Equal(101, Assert.Single(journal.RejectedTransitionFences));
            Assert.Equal(RunAttemptStatus.Succeeded, journal.Status);
            Assert.Equal(0, store.UnfencedSaveCalls);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlJournal_TakeoverUsesFrozenDeadlineWhenWorkerDurationConfigurationIncreases()
    {
        var jobId = Guid.NewGuid();
        var store = new TakeoverLeaseStore(jobId, CreateRequest(), takeover: true);
        var agentOptions = new AgentOptions
        {
            MaxLlmCallsPerRun = 37,
            MaxRunDurationSeconds = 60
        };
        var journal = new RecordingActionJournalRepository(
            rejectedFinalizationFence: 101,
            allowDurationDrift: true,
            afterPrepare: (callCount, _) =>
            {
                if (callCount == 1)
                    agentOptions.MaxRunDurationSeconds = 3600;
            });
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new RecordingOrchestrator(leaseAccessor);
        await using var services = new ServiceCollection()
            .AddSingleton<IAgentExecutionLeaseAccessor>(leaseAccessor)
            .AddSingleton(agentOptions)
            .AddSingleton<IWorkspaceManager, NoWorkspaceManager>()
            .AddSingleton<IAgentOrchestrator>(orchestrator)
            .BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            CreateOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = AgentHostRole.Worker },
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            writerArtifactIdentity: TestWriterArtifactIdentity.Identity,
            llmRunFinalizationStore: NoopLlmRunFinalizationStore.Instance,
            developerSessionRunFinalizationStore: NoopDeveloperSessionRunFinalizationStore.Instance);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            await store.Winner.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Collection(
                journal.PrepareCalls,
                first => Assert.Equal(60, first.Definition.MaxRunDurationSeconds),
                takeover => Assert.Equal(3600, takeover.Definition.MaxRunDurationSeconds));
            Assert.Collection(
                journal.PreparedHandles,
                first => Assert.Equal(60, first.MaxRunDurationSeconds),
                takeover => Assert.Equal(60, takeover.MaxRunDurationSeconds));

            var contexts = orchestrator.DurableContexts;
            Assert.Equal(2, contexts.Count);
            Assert.Equal(contexts[0].DeadlineAtUtc, contexts[1].DeadlineAtUtc);
            Assert.Equal(60, contexts[0].MaxRunDurationSeconds);
            Assert.Equal(60, contexts[1].MaxRunDurationSeconds);
            Assert.True(contexts[1].RemainingRunDuration < contexts[0].RemainingRunDuration);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlJournal_AttachUsesSqlFrozenLlmBudgetInsteadOfCurrentWorkerConfiguration()
    {
        var jobId = Guid.NewGuid();
        var store = new TakeoverLeaseStore(jobId, CreateRequest(), takeover: false);
        var frozenBudget = new RunAttemptLlmBudget(
            MaxLlmDispatches: 17,
            MaxLlmInputTokens: 5_000,
            MaxLlmOutputTokens: 401,
            MaxLlmTotalTokens: 5_401);
        var journal = new RecordingActionJournalRepository(frozenLlmBudget: frozenBudget);
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new RecordingOrchestrator(leaseAccessor);
        var workspaces = new RecordingWorkspaceManager();
        await using var services = new ServiceCollection()
            .AddSingleton<IAgentExecutionLeaseAccessor>(leaseAccessor)
            .AddSingleton(new AgentOptions
            {
                MaxLlmCallsPerRun = 99,
                MaxRunDurationSeconds = 60,
                MaxInputTokensPerRun = 9_000,
                MaxOutputTokensPerRun = 701,
                MaxTotalTokensPerRun = 9_701
            })
            .AddSingleton<IWorkspaceManager>(workspaces)
            .AddSingleton<IAgentOrchestrator>(orchestrator)
            .BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            CreateOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = AgentHostRole.Worker },
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            writerArtifactIdentity: TestWriterArtifactIdentity.Identity,
            llmRunFinalizationStore: NoopLlmRunFinalizationStore.Instance,
            developerSessionRunFinalizationStore: NoopDeveloperSessionRunFinalizationStore.Instance);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            await store.Winner.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(frozenBudget, Assert.Single(journal.PreparedHandles).FrozenLlmBudget);
            var executionLease = Assert.Single(orchestrator.ExecutionLeases);
            Assert.Equal(frozenBudget.MaxLlmDispatches, executionLease.MaxLlmDispatches);
            Assert.Equal(frozenBudget.MaxLlmInputTokens, executionLease.MaxLlmInputTokens);
            Assert.Equal(frozenBudget.MaxLlmOutputTokens, executionLease.MaxLlmOutputTokens);
            Assert.Equal(frozenBudget.MaxLlmTotalTokens, executionLease.MaxLlmTotalTokens);

            var finalizationLease = Assert.Single(workspaces.FinalizationLeases);
            Assert.Equal(frozenBudget.MaxLlmDispatches, finalizationLease.MaxLlmDispatches);
            Assert.Equal(frozenBudget.MaxLlmInputTokens, finalizationLease.MaxLlmInputTokens);
            Assert.Equal(frozenBudget.MaxLlmOutputTokens, finalizationLease.MaxLlmOutputTokens);
            Assert.Equal(frozenBudget.MaxLlmTotalTokens, finalizationLease.MaxLlmTotalTokens);
            Assert.Empty(workspaces.QuarantineLeases);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SqlJournal_ManualRecoveryQuarantineLeaseCarriesConfiguredRunTokenMaxima()
    {
        var jobId = Guid.NewGuid();
        var store = new TakeoverLeaseStore(jobId, CreateRequest(), takeover: false);
        var journal = new RecordingActionJournalRepository();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var orchestrator = new RecordingOrchestrator(leaseAccessor);
        var workspaces = new RecordingWorkspaceManager();
        await using var services = new ServiceCollection()
            .AddSingleton<IAgentExecutionLeaseAccessor>(leaseAccessor)
            .AddSingleton(new AgentOptions
            {
                MaxLlmCallsPerRun = 19,
                MaxRunDurationSeconds = 60,
                MaxInputTokensPerRun = 8_000,
                MaxOutputTokensPerRun = 503,
                MaxTotalTokensPerRun = 8_503
            })
            .AddSingleton<IWorkspaceManager>(workspaces)
            .AddSingleton<IAgentOrchestrator>(orchestrator)
            .BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            CreateOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = AgentHostRole.Worker },
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            writerArtifactIdentity: TestWriterArtifactIdentity.Identity,
            llmRunFinalizationStore: ManualRecoveryLlmRunFinalizationStore.Instance,
            developerSessionRunFinalizationStore: NoopDeveloperSessionRunFinalizationStore.Instance);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            await store.Winner.WaitAsync(TimeSpan.FromSeconds(10));

            var quarantineLease = Assert.Single(workspaces.QuarantineLeases);
            Assert.Equal(19, quarantineLease.MaxLlmDispatches);
            Assert.Equal(8_000, quarantineLease.MaxLlmInputTokens);
            Assert.Equal(503, quarantineLease.MaxLlmOutputTokens);
            Assert.Equal(8_503, quarantineLease.MaxLlmTotalTokens);
            Assert.Empty(workspaces.FinalizationLeases);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DisabledJournal_PreservesLegacyOrchestratorPath()
    {
        var jobId = Guid.NewGuid();
        var store = new TakeoverLeaseStore(jobId, CreateRequest(), takeover: false);
        var orchestrator = new RecordingOrchestrator();
        await using var services = new ServiceCollection()
            .AddSingleton<IAgentOrchestrator>(orchestrator)
            .BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            CreateOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = AgentHostRole.Worker },
            actionJournalOptions: new AgentActionJournalOptions { Provider = "Disabled" });

        await manager.StartAsync(CancellationToken.None);
        try
        {
            var winner = await store.Winner.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, orchestrator.LegacyCalls);
            Assert.Empty(orchestrator.DurableContexts);
            Assert.Equal(orchestrator.LegacyRunId, winner.Result?.RunId);
            Assert.Equal(0, store.UnfencedSaveCalls);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    private static AgentRunRequest CreateRequest() => new()
    {
        ConversationId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
        Task = "verify durable run identity",
        ProjectPath = Path.GetTempPath()
    };

    private static AgentJobOptions CreateOptions() => new()
    {
        MaxConcurrentJobs = 1,
        MaxQueueDepth = 4,
        DurablePollIntervalMilliseconds = 5,
        LeaseDurationSeconds = 60,
        LeaseHeartbeatSeconds = 30
    };

    private sealed class RecordingOrchestrator(IAgentExecutionLeaseAccessor? leaseAccessor = null) : IAgentOrchestrator
    {
        private readonly ConcurrentQueue<AgentRunExecutionContext> _contexts = new();
        private readonly ConcurrentQueue<AgentJournalExecutionLease> _leases = new();
        private int _legacyCalls;

        public Guid LegacyRunId { get; } = Guid.NewGuid();
        public int LegacyCalls => Volatile.Read(ref _legacyCalls);
        public IReadOnlyList<AgentRunExecutionContext> DurableContexts => _contexts.ToArray();
        public IReadOnlyList<AgentJournalExecutionLease> ExecutionLeases => _leases.ToArray();

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _legacyCalls);
            return Task.FromResult(Succeeded(LegacyRunId));
        }

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            _contexts.Enqueue(executionContext);
            var activeLease = leaseAccessor?.Current;
            if (activeLease is not null)
                _leases.Enqueue(activeLease);
            return Task.FromResult(Succeeded(executionContext.RunId));
        }

        private static AgentRunResult Succeeded(Guid runId) => new()
        {
            RunId = runId,
            ConversationId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            Status = AgentRunStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow
        };
    }

    private sealed class RecordingActionJournalRepository(
        long? rejectedTransitionFence = null,
        long? rejectedFinalizationFence = null,
        bool allowDurationDrift = false,
        Action<int, RunAttemptDefinition>? afterPrepare = null,
        RunAttemptLlmBudget? frozenLlmBudget = null) : IActionJournalRepository
    {
        private readonly object _sync = new();
        private RunAttemptDefinition? _attached;
        private RunAttemptStatus _status = RunAttemptStatus.Running;
        private RunAttemptStatus? _finalizationTarget;
        private DateTimeOffset? _startedAt;
        private DateTimeOffset? _deadlineAt;
        private DateTimeOffset? _serverNow;

        public List<(ActionJournalLease Lease, RunAttemptDefinition Definition)> PrepareCalls { get; } = [];
        public List<RunAttemptHandle> PreparedHandles { get; } = [];
        public List<(ActionJournalLease Lease, RunAttemptFinalization Finalization)> FinalizationCalls { get; } = [];
        public List<(ActionJournalLease Lease, RunAttemptTransition Transition)> TransitionCalls { get; } = [];
        public List<long> RejectedTransitionFences { get; } = [];
        public RunAttemptStatus Status { get { lock (_sync) return _status; } }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<RunAttemptHandle> PrepareRunAttemptAsync(
            ActionJournalLease lease,
            RunAttemptDefinition definition,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                if (_attached is null)
                {
                    _attached = definition;
                    _startedAt = DateTimeOffset.UtcNow;
                    _deadlineAt = _startedAt.Value.AddSeconds(definition.MaxRunDurationSeconds);
                }
                else if (allowDurationDrift)
                {
                    Assert.Equal(
                        _attached,
                        definition with { MaxRunDurationSeconds = _attached.MaxRunDurationSeconds });
                }
                else
                {
                    Assert.Equal(_attached, definition);
                }

                _serverNow = _startedAt!.Value.AddSeconds(PrepareCalls.Count);
                PrepareCalls.Add((lease, definition));
                var handle = ToHandle(lease);
                PreparedHandles.Add(handle);
                afterPrepare?.Invoke(PrepareCalls.Count, definition);
                return Task.FromResult(handle);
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
                Assert.NotNull(_attached);
                Assert.Equal(_attached.RunAttemptId, runAttemptId);
                FinalizationCalls.Add((lease, finalization));
                if (lease.FencingToken == rejectedFinalizationFence)
                    throw new ActionJournalLeaseRejectedException("test takeover fenced finalization");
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
                Assert.NotNull(_attached);
                Assert.Equal(_attached.RunAttemptId, runAttemptId);
                TransitionCalls.Add((lease, transition));
                if (lease.FencingToken == rejectedTransitionFence)
                {
                    RejectedTransitionFences.Add(lease.FencingToken);
                    throw new ActionJournalLeaseRejectedException("test takeover fenced the old worker");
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

        private RunAttemptHandle ToHandle(ActionJournalLease lease) => new(
            _attached!.RunAttemptId,
            lease.JobId,
            _attached.AttemptNo,
            _attached.RunId,
            _status,
            _finalizationTarget)
        {
            StartedAt = _startedAt,
            DeadlineAt = _deadlineAt,
            MaxRunDurationSeconds = _attached.MaxRunDurationSeconds,
            ServerNow = _serverNow,
            FrozenLlmBudget = frozenLlmBudget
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

    private sealed class NoopLlmRunFinalizationStore : ILlmRunFinalizationStore
    {
        public static readonly NoopLlmRunFinalizationStore Instance = new();

        private NoopLlmRunFinalizationStore()
        {
        }

        public Task<RunAttemptLlmOperationConvergence> ConvergeRunAttemptLlmOperationsAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new RunAttemptLlmOperationConvergence(0, 0, 0, 0, 0));
        }
    }

    private sealed class ManualRecoveryLlmRunFinalizationStore : ILlmRunFinalizationStore
    {
        public static readonly ManualRecoveryLlmRunFinalizationStore Instance = new();

        private ManualRecoveryLlmRunFinalizationStore()
        {
        }

        public Task<RunAttemptLlmOperationConvergence> ConvergeRunAttemptLlmOperationsAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new RunAttemptLlmOperationConvergence(0, 1, 0, 0, 0));
        }
    }

    private sealed class RecordingWorkspaceManager : IWorkspaceManager
    {
        private readonly ConcurrentQueue<AgentJournalExecutionLease> _finalizationLeases = new();
        private readonly ConcurrentQueue<AgentJournalExecutionLease> _quarantineLeases = new();

        public IReadOnlyList<AgentJournalExecutionLease> FinalizationLeases => _finalizationLeases.ToArray();
        public IReadOnlyList<AgentJournalExecutionLease> QuarantineLeases => _quarantineLeases.ToArray();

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
            _finalizationLeases.Enqueue(lease);
            return Task.FromResult(WorkspaceRunFinalizationResult.NoWorkspace);
        }

        public Task<WorkspaceRunFinalizationResult> QuarantineRunWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            AgentJournalExecutionLease lease,
            string reasonCode,
            CancellationToken cancellationToken)
        {
            _quarantineLeases.Enqueue(lease);
            return Task.FromResult(WorkspaceRunFinalizationResult.NoWorkspace);
        }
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

    private sealed class TakeoverLeaseStore(Guid jobId, AgentRunRequest request, bool takeover) : IAgentJobStore
    {
        private int _claimCount;
        private int _unfencedSaveCalls;
        private readonly TaskCompletionSource<AgentRunJob> _winner =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool SupportsDistributedLeases => true;
        public Task<AgentRunJob> Winner => _winner.Task;
        public int UnfencedSaveCalls => Volatile.Read(ref _unfencedSaveCalls);
        public long? PersistedWinnerFence { get; private set; }
        public List<long> RejectedTerminalFences { get; } = [];

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _unfencedSaveCalls);
            return Task.CompletedTask;
        }

        public Task<AgentJobLease?> TryClaimNextAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            var claim = Interlocked.Increment(ref _claimCount);
            if (claim > (takeover ? 2 : 1)) return Task.FromResult<AgentJobLease?>(null);
            var fence = claim == 1 ? 101L : 102L;
            return Task.FromResult<AgentJobLease?>(new AgentJobLease(
                CreateSnapshot(),
                leaseOwner,
                fence,
                DateTimeOffset.UtcNow.Add(leaseDuration),
                false));
        }

        public Task<AgentJobLease?> TryClaimNextDecisionAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) =>
            Task.FromResult<AgentJobLease?>(null);

        public Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(
            Guid renewedJobId,
            string leaseOwner,
            long fencingToken,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) =>
            Task.FromResult(AgentJobLeaseRenewalStatus.Renewed);

        public Task<bool> SaveLeasedAsync(
            AgentJobSnapshot snapshot,
            string leaseOwner,
            long fencingToken,
            bool releaseLease,
            CancellationToken cancellationToken)
        {
            if (snapshot.Job.IsTerminal && takeover && fencingToken == 101)
            {
                lock (RejectedTerminalFences) RejectedTerminalFences.Add(fencingToken);
                return Task.FromResult(false);
            }

            if (snapshot.Job.IsTerminal)
            {
                PersistedWinnerFence = fencingToken;
                _winner.TrySetResult(snapshot.Job);
            }
            return Task.FromResult(true);
        }

        private AgentJobSnapshot CreateSnapshot() => new(new AgentRunJob
        {
            JobId = jobId,
            Request = new AgentRunRequest
            {
                ConversationId = request.ConversationId,
                Task = request.Task,
                ProjectPath = request.ProjectPath,
                CommitChanges = request.CommitChanges,
                MaxParallelism = request.MaxParallelism,
                DeveloperCandidateCount = request.DeveloperCandidateCount,
                RequireHumanApproval = request.RequireHumanApproval,
                ApprovalMode = request.ApprovalMode
            },
            Status = AgentJobStatus.Running,
            RunStatus = AgentRunStatus.Planning,
            CurrentMessage = "claimed",
            Attempt = 1,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-10)
        }, []);
    }
}
