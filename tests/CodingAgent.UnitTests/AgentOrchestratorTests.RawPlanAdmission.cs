using System.Text.Json;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    // Frozen before raw-budget implementation; these are the intended production defaults,
    // not constants imported from the admission implementation under test.
    private const int RawPlanDefaultSteps = 4_096;
    private const int RawPlanDefaultEntries = 32_768;
    private const int RawPlanDefaultCharacters = 1_048_576;

    public static IEnumerable<object[]> RawPlanAdmissionCases()
    {
        foreach (var excess in new[] { false, true })
        {
            yield return ["steps", "steps", excess];
            foreach (var field in new[] { "assumptions", "risks", "module-dependencies", "module-owners", "modules",
                "step-acceptance", "step-targets", "step-paths", "step-dependencies" })
                yield return ["entries", field, excess];
            foreach (var field in new[] { "goal", "summary", "assumption", "risk", "module-name", "module-root",
                "module-dependency", "module-owner", "step-id", "step-title", "step-description", "step-module",
                "step-role", "step-acceptance", "step-target", "step-path", "step-dependency" })
                yield return ["characters", field, excess];
        }
    }

    [Theory]
    [MemberData(nameof(RawPlanAdmissionCases))]
    public async Task RawPlanAdmission_RejectsExcessBeforeNormalizationAndAcceptsExactBoundary(
        string dimension, string field, bool excess)
    {
        var plan = RawPlanBoundaryPlan(dimension, field, excess);
        var expectedCount = dimension == "steps" ? RawPlanDefaultSteps :
            dimension == "entries" ? RawPlanDefaultEntries : RawPlanDefaultCharacters;
        Assert.Equal(expectedCount + (excess ? 1 : 0), dimension == "steps" ? plan.Steps.Count :
            dimension == "entries" ? RawPlanEntryCount(plan) : RawPlanCharacterCount(plan));
        var before = JsonSerializer.Serialize(plan);
        using var cancellation = new CancellationTokenSource();
        var reporter = new RawPlanBoundaryReporter(cancellation);
        var memory = new RecordingConversationMemory();
        var developer = new PlanExpansionUnexpectedDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var locks = new TrackingProjectLockProvider();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(plan),
            developer: developer, dotnetTool: commands, conversationMemory: memory,
            projectLockProvider: locks, configureOptions: options => options.MaxPlanSteps = 1);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed", ProjectPath = _project
        }, reporter, cancellation.Token);

        if (excess)
        {
            Assert.Equal(AgentRunStatus.Failed, result.Status);
            var limit = dimension == "steps" ? "MaxRawPlanSteps" : dimension == "entries"
                ? "MaxRawPlanCollectionEntries" : "MaxRawPlanCharacters";
            Assert.Contains(limit, result.FailureReason, StringComparison.Ordinal);
            Assert.Null(result.Plan);
            Assert.DoesNotContain(reporter.Events, item => item == "plan.created");
            Assert.DoesNotContain(memory.Additions, item => item.Type == ConversationEntryType.Plan);
            Assert.Equal(before, JsonSerializer.Serialize(plan));
        }
        else
        {
            Assert.Equal(AgentRunStatus.Cancelled, result.Status);
            Assert.NotNull(result.Plan);
            Assert.Single(result.Plan.Steps);
            Assert.Equal("Update Sample", result.Plan.Steps[0].Title);
            Assert.Contains(reporter.Events, item => item == "plan.created");
            Assert.Single(memory.Additions, item => item.Type == ConversationEntryType.Plan);
        }
        Assert.Equal(0, developer.Calls);
        Assert.Empty(commands.Operations);
        Assert.Empty(result.Changes);
        Assert.DoesNotContain(reporter.Events, item => item is "development.batch.started" or "patch.created" or "run.completed");
        Assert.True(locks.Lease?.DisposeCalled);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    private static TaskPlan RawPlanBoundaryPlan(string dimension, string field, bool excess)
    {
        var work = new TaskStep { Id = "work", Title = "Update Sample", AllowedPaths = ["Sample.cs"], TargetFiles = ["Sample.cs"] };
        var removed = new TaskStep { Id = "verify", Title = "Run tests" };
        var module = new ProjectModule();
        var plan = new TaskPlan { Goal = "raw plan admission", Steps = [work, removed], Modules = [module] };
        if (dimension == "steps")
        {
            while (plan.Steps.Count < RawPlanDefaultSteps + (excess ? 1 : 0))
                plan.Steps.Add(new TaskStep { Id = $"v{plan.Steps.Count}", Title = "Run tests" });
            return plan;
        }
        if (dimension == "entries")
        {
            var remaining = RawPlanDefaultEntries + (excess ? 1 : 0) - RawPlanEntryCount(plan);
            if (field == "modules")
            {
                for (var index = 0; index < remaining; index++) plan.Modules.Add(new ProjectModule());
                return plan;
            }
            var list = field switch
            {
                "assumptions" => plan.Assumptions, "risks" => plan.Risks,
                "module-dependencies" => module.Dependencies, "module-owners" => module.Owners,
                "step-acceptance" => removed.AcceptanceCriteria, "step-targets" => removed.TargetFiles,
                "step-paths" => removed.AllowedPaths, "step-dependencies" => removed.Dependencies,
                _ => throw new ArgumentOutOfRangeException(nameof(field))
            };
            for (var index = 0; index < remaining; index++) list.Add(field == "step-dependencies" ? "work" : "");
            return plan;
        }
        if (field == "step-dependency")
        {
            // One long retained ID is referenced by a removed node. Count both occurrences;
            // sharing the same string reference must not make processing authority cheaper.
            removed.Dependencies = [""];
            work.Id = "";
            var remaining = RawPlanDefaultCharacters + (excess ? 1 : 0) - RawPlanCharacterCount(plan);
            work.Id = new string('x', remaining / 2);
            removed.Dependencies[0] = work.Id;
            plan.Summary = new string('x', remaining % 2);
            return plan;
        }
        Action<string> set = field switch
        {
            "goal" => value => plan.Goal = value, "summary" => value => plan.Summary = value,
            "assumption" => value => plan.Assumptions = [value], "risk" => value => plan.Risks = [value],
            "module-name" => value => module.Name = value, "module-root" => value => module.RootPath = value,
            "module-dependency" => value => module.Dependencies = [value], "module-owner" => value => module.Owners = [value],
            "step-id" => value => removed.Id = value, "step-title" => value => removed.Title = value,
            "step-description" => value => removed.Description = value, "step-module" => value => removed.Module = value,
            "step-role" => value => removed.RequiredRole = value, "step-acceptance" => value => removed.AcceptanceCriteria = [value],
            "step-target" => value => removed.TargetFiles = [value], "step-path" => value => removed.AllowedPaths = [value],
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        set("");
        var length = RawPlanDefaultCharacters + (excess ? 1 : 0) - RawPlanCharacterCount(plan);
        set(field == "step-title" ? "Run tests " + new string('x', length - 10) : new string('x', length));
        return plan;
    }

    private static int RawPlanEntryCount(TaskPlan plan) =>
        plan.Steps.Count + plan.Modules.Count + plan.Assumptions.Count + plan.Risks.Count +
        plan.Modules.Sum(module => module.Dependencies.Count + module.Owners.Count) +
        plan.Steps.Sum(step => step.Dependencies.Count + step.TargetFiles.Count + step.AllowedPaths.Count + step.AcceptanceCriteria.Count);

    private static int RawPlanCharacterCount(TaskPlan plan) =>
        plan.Goal.Length + plan.Summary.Length + plan.Assumptions.Sum(value => value.Length) + plan.Risks.Sum(value => value.Length) +
        plan.Modules.Sum(module => module.Name.Length + module.RootPath.Length + module.Dependencies.Sum(value => value.Length) + module.Owners.Sum(value => value.Length)) +
        plan.Steps.Sum(step => step.Id.Length + step.Title.Length + step.Description.Length + step.Module.Length + step.RequiredRole.Length +
            step.Dependencies.Sum(value => value.Length) + step.TargetFiles.Sum(value => value.Length) + step.AllowedPaths.Sum(value => value.Length) +
            step.AcceptanceCriteria.Sum(value => value.Length));

    private sealed class RawPlanBoundaryReporter(CancellationTokenSource cancellation)
        : CodingAgent.Application.Abstractions.IAgentRunProgressReporter
    {
        public List<string> Events { get; } = [];
        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken)
        {
            Events.Add(progress.EventType);
            if (progress.EventType == "plan.created") cancellation.Cancel();
            return ValueTask.CompletedTask;
        }
    }
}
