using System.Globalization;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Projects;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class SemanticCallGraphDeduplicationTests(ITestOutputHelper output)
{
    private const string SelectedPath = "Target.cs";
    private const int PromptLimit = 50_000;

    [Theory]
    [InlineData(256, 1)] [InlineData(256, 4)]
    [InlineData(768, 1)] [InlineData(768, 4)]
    public async Task SourceDerivedDuplicateEdgesDoNotMaterializeWholeKeys(int namespaceLength, int fanOut)
    {
        const int repetitions = 2048;
        const long ceiling = 524_288;
        var source = "namespace " + new string('N', namespaceLength) + "; class C { static void G() {} static void F() { " +
            string.Concat(Enumerable.Repeat("G();", repetitions)) + " } }";
        using var fixture = new SourceFixture(source);
        var options = new AgentOptions { MaxAgentPromptCharacters = PromptLimit, ReviewerFanOut = fanOut };
        Assert.True(Encoding.UTF8.GetByteCount(source) < options.MaxIndexFileBytes);
        Assert.True(source.Length < options.MaxSemanticSourceCharacters);
        var index = new ProjectIndex { ProjectPath = fixture.Root, Files = [new()
        {
            RelativePath = SelectedPath, Extension = ".cs", Content = source,
            ContentHash = TextContentHasher.Compute(source), Size = Encoding.UTF8.GetByteCount(source)
        }] };
        // Use the real no-follow read, content/size admission and Roslyn extraction, not a hand-built graph.
        await new RoslynProjectAnalyzer(options).EnrichAsync(index, CancellationToken.None);
        Assert.DoesNotContain(index.Diagnostics, item => item.Severity == "Error");
        Assert.Equal(repetitions, index.CallGraph.Count);
        Assert.Single(index.CallGraph.Select(LegacyKey).Distinct(StringComparer.Ordinal));
        Assert.True(index.SymbolReferences.Count <= options.MaxSemanticReferences);
        var expected = Round465SemanticContextOracle.FormatForFiles(index, [SelectedPath]);
        Assert.True(expected.Length < PromptLimit / 2);
        var context = Context(index);
        var operation = LlmOperationContextFactory.ReviewerPatchIdentity(context.WorkItem.Id, context.Patch);
        var client = new Client();
        var gate = new AgentPromptMemoryGate(PromptLimit * fanOut);
        var sut = new ReviewerAgent(client, options, gate);
        for (var i = 0; i < 2; i++) Complete(sut, context);
        client.Calls.Clear();
        var thread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = Complete(sut, context);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        Assert.True(result.Approved);
        Assert.Equal(fanOut, client.Calls.Count);
        var roles = new[] { "CorrectnessArchitect", "SecurityReviewer", "PerformanceReviewer", "TestReliabilityReviewer" };
        for (var i = 0; i < fanOut; i++)
        {
            Assert.Equal(LlmOperationContextFactory.Reviewer("step", operation, roles[i]), client.Calls[i].Operation);
            Assert.Equal(AgentModelPurpose.Reviewing, client.Calls[i].Purpose);
            Assert.Equal(CancellationToken.None, client.Calls[i].Token);
            Assert.Contains(expected + Environment.NewLine, client.Calls[i].Prompt, StringComparison.Ordinal);
            Assert.True(client.Calls[i].Prompt.Length <= PromptLimit);
        }
        Assert.Single(client.Calls.Select(call => call.Prompt).Distinct(StringComparer.Ordinal));
        Assert.Equal(0, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);
        output.WriteLine($"SEMANTIC728_ALLOCATION namespace={namespaceLength} fanOut={fanOut} bytes={allocated} ceiling={ceiling}");
        Assert.True(allocated <= ceiling, $"Source-derived duplicate edge keys allocated {allocated}; fixed ceiling={ceiling}.");
    }

    public static IEnumerable<object[]> SplitCases()
    {
        foreach (var boundary in new[] { 0, 1, 62, 63, 64, 65, 127, 128 })
        foreach (var token in new[] { "ascii", "delimiter", "nul", "high", "low", "pair", "combining" })
            yield return [boundary, token];
    }

    [Theory]
    [MemberData(nameof(SplitCases))]
    public void LegacyDelimiterAliasesRemainEqualAcrossChunkAndUtf16Boundaries(int boundary, string token)
    {
        var middle = token switch
        {
            "ascii" => "X", "delimiter" => "|", "nul" => "\0", "high" => "\uD800",
            "low" => "\uDC00", "pair" => "\U0001F600", "combining" => "e\u0301",
            _ => throw new ArgumentOutOfRangeException(nameof(token))
        };
        var prefix = new string('p', boundary);
        var first = Edge(prefix + middle + "|b", "c", "path", 7, "first");
        var second = Edge(prefix + middle, "b|c", "path", 7, "second");
        Assert.Equal(LegacyKey(first), LegacyKey(second));
        var actual = Compare([first, second], 300);
        Assert.Contains("- CALL first -> destination", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("- CALL second -> destination", actual, StringComparison.Ordinal);
    }

    public static IEnumerable<object[]> FieldCases()
    {
        foreach (var culture in new[] { "en-US", "tr-TR", "ar-SA", "custom" })
        foreach (var kind in new[] { "same", "caller-case", "callee-case", "path-case", "slash", "line", "null-caller", "null-callee", "null-path", "empty", "unicode", "path-alias", "line-alias" })
            yield return [culture, kind];
    }

    [Theory]
    [MemberData(nameof(FieldCases))]
    public void FieldCultureNullAndSeparatorPoliciesMatchExactLegacyKey(string culture, string kind)
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = Culture(culture);
            var first = Edge("Caller", "Callee", "path", -7, "first");
            var second = Edge("Caller", "Callee", "path", -7, "second");
            switch (kind)
            {
                case "same": break;
                case "caller-case": second.CallerSymbolId = "caller"; break;
                case "callee-case": second.CalleeSymbolId = "callee"; break;
                case "path-case": second.RelativePath = "PATH"; break;
                case "slash": first.RelativePath = "a/b"; second.RelativePath = "a\\b"; break;
                case "line": second.Line = int.MinValue; break;
                case "null-caller": first.CallerSymbolId = null!; second.CallerSymbolId = ""; break;
                case "null-callee": first.CalleeSymbolId = null!; second.CalleeSymbolId = ""; break;
                case "null-path": first.RelativePath = null!; second.RelativePath = ""; break;
                case "empty": first.CallerSymbolId = ""; second.CalleeSymbolId = ""; break;
                case "unicode": first.CalleeSymbolId = "\u00e9"; second.CalleeSymbolId = "e\u0301"; break;
                case "path-alias": first.CalleeSymbolId = "Callee|x"; second.RelativePath = "x|path"; break;
                case "line-alias": second.RelativePath = "path|neg"; second.Line = 7; break;
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
            var actual = Compare([first, second], 300);
            Assert.Contains("- CALL first -> destination", actual, StringComparison.Ordinal);
            Assert.Equal(LegacyKey(first) != LegacyKey(second), actual.Contains("- CALL second -> destination", StringComparison.Ordinal));
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    public static IEnumerable<object[]> SelectionCases()
    {
        foreach (var culture in new[] { "en-US", "tr-TR", "ar-SA", "custom" })
        foreach (var maximum in new[] { -1, 0, 1, 2, 3, 300 }) yield return [culture, maximum];
    }

    [Theory]
    [MemberData(nameof(SelectionCases))]
    public void FirstOccurrenceOrderSelectionAndExactTextBudgetAreUnchanged(string culture, int maximum)
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = Culture(culture);
            var edges = new[]
            {
                Edge("caller", "callee", "path", int.MaxValue, "first"),
                Edge("caller", "callee", "path", int.MaxValue, "duplicate"),
                Edge("caller", "callee", "path", int.MinValue, "second"),
                Edge("caller", "other", "path", 0, "third")
            };
            Compare(edges, maximum);
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Theory]
    [InlineData(-1)] [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void TakeDoesNotInspectPoisonTailAfterEnoughDistinctEdges(int maximum)
    {
        var first = Edge("caller", "callee", SelectedPath, 1, "first");
        var second = Edge("caller", "callee", SelectedPath, 2, "second");
        var index = new ProjectIndex { CallGraph = [first, first, second, null!] };
        Assert.Equal(Round465SemanticContextOracle.FormatForFiles(index, [SelectedPath], maximum),
            ProjectSemanticContextFormatter.FormatForFiles(index, [SelectedPath], maximum));
    }

    private static string Compare(ProjectCallEdge[] edges, int maximum)
    {
        var index = new ProjectIndex
        {
            CallGraph = edges.ToList(),
            Symbols = edges.Select((edge, i) => new ProjectSymbolEntry
            {
                Id = edge.CallerSymbolId, RelativePath = SelectedPath, QualifiedName = "selected-" + i, Kind = "Method", Line = i
            }).ToList(),
            SymbolReferences = [new() { TargetSymbolId = edges[0].CallerSymbolId, RelativePath = "Inbound.cs", TargetQualifiedName = "target", Line = 8 }]
        };
        var expected = Round465SemanticContextOracle.FormatForFiles(index, [SelectedPath], maximum);
        var actual = ProjectSemanticContextFormatter.FormatForFiles(index, [SelectedPath], maximum, expected.Length);
        Assert.Equal(expected, actual);
        var error = Assert.Throws<InvalidOperationException>(() =>
            ProjectSemanticContextFormatter.FormatForFiles(index, [SelectedPath], maximum, expected.Length - 1));
        Assert.Contains("硬上限", error.Message, StringComparison.Ordinal);
        return actual;
    }

    private static CultureInfo Culture(string name)
    {
        if (name != "custom") return CultureInfo.GetCultureInfo(name);
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "neg|";
        return culture;
    }

    private static string LegacyKey(ProjectCallEdge edge) => $"{edge.CallerSymbolId}|{edge.CalleeSymbolId}|{edge.RelativePath}|{edge.Line}";
    private static ProjectCallEdge Edge(string? caller, string? callee, string? path, int line, string display) => new()
    {
        CallerSymbolId = caller!, CalleeSymbolId = callee!, RelativePath = path!, Line = line,
        CallerQualifiedName = display, CalleeQualifiedName = "destination"
    };
    private static ReviewerContext Context(ProjectIndex index)
    {
        var step = new TaskStep { Id = "step", Title = "title", Description = "description", AllowedPaths = ["*.cs"], AcceptanceCriteria = ["preserve semantic context"] };
        return new("requirement", new TaskPlan { Goal = "goal", Steps = [step] }, step,
            new CodePatch { WorkItemId = step.Id, Changes = [new() { FilePath = SelectedPath, Operation = PatchOperation.Update }] }, index);
    }
    private static ReviewResult Complete(ReviewerAgent agent, ReviewerContext context)
    {
        var task = agent.ReviewAsync(context, CancellationToken.None);
        Assert.True(task.IsCompleted, "Allocation fixture must stay on its synchronous public execution path.");
        return task.GetAwaiter().GetResult();
    }
    private sealed class Client : IAgentJsonClient
    {
        public List<(LlmOperationContext Operation, AgentModelPurpose Purpose, string Prompt, CancellationToken Token)> Calls { get; } = [];
        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken token) => throw new NotSupportedException();
        public Task<T> CompleteAsync<T>(LlmOperationContext operation, AgentModelPurpose purpose, string systemPrompt, string userPrompt, CancellationToken token)
        {
            Assert.Equal(typeof(ReviewResult), typeof(T));
            Calls.Add((operation, purpose, userPrompt, token));
            return Task.FromResult((T)(object)new ReviewResult { Approved = true, Summary = "accepted" });
        }
    }
    private sealed class SourceFixture : IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        public string Root { get; }
        public SourceFixture(string source)
        {
            Root = Path.Combine(_parent, "coding-agent-semantic-dedup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            using var stream = new FileStream(Path.Combine(Root, SelectedPath), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(source);
        }
        public void Dispose()
        {
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(Root)), _parent, StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing cleanup outside the owned direct temporary child.");
            File.Delete(Path.Combine(Root, SelectedPath));
            Directory.Delete(Root, recursive: false);
        }
    }
}
