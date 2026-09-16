using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    public static IEnumerable<object[]> RunPolicyPlanCases()
    {
        foreach (var setting in new[] { "MaxPlanSteps", "MaxAllowedPathsPerStep", "MaxTargetFilesPerStep", "MaxDependenciesPerStep" })
        foreach (var loosen in new[] { false, true })
        foreach (var boundary in new[] { "planning.started", "budget.begin" })
            yield return [setting, loosen, boundary];
    }

    [Theory]
    [MemberData(nameof(RunPolicyPlanCases))]
    public async Task RunPolicy_PlanAdmissionUsesEntryLimits(string setting, bool loosen, string boundary)
    {
        AgentOptions shared = null!;
        var initial = loosen ? 1 : 4;
        void Mutate() => SetRunPolicyOption(shared, setting, loosen ? 4 : 1);
        var budget = new RunPolicyBudget(boundary == "budget.begin" ? Mutate : null);
        var reporter = new RunPolicyReporter(p => { if (p.EventType == boundary) Mutate(); });
        var developer = new RunPolicyDeveloper();
        var plan = RunPolicyPlan(setting == "MaxDependenciesPerStep" ? 3 : setting == "MaxPlanSteps" ? 2 : 1);
        if (setting == "MaxDependenciesPerStep") plan.Steps[2].Dependencies = ["p0", "p1"];
        if (setting == "MaxAllowedPathsPerStep") plan.Steps[0].AllowedPaths.Add("Extra.cs");
        if (setting == "MaxTargetFilesPerStep")
        {
            plan.Steps[0].AllowedPaths.Add("Extra.cs");
            plan.Steps[0].TargetFiles.Add("Extra.cs");
        }
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(plan),
            developer: developer, executionBudget: budget,
            configureOptions: o => { shared = o; SetRunPolicyOption(o, setting, initial); });

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.Equal(loosen ? AgentRunStatus.Failed : AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(loosen ? 0 : plan.Steps.Count, developer.Calls);
        Assert.Equal(loosen ? 0 : plan.Steps.Count, result.Changes.Count);
        if (loosen)
        {
            Assert.Contains("上限 1", result.FailureReason, StringComparison.Ordinal);
            Assert.Equal(["Sample.cs"], Directory.GetFiles(_project).Select(Path.GetFileName));
        }
    }

    public static IEnumerable<object[]> RunPolicyPatchCases()
    {
        foreach (var setting in new[] { "MaxPatchFiles", "MaxPatchCharacters", "MaxFilePatchCharacters" })
        foreach (var loosen in new[] { false, true })
        foreach (var boundary in new[] { "planning.started", "developer.return" })
            yield return [setting, loosen, boundary];
    }

    [Theory]
    [MemberData(nameof(RunPolicyPatchCases))]
    public async Task RunPolicy_PatchAdmissionUsesEntryLimits(string setting, bool loosen, string boundary)
    {
        AgentOptions shared = null!;
        var high = setting == "MaxPatchFiles" ? 2 : 4096;
        void Mutate() => SetRunPolicyOption(shared, setting, loosen ? high : 1);
        var planner = new FakePlanner();
        var plan = await planner.CreatePlanAsync(null!, CancellationToken.None);
        plan.Steps[0].AllowedPaths = ["**"];
        var developer = new RunPolicyCallbackDeveloper(async (context, token) =>
        {
            var patch = await new FakeDeveloper().CreatePatchAsync(context, token);
            if (setting == "MaxPatchFiles")
                patch.Changes.Add(new FilePatch { FilePath = "Extra.cs", Operation = PatchOperation.Create,
                    NewContent = "public class Extra {}", Reason = "Additional bounded file" });
            await Task.Yield();
            if (boundary == "developer.return") Mutate();
            return patch;
        });
        var reporter = new RunPolicyReporter(p => { if (p.EventType == boundary) Mutate(); });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(plan), developer: developer,
            configureOptions: o => { shared = o; SetRunPolicyOption(o, setting, loosen ? 1 : high); });

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.Equal(loosen ? AgentRunStatus.Failed : AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(1, developer.Calls);
        Assert.Equal(loosen ? 0 : 1, result.ReviewIterations);
        if (loosen)
        {
            Assert.Contains("上限 1", result.FailureReason, StringComparison.Ordinal);
            Assert.Empty(result.Changes);
            Assert.Equal("public class Sample {}", File.ReadAllText(Path.Combine(_project, "Sample.cs")));
            Assert.False(File.Exists(Path.Combine(_project, "Extra.cs")));
        }
    }

    [Theory]
    [InlineData("MaxParallelism", false)]
    [InlineData("MaxParallelism", true)]
    [InlineData("DeveloperCandidateCount", false)]
    [InlineData("DeveloperCandidateCount", true)]
    [InlineData("MaxDeveloperCandidateCount", false)]
    [InlineData("MaxDeveloperCandidateCount", true)]
    public async Task RunPolicy_FanOutUsesEntryLimits(string setting, bool loosen)
    {
        AgentOptions shared = null!;
        var initial = loosen ? 1 : 3;
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType == "plan.created") SetRunPolicyOption(shared, setting, loosen ? 3 : 1);
        });
        var developer = new RunPolicyDeveloper();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(RunPolicyPlan(3)),
            developer: developer, developerCandidateCount: setting == "MaxDeveloperCandidateCount" ? 3 : 1,
            configureOptions: o => { shared = o; SetRunPolicyOption(o, setting, initial); });

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        var candidates = setting == "MaxParallelism" ? 1 : initial;
        Assert.Equal(3 * candidates, developer.Calls);
        Assert.All(result.PatchSelections, selection => Assert.Equal(candidates, selection.Candidates.Count));
        Assert.Equal(setting == "MaxParallelism" && initial == 1 ? 3 : 1,
            reporter.Events.Count(p => p.EventType == "development.batch.started"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task RunPolicy_RequestBudgetOverridesAreCapturedBeforeCallbacks(bool parallelism, bool loosen)
    {
        var initial = loosen ? 1 : 3;
        var request = RunPolicyRequest();
        if (parallelism) request.MaxParallelism = initial;
        else request.DeveloperCandidateCount = initial;
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType != "planning.started") return;
            if (parallelism) request.MaxParallelism = loosen ? 3 : 1;
            else request.DeveloperCandidateCount = loosen ? 3 : 1;
        });
        var developer = new RunPolicyDeveloper();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(RunPolicyPlan(3)), developer: developer);

        var result = await sut.RunAsync(request, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(3 * (parallelism ? 1 : initial), developer.Calls);
        Assert.Equal(parallelism && initial == 1 ? 3 : 1,
            reporter.Events.Count(p => p.EventType == "development.batch.started"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunPolicy_ReviewRetryLimitCannotDrift(bool loosen)
    {
        AgentOptions shared = null!;
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType == "review.completed") shared.MaxReviewIterations = loosen ? 2 : 1;
        });
        var sut = CreateOrchestrator(new FakeReviewer(1), loosen ? 1 : 2, configureOptions: o => shared = o);

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.Equal(loosen ? AgentRunStatus.MaxIterationsExceeded : AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(loosen ? 1 : 2, result.ReviewIterations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunPolicy_RepeatedPatchLimitCannotDrift(bool loosen)
    {
        AgentOptions shared = null!;
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType == "review.completed") shared.MaxRepeatedPatchSelections = loosen ? 3 : 2;
        });
        var sut = CreateOrchestrator(new FakeReviewer(1), 3,
            configureOptions: o => { shared = o; o.MaxRepeatedPatchSelections = loosen ? 2 : 3; });

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.Equal(loosen ? AgentRunStatus.MaxIterationsExceeded : AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(loosen ? 1 : 2, result.ReviewIterations);
        Assert.Equal(loosen ? 1 : 0, reporter.Events.Count(p => p.EventType == "work-item.stuck"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunPolicy_BuildRepairBudgetCannotDrift(bool loosen)
    {
        AgentOptions shared = null!;
        var developer = new BoundedFeedbackRepairDeveloper();
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType == "validation.build.completed") shared.MaxBuildFixIterations = loosen ? 1 : 0;
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, developer: developer,
            dotnetTool: new BoundedFeedbackDotnetTool(true),
            configureOptions: o => { shared = o; o.MaxBuildFixIterations = loosen ? 0 : 1; });

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.Equal(loosen ? AgentRunStatus.MaxIterationsExceeded : AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(loosen ? 0 : 1, result.BuildFixIterations);
        Assert.Equal(loosen ? 1 : 2, developer.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RunPolicy_RepairFeedbackUsesEntryLimit(bool failBuild, bool loosen)
    {
        AgentOptions shared = null!;
        var initial = loosen ? 256 : 512;
        var developer = new BoundedFeedbackRepairDeveloper();
        var dotnet = new BoundedFeedbackDotnetTool(failBuild);
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType == "planning.started") shared.MaxValidationFeedbackCharacters = loosen ? 512 : 256;
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, developer: developer, dotnetTool: dotnet,
            configureOptions: o => { shared = o; o.MaxValidationFeedbackCharacters = initial; });

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(2, developer.Calls);
        Assert.Equal(ValidationFeedbackAssemblyTests.LegacyFeedback(dotnet.FirstValidation, initial), developer.Feedback);
        Assert.Equal(initial, developer.Feedback!.Length);
    }

    [Theory]
    [InlineData("MaxPatchFiles", false)]
    [InlineData("MaxPatchFiles", true)]
    [InlineData("MaxPatchCharacters", false)]
    [InlineData("MaxPatchCharacters", true)]
    [InlineData("MaxFilePatchCharacters", false)]
    [InlineData("MaxFilePatchCharacters", true)]
    public async Task RunPolicy_RepairCandidateRetainsOriginalPatchLimits(string setting, bool loosen)
    {
        AgentOptions shared = null!;
        var initial = setting == "MaxPatchFiles" ? (loosen ? 1 : 2) : (loosen ? 256 : 4096);
        var planner = new FakePlanner();
        var plan = await planner.CreatePlanAsync(null!, CancellationToken.None);
        plan.Steps[0].AllowedPaths = ["**"];
        File.WriteAllText(Path.Combine(_project, "Extra.cs"), "public class Extra {}");
        var developer = new RunPolicyCallbackDeveloper(async (context, token) =>
        {
            var patch = await new FakeDeveloper().CreatePatchAsync(context, token);
            if (context.WorkItem.RequiredRole != "BuildFixer") return patch;
            patch.Changes[0].NewContent = "public sealed class Sample { public int Value => 703; }";
            SetRunPolicyOption(shared, setting, loosen ? (setting == "MaxPatchFiles" ? 2 : 4096) : 1);
            if (setting == "MaxPatchFiles")
            {
                var file = context.ProjectIndex.Files.Single(f => f.RelativePath == "Extra.cs");
                patch.Changes.Add(new FilePatch { FilePath = "Extra.cs", Operation = PatchOperation.Update,
                    OriginalContent = file.Content, OriginalContentHash = file.ContentHash,
                    NewContent = "public sealed class Extra {}", Reason = "Repair extra type" });
            }
            else patch.Changes[0].UnifiedDiff = new string('d', 500);
            return patch;
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(plan), developer: developer,
            dotnetTool: new BoundedFeedbackDotnetTool(true),
            configureOptions: o => { shared = o; SetRunPolicyOption(o, setting, initial); });

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(loosen ? AgentRunStatus.Failed : AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(1, result.BuildFixIterations);
        Assert.Equal(2, developer.Calls);
        Assert.Equal(loosen ? 1 : 2, result.ReviewIterations);
        if (loosen)
        {
            Assert.Contains($"上限 {initial}", result.FailureReason, StringComparison.Ordinal);
            Assert.Equal("public class Sample {}", File.ReadAllText(Path.Combine(_project, "Sample.cs")));
            Assert.Equal("public class Extra {}", File.ReadAllText(Path.Combine(_project, "Extra.cs")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunPolicy_FinalSourceFailureFeedbackUsesEntryLimitAndRollsBack(bool loosen)
    {
        AgentOptions shared = null!;
        var initial = loosen ? 256 : 512;
        var dotnet = new RunPolicySourceFailureDotnet(_project);
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType == "planning.started") shared.MaxValidationFeedbackCharacters = loosen ? 512 : 256;
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, dotnetTool: dotnet,
            configureOptions: o => { shared = o; o.MaxValidationFeedbackCharacters = initial; });

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.NotNull(dotnet.SourceValidation.Build);
        var expected = ValidationFeedbackAssemblyTests.LegacyFeedback(dotnet.SourceValidation, initial);
        Assert.EndsWith(expected, result.FailureReason, StringComparison.Ordinal);
        Assert.Equal("public class Sample {}", File.ReadAllText(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task RunPolicy_TimeoutDiagnosticReportsOriginalClampedBudget(int initial)
    {
        AgentOptions shared = null!;
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType == "planning.started") shared.MaxRunDurationSeconds = 600;
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new BlockingPlanner(),
            configureOptions: o => { shared = o; o.MaxRunDurationSeconds = initial; });
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, bound.Token);

        Assert.Equal(AgentRunStatus.TimedOut, result.Status);
        Assert.Contains("1 秒", result.FailureReason, StringComparison.Ordinal);
        Assert.DoesNotContain("600", result.FailureReason, StringComparison.Ordinal);
        Assert.Empty(result.Changes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunPolicy_LlmBudgetRemainsCapturedAtEntry(bool loosen)
    {
        AgentOptions shared = null!;
        var budget = new RunPolicyBudget(() => shared.MaxLlmCallsPerRun = loosen ? 2 : 1);
        var planner = new RunPolicyCallbackPlanner(async (context, token) =>
        {
            await Task.Yield();
            budget.ConsumeLlmCall();
            budget.ConsumeLlmCall();
            return await new FakePlanner().CreatePlanAsync(context, token);
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: planner, executionBudget: budget,
            configureOptions: o => { shared = o; o.MaxLlmCallsPerRun = loosen ? 1 : 2; });

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(loosen ? AgentRunStatus.MaxIterationsExceeded : AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(loosen ? 1 : 2, budget.LastLimit);
        Assert.Null(budget.GetCurrent());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunPolicy_ApprovalDiffUsesEntryLimit(bool loosen)
    {
        AgentOptions shared = null!;
        var initial = loosen ? 256 : 512;
        var developer = new RunPolicyCallbackDeveloper(async (context, token) =>
        {
            var patch = await new FakeDeveloper().CreatePatchAsync(context, token);
            patch.Changes[0].UnifiedDiff = new string('d', 200);
            return patch;
        });
        // The patch fits both admission budgets; combined Git and patch diagnostics exceed 256 characters.
        var baseSha = new string('a', 40);
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType == "validation.build.completed") shared.MaxPatchCharacters = loosen ? 512 : 256;
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, developer: developer,
            workspaceManager: new ApprovalWorkspaceManager(_root, baseSha),
            gitTool: new ApprovalCandidateGitTool(baseSha, new string('c', 40)) { WorkingDiff = new string('g', 200) },
            configureOptions: o => { shared = o; o.MaxPatchCharacters = initial; });
        var request = RunPolicyRequest();
        request.RequireHumanApproval = true;

        var result = await sut.RunAsync(request, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.AwaitingApproval, result.Status);
        var expected = new string('g', 200) + "\n" + new string('d', 200);
        Assert.Equal(BoundedText.TruncateMiddle(expected, initial), result.Approval!.Diff);
        Assert.Equal("public class Sample {}", File.ReadAllText(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunPolicy_NextRunUsesNewConfigurationWithoutInstanceLeakage(bool loosen)
    {
        AgentOptions shared = null!;
        var planner = new RunPolicyCallbackPlanner((_, _) => Task.FromResult(RunPolicyPlan(2)));
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: planner, developer: new RunPolicyDeveloper(),
            configureOptions: o => { shared = o; o.MaxPlanSteps = loosen ? 1 : 2; });
        var first = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);
        shared.MaxPlanSteps = loosen ? 2 : 1;
        var second = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(loosen ? AgentRunStatus.Failed : AgentRunStatus.Succeeded, first.Status);
        Assert.Equal(loosen ? AgentRunStatus.Succeeded : AgentRunStatus.Failed, second.Status);
        Assert.NotEqual(first.RunId, second.RunId);
    }

    [Fact]
    public async Task RunPolicy_OverlappingRunsKeepIndependentPolicies()
    {
        AgentOptions shared = null!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new RunPolicyReporter(async p =>
        {
            if (p.EventType != "planning.started") return;
            entered.TrySetResult();
            await release.Task;
        });
        var sut = CreateOrchestrator(new FakeReviewer(0), 2,
            planner: new RunPolicyCallbackPlanner((_, _) => Task.FromResult(RunPolicyPlan(2))),
            developer: new RunPolicyDeveloper(), configureOptions: o => { shared = o; o.MaxPlanSteps = 1; });
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var firstTask = sut.RunAsync(RunPolicyRequest(), blocked, bound.Token);
        AgentRunResult second;
        try
        {
            await entered.Task.WaitAsync(bound.Token);
            shared.MaxPlanSteps = 2;
            second = await sut.RunAsync(RunPolicyRequest(), bound.Token);
        }
        finally { release.TrySetResult(); }
        var first = await firstTask;

        Assert.Equal(AgentRunStatus.Succeeded, second.Status);
        Assert.Equal(AgentRunStatus.Failed, first.Status);
        Assert.Contains("上限 1", first.FailureReason, StringComparison.Ordinal);
        Assert.Empty(first.Changes);
    }

    [Theory]
    [InlineData(-1, -1, -1)]
    [InlineData(0, 0, 0)]
    [InlineData(1, 9, 9)]
    public async Task RunPolicy_ExistingFanOutClampsRemain(int maximum, int candidates, int requested)
    {
        var developer = new RunPolicyDeveloper();
        var reporter = new RunPolicyReporter();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: new StaticPlanner(RunPolicyPlan(2)), developer: developer,
            configureOptions: o => { o.MaxParallelism = maximum; o.DeveloperCandidateCount = candidates; o.MaxDeveloperCandidateCount = maximum; });
        var request = RunPolicyRequest();
        request.MaxParallelism = requested;
        request.DeveloperCandidateCount = requested;

        var result = await sut.RunAsync(request, reporter, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(2, developer.Calls);
        Assert.Equal(2, reporter.Events.Count(p => p.EventType == "development.batch.started"));
    }

    private AgentRunRequest RunPolicyRequest() => new() { Task = "Bounded orchestration policy", ProjectPath = _project };

    private static TaskPlan RunPolicyPlan(int count) => new()
    {
        Goal = "Add independent types",
        Steps = Enumerable.Range(0, count).Select(i => new TaskStep
        {
            Id = $"p{i}", Title = $"Add Type{i}", Description = $"Add type {i}", RequiredRole = "BackendDeveloper",
            AllowedPaths = [$"Type{i}.cs"], TargetFiles = [$"Type{i}.cs"], AcceptanceCriteria = ["Type exists"]
        }).ToList()
    };

    private static void SetRunPolicyOption(AgentOptions options, string name, int value)
    {
        var property = typeof(AgentOptions).GetProperty(name);
        Assert.NotNull(property);
        Assert.Equal(typeof(int), property.PropertyType);
        property.SetValue(options, value);
    }

    private sealed class RunPolicyDeveloper : IDeveloperAgent
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public async Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await Task.Yield();
            var path = context.WorkItem.TargetFiles[0];
            var existing = context.ProjectIndex.Files.SingleOrDefault(f => f.RelativePath == path);
            return new CodePatch
            {
                WorkItemId = context.WorkItem.Id, AuthorRole = context.WorkItem.RequiredRole, Summary = "Add bounded type",
                Changes = [new FilePatch
                {
                    FilePath = path, Operation = existing is null ? PatchOperation.Create : PatchOperation.Update,
                    OriginalContent = existing?.Content, OriginalContentHash = existing?.ContentHash,
                    NewContent = $"public class {Path.GetFileNameWithoutExtension(path)} {{}}", Reason = "Bounded work"
                }]
            };
        }
    }

    private sealed class RunPolicyCallbackDeveloper(Func<DeveloperContext, CancellationToken, Task<CodePatch>> callback) : IDeveloperAgent
    {
        public int Calls { get; private set; }
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return callback(context, cancellationToken);
        }
    }

    private sealed class RunPolicyCallbackPlanner(Func<PlannerContext, CancellationToken, Task<TaskPlan>> callback) : IPlannerAgent
    {
        public Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken) => callback(context, cancellationToken);
    }

    private sealed class RunPolicyReporter : IAgentRunProgressReporter
    {
        private readonly Func<AgentRunProgress, Task> _callback;
        public List<AgentRunProgress> Events { get; } = [];
        public RunPolicyReporter(Action<AgentRunProgress>? callback = null) =>
            _callback = p => { callback?.Invoke(p); return Task.CompletedTask; };
        public RunPolicyReporter(Func<AgentRunProgress, Task> callback) => _callback = callback;
        public async ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken)
        {
            lock (Events) Events.Add(progress);
            await _callback(progress);
        }
    }

    private sealed class RunPolicySourceFailureDotnet(string sourcePath) : IDotnetTool
    {
        public ValidationSummary SourceValidation { get; } = new();
        public async Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken)
        {
            var result = await new SuccessfulDotnetTool().RestoreAsync(projectPath, cancellationToken);
            if (projectPath == sourcePath) SourceValidation.Restore = result;
            return result;
        }
        public async Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken)
        {
            if (projectPath != sourcePath) return await new SuccessfulDotnetTool().BuildAsync(projectPath, cancellationToken);
            return SourceValidation.Build = new CommandResult
            {
                Status = CommandExecutionStatus.Failed, ExitCode = 1, StandardOutput = new string('f', 1000),
                StandardError = "Sample.cs(1): source verification failure"
            };
        }
        public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken) =>
            new SuccessfulDotnetTool().TestAsync(projectPath, cancellationToken);
    }

    private sealed class RunPolicyBudget(Action? onBegin = null) : IAgentExecutionBudget
    {
        private readonly AgentExecutionBudget _inner = new();
        public int LastLimit { get; private set; }
        public IDisposable BeginRun(Guid runId, int maxLlmCalls)
        {
            LastLimit = maxLlmCalls;
            onBegin?.Invoke();
            return _inner.BeginRun(runId, maxLlmCalls);
        }
        public void ConsumeLlmCall() => _inner.ConsumeLlmCall();
        public AgentExecutionBudgetSnapshot? GetCurrent() => _inner.GetCurrent();
    }
}
