using System.Text.Json;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    public static IEnumerable<object[]> DependencyExpansionBudgetCases()
    {
        foreach (var limit in new[] { 1, 3, 24 })
        foreach (var excess in new[] { false, true })
        foreach (var reverse in new[] { false, true })
        foreach (var shape in new[] { "single", "union", "overlap" })
            yield return [limit, excess, reverse, shape];
    }

    [Theory]
    [MemberData(nameof(DependencyExpansionBudgetCases))]
    public async Task DependencyExpansionBudget_ExactDistinctBoundaryAndAtomicRejection(
        int limit, bool excess, bool reverse, string shape)
    {
        var width = limit + (excess ? 1 : 0);
        var plan = DependencyExpansionBudgetPlan(width, reverse, shape);
        var expected = new Dictionary<string, string[]>
        {
            ["earlier"] = [], ["work"] = Enumerable.Range(0, width).Select(i => $"aNcHoR{i}").ToArray()
        };
        await AssertDependencyExpansionBudgetAsync(plan, limit, expected, excess ? $"上限 {limit}" : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DependencyExpansionBudget_DisconnectedWideRemovedClosureIsNotCharged(bool reverse)
    {
        var plan = DependencyExpansionBudgetPlan(4, reverse, "single");
        plan.Steps.Single(step => step.Id == "work").Dependencies = ["EMPTY"];
        await AssertDependencyExpansionBudgetAsync(plan, 1,
            new Dictionary<string, string[]> { ["earlier"] = [], ["work"] = [] });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DependencyExpansionBudget_RetainedNodeStopsExpansion(bool reverse)
    {
        var plan = new TaskPlan
        {
            Goal = "Stop at retained dependency authority",
            Steps = [PlanExpansionStep("Alpha"), PlanExpansionStep("Bravo"),
                PlanExpansionStep("mid", false, "ALPHA", "bravo"),
                PlanExpansionStep("v", true, "mID"),
                PlanExpansionStep("work", false, "V", "aLpHa")]
        };
        if (reverse) plan.Steps.Reverse();
        await AssertDependencyExpansionBudgetAsync(plan, 2,
            new Dictionary<string, string[]> { ["work"] = ["mID", "aLpHa"] });
    }

    [Theory]
    [InlineData("planner.return", false)]
    [InlineData("planner.return", true)]
    [InlineData("planning.started", false)]
    [InlineData("planning.started", true)]
    public async Task DependencyExpansionBudget_UsesEntryCapturedPolicy(string boundary, bool grow)
    {
        var plan = DependencyExpansionBudgetPlan(2, false, "union");
        await AssertDependencyExpansionBudgetAsync(plan, grow ? 1 : 2,
            new Dictionary<string, string[]> { ["earlier"] = [], ["work"] = ["aNcHoR0", "aNcHoR1"] },
            grow ? "上限 1" : null, boundary, grow ? 2 : 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task DependencyExpansionBudget_DirectOptionsStillClampToOne(int configuredLimit)
    {
        var plan = DependencyExpansionBudgetPlan(2, false, "union");
        await AssertDependencyExpansionBudgetAsync(plan, configuredLimit,
            new Dictionary<string, string[]>(), "上限 1");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DependencyExpansionBudget_CompleteRawGraphValidationPrecedesExpansion(bool missing, bool reverse)
    {
        var plan = DependencyExpansionBudgetPlan(2, reverse, "single");
        plan.Steps.Add(PlanExpansionStep("invalid", true, missing ? "absent" : "INVALID"));
        await AssertDependencyExpansionBudgetAsync(plan, 1, new Dictionary<string, string[]>(),
            missing ? "不存在的依赖" : "循环依赖");
    }

    [Fact]
    public void DependencyExpansionBudget_StandaloneNormalizationHasNoExecutionPolicy()
    {
        var plan = DependencyExpansionBudgetPlan(32, false, "single");
        var removed = AgentOrchestrator.NormalizePlan(plan);
        Assert.Equal(new[] { "empty", "v0" }, removed);
        Assert.Equal(Enumerable.Range(0, 32).Select(i => $"aNcHoR{i}"),
            plan.Steps.Single(step => step.Id == "work").Dependencies);
        Assert.Empty(plan.Steps.Single(step => step.Id == "earlier").Dependencies);
    }

    private static TaskPlan DependencyExpansionBudgetPlan(int width, bool reverse, string shape)
    {
        var plan = new TaskPlan { Goal = "Bound distinct expanded dependencies before publication" };
        for (var i = 0; i < width; i++) plan.Steps.Add(PlanExpansionStep($"anchor{i}"));
        var terminals = Enumerable.Range(0, width).Select(i => $"aNcHoR{i}").ToArray();
        switch (shape)
        {
            case "single":
                plan.Steps.Add(PlanExpansionStep("v0", true, terminals));
                plan.Steps.Add(PlanExpansionStep("work", false, "V0", "v0", "ANCHOR0"));
                break;
            case "union":
                // On excess, neither branch alone exceeds the limit; only their union does.
                plan.Steps.Add(PlanExpansionStep("v0", true, terminals.Take(width / 2).ToArray()));
                plan.Steps.Add(PlanExpansionStep("v1", true, terminals.Skip(width / 2).ToArray()));
                plan.Steps.Add(PlanExpansionStep("work", false, "V0", "v1", "V0", "ANCHOR0"));
                break;
            case "overlap":
                plan.Steps.Add(PlanExpansionStep("v0", true, terminals.Take(Math.Max(1, width - 1)).ToArray()));
                plan.Steps.Add(PlanExpansionStep("v1", true, terminals[^1], "ANCHOR0", terminals[^1].ToUpperInvariant()));
                plan.Steps.Add(PlanExpansionStep("work", false, "V0", "v1", "V1", "ANCHOR0"));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(shape));
        }
        plan.Steps.Add(PlanExpansionStep("empty", true));
        if (reverse) plan.Steps.Reverse();
        // Deliberately first in BOTH input orders: an expansion failure must not leave
        // this earlier retained step partially rewired, even though its closure is empty.
        plan.Steps.Insert(0, PlanExpansionStep("earlier", false, "EMPTY"));
        return plan;
    }

    private async Task AssertDependencyExpansionBudgetAsync(TaskPlan supplied, int limit,
        Dictionary<string, string[]> expectedDependencies, string? failure = null,
        string? mutationBoundary = null, int mutatedLimit = 0)
    {
        var serialized = JsonSerializer.Serialize(supplied);
        var originalSteps = supplied.Steps;
        var originalDependencies = supplied.Steps.Select(step => (Step: step, Dependencies: step.Dependencies)).ToArray();
        var expected = JsonSerializer.Deserialize<TaskPlan>(serialized)!;
        expected.Steps.RemoveAll(step => step.Title == "Run tests");
        foreach (var step in expected.Steps)
            if (expectedDependencies.TryGetValue(step.Id, out var dependencies)) step.Dependencies = dependencies.ToList();
        AgentOptions shared = null!;
        var plannerCalls = 0;
        var mutations = 0;
        void Mutate() { shared.MaxDependenciesPerStep = mutatedLimit; mutations++; }
        var planner = new RunPolicyCallbackPlanner((_, token) =>
        {
            token.ThrowIfCancellationRequested();
            plannerCalls++;
            if (mutationBoundary == "planner.return") Mutate();
            return Task.FromResult(supplied);
        });
        using var cancellation = new CancellationTokenSource();
        var reporter = new RunPolicyReporter(progress =>
        {
            if (progress.EventType == mutationBoundary) Mutate();
            if (progress.EventType == "plan.created") cancellation.Cancel();
        });
        var memory = new RecordingConversationMemory();
        var developer = new PlanExpansionUnexpectedDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var locks = new TrackingProjectLockProvider();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: planner, developer: developer,
            dotnetTool: commands, conversationMemory: memory, projectLockProvider: locks,
            configureOptions: options => { shared = options; options.MaxDependenciesPerStep = limit; });

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed", ProjectPath = _project
        }, reporter, cancellation.Token);

        Assert.Equal(1, plannerCalls);
        Assert.Equal(mutationBoundary is null ? 0 : 1, mutations);
        Assert.Equal(0, developer.Calls);
        Assert.Empty(commands.Operations);
        Assert.Empty(result.Changes);
        Assert.DoesNotContain(reporter.Events, progress => progress.EventType is
            "development.batch.started" or "patch.created" or "run.completed");
        Assert.True(locks.Lease?.DisposeCalled);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        if (failure is null)
        {
            Assert.Equal(AgentRunStatus.Cancelled, result.Status);
            Assert.Single(reporter.Events, progress => progress.EventType == "plan.created");
            Assert.DoesNotContain(reporter.Events, progress => progress.EventType == "run.failed");
            Assert.Single(memory.Additions, item => item.Type == ConversationEntryType.Plan);
            var entry = Assert.Single(await memory.GetAsync(result.ResourceOwner, result.ConversationId, CancellationToken.None),
                item => item.Type == ConversationEntryType.Plan);
            Assert.NotNull(result.Plan);
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(result.Plan));
            Assert.Equal(JsonSerializer.Serialize(expected), entry.Content);
        }
        else
        {
            Assert.Equal(AgentRunStatus.Failed, result.Status);
            Assert.Contains(failure, result.FailureReason, StringComparison.Ordinal);
            Assert.Null(result.Plan);
            Assert.Single(reporter.Events, progress => progress.EventType == "run.failed");
            Assert.DoesNotContain(reporter.Events, progress => progress.EventType == "plan.created");
            Assert.DoesNotContain(memory.Additions, item => item.Type == ConversationEntryType.Plan);
            Assert.Equal(serialized, JsonSerializer.Serialize(supplied));
            Assert.Same(originalSteps, supplied.Steps);
            foreach (var (step, dependencies) in originalDependencies) Assert.Same(dependencies, step.Dependencies);
        }
    }
}
