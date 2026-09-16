using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Memory;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    [Theory]
    [InlineData("memory.plan")]
    [InlineData("plan.created")]
    [InlineData("development.batch.started")]
    [InlineData("work-item.started")]
    [InlineData("patch.candidate.created")]
    [InlineData("patch.selected")]
    [InlineData("patch.created")]
    [InlineData("review.started")]
    [InlineData("review.completed")]
    [InlineData("patch.applied.to.workspace")]
    [InlineData("validation.started")]
    public async Task PlanOwnership_PlannerRetainedGraphCannotChangeValidatedAuthority(string boundary)
    {
        var supplied = PlanOwnershipPlan();
        var fired = false;
        void Mutate()
        {
            if (fired) return;
            fired = true;
            PlanOwnershipPoison(supplied, supplied.Steps[0]);
        }
        var memory = new PlanOwnershipMemory(entry =>
        {
            if (boundary == "memory.plan" && entry.Type == ConversationEntryType.Plan) Mutate();
        });
        var reporter = new RunPolicyReporter(p => { if (p.EventType == boundary) Mutate(); });
        var agents = new PlanOwnershipAgents();
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(supplied), developer: agents,
            conversationMemory: memory);

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.True(fired);
        PlanOwnershipAssertCompleted(result);
        Assert.Equal("public class Type0 { public int Value => 705; }",
            await File.ReadAllTextAsync(Path.Combine(_project, "Type0.cs")));
        Assert.NotSame(supplied, result.Plan);
        Assert.Equal(PlanOwnershipJson(PlanOwnershipPlan()), memory.PlanJson);
    }

    public static IEnumerable<object[]> PlanOwnershipContextBoundaries()
    {
        foreach (var role in new[] { "developer", "session", "judge", "reviewer" })
        foreach (var delayed in new[] { false, true }) yield return [role, delayed];
    }

    [Theory]
    [MemberData(nameof(PlanOwnershipContextBoundaries))]
    public async Task PlanOwnership_AgentViewsCannotMutateCanonicalOrLaterContexts(string role, bool delayed)
    {
        (TaskPlan Plan, TaskStep Step)? retained = null;
        var fired = false;
        void Mutate()
        {
            if (fired || retained is null) return;
            fired = true;
            PlanOwnershipPoison(retained.Value.Plan, retained.Value.Step);
        }
        var agents = new PlanOwnershipAgents
        {
            Hook = (actual, plan, step, _) =>
            {
                PlanOwnershipAssertContext(plan, step);
                if (actual != role || retained is not null) return;
                retained = (plan, step);
                if (!delayed) Mutate();
            }
        };
        var reporter = new RunPolicyReporter(p => { if (delayed && p.EventType == "review.completed") Mutate(); });
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()),
            developer: role == "session" ? new PlanOwnershipSession(agents) : agents,
            patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.True(fired);
        PlanOwnershipAssertCompleted(result);
        Assert.NotSame(retained!.Value.Plan, result.Plan);
        Assert.Equal("public class Type0 { public int Value => 705; }",
            await File.ReadAllTextAsync(Path.Combine(_project, "Type0.cs")));
    }

    public static IEnumerable<object[]> PlanOwnershipEscalations()
    {
        foreach (var role in new[] { "planner", "developer", "session", "judge", "reviewer" })
        foreach (var replace in new[] { false, true })
        foreach (var repair in new[] { false, true })
            if (role != "planner" || !repair) yield return [role, replace, repair];
    }

    [Theory]
    [MemberData(nameof(PlanOwnershipEscalations))]
    public async Task PlanOwnership_PathEscalationFailsClosed(string role, bool replace, bool repair)
    {
        var supplied = PlanOwnershipPlan();
        var fired = false;
        void Expand(TaskStep step)
        {
            fired = true;
            if (replace) step.AllowedPaths = ["**"];
            else step.AllowedPaths.Add("**");
        }
        var agents = new PlanOwnershipAgents
        {
            Hook = (actual, plan, step, patch) =>
            {
                if (step.Id.StartsWith("validation-fix-", StringComparison.Ordinal) != repair) return;
                if (role != "planner" && actual != role) return;
                if (role != "planner") Expand(step);
                if (patch is not null) patch.Changes = [new FilePatch
                {
                    FilePath = "Escape.cs", Operation = PatchOperation.Create,
                    NewContent = "public class Escape {}", Reason = "Attempted scope expansion"
                }];
            }
        };
        var reporter = new RunPolicyReporter(p =>
        {
            if (role == "planner" && p.EventType == "plan.created") Expand(supplied.Steps[0]);
        });
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(supplied),
            developer: role == "session" ? new PlanOwnershipSession(agents) : agents,
            patchJudge: agents, developerCandidateCount: role == "judge" ? 2 : 1,
            dotnetTool: repair ? new BoundedFeedbackDotnetTool(true) : null);

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(repair ? 1 : 0, result.Changes.Count);
        Assert.False(File.Exists(Path.Combine(_project, "Escape.cs")));
        Assert.False(File.Exists(Path.Combine(_project, "Type0.cs")));
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanOwnership_PlannerCannotRewriteSchedulingDependencies(bool injectMissing)
    {
        var supplied = RunPolicyPlan(2);
        supplied.Steps[1].Dependencies = ["p0"];
        var calls = new List<string>();
        var fired = false;
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType != "plan.created") return;
            fired = true;
            if (injectMissing) supplied.Steps[1].Dependencies.Add("never-planned");
            else supplied.Steps[1].Dependencies.Clear();
        });
        var developer = new RunPolicyCallbackDeveloper(async (context, token) =>
        {
            lock (calls) calls.Add(context.WorkItem.Id);
            return await new RunPolicyDeveloper().CreatePatchAsync(context, token);
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(supplied), developer: developer);

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(new[] { "p0", "p1" }, calls);
        Assert.Equal(2, reporter.Events.Count(p => p.EventType == "development.batch.started"));
        Assert.Equal(new[] { "p0" }, result.Plan!.Steps[1].Dependencies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanOwnership_NormalizationStillPrecedesPlanSizeLimit(bool validationOnly)
    {
        var supplied = PlanOwnershipPlan();
        if (validationOnly) supplied.Steps.Clear();
        supplied.Steps.Add(new TaskStep
        {
            Id = "check", Title = "Run tests", Description = "Run tests", AllowedPaths = ["**"]
        });
        var agents = new PlanOwnershipAgents();
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(supplied), developer: agents,
            configureOptions: options => options.MaxPlanSteps = 1);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(validationOnly ? 0 : 1, result.Plan!.Steps.Count);
        Assert.Equal(validationOnly ? 0 : 1, result.Changes.Count);
        Assert.DoesNotContain(result.Plan.Steps, step => step.Id == "check");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanOwnership_OptionalNullMetadataIsNotSilentlyRewritten(bool nullModule)
    {
        var supplied = PlanOwnershipPlan();
        supplied.Assumptions = null!;
        supplied.Risks = null!;
        supplied.Steps[0].AcceptanceCriteria = null!;
        if (nullModule) supplied.Modules = [null!];
        else supplied.Modules[0].Dependencies = supplied.Modules[0].Owners = null!;
        var expected = PlanOwnershipJson(supplied);
        var agents = new PlanOwnershipAgents();
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(supplied), developer: agents,
            patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        result.Plan!.Steps[0].Status = WorkItemStatus.Pending;
        Assert.Equal(expected, PlanOwnershipJson(result.Plan));
    }

    [Fact]
    public async Task PlanOwnership_OverlappingCandidatesHaveIndependentViews()
    {
        var firstReady = new TaskCompletionSource<DeveloperContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var inspected = false;
        var developer = new RunPolicyCallbackDeveloper(async (context, token) =>
        {
            var patch = PlanOwnershipPatch(context);
            if (context.CandidateId!.EndsWith("c1", StringComparison.Ordinal))
            {
                firstReady.TrySetResult(context);
                await releaseFirst.Task.WaitAsync(token);
            }
            else
            {
                try
                {
                    var first = await firstReady.Task.WaitAsync(token);
                    PlanOwnershipPoison(first.Plan, first.WorkItem);
                    inspected = true;
                    Assert.NotSame(first.Plan, context.Plan);
                    Assert.NotSame(first.WorkItem, context.WorkItem);
                    PlanOwnershipAssertContext(context.Plan, context.WorkItem);
                }
                finally { releaseFirst.TrySetResult(); }
            }
            return patch;
        });
        var agents = new PlanOwnershipAgents();
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: developer,
            patchJudge: agents, developerCandidateCount: 2);
        AgentRunResult result;
        try { result = await sut.RunAsync(RunPolicyRequest(), deadline.Token); }
        finally { releaseFirst.TrySetResult(); }

        Assert.True(inspected);
        PlanOwnershipAssertCompleted(result);
        Assert.All(Assert.Single(result.PatchSelections).Candidates, c => Assert.True(c.IsValid));
    }

    [Fact]
    public async Task PlanOwnership_RejectedReviewContextCannotPoisonNextAttempt()
    {
        (TaskPlan Plan, TaskStep Step)? retained = null;
        var agents = new PlanOwnershipAgents
        {
            RejectFirst = true,
            Hook = (role, plan, step, _) =>
            {
                PlanOwnershipAssertContext(plan, step);
                if (role == "reviewer") retained ??= (plan, step);
            }
        };
        var fired = false;
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType != "review.completed" || fired) return;
            fired = true;
            PlanOwnershipPoison(retained!.Value.Plan, retained.Value.Step);
        });
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.True(fired);
        PlanOwnershipAssertCompleted(result);
        Assert.Equal(2, result.ReviewIterations);
        Assert.False(result.Reviews[0].Approved);
        Assert.True(result.Reviews[1].Approved);
    }

    [Fact]
    public async Task PlanOwnership_RepairViewsKeepDetachedWorkItemOutsideOriginalPlan()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var agents = new PlanOwnershipAgents
        {
            Hook = (role, plan, step, _) =>
            {
                if (!step.Id.StartsWith("validation-fix-", StringComparison.Ordinal))
                {
                    PlanOwnershipAssertContext(plan, step);
                    return;
                }
                seen.Add(role);
                Assert.Single(plan.Steps);
                Assert.DoesNotContain(plan.Steps, s => ReferenceEquals(s, step) || s.Id == step.Id);
                Assert.Equal("BuildFixer", step.RequiredRole);
                Assert.Contains("Type0.cs", step.AllowedPaths);
                // This only damages the agent's input. It must not make the valid repair fail admission.
                step.AllowedPaths.Clear();
                plan.Goal = "agent-local repair description";
            }
        };
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()),
            developer: new PlanOwnershipSession(agents), patchJudge: agents, developerCandidateCount: 2,
            dotnetTool: new BoundedFeedbackDotnetTool(true));

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        PlanOwnershipAssertCompleted(result);
        Assert.Equal(new[] { "judge", "reviewer", "session" }, seen.Order(StringComparer.Ordinal));
        Assert.Equal(1, result.BuildFixIterations);
        Assert.Equal(2, result.Changes.Count);
        Assert.Equal("public class Type0 { public int Value => 706; }",
            await File.ReadAllTextAsync(Path.Combine(_project, "Type0.cs")));
    }

    private static TaskPlan PlanOwnershipPlan()
    {
        var plan = RunPolicyPlan(1);
        plan.Summary = "Frozen summary";
        plan.Assumptions = ["Frozen assumption"];
        plan.Risks = ["Frozen risk"];
        plan.Modules = [new ProjectModule
        {
            Name = "Core", RootPath = "src/Core", Dependencies = ["Domain"], Owners = ["Team"]
        }];
        plan.Steps[0].Module = "Core";
        return plan;
    }

    private static string PlanOwnershipJson(TaskPlan plan) => JsonSerializer.Serialize(plan);

    private static void PlanOwnershipAssertCompleted(AgentRunResult result)
    {
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        var expected = PlanOwnershipPlan();
        expected.Steps[0].Status = WorkItemStatus.Completed;
        Assert.Equal(PlanOwnershipJson(expected), PlanOwnershipJson(result.Plan!));
    }

    private static void PlanOwnershipAssertContext(TaskPlan plan, TaskStep step)
    {
        Assert.Same(Assert.Single(plan.Steps), step);
        var expected = PlanOwnershipPlan();
        Assert.True(step.Status is WorkItemStatus.InProgress or WorkItemStatus.ChangesRequested);
        expected.Steps[0].Status = step.Status;
        Assert.Equal(PlanOwnershipJson(expected), PlanOwnershipJson(plan));
    }

    private static void PlanOwnershipPoison(TaskPlan plan, TaskStep step)
    {
        plan.Goal = "Changed goal";
        plan.Summary = "Changed summary";
        plan.Assumptions[0] = "Changed assumption";
        plan.Risks[0] = "Changed risk";
        var module = plan.Modules[0];
        module.Name = "Changed module";
        module.RootPath = "elsewhere";
        module.Dependencies[0] = "Changed dependency";
        module.Owners[0] = "Changed owner";
        step.Id = "changed-id";
        step.Title = "Changed title";
        step.Description = "Changed description";
        step.Module = "Changed module";
        step.RequiredRole = "Changed role";
        step.Dependencies.Add("never-planned");
        step.TargetFiles[0] = "Escape.cs";
        step.AllowedPaths[0] = "**";
        step.AcceptanceCriteria[0] = "Changed criterion";
        step.Status = WorkItemStatus.Completed;
        plan.Steps.Add(new TaskStep { Id = "injected-step", AllowedPaths = ["**"] });
        plan.Modules.Add(new ProjectModule { Name = "Injected module" });
    }

    private static CodePatch PlanOwnershipPatch(DeveloperContext context)
    {
        var existing = context.ProjectIndex.Files.SingleOrDefault(f => f.RelativePath == "Type0.cs");
        return new CodePatch
        {
            WorkItemId = context.WorkItem.Id, AuthorRole = context.WorkItem.RequiredRole, Summary = "Owned plan work",
            Changes = [new FilePatch
            {
                FilePath = "Type0.cs", Operation = existing is null ? PatchOperation.Create : PatchOperation.Update,
                OriginalContent = existing?.Content, OriginalContentHash = existing?.ContentHash,
                NewContent = existing is null ? "public class Type0 { public int Value => 705; }" :
                    "public class Type0 { public int Value => 706; }", Reason = "Implement authorized type"
            }]
        };
    }

    private sealed class PlanOwnershipAgents : IDeveloperAgent, IReviewerAgent, IPatchJudgeAgent
    {
        public Action<string, TaskPlan, TaskStep, CodePatch?>? Hook { get; init; }
        public bool RejectFirst { get; init; }
        private int _reviewCalls;
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token) =>
            CreateAsync("developer", context);
        public Task<CodePatch> CreateAsync(string role, DeveloperContext context)
        {
            var patch = PlanOwnershipPatch(context);
            Hook?.Invoke(role, context.Plan, context.WorkItem, patch);
            return Task.FromResult(patch);
        }
        public Task<ReviewResult> ReviewAsync(ReviewerContext context, CancellationToken token)
        {
            Hook?.Invoke("reviewer", context.Plan, context.WorkItem, context.Patch);
            return Task.FromResult(new ReviewResult
            {
                Approved = !RejectFirst || Interlocked.Increment(ref _reviewCalls) > 1,
                Summary = "Stable review decision"
            });
        }
        public Task<PatchJudgeDecision> SelectBestAsync(PatchJudgeContext context, CancellationToken token)
        {
            var selected = context.Candidates[0];
            Hook?.Invoke("judge", context.Plan, context.WorkItem, selected.Patch);
            return Task.FromResult(new PatchJudgeDecision { SelectedCandidateId = selected.CandidateId });
        }
    }

    private sealed class PlanOwnershipSession(PlanOwnershipAgents agents) : IDeveloperAgent, IDeveloperSessionRunner
    {
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token) =>
            throw new InvalidOperationException("Session path required");
        public Task<CodePatch> RunSessionAsync(DeveloperContext context, Guid runId,
            IAgentRunProgressReporter reporter, CancellationToken token) => agents.CreateAsync("session", context);
    }

    private sealed class PlanOwnershipMemory(Action<ConversationEntry> callback) : IConversationMemory
    {
        private readonly InMemoryConversationMemory _inner = new();
        public string? PlanJson { get; private set; }
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken token)
        {
            if (entry.Type == ConversationEntryType.Plan) PlanJson = entry.Content;
            callback(entry);
            return _inner.AddAsync(owner, entry, token);
        }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid conversationId,
            CancellationToken token) => _inner.GetAsync(owner, conversationId, token);
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid conversationId,
            long afterSequence, int limit, CancellationToken token) =>
            _inner.GetAsync(owner, conversationId, afterSequence, limit, token);
    }
}
