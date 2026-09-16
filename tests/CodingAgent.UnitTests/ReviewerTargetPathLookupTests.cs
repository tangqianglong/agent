using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class ReviewerTargetPathLookupTests(ITestOutputHelper output)
{
    private const int PromptLimit = 8192;
    private const int LargeCharacters = 1_048_576;
    private const long AllocationCeiling = 512_000;
    private const string FollowPath = "src/follow.cs";
    private const string Marker = "unique-current-file-body";
    private static readonly string[] Roles = ["CorrectnessArchitect", "SecurityReviewer", "PerformanceReviewer", "TestReliabilityReviewer"];

    public static IEnumerable<object[]> LargePaths()
    {
        foreach (var fanOut in new[] { 1, 4 })
        foreach (var unicode in new[] { false, true })
        foreach (var location in new[] { "target", "unmatched-index", "matching-index" }) yield return [fanOut, unicode, location];
    }

    [Theory]
    [MemberData(nameof(LargePaths))]
    public void NormalizingOversizedPathsDoesNotMaterializeWholeCopies(int fanOut, bool unicode, string location)
    {
        var large = "src\\" + new string(unicode ? 'é' : 'a', LargeCharacters) + "\\item.cs";
        var target = location == "unmatched-index" ? "src/other.cs" : large;
        var files = new List<ProjectFileEntry>();
        if (location != "target") files.Add(File(large));
        files.Add(File(FollowPath));
        var scenario = new Scenario([target, FollowPath], files, fanOut);
        Assert.Null(scenario.Invoke());
        scenario.ResetEvidence();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = scenario.Invoke();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"allocation: location={location}, unicode={unicode}, fanOut={fanOut}, bytes={allocated}");
        Assert.Null(error);
        Assert.InRange(allocated, 0, AllocationCeiling);
        var prompt = scenario.Client.Prompts[0];
        Assert.DoesNotContain(large, prompt, StringComparison.Ordinal);
        if (location == "matching-index") Assert.DoesNotContain("--- CURRENT TARGET " + FollowPath, prompt, StringComparison.Ordinal);
        else Assert.Contains("--- CURRENT TARGET " + FollowPath, prompt, StringComparison.Ordinal);
        scenario.Verify();
    }

    public static IEnumerable<object[]> LargeTargetSets()
    {
        foreach (var fanOut in new[] { 1, 4 })
        foreach (var limit in new[] { 1, 64, 1024 })
        foreach (var duplicates in new[] { false, true }) yield return [fanOut, limit, duplicates];
    }

    [Theory]
    [MemberData(nameof(LargeTargetSets))]
    public void OversizedTargetCollectionsRejectBeforeLookupAllocationOrModelDispatch(int fanOut, int limit, bool duplicates)
    {
        var targets = Enumerable.Range(0, 32_768).Select(i => duplicates ? "src\\repeated.cs" : $"src\\item-{i}.cs").ToList();
        var scenario = new Scenario(targets, [], fanOut);
        scenario.Options.MaxTargetFilesPerStep = limit;
        _ = scenario.Invoke(); // Warm either pristine success or repaired rejection without assuming the outcome.
        scenario.ResetEvidence();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = scenario.Invoke();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"collection admission: limit={limit}, duplicates={duplicates}, fanOut={fanOut}, bytes={allocated}, calls={scenario.Client.Prompts.Count}");
        Assert.IsType<InvalidOperationException>(error);
        Assert.InRange(allocated, 0, AllocationCeiling);
        Assert.Empty(scenario.Client.Prompts);
        scenario.Verify(dispatch: false);
    }

    public static IEnumerable<object[]> CountBoundaries()
    {
        foreach (var fanOut in new[] { 1, 4 })
        foreach (var limit in new[] { 1, 8, 64 })
        foreach (var delta in new[] { -1, 0, 1 }) yield return [fanOut, limit, delta];
    }

    [Theory]
    [MemberData(nameof(CountBoundaries))]
    public void ConfiguredTargetCountBoundaryCountsEntriesNotUniquePaths(int fanOut, int limit, int delta)
    {
        var targets = Enumerable.Repeat(FollowPath, limit + delta).ToList();
        var scenario = new Scenario(targets, [File(FollowPath)], fanOut);
        scenario.Options.MaxTargetFilesPerStep = limit;
        var error = scenario.Invoke();
        if (delta > 0)
        {
            Assert.IsType<InvalidOperationException>(error);
            scenario.Verify(dispatch: false);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(targets.Count > 0, scenario.Client.Prompts[0].Contains(Marker, StringComparison.Ordinal));
            scenario.Verify();
        }
    }

    [Theory]
    [InlineData(1, false)] [InlineData(1, true)] [InlineData(4, false)] [InlineData(4, true)]
    public async Task TargetCountPolicyIsCapturedBeforeAdmissionAndRecapturedNextInvocation(int fanOut, bool grow)
    {
        var scenario = new Scenario(Enumerable.Repeat(FollowPath, 4).ToList(), [File(FollowPath)], fanOut);
        scenario.Options.MaxTargetFilesPerStep = grow ? 1 : 8;
        var gate = new AgentPromptMemoryGate(PromptLimit * fanOut, 2, TimeSpan.FromMinutes(1));
        using var holder = await gate.AcquireAsync(PromptLimit * fanOut, CancellationToken.None);
        var sut = new ReviewerAgent(scenario.Client, scenario.Options, gate);
        var first = sut.ReviewAsync(scenario.Context, CancellationToken.None);
        Assert.False(first.IsCompleted);
        Assert.Empty(scenario.Client.Prompts);
        Assert.Equal(1, gate.WaitingCount);
        scenario.Options.MaxTargetFilesPerStep = grow ? 8 : 1;
        holder.Dispose();
        if (grow) await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        else Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(5))).Approved);
        Assert.Equal(grow ? 0 : fanOut, scenario.Client.Prompts.Count);
        scenario.Client.Prompts.Clear(); scenario.Client.Operations.Clear();
        var second = sut.ReviewAsync(scenario.Context, CancellationToken.None);
        if (grow) Assert.True((await second.WaitAsync(TimeSpan.FromSeconds(5))).Approved);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(grow ? fanOut : 0, scenario.Client.Prompts.Count);
        Assert.Equal(0, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);
    }

    public static IEnumerable<object[]> EquivalenceCases() => PathPairs().Select((_, i) => new object[] { i });

    [Theory]
    [MemberData(nameof(EquivalenceCases))]
    public void PathMembershipMatchesExistingSlashReplacementAndOrdinalIgnoreCase(int caseId)
    {
        var (target, indexed) = PathPairs().ElementAt(caseId);
        var expected = string.Equals(target.Replace('\\', '/'), indexed.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
        var scenario = new Scenario([target], [File(indexed)], 1);
        Assert.Null(scenario.Invoke());
        Assert.Equal(expected, scenario.Client.Prompts[0].Contains(Marker, StringComparison.Ordinal));
        if (expected) Assert.Contains("--- CURRENT TARGET " + indexed + " SHA256=hash", scenario.Client.Prompts[0], StringComparison.Ordinal);
        scenario.Verify();
    }

    [Theory]
    [InlineData(1, false)] [InlineData(1, true)] [InlineData(4, false)] [InlineData(4, true)]
    public void LookupDoesNotReorderDeduplicateIndexedFilesOrChangeBreakOnOversizedMatch(int fanOut, bool oversized)
    {
        var files = new List<ProjectFileEntry>
        {
            File("src\\first.cs", "first-marker"),
            File("SRC/FIRST.CS", "duplicate-index-marker"),
            File("src/block.cs", oversized ? new string('x', PromptLimit * 2) : "block-marker"),
            File("src/last.cs", "last-marker")
        };
        var targets = new List<string> { "src/last.cs", "SRC\\BLOCK.CS", "SRC/FIRST.CS", "src\\first.cs" };
        var scenario = new Scenario(targets, files, fanOut);
        Assert.Null(scenario.Invoke());
        var prompt = scenario.Client.Prompts[0];
        Assert.True(prompt.IndexOf("first-marker", StringComparison.Ordinal) < prompt.IndexOf("duplicate-index-marker", StringComparison.Ordinal));
        Assert.Contains("duplicate-index-marker", prompt, StringComparison.Ordinal);
        if (oversized)
        {
            Assert.DoesNotContain("--- CURRENT TARGET src/block.cs", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("last-marker", prompt, StringComparison.Ordinal);
        }
        else Assert.True(prompt.IndexOf("block-marker", StringComparison.Ordinal) < prompt.IndexOf("last-marker", StringComparison.Ordinal));
        Assert.Equal(["src/last.cs", "SRC\\BLOCK.CS", "SRC/FIRST.CS", "src\\first.cs"], targets);
        scenario.Verify();
    }

    [Theory]
    [InlineData(1, false)] [InlineData(1, true)] [InlineData(4, false)] [InlineData(4, true)]
    public void NullPathStillFailsClosedInsteadOfBecomingNonmatching(int fanOut, bool indexed)
    {
        var scenario = new Scenario(indexed ? [] : [null!], indexed ? [File(null!)] : [], fanOut);
        Assert.NotNull(scenario.Invoke());
        scenario.Verify(dispatch: false);
    }

    private static IEnumerable<(string Target, string Indexed)> PathPairs()
    {
        yield return ("", "");
        yield return ("src\\Item.cs", "SRC/ITEM.CS");
        yield return ("src//item", "SRC/item");
        yield return ("src/item/", "src/item");
        yield return ("./src/file", "src/file");
        yield return ("src/../item", "item");
        yield return ("src/é", "src/e\u0301");
        yield return ("src/ß", "src/ss");
        yield return ("src/\u0131", "src/I");
        yield return ("src/\u017f", "src/S");
        yield return ("src/\ud800\\x", "SRC/\ud800/X");
        yield return ("src/\udc00\\x", "SRC/\udc00/X");
        foreach (var boundary in new[] { 62, 63, 64, 65, 126, 127, 128, 129 })
        {
            var prefix = new string('p', boundary);
            yield return (prefix + "\U00010400\\FILE", prefix + "\U00010428/file");
            yield return (prefix + "é\\A", prefix + "É/a");
            yield return (prefix + "ß\\file", prefix + "SS/file");
            yield return (prefix + "x\\item", prefix + "X//item");
        }
    }
    private static ProjectFileEntry File(string path, string content = Marker) => new() { RelativePath = path, Content = content, ContentHash = "hash" };
    private sealed class Scenario
    {
        public ReviewerContext Context { get; }
        public AgentOptions Options { get; }
        public Client Client { get; } = new();
        public Gate Gate { get; } = new();
        private readonly int _fanOut;
        public Scenario(List<string> targets, List<ProjectFileEntry> files, int fanOut)
        {
            _fanOut = fanOut;
            var step = new TaskStep { Id = "step", Title = "title", Description = "description", AllowedPaths = ["src/**"], TargetFiles = targets };
            var patch = new CodePatch { WorkItemId = step.Id, Summary = "unchanged patch" };
            Context = new ReviewerContext("requirement", new TaskPlan { Goal = "goal", Steps = [step] }, step, patch, new ProjectIndex { Files = files });
            Options = new AgentOptions { ReviewerFanOut = fanOut, MaxAgentPromptCharacters = PromptLimit };
        }
        public Exception? Invoke()
        {
            var running = new ReviewerAgent(Client, Options, Gate).ReviewAsync(Context, CancellationToken.None);
            Assert.True(running.IsCompleted, "Allocation probe must stay on the measured thread; no pending client is allowed.");
            return Record.Exception(() => { Assert.True(running.GetAwaiter().GetResult().Approved); });
        }
        public void ResetEvidence() { Client.Prompts.Clear(); Client.Operations.Clear(); Gate.Acquires = Gate.Disposals = 0; }
        public void Verify(bool dispatch = true)
        {
            Assert.Equal(1, Gate.Acquires); Assert.Equal(1, Gate.Disposals);
            Assert.Equal(PromptLimit * _fanOut, Gate.Weight);
            Assert.Equal(dispatch ? _fanOut : 0, Client.Prompts.Count);
            if (!dispatch) { Assert.Empty(Client.Operations); return; }
            Assert.Single(Client.Prompts.Distinct(StringComparer.Ordinal));
            Assert.InRange(Client.Prompts[0].Length, 1, PromptLimit);
            var identity = LlmOperationContextFactory.ReviewerPatchIdentity(Context.WorkItem.Id, Context.Patch);
            for (var i = 0; i < _fanOut; i++)
                Assert.Equal(LlmOperationContextFactory.Reviewer(Context.WorkItem.Id, identity, Roles[i]), Client.Operations[i]);
        }
    }
    private sealed class Client : IAgentJsonClient
    {
        public List<string> Prompts { get; } = [];
        public List<LlmOperationContext> Operations { get; } = [];
        public Task<T> CompleteAsync<T>(string system, string user, CancellationToken token) => throw new NotSupportedException();
        public Task<T> CompleteAsync<T>(LlmOperationContext operation, AgentModelPurpose purpose, string system, string user, CancellationToken token)
        {
            Assert.Equal(typeof(ReviewResult), typeof(T));
            Assert.Equal(AgentModelPurpose.Reviewing, purpose);
            Assert.Equal(CancellationToken.None, token);
            Prompts.Add(user); Operations.Add(operation);
            return Task.FromResult((T)(object)new ReviewResult { Approved = true, Summary = "accepted" });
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
