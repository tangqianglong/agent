using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    [Theory]
    [InlineData(256, false)]
    [InlineData(256, true)]
    [InlineData(512, false)]
    [InlineData(512, true)]
    public async Task DependencyMaterialization_RejectsOverwideClosureBeforeRepeatedAllocation(int width, bool reverse)
    {
        var plan = new TaskPlan { Goal = "Bound invalid normalized dependency materialization" };
        for (var i = 0; i < width; i++)
            plan.Steps.Add(PlanExpansionStep($"anchor{i}"));
        var terminals = plan.Steps.Select(step => step.Id.ToUpperInvariant()).ToArray();
        for (var i = 0; i < 512; i++)
            plan.Steps.Add(PlanExpansionStep($"v{i}", true, i == 0 ? terminals : [$"V{i - 1}"]));
        plan.Steps.Add(PlanExpansionStep("work", false, "V511"));
        if (reverse) plan.Steps.Reverse();
        var vertices = plan.Steps.Count;
        var edges = plan.Steps.Sum(step => step.Dependencies.Count);
        Assert.InRange(vertices, 1, 4096);
        Assert.InRange(RawPlanEntryCount(plan), 1, 32768);
        Assert.InRange(RawPlanCharacterCount(plan), 1, 1_048_576);
        // Frozen before repair. MaxPlanSteps is explicitly larger to isolate the existing
        // default dependency limit (24), not a failure caused by retained step count.
        var ceiling = 1_000_000L + 2_000L * (vertices + edges);
        var probe = new DependencyMaterializationProbe(plan);
        var memory = new RecordingConversationMemory();
        var developer = new PlanExpansionUnexpectedDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var locks = new TrackingProjectLockProvider();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: probe,
            developer: developer, dotnetTool: commands, conversationMemory: memory,
            projectLockProvider: locks, configureOptions: options => options.MaxPlanSteps = width + 1);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed", ProjectPath = _project
        }, probe, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Contains("上限 24", result.FailureReason, StringComparison.Ordinal);
        Assert.Null(result.Plan);
        Assert.Equal(1, probe.PlannerCalls);
        Assert.Equal(1, probe.Failures);
        Assert.NotEqual(0, probe.StartThread);
        Assert.Equal(probe.StartThread, probe.EndThread);
        Assert.DoesNotContain(memory.Additions, item => item.Type == ConversationEntryType.Plan);
        Assert.Equal(0, developer.Calls);
        Assert.Empty(commands.Operations);
        Assert.Empty(result.Changes);
        Assert.DoesNotContain(probe.Events, item => item is "plan.created" or "development.batch.started" or "patch.created" or "run.completed");
        Assert.True(locks.Lease?.DisposeCalled);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.True(probe.AllocatedBytes >= 0 && probe.AllocatedBytes <= ceiling,
            $"Rejected dependency admission allocated {probe.AllocatedBytes:N0} managed bytes; ceiling={ceiling:N0}, V={vertices}, E={edges}.");
    }

    private sealed class DependencyMaterializationProbe(TaskPlan plan) : IPlannerAgent, IAgentRunProgressReporter
    {
        public int PlannerCalls { get; private set; }
        public int Failures { get; private set; }
        public int StartThread { get; private set; }
        public int EndThread { get; private set; }
        public long AllocatedBytes { get; private set; } = -1;
        public List<string> Events { get; } = [];
        private long _start;

        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PlannerCalls++;
            StartThread = Environment.CurrentManagedThreadId;
            _start = GC.GetAllocatedBytesForCurrentThread();
            return Task.FromResult(plan);
        }

        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken)
        {
            if (progress.EventType == "run.failed")
            {
                EndThread = Environment.CurrentManagedThreadId;
                AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - _start;
                Failures++;
            }
            Events.Add(progress.EventType);
            return ValueTask.CompletedTask;
        }
    }
}
