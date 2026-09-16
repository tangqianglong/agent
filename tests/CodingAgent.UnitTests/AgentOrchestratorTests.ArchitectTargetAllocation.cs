using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    [Theory]
    [InlineData(128, false)]
    [InlineData(128, true)]
    [InlineData(256, false)]
    [InlineData(256, true)]
    public async Task ArchitectTargetAllocation_PublicAdmissionDoesNotRenormalizeSharedCandidateTargets(
        int architectCount, bool reverse)
    {
        var plan = new TaskPlan { Goal = "Bound shared candidate target lookup" };
        for (var i = 0; i < architectCount; i++)
            plan.Steps.Add(new TaskStep
            {
                Id = $"a{i}", Title = "Define Sample contract", RequiredRole = "Architect",
                AllowedPaths = ["Sample.cs"], TargetFiles = ["Sample.cs"]
            });
        var candidate = new TaskStep
        {
            Id = "verify", Title = "Run tests", RequiredRole = "Developer",
            Dependencies = plan.Steps.Select(step => step.Id.ToUpperInvariant()).ToList(),
            AllowedPaths = ["Sample.cs"]
        };
        for (var i = 0; i < 256; i++)
            candidate.TargetFiles.Add($"  generated\\{new string('x', 160)}{i}.cs  ");
        candidate.TargetFiles.Add(" Sample.cs ");
        plan.Steps.Add(candidate);
        plan.Steps.Add(new TaskStep
        {
            Id = "work", Title = "Update Sample", Dependencies = ["VERIFY"],
            AllowedPaths = ["Sample.cs"], TargetFiles = ["Sample.cs"]
        });
        if (reverse) plan.Steps.Reverse();
        var vertices = plan.Steps.Count;
        var edges = plan.Steps.Sum(step => step.Dependencies.Count);
        var targets = plan.Steps.Sum(step => step.TargetFiles.Count);
        var characters = RawPlanCharacterCount(plan);
        // Independent literal defaults and managed-allocation ceiling, frozen before repair.
        // Large candidate target lists are removed before the effective per-step limits.
        Assert.InRange(vertices, 1, 4096);
        Assert.InRange(RawPlanEntryCount(plan), 1, 32768);
        Assert.InRange(characters, 1, 1_048_576);
        var ceiling = 2_000_000L + 2_000L * (vertices + edges + targets) + 4L * characters;
        using var cancellation = new CancellationTokenSource();
        var probe = new PlanExpansionProbe(plan, cancellation);
        var memory = new RecordingConversationMemory();
        var developer = new PlanExpansionUnexpectedDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var locks = new TrackingProjectLockProvider();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: probe,
            developer: developer, dotnetTool: commands, conversationMemory: memory,
            projectLockProvider: locks, configureOptions: options => options.MaxPlanSteps = 1);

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
        var work = Assert.Single(result.Plan.Steps);
        Assert.Equal("work", work.Id);
        Assert.Empty(work.Dependencies);
        Assert.Single(memory.Additions, item => item.Type == ConversationEntryType.Plan);
        Assert.Equal(0, developer.Calls);
        Assert.Empty(commands.Operations);
        Assert.Empty(result.Changes);
        Assert.DoesNotContain(probe.Events, item => item is "development.batch.started" or "patch.created" or "run.completed");
        Assert.True(locks.Lease?.DisposeCalled);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.True(probe.AllocatedBytes >= 0 && probe.AllocatedBytes <= ceiling,
            $"Architect admission allocated {probe.AllocatedBytes:N0} managed bytes; ceiling={ceiling:N0}, V={vertices}, E={edges}, targets={targets}.");
    }
}
