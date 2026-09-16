using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class ReviewerIssueMergeMemoryTests(ITestOutputHelper output)
{
    private const int PromptLimit = 8192;
    private const int LargeCharacters = 131_072;
    private const int DuplicateIssues = 8192;
    private static readonly string[] Roles = ["CorrectnessArchitect", "SecurityReviewer", "PerformanceReviewer", "TestReliabilityReviewer"];
    private static readonly JsonSerializerOptions WireOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static IEnumerable<object[]> LargeKeys()
    {
        foreach (var fanOut in new[] { 1, 4 })
        foreach (var unicode in new[] { false, true })
        foreach (var field in new[] { "path", "problem", "both" }) yield return [fanOut, unicode, field];
    }

    [Theory]
    [MemberData(nameof(LargeKeys))]
    public void AdmittedLargeIssueKeysDoNotRequireWholeNormalizedCopies(int fanOut, bool unicode, string field)
    {
        var text = new string(unicode ? 'é' : 'a', LargeCharacters);
        var path = field is "path" or "both" ? "src\\" + text + "\\item.cs" : "src\\item.cs";
        var problem = field is "problem" or "both" ? "  " + text + "  " : " same problem ";
        var reviews = Enumerable.Range(0, fanOut).Select(i => ParseAdmitted(new ReviewResult
        {
            Approved = true, Summary = "accepted",
            Issues = [Issue(path, problem, ReviewSeverity.Low, "winner-" + i)]
        })).ToArray();
        var scenario = new Scenario(reviews);
        _ = scenario.Invoke();
        scenario.Reset();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = scenario.Invoke();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"large keys: fanOut={fanOut}, unicode={unicode}, field={field}, bytes={allocated}");
        Assert.InRange(allocated, 0, 196_608);
        Assert.True(result.Approved);
        var selected = Assert.Single(result.Issues);
        Assert.Equal("winner-0", selected.Suggestion);
        Assert.Same(reviews[0].Issues[0].FilePath, selected.FilePath);
        Assert.Same(reviews[0].Issues[0].Problem, selected.Problem);
        Assert.NotSame(reviews[0].Issues[0], selected);
        scenario.Verify();
    }

    [Theory]
    [InlineData(1)] [InlineData(4)]
    public void DuplicateHeavyAdmittedResponsesDoNotAllocatePerEntryNormalizedKeysOrGroups(int fanOut)
    {
        var reviews = Enumerable.Range(0, fanOut).Select(call => ParseAdmitted(new ReviewResult
        {
            Approved = true, Summary = "accepted",
            Issues = Enumerable.Range(0, DuplicateIssues).Select(i => Issue(
                "src\\same-file.cs", " same problem ",
                i == DuplicateIssues - 1 ? ReviewSeverity.High : ReviewSeverity.Low,
                i == DuplicateIssues - 1 ? "winner-" + call : "low")).ToList()
        })).ToArray();
        var scenario = new Scenario(reviews);
        _ = scenario.Invoke();
        scenario.Reset();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = scenario.Invoke();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"duplicate keys: fanOut={fanOut}, entries={DuplicateIssues}, bytes={allocated}");
        Assert.InRange(allocated, 0, 900_000L * fanOut + 150_000);
        Assert.False(result.Approved);
        var selected = Assert.Single(result.Issues);
        Assert.Equal(ReviewSeverity.High, selected.Severity);
        Assert.Equal("winner-0", selected.Suggestion);
        Assert.NotSame(reviews[0].Issues[^1], selected);
        Assert.All(reviews, review => Assert.Equal(DuplicateIssues, review.Issues.Count));
        scenario.Verify();
    }

    public static IEnumerable<object[]> DifferentialCases()
    {
        foreach (var fanOut in new[] { 1, 4 })
        foreach (var field in new[] { "path", "problem" })
        for (var i = 0; i < Pairs().Count(); i++) yield return [fanOut, field, i];
    }

    [Theory]
    [MemberData(nameof(DifferentialCases))]
    public void MergeKeysRetainLegacySlashTrimAndInvariantUppercaseSemantics(int fanOut, string field, int caseId)
    {
        var (left, right) = Pairs().ElementAt(caseId);
        var reviews = Enumerable.Range(0, fanOut).Select(call => new ReviewResult
        {
            Approved = true, Summary = "  accepted-" + call + "  ",
            Issues =
            [
                Issue(field == "path" ? left : "src/same.cs", field == "problem" ? left : "same", ReviewSeverity.Low, "low-" + call),
                Issue(field == "path" ? right : "src/same.cs", field == "problem" ? right : "same", ReviewSeverity.High, "high-" + call)
            ]
        }).ToArray();
        var expected = LegacyMerge(reviews);
        var scenario = new Scenario(reviews);
        var result = scenario.Invoke();
        Assert.Equal(expected.Select(Signature), result.Issues.Select(Signature));
        Assert.False(result.Approved);
        Assert.Equal(string.Join(" | ", Roles.Take(fanOut).Select((role, i) => $"[{role}] accepted-{i}")), result.Summary);
        Assert.All(result.Issues, actual => Assert.All(reviews.SelectMany(r => r.Issues), source => Assert.NotSame(source, actual)));
        scenario.Verify();
    }

    [Theory]
    [InlineData(1, false)] [InlineData(1, true)] [InlineData(2, false)] [InlineData(2, true)]
    [InlineData(3, false)] [InlineData(3, true)] [InlineData(4, false)] [InlineData(4, true)]
    public void StreamingWinnersRetainGroupingIdentityFirstHighestTieAndStableFinalOrder(int fanOut, bool reverse)
    {
        var reviews = Enumerable.Range(0, fanOut).Select(call =>
        {
            var issues = new List<ReviewIssue>
            {
                Issue("src/a.cs", "same", ReviewSeverity.Low, "initial-low"),
                Issue("SRC/A.CS", " SAME ", ReviewSeverity.High, "first-high-" + call),
                Issue("src/a.cs", "same", ReviewSeverity.High, "later-high-" + call),
                Issue("src/a.cs", "same", ReviewSeverity.High, "different-category", category: ReviewCategory.Testing),
                Issue("src/a.cs", "same", ReviewSeverity.High, "null-line", line: null),
                Issue("src/a.cs", "same", ReviewSeverity.High, "zero-line", line: 0),
                Issue("src/a.cs", "different problem", ReviewSeverity.High, "sort-tie"),
                Issue("src/z.cs", "last", ReviewSeverity.Medium, "last")
            };
            if (reverse) issues.Reverse();
            return new ReviewResult { Approved = true, Summary = "accepted", Issues = issues };
        }).ToArray();
        var expected = LegacyMerge(reviews);
        var scenario = new Scenario(reviews);
        var result = scenario.Invoke();
        Assert.Equal(expected.Select(Signature), result.Issues.Select(Signature));
        Assert.False(result.Approved);
        Assert.Equal(6, result.Issues.Count);
        scenario.Verify();
    }

    private static ReviewResult ParseAdmitted(ReviewResult review)
    {
        // Establish compatibility with actual strict parsing and both existing durable limits.
        // Inputs and parser/canonical materialization are prepared outside allocation measurement.
        var wire = JsonSerializer.Serialize(review, WireOptions);
        Assert.InRange(wire.Length, 1, DurableLlmPayloadLimits.MaximumRawResponseCharacters);
        var parsed = SemanticKernelJsonClient.DeserializeJsonResponse<ReviewResult>(wire);
        Assert.InRange(CanonicalJsonV1.Serialize(parsed).Length, 1, DurableLlmPayloadLimits.MaximumParsedResponseCharacters);
        return parsed;
    }
    private static ReviewIssue Issue(string path, string problem, ReviewSeverity severity, string suggestion,
        int? line = 1, ReviewCategory category = ReviewCategory.Security) =>
        new() { FilePath = path, Problem = problem, Severity = severity, Suggestion = suggestion, Line = line, Category = category };
    private static (string, int?, ReviewSeverity, ReviewCategory, string, string) Signature(ReviewIssue issue) =>
        (issue.FilePath, issue.Line, issue.Severity, issue.Category, issue.Problem, issue.Suggestion);
    private static List<ReviewIssue> LegacyMerge(IEnumerable<ReviewResult> reviews) => reviews.SelectMany(review => review.Issues)
        .GroupBy(issue => new { Path = issue.FilePath.Replace('\\', '/').ToUpperInvariant(), issue.Line, issue.Category, Problem = issue.Problem.Trim().ToUpperInvariant() })
        .Select(group => group.OrderByDescending(issue => issue.Severity).First())
        .OrderByDescending(issue => issue.Severity).ThenBy(issue => issue.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(issue => issue.Line).ToList();
    private static IEnumerable<(string, string)> Pairs()
    {
        yield return ("", "");
        yield return ("src\\Item.cs", "SRC/ITEM.CS");
        yield return ("  same  ", "same");
        yield return ("\u2003same\u00a0", "\tsame\r\n");
        yield return ("src//item", "SRC/item");
        yield return ("./src/item", "src/item");
        yield return ("é", "e\u0301");
        yield return ("ß", "ss");
        yield return ("\u0131", "I");
        yield return ("\u017f", "S");
        yield return ("\ud800\\a", "\ud800/A");
        yield return ("\udc00", "");
        foreach (var boundary in new[] { 62, 63, 64, 65, 126, 127, 128, 129 })
        {
            var prefix = new string('p', boundary);
            yield return (prefix + "\U00010400\\FILE", prefix + "\U00010428/file");
            yield return (prefix + "é\\A", prefix + "É/a");
            yield return (prefix + "\u017f\\item", prefix + "S/item");
            yield return (prefix + "\ud800\\a", prefix + "\ud800/A");
        }
    }
    private sealed class Scenario(ReviewResult[] reviews)
    {
        public Client Client { get; } = new(reviews);
        public Gate Gate { get; } = new();
        private readonly ReviewerContext _context = Context();
        public ReviewResult Invoke()
        {
            var pending = new ReviewerAgent(Client, new AgentOptions { ReviewerFanOut = reviews.Length, MaxAgentPromptCharacters = PromptLimit }, Gate)
                .ReviewAsync(_context, CancellationToken.None);
            Assert.True(pending.IsCompleted, "The allocation probe must remain on the current thread.");
            return pending.GetAwaiter().GetResult();
        }
        public void Reset() { Client.Calls.Clear(); Gate.Acquires = Gate.Disposals = 0; }
        public void Verify()
        {
            Assert.Equal(1, Gate.Acquires); Assert.Equal(1, Gate.Disposals); Assert.Equal(PromptLimit * reviews.Length, Gate.Weight);
            Assert.Equal(reviews.Length, Client.Calls.Count); Assert.Single(Client.Calls.Select(c => c.Prompt).Distinct(StringComparer.Ordinal));
            var identity = LlmOperationContextFactory.ReviewerPatchIdentity(_context.WorkItem.Id, _context.Patch);
            for (var i = 0; i < reviews.Length; i++)
            {
                Assert.Equal(LlmOperationContextFactory.Reviewer(_context.WorkItem.Id, identity, Roles[i]), Client.Calls[i].Operation);
                Assert.Equal(AgentModelPurpose.Reviewing, Client.Calls[i].Purpose); Assert.Equal(CancellationToken.None, Client.Calls[i].Token);
            }
        }
        private static ReviewerContext Context()
        {
            var step = new TaskStep { Id = "step", Title = "title", Description = "description", AllowedPaths = ["src/**"] };
            return new ReviewerContext("requirement", new TaskPlan { Goal = "goal", Steps = [step] }, step,
                new CodePatch { WorkItemId = step.Id, Summary = "patch" }, new ProjectIndex());
        }
    }
    private sealed class Client(ReviewResult[] reviews) : IAgentJsonClient
    {
        public List<(LlmOperationContext Operation, AgentModelPurpose Purpose, string Prompt, CancellationToken Token)> Calls { get; } = [];
        public Task<T> CompleteAsync<T>(string system, string user, CancellationToken token) => throw new NotSupportedException();
        public Task<T> CompleteAsync<T>(LlmOperationContext operation, AgentModelPurpose purpose, string system, string user, CancellationToken token)
        {
            Assert.Equal(typeof(ReviewResult), typeof(T)); var index = Calls.Count; Calls.Add((operation, purpose, user, token));
            return Task.FromResult((T)(object)reviews[index]);
        }
    }
    private sealed class Gate : IAgentPromptMemoryGate
    {
        public int Acquires, Disposals, Weight;
        public ValueTask<IDisposable> AcquireAsync(int weight, CancellationToken token)
        { Acquires++; Weight = weight; return ValueTask.FromResult<IDisposable>(new Reservation(this)); }
        private sealed class Reservation(Gate owner) : IDisposable { public void Dispose() => owner.Disposals++; }
    }
}
