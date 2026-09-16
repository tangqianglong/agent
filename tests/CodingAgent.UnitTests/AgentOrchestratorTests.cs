using System.Diagnostics;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Memory;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using CodingAgent.Infrastructure.Workspaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-orchestrator", Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public AgentOrchestratorTests()
    {
        _project = Path.Combine(_root, "project");
        Directory.CreateDirectory(_project);
        File.WriteAllText(Path.Combine(_project, "Sample.cs"), "public class Sample {}", new System.Text.UTF8Encoding(false));
    }

    [Fact]
    public void NormalizePlan_EmptyRepositoryMakesSourceStepsDependOnScaffold()
    {
        var plan = new TaskPlan
        {
            Goal = "create task tracker",
            Steps =
            [
                new TaskStep
                {
                    Id = "scaffold", Title = "Scaffold solution and projects", Description = "Create solution and project files",
                    AllowedPaths = ["**"], TargetFiles = ["TaskTracker.slnx", "src/TaskTracker.Core/TaskTracker.Core.csproj"]
                },
                new TaskStep
                {
                    Id = "core", Title = "Implement core domain", Description = "Create domain source files",
                    AllowedPaths = ["src/TaskTracker.Core/**"], TargetFiles = ["src/TaskTracker.Core/TaskItem.cs"]
                },
                new TaskStep
                {
                    Id = "tests", Title = "Add tests", Description = "Create xUnit tests",
                    AllowedPaths = ["tests/**"], TargetFiles = ["tests/TaskTracker.Tests/TaskItemTests.cs"]
                }
            ]
        };

        AgentOrchestrator.NormalizePlan(plan, new ProjectIndex { ProjectPath = _project });

        Assert.Contains("scaffold", plan.Steps.Single(x => x.Id == "core").Dependencies);
        Assert.Contains("scaffold", plan.Steps.Single(x => x.Id == "tests").Dependencies);
        Assert.Empty(plan.Steps.Single(x => x.Id == "scaffold").Dependencies);
    }

    [Fact]
    public async Task Run_PromptMemoryAdmissionRejection_PropagatesAndStillCleansOwnedResources()
    {
        var locks = new TrackingProjectLockProvider();
        var workspaces = new TestWorkspaceManager(new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "prompt-admission-workspaces")
        }));
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 1,
            planner: new AdmissionRejectedPlanner(),
            workspaceManager: workspaces,
            projectLockProvider: locks);

        var exception = await Assert.ThrowsAsync<AgentPromptMemoryAdmissionRejectedException>(() =>
            sut.RunAsync(new AgentRunRequest
            {
                Task = "exercise prompt overload boundary",
                ProjectPath = _project
            }, CancellationToken.None));

        Assert.Equal(AgentPromptMemoryAdmissionFailure.QueueFull, exception.Failure);
        Assert.True(locks.Lease?.DisposeCalled);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_root, "prompt-admission-workspaces")));
    }
    [Fact]
    public async Task Run_CompletesAutonomousWorkflow_AfterReviewRepair()
    {
        var reviewer = new FakeReviewer(rejectCount: 1);
        var sut = CreateOrchestrator(reviewer, maxReviews: 3);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            MaxParallelism = 2
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(2, result.ReviewIterations);
        Assert.Single(result.Changes);
        Assert.Equal("public sealed class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.True(result.Validation.IsSuccessful);
    }

    [Fact]
    public async Task Run_UsesExplicitDurableExecutionContextForResultAndProgress()
    {
        var reporter = new CollectingProgressReporter();
        var workspaces = new TestWorkspaceManager(new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "workspaces")
        }));
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            workspaceManager: workspaces);
        var context = new AgentRunExecutionContext(Guid.NewGuid(), Guid.NewGuid(), 1);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, context, reporter, CancellationToken.None);

        Assert.Equal(context.RunId, result.RunId);
        Assert.Equal(1, workspaces.DurableAcquireCount);
        Assert.NotEmpty(reporter.Events);
        Assert.All(reporter.Events, progress => Assert.Equal(context.RunId, progress.RunId));
    }

    [Fact]
    public async Task Run_WithFencedLease_UsesJournaledSourceIntegration()
    {
        var context = CreateDurableContext();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var journal = new TrackingSourceIntegrationJournal(isDurable: false);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            sourceIntegrationJournal: journal,
            executionLeaseAccessor: leaseAccessor);

        using var leaseScope = leaseAccessor.Push(CreateLease(context));
        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, context, NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal("public sealed class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Contains(SourceIntegrationState.Completed, journal.TargetStates);
        Assert.DoesNotContain(SourceIntegrationState.Committed, journal.TargetStates);
    }

    [Fact]
    public async Task Run_DeferredRecoveryCancellation_ReplaysUntilSourceJournalCanSettle()
    {
        using var sourceCancellation = new CancellationTokenSource();
        sourceCancellation.Cancel();
        var context = CreateDurableContext() with
        {
            DeferCancellationUntilSourceIntegration = true,
            SourceIntegrationCancellationToken = sourceCancellation.Token
        };
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var journal = new TrackingSourceIntegrationJournal(isDurable: true);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            sourceIntegrationJournal: journal,
            executionLeaseAccessor: leaseAccessor);

        using var leaseScope = leaseAccessor.Push(CreateLease(context));
        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, context, NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Contains(SourceIntegrationState.RolledBack, journal.TargetStates);
        Assert.DoesNotContain(SourceIntegrationState.Completed, journal.TargetStates);
    }

    [Fact]
    public async Task Run_CallerCancellationAfterCompletedSourceCheckpoint_PreservesSucceededOutcome()
    {
        using var cancellation = new CancellationTokenSource();
        var context = CreateDurableContext();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var memory = new RecordingConversationMemory();
        var reporter = new CollectingProgressReporter();
        var journal = new TrackingSourceIntegrationJournal(
            isDurable: true,
            afterTransition: (state, _) =>
            {
                if (state == SourceIntegrationState.Completed)
                    cancellation.Cancel();
                return Task.CompletedTask;
            });
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            conversationMemory: memory,
            sourceIntegrationJournal: journal,
            executionLeaseAccessor: leaseAccessor);

        using var leaseScope = leaseAccessor.Push(CreateLease(context));
        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, context, reporter, cancellation.Token);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Null(result.FailureReason);
        Assert.Contains(SourceIntegrationState.Completed, journal.TargetStates);
        var completion = Assert.Single(memory.Additions, entry => entry.Type == ConversationEntryType.Integration);
        Assert.False(completion.TokenCanBeCanceled);
        Assert.False(completion.TokenWasCancellationRequested);
        Assert.DoesNotContain(reporter.Events, progress => progress.EventType is "run.cancelled" or "run.timed-out");
    }

    [Fact]
    public async Task Run_CallerCancellationAfterCommittedSourceCheckpoint_PreservesSucceededOutcome()
    {
        using var cancellation = new CancellationTokenSource();
        var context = CreateDurableContext();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var memory = new RecordingConversationMemory();
        var baseCommitSha = new string('1', 40);
        var committedSha = new string('2', 40);
        var git = new StatefulRepositoryGitTool(baseCommitSha, committedSha);
        var workspaceOptions = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "committed-workspaces")
        };
        var workspaces = new CheckpointedBaseHeadWorkspaceManager(
            new WorkspaceManager(workspaceOptions),
            baseCommitSha);
        var journal = new TrackingSourceIntegrationJournal(
            isDurable: true,
            afterTransition: (state, _) =>
            {
                if (state == SourceIntegrationState.Committed)
                    cancellation.Cancel();
                return Task.CompletedTask;
            });
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            conversationMemory: memory,
            workspaceManager: workspaces,
            gitTool: git,
            sourceIntegrationJournal: journal,
            executionLeaseAccessor: leaseAccessor);

        using var leaseScope = leaseAccessor.Push(CreateLease(context));
        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            CommitChanges = true
        }, context, NullAgentRunProgressReporter.Instance, cancellation.Token);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Null(result.FailureReason);
        Assert.Equal(committedSha, result.CommitSha);
        Assert.Contains(SourceIntegrationState.Committed, journal.TargetStates);
        var completion = Assert.Single(memory.Additions, entry => entry.Type == ConversationEntryType.Integration);
        Assert.False(completion.TokenCanBeCanceled);
        Assert.False(completion.TokenWasCancellationRequested);
    }

    [Fact]
    public async Task Run_TimeoutAfterCompletedSourceCheckpoint_PreservesSucceededOutcome()
    {
        var context = CreateDurableContext(maxRunDurationSeconds: 2, remainingRunDuration: TimeSpan.FromSeconds(2));
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var journal = new TrackingSourceIntegrationJournal(
            isDurable: true,
            afterTransition: async (state, token) =>
            {
                if (state == SourceIntegrationState.Completed)
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            configureOptions: options => options.MaxRunDurationSeconds = 2,
            sourceIntegrationJournal: journal,
            executionLeaseAccessor: leaseAccessor);

        using var leaseScope = leaseAccessor.Push(CreateLease(context));
        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, context, NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Null(result.FailureReason);
        Assert.Contains(SourceIntegrationState.Completed, journal.TargetStates);
    }

    [Fact]
    public async Task Run_WithDurableSourceJournalButNoLease_FailsClosedBeforeMutation()
    {
        var context = new AgentRunExecutionContext(Guid.NewGuid(), Guid.NewGuid(), 1);
        var journal = new TrackingSourceIntegrationJournal(isDurable: true);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            sourceIntegrationJournal: journal);

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => sut.RunAsync(
            new AgentRunRequest
            {
                Task = "Make Sample sealed",
                ProjectPath = _project
            },
            context,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("did not install a fenced execution lease", exception.Message, StringComparison.Ordinal);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Empty(journal.TargetStates);
    }

    [Fact]
    public async Task Run_WithMismatchedLeaseAndExecutionContext_FailsClosed()
    {
        var context = CreateDurableContext();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            executionLeaseAccessor: leaseAccessor);
        var mismatched = CreateDurableContext(context.RunId, Guid.NewGuid(), context.AttemptNo);

        using var leaseScope = leaseAccessor.Push(CreateLease(mismatched));
        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => sut.RunAsync(
            new AgentRunRequest
            {
                Task = "Make Sample sealed",
                ProjectPath = _project
            },
            context,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("does not match", exception.Message, StringComparison.Ordinal);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_DurableCommitWithoutCheckpointedBaseHead_FailsBeforeSourceMutation()
    {
        var context = CreateDurableContext();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var journal = new TrackingSourceIntegrationJournal(isDurable: false);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            gitTool: new RepositoryFakeGitTool(),
            sourceIntegrationJournal: journal,
            executionLeaseAccessor: leaseAccessor);

        using var leaseScope = leaseAccessor.Push(CreateLease(context));
        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => sut.RunAsync(
            new AgentRunRequest
            {
                Task = "Make Sample sealed",
                ProjectPath = _project,
                CommitChanges = true
            },
            context,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Empty(journal.TargetStates);
    }

    [Fact]
    public async Task Run_DurableAtomicCommitFromDetachedHeadFailsBeforeSourceMutation()
    {
        var context = CreateDurableContext();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var baseCommitSha = new string('1', 40);
        var git = new AtomicRepositoryFakeGitTool();
        var workspaceOptions = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "detached-head-workspaces")
        };
        var workspaces = new CheckpointedBaseHeadWorkspaceManager(
            new WorkspaceManager(workspaceOptions),
            baseCommitSha,
            sourceBranch: string.Empty);
        var journal = new TrackingSourceIntegrationJournal(isDurable: true);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            workspaceManager: workspaces,
            gitTool: git,
            sourceIntegrationJournal: journal,
            executionLeaseAccessor: leaseAccessor);

        using var leaseScope = leaseAccessor.Push(CreateLease(context));
        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => sut.RunAsync(
            new AgentRunRequest
            {
                Task = "Make Sample sealed",
                ProjectPath = _project,
                CommitChanges = true
            },
            context,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("detached HEAD", exception.Message, StringComparison.Ordinal);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Empty(journal.TargetStates);
        Assert.Equal(0, git.CompareExchangeCalls);
    }

    [Fact]
    public async Task Run_UsesStableDurableCommandContextsForIsolatedAndSourceValidation()
    {
        var commands = new RecordingCommandContextDotnetTool();
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            dotnetTool: commands);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Collection(
            commands.Operations,
            operation => Assert.Equal(new DurableOperationContext("validation/isolated/pass/0", "restore", "isolated-workspace"), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/isolated/pass/0", "build", "isolated-workspace"), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/isolated/pass/0", "test", "isolated-workspace"), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/isolated/pass/0", "quality", "isolated-workspace"), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/source/final", "restore", "source-workspace"), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/source/final", "build", "source-workspace"), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/source/final", "test", "source-workspace"), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/source/final", "quality", "source-workspace"), operation));
    }
    [Fact]
    public async Task Run_DurableValidationBindsReceiptsToWorkspaceIncarnations()
    {
        var commands = new RecordingCommandContextDotnetTool();
        var isolatedWorkspaceId = Guid.NewGuid();
        var isolatedGeneration = Guid.NewGuid();
        var workspaces = new IdentifiedWorkspaceManager(
            new WorkspaceManager(new AgentOptions
            {
                WorkspaceRoot = Path.Combine(_root, "identified-workspaces")
            }),
            isolatedWorkspaceId,
            isolatedGeneration);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            workspaceManager: workspaces,
            dotnetTool: commands);
        var context = new AgentRunExecutionContext(Guid.NewGuid(), Guid.NewGuid(), 1);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, context, NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        var sourceWorkspaceId = OperationIdentity.CreateNodeExecutionId(
            context.RunAttemptId,
            "workspace/source/id");
        var sourceGeneration = OperationIdentity.CreateNodeExecutionId(
            context.RunAttemptId,
            "workspace/source/generation/v1");
        Assert.Collection(
            commands.Operations,
            operation => Assert.Equal(new DurableOperationContext("validation/isolated/pass/0", "restore", "isolated-workspace", isolatedWorkspaceId, isolatedGeneration), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/isolated/pass/0", "build", "isolated-workspace", isolatedWorkspaceId, isolatedGeneration), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/isolated/pass/0", "test", "isolated-workspace", isolatedWorkspaceId, isolatedGeneration), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/isolated/pass/0", "quality", "isolated-workspace", isolatedWorkspaceId, isolatedGeneration), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/source/final", "restore", "source-workspace", sourceWorkspaceId, sourceGeneration), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/source/final", "build", "source-workspace", sourceWorkspaceId, sourceGeneration), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/source/final", "test", "source-workspace", sourceWorkspaceId, sourceGeneration), operation),
            operation => Assert.Equal(new DurableOperationContext("validation/source/final", "quality", "source-workspace", sourceWorkspaceId, sourceGeneration), operation));
    }

    [Fact]
    public async Task Run_CancellationPreservesWorkspaceForDurableTakeover()
    {
        var context = new AgentRunExecutionContext(Guid.NewGuid(), Guid.NewGuid(), 1);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            planner: new CancellingPlanner());

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, context, NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.True(Directory.Exists(Path.Combine(_root, "workspaces", context.RunId.ToString("N"))));
    }

    [Fact]
    public async Task Run_DurableOperationFailurePreservesWorkspaceForManualRecovery()
    {
        var context = new AgentRunExecutionContext(Guid.NewGuid(), Guid.NewGuid(), 1);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            planner: new IndeterminatePlanner());

        await Assert.ThrowsAsync<DurableOperationException>(() => sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, context, NullAgentRunProgressReporter.Instance, CancellationToken.None));

        Assert.True(Directory.Exists(Path.Combine(_root, "workspaces", context.RunId.ToString("N"))));
    }
    [Fact]
    public async Task Run_DurableCommandFailurePreservesWorkspaceForManualRecovery()
    {
        var context = new AgentRunExecutionContext(Guid.NewGuid(), Guid.NewGuid(), 1);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            planner: new IndeterminateCommandPlanner());

        await Assert.ThrowsAsync<DurableOperationException>(() => sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, context, NullAgentRunProgressReporter.Instance, CancellationToken.None));

        Assert.True(Directory.Exists(Path.Combine(_root, "workspaces", context.RunId.ToString("N"))));
    }

    [Fact]
    public async Task Run_PlannerHistoryExcludesEntriesProducedByCurrentDurableRun()
    {
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var memory = new InMemoryConversationMemory();
        var priorRunId = Guid.NewGuid();
        await memory.AddAsync(new ConversationEntry
        {
            ConversationId = conversationId,
            RunId = priorRunId,
            Type = ConversationEntryType.Development,
            Role = "PriorAgent",
            Content = "stable prior-run context"
        }, CancellationToken.None);
        await memory.AddAsync(new ConversationEntry
        {
            ConversationId = conversationId,
            RunId = runId,
            Type = ConversationEntryType.Plan,
            Role = "PlannerAgent",
            Content = "stale plan from crashed execution"
        }, CancellationToken.None);
        var planner = new CapturingPlanner();
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            planner: planner,
            conversationMemory: memory);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            ConversationId = conversationId
        }, new AgentRunExecutionContext(runId, Guid.NewGuid(), 1), new CollectingProgressReporter(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        var history = Assert.IsAssignableFrom<IReadOnlyList<ConversationEntry>>(planner.LastContext!.History);
        var entry = Assert.Single(history);
        Assert.Equal(priorRunId, entry.RunId);
        Assert.Equal("stable prior-run context", entry.Content);
        Assert.DoesNotContain(history, item => item.RunId == runId);
    }

    [Fact]
    public async Task Run_ReportsRealStructuredProgress()
    {
        var reporter = new CollectingProgressReporter();
        var sut = CreateOrchestrator(new FakeReviewer(rejectCount: 0), maxReviews: 2);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Contains(reporter.Events, x => x.EventType == "planning.started");
        Assert.Contains(reporter.Events, x => x.EventType == "plan.created");
        Assert.Contains(reporter.Events, x => x.EventType == "patch.created" && x.WorkItemId == "sample-change");
        Assert.Contains(reporter.Events, x => x.EventType == "review.completed" && x.Approved == true);
        Assert.Contains(reporter.Events, x => x.EventType == "validation.build.completed");
        Assert.Contains(reporter.Events, x => x.EventType == "run.completed");
    }

    [Fact]
    public async Task Run_RemovesRedundantValidationOnlyPlanStep()
    {
        var reviewer = new FakeReviewer(rejectCount: 0);
        var sut = CreateOrchestrator(reviewer, maxReviews: 2, planner: new FakePlannerWithValidationStep());

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed and validate",
            ProjectPath = _project
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.NotNull(result.Plan);
        Assert.Single(result.Plan.Steps);
        Assert.DoesNotContain(result.Plan.Steps, x => x.Id == "validation");
        Assert.Single(result.Changes);
        Assert.True(result.Validation.IsSuccessful);
    }
    [Fact]
    public async Task Run_RemovesRedundantArchitectStep_WhenDeveloperOwnsTheSameTargetFile()
    {
        var reviewer = new FakeReviewer(rejectCount: 0);
        var sut = CreateOrchestrator(reviewer, maxReviews: 2, planner: new FakePlannerWithOverlappingArchitectStep());

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Design and implement the Sample change",
            ProjectPath = _project
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.NotNull(result.Plan);
        var implementation = Assert.Single(result.Plan.Steps);
        Assert.Equal("implementation", implementation.Id);
        Assert.Empty(implementation.Dependencies);
        Assert.Single(result.Changes);
        Assert.Equal("public sealed class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }
    [Fact]
    public async Task Run_StopsAtMaximumReviewIterations_WithoutChangingSource()
    {
        var reviewer = new FakeReviewer(rejectCount: int.MaxValue);
        var sut = CreateOrchestrator(reviewer, maxReviews: 2);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.MaxIterationsExceeded, result.Status);
        Assert.Equal(2, result.ReviewIterations);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_StopsEarlyWhenReviewerFeedbackProducesTheSamePatchRepeatedly()
    {
        var reporter = new CollectingProgressReporter();
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: int.MaxValue),
            maxReviews: 5,
            configureOptions: options => options.MaxRepeatedPatchSelections = 3);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.MaxIterationsExceeded, result.Status);
        Assert.Equal(2, result.ReviewIterations);
        Assert.Contains("无进展循环", result.FailureReason, StringComparison.Ordinal);
        Assert.Contains(reporter.Events, progress => progress.EventType == "work-item.stuck");
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_RejectsUnsafePlannerPathsBeforeDevelopment()
    {
        var plan = new TaskPlan
        {
            Goal = "Unsafe plan",
            Steps = [new TaskStep
            {
                Id = "unsafe",
                Title = "Unsafe",
                Description = "Attempt traversal",
                AllowedPaths = ["../**"],
                TargetFiles = ["Sample.cs"]
            }]
        };
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(plan));

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Unsafe plan",
            ProjectPath = _project
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Contains("非法路径", result.FailureReason, StringComparison.Ordinal);
        Assert.Empty(result.Reviews);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_RejectsConflictingTargetFileOwnershipBeforeDevelopment()
    {
        var plan = new TaskPlan
        {
            Goal = "Conflicting plan",
            Steps =
            [
                new TaskStep { Id = "one", Title = "One", Description = "One", AllowedPaths = ["Sample.cs"], TargetFiles = ["Sample.cs"] },
                new TaskStep { Id = "two", Title = "Two", Description = "Two", AllowedPaths = ["Sample.cs"], TargetFiles = ["Sample.cs"] }
            ]
        };
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(plan));

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Conflicting plan",
            ProjectPath = _project
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Contains("冲突所有权", result.FailureReason, StringComparison.Ordinal);
        Assert.Empty(result.Reviews);
    }

    [Fact]
    public async Task Run_GeneratesCandidatesConcurrently_ExcludesInvalidCandidate_AndUsesJudgeSelection()
    {
        var developer = new CandidateDeveloper(invalidCandidateNumber: 3);
        var judge = new RecordingPatchJudge("sample-change-a1-c2");
        var reporter = new CollectingProgressReporter();
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            developer: developer,
            patchJudge: judge,
            developerCandidateCount: 3);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed using the best candidate",
            ProjectPath = _project,
            DeveloperCandidateCount = 3
        }, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.True(developer.MaxInFlight > 1, "Developer candidates should overlap in flight.");
        Assert.Equal(2, judge.LastCandidateCount);
        var selection = Assert.Single(result.PatchSelections);
        Assert.Equal("sample-change-a1-c2", selection.SelectedCandidateId);
        Assert.False(selection.UsedFallback);
        Assert.Equal(3, selection.Candidates.Count);
        Assert.Contains(selection.Candidates, candidate => !candidate.IsValid && candidate.CandidateId.EndsWith("c3", StringComparison.Ordinal));
        Assert.Equal("public sealed class Sample { public int Version => 2; }", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Contains(reporter.Events, progress => progress.EventType == "patch.candidates.started");
        Assert.Contains(reporter.Events, progress => progress.EventType == "patch.candidate.rejected");
        Assert.Contains(reporter.Events, progress => progress.EventType == "patch.selected");
    }

    [Fact]
    public async Task Run_WhenJudgeReturnsUnknownCandidate_UsesDeterministicFallback()
    {
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            developer: new CandidateDeveloper(),
            patchJudge: new RecordingPatchJudge("unknown-candidate"),
            developerCandidateCount: 3);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            DeveloperCandidateCount = 3
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        var selection = Assert.Single(result.PatchSelections);
        Assert.True(selection.UsedFallback);
        Assert.Equal("sample-change-a1-c1", selection.SelectedCandidateId);
        Assert.Equal("public sealed class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_WhenAllCandidatesAreInvalid_FailsWithoutChangingSource()
    {
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            developer: new CandidateDeveloper(invalidateAll: true),
            patchJudge: new RecordingPatchJudge("sample-change-a1-c1"),
            developerCandidateCount: 3);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            DeveloperCandidateCount = 3
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Empty(result.Changes);
        Assert.Empty(result.Reviews);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_WhenHumanApprovalIsRequested_FailsClosedWithoutChangingSource()
    {
        var sut = CreateOrchestrator(new FakeReviewer(rejectCount: 0), maxReviews: 2);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            RequireHumanApproval = true
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Contains("人工审批", result.FailureReason);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_HumanApprovalFreshCommit_FreezesCandidateEvidence()
    {
        var baseSha = new string('a', 40);
        var commitSha = new string('c', 40);
        var git = new ApprovalCandidateGitTool(baseSha, commitSha);
        var workspaces = new ApprovalWorkspaceManager(_root, baseSha);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            workspaceManager: workspaces,
            gitTool: git);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            RequireHumanApproval = true,
            ApprovalMode = ApprovalIntegrationMode.CherryPick
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.AwaitingApproval, result.Status);
        Assert.Equal(1, git.CommitCalls);
        var approval = Assert.IsType<ApprovalCheckpoint>(result.Approval);
        Assert.Equal(ApprovalGitEvidence.CandidateVersion, approval.CandidateCommitEvidenceVersion);
        Assert.Equal(baseSha, approval.CandidateCommitParentSha);
        Assert.Equal(commitSha, approval.CommitSha);
        Assert.Equal(new string('2', 40), approval.CandidateCommitTreeSha);
        Assert.True(ApprovalGitEvidence.IsSha256(approval.CandidateCommitMessageHash));
        Assert.True(ApprovalGitEvidence.IsSha256(approval.CandidateCommitPatchSetHash));
        Assert.True(ApprovalGitEvidence.IsSha256(approval.CandidateCommitPostTreeHash));
        Assert.Equal(ApprovalGitEvidence.HashPaths(["Sample.cs"]), approval.CandidateCommitAffectedPathsHash);
        Assert.Equal(["Sample.cs"], approval.ChangedFiles);
        Assert.False(git.RevisionDiffCalled);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_HumanApprovalRecoversExistingCandidateCommit_WithoutDuplicateCommit()
    {
        var baseSha = new string('a', 40);
        var commitSha = new string('c', 40);
        var git = new ApprovalCandidateGitTool(baseSha, commitSha, candidateAlreadyExists: true);
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            workspaceManager: new ApprovalWorkspaceManager(_root, baseSha),
            gitTool: git);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            RequireHumanApproval = true
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.AwaitingApproval, result.Status);
        Assert.Equal(0, git.CommitCalls);
        Assert.True(git.RevisionDiffCalled);
        Assert.Equal(commitSha, result.Approval?.CommitSha);
    }

    [Fact]
    public async Task Run_HumanApprovalExistingCandidateWithParentDrift_FailsClosed()
    {
        var baseSha = new string('a', 40);
        var git = new ApprovalCandidateGitTool(baseSha, new string('c', 40), candidateAlreadyExists: true)
        {
            ParentSha = new string('d', 40)
        };
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            workspaceManager: new ApprovalWorkspaceManager(_root, baseSha),
            gitTool: git);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            RequireHumanApproval = true
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Contains("parent", result.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, git.CommitCalls);
    }

    [Fact]
    public async Task Run_HumanApprovalExistingCandidateWithExtraPath_FailsClosed()
    {
        var baseSha = new string('a', 40);
        var git = new ApprovalCandidateGitTool(baseSha, new string('c', 40), candidateAlreadyExists: true)
        {
            CommittedPaths = ["Sample.cs", "secrets.txt"]
        };
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            workspaceManager: new ApprovalWorkspaceManager(_root, baseSha),
            gitTool: git);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            RequireHumanApproval = true
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Contains("路径", result.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, git.CommitCalls);
    }

    [Fact]
    public async Task Run_HumanApprovalExistingCandidateWithMessageDrift_FailsClosed()
    {
        var baseSha = new string('a', 40);
        var git = new ApprovalCandidateGitTool(baseSha, new string('c', 40), candidateAlreadyExists: true)
        {
            MessageOverride = "unrelated commit"
        };
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            workspaceManager: new ApprovalWorkspaceManager(_root, baseSha),
            gitTool: git);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            RequireHumanApproval = true
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Contains("message", result.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, git.CommitCalls);
    }

    [Fact]
    public async Task Run_RejectsPlanThatExceedsConfiguredWorkItemBudget()
    {
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            planner: new OversizedPlanPlanner(),
            configureOptions: options => options.MaxPlanSteps = 1);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make two changes",
            ProjectPath = _project
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Contains("超过上限", result.FailureReason);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_RejectsPatchThatExceedsConfiguredPayloadBudget()
    {
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            configureOptions: options => options.MaxFilePatchCharacters = 16);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_StopsAtConfiguredWallClockTimeout()
    {
        var reporter = new CollectingProgressReporter();
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            planner: new BlockingPlanner(),
            configureOptions: options => options.MaxRunDurationSeconds = 1);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Wait forever",
            ProjectPath = _project
        }, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.TimedOut, result.Status);
        Assert.Contains(reporter.Events, progress => progress.EventType == "run.timed-out");
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_SqlAuthoritativeDispatchDeadlineRaceReturnsTimedOut()
    {
        var reporter = new CollectingProgressReporter();
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            planner: new DeadlineRejectedPlanner());
        var context = CreateDurableContext(
            maxRunDurationSeconds: 60,
            remainingRunDuration: TimeSpan.FromSeconds(30),
            deadlineAtUtc: DateTimeOffset.UtcNow.AddSeconds(30));

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Race the SQL dispatch deadline",
            ProjectPath = _project
        }, context, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.TimedOut, result.Status);
        Assert.Contains("数据库已拒绝新的副作用 dispatch", result.FailureReason, StringComparison.Ordinal);
        Assert.Contains("原始硬上限 60 秒", result.FailureReason, StringComparison.Ordinal);
        Assert.Contains(reporter.Events, progress => progress.EventType == "run.timed-out");
    }

    [Fact]
    public async Task Run_ExpiredDurableDeadlineFailsBeforePlannerOrWorkspace()
    {
        var planner = new CountingPlanner();
        var reporter = new CollectingProgressReporter();
        var workspaces = new TestWorkspaceManager(new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "expired-deadline-workspaces")
        }));
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var context = CreateDurableContext(
            maxRunDurationSeconds: 60,
            remainingRunDuration: TimeSpan.Zero,
            deadlineAtUtc: DateTimeOffset.UtcNow.AddSeconds(-1));
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            planner: planner,
            workspaceManager: workspaces,
            executionLeaseAccessor: leaseAccessor,
            configureOptions: options => options.MaxRunDurationSeconds = 3600);

        using var leaseScope = leaseAccessor.Push(CreateLease(context));
        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Must not start",
            ProjectPath = _project
        }, context, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.TimedOut, result.Status);
        Assert.Contains("原始硬上限 60 秒", result.FailureReason, StringComparison.Ordinal);
        Assert.Equal(0, planner.Calls);
        Assert.Equal(0, workspaces.DurableAcquireCount);
        Assert.Contains(reporter.Events, progress => progress.EventType == "run.timed-out");
        Assert.DoesNotContain(reporter.Events, progress => progress.EventType == "planning.started");
    }

    [Fact]
    public async Task Run_DurableRemainingDurationDoesNotResetFromCurrentWorkerConfiguration()
    {
        var planner = new BlockingPlanner();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var remaining = TimeSpan.FromMilliseconds(100);
        var context = CreateDurableContext(
            maxRunDurationSeconds: 60,
            remainingRunDuration: remaining,
            deadlineAtUtc: DateTimeOffset.UtcNow.Add(remaining));
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            planner: planner,
            executionLeaseAccessor: leaseAccessor,
            configureOptions: options => options.MaxRunDurationSeconds = 3600);
        var started = Stopwatch.GetTimestamp();

        using var leaseScope = leaseAccessor.Push(CreateLease(context));
        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Use only the frozen remaining budget",
            ProjectPath = _project
        }, context, NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal(AgentRunStatus.TimedOut, result.Status);
        Assert.Contains("原始硬上限 60 秒", result.FailureReason, StringComparison.Ordinal);
        Assert.True(
            Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5),
            "A takeover must not receive the current worker's fresh 3600-second timeout.");
    }

    [Fact]
    public async Task Run_FailsWhenConfiguredQualityGateFails()
    {
        var dotnet = new FailingQualityGateDotnetTool();
        var reporter = new CollectingProgressReporter();
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            dotnetTool: dotnet,
            configureOptions: options => options.MaxBuildFixIterations = 0);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project
        }, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.MaxIterationsExceeded, result.Status);
        Assert.False(result.Validation.IsSuccessful);
        Assert.Equal(CommandExecutionStatus.Failed, result.Validation.QualityGates["format"].Status);
        Assert.Contains(reporter.Events, progress => progress.EventType == "validation.format.completed");
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task Run_WhenWorkspaceCleanupThrows_StillDisposesProjectLockLease()
    {
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "cleanup-workspaces") };
        var workspaces = new ThrowingDeleteWorkspaceManager(
            new TestWorkspaceManager(new WorkspaceManager(options)));
        var locks = new TrackingProjectLockProvider();
        var sut = CreateOrchestrator(
            new FakeReviewer(rejectCount: 0),
            maxReviews: 2,
            workspaceManager: workspaces,
            projectLockProvider: locks);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed",
            ProjectPath = _project,
            SourceIdentity = " tenant-a/storage-7/repository-42 "
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal("Workspace cleanup failed after the run completed.", result.FailureReason);
        Assert.Equal("tenant-a/storage-7/repository-42", locks.Request?.SourceIdentity);
        Assert.NotNull(locks.Lease);
        Assert.True(locks.Lease.DisposeCalled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_RepairsDiagnosticNearMiss_WithoutChangingComputedWriteScope(bool standardError)
    {
        var dotnet = new DiagnosticNearMissDotnetTool(standardError);
        var developer = new DiagnosticRepairDeveloper(dotnet);
        var sut = CreateOrchestrator(new FakeReviewer(rejectCount: 0), maxReviews: 2,
            developer: developer, dotnetTool: dotnet);
        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed and repair the finite compiler diagnostic",
            ProjectPath = _project
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(1, result.BuildFixIterations);
        Assert.Equal(2, developer.Calls);
        Assert.NotNull(developer.RepairPaths);
        Assert.Equal(["Sample.cs"], developer.RepairPaths);
        Assert.True(developer.RepairAdmissionElapsed < TimeSpan.FromSeconds(1.5),
            $"Repair admission took {developer.RepairAdmissionElapsed.TotalMilliseconds:F4}ms.");
        Assert.Equal("public sealed class Sample { public int Value => 1; }",
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    private sealed class DiagnosticNearMissDotnetTool(bool standardError) : IDotnetTool
    {
        private int builds;
        public long FailedAt { get; private set; }
        public Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success("restore"));
        public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success("test"));
        public Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken)
        {
            if (++builds != 1) return Task.FromResult(Success("build"));
            var feedback = string.Concat(Enumerable.Repeat("x.csx", 3_276));
            FailedAt = Stopwatch.GetTimestamp();
            return Task.FromResult(new CommandResult
            {
                Status = CommandExecutionStatus.Failed,
                FileName = "dotnet",
                Arguments = "build",
                ExitCode = 1,
                StandardOutput = standardError ? "" : feedback,
                StandardError = standardError ? feedback : ""
            });
        }
        private static CommandResult Success(string command) => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = command,
            ExitCode = 0,
            TotalTests = command == "test" ? 1 : null,
            PassedTests = command == "test" ? 1 : null
        };
    }

    private sealed class DiagnosticRepairDeveloper(DiagnosticNearMissDotnetTool tool) : IDeveloperAgent
    {
        public int Calls { get; private set; }
        public string[]? RepairPaths { get; private set; }
        public TimeSpan RepairAdmissionElapsed { get; private set; }
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            Calls++;
            if (context.WorkItem.RequiredRole == "BuildFixer")
            {
                RepairAdmissionElapsed = Stopwatch.GetElapsedTime(tool.FailedAt);
                RepairPaths = context.WorkItem.AllowedPaths.ToArray();
            }
            var file = context.ProjectIndex.Files.Single(x => x.RelativePath == "Sample.cs");
            return Task.FromResult(new CodePatch
            {
                WorkItemId = context.WorkItem.Id,
                AuthorRole = context.WorkItem.RequiredRole,
                Summary = "Finite repair fixture",
                Changes = [new FilePatch
                {
                    FilePath = "Sample.cs", Operation = PatchOperation.Update,
                    OriginalContent = file.Content, OriginalContentHash = file.ContentHash,
                    NewContent = Calls == 1 ? "public sealed class Sample {}" : "public sealed class Sample { public int Value => 1; }"
                }]
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_RepairReceivesExactlyBoundedFeedback_WithEarlyOrLateValidationFailure(bool failBuild)
    {
        const int limit = 120_000;
        var dotnet = new BoundedFeedbackDotnetTool(failBuild);
        var developer = new BoundedFeedbackRepairDeveloper();
        var sut = CreateOrchestrator(new FakeReviewer(rejectCount: 0), maxReviews: 2,
            developer: developer, dotnetTool: dotnet,
            configureOptions: options => options.MaxValidationFeedbackCharacters = limit);
        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed and repair with bounded diagnostics",
            ProjectPath = _project
        }, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(1, result.BuildFixIterations);
        Assert.Equal(2, developer.Calls);
        Assert.Equal(ValidationFeedbackAssemblyTests.LegacyFeedback(dotnet.FirstValidation, limit), developer.Feedback);
        Assert.NotNull(developer.Feedback);
        Assert.Equal(limit, developer.Feedback.Length);
        Assert.Contains("...[truncated]...", developer.Feedback, StringComparison.Ordinal);
        Assert.Contains("Sample.cs(1): late463", developer.Feedback, StringComparison.Ordinal);
        Assert.NotNull(developer.RepairPaths);
        Assert.Equal(["Sample.cs"], developer.RepairPaths);
        Assert.Equal("public sealed class Sample { public int Value => 463; }",
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    private sealed class BoundedFeedbackDotnetTool(bool failBuild) : IDotnetTool
    {
        private bool _failureReturned;
        public ValidationSummary FirstValidation { get; } = new();
        public Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken)
        {
            var result = Command("restore", true, !_failureReturned);
            if (!_failureReturned) FirstValidation.Restore = result;
            return Task.FromResult(result);
        }
        public Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken)
        {
            var result = Command("build", !failBuild || _failureReturned, !_failureReturned);
            if (!_failureReturned)
            {
                FirstValidation.Build = result;
                if (failBuild) _failureReturned = true;
            }
            return Task.FromResult(result);
        }
        public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken)
        {
            var result = Command("test", true, !_failureReturned);
            if (!_failureReturned) FirstValidation.Test = result;
            return Task.FromResult(result);
        }
        public Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesAsync(
            string projectPath, CancellationToken cancellationToken)
        {
            if (_failureReturned)
                return Task.FromResult<IReadOnlyDictionary<string, CommandResult>>(new Dictionary<string, CommandResult>());
            FirstValidation.QualityGates = new Dictionary<string, CommandResult>
            {
                ["format"] = Command("format", true, true),
                ["lint"] = Command("lint", false, true)
            };
            _failureReturned = true;
            return Task.FromResult<IReadOnlyDictionary<string, CommandResult>>(FirstValidation.QualityGates);
        }
        private static CommandResult Command(string command, bool success, bool verbose)
        {
            const string diagnostic = "\nSample.cs(1): late463\n";
            return new CommandResult
            {
                Status = success ? CommandExecutionStatus.Succeeded : CommandExecutionStatus.Failed,
                FileName = "dotnet",
                Arguments = command,
                ExitCode = success ? 0 : 1,
                StandardOutput = verbose ? new string(command[0], 100_000) : "",
                StandardError = verbose ? new string('e', 100_000 - diagnostic.Length) + diagnostic : "",
                TotalTests = command == "test" ? 1 : null,
                PassedTests = command == "test" ? 1 : null
            };
        }
    }

    private sealed class BoundedFeedbackRepairDeveloper : IDeveloperAgent
    {
        public int Calls { get; private set; }
        public string? Feedback { get; private set; }
        public string[]? RepairPaths { get; private set; }
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            Calls++;
            if (context.WorkItem.RequiredRole == "BuildFixer")
            {
                Feedback = context.ValidationFeedback;
                RepairPaths = context.WorkItem.AllowedPaths.ToArray();
            }
            var file = context.ProjectIndex.Files.Single(x => x.RelativePath == "Sample.cs");
            return Task.FromResult(new CodePatch
            {
                WorkItemId = context.WorkItem.Id,
                AuthorRole = context.WorkItem.RequiredRole,
                Summary = "Bounded validation feedback workflow",
                Changes = [new FilePatch
                {
                    FilePath = "Sample.cs", Operation = PatchOperation.Update,
                    OriginalContent = file.Content, OriginalContentHash = file.ContentHash,
                    NewContent = Calls == 1 ? "public sealed class Sample {}" : "public sealed class Sample { public int Value => 463; }"
                }]
            });
        }
    }

    private static AgentRunExecutionContext CreateDurableContext(
        Guid? runId = null,
        Guid? runAttemptId = null,
        int attemptNo = 1,
        int maxRunDurationSeconds = 3600,
        TimeSpan? remainingRunDuration = null,
        DateTimeOffset? deadlineAtUtc = null) =>
        new(runId ?? Guid.NewGuid(), runAttemptId ?? Guid.NewGuid(), attemptNo)
        {
            DeadlineAtUtc = deadlineAtUtc ?? DateTimeOffset.UtcNow.AddSeconds(maxRunDurationSeconds),
            RemainingRunDuration = remainingRunDuration ?? TimeSpan.FromSeconds(maxRunDurationSeconds),
            MaxRunDurationSeconds = maxRunDurationSeconds
        };

    private static AgentJournalExecutionLease CreateLease(AgentRunExecutionContext context) =>
        new(
            Guid.NewGuid(),
            context.RunId,
            context.RunAttemptId,
            context.AttemptNo,
            "worker-a",
            1,
            "worker/v1",
            "orchestrator/v1",
            32);

    private AgentOrchestrator CreateOrchestrator(
        IReviewerAgent reviewer,
        int maxReviews,
        IPlannerAgent? planner = null,
        IDeveloperAgent? developer = null,
        IPatchJudgeAgent? patchJudge = null,
        int developerCandidateCount = 1,
        Action<AgentOptions>? configureOptions = null,
        IDotnetTool? dotnetTool = null,
        IConversationMemory? conversationMemory = null,
        IWorkspaceManager? workspaceManager = null,
        IGitTool? gitTool = null,
        ISourceIntegrationJournal? sourceIntegrationJournal = null,
        IAgentExecutionLeaseAccessor? executionLeaseAccessor = null,
        IProjectLockProvider? projectLockProvider = null,
        IAgentExecutionBudget? executionBudget = null,
        IProjectIndexer? projectIndexer = null,
        IProjectMemory? projectMemory = null)
    {
        var options = new AgentOptions
        {
            MaxReviewIterations = maxReviews,
            MaxBuildFixIterations = 1,
            MaxParallelism = 3,
            DeveloperCandidateCount = developerCandidateCount,
            MaxDeveloperCandidateCount = 4,
            WorkspaceRoot = Path.Combine(_root, "workspaces")
        };
        configureOptions?.Invoke(options);
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [_root], AllowedExecutables = ["dotnet", "git"] };
        var validator = new ProjectPathValidator(security);
        var indexer = projectIndexer ?? new ProjectIndexer(options);
        var patchApplier = new PatchApplier(validator);
        gitTool ??= new FakeGitTool();
        sourceIntegrationJournal ??= new LocalSourceIntegrationJournal();
        executionLeaseAccessor ??= new AgentExecutionLeaseAccessor();
        var sourceIntegrationFingerprintProvider = new SourceIntegrationFingerprintProvider(validator, options);
        var sourceIntegrationCoordinator = new SourceIntegrationCoordinator(
            sourceIntegrationJournal,
            sourceIntegrationFingerprintProvider,
            patchApplier,
            gitTool,
            NullLogger<SourceIntegrationCoordinator>.Instance);
        return new AgentOrchestrator(
            planner ?? new FakePlanner(),
            developer ?? new FakeDeveloper(),
            patchJudge ?? new FakePatchJudge(),
            reviewer,
            indexer,
            projectMemory ?? new InMemoryProjectMemory(),
            conversationMemory ?? new InMemoryConversationMemory(),
            validator,
            workspaceManager ?? new TestWorkspaceManager(new WorkspaceManager(options)),
            projectLockProvider ?? new ProjectLockProvider(),
            patchApplier,
            dotnetTool ?? new SuccessfulDotnetTool(),
            gitTool,
            sourceIntegrationCoordinator,
            sourceIntegrationFingerprintProvider,
            executionLeaseAccessor,
            executionBudget ?? new AgentExecutionBudget(),
            options,
            NullLogger<AgentOrchestrator>.Instance);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed class ThrowingDeleteWorkspaceManager(IWorkspaceManager inner) : IWorkspaceManager
    {
        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken) =>
            inner.CreateIsolatedWorkspaceAsync(runId, sourcePath, cancellationToken);

        public Task<WorkspaceHandle> AcquireIsolatedWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            string sourcePath,
            CancellationToken cancellationToken) =>
            inner.AcquireIsolatedWorkspaceAsync(executionContext, sourcePath, cancellationToken);

        public async Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken)
        {
            await inner.DeleteWorkspaceAsync(workspace, cancellationToken);
            throw new IOException("Injected workspace cleanup failure.");
        }
    }

    private sealed class TrackingProjectLockProvider : IProjectLockProvider
    {
        public TrackingProjectLockLease? Lease { get; private set; }
        public ProjectLockRequest? Request { get; private set; }

        public ValueTask<IProjectLockLease> AcquireAsync(
            ProjectLockRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Request = request;
            Lease = new TrackingProjectLockLease();
            return ValueTask.FromResult<IProjectLockLease>(Lease);
        }
    }

    private sealed class TrackingProjectLockLease : IProjectLockLease
    {
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public bool DisposeCalled { get; private set; }

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCalled = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestWorkspaceManager(IWorkspaceManager inner) : IWorkspaceManager
    {
        public int DurableAcquireCount { get; private set; }

        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken) =>
            inner.CreateIsolatedWorkspaceAsync(runId, sourcePath, cancellationToken);

        public Task<WorkspaceHandle> AcquireIsolatedWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            string sourcePath,
            CancellationToken cancellationToken)
        {
            DurableAcquireCount++;
            return inner.CreateIsolatedWorkspaceAsync(executionContext.RunId, sourcePath, cancellationToken);
        }

        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken) =>
            inner.DeleteWorkspaceAsync(workspace, cancellationToken);
    }

    private sealed class IdentifiedWorkspaceManager(
        IWorkspaceManager inner,
        Guid workspaceId,
        Guid generation) : IWorkspaceManager
    {
        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken) =>
            inner.CreateIsolatedWorkspaceAsync(runId, sourcePath, cancellationToken);

        public async Task<WorkspaceHandle> AcquireIsolatedWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            string sourcePath,
            CancellationToken cancellationToken)
        {
            var handle = await inner.CreateIsolatedWorkspaceAsync(
                executionContext.RunId,
                sourcePath,
                cancellationToken);
            return new WorkspaceHandle(handle.RootPath, handle.SourcePath, handle.IsTemporary)
            {
                Kind = handle.Kind,
                RepositoryRoot = handle.RepositoryRoot,
                WorktreeRoot = handle.WorktreeRoot,
                TemporaryBranch = handle.TemporaryBranch,
                BaseHeadSha = handle.BaseHeadSha,
                SourceBranch = handle.SourceBranch,
                SourceStatus = handle.SourceStatus,
                WorkspaceId = workspaceId,
                Generation = generation
            };
        }

        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken) =>
            inner.DeleteWorkspaceAsync(workspace, cancellationToken);
    }

    private sealed class CollectingProgressReporter : IAgentRunProgressReporter
    {
        public List<AgentRunProgress> Events { get; } = [];

        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken)
        {
            lock (Events) Events.Add(progress);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StaticPlanner(TaskPlan plan) : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) =>
            Task.FromResult(plan);
    }

    private sealed class CancellingPlanner : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) =>
            throw new OperationCanceledException("simulated host interruption", cancellationToken);
    }

    private sealed class DeadlineRejectedPlanner : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) =>
            throw new DurableOperationDeadlineExceededException("simulated SQL-authoritative deadline rejection");
    }

    private sealed class IndeterminatePlanner : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) =>
            throw new DurableOperationException("simulated indeterminate durable dispatch");
    }

    private sealed class IndeterminateCommandPlanner : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) =>
            throw new DurableOperationException("simulated indeterminate command dispatch");
    }
    private sealed class CountingPlanner : IPlannerAgent
    {
        public int Calls { get; private set; }

        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return new FakePlanner().CreatePlanAsync(context, cancellationToken);
        }
    }

    private sealed class FakePlanner : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) => Task.FromResult(new TaskPlan
        {
            Goal = "Make Sample sealed",
            Summary = "Update the sample type",
            Steps = [new TaskStep
            {
                Id = "sample-change",
                Title = "Update Sample",
                Description = "Make Sample sealed",
                Module = "Core",
                RequiredRole = "BackendDeveloper",
                AllowedPaths = ["Sample.cs"],
                TargetFiles = ["Sample.cs"],
                AcceptanceCriteria = ["Sample is sealed"]
            }]
        });
    }

    private sealed class OversizedPlanPlanner : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) => Task.FromResult(new TaskPlan
        {
            Goal = "Two independent changes",
            Steps =
            [
                new TaskStep { Id = "one", Title = "One", Description = "One", AllowedPaths = ["Sample.cs"] },
                new TaskStep { Id = "two", Title = "Two", Description = "Two", AllowedPaths = ["Sample.cs"] }
            ]
        });
    }

    private sealed class CapturingPlanner : IPlannerAgent
    {
        public PlannerContext? LastContext { get; private set; }

        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken)
        {
            LastContext = context;
            return new FakePlanner().CreatePlanAsync(context, cancellationToken);
        }
    }

    private sealed class BlockingPlanner : IPlannerAgent
    {
        public async Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable");
        }
    }

    private sealed class FakePlannerWithValidationStep : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) => Task.FromResult(new TaskPlan
        {
            Goal = "Make Sample sealed and validate",
            Summary = "Update the sample type and then validate",
            Steps =
            [
                new TaskStep
                {
                    Id = "sample-change",
                    Title = "Update Sample",
                    Description = "Make Sample sealed",
                    Module = "Core",
                    RequiredRole = "BackendDeveloper",
                    AllowedPaths = ["Sample.cs"],
                    TargetFiles = ["Sample.cs"],
                    AcceptanceCriteria = ["Sample is sealed"]
                },
                new TaskStep
                {
                    Id = "validation",
                    Title = "Build and run tests",
                    Description = "Restore, build, test and validate the project",
                    Module = "SolutionValidation",
                    RequiredRole = "TestEngineer",
                    Dependencies = ["sample-change"],
                    AllowedPaths = ["**"],
                    TargetFiles = ["Sample.cs"],
                    AcceptanceCriteria = ["Build and tests pass"]
                }
            ]
        });
    }
    private sealed class AdmissionRejectedPlanner : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) =>
            Task.FromException<TaskPlan>(new AgentPromptMemoryAdmissionRejectedException(
                AgentPromptMemoryAdmissionFailure.QueueFull,
                requestedCharacters: 777123,
                capacityCharacters: 999999));
    }
    private sealed class FakePlannerWithOverlappingArchitectStep : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) => Task.FromResult(new TaskPlan
        {
            Goal = "Design and implement the Sample change",
            Summary = "Avoid assigning the same file to an architect and developer",
            Steps =
            [
                new TaskStep
                {
                    Id = "architecture",
                    Title = "Define the Sample contract",
                    Description = "Review and define the implementation boundary",
                    Module = "Core",
                    RequiredRole = "Architect",
                    AllowedPaths = ["Sample.cs"],
                    TargetFiles = ["Sample.cs"],
                    AcceptanceCriteria = ["Contract is defined"]
                },
                new TaskStep
                {
                    Id = "implementation",
                    Title = "Implement the Sample contract",
                    Description = "Make Sample sealed",
                    Module = "Core",
                    RequiredRole = "BackendDeveloper",
                    Dependencies = ["architecture"],
                    AllowedPaths = ["Sample.cs"],
                    TargetFiles = ["Sample.cs"],
                    AcceptanceCriteria = ["Sample is sealed"]
                }
            ]
        });
    }
    private sealed class FakeDeveloper : IDeveloperAgent
    {
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            var file = context.ProjectIndex.Files.Single(x => x.RelativePath == "Sample.cs");
            return Task.FromResult(new CodePatch
            {
                WorkItemId = context.WorkItem.Id,
                AuthorRole = context.WorkItem.RequiredRole,
                Summary = "Make Sample sealed",
                Changes = [new FilePatch
                {
                    FilePath = "Sample.cs",
                    Operation = PatchOperation.Update,
                    OriginalContentHash = file.ContentHash,
                    OriginalContent = file.Content,
                    NewContent = "public sealed class Sample {}",
                    UnifiedDiff = "-public class Sample {}\n+public sealed class Sample {}",
                    Reason = "Prevent inheritance"
                }]
            });
        }
    }

    private sealed class FakePatchJudge : IPatchJudgeAgent
    {
        public Task<PatchJudgeDecision> SelectBestAsync(PatchJudgeContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new PatchJudgeDecision
            {
                SelectedCandidateId = context.Candidates[0].CandidateId,
                Summary = "Selected first candidate"
            });
    }

    private sealed class CandidateDeveloper(int? invalidCandidateNumber = null, bool invalidateAll = false) : IDeveloperAgent
    {
        private int _inFlight;
        private int _maxInFlight;
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public async Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            var inFlight = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                var observed = Volatile.Read(ref _maxInFlight);
                if (observed >= inFlight || Interlocked.CompareExchange(ref _maxInFlight, inFlight, observed) == observed)
                    break;
            }

            try
            {
                await Task.Delay(40, cancellationToken);
                var file = context.ProjectIndex.Files.Single(x => x.RelativePath == "Sample.cs");
                var candidateNumber = int.Parse(context.CandidateId![^1..], System.Globalization.CultureInfo.InvariantCulture);
                var invalid = invalidateAll || candidateNumber == invalidCandidateNumber;
                var content = candidateNumber switch
                {
                    1 => "public sealed class Sample {}",
                    2 => "public sealed class Sample { public int Version => 2; }",
                    _ => "public sealed class Sample { public int Version => 3; public string Name => nameof(Sample); }"
                };
                return new CodePatch
                {
                    WorkItemId = context.WorkItem.Id,
                    AuthorRole = context.WorkItem.RequiredRole,
                    Summary = context.CandidateStrategy ?? string.Empty,
                    Changes = [new FilePatch
                    {
                        FilePath = "Sample.cs",
                        Operation = PatchOperation.Update,
                        OriginalContentHash = invalid ? "invalid-hash" : file.ContentHash,
                        OriginalContent = file.Content,
                        NewContent = content,
                        UnifiedDiff = $"-{file.Content}\n+{content}",
                        Reason = "Candidate implementation"
                    }]
                };
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    private sealed class RecordingPatchJudge(string selectedCandidateId) : IPatchJudgeAgent
    {
        public int LastCandidateCount { get; private set; }

        public Task<PatchJudgeDecision> SelectBestAsync(PatchJudgeContext context, CancellationToken cancellationToken)
        {
            LastCandidateCount = context.Candidates.Count;
            return Task.FromResult(new PatchJudgeDecision
            {
                SelectedCandidateId = selectedCandidateId,
                Summary = "Test judge selection",
                Scores = context.Candidates.Select((candidate, index) => new PatchCandidateScore
                {
                    CandidateId = candidate.CandidateId,
                    TotalScore = 90 - index
                }).ToList()
            });
        }
    }

    private sealed class FakeReviewer(int rejectCount) : IReviewerAgent
    {
        private int _calls;
        public Task<ReviewResult> ReviewAsync(ReviewerContext context, CancellationToken cancellationToken)
        {
            var approved = Interlocked.Increment(ref _calls) > rejectCount;
            return Task.FromResult(new ReviewResult
            {
                Approved = approved,
                Summary = approved ? "Approved" : "Please improve",
                Issues = approved ? [] : [new ReviewIssue { FilePath = "Sample.cs", Severity = ReviewSeverity.Medium, Category = ReviewCategory.Maintainability, Problem = "Needs another pass", Suggestion = "Regenerate patch" }]
            });
        }
    }

    private sealed class RecordingCommandContextDotnetTool : IDotnetTool
    {
        public List<DurableOperationContext> Operations { get; } = [];

        public Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Durable restore overload was not used.");

        public Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Durable build overload was not used.");

        public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Durable test overload was not used.");

        public Task<CommandResult> RestoreAsync(
            string projectPath,
            DurableOperationContext operation,
            CancellationToken cancellationToken) => RecordAsync(operation, "restore");

        public Task<CommandResult> BuildAsync(
            string projectPath,
            DurableOperationContext operation,
            CancellationToken cancellationToken) => RecordAsync(operation, "build");

        public Task<CommandResult> TestAsync(
            string projectPath,
            DurableOperationContext operation,
            CancellationToken cancellationToken) => RecordAsync(operation, "test", test: true);

        public Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesAsync(
            string projectPath,
            DurableOperationContext operation,
            CancellationToken cancellationToken)
        {
            Operations.Add(operation);
            return Task.FromResult<IReadOnlyDictionary<string, CommandResult>>(
                new Dictionary<string, CommandResult>(StringComparer.OrdinalIgnoreCase));
        }

        private Task<CommandResult> RecordAsync(DurableOperationContext operation, string command, bool test = false)
        {
            Operations.Add(operation);
            return Task.FromResult(new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded,
                FileName = "dotnet",
                Arguments = command,
                ExitCode = 0,
                TotalTests = test ? 1 : null,
                PassedTests = test ? 1 : null
            });
        }
    }
    private sealed class SuccessfulDotnetTool : IDotnetTool
    {
        public Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success("restore"));
        public Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success("build"));
        public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success("test"));
        private static CommandResult Success(string command) => new() { Status = CommandExecutionStatus.Succeeded, FileName = "dotnet", Arguments = command, ExitCode = 0 };
    }

    private sealed class FailingQualityGateDotnetTool : IDotnetTool
    {
        public Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success("restore"));
        public Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success("build"));
        public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success("test"));

        public Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, CommandResult>>(new Dictionary<string, CommandResult>(StringComparer.OrdinalIgnoreCase)
            {
                ["format"] = new() { Status = CommandExecutionStatus.Failed, FileName = "dotnet", Arguments = "format --verify-no-changes", ExitCode = 2 }
            });

        private static CommandResult Success(string command) => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = command,
            ExitCode = 0,
            TotalTests = command == "test" ? 1 : null,
            PassedTests = command == "test" ? 1 : null
        };
    }

    private sealed class RecordingConversationMemory : IConversationMemory
    {
        private readonly InMemoryConversationMemory _inner = new();

        public List<RecordedConversationAddition> Additions { get; } = [];

        public async Task<ConversationEntry> AddAsync(
            AgentResourceOwner owner,
            ConversationEntry entry,
            CancellationToken cancellationToken)
        {
            Additions.Add(new RecordedConversationAddition(
                entry.Type,
                cancellationToken.CanBeCanceled,
                cancellationToken.IsCancellationRequested));
            return await _inner.AddAsync(owner, entry, cancellationToken);
        }

        public Task<IReadOnlyList<ConversationEntry>> GetAsync(
            AgentResourceOwner owner,
            Guid conversationId,
            CancellationToken cancellationToken) =>
            _inner.GetAsync(owner, conversationId, cancellationToken);

        public Task<IReadOnlyList<ConversationEntry>> GetAsync(
            AgentResourceOwner owner,
            Guid conversationId,
            long afterSequence,
            int limit,
            CancellationToken cancellationToken) =>
            _inner.GetAsync(owner, conversationId, afterSequence, limit, cancellationToken);
    }

    private sealed record RecordedConversationAddition(
        ConversationEntryType Type,
        bool TokenCanBeCanceled,
        bool TokenWasCancellationRequested);

    private sealed class CheckpointedBaseHeadWorkspaceManager(
        IWorkspaceManager inner,
        string baseHeadSha,
        string? sourceBranch = null) : IWorkspaceManager
    {
        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken) =>
            inner.CreateIsolatedWorkspaceAsync(runId, sourcePath, cancellationToken);

        public async Task<WorkspaceHandle> AcquireIsolatedWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            string sourcePath,
            CancellationToken cancellationToken)
        {
            var handle = await inner.CreateIsolatedWorkspaceAsync(
                executionContext.RunId,
                sourcePath,
                cancellationToken);
            return new WorkspaceHandle(handle.RootPath, handle.SourcePath, handle.IsTemporary)
            {
                Kind = handle.Kind,
                RepositoryRoot = handle.RepositoryRoot,
                WorktreeRoot = handle.WorktreeRoot,
                TemporaryBranch = handle.TemporaryBranch,
                BaseHeadSha = baseHeadSha,
                SourceBranch = sourceBranch ?? handle.SourceBranch,
                SourceStatus = handle.SourceStatus,
                CheckpointManaged = handle.CheckpointManaged,
                JobId = handle.JobId,
                RunId = handle.RunId,
                RunAttemptId = handle.RunAttemptId,
                AttemptNo = handle.AttemptNo,
                WorkspaceId = handle.WorkspaceId,
                Generation = handle.Generation,
                MarkerRoot = handle.MarkerRoot,
                MarkerHash = handle.MarkerHash,
                SourceIdentity = handle.SourceIdentity,
                RepositoryIdentity = handle.RepositoryIdentity,
                ProjectRelativePath = handle.ProjectRelativePath
            };
        }

        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken) =>
            inner.DeleteWorkspaceAsync(workspace, cancellationToken);
    }

    private sealed class ApprovalWorkspaceManager(string root, string baseHeadSha) : IWorkspaceManager
    {
        private string? _workspacePath;

        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken) => CreateAsync(runId, sourcePath, cancellationToken);

        public Task<WorkspaceHandle> AcquireIsolatedWorkspaceAsync(
            AgentRunExecutionContext executionContext,
            string sourcePath,
            CancellationToken cancellationToken) => CreateAsync(executionContext.RunId, sourcePath, cancellationToken);

        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(workspace.RootPath)) Directory.Delete(workspace.RootPath, recursive: true);
            return Task.CompletedTask;
        }

        private Task<WorkspaceHandle> CreateAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _workspacePath = Path.Combine(root, "approval-workspaces", runId.ToString("N"));
            Directory.CreateDirectory(_workspacePath);
            foreach (var file in Directory.EnumerateFiles(sourcePath, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourcePath, file);
                var target = Path.Combine(_workspacePath, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }

            return Task.FromResult(new WorkspaceHandle(_workspacePath, sourcePath, isTemporary: true)
            {
                Kind = WorkspaceIsolationKind.GitWorktree,
                RepositoryRoot = sourcePath,
                WorktreeRoot = _workspacePath,
                TemporaryBranch = $"coding-agent/{runId:N}",
                BaseHeadSha = baseHeadSha,
                SourceBranch = "main",
                SourceStatus = string.Empty,
                ProjectRelativePath = "."
            });
        }
    }

    private sealed class ApprovalCandidateGitTool : IGitTool
    {
        private readonly string _baseHeadSha;
        private readonly string _candidateCommitSha;
        private string _head;
        private string? _message;

        public ApprovalCandidateGitTool(
            string baseHeadSha,
            string candidateCommitSha,
            bool candidateAlreadyExists = false)
        {
            _baseHeadSha = baseHeadSha;
            _candidateCommitSha = candidateCommitSha;
            _head = candidateAlreadyExists ? candidateCommitSha : baseHeadSha;
            _message = candidateAlreadyExists ? "feat(agent): Make Sample sealed" : null;
            ParentSha = baseHeadSha;
        }

        public int CommitCalls { get; private set; }
        public bool RevisionDiffCalled { get; private set; }
        public string WorkingDiff { get; set; } = "working diff";
        public string ParentSha { get; set; }
        public string? MessageOverride { get; set; }
        public IReadOnlyList<string> CommittedPaths { get; set; } = ["Sample.cs"];

        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult<string?>(_head);
        public Task<string?> GetCurrentReferenceAsync(string projectPath, CancellationToken cancellationToken)
        {
            var directory = new DirectoryInfo(projectPath);
            var runId = directory.Name;
            return Task.FromResult<string?>($"refs/heads/coding-agent/{runId}");
        }
        public Task<string?> GetReferenceObjectIdAsync(
            string projectPath,
            string referenceName,
            CancellationToken cancellationToken) => Task.FromResult<string?>(_head);
        public Task<string?> GetCommitParentShaAsync(
            string projectPath,
            string revision,
            CancellationToken cancellationToken) => Task.FromResult<string?>(ParentSha);
        public Task<string?> GetTreeShaAsync(
            string projectPath,
            string revision,
            CancellationToken cancellationToken) => Task.FromResult<string?>(new string('2', 40));
        public Task<string?> GetCommitMessageAsync(
            string projectPath,
            string revision,
            CancellationToken cancellationToken) => Task.FromResult(MessageOverride ?? _message);
        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(Success("diff", WorkingDiff));
        public Task<CommandResult> DiffAsync(
            string projectPath,
            string baseRevision,
            string targetRevision,
            CancellationToken cancellationToken)
        {
            RevisionDiffCalled = true;
            return Task.FromResult(Success("diff revisions", "committed diff"));
        }
        public Task<IReadOnlyList<string>> GetChangedFilesAsync(
            string projectPath,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(
                string.Equals(_head, _baseHeadSha, StringComparison.OrdinalIgnoreCase) ? ["Sample.cs"] : []);
        public Task<IReadOnlyList<string>?> GetChangedFilesBetweenAsync(
            string projectPath,
            string baseRevision,
            string targetRevision,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>?>(CommittedPaths);
        public Task<CommandResult> StatusAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(Success("status"));
        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken)
        {
            CommitCalls++;
            _message = message;
            _head = _candidateCommitSha;
            CommittedPaths = relativePaths.ToArray();
            return Task.FromResult(Success("commit"));
        }

        private static CommandResult Success(string arguments, string output = "") => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "git",
            Arguments = arguments,
            StandardOutput = output,
            ExitCode = 0
        };
    }

    private sealed class TrackingSourceIntegrationJournal(
        bool isDurable,
        Func<SourceIntegrationState, CancellationToken, Task>? afterTransition = null) : ISourceIntegrationJournal
    {
        private readonly LocalSourceIntegrationJournal _inner = new();

        public bool IsDurable { get; } = isDurable;
        public List<SourceIntegrationState> TargetStates { get; } = [];

        public Task<SourceIntegrationSnapshot> GetOrCreateAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationDefinition definition,
            CancellationToken cancellationToken = default) =>
            _inner.GetOrCreateAsync(lease, definition, cancellationToken);

        public Task<SourceIntegrationSnapshot> AcquireAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationDefinition definition,
            CancellationToken cancellationToken = default) =>
            _inner.AcquireAsync(lease, definition, cancellationToken);

        public async Task<SourceIntegrationSnapshot> TransitionAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationTransition transition,
            CancellationToken cancellationToken = default)
        {
            var snapshot = await _inner.TransitionAsync(lease, transition, cancellationToken);
            TargetStates.Add(transition.TargetState);
            if (afterTransition is not null)
                await afterTransition(transition.TargetState, cancellationToken);
            return snapshot;
        }

        public Task<SourceIntegrationSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            SourceIntegrationTransition transition,
            CancellationToken cancellationToken = default) =>
            _inner.MarkManualRecoveryAsync(lease, transition, cancellationToken);
    }

    private sealed class StatefulRepositoryGitTool(
        string baseCommitSha,
        string committedSha) : IGitTool
    {
        private string _headSha = baseCommitSha;
        private string? _headMessage;

        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(_headSha);
        }

        public Task<string?> GetHeadCommitMessageAsync(
            string projectPath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_headMessage);
        }

        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded,
                FileName = "git",
                Arguments = "diff",
                ExitCode = 0
            });

        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _headMessage = message;
            _headSha = committedSha;
            return Task.FromResult(new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded,
                FileName = "git",
                Arguments = "commit",
                ExitCode = 0
            });
        }
    }

    private sealed class AtomicRepositoryFakeGitTool : IGitTool
    {
        public bool SupportsAtomicReferenceUpdates => true;
        public int CompareExchangeCalls { get; private set; }

        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(new string('1', 40));

        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded });

        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded });

        public Task<GitReferenceUpdateResult> CompareExchangeReferenceAsync(
            string projectPath,
            string referenceName,
            string newObjectId,
            string expectedOldObjectId,
            IProjectLockLease mutationLease,
            CancellationToken cancellationToken)
        {
            CompareExchangeCalls++;
            return Task.FromResult(new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Updated,
                ReferenceName = referenceName,
                ObservedObjectId = newObjectId
            });
        }
    }

    private sealed class RepositoryFakeGitTool : IGitTool
    {
        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>("1111111111111111111111111111111111111111");
        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded });
        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded });
    }

    private sealed class FakeGitTool : IGitTool
    {
        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded });
        public Task<CommandResult> CommitAsync(string projectPath, string message, IReadOnlyCollection<string> relativePaths, CancellationToken cancellationToken) => Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded });
    }
}









