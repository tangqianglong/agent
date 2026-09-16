using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    public static IEnumerable<object[]> PlanExpansionAllocationCases()
    {
        foreach (var depth in new[] { 12, 14 })
        foreach (var anchor in new[] { false, true })
        foreach (var reverse in new[] { false, true })
            yield return [depth, anchor, reverse];
    }

    [Theory]
    [MemberData(nameof(PlanExpansionAllocationCases))]
    public async Task PlanExpansion_PublicAdmissionDoesNotAllocatePerSharedDependencyPath(
        int depth, bool anchor, bool reverse)
    {
        var plan = PlanExpansionLayeredPlan(depth, anchor, reverse);
        var vertices = plan.Steps.Count;
        var edges = plan.Steps.Sum(step => step.Dependencies.Count);
        // Fixed before the production repair. This bounds managed allocation in this fixture,
        // not elapsed time, native memory, live heap size, or arbitrary graph closure size.
        var ceiling = 1_000_000L + 10_000L * (vertices + edges);
        using var cancellation = new CancellationTokenSource();
        var probe = new PlanExpansionProbe(plan, cancellation);
        var developer = new PlanExpansionUnexpectedDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var locks = new TrackingProjectLockProvider();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: probe,
            developer: developer, dotnetTool: commands, projectLockProvider: locks,
            configureOptions: options => options.MaxPlanSteps = anchor ? 2 : 1);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed", ProjectPath = _project
        }, probe, cancellation.Token);

        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.Equal(1, probe.PlannerCalls);
        Assert.Equal(1, probe.Publications);
        Assert.NotEqual(0, probe.StartThread);
        Assert.Equal(probe.StartThread, probe.EndThread);
        Assert.NotNull(result.Plan);
        Assert.Equal(anchor ? 2 : 1, result.Plan.Steps.Count);
        var work = Assert.Single(result.Plan.Steps, step => step.Id == "work");
        Assert.Equal(anchor ? new[] { "aNcHoR" } : Array.Empty<string>(), work.Dependencies);
        Assert.Equal(0, developer.Calls);
        Assert.Empty(commands.Operations);
        Assert.Empty(result.Changes);
        Assert.DoesNotContain(probe.Events, item => item is "development.batch.started" or "patch.created" or "run.completed");
        Assert.True(locks.Lease?.DisposeCalled);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.True(probe.AllocatedBytes >= 0 && probe.AllocatedBytes <= ceiling,
            $"Admission allocated {probe.AllocatedBytes:N0} managed bytes for V={vertices}, E={edges}; ceiling={ceiling:N0}.");
    }

    public static IEnumerable<object[]> PlanExpansionOrderCases()
    {
        foreach (var shape in new[] { "shared-empty", "shared-anchor", "first-spelling", "repeat-edges", "retained-barrier", "disconnected" })
        foreach (var reverse in new[] { false, true })
            yield return [shape, reverse];
    }

    [Theory]
    [MemberData(nameof(PlanExpansionOrderCases))]
    public void PlanExpansion_PreservesExactFirstSeenDependencyStringsAndOrder(string shape, bool reverse)
    {
        var plan = PlanExpansionOrderPlan(shape);
        if (reverse) plan.Steps.Reverse();
        // Independent, deliberately small recursive oracle. It stops at retained nodes,
        // keeps original edge spelling, and deduplicates manually in first-seen order.
        var expected = JsonSerializer.Deserialize<TaskPlan>(JsonSerializer.Serialize(plan))!;
        var byId = expected.Steps.ToDictionary(step => step.Id, StringComparer.OrdinalIgnoreCase);
        var removed = expected.Steps.Where(step => step.Title == "Run tests")
            .Select(step => step.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> Expand(string id)
        {
            if (!removed.Contains(id))
            {
                yield return id;
                yield break;
            }
            foreach (var child in byId[id].Dependencies)
            foreach (var terminal in Expand(child))
                yield return terminal;
        }
        foreach (var step in expected.Steps.Where(step => !removed.Contains(step.Id)))
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projected = new List<string>();
            foreach (var dependency in step.Dependencies)
            foreach (var terminal in Expand(dependency))
                if (seen.Add(terminal)) projected.Add(terminal);
            step.Dependencies = projected;
        }
        expected.Steps.RemoveAll(step => removed.Contains(step.Id));

        var actualRemoved = AgentOrchestrator.NormalizePlan(plan);

        Assert.Equal(removed.OrderBy(id => id, StringComparer.OrdinalIgnoreCase), actualRemoved);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(plan));
        if (shape == "first-spelling")
            Assert.Equal(new[] { "alpha", "bRaVo" }, plan.Steps.Single(step => step.Id == "work").Dependencies);
        if (shape == "retained-barrier")
            Assert.Equal(new[] { "mID", "AlPhA" }, plan.Steps.Single(step => step.Id == "work").Dependencies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlanExpansion_CacheDoesNotLeakAcrossNormalizationCalls(bool reverse)
    {
        var plan = new TaskPlan
        {
            Goal = "same IDs, different terminal edges",
            Steps = [PlanExpansionStep("Alpha"), PlanExpansionStep("Bravo"),
                PlanExpansionStep("v0", true, "ALPHA"), PlanExpansionStep("work", false, "V0")]
        };
        if (reverse) plan.Steps.Reverse();
        var removed = plan.Steps.Single(step => step.Id == "v0");
        var work = plan.Steps.Single(step => step.Id == "work");
        for (var call = 0; call < 4; call++)
        {
            var terminal = call % 2 == 0 ? "ALPHA" : "bRaVo";
            removed.Dependencies = [terminal];
            work.Dependencies = ["V0"];
            if (call > 0) plan.Steps.Insert(reverse ? 0 : plan.Steps.Count, removed);
            Assert.Equal(new[] { "v0" }, AgentOrchestrator.NormalizePlan(plan));
            Assert.Equal(new[] { terminal }, work.Dependencies);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlanExpansion_ModestRemovedChainPreservesTerminalReference(bool reverse)
    {
        // Kept bounded so the pristine recursive implementation cannot crash the test host.
        var plan = new TaskPlan { Goal = "chain", Steps = [PlanExpansionStep("Anchor")] };
        for (var index = 0; index < 128; index++)
            plan.Steps.Add(PlanExpansionStep($"v{index}", true, index == 0 ? "aNcHoR" : $"V{index - 1}"));
        plan.Steps.Add(PlanExpansionStep("work", false, "V127"));
        if (reverse) plan.Steps.Reverse();

        Assert.Equal(128, AgentOrchestrator.NormalizePlan(plan).Count);
        Assert.Equal(2, plan.Steps.Count);
        Assert.Equal(new[] { "aNcHoR" }, plan.Steps.Single(step => step.Id == "work").Dependencies);
    }

    private static TaskPlan PlanExpansionLayeredPlan(int depth, bool anchor, bool reverse)
    {
        var plan = new TaskPlan { Goal = "shared removed dependency expansion" };
        if (anchor) plan.Steps.Add(PlanExpansionStep("Anchor"));
        for (var layer = 0; layer < depth; layer++)
        for (var side = 0; side < 2; side++)
        {
            string[] dependencies = layer == 0
                ? (anchor ? ["aNcHoR"] : [])
                : [$"V{layer - 1}a", $"v{layer - 1}B"];
            plan.Steps.Add(PlanExpansionStep($"v{layer}{(side == 0 ? "a" : "b")}", true, dependencies));
        }
        var work = PlanExpansionStep("work", false, $"V{depth - 1}a", $"v{depth - 1}B");
        work.AllowedPaths = ["Sample.cs"];
        work.TargetFiles = ["Sample.cs"];
        plan.Steps.Add(work);
        if (reverse) plan.Steps.Reverse();
        return plan;
    }

    private static TaskPlan PlanExpansionOrderPlan(string shape)
    {
        if (shape == "shared-empty") return PlanExpansionLayeredPlan(3, false, false);
        if (shape == "shared-anchor") return PlanExpansionLayeredPlan(4, true, false);
        var plan = new TaskPlan
        {
            Goal = "order and identity", Summary = "preserve unrelated metadata",
            Assumptions = ["fixture"], Risks = ["none"],
            Steps = [PlanExpansionStep("Alpha"), PlanExpansionStep("Bravo")]
        };
        switch (shape)
        {
            case "first-spelling":
                plan.Steps.AddRange([
                    PlanExpansionStep("v0", true, "bRaVo", "ALPHA", "BRAVO"),
                    PlanExpansionStep("v1", true, "alpha", "v0", "AlPhA"),
                    PlanExpansionStep("work", false, "v1", "bravo", "V0"),
                    PlanExpansionStep("other", false, "v0", "ALPHA")]);
                break;
            case "repeat-edges":
                plan.Steps.AddRange([
                    PlanExpansionStep("v0", true, "AlPhA", "AlPhA"),
                    PlanExpansionStep("v1", true, "v0", "V0"),
                    PlanExpansionStep("work", false, "v1", "V1", "v0")]);
                break;
            case "retained-barrier":
                plan.Steps.AddRange([
                    PlanExpansionStep("v0", true, "mID"),
                    PlanExpansionStep("v1", true, "AlPhA"),
                    PlanExpansionStep("Mid", false, "v1"),
                    PlanExpansionStep("work", false, "v0", "v1")]);
                break;
            case "disconnected":
                plan.Steps.AddRange([
                    PlanExpansionStep("v0", true, "bRaVo", "ALPHA"),
                    PlanExpansionStep("v1", true, "v0", "alpha"),
                    PlanExpansionStep("work", false, "ALPHA", "aLpHa")]);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(shape));
        }
        return plan;
    }

    private static TaskStep PlanExpansionStep(string id, bool removed = false, params string[] dependencies) => new()
    {
        Id = id, Title = removed ? "Run tests" : $"Update {id}", RequiredRole = "BackendDeveloper",
        Dependencies = dependencies.ToList(), AllowedPaths = [$"{id}.cs"], TargetFiles = [$"{id}.cs"],
        AcceptanceCriteria = ["preserve metadata"]
    };

    private sealed class PlanExpansionProbe(TaskPlan plan, CancellationTokenSource cancellation)
        : IPlannerAgent, IAgentRunProgressReporter
    {
        public int PlannerCalls { get; private set; }
        public int Publications { get; private set; }
        public int StartThread { get; private set; }
        public int EndThread { get; private set; }
        public long AllocatedBytes { get; private set; } = -1;
        public List<string> Events { get; } = [];
        private long _startBytes;

        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PlannerCalls++;
            StartThread = Environment.CurrentManagedThreadId;
            _startBytes = GC.GetAllocatedBytesForCurrentThread();
            return Task.FromResult(plan);
        }

        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken)
        {
            if (progress.EventType == "plan.created")
            {
                EndThread = Environment.CurrentManagedThreadId;
                AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - _startBytes;
                Publications++;
                // Stop at the actual public publication boundary, before work dispatch. Assertions
                // remain outside the reporter because production isolates reporter exceptions.
                cancellation.Cancel();
            }
            Events.Add(progress.EventType);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PlanExpansionUnexpectedDeveloper : IDeveloperAgent
    {
        public int Calls { get; private set; }
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("Developer must not run after publication cancellation.");
        }
    }
}
