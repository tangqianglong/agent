using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    public static IEnumerable<object[]> PlanGraphAdmissionInvalidCases()
    {
        string[] shapes =
        [
            "validation-self-only", "validation-pair-only", "disconnected-self", "disconnected-pair",
            "survivor-self-with-removal", "validation-return", "validation-chain-return", "architect-return",
            "missing-validation-only", "missing-disconnected", "surviving-cycle", "reachable-removed-cycle",
            "missing-survivor", "duplicate-ids"
        ];
        foreach (var shape in shapes)
        foreach (var reverse in new[] { false, true })
        foreach (var upperReferences in new[] { false, true })
            yield return [shape, reverse, upperReferences];
    }

    [Theory]
    [MemberData(nameof(PlanGraphAdmissionInvalidCases))]
    public async Task PlanGraphAdmission_RejectsRawInvalidTopologyBeforePlanOrWorkPublication(
        string shape, bool reverse, bool upperReferences)
    {
        var plan = PlanGraphAdmissionInvalidPlan(shape);
        PlanGraphAdmissionPermute(plan, reverse, upperReferences);
        var before = JsonSerializer.Serialize(plan);
        var developer = new PlanGraphAdmissionDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var reporter = new CollectingProgressReporter();
        var memory = new RecordingConversationMemory();
        var locks = new TrackingProjectLockProvider();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(plan),
            developer: developer, dotnetTool: commands, conversationMemory: memory, projectLockProvider: locks);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed", ProjectPath = _project
        }, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        var reason = shape.StartsWith("missing-", StringComparison.Ordinal) ? "不存在的依赖" :
            shape == "duplicate-ids" ? "空或重复的任务 Id" : "循环依赖";
        Assert.Contains(reason, result.FailureReason, StringComparison.Ordinal);
        Assert.Null(result.Plan);
        Assert.Empty(result.Changes);
        Assert.Equal(0, developer.Calls);
        Assert.Empty(commands.Operations);
        Assert.DoesNotContain(memory.Additions, addition => addition.Type == ConversationEntryType.Plan);
        Assert.DoesNotContain(reporter.Events, item => item.EventType is "plan.created" or "patch.created" or "run.completed");
        Assert.Contains(reporter.Events, item => item.EventType == "run.failed");
        Assert.True(locks.Lease?.DisposeCalled);
        Assert.Equal(before, JsonSerializer.Serialize(plan));
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    public static IEnumerable<object[]> PlanGraphAdmissionValidCases()
    {
        foreach (var shape in new[] { "validation-only", "independent", "chain", "diamond", "architect", "duplicate-removable-edges" })
        foreach (var reverse in new[] { false, true })
        foreach (var upperReferences in new[] { false, true })
            yield return [shape, reverse, upperReferences];
    }

    [Theory]
    [MemberData(nameof(PlanGraphAdmissionValidCases))]
    public async Task PlanGraphAdmission_ValidNormalizationStillPrecedesSizeAndTargetOwnershipLimits(
        string shape, bool reverse, bool upperReferences)
    {
        var plan = PlanGraphAdmissionValidPlan(shape);
        PlanGraphAdmissionPermute(plan, reverse, upperReferences);
        Assert.True(plan.Steps.Count > 1);
        var developer = new PlanGraphAdmissionDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var reporter = new CollectingProgressReporter();
        var locks = new TrackingProjectLockProvider();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(plan),
            developer: developer, dotnetTool: commands, projectLockProvider: locks,
            configureOptions: options => options.MaxPlanSteps = 1);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed", ProjectPath = _project
        }, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.NotNull(result.Plan);
        var validationOnly = shape == "validation-only";
        Assert.Equal(validationOnly ? 0 : 1, result.Plan.Steps.Count);
        Assert.Equal(validationOnly ? 0 : 1, developer.Calls);
        Assert.Equal(validationOnly ? 0 : 1, result.Changes.Count);
        if (!validationOnly)
        {
            var work = Assert.Single(result.Plan.Steps);
            Assert.Equal("work", work.Id);
            Assert.Empty(work.Dependencies);
        }
        Assert.NotEmpty(commands.Operations);
        Assert.Contains(reporter.Events, item => item.EventType == "plan.created");
        Assert.Contains(reporter.Events, item => item.EventType == "run.completed");
        Assert.True(locks.Lease?.DisposeCalled);
        Assert.Equal(validationOnly ? "public class Sample {}" : "public sealed class Sample {}",
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void PlanGraphAdmission_AllThreeNodeGraphsMatchIndependentCycleAndProjectionOracle(int removedMask)
    {
        // 512 directed graphs (including self edges) for each of eight removal masks.
        // The oracle uses boolean transitive closure, not the implementation's Kahn algorithm.
        for (var graph = 0; graph < 512; graph++)
        {
            var edges = new bool[3, 3];
            var plan = new TaskPlan { Goal = "graph oracle" };
            for (var node = 0; node < 3; node++)
            {
                var step = PlanGraphAdmissionStep($"n{node}", (removedMask & (1 << node)) != 0);
                step.TargetFiles.Clear();
                for (var dependency = 0; dependency < 3; dependency++)
                {
                    edges[node, dependency] = (graph & (1 << (node * 3 + dependency))) != 0;
                    if (edges[node, dependency]) step.Dependencies.Add($"N{dependency}");
                }
                plan.Steps.Add(step);
            }
            if ((graph & 1) != 0) plan.Steps.Reverse();
            var closure = (bool[,])edges.Clone();
            for (var via = 0; via < 3; via++)
            for (var from = 0; from < 3; from++)
            for (var to = 0; to < 3; to++)
                closure[from, to] |= closure[from, via] && closure[via, to];
            var cyclic = Enumerable.Range(0, 3).Any(node => closure[node, node]);
            var before = JsonSerializer.Serialize(plan);
            if (cyclic)
            {
                var exception = Assert.Throws<InvalidOperationException>(() => AgentOrchestrator.NormalizePlan(plan));
                Assert.Contains("循环依赖", exception.Message, StringComparison.Ordinal);
                Assert.Equal(before, JsonSerializer.Serialize(plan));
                continue;
            }

            // Retained-to-retained edges can be relayed through removed nodes only.
            var projected = (bool[,])edges.Clone();
            for (var via = 0; via < 3; via++)
            {
                if ((removedMask & (1 << via)) == 0) continue;
                for (var from = 0; from < 3; from++)
                for (var to = 0; to < 3; to++)
                    projected[from, to] |= projected[from, via] && projected[via, to];
            }
            var removed = AgentOrchestrator.NormalizePlan(plan);
            Assert.Equal(Enumerable.Range(0, 3).Where(node => (removedMask & (1 << node)) != 0).Select(node => $"n{node}"), removed);
            Assert.Equal(3 - removed.Count, plan.Steps.Count);
            foreach (var step in plan.Steps)
            {
                var node = step.Id[1] - '0';
                var expected = Enumerable.Range(0, 3)
                    .Where(to => (removedMask & (1 << to)) == 0 && projected[node, to])
                    .Select(to => $"n{to}").ToArray();
                Assert.Equal(expected, step.Dependencies.Select(id => id.ToLowerInvariant()).Order(StringComparer.Ordinal).ToArray());
            }
        }
    }

    private static TaskPlan PlanGraphAdmissionInvalidPlan(string shape)
    {
        var work = PlanGraphAdmissionStep("work");
        var first = PlanGraphAdmissionStep("check-a", true);
        var second = PlanGraphAdmissionStep("check-b", true);
        var plan = new TaskPlan { Goal = "Reject invalid topology", Steps = [work, first, second] };
        switch (shape)
        {
            case "validation-self-only":
                plan.Steps = [first]; first.Dependencies = [first.Id]; break;
            case "validation-pair-only":
                plan.Steps = [first, second]; first.Dependencies = [second.Id]; second.Dependencies = [first.Id]; break;
            case "disconnected-self":
                first.Dependencies = [first.Id]; break;
            case "disconnected-pair":
                first.Dependencies = [second.Id]; second.Dependencies = [first.Id]; break;
            case "survivor-self-with-removal":
                work.Dependencies = [work.Id]; break;
            case "validation-return":
                work.Dependencies = [first.Id]; first.Dependencies = [work.Id]; break;
            case "validation-chain-return":
                work.Dependencies = [first.Id]; first.Dependencies = [second.Id]; second.Dependencies = [work.Id]; break;
            case "architect-return":
                first.Title = "Define Sample contract"; first.RequiredRole = "Architect";
                work.Dependencies = [first.Id]; first.Dependencies = [work.Id]; break;
            case "missing-validation-only":
                plan.Steps = [first]; first.Dependencies = ["absent"]; break;
            case "missing-disconnected":
                first.Dependencies = ["absent"]; break;
            case "surviving-cycle":
                first.Title = "Update another component"; first.TargetFiles.Clear();
                plan.Steps = [work, first]; work.Dependencies = [first.Id]; first.Dependencies = [work.Id]; break;
            case "reachable-removed-cycle":
                work.Dependencies = [first.Id]; first.Dependencies = [second.Id]; second.Dependencies = [first.Id]; break;
            case "missing-survivor":
                work.Dependencies = ["absent"]; break;
            case "duplicate-ids":
                first.Id = work.Id; break;
            default: throw new ArgumentOutOfRangeException(nameof(shape));
        }
        return plan;
    }

    private static TaskPlan PlanGraphAdmissionValidPlan(string shape)
    {
        var work = PlanGraphAdmissionStep("work");
        var first = PlanGraphAdmissionStep("check-a", true);
        var second = PlanGraphAdmissionStep("check-b", true);
        var plan = new TaskPlan { Goal = "Make Sample sealed", Steps = [work, first, second] };
        switch (shape)
        {
            case "validation-only":
                plan.Steps = [first, second]; second.Dependencies = [first.Id]; break;
            case "independent": break;
            case "chain":
                work.Dependencies = [first.Id]; first.Dependencies = [second.Id]; break;
            case "diamond":
                var shared = PlanGraphAdmissionStep("check-shared", true);
                first.Dependencies = second.Dependencies = [shared.Id];
                work.Dependencies = [first.Id, second.Id]; plan.Steps.Add(shared); break;
            case "architect":
                first.Title = "Define Sample contract"; first.RequiredRole = "Architect";
                work.Dependencies = [first.Id]; break;
            case "duplicate-removable-edges":
                work.Dependencies = [first.Id, first.Id]; first.Dependencies = [second.Id, second.Id]; break;
            default: throw new ArgumentOutOfRangeException(nameof(shape));
        }
        return plan;
    }

    private static TaskStep PlanGraphAdmissionStep(string id, bool validation = false) => new()
    {
        Id = id, Title = validation ? "Run tests" : "Update Sample", RequiredRole = "BackendDeveloper",
        AllowedPaths = ["Sample.cs"], TargetFiles = ["Sample.cs"]
    };

    private static void PlanGraphAdmissionPermute(TaskPlan plan, bool reverse, bool upperReferences)
    {
        if (reverse) plan.Steps.Reverse();
        if (upperReferences)
            foreach (var step in plan.Steps)
                step.Dependencies = step.Dependencies.Select(id => id.ToUpperInvariant()).ToList();
    }

    private sealed class PlanGraphAdmissionDeveloper : IDeveloperAgent
    {
        public int Calls { get; private set; }
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return new FakeDeveloper().CreatePatchAsync(context, cancellationToken);
        }
    }
}
