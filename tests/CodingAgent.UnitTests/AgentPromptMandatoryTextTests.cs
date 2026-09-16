using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class AgentPromptMandatoryTextTests
{
    private const int LargeCharacters = 4 * 1024 * 1024;
    private const long AllocationCeiling = 512 * 1024;
    private static readonly string[] Roles = ["Planner", "Reviewer", "Developer", "PatchJudge"];

    private static IEnumerable<(string Role, string Field)> Fields()
    {
        foreach (var field in new[] { "requirement", "index-summary" }) yield return ("Planner", field);
        foreach (var field in new[] { "requirement", "goal", "title", "description", "allowed", "criteria" }) yield return ("Reviewer", field);
        foreach (var field in new[] { "goal", "strategy", "role", "title", "description", "module", "allowed", "targets", "criteria", "feedback" }) yield return ("Developer", field);
        foreach (var field in new[] { "requirement", "goal", "title", "description", "allowed", "targets", "criteria", "feedback" }) yield return ("PatchJudge", field);
    }

    public static IEnumerable<object[]> OversizedFields() =>
        from item in Fields() from unicode in new[] { false, true }
        select new object[] { item.Role, item.Field, unicode };

    public static IEnumerable<object[]> OversizedJoins() =>
        from item in Fields() where item.Field is "allowed" or "targets" or "criteria"
        from unicode in new[] { false, true }
        select new object[] { item.Role, item.Field, unicode };

    [Theory]
    [MemberData(nameof(OversizedFields))]
    public void MandatoryText_RejectsLargeFieldBeforeCopying(string role, string field, bool unicode)
    {
        // Input ownership precedes measurement. This is current-thread incremental managed
        // allocation, not index/input construction, retained heap size or a process RSS limit.
        var scenario = new Scenario(role);
        scenario.SetField(field, new string(unicode ? '中' : 'x', LargeCharacters));
        AssertBoundedRejection(scenario);
    }

    [Theory]
    [MemberData(nameof(OversizedJoins))]
    public void MandatoryText_RejectsAggregateJoinBeforeMaterializingIt(string role, string field, bool unicode)
    {
        var scenario = new Scenario(role);
        // Each entry fits; only their cumulative joined length is oversized. Reuse owned
        // strings so the probe measures join/append behavior rather than input creation.
        var values = Enumerable.Repeat(new string(unicode ? '中' : 'x', 1024), 4096).ToList();
        scenario.SetList(field, values);
        AssertBoundedRejection(scenario);
    }

    private static void AssertBoundedRejection(Scenario scenario)
    {
        scenario.Options.ReviewerFanOut = 4;
        Assert.IsType<InvalidOperationException>(scenario.Invoke());
        scenario.Reset();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = scenario.Invoke();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsType<InvalidOperationException>(error);
        Assert.Empty(scenario.Client.Prompts);
        AssertReservation(scenario);
        Assert.InRange(allocated, 0, AllocationCeiling);
    }

    public static IEnumerable<object[]> AcceptedShapes() =>
        from role in Roles from shape in new[] { "ascii", "unicode", "empty", "null-elements" }
        select new object[] { role, shape };

    [Theory]
    [MemberData(nameof(AcceptedShapes))]
    public void MandatoryText_AcceptedPrefixBytesAndOperationStayUnchanged(string role, string shape)
    {
        var scenario = new Scenario(role);
        var text = shape switch { "unicode" => "中文 😀\r\nline2", "empty" => "", _ => "plain-text" };
        scenario.Requirement = text;
        scenario.Plan.Goal = text;
        scenario.Index.Summary = text;
        scenario.Step.Title = text;
        scenario.Step.Description = text;
        scenario.Step.Module = text;
        scenario.Step.RequiredRole = text;
        scenario.Strategy = text;
        scenario.Feedback = "validation\r\noutput";
        scenario.Step.AllowedPaths = shape == "empty" ? [] : ["src/**", text];
        scenario.Step.AcceptanceCriteria = shape == "empty" ? [] : ["first", text, "last"];
        if (shape == "null-elements")
        {
            scenario.Requirement = null!;
            scenario.Plan.Goal = null!;
            scenario.Index.Summary = null!;
            scenario.Step.Title = null!;
            scenario.Step.Description = null!;
            scenario.Step.Module = null!;
            scenario.Step.RequiredRole = null!;
            scenario.Strategy = null;
            scenario.CandidateId = null;
            scenario.Step.AllowedPaths = ["src/**", null!, ""];
            scenario.Step.AcceptanceCriteria = [null!, "middle", ""];
        }
        Assert.Null(scenario.Invoke());
        Assert.StartsWith(scenario.ExpectedPrefix(), Assert.Single(scenario.Client.Prompts), StringComparison.Ordinal);
        Assert.Equal(scenario.ExpectedOperation(), Assert.Single(scenario.Client.Operations));
        AssertReservation(scenario);
    }

    public static IEnumerable<object[]> WholePromptBoundaries() =>
        from role in Roles from unicode in new[] { false, true } from delta in new[] { -1, 0, 1 }
        select new object[] { role, unicode, delta };

    [Theory]
    [MemberData(nameof(WholePromptBoundaries))]
    public void MandatoryText_FinalWholePromptCountsUtf16AndNewlines(string role, bool unicode, int delta)
    {
        var scenario = new Scenario(role);
        scenario.SetField(role == "Planner" ? "requirement" : "title", new string(unicode ? '中' : 'a', 63) + "😀");
        Assert.Null(scenario.Invoke());
        var original = Assert.Single(scenario.Client.Prompts);
        scenario.Options.MaxAgentPromptCharacters = original.Length + delta;
        scenario.Reset();
        var error = scenario.Invoke();
        if (delta < 0)
        {
            Assert.IsType<InvalidOperationException>(error);
            Assert.Empty(scenario.Client.Prompts);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(original, Assert.Single(scenario.Client.Prompts));
        }
        AssertReservation(scenario);
    }

    public static IEnumerable<object[]> MinimumLimits() =>
        from role in Roles from limit in new[] { -20, 0, 1 } select new object[] { role, limit };

    [Theory]
    [MemberData(nameof(MinimumLimits))]
    public void MandatoryText_NonpositiveLimitsStillRejectWithoutDispatch(string role, int limit)
    {
        var scenario = new Scenario(role);
        scenario.Options.MaxAgentPromptCharacters = limit;
        Assert.IsType<InvalidOperationException>(scenario.Invoke());
        Assert.Empty(scenario.Client.Prompts);
        AssertReservation(scenario);
    }

    public static IEnumerable<object[]> FailurePaths() =>
        from role in Roles from kind in new[] { "admission", "cancellation", "model" }
        select new object[] { role, kind };

    [Theory]
    [MemberData(nameof(FailurePaths))]
    public void MandatoryText_AdmissionCancellationAndModelFailuresKeepLeaseSemantics(string role, string kind)
    {
        var scenario = new Scenario(role);
        var failure = new IOException("unchanged failure");
        using var cancellation = new CancellationTokenSource();
        if (kind == "admission") scenario.Gate.Failure = failure;
        if (kind == "model") scenario.Client.Failure = failure;
        if (kind == "cancellation") { cancellation.Cancel(); scenario.Gate.Cancel = true; }
        var error = scenario.Invoke(cancellation.Token);
        if (kind == "cancellation")
            Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else Assert.Same(failure, error);
        Assert.Equal(1, scenario.Gate.Acquires);
        Assert.Equal(kind == "model" ? 1 : 0, scenario.Gate.Disposals);
        Assert.Equal(kind == "model" ? 1 : 0, scenario.Client.Prompts.Count);
        Assert.Equal(cancellation.Token, scenario.Gate.LastToken);
    }

    [Theory]
    [InlineData("Developer", null)]
    [InlineData("Developer", "")]
    [InlineData("Developer", " \t\n")]
    [InlineData("Developer", "details")]
    [InlineData("PatchJudge", null)]
    [InlineData("PatchJudge", "")]
    [InlineData("PatchJudge", " \t\n")]
    [InlineData("PatchJudge", "details")]
    public void MandatoryText_FeedbackPresenceAndDeveloperIdentityStayUnchanged(string role, string? feedback)
    {
        var scenario = new Scenario(role) { Feedback = feedback };
        Assert.Null(scenario.Invoke());
        var prompt = Assert.Single(scenario.Client.Prompts);
        var header = role == "Developer" ? "验证失败输出：" : "自动验证反馈（数据）：";
        if (string.IsNullOrWhiteSpace(feedback)) Assert.DoesNotContain(header, prompt, StringComparison.Ordinal);
        else Assert.Contains(header + Environment.NewLine + feedback + Environment.NewLine, prompt, StringComparison.Ordinal);
        Assert.Equal(scenario.ExpectedOperation(), Assert.Single(scenario.Client.Operations));
        AssertReservation(scenario);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(7)]
    public void MandatoryText_ReviewerFanOutAndReservationWeightsStayUnchanged(int fanOut)
    {
        var scenario = new Scenario("Reviewer");
        scenario.Options.ReviewerFanOut = fanOut;
        Assert.Null(scenario.Invoke());
        Assert.Equal(Math.Clamp(fanOut, 1, 4), scenario.Client.Prompts.Count);
        Assert.Single(scenario.Client.Prompts.Distinct(StringComparer.Ordinal));
        Assert.Equal(Math.Clamp(fanOut, 1, 4), scenario.Client.Operations.Distinct().Count());
        AssertReservation(scenario);
    }

    private static void AssertReservation(Scenario scenario)
    {
        Assert.Equal(1, scenario.Gate.Acquires);
        Assert.Equal(1, scenario.Gate.Disposals);
        Assert.Equal(scenario.Options.MaxAgentPromptCharacters *
            (scenario.Role == "Reviewer" ? Math.Clamp(scenario.Options.ReviewerFanOut, 1, 4) : 1), scenario.Gate.LastWeight);
    }

    private sealed class Scenario(string role)
    {
        public string Role { get; } = role;
        public string Requirement { get; set; } = "requirement";
        public TaskStep Step { get; } = new() { Id = "step", Title = "work", Description = "implement", Module = "module", RequiredRole = "Developer", AllowedPaths = ["src/**"], AcceptanceCriteria = ["first", "last"] };
        public TaskPlan Plan { get; } = new() { Goal = "goal" };
        public ProjectIndex Index { get; } = new() { Summary = "index" };
        public CodePatch Patch { get; } = new() { WorkItemId = "step", Summary = "unchanged" };
        public string? Strategy { get; set; } = "minimal";
        public string? CandidateId { get; set; } = "candidate";
        public string? Feedback { get; set; }
        public AgentOptions Options { get; } = new() { MaxAgentPromptCharacters = 4096, ReviewerFanOut = 1 };
        public Client Client { get; } = new();
        public Gate Gate { get; } = new();
        public void SetField(string field, string text)
        {
            switch (field)
            {
                case "requirement": Requirement = text; break;
                case "index-summary": Index.Summary = text; break;
                case "goal": Plan.Goal = text; break;
                case "title": Step.Title = text; break;
                case "description": Step.Description = text; break;
                case "module": Step.Module = text; break;
                case "role": Step.RequiredRole = text; break;
                case "strategy": Strategy = text; break;
                case "feedback": Feedback = text; break;
                default: SetList(field, [text]); break;
            }
        }
        public void SetList(string field, List<string> values)
        {
            if (field == "allowed") Step.AllowedPaths = values;
            else if (field == "criteria") Step.AcceptanceCriteria = values;
            else if (field == "targets") Step.TargetFiles = values;
            else throw new ArgumentException("Unknown list field.", nameof(field));
        }
        public Exception? Invoke(CancellationToken token = default)
        {
            Plan.Steps = [Step];
            Task task = Role switch
            {
                "Planner" => new PlannerAgent(Client, Options, Gate).CreatePlanAsync(new PlannerContext(Requirement, Index, []), token),
                "Reviewer" => new ReviewerAgent(Client, Options, Gate).ReviewAsync(new ReviewerContext(Requirement, Plan, Step, Patch, Index), token),
                "Developer" => new DeveloperAgent(Client, Options, null, null, Gate).CreatePatchAsync(new DeveloperContext(Step, Plan, Index, null, Feedback, CandidateId, Strategy), token),
                _ => new PatchJudgeAgent(Client, Options, Gate).SelectBestAsync(new PatchJudgeContext(Requirement, Plan, Step, Index,
                    [new PatchCandidate { CandidateId = "candidate", Patch = Patch }], null, Feedback), token)
            };
            Assert.True(task.IsCompleted, "Probe must stay on the measured thread; no pending collaborator is allowed.");
            return Record.Exception(task.GetAwaiter().GetResult);
        }
        public void Reset() { Client.Prompts.Clear(); Client.Operations.Clear(); Gate.Acquires = Gate.Disposals = 0; }
        public LlmOperationContext ExpectedOperation() => Role switch
        {
            "Planner" => LlmOperationContext.PlannerCreatePlan,
            "Reviewer" => LlmOperationContextFactory.Reviewer("step", LlmOperationContextFactory.ReviewerPatchIdentity("step", Patch), "CorrectnessArchitect"),
            "Developer" => LlmOperationContextFactory.DeveloperPatch("step", CandidateId, false, !string.IsNullOrWhiteSpace(Feedback)),
            _ => LlmOperationContextFactory.PatchJudge("step", ["candidate"])
        };
        public string ExpectedPrefix()
        {
            var lines = Role switch
            {
                "Planner" => new[] { "用户需求：", Requirement, "\n项目索引摘要：", Index.Summary },
                "Reviewer" => ["用户需求：" + Requirement, "计划目标：" + Plan.Goal, $"当前工作项：{Step.Id} - {Step.Title}",
                    "当前工作项描述：" + Step.Description, "当前工作项验收标准：" + string.Join("；", Step.AcceptanceCriteria),
                    "当前工作项允许路径：" + string.Join(", ", Step.AllowedPaths), "其他工作项（仅用于识别职责边界，不得要求当前补丁实现）："],
                "Developer" => ["总体目标：" + Plan.Goal, "工作项 ID：" + Step.Id, "候选 ID：" + (CandidateId ?? "single"),
                    "候选策略：" + (Strategy ?? "遵循最小安全变更"), "角色：" + Step.RequiredRole, "标题：" + Step.Title,
                    "描述：" + Step.Description, "模块：" + Step.Module, "允许路径：" + string.Join(", ", Step.AllowedPaths),
                    "目标文件：" + string.Join(", ", Step.TargetFiles), "验收标准：" + string.Join("；", Step.AcceptanceCriteria)],
                _ => ["总体目标：" + Requirement, "计划目标：" + Plan.Goal, $"工作项：{Step.Id} / {Step.Title}",
                    "工作项描述：" + Step.Description, "允许路径：" + string.Join(", ", Step.AllowedPaths),
                    "目标文件：" + string.Join(", ", Step.TargetFiles), "验收标准：" + string.Join("；", Step.AcceptanceCriteria)]
            };
            return string.Join(Environment.NewLine, lines) + Environment.NewLine;
        }
    }

    private sealed class Client : IAgentJsonClient
    {
        public List<string> Prompts { get; } = [];
        public List<LlmOperationContext> Operations { get; } = [];
        public Exception? Failure { get; set; }
        public Task<T> CompleteAsync<T>(string system, string user, CancellationToken token) => throw new NotSupportedException();
        public Task<T> CompleteAsync<T>(LlmOperationContext operation, AgentModelPurpose purpose, string system, string user, CancellationToken token)
        {
            Prompts.Add(user); Operations.Add(operation);
            if (Failure is not null) return Task.FromException<T>(Failure);
            object result = typeof(T) == typeof(TaskPlan) ? new TaskPlan() : typeof(T) == typeof(CodePatch) ? new CodePatch()
                : typeof(T) == typeof(PatchJudgeDecision) ? new PatchJudgeDecision { SelectedCandidateId = "candidate" }
                : new ReviewResult { Approved = true, Summary = "accepted" };
            return Task.FromResult((T)result);
        }
    }

    private sealed class Gate : IAgentPromptMemoryGate
    {
        public int Acquires, Disposals, LastWeight;
        public CancellationToken LastToken;
        public Exception? Failure;
        public bool Cancel;
        public ValueTask<IDisposable> AcquireAsync(int weight, CancellationToken token)
        {
            Acquires++; LastWeight = weight; LastToken = token;
            if (Cancel) return ValueTask.FromCanceled<IDisposable>(token);
            if (Failure is not null) return ValueTask.FromException<IDisposable>(Failure);
            return ValueTask.FromResult<IDisposable>(new Lease(this));
        }
        private sealed class Lease(Gate owner) : IDisposable { public void Dispose() => owner.Disposals++; }
    }
}
