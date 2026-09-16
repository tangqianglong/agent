using System.Collections;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Workspaces;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    private static readonly string[] PlanningCancellationStages =
    [
        "planning.started", "requirement.memory", "workspace.return", "index.return",
        "project-memory.set", "project.indexed", "history.return", "planner.return",
        "plan.memory", "plan.created"
    ];

    public static IEnumerable<object[]> PlanningCancellationBoundaryCases()
    {
        foreach (var boundary in new[] { "entry" }.Concat(PlanningCancellationStages))
        foreach (var empty in new[] { false, true })
            yield return [boundary, empty];
    }

    [Theory]
    [MemberData(nameof(PlanningCancellationBoundaryCases))]
    public async Task PlanningCancellation_StopsAtKnownCancellationBoundary(string boundary, bool empty)
    {
        using var cancellation = new CancellationTokenSource();
        var plan = PlanningCancellationPlan(empty ? "empty" : "work");
        var before = JsonSerializer.Serialize(plan);
        var originalSteps = plan!.Steps;
        var originalDependencies = plan.Steps.Select(step => step.Dependencies).ToArray();
        var harness = CreatePlanningCancellationHarness(cancellation, boundary, plan);
        var developer = new PlanExpansionUnexpectedDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var locks = new TrackingProjectLockProvider();
        var sut = CreatePlanningCancellationOrchestrator(harness, developer, commands, locks);
        if (boundary == "entry") cancellation.Cancel();

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed", ProjectPath = _project
        }, harness, cancellation.Token);

        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        var stop = boundary == "entry" ? -1 : Array.IndexOf(PlanningCancellationStages, boundary);
        Assert.Equal(PlanningCancellationStages.Take(stop + 1).Append("run.cancelled"), harness.Trace);
        Assert.Equal(stop > Array.IndexOf(PlanningCancellationStages, "history.return") ? 1 : 0, harness.HistoryEnumerations);
        Assert.DoesNotContain(harness.Entries, entry => entry.Type == ConversationEntryType.Error);
        if (stop < Array.IndexOf(PlanningCancellationStages, "plan.memory"))
        {
            Assert.Null(result.Plan);
            Assert.DoesNotContain(harness.Entries, entry => entry.Type == ConversationEntryType.Plan);
            Assert.Equal(before, JsonSerializer.Serialize(plan));
            Assert.Same(originalSteps, plan.Steps);
            for (var i = 0; i < originalDependencies.Length; i++) Assert.Same(originalDependencies[i], plan.Steps[i].Dependencies);
        }
        else
        {
            // Cancellation during an already-entered plan write does not erase that fact.
            Assert.NotNull(result.Plan);
            Assert.Single(harness.Entries, entry => entry.Type == ConversationEntryType.Plan);
            AssertPlanningCancellationAdoptedPlan(result.Plan, empty);
        }
        if (stop < Array.IndexOf(PlanningCancellationStages, "requirement.memory")) Assert.Null(locks.Lease);
        else Assert.True(locks.Lease?.DisposeCalled);
        await AssertPlanningCancellationNoDispatchAsync(harness, developer, commands, result,
            stop >= Array.IndexOf(PlanningCancellationStages, "workspace.return"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanningCancellation_UncancelledPlanningStillPublishesExactPlan(bool empty)
    {
        using var cancellation = new CancellationTokenSource();
        var harness = CreatePlanningCancellationHarness(cancellation, null, PlanningCancellationPlan(empty ? "empty" : "work"));
        var developer = new PlanExpansionUnexpectedDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var locks = new TrackingProjectLockProvider();
        var sut = CreatePlanningCancellationOrchestrator(harness, developer, commands, locks);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed", ProjectPath = _project
        }, harness, cancellation.Token);

        // The reporter cancels only at actual plan.created to fence subsequent work.
        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.Equal(PlanningCancellationStages.Append("run.cancelled"), harness.Trace);
        Assert.Equal(1, harness.HistoryEnumerations);
        Assert.NotNull(result.Plan);
        AssertPlanningCancellationAdoptedPlan(result.Plan, empty);
        var entry = Assert.Single(harness.Entries, entry => entry.Type == ConversationEntryType.Plan);
        Assert.Equal(JsonSerializer.Serialize(result.Plan), entry.Content);
        Assert.True(locks.Lease?.DisposeCalled);
        await AssertPlanningCancellationNoDispatchAsync(harness, developer, commands, result, true);
    }

    public static IEnumerable<object[]> PlanningCancellationInvalidPayloadCases()
    {
        foreach (var payload in new[] { "null-plan", "cycle", "missing", "raw-step-limit", "dependency-limit", "invalid-index", "invalid-history" })
        foreach (var cancel in new[] { false, true })
            yield return [payload, cancel];
    }

    [Theory]
    [MemberData(nameof(PlanningCancellationInvalidPayloadCases))]
    public async Task PlanningCancellation_DoesNotConsumeCancelledLatePayloadButKeepsActiveRejection(string payload, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var boundary = payload == "invalid-index" ? "index.return" : payload == "invalid-history" ? "history.return" : "planner.return";
        var plan = PlanningCancellationPlan(payload);
        var before = JsonSerializer.Serialize(plan);
        var harness = CreatePlanningCancellationHarness(cancellation, cancel ? boundary : null, plan);
        if (payload == "invalid-index") harness.InvalidIndex = true;
        if (payload == "invalid-history") harness.InvalidHistory = true;
        var developer = new PlanExpansionUnexpectedDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var locks = new TrackingProjectLockProvider();
        var sut = CreatePlanningCancellationOrchestrator(harness, developer, commands, locks);

        var result = await sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed", ProjectPath = _project
        }, harness, cancellation.Token);

        Assert.Equal(cancel ? AgentRunStatus.Cancelled : AgentRunStatus.Failed, result.Status);
        Assert.Null(result.Plan);
        Assert.DoesNotContain(harness.Entries, entry => entry.Type == ConversationEntryType.Plan);
        var prefix = PlanningCancellationStages.Take(Array.IndexOf(PlanningCancellationStages, boundary) + 1);
        Assert.Equal(prefix.Concat(cancel ? new[] { "run.cancelled" } : ["error.memory", "run.failed"]), harness.Trace);
        if (cancel)
        {
            Assert.Equal(before, JsonSerializer.Serialize(plan));
            Assert.DoesNotContain(harness.Entries, entry => entry.Type == ConversationEntryType.Error);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
            Assert.Single(harness.Entries, entry => entry.Type == ConversationEntryType.Error);
            if (payload == "raw-step-limit") Assert.Contains("MaxRawPlanSteps", result.FailureReason, StringComparison.Ordinal);
            if (payload == "dependency-limit") Assert.Contains("上限 24", result.FailureReason, StringComparison.Ordinal);
            if (payload == "cycle") Assert.Contains("循环依赖", result.FailureReason, StringComparison.Ordinal);
            if (payload == "missing") Assert.Contains("不存在的依赖", result.FailureReason, StringComparison.Ordinal);
        }
        Assert.True(locks.Lease?.DisposeCalled);
        await AssertPlanningCancellationNoDispatchAsync(harness, developer, commands, result, cancel);
    }

    [Theory]
    [InlineData("work")]
    [InlineData("empty")]
    [InlineData("null-plan")]
    [InlineData("cycle")]
    [InlineData("raw-step-limit")]
    [InlineData("dependency-limit")]
    public async Task PlanningCancellation_RejectsActualLateAsyncPlannerCompletion(string payload)
    {
        using var cancellation = new CancellationTokenSource();
        var plan = PlanningCancellationPlan(payload);
        var before = JsonSerializer.Serialize(plan);
        var harness = CreatePlanningCancellationHarness(cancellation, null, plan);
        harness.PlannerRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var developer = new PlanExpansionUnexpectedDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var locks = new TrackingProjectLockProvider();
        var sut = CreatePlanningCancellationOrchestrator(harness, developer, commands, locks);
        var run = sut.RunAsync(new AgentRunRequest
        {
            Task = "Make Sample sealed", ProjectPath = _project
        }, harness, cancellation.Token);
        await harness.PlannerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var wasIncomplete = !run.IsCompleted;
        cancellation.Cancel();
        harness.PlannerRelease.SetResult();

        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(wasIncomplete);
        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.Equal(PlanningCancellationStages.Take(8).Append("run.cancelled"), harness.Trace);
        Assert.Null(result.Plan);
        Assert.Equal(before, JsonSerializer.Serialize(plan));
        Assert.DoesNotContain(harness.Entries, entry => entry.Type is ConversationEntryType.Plan or ConversationEntryType.Error);
        Assert.True(locks.Lease?.DisposeCalled);
        await AssertPlanningCancellationNoDispatchAsync(harness, developer, commands, result, true);
    }

    private PlanningCancellationHarness CreatePlanningCancellationHarness(CancellationTokenSource cancellation, string? boundary, TaskPlan? plan) =>
        new(cancellation, boundary, plan, new WorkspaceManager(new AgentOptions { WorkspaceRoot = Path.Combine(_root, "workspaces") }),
            new ProjectIndex { ProjectPath = _project, Projects = [new ProjectDescriptor { Name = "Sample", RelativePath = "Sample.csproj" }] });

    private CodingAgent.Application.Orchestration.AgentOrchestrator CreatePlanningCancellationOrchestrator(
        PlanningCancellationHarness harness, PlanExpansionUnexpectedDeveloper developer,
        RecordingCommandContextDotnetTool commands, TrackingProjectLockProvider locks) =>
        CreateOrchestrator(new FakeReviewer(0), 2, planner: harness, developer: developer, dotnetTool: commands,
            conversationMemory: harness, projectMemory: harness, projectIndexer: harness,
            workspaceManager: harness, projectLockProvider: locks);

    private async Task AssertPlanningCancellationNoDispatchAsync(PlanningCancellationHarness harness,
        PlanExpansionUnexpectedDeveloper developer, RecordingCommandContextDotnetTool commands,
        AgentRunResult result, bool preservedWorkspace)
    {
        Assert.Equal(0, developer.Calls);
        Assert.Empty(commands.Operations);
        Assert.Empty(result.Changes);
        Assert.DoesNotContain(harness.Trace, value => value is "development.batch.started" or "patch.created" or "run.completed" or "validation.started");
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        if (harness.Workspace is not null)
        {
            Assert.Equal(1, harness.CleanupCalls);
            Assert.False(harness.CleanupTokenCanBeCanceled);
            Assert.Equal(preservedWorkspace, harness.PreservedAtCleanup);
            if (preservedWorkspace) Assert.True(Directory.Exists(harness.Workspace.RootPath));
        }
        else Assert.Equal(0, harness.CleanupCalls);
    }

    private static void AssertPlanningCancellationAdoptedPlan(TaskPlan plan, bool empty)
    {
        var expected = PlanningCancellationPlan(empty ? "empty" : "work")!;
        expected.Steps.RemoveAll(step => step.Title == "Run tests");
        if (!empty) expected.Steps.Single(step => step.Id == "work").Dependencies = ["ANCHOR"];
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(plan));
    }

    private static TaskPlan? PlanningCancellationPlan(string payload)
    {
        if (payload == "null-plan") return null;
        if (payload == "dependency-limit") return DependencyExpansionBudgetPlan(25, false, "single");
        if (payload == "raw-step-limit") return new TaskPlan
        {
            Goal = "Late overwide raw plan", Steps = Enumerable.Range(0, 4097).Select(i => PlanExpansionStep($"step{i}")).ToList()
        };
        var plan = new TaskPlan { Goal = "Do not consume planning results after caller cancellation" };
        if (payload == "empty") plan.Steps = [PlanExpansionStep("v", true)];
        else plan.Steps = [PlanExpansionStep("anchor"), PlanExpansionStep("v", true, "ANCHOR"), PlanExpansionStep("work", false, "V")];
        if (payload is "cycle" or "missing") plan.Steps.Add(PlanExpansionStep("invalid", true, payload == "cycle" ? "INVALID" : "absent"));
        return plan;
    }

    // Intentionally non-cooperative adapters: they return their payload even if the token
    // was cancelled during their invocation. The orchestrator must own the next dispatch.
    private sealed class PlanningCancellationHarness(CancellationTokenSource cancellation, string? boundary, TaskPlan? plan,
        IWorkspaceManager inner, ProjectIndex index) : IPlannerAgent, IProjectIndexer, IProjectMemory,
        IConversationMemory, IWorkspaceManager, IAgentRunProgressReporter
    {
        public List<string> Trace { get; } = [];
        public List<ConversationEntry> Entries { get; } = [];
        public ProjectIndex Index { get; } = index;
        public bool InvalidIndex { get; set; }
        public bool InvalidHistory { get; set; }
        public int HistoryEnumerations { get; private set; }
        public WorkspaceHandle? Workspace { get; private set; }
        public int CleanupCalls { get; private set; }
        public bool PreservedAtCleanup { get; private set; }
        public bool CleanupTokenCanBeCanceled { get; private set; }
        public TaskCompletionSource PlannerEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? PlannerRelease { get; set; }

        private void Arrive(string stage)
        {
            Trace.Add(stage);
            if (stage == boundary || stage == "plan.created") cancellation.Cancel();
        }
        public async Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken token)
        {
            PlannerEntered.TrySetResult();
            if (PlannerRelease is not null) await PlannerRelease.Task;
            Arrive("planner.return");
            return plan!;
        }
        public Task<ProjectIndex> BuildIndexAsync(string path, CancellationToken token)
        {
            Arrive("index.return"); return Task.FromResult(InvalidIndex ? null! : Index);
        }
        public Task<IReadOnlyList<ProjectSearchResult>> SearchAsync(ProjectIndex value, string query, int limit, CancellationToken token) =>
            throw new InvalidOperationException("Search must not be dispatched by this planning fixture.");
        public Task SetAsync(string path, ProjectIndex value, CancellationToken token)
        {
            Arrive("project-memory.set"); return Task.CompletedTask;
        }
        public Task<ProjectIndex?> GetAsync(string path, CancellationToken token) => Task.FromResult<ProjectIndex?>(Index);
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken token)
        {
            Entries.Add(entry);
            Arrive(entry.Type == ConversationEntryType.UserRequirement ? "requirement.memory" : entry.Type == ConversationEntryType.Plan ? "plan.memory" : "error.memory");
            return Task.FromResult(entry);
        }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid conversationId, CancellationToken token)
        {
            Arrive("history.return");
            return Task.FromResult<IReadOnlyList<ConversationEntry>>(new PlanningCancellationHistory(
                InvalidHistory ? [null!] : Entries.ToArray(), () => HistoryEnumerations++));
        }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid conversationId, long afterSequence, int limit, CancellationToken token) =>
            throw new InvalidOperationException("Cursor read must not be dispatched by this planning fixture.");
        public async Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(Guid runId, string path, CancellationToken token)
        {
            Workspace = await inner.CreateIsolatedWorkspaceAsync(runId, path, CancellationToken.None);
            Arrive("workspace.return"); return Workspace;
        }
        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken token)
        {
            CleanupCalls++; PreservedAtCleanup = workspace.Preserve; CleanupTokenCanBeCanceled = token.CanBeCanceled;
            return inner.DeleteWorkspaceAsync(workspace, token);
        }
        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken token)
        {
            Arrive(progress.EventType); return ValueTask.CompletedTask;
        }
    }

    private sealed class PlanningCancellationHistory(IReadOnlyList<ConversationEntry> entries, Action enumerate) : IReadOnlyList<ConversationEntry>
    {
        public int Count => entries.Count;
        public ConversationEntry this[int index] => entries[index];
        public IEnumerator<ConversationEntry> GetEnumerator() { enumerate(); return entries.GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
