using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class SemanticSourceBudgetTests : IDisposable
{
    private const string Denial = "Semantic source text exceeds the configured character budget; reduce the project scope or increase Agent:MaxSemanticSourceCharacters.";
    private readonly string _parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
    private readonly string _root;

    public SemanticSourceBudgetTests()
    {
        _root = Path.Combine(_parent, "coding-agent-semantic-source-504-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public static IEnumerable<object[]> OverBudgetCases()
    {
        foreach (var count in new[] { 1, 2 })
            foreach (var encoding in new[] { 0, 1, 2 })
                foreach (var upper in new[] { false, true })
                    yield return [count, encoding, upper];
    }

    public static IEnumerable<object[]> AdmittedCases()
    {
        foreach (var count in new[] { 1, 2 })
            foreach (var encoding in new[] { 0, 1, 2 })
                foreach (var slack in new[] { 0, 1 })
                    yield return [count, encoding, slack];
    }

    [Theory]
    [MemberData(nameof(OverBudgetCases))]
    public async Task PublicIndexRejectsFullSourcesAboveBudgetEvenWhenDisplayTextFits(int count, int encoding, bool upper)
    {
        var files = await CreateSourcesAsync(count, encoding, upper);
        var limit = files.Sum(file => file.Content.Length) - 1;
        if (count > 1) Assert.All(files, file => Assert.True(file.Content.Length <= limit));
        var sut = new ProjectIndexer(Options(limit));

        var error = await Assert.ThrowsAsync<IOException>(() => sut.BuildIndexAsync(_root, CancellationToken.None));

        AssertDenial(error);
        await AssertBytesUnchangedAsync(files);
    }

    [Theory]
    [MemberData(nameof(AdmittedCases))]
    public async Task ExactAndSpareCapacityPreserveFullTailSemantics(int count, int encoding, int slack)
    {
        var files = await CreateSourcesAsync(count, encoding, upper: true);
        var sut = new ProjectIndexer(Options(files.Sum(file => file.Content.Length) + slack));

        var index = await sut.BuildIndexAsync(_root, CancellationToken.None);

        Assert.Equal(count, index.Files.Count);
        Assert.All(index.Files, file =>
        {
            Assert.True(file.IsContentTruncated);
            Assert.DoesNotContain("VisibleTail504", file.Content, StringComparison.Ordinal);
        });
        for (var i = 0; i < count; i++)
        {
            var name = "VisibleTail504_" + i;
            Assert.Contains(index.Symbols, symbol => symbol.Name == name);
            Assert.Contains(await sut.SearchAsync(index, name, 10, CancellationToken.None),
                result => result.RelativePath == files[i].RelativePath);
        }
        await AssertBytesUnchangedAsync(files);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnalyzerChargesActualDecodedSnapshotNotCachedSizeOrDisplayText(int encoding)
    {
        var files = await CreateSourcesAsync(1, encoding, upper: false);
        var index = IndexFor(files);
        Assert.Equal(0, Assert.Single(index.Files).Size);
        Assert.Empty(index.Files[0].Content);

        var error = await Assert.ThrowsAsync<IOException>(() => new RoslynProjectAnalyzer(Options(files[0].Content.Length - 1))
            .EnrichAsync(index, CancellationToken.None));

        AssertDenial(error);
        Assert.Empty(index.Symbols);
        Assert.Empty(index.SymbolReferences);
        Assert.Empty(index.CallGraph);
        await AssertBytesUnchangedAsync(files);
    }

    [Theory]
    [InlineData("Notes.md", false)]
    [InlineData("Denied.CS", true)]
    [InlineData("Ignored.txt", false)]
    public async Task NonSemanticOrSensitiveInputDoesNotConsumeSourceCapacity(string name, bool sensitive)
    {
        var files = await CreateSourcesAsync(1, 0, upper: false);
        var extra = await WriteAsync(name, (sensitive ? "// password=fake-only\n" : "// harmless documentation\n") + new string('x', 2_000), 0);

        var index = await new ProjectIndexer(Options(files[0].Content.Length)).BuildIndexAsync(_root, CancellationToken.None);

        Assert.Contains(index.Symbols, symbol => symbol.Name == "VisibleTail504_0");
        if (sensitive) Assert.True(Assert.Single(index.Files, file => file.RelativePath == name).IsSensitive);
        await AssertBytesUnchangedAsync([.. files, extra]);
    }

    [Fact]
    public async Task AggregateRejectionDoesNotExposePartiallyBuiltSemanticSymbols()
    {
        var files = await CreateSourcesAsync(2, 0, upper: false);
        var index = IndexFor(files);

        var error = await Assert.ThrowsAsync<IOException>(() => new RoslynProjectAnalyzer(Options(files.Sum(file => file.Content.Length) - 1))
            .EnrichAsync(index, CancellationToken.None));

        AssertDenial(error);
        Assert.Empty(index.Symbols);
        Assert.Empty(index.SymbolReferences);
        Assert.Empty(index.CallGraph);
        await AssertBytesUnchangedAsync(files);
    }

    [Fact]
    public async Task SourceCapacityBelongsToOneInvocationNotTheAnalyzerInstance()
    {
        var files = await CreateSourcesAsync(1, 0, upper: false);
        var analyzer = new RoslynProjectAnalyzer(Options(files[0].Content.Length));
        foreach (var index in new[] { IndexFor(files), IndexFor(files) })
        {
            await analyzer.EnrichAsync(index, CancellationToken.None);
            Assert.Contains(index.Symbols, symbol => symbol.Name == "VisibleTail504_0");
        }
        await AssertBytesUnchangedAsync(files);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8_000_000)]
    [InlineData(50_000_000)]
    public void StartupAcceptsDocumentedBoundaries(int budget) =>
        new AgentOptions { MaxSemanticSourceCharacters = budget }.ValidateProductionRanges();

    [Fact]
    public void DefaultIsIndependentOfPromptDisplayBudget()
    {
        var options = new AgentOptions();
        Assert.Equal(8_000_000, options.MaxSemanticSourceCharacters);
        Assert.Equal(50_000_000, AgentOptions.MaximumSemanticSourceCharacters);
        Assert.NotEqual(options.MaxProjectIndexCharacters, options.MaxSemanticSourceCharacters);
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(50_000_001)]
    [InlineData(int.MaxValue)]
    public void StartupRejectsInvalidSourceCapacity(int budget)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AgentOptions { MaxSemanticSourceCharacters = budget }.ValidateProductionRanges());
        Assert.Contains("Agent:MaxSemanticSourceCharacters", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(50_000_001)]
    [InlineData(int.MaxValue)]
    public async Task DirectAnalyzerRejectsInvalidCapacityBeforeEvenAnEmptyIndex(int budget)
    {
        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            new RoslynProjectAnalyzer(Options(budget)).EnrichAsync(new ProjectIndex { ProjectPath = _root }, CancellationToken.None));
        Assert.Equal(nameof(AgentOptions.MaxSemanticSourceCharacters), error.ParamName);
    }

    private static AgentOptions Options(int budget) => new()
    {
        MaxSemanticSourceCharacters = budget,
        MaxIndexedFileCharacters = 8,
        MaxProjectIndexCharacters = 10_000
    };

    private ProjectIndex IndexFor(IEnumerable<SourceFile> files) => new()
    {
        ProjectPath = _root,
        Files = files.Select(file => new ProjectFileEntry
        {
            RelativePath = file.RelativePath,
            Extension = Path.GetExtension(file.RelativePath),
            Content = "",
            ContentHash = TextContentHasher.Compute(file.Content)
        }).ToList()
    };

    private async Task<SourceFile[]> CreateSourcesAsync(int count, int encoding, bool upper)
    {
        var files = new List<SourceFile>();
        for (var i = 0; i < count; i++)
            files.Add(await WriteAsync("Source" + i + (upper ? ".CS" : ".cs"),
                "// " + new string('x', 600) + " 🌏\npublic class VisibleTail504_" + i + " { }\n", encoding));
        return files.ToArray();
    }

    private async Task<SourceFile> WriteAsync(string name, string content, int encoding)
    {
        Encoding codec = encoding switch
        {
            0 => new UTF8Encoding(true, true),
            1 => new UnicodeEncoding(false, true, true),
            2 => new UTF32Encoding(false, true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(encoding))
        };
        var bytes = codec.GetPreamble().Concat(codec.GetBytes(content)).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(_root, name), bytes);
        return new SourceFile(name, content, bytes);
    }

    private async Task AssertBytesUnchangedAsync(IEnumerable<SourceFile> files)
    {
        foreach (var file in files)
            Assert.Equal(file.Bytes, await File.ReadAllBytesAsync(Path.Combine(_root, file.RelativePath)));
    }

    private void AssertDenial(IOException error)
    {
        Assert.Equal(Denial, error.Message);
        Assert.Null(error.InnerException);
        Assert.Empty(error.Data);
        Assert.DoesNotContain(_root, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("VisibleTail504", error.Message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        var resolved = Path.GetFullPath(_root);
        Assert.Equal(_parent, Path.GetDirectoryName(resolved));
        Assert.StartsWith("coding-agent-semantic-source-504-", Path.GetFileName(resolved), StringComparison.Ordinal);
        Assert.Equal(0, (int)(File.GetAttributes(resolved) & FileAttributes.ReparsePoint));
        Directory.Delete(resolved, recursive: true);
    }

    private sealed record SourceFile(string RelativePath, string Content, byte[] Bytes);
}
