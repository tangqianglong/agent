using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class ProjectSearchAdmissionTests
{
    [Theory]
    [InlineData("too-long", 1, "query")]
    [InlineData("too-many-terms", 1, "query")]
    [InlineData("utf16-too-long", 1, "query")]
    [InlineData("null", 1, "query")]
    [InlineData("valid", 0, "limit")]
    [InlineData("valid", -1, "limit")]
    [InlineData("valid", int.MinValue, "limit")]
    [InlineData("valid", 101, "limit")]
    [InlineData("valid", int.MaxValue, "limit")]
    public async Task DirectSearch_RejectsInvalidAdmissionBeforeReadingIndex(string input, int limit, string parameter)
    {
        var query = Query(input);
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            new ProjectIndexer(new AgentOptions()).SearchAsync(UnreadableIndex(), query!, limit, default));

        Assert.Equal(parameter, error.ParamName);
        Assert.DoesNotContain("private-query-marker", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("too-long", 1, "query")]
    [InlineData("too-many-terms", 1, "query")]
    [InlineData("utf16-too-long", 1, "query")]
    [InlineData("null", 1, "query")]
    [InlineData("valid", 0, "limit")]
    [InlineData("valid", -1, "limit")]
    [InlineData("valid", int.MinValue, "limit")]
    [InlineData("valid", 101, "limit")]
    [InlineData("valid", int.MaxValue, "limit")]
    public async Task FileTool_RejectsInvalidAdmissionBeforePathOrIndexWork(string input, int limit, string parameter)
    {
        var paths = new ProbePaths();
        var indexer = new ProbeIndexer();
        var tool = new FileTool(paths, indexer, new AgentOptions());

        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            tool.SearchFilesAsync("not-accessed", Query(input)!, limit, default));

        Assert.Equal(parameter, error.ParamName);
        Assert.DoesNotContain("private-query-marker", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, paths.Validations);
        Assert.Equal(0, indexer.Builds);
        Assert.Equal(0, indexer.Searches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectSearch_PreCancelledCallerWinsBeforeIndexOrArguments(bool invalid)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ProjectIndexer(new AgentOptions()).SearchAsync(
                UnreadableIndex(), invalid ? null! : "valid", invalid ? 0 : 1, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileTool_PreCancelledCallerNeverStartsPathOrIndexWork(bool invalid)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var paths = new ProbePaths();
        var indexer = new ProbeIndexer();
        var tool = new FileTool(paths, indexer, new AgentOptions());
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tool.SearchFilesAsync("not-accessed", invalid ? null! : "valid", invalid ? 0 : 1, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, paths.Validations);
        Assert.Equal(0, indexer.Builds);
        Assert.Equal(0, indexer.Searches);
    }

    [Fact]
    public async Task FileTool_CancelledDuringPathValidationDoesNotBuild()
    {
        using var cancellation = new CancellationTokenSource();
        var paths = new ProbePaths { OnValidate = cancellation.Cancel };
        var indexer = new ProbeIndexer();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FileTool(paths, indexer, new AgentOptions()).SearchFilesAsync("project", "term", 1, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, paths.Validations);
        Assert.Equal(0, indexer.Builds);
        Assert.Equal(0, indexer.Searches);
    }

    [Fact]
    public async Task FileTool_CancelledDuringNonCooperativeBuildDoesNotSearch()
    {
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource<ProjectIndex>(TaskCreationOptions.RunContinuationsAsynchronously);
        var indexer = new ProbeIndexer { Build = () => completion.Task };
        var operation = new FileTool(new ProbePaths(), indexer, new AgentOptions())
            .SearchFilesAsync("project", "term", 1, cancellation.Token);
        Assert.Equal(1, indexer.Builds);
        Assert.False(operation.IsCompleted);
        cancellation.Cancel();
        completion.SetResult(new ProjectIndex());
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, indexer.Searches);
    }

    [Fact]
    public async Task FileTool_CancelledDuringNonCooperativeSearchDoesNotPublishResult()
    {
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource<IReadOnlyList<ProjectSearchResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var indexer = new ProbeIndexer { Search = () => completion.Task };
        var operation = new FileTool(new ProbePaths(), indexer, new AgentOptions())
            .SearchFilesAsync("project", "term", 1, cancellation.Token);
        Assert.Equal(1, indexer.Searches);
        Assert.False(operation.IsCompleted);
        cancellation.Cancel();
        completion.SetResult([new ProjectSearchResult { RelativePath = "not-published" }]);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    [InlineData("./\\_-:()<>")]
    public async Task DirectSearch_EmptyTermsReturnEmptyWithoutEnumeratingIndex(string query)
    {
        Assert.Empty(await new ProjectIndexer(new AgentOptions()).SearchAsync(UnreadableIndex(), query, 1, default));
    }

    [Fact]
    public async Task DirectSearch_NullIndexIsRejectedExplicitly()
    {
        var error = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            new ProjectIndexer(new AgentOptions()).SearchAsync(null!, "valid", 1, default));
        Assert.Equal("index", error.ParamName);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public async Task DirectSearch_LegalResultBoundRetainsRankingAndTieBreak(int limit)
    {
        var index = new ProjectIndex
        {
            Files = Enumerable.Range(0, 105).Reverse().Select(i => new ProjectFileEntry
            {
                RelativePath = $"src/{i:D3}.txt",
                Content = i == 104 ? "target target target" : "target"
            }).ToList()
        };
        var result = await new ProjectIndexer(new AgentOptions()).SearchAsync(index, "target", limit, default);
        Assert.Equal(limit, result.Count);
        Assert.Equal("src/104.txt", result[0].RelativePath);
        Assert.Equal(3, result[0].Score);
        Assert.Equal("target target target", result[0].Snippet);
        Assert.Equal(Enumerable.Range(0, limit - 1).Select(i => $"src/{i:D3}.txt"), result.Skip(1).Select(r => r.RelativePath));
    }

    [Fact]
    public async Task DirectSearch_Exactly4096CharactersAreAcceptedWithoutTruncation()
    {
        var query = new string('x', 4096);
        var index = new ProjectIndex { Files = [new ProjectFileEntry { RelativePath = "a.txt", Content = query }] };
        var result = Assert.Single(await new ProjectIndexer(new AgentOptions()).SearchAsync(index, query, 1, default));
        Assert.Equal(1, result.Score);
    }

    [Fact]
    public async Task DirectSearch_Exactly64DistinctTermsAndCaseDuplicatesKeepScoring()
    {
        var terms = Enumerable.Range(0, 64).Select(i => $"needle{i:D3}").ToArray();
        var text = string.Join(' ', terms);
        var index = new ProjectIndex { Files = [new ProjectFileEntry { RelativePath = "a.txt", Content = text }] };
        var query = text + " " + text.ToUpperInvariant();
        var result = Assert.Single(await new ProjectIndexer(new AgentOptions()).SearchAsync(index, query, 1, default));
        Assert.Equal(64, result.Score);
    }

    [Fact]
    public async Task DirectSearch_ExistingSeparatorSetAndOrdinalDeduplicationArePreserved()
    {
        const string query = "alpha.beta/gamma\\delta_epsilon-zeta:eta(theta)<iota> ALPHA";
        var index = new ProjectIndex
        {
            Files = [new ProjectFileEntry { RelativePath = "a.txt", Content = "alpha beta gamma delta epsilon zeta eta theta iota" }]
        };
        var once = await new ProjectIndexer(new AgentOptions()).SearchAsync(index, query, 1, default);
        var equivalent = await new ProjectIndexer(new AgentOptions()).SearchAsync(index, "alpha beta gamma delta epsilon zeta eta theta iota", 1, default);
        Assert.Equal(Assert.Single(equivalent).Score, Assert.Single(once).Score);
    }

    [Fact]
    public async Task FileTool_ValidRequestKeepsNormalizedPathQueryLimitTokenAndResult()
    {
        using var cancellation = new CancellationTokenSource();
        var result = new ProjectSearchResult { RelativePath = "result.txt" };
        var indexer = new ProbeIndexer { Search = () => Task.FromResult<IReadOnlyList<ProjectSearchResult>>([result]) };
        var paths = new ProbePaths();
        var actual = await new FileTool(paths, indexer, new AgentOptions())
            .SearchFilesAsync("project", "original.query", 100, cancellation.Token);
        Assert.Same(result, Assert.Single(actual));
        Assert.Equal(1, paths.Validations);
        Assert.Equal(1, indexer.Builds);
        Assert.Equal(1, indexer.Searches);
        Assert.Equal("normalized", indexer.BuiltPath);
        Assert.Equal("original.query", indexer.SearchedQuery);
        Assert.Equal(100, indexer.SearchedLimit);
        Assert.Equal(cancellation.Token, indexer.BuildToken);
        Assert.Equal(cancellation.Token, indexer.SearchToken);
    }

    private static string? Query(string input) => input switch
    {
        "too-long" => "private-query-marker" + new string('x', 4096),
        "too-many-terms" => string.Join(' ', Enumerable.Range(0, 65).Select(i => $"term{i}")),
        "utf16-too-long" => string.Concat(Enumerable.Repeat("\U0001F600", 2049)),
        "null" => null,
        _ => "valid"
    };

    // Invalid lists are tripwires: admission must finish before retained index enumeration.
    private static ProjectIndex UnreadableIndex() => new() { Files = null!, Symbols = null!, SymbolReferences = null! };

    private sealed class ProbePaths : IProjectPathValidator
    {
        public int Validations { get; private set; }
        public Action? OnValidate { get; init; }
        public string ValidateAndNormalize(string projectPath)
        {
            Validations++;
            OnValidate?.Invoke();
            return "normalized";
        }
        public string ResolveContainedPath(string projectPath, string relativePath) => throw new NotSupportedException();
    }

    private sealed class ProbeIndexer : IProjectIndexer
    {
        public int Builds { get; private set; }
        public int Searches { get; private set; }
        public string? BuiltPath { get; private set; }
        public string? SearchedQuery { get; private set; }
        public int SearchedLimit { get; private set; }
        public CancellationToken BuildToken { get; private set; }
        public CancellationToken SearchToken { get; private set; }
        public Func<Task<ProjectIndex>> Build { get; init; } = () => Task.FromResult(new ProjectIndex());
        public Func<Task<IReadOnlyList<ProjectSearchResult>>> Search { get; init; } = () => Task.FromResult<IReadOnlyList<ProjectSearchResult>>([]);
        public Task<ProjectIndex> BuildIndexAsync(string projectPath, CancellationToken cancellationToken)
        {
            Builds++;
            BuiltPath = projectPath;
            BuildToken = cancellationToken;
            return Build();
        }
        public Task<IReadOnlyList<ProjectSearchResult>> SearchAsync(ProjectIndex index, string query, int limit, CancellationToken cancellationToken)
        {
            Searches++;
            SearchedQuery = query;
            SearchedLimit = limit;
            SearchToken = cancellationToken;
            return Search();
        }
    }
}
