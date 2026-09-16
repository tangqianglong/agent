using System.Globalization;
using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class ProjectSearchSelectionMemoryTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(512, 1, true)] [InlineData(512, 100, true)]
    [InlineData(2048, 1, true)] [InlineData(2048, 100, true)]
    [InlineData(512, 1, false)] [InlineData(2048, 100, false)]
    public async Task RealIndexedDocumentsDoNotMaterializeDiscardedSearchResults(int fileCount, int limit, bool matches)
    {
        using var fixture = new DocumentFixture(fileCount);
        var options = new AgentOptions { MaxProjectIndexCharacters = 3_000_000 };
        var sut = new ProjectIndexer(options);
        // Setup, real no-follow index reads, the oracle and warmups are outside measurement.
        var index = await sut.BuildIndexAsync(fixture.Root, CancellationToken.None);
        Assert.Equal(fileCount, index.Files.Count);
        Assert.Empty(index.Symbols);
        Assert.True(index.Files.Sum(file => file.Content.Length) < options.MaxProjectIndexCharacters);
        Assert.All(index.Files, file =>
        {
            Assert.False(file.IsContentTruncated);
            Assert.False(file.IsSensitive);
            Assert.True(file.Size < options.MaxIndexFileBytes);
            Assert.Equal(TextContentHasher.Compute(file.Content), file.ContentHash);
        });
        var query = matches ? "needle" : "absent-query";
        var expected = await Round729ProjectSearchOracle.SearchAsync(index, query, limit, default);
        Assert.Equal(matches ? limit : 0, expected.Count);
        for (var i = 0; i < 2; i++) Complete(sut, index, query, limit);
        var thread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = Complete(sut, index, query, limit);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        AssertEquivalent(expected, actual);
        // Fixed tested scenarios only; scoring/grouping and the pre-owned index remain separate costs.
        var ceiling = fileCount * 1024L;
        output.WriteLine($"SEARCH729_ALLOCATION files={fileCount} limit={limit} matches={matches} bytes={allocated} ceiling={ceiling}");
        Assert.True(allocated <= ceiling, $"Search allocated {allocated}; fixed scenario ceiling={ceiling}.");
    }

    public static IEnumerable<object[]> DifferentialCases()
    {
        foreach (var seed in Enumerable.Range(0, 8))
        foreach (var culture in new[] { "en-US", "tr-TR", "ar-SA" })
        foreach (var limit in new[] { 1, 7, 100 })
            yield return [seed, culture, limit];
    }

    [Theory]
    [MemberData(nameof(DifferentialCases))]
    public async Task RankedSelectionMatchesFrozenPipeline(int seed, string cultureName, int limit)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            var culture = (CultureInfo)CultureInfo.GetCultureInfo(cultureName).Clone();
            culture.NumberFormat.NegativeSign = "neg|";
            CultureInfo.CurrentCulture = culture;
            var index = GeneratedIndex(seed);
            var query = new[] { "alpha BETA alpha", "I i İ ı", "café e\u0301 😀", "missing" }[seed % 4];
            var expected = await Round729ProjectSearchOracle.SearchAsync(index, query, limit, default);
            var actual = await new ProjectIndexer(new AgentOptions()).SearchAsync(index, query, limit, default);
            AssertEquivalent(expected, actual);
        }
        finally { CultureInfo.CurrentCulture = originalCulture; }
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(7)] [InlineData(100)]
    public async Task CaseEquivalentPathAndScoreTiesKeepOriginalEncounterOrder(int limit)
    {
        var index = new ProjectIndex { Files = Enumerable.Range(0, 150).Select(i => new ProjectFileEntry
        {
            RelativePath = i % 2 == 0 ? "SAME.md" : "same.md",
            Content = "needle " + new string('x', 240) + $" #{i:D3}"
        }).ToList() };
        var actual = await new ProjectIndexer(new AgentOptions()).SearchAsync(index, "needle", limit, default);
        Assert.Equal(index.Files.Take(limit).Select(file => file.Content), actual.Select(result => result.Snippet));
        AssertEquivalent(await Round729ProjectSearchOracle.SearchAsync(index, "needle", limit, default), actual);
    }

    [Theory]
    [InlineData(1)] [InlineData(7)] [InlineData(100)]
    public async Task WinnersNearEndDisplaceEarlyCandidatesAndKeepSymbolDisplayCap(int limit)
    {
        var index = new ProjectIndex();
        for (var i = 0; i < 130; i++)
        {
            var path = $"{130 - i:D3}.md";
            index.Files.Add(new() { RelativePath = path, Content = new string('x', 850) + " needle needle" });
            for (var j = 0; j < 30; j++) index.Symbols.Add(new()
            {
                RelativePath = path, Name = "needle", QualifiedName = $"needle.Type{j % 15}",
                Kind = "Class", Line = j % 15, Interfaces = [], BaseTypes = []
            });
            for (var j = 0; j < i; j++) index.SymbolReferences.Add(new() { RelativePath = path, TargetQualifiedName = "needle" });
        }
        var actual = await new ProjectIndexer(new AgentOptions()).SearchAsync(index, "needle", limit, default);
        Assert.Equal(Enumerable.Range(1, limit).Select(i => $"{i:D3}.md"), actual.Select(result => result.RelativePath));
        Assert.All(actual, result => { Assert.Equal(12, result.MatchedSymbols.Count); Assert.Contains("needle needle", result.Snippet, StringComparison.Ordinal); });
        AssertEquivalent(await Round729ProjectSearchOracle.SearchAsync(index, "needle", limit, default), actual);
    }

    [Theory]
    [InlineData("path")] [InlineData("content")] [InlineData("symbol")] [InlineData("reference")]
    public async Task FullQueueDoesNotSkipMalformedTailOrMaskItsFailure(string kind)
    {
        var index = new ProjectIndex { Files = [new() { RelativePath = "a.md", Content = "needle needle" }, new() { RelativePath = "z.md", Content = "needle" }] };
        if (kind == "path") index.Files[1].RelativePath = null!;
        if (kind == "content") index.Files[1].Content = null!;
        if (kind == "symbol") index.Symbols.Add(new() { RelativePath = "z.md", Name = null! });
        if (kind == "reference") index.SymbolReferences.Add(new() { RelativePath = "z.md", TargetQualifiedName = null! });
        var expected = await Record.ExceptionAsync(() => Round729ProjectSearchOracle.SearchAsync(index, "needle", 1, default));
        var actual = await Record.ExceptionAsync(() => new ProjectIndexer(new AgentOptions()).SearchAsync(index, "needle", 1, default));
        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(expected.GetType(), actual.GetType());
    }

    [Fact]
    public async Task PreCancelledRequestKeepsCallerTokenAndNeverTouchesPoisonIndex()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var index = new ProjectIndex { Files = null!, Symbols = null!, SymbolReferences = null! };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ProjectIndexer(new AgentOptions()).SearchAsync(index, "needle", 1, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    private static ProjectIndex GeneratedIndex(int seed)
    {
        var random = new Random(seed);
        var index = new ProjectIndex();
        var words = new[] { "alpha", "beta", "I", "ı", "İ", "café", "e\u0301", "😀", "zero" };
        for (var i = 0; i < 137; i++)
        {
            var path = $"{words[random.Next(words.Length)]}/{i / 3:D3}.md";
            if (i % 3 == 1) path = path.ToUpperInvariant();
            var content = new string('x', random.Next(0, 950)) + " " + string.Join(' ', Enumerable.Range(0, random.Next(0, 40)).Select(_ => words[random.Next(words.Length)]));
            index.Files.Add(new() { RelativePath = path, Content = content });
            for (var j = 0; j < random.Next(0, 18); j++) index.Symbols.Add(new()
            {
                RelativePath = path, Name = words[random.Next(words.Length)],
                QualifiedName = $"{words[random.Next(words.Length)]}.Type{j % 4}\0\uD800",
                Kind = j % 2 == 0 ? "Class" : null!, Line = j % 5 - 2,
                Interfaces = [words[random.Next(words.Length)]], BaseTypes = [words[random.Next(words.Length)]]
            });
            for (var j = 0; j < random.Next(0, 8); j++) index.SymbolReferences.Add(new()
            { RelativePath = path, TargetQualifiedName = words[random.Next(words.Length)] });
        }
        return index;
    }

    private static IReadOnlyList<ProjectSearchResult> Complete(ProjectIndexer sut, ProjectIndex index, string query, int limit)
    {
        var task = sut.SearchAsync(index, query, limit, CancellationToken.None);
        if (!task.IsCompletedSuccessfully) throw new InvalidOperationException("Allocation fixture requires synchronous successful search completion.");
        return task.GetAwaiter().GetResult();
    }

    private static void AssertEquivalent(IReadOnlyList<ProjectSearchResult> expected, IReadOnlyList<ProjectSearchResult> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].RelativePath, actual[i].RelativePath);
            Assert.Equal(expected[i].Score, actual[i].Score);
            Assert.Equal(expected[i].Snippet, actual[i].Snippet);
            Assert.Equal(expected[i].MatchedSymbols, actual[i].MatchedSymbols);
        }
    }

    private sealed class DocumentFixture : IDisposable
    {
        private readonly List<string> _files = [];
        public string Root { get; }
        public DocumentFixture(int fileCount)
        {
            var temporary = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            Root = Path.GetFullPath(Path.Combine(temporary, "agent-search729-" + Guid.NewGuid().ToString("N")));
            if (!string.Equals(Path.GetDirectoryName(Root), temporary, StringComparison.OrdinalIgnoreCase) || Directory.Exists(Root))
                throw new InvalidOperationException("Owned fixture root was not admitted.");
            Directory.CreateDirectory(Root);
            try
            {
                for (var i = 0; i < fileCount; i++)
                {
                    var path = Path.Combine(Root, $"{fileCount - i:D5}.md");
                    _files.Add(path);
                    File.WriteAllText(path, "needle " + string.Concat(Enumerable.Repeat("ordinary documentation text ", 40)) + $" #{i:D5}", new UTF8Encoding(false));
                }
            }
            catch { Dispose(); throw; }
        }
        public void Dispose()
        {
            foreach (var path in _files)
            {
                if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Owned fixture file escaped its root.");
                File.Delete(path);
            }
            Directory.Delete(Root, recursive: false);
        }
    }
}
