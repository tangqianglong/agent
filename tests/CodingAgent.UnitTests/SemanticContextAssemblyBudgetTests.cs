using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Projects;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class SemanticContextAssemblyBudgetTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> OversizedSemanticInputs()
    {
        foreach (var role in new[] { "Planner", "Developer", "Reviewer", "PatchJudge" })
            foreach (var field in new[] { "qualified-name", "interfaces", "base-types" })
                yield return [role, field];
        foreach (var field in new[] { "summary", "frameworks", "project-references", "packages" })
            yield return ["Planner", field];
        foreach (var role in new[] { "Developer", "Reviewer", "PatchJudge" })
            foreach (var field in new[] { "call-name", "inbound-name" })
                yield return [role, field];
    }

    [Theory]
    [MemberData(nameof(OversizedSemanticInputs))]
    public void OversizeIsRejectedWithoutMaterializingSemanticText(string role, string field)
    {
        const int limit = 8192;
        const long ceiling = 524288;
        var index = Fixture();
        var longText = new string('X', 600_000);
        var members = Enumerable.Repeat(new string('I', 128), 4096).ToList();
        switch (field)
        {
            case "qualified-name": index.Symbols[0].QualifiedName = longText; break;
            case "interfaces": index.Symbols[0].Interfaces = members; break;
            case "base-types": index.Symbols[0].BaseTypes = members; break;
            case "summary": index.SemanticSummary = longText; break;
            case "frameworks": index.Projects[0].TargetFrameworks = members; break;
            case "project-references": index.Projects[0].ProjectReferences = members; break;
            case "packages": index.Projects[0].PackageReferences = [new() { Name = longText, Version = longText }]; break;
            case "call-name": index.CallGraph[0].CalleeQualifiedName = longText; break;
            case "inbound-name": index.SymbolReferences[0].TargetQualifiedName = longText; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
        var client = new RecordingClient();
        var gate = new AgentPromptMemoryGate(limit);
        var invoke = CreateInvocation(role, index, limit, client, gate);
        // The pre-owned input, fixture setup, warmup and assertions are outside the interval.
        _ = ObserveFailure(invoke);
        _ = ObserveFailure(invoke);
        var thread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = ObserveFailure(invoke);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        Assert.Contains("硬上限", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);
        output.WriteLine($"SEMANTIC465_ALLOCATION role={role} field={field} allocated={allocated} ceiling={ceiling}");
        Assert.True(allocated <= ceiling, $"Semantic assembly allocated {allocated}; fixed ceiling={ceiling}.");
    }

    [Theory]
    [InlineData("Planner", "en-US")]
    [InlineData("Planner", "tr-TR")]
    [InlineData("Planner", "ar-SA")]
    [InlineData("Developer", "en-US")]
    [InlineData("Developer", "tr-TR")]
    [InlineData("Developer", "ar-SA")]
    [InlineData("Reviewer", "en-US")]
    [InlineData("Reviewer", "tr-TR")]
    [InlineData("Reviewer", "ar-SA")]
    [InlineData("PatchJudge", "en-US")]
    [InlineData("PatchJudge", "tr-TR")]
    [InlineData("PatchJudge", "ar-SA")]
    public async Task AdmittedPromptPreservesLegacyTextAndExactBoundary(string role, string cultureName)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            var index = Fixture();
            // Planner may legitimately omit optional file listings to fit a smaller budget.
            // Use a semantic-only index so the tested one-character boundary is mandatory text.
            if (role == "Planner") index.Files.Clear();
            var oracle = role == "Planner"
                ? Round465SemanticContextOracle.FormatOverview(index)
                : Round465SemanticContextOracle.FormatForFiles(index, ["src/Target.cs"]);
            var client = new RecordingClient();
            var gate = new AgentPromptMemoryGate(100_000);
            await CreateInvocation(role, index, 100_000, client, gate)();
            Assert.Equal(1, client.Calls);
            var prompt = client.Prompt;
            Assert.Contains(oracle + Environment.NewLine, prompt, StringComparison.Ordinal);
            Assert.Equal(0, gate.ReservedCharacters);
            output.WriteLine($"SEMANTIC465_PROMPT role={role} culture={cultureName} length={prompt.Length} sha256={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)))}");
            var exactClient = new RecordingClient();
            await CreateInvocation(role, index, prompt.Length, exactClient, gate)();
            Assert.Equal(1, exactClient.Calls);
            Assert.Equal(prompt, exactClient.Prompt);
            var rejectedClient = new RecordingClient();
            var error = ObserveFailure(CreateInvocation(role, index, prompt.Length - 1, rejectedClient, gate));
            Assert.Contains(role == "PatchJudge" ? "Prompt 预算" : "硬上限", error.Message, StringComparison.Ordinal);
            Assert.Equal(0, rejectedClient.Calls);
            Assert.Equal(0, gate.ReservedCharacters);
        }
        finally { CultureInfo.CurrentCulture = originalCulture; }
    }

    [Theory]
    [InlineData("Planner")]
    [InlineData("Developer")]
    [InlineData("Reviewer")]
    [InlineData("PatchJudge")]
    public void EmptySemanticGraphStillRejectsInsufficientPromptBudget(string role)
    {
        var client = new RecordingClient();
        var gate = new AgentPromptMemoryGate(1);
        var error = ObserveFailure(CreateInvocation(role, new ProjectIndex(), 1, client, gate));
        Assert.Contains("硬上限", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, gate.ReservedCharacters);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(500, 300)]
    [InlineData(-1, -1)]
    public void FormatterKeepsLegacySelectionOrderingAndSeparators(int symbols, int edges)
    {
        var index = Fixture();
        index.Symbols.Add(new() { Id = "T:Other", Name = "Other", Kind = "Method", RelativePath = "src/Target.cs", Line = 3 });
        index.Symbols.Add(new() { Id = "T:First", Name = "First", Kind = "Record", QualifiedName = "First", RelativePath = "src/A.cs", Line = 1 });
        index.CallGraph.Add(index.CallGraph[0]);
        index.CallGraph.Add(new() { CallerSymbolId = "unknown", CalleeSymbolId = "unknown", RelativePath = "src/Other.cs" });
        var paths = new[] { "src\\Target.cs", "SRC/Target.cs" };
        Assert.Equal(Round465SemanticContextOracle.FormatOverview(index, symbols), ProjectSemanticContextFormatter.FormatOverview(index, symbols));
        Assert.Equal(Round465SemanticContextOracle.FormatForFiles(index, paths, edges), ProjectSemanticContextFormatter.FormatForFiles(index, paths, edges));
    }

    private static InvalidOperationException ObserveFailure(Func<Task> invoke)
    {
        try
        {
            var task = invoke();
            if (!task.IsCompleted) throw new Xunit.Sdk.XunitException("Allocation fixture must complete synchronously.");
            task.GetAwaiter().GetResult();
        }
        catch (InvalidOperationException error) { return error; }
        throw new Xunit.Sdk.XunitException("Expected fail-closed prompt rejection.");
    }

    private static Func<Task> CreateInvocation(string role, ProjectIndex index, int limit, RecordingClient client, AgentPromptMemoryGate gate)
    {
        var options = new AgentOptions { MaxAgentPromptCharacters = limit, ReviewerFanOut = 1 };
        var step = new TaskStep { Id = "step-1", Title = "Update target", Description = "Change target", Module = "Core", TargetFiles = ["src/Target.cs"], AllowedPaths = ["src/**"], AcceptanceCriteria = ["Builds"] };
        var plan = new TaskPlan { Goal = "goal", Steps = [step] };
        var patch = new CodePatch { WorkItemId = step.Id, Changes = [new() { FilePath = "src/Target.cs", Operation = PatchOperation.Update }] };
        return role switch
        {
            "Planner" => () => new PlannerAgent(client, options, gate).CreatePlanAsync(new("requirement", index, []), CancellationToken.None),
            "Developer" => () => new DeveloperAgent(client, options, null, null, gate).CreatePatchAsync(new(step, plan, index, null, null), CancellationToken.None),
            "Reviewer" => () => new ReviewerAgent(client, options, gate).ReviewAsync(new("requirement", plan, step, patch, index), CancellationToken.None),
            "PatchJudge" => () => new PatchJudgeAgent(client, options, gate).SelectBestAsync(new("requirement", plan, step, index, [new() { CandidateId = "candidate-1", Patch = patch }], null, null), CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
    }

    private static ProjectIndex Fixture() => new()
    {
        Summary = "fixture",
        SemanticSummary = "Semantic fixture\n多语言 e\u0301 😀",
        Files = [new() { RelativePath = "src/Target.cs", Extension = ".cs", Content = "class Target {}", ContentHash = "hash", Size = 15 }],
        Projects = [new() { RelativePath = "src/Core.csproj", TargetFrameworks = ["net10.0", "net9.0"], ProjectReferences = ["../Shared.csproj", ""], PackageReferences = [new() { Name = "PackageA", Version = "1.0" }, new() { Name = "PackageB", Version = "2.0" }] }],
        Symbols = [new() { Id = "T:Target", Name = "Target", QualifiedName = "Example.Target", Kind = "Class", RelativePath = "src/Target.cs", Line = 12, Interfaces = ["ISecond", "IFirst"], BaseTypes = ["Base", "Other"] }],
        CallGraph = [new() { CallerSymbolId = "T:Target", CalleeSymbolId = "M:Other", CallerQualifiedName = "Example.Target.Run", CalleeQualifiedName = "Other.Run", RelativePath = "src/Target.cs", Line = 23 }],
        SymbolReferences = [new() { TargetSymbolId = "T:Target", TargetQualifiedName = "Example.Target", SourceSymbolId = "T:Consumer", ReferenceKind = "TypeUsage", RelativePath = "src/Consumer.cs", Line = 31 }]
    };

    private sealed class RecordingClient : IAgentJsonClient
    {
        public int Calls { get; private set; }
        public string Prompt { get; private set; } = "";
        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Calls++;
            Prompt = userPrompt;
            object result = typeof(T) == typeof(TaskPlan) ? new TaskPlan()
                : typeof(T) == typeof(CodePatch) ? new CodePatch()
                : typeof(T) == typeof(ReviewResult) ? new ReviewResult { Approved = true }
                : typeof(T) == typeof(PatchJudgeDecision) ? new PatchJudgeDecision { SelectedCandidateId = "candidate-1" }
                : throw new InvalidOperationException("Unexpected LLM type.");
            return Task.FromResult((T)result);
        }
    }
}
