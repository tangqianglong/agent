using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Memory;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    public static IEnumerable<object[]> RunInputBooleanBoundaries()
    {
        foreach (var initial in new[] { false, true })
        foreach (var boundary in new[] { "lease.read", "budget.begin", "planning.started", "developer.return", "validation.started" })
            yield return [initial, boundary];
    }

    [Theory]
    [MemberData(nameof(RunInputBooleanBoundaries))]
    public async Task RunInput_ApprovalRequirementCannotChangeAfterEntry(bool initial, string boundary)
    {
        var request = RunPolicyRequest();
        request.RequireHumanApproval = initial;
        var hooks = new RunInputMutation(boundary, () => request.RequireHumanApproval = !initial);
        var git = new ApprovalCandidateGitTool(new string('b', 40), new string('c', 40));
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, developer: hooks.Developer(new FakeDeveloper()),
            gitTool: git, workspaceManager: new ApprovalWorkspaceManager(_root, new string('b', 40)),
            executionBudget: hooks.Budget, executionLeaseAccessor: hooks.Lease);

        var result = await sut.RunAsync(request, hooks.Reporter, CancellationToken.None);

        Assert.Equal(1, hooks.Calls);
        Assert.Equal(initial ? AgentRunStatus.AwaitingApproval : AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(initial, result.Approval is not null);
        Assert.Equal(initial ? 1 : 0, git.CommitCalls);
        Assert.Equal(initial ? "public class Sample {}" : "public sealed class Sample {}",
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [MemberData(nameof(RunInputBooleanBoundaries))]
    public async Task RunInput_ApprovalIntegrationModeCannotChangeAfterEntry(bool cherryPick, string boundary)
    {
        var request = RunPolicyRequest();
        request.RequireHumanApproval = true;
        var expected = cherryPick ? ApprovalIntegrationMode.CherryPick : ApprovalIntegrationMode.CommitOnly;
        request.ApprovalMode = expected;
        var hooks = new RunInputMutation(boundary, () => request.ApprovalMode = cherryPick
            ? ApprovalIntegrationMode.CommitOnly : ApprovalIntegrationMode.CherryPick);
        var git = new ApprovalCandidateGitTool(new string('b', 40), new string('c', 40));
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, developer: hooks.Developer(new FakeDeveloper()),
            gitTool: git, workspaceManager: new ApprovalWorkspaceManager(_root, new string('b', 40)),
            executionBudget: hooks.Budget, executionLeaseAccessor: hooks.Lease);

        var result = await sut.RunAsync(request, hooks.Reporter, CancellationToken.None);

        Assert.Equal(1, hooks.Calls);
        Assert.Equal(AgentRunStatus.AwaitingApproval, result.Status);
        var approval = Assert.IsType<ApprovalCheckpoint>(result.Approval);
        Assert.Equal(expected, approval.IntegrationMode);
        Assert.Equal(["Sample.cs"], approval.ChangedFiles);
        Assert.Equal(1, git.CommitCalls);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    public static IEnumerable<object[]> RunInputCommitBoundaries() => RunInputBooleanBoundaries().Concat(
        new[] { new object[] { false, "integration.started" }, new object[] { true, "integration.started" } });

    [Theory]
    [MemberData(nameof(RunInputCommitBoundaries))]
    public async Task RunInput_CommitChoiceCannotChangeAfterEntry(bool initial, string boundary)
    {
        var request = RunPolicyRequest();
        request.CommitChanges = initial;
        var hooks = new RunInputMutation(boundary, () => request.CommitChanges = !initial);
        var git = new ApprovalCandidateGitTool(new string('b', 40), new string('c', 40));
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, developer: hooks.Developer(new FakeDeveloper()),
            gitTool: git, executionBudget: hooks.Budget, executionLeaseAccessor: hooks.Lease);

        var result = await sut.RunAsync(request, hooks.Reporter, CancellationToken.None);

        Assert.Equal(1, hooks.Calls);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Null(result.Approval);
        Assert.Equal(initial ? 1 : 0, git.CommitCalls);
        Assert.Equal(initial ? new string('c', 40) : null, result.CommitSha);
        if (initial) Assert.Equal(["Sample.cs"], git.CommittedPaths);
        Assert.Equal("public sealed class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [InlineData(false, "lease.read")]
    [InlineData(true, "lease.read")]
    [InlineData(false, "planning.started")]
    [InlineData(true, "planning.started")]
    [InlineData(false, "integration.started")]
    [InlineData(true, "integration.started")]
    public async Task RunInput_DurableCommitAdmissionCannotBeBypassedOrEnabledByMutation(bool commit, string boundary)
    {
        var request = RunPolicyRequest();
        request.CommitChanges = commit;
        request.SourceIdentity = "tenant-a/durable-repository";
        var hooks = new RunInputMutation(boundary, () => request.CommitChanges = !commit);
        var context = CreateDurableContext();
        var journal = new TrackingSourceIntegrationJournal(isDurable: false);
        var git = new ApprovalCandidateGitTool(new string('b', 40), new string('c', 40));
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, sourceIntegrationJournal: journal,
            gitTool: git, executionBudget: hooks.Budget, executionLeaseAccessor: hooks.Lease);
        using var lease = hooks.Lease.Push(CreateLease(context));

        if (commit)
        {
            var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                sut.RunAsync(request, context, hooks.Reporter, CancellationToken.None));
            Assert.Contains("immutable base HEAD", exception.Message, StringComparison.Ordinal);
            Assert.Empty(journal.TargetStates);
        }
        else
        {
            var result = await sut.RunAsync(request, context, hooks.Reporter, CancellationToken.None);
            Assert.Equal(AgentRunStatus.Succeeded, result.Status);
            Assert.Equal(context.RunId, result.RunId);
            Assert.True(result.DurableSourceIntegrationTerminal);
            Assert.Contains(SourceIntegrationState.Completed, journal.TargetStates);
        }
        Assert.Equal(1, hooks.Calls);
        Assert.Equal(0, git.CommitCalls);
        Assert.Equal(commit ? "public class Sample {}" : "public sealed class Sample {}",
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    public static IEnumerable<object[]> RunInputSourceBoundaries()
    {
        foreach (var field in new[] { "ProjectPath", "SourceIdentity" })
        foreach (var boundary in new[] { "lease.read", "budget.begin", "planning.started" })
            yield return [field, boundary];
    }

    [Theory]
    [MemberData(nameof(RunInputSourceBoundaries))]
    public async Task RunInput_SourcePathAndLockIdentityRemainBoundToEntry(string field, string boundary)
    {
        var alternate = RunInputCreateAlternateProject();
        var request = RunPolicyRequest();
        request.SourceIdentity = " tenant-a/repository-e\u0301 ";
        var hooks = new RunInputMutation(boundary, () =>
        {
            if (field == "ProjectPath") request.ProjectPath = alternate;
            else request.SourceIdentity = "tenant-b/repository-other";
        });
        var locks = new TrackingProjectLockProvider();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, projectLockProvider: locks,
            executionBudget: hooks.Budget, executionLeaseAccessor: hooks.Lease);

        var result = await sut.RunAsync(request, hooks.Reporter, CancellationToken.None);

        Assert.Equal(1, hooks.Calls);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(_project, locks.Request?.ProjectPath);
        Assert.Equal("tenant-a/repository-\u00e9", locks.Request?.SourceIdentity);
        Assert.Equal("tenant-a/repository-\u00e9", request.SourceIdentity);
        Assert.Equal("public sealed class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(alternate, "Sample.cs")));
    }

    [Theory]
    [MemberData(nameof(RunInputSourceBoundaries))]
    public async Task RunInput_InvalidAdmittedSourceCannotBeLaunderedByCallback(string field, string boundary)
    {
        var request = RunPolicyRequest();
        if (field == "ProjectPath") request.ProjectPath = Path.Combine(_root, "missing-input-project");
        else request.SourceIdentity = "invalid\nidentity";
        var hooks = new RunInputMutation(boundary, () =>
        {
            request.ProjectPath = _project;
            request.SourceIdentity = "tenant-a/valid-repository";
        });
        var locks = new TrackingProjectLockProvider();
        var planner = new CountingPlanner();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: planner, projectLockProvider: locks,
            executionBudget: hooks.Budget, executionLeaseAccessor: hooks.Lease);

        var result = await sut.RunAsync(request, hooks.Reporter, CancellationToken.None);

        Assert.Equal(1, hooks.Calls);
        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.NotEmpty(result.FailureReason!);
        Assert.Null(locks.Request);
        Assert.Equal(0, planner.Calls);
        Assert.Empty(result.Changes);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [InlineData("lease.read")]
    [InlineData("budget.begin")]
    [InlineData("planning.started")]
    [InlineData("project.indexed")]
    [InlineData("plan.created")]
    [InlineData("development.batch.started")]
    [InlineData("developer.return")]
    [InlineData("validation.repair.started")]
    public async Task RunInput_RequirementRemainsConsistentInMemoryPlanningJudgingAndRepair(string boundary)
    {
        const string expected = "Keep the admitted requirement through normal and repair work";
        var request = RunPolicyRequest();
        request.Task = expected;
        var hooks = new RunInputMutation(boundary, () => request.Task = "Replacement requirement not admitted");
        var memory = new InMemoryConversationMemory();
        var planner = new CapturingPlanner();
        var reviewer = new RunInputReviewer();
        var judge = new RunInputJudge();
        var sut = CreateOrchestrator(reviewer, 2, planner: planner, developerCandidateCount: 2,
            developer: hooks.Developer(new RunInputRepairDeveloper()), patchJudge: judge, conversationMemory: memory,
            dotnetTool: new BoundedFeedbackDotnetTool(failBuild: true),
            executionBudget: hooks.Budget, executionLeaseAccessor: hooks.Lease);

        var result = await sut.RunAsync(request, hooks.Reporter, CancellationToken.None);

        Assert.True(hooks.Calls > 0);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(1, result.BuildFixIterations);
        Assert.Equal(expected, planner.LastContext?.Requirement);
        Assert.Equal(2, reviewer.Contexts.Count);
        Assert.Equal(2, judge.Contexts.Count);
        Assert.All(reviewer.Contexts, c => Assert.Equal(expected, c.Requirement));
        Assert.All(judge.Contexts, c => Assert.Equal(expected, c.Requirement));
        Assert.Contains(reviewer.Contexts, c => c.WorkItem.RequiredRole == "BuildFixer");
        var history = await memory.GetAsync(result.ResourceOwner, result.ConversationId, CancellationToken.None);
        Assert.Equal(expected, Assert.Single(history, e => e.Type == ConversationEntryType.UserRequirement).Content);
        Assert.Equal("public sealed class Sample { public int Value => 704; }",
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    public static IEnumerable<object[]> RunInputIdentityBoundaries()
    {
        foreach (var withContext in new[] { false, true })
        foreach (var suppliedConversation in new[] { false, true })
        foreach (var boundary in new[] { "lease.read", "budget.begin", "planning.started" })
            yield return [withContext, suppliedConversation, boundary];
    }

    [Theory]
    [MemberData(nameof(RunInputIdentityBoundaries))]
    public async Task RunInput_ConversationAndServerOwnerCannotDrift(bool withContext, bool suppliedConversation, string boundary)
    {
        var request = RunPolicyRequest();
        var callerOwner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var serverOwner = new AgentResourceOwner(new string('c', 64), new string('d', 64));
        request.ResourceOwner = callerOwner;
        request.ConversationId = suppliedConversation ? Guid.NewGuid() : null;
        var expectedConversation = request.ConversationId;
        AgentResourceOwner? ownerWrittenBack = null;
        var hooks = new RunInputMutation(boundary, () =>
        {
            expectedConversation ??= request.ConversationId;
            ownerWrittenBack = request.ResourceOwner;
            request.ConversationId = Guid.NewGuid();
            request.ResourceOwner = AgentResourceOwner.LocalDevelopment;
        });
        var memory = new InMemoryConversationMemory();
        var planner = new CapturingPlanner();
        var contexts = new List<DeveloperContext>();
        var developer = new RunPolicyCallbackDeveloper((c, t) =>
        {
            contexts.Add(c);
            return new FakeDeveloper().CreatePatchAsync(c, t);
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: planner, developer: developer,
            conversationMemory: memory, executionBudget: hooks.Budget, executionLeaseAccessor: hooks.Lease);
        var context = new AgentRunExecutionContext(Guid.NewGuid(), Guid.NewGuid(), 1) { Owner = serverOwner };

        var result = withContext
            ? await sut.RunAsync(request, context, hooks.Reporter, CancellationToken.None)
            : await sut.RunAsync(request, hooks.Reporter, CancellationToken.None);

        var expectedOwner = withContext ? serverOwner : callerOwner;
        Assert.Equal(1, hooks.Calls);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.NotNull(expectedConversation);
        Assert.NotEqual(Guid.Empty, expectedConversation);
        Assert.Equal(expectedConversation, result.ConversationId);
        Assert.Equal(expectedConversation, planner.LastContext?.ConversationId);
        Assert.Equal(expectedOwner, result.ResourceOwner);
        Assert.Equal(expectedOwner, ownerWrittenBack);
        Assert.Equal(expectedOwner, Assert.Single(contexts).Owner);
        Assert.Equal(expectedConversation, contexts[0].ConversationId);
        if (withContext) Assert.Equal(context.RunId, result.RunId);
        var history = await memory.GetAsync(expectedOwner, expectedConversation!.Value, CancellationToken.None);
        Assert.Single(history, e => e.Type == ConversationEntryType.UserRequirement);
        Assert.Empty(await memory.GetAsync(AgentResourceOwner.LocalDevelopment, request.ConversationId!.Value, CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunInput_InvalidTaskOrConversationFailsBeforeAnyCallback(bool invalidTask)
    {
        var request = RunPolicyRequest();
        if (invalidTask) request.Task = " "; else request.ConversationId = Guid.Empty;
        var hooks = new RunInputMutation("lease.read", () =>
        {
            request.Task = "Laundered task";
            request.ConversationId = Guid.NewGuid();
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, executionLeaseAccessor: hooks.Lease);

        await Assert.ThrowsAsync<ArgumentException>(() => sut.RunAsync(request, hooks.Reporter, CancellationToken.None));

        Assert.Equal(0, hooks.Calls);
        Assert.Empty(hooks.Reporter.Events);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task RunInput_RequestReuseReadsNewValuesOnlyForTheNextRun()
    {
        var request = RunPolicyRequest();
        request.RequireHumanApproval = true;
        request.Task = "First requirement";
        var planner = new CapturingPlanner();
        var git = new ApprovalCandidateGitTool(new string('b', 40), new string('c', 40));
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: planner, gitTool: git,
            workspaceManager: new ApprovalWorkspaceManager(_root, new string('b', 40)));

        var first = await sut.RunAsync(request, CancellationToken.None);
        request.RequireHumanApproval = false;
        request.Task = "Second requirement";
        var second = await sut.RunAsync(request, CancellationToken.None);

        Assert.Equal(AgentRunStatus.AwaitingApproval, first.Status);
        Assert.Equal(AgentRunStatus.Succeeded, second.Status);
        Assert.Equal(first.ConversationId, second.ConversationId);
        Assert.Equal(second.ConversationId, request.ConversationId);
        Assert.Equal("Second requirement", planner.LastContext?.Requirement);
        Assert.Null(request.SourceIdentity);
        Assert.Equal(1, git.CommitCalls);
        Assert.Equal("public sealed class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Fact]
    public async Task RunInput_OverlappingRunsOfOneMutableRequestKeepIndependentAuthority()
    {
        var alternate = RunInputCreateAlternateProject();
        var request = RunPolicyRequest();
        request.RequireHumanApproval = true;
        request.ApprovalMode = ApprovalIntegrationMode.CommitOnly;
        request.SourceIdentity = "tenant-a/first-repository";
        var firstConversation = Guid.NewGuid();
        request.ConversationId = firstConversation;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reporter = new RunPolicyReporter(async p =>
        {
            if (p.EventType != "planning.started") return;
            entered.TrySetResult();
            await release.Task.WaitAsync(bound.Token);
        });
        var git = new ApprovalCandidateGitTool(new string('b', 40), new string('c', 40));
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, gitTool: git,
            workspaceManager: new ApprovalWorkspaceManager(_root, new string('b', 40)));
        var firstTask = sut.RunAsync(request, reporter, bound.Token);
        AgentRunResult second;
        try
        {
            await entered.Task.WaitAsync(bound.Token);
            request.ProjectPath = alternate;
            request.SourceIdentity = "tenant-b/second-repository";
            request.ConversationId = Guid.NewGuid();
            request.RequireHumanApproval = false;
            request.ApprovalMode = ApprovalIntegrationMode.CherryPick;
            second = await sut.RunAsync(request, bound.Token);
        }
        finally { release.TrySetResult(); }
        var first = await firstTask;

        Assert.Equal(AgentRunStatus.AwaitingApproval, first.Status);
        Assert.Equal(AgentRunStatus.Succeeded, second.Status);
        Assert.Equal(firstConversation, first.ConversationId);
        Assert.NotEqual(first.ConversationId, second.ConversationId);
        var approval = Assert.IsType<ApprovalCheckpoint>(first.Approval);
        Assert.Equal(_project, approval.SourcePath);
        Assert.Equal("tenant-a/first-repository", approval.SourceLockIdentity);
        Assert.Equal(ApprovalIntegrationMode.CommitOnly, approval.IntegrationMode);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Equal("public sealed class Sample {}", await File.ReadAllTextAsync(Path.Combine(alternate, "Sample.cs")));
    }

    private string RunInputCreateAlternateProject()
    {
        var path = Path.Combine(_root, "alternate-project");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "Sample.cs"), "public class Sample {}", new System.Text.UTF8Encoding(false));
        return path;
    }

    private sealed class RunInputMutation
    {
        private readonly string _boundary;
        private readonly Action _mutate;
        public int Calls { get; private set; }
        public RunPolicyReporter Reporter { get; }
        public RunPolicyBudget Budget { get; }
        public IAgentExecutionLeaseAccessor Lease { get; }
        public RunInputMutation(string boundary, Action mutate)
        {
            _boundary = boundary;
            _mutate = mutate;
            Reporter = new RunPolicyReporter(async p => { await Task.Yield(); At(p.EventType); });
            Budget = new RunPolicyBudget(() => At("budget.begin"));
            Lease = new RunInputLeaseAccessor(() => At("lease.read"));
        }
        public IDeveloperAgent Developer(IDeveloperAgent inner) => new RunPolicyCallbackDeveloper(async (c, t) =>
        {
            var patch = await inner.CreatePatchAsync(c, t);
            await Task.Yield();
            At("developer.return");
            return patch;
        });
        private void At(string boundary)
        {
            if (_boundary != boundary) return;
            lock (this) { Calls++; _mutate(); }
        }
    }

    private sealed class RunInputLeaseAccessor(Action onRead) : IAgentExecutionLeaseAccessor
    {
        private readonly AgentExecutionLeaseAccessor _inner = new();
        public AgentJournalExecutionLease? Current { get { onRead(); return _inner.Current; } }
        public IDisposable Push(AgentJournalExecutionLease lease) => _inner.Push(lease);
    }

    private sealed class RunInputReviewer : IReviewerAgent
    {
        public List<ReviewerContext> Contexts { get; } = [];
        public Task<ReviewResult> ReviewAsync(ReviewerContext context, CancellationToken token)
        {
            Contexts.Add(context);
            return new FakeReviewer(0).ReviewAsync(context, token);
        }
    }

    private sealed class RunInputJudge : IPatchJudgeAgent
    {
        public List<PatchJudgeContext> Contexts { get; } = [];
        public Task<PatchJudgeDecision> SelectBestAsync(PatchJudgeContext context, CancellationToken token)
        {
            Contexts.Add(context);
            return new RecordingPatchJudge(context.Candidates[0].CandidateId).SelectBestAsync(context, token);
        }
    }

    private sealed class RunInputRepairDeveloper : IDeveloperAgent
    {
        public async Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token)
        {
            var patch = await new FakeDeveloper().CreatePatchAsync(context, token);
            if (context.WorkItem.RequiredRole == "BuildFixer")
                patch.Changes[0].NewContent = "public sealed class Sample { public int Value => 704; }";
            return patch;
        }
    }
}
