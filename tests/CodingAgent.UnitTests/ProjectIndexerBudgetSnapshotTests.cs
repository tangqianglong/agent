using System.Text;
using System.Text.Json;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class ProjectIndexerBudgetSnapshotTests
{
    private static readonly string[] Limits =
    [
        nameof(AgentOptions.MaxIndexFileBytes), nameof(AgentOptions.MaxIndexedFileCharacters),
        nameof(AgentOptions.MaxProjectIndexCharacters), nameof(AgentOptions.MaxProjectTreeEntries),
        nameof(AgentOptions.MaxSemanticSourceCharacters), nameof(AgentOptions.MaxSemanticSymbols),
        nameof(AgentOptions.MaxSemanticReferences), nameof(AgentOptions.MaxSemanticDiagnostics)
    ];

    public static IEnumerable<object[]> Mutations()
    {
        foreach (var limit in Limits)
            foreach (var raiseLimit in new[] { false, true })
                yield return [limit, raiseLimit];
    }

    [Theory, MemberData(nameof(Mutations))]
    public async Task ConstructionSnapshot_PreservesAllIndexBudgets_WhileNewInstancesAdoptChanges(
        string limit, bool raiseLimit)
    {
        using var fixture = new OwnedFiles();
        var shared = Options();
        SetLimit(shared, limit, low: raiseLimit);
        var indexer = new ProjectIndexer(shared);
        var expected = await Observe(indexer, fixture.Root);
        AssertExpectedBoundary(expected, limit, low: raiseLimit);

        SetLimit(shared, limit, low: !raiseLimit);
        // The same fixture must really distinguish both configurations, not pass vacuously.
        var newlyConfigured = await Observe(new ProjectIndexer(shared), fixture.Root);
        AssertExpectedBoundary(newlyConfigured, limit, low: !raiseLimit);
        Assert.NotEqual(expected, newlyConfigured);
        var observed = await Observe(indexer, fixture.Root);
        Assert.Equal(expected, observed);
        Assert.Equal(expected, await Observe(indexer, fixture.Root));
        fixture.AssertUnchanged();
    }

    [Fact]
    public async Task UnchangedConfiguration_PreservesIndexSemanticsAndIndependentInstances()
    {
        using var fixture = new OwnedFiles();
        var shared = Options();
        var indexer = new ProjectIndexer(shared);
        var first = await Observe(indexer, fixture.Root);
        Assert.Null(first.Error);
        Assert.Equal(2, first.Files);
        Assert.True(first.Symbols > 1);
        Assert.True(first.References > 1);
        Assert.True(first.Diagnostics > 1);
        Assert.Equal(first, await Observe(indexer, fixture.Root));
        Assert.Equal(first, await Observe(new ProjectIndexer(shared), fixture.Root));
        fixture.AssertUnchanged();
    }

    [Fact]
    public async Task CallerCancellation_RemainsAuthoritative_WithoutPoisoningLaterBuild()
    {
        using var fixture = new OwnedFiles();
        var indexer = new ProjectIndexer(Options());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            indexer.BuildIndexAsync(fixture.Root, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(2, (await indexer.BuildIndexAsync(fixture.Root, CancellationToken.None)).Files.Count);
        fixture.AssertUnchanged();
    }

    private static AgentOptions Options() => new()
    {
        MaxIndexFileBytes = 4_096, MaxIndexedFileCharacters = 4_096,
        MaxProjectIndexCharacters = 4_096, MaxProjectTreeEntries = 16,
        MaxSemanticSourceCharacters = 4_096, MaxSemanticSymbols = 64,
        MaxSemanticReferences = 64, MaxSemanticDiagnostics = 16
    };

    private static void SetLimit(AgentOptions options, string limit, bool low)
    {
        switch (limit)
        {
            case nameof(AgentOptions.MaxIndexFileBytes): options.MaxIndexFileBytes = low ? 16 : 4_096; break;
            case nameof(AgentOptions.MaxIndexedFileCharacters): options.MaxIndexedFileCharacters = low ? 12 : 4_096; break;
            case nameof(AgentOptions.MaxProjectIndexCharacters): options.MaxProjectIndexCharacters = low ? 20 : 4_096; break;
            case nameof(AgentOptions.MaxProjectTreeEntries): options.MaxProjectTreeEntries = low ? 1 : 16; break;
            case nameof(AgentOptions.MaxSemanticSourceCharacters): options.MaxSemanticSourceCharacters = low ? 1 : 4_096; break;
            case nameof(AgentOptions.MaxSemanticSymbols): options.MaxSemanticSymbols = low ? 1 : 64; break;
            case nameof(AgentOptions.MaxSemanticReferences): options.MaxSemanticReferences = low ? 1 : 64; break;
            case nameof(AgentOptions.MaxSemanticDiagnostics): options.MaxSemanticDiagnostics = low ? 1 : 16; break;
            default: throw new ArgumentOutOfRangeException(nameof(limit));
        }
    }

    private static void AssertExpectedBoundary(Observation result, string limit, bool low)
    {
        if (low && limit is nameof(AgentOptions.MaxProjectTreeEntries) or nameof(AgentOptions.MaxSemanticSourceCharacters))
        {
            Assert.NotNull(result.Error);
            Assert.StartsWith(typeof(IOException).FullName!, result.Error, StringComparison.Ordinal);
            Assert.Contains(limit == nameof(AgentOptions.MaxProjectTreeEntries)
                ? SafeFileTree.EntryLimitExceededMessage : "Semantic source text exceeds", result.Error, StringComparison.Ordinal);
            return;
        }
        Assert.Null(result.Error);
        if (!low)
        {
            Assert.Equal(2, result.Files);
            Assert.True(result.Symbols > 1);
            Assert.True(result.References > 1);
            Assert.True(result.Diagnostics > 1);
            Assert.Equal(0, result.TruncatedFiles);
            return;
        }
        switch (limit)
        {
            case nameof(AgentOptions.MaxIndexFileBytes):
            case nameof(AgentOptions.MaxProjectIndexCharacters): Assert.Equal(0, result.Files); break;
            case nameof(AgentOptions.MaxIndexedFileCharacters): Assert.Equal(2, result.TruncatedFiles); break;
            case nameof(AgentOptions.MaxSemanticSymbols): Assert.Equal(1, result.Symbols); break;
            case nameof(AgentOptions.MaxSemanticReferences): Assert.Equal(1, result.References); break;
            case nameof(AgentOptions.MaxSemanticDiagnostics): Assert.Equal(1, result.Diagnostics); break;
            default: throw new ArgumentOutOfRangeException(nameof(limit));
        }
    }

    private static async Task<Observation> Observe(ProjectIndexer indexer, string root)
    {
        try
        {
            var index = await indexer.BuildIndexAsync(root, CancellationToken.None);
            // Roslyn can reorder diagnostics across compilations. Preserve every value and
            // duplicate while normalizing that order and the wall-clock observation only.
            index.IndexedAt = DateTimeOffset.UnixEpoch;
            index.Diagnostics = index.Diagnostics.OrderBy(item => JsonSerializer.Serialize(item), StringComparer.Ordinal).ToList();
            return new(null, JsonSerializer.Serialize(index), index.Files.Count, index.Symbols.Count,
                index.SymbolReferences.Count, index.Diagnostics.Count, index.Files.Count(file => file.IsContentTruncated));
        }
        catch (IOException error)
        {
            return new(error.GetType().FullName + ": " + error.Message, null, 0, 0, 0, 0, 0);
        }
    }

    private sealed record Observation(string? Error, string? IndexJson, int Files, int Symbols,
        int References, int Diagnostics, int TruncatedFiles);

    private sealed class OwnedFiles : IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.GetTempPath());
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        public string Root { get; }

        public OwnedFiles()
        {
            Root = Path.Combine(_parent, "coding-agent-index-snapshot-668-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Write("notes.md", "# Index budget fixture\nThis small synthetic document is not copied from the workspace.\n");
            Write("Example.cs", "public class SnapshotExample { public static int Value = 1; public int First() => Value; public int Second() => First(); MissingOne a; MissingTwo b; }\n");
        }

        private void Write(string name, string text)
        {
            var path = Path.Combine(Root, name);
            var bytes = new UTF8Encoding(false).GetBytes(text);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes);
            _files.Add(path, bytes);
        }

        public void AssertUnchanged()
        {
            foreach (var (path, bytes) in _files) Assert.Equal(bytes, File.ReadAllBytes(path));
        }

        public void Dispose()
        {
            var resolved = Path.GetFullPath(Root);
            Assert.Equal(Path.TrimEndingDirectorySeparator(_parent), Path.GetDirectoryName(resolved));
            Assert.StartsWith("coding-agent-index-snapshot-668-", Path.GetFileName(resolved), StringComparison.Ordinal);
            Assert.Equal(resolved, SafePathGuard.ValidateExistingDirectory(resolved));
            foreach (var path in _files.Keys)
            {
                Assert.Equal(resolved, Path.GetDirectoryName(Path.GetFullPath(path)));
                Assert.Equal(0, (int)(File.GetAttributes(path) & FileAttributes.ReparsePoint));
                File.Delete(path);
            }
            // Never recursively delete unexpected content or another caller's directory.
            Directory.Delete(resolved, recursive: false);
        }
    }
}
