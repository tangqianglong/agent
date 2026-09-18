using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Projects;

/// <summary>
/// 扫描 C#、项目文件、解决方案和说明文档，建立全文索引，并用 Roslyn 补充符号/引用/调用/项目依赖图。
/// Roslyn 分析属于增强能力：即使个别项目包含无法解析的代码，基础文件索引仍然可用。
/// </summary>
public sealed class ProjectIndexer : IProjectIndexer
{
    private readonly AgentOptions _options;

    public ProjectIndexer(AgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // One asynchronous index build and its semantic reread must use the same limits.
        // Keep this copy private; policy changes require a newly constructed indexer.
        _options = new AgentOptions
        {
            MaxIndexFileBytes = options.MaxIndexFileBytes,
            MaxIndexedFileCharacters = options.MaxIndexedFileCharacters,
            MaxProjectIndexCharacters = options.MaxProjectIndexCharacters,
            MaxProjectTreeEntries = options.MaxProjectTreeEntries,
            MaxSemanticSourceCharacters = options.MaxSemanticSourceCharacters,
            MaxSemanticSymbols = options.MaxSemanticSymbols,
            MaxSemanticReferences = options.MaxSemanticReferences,
            MaxSemanticDiagnostics = options.MaxSemanticDiagnostics
        };
    }

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    { ".cs", ".csproj", ".sln", ".slnx", ".md", ".props", ".targets", ".json" };
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    { "bin", "obj", ".git", ".vs", "node_modules", "TestResults", ".agent-workspaces", "coding-agent-workspaces" };

    public async Task<ProjectIndex> BuildIndexAsync(string projectPath, CancellationToken cancellationToken)
    {
        var index = new ProjectIndex { ProjectPath = SafePathGuard.ValidateExistingDirectory(projectPath) };
        SensitiveFilePolicy.EnsureProjectRootAllowedForModelRead(index.ProjectPath);
        var totalCharacters = 0;
        foreach (var file in EnumerateFiles(index.ProjectPath, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SensitiveFilePolicy.IsSensitive(index.ProjectPath, file)) continue;
            var fileName = Path.GetFileName(file);
            var extension = Path.GetExtension(file);
            if (!Extensions.Contains(extension) && !fileName.StartsWith("README", StringComparison.OrdinalIgnoreCase)) continue;

            var safeFile = await SafeFileAccess.ReadAllTextAsync(
                index.ProjectPath,
                file,
                _options.MaxIndexFileBytes,
                cancellationToken);
            if (safeFile is null) continue;

            var fullContent = safeFile.Content;
            var fullContentHash = TextContentHasher.Compute(fullContent);
            var isSensitive = SensitiveFilePolicy.ContainsSensitiveContent(fullContent);
            var content = isSensitive ? "[SENSITIVE CONTENT REDACTED FROM LLM CONTEXT]" : fullContent;
            var isTruncated = content.Length > _options.MaxIndexedFileCharacters;
            if (isTruncated)
                content = content[.._options.MaxIndexedFileCharacters] + "\n/* index truncated: use FileTool for an exact scoped read */";
            if (totalCharacters + content.Length > _options.MaxProjectIndexCharacters) break;
            totalCharacters += content.Length;

            index.Files.Add(new ProjectFileEntry
            {
                RelativePath = Path.GetRelativePath(index.ProjectPath, file).Replace('\\', '/'),
                Extension = extension,
                Size = safeFile.Length,
                LastWriteTime = safeFile.LastWriteTimeUtc,
                ContentHash = fullContentHash,
                Content = content,
                IsContentTruncated = isTruncated,
                IsSensitive = isSensitive
            });
        }

        index.Summary = $"Indexed {index.Files.Count} files ({totalCharacters} prompt characters): " +
                        string.Join(", ", index.Files.GroupBy(item => item.Extension).Select(group => $"{group.Key}:{group.Count()}"));

        var analyzer = new RoslynProjectAnalyzer(_options);
        await analyzer.EnrichAsync(index, cancellationToken);
        index.Summary += $". {index.SemanticSummary}";
        return index;
    }

    public Task<IReadOnlyList<ProjectSearchResult>> SearchAsync(
        ProjectIndex index,
        string query,
        int limit,
        CancellationToken cancellationToken)
    {
        var terms = ProjectSearchAdmission.ValidateAndTokenize(query, limit, cancellationToken);
        ArgumentNullException.ThrowIfNull(index);
        if (terms.Length == 0)
            return Task.FromResult<IReadOnlyList<ProjectSearchResult>>([]);
        var symbolsByFile = index.Symbols
            .GroupBy(symbol =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return symbol.RelativePath;
            }, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var referencesByFile = index.SymbolReferences
            .GroupBy(reference =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return reference.RelativePath;
            }, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        // Retain only final-result candidates; discarded files need no snippet or display strings.
        // The reversed priority makes the worst retained candidate the heap root.
        var candidates = new PriorityQueue<(ProjectFileEntry File, ProjectSymbolEntry[] Symbols), SearchPriority>(
            limit, SearchWorstFirstComparer);
        var ordinal = 0;
        foreach (var file in index.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            symbolsByFile.TryGetValue(file.RelativePath, out var symbols);
            referencesByFile.TryGetValue(file.RelativePath, out var references);
            symbols ??= [];
            references ??= [];

            var textScore = terms.Sum(term =>
                (file.RelativePath.Contains(term, StringComparison.OrdinalIgnoreCase) ? 8 : 0) +
                CountOccurrences(file.Content, term));
            var semanticScore = terms.Sum(term =>
                symbols.Sum(symbol => ScoreSymbol(symbol, term)) +
                references.Count(reference => reference.TargetQualifiedName.Contains(term, StringComparison.OrdinalIgnoreCase)) * 2);

            var score = textScore + semanticScore;
            if (score > 0)
            {
                var priority = new SearchPriority(score, file.RelativePath, ordinal);
                if (candidates.Count < limit) candidates.Enqueue((file, symbols), priority);
                else candidates.EnqueueDequeue((file, symbols), priority);
            }
            ordinal++;
        }

        var results = candidates.UnorderedItems
            .OrderByDescending(item => item.Priority.Score)
            .ThenBy(item => item.Priority.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Priority.Ordinal)
            .Select(item =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = item.Element.File;
                var symbols = item.Element.Symbols;
                var firstTextMatch = terms.Select(term => file.Content.IndexOf(term, StringComparison.OrdinalIgnoreCase))
                    .Where(position => position >= 0)
                    .DefaultIfEmpty(0)
                    .Min();
                var start = Math.Max(0, firstTextMatch - 200);
                var length = Math.Min(800, file.Content.Length - start);
                var matchedSymbols = symbols
                    .Where(symbol => terms.Any(term => SymbolContains(symbol, term)))
                    .OrderByDescending(symbol => terms.Sum(term => ScoreSymbol(symbol, term)))
                    .Select(symbol => $"{symbol.Kind} {symbol.QualifiedName} (line {symbol.Line})")
                    .Distinct(StringComparer.Ordinal)
                    .Take(12)
                    .ToList();

                return new ProjectSearchResult
                {
                    RelativePath = file.RelativePath,
                    Score = item.Priority.Score,
                    Snippet = length > 0 ? file.Content.Substring(start, length) : string.Empty,
                    MatchedSymbols = matchedSymbols
                };
            })
            .ToArray();

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<ProjectSearchResult>>(results);
    }

    private readonly record struct SearchPriority(int Score, string RelativePath, int Ordinal);

    private static readonly IComparer<SearchPriority> SearchWorstFirstComparer =
        Comparer<SearchPriority>.Create(static (left, right) =>
        {
            var score = left.Score.CompareTo(right.Score);
            if (score != 0) return score;
            var path = StringComparer.OrdinalIgnoreCase.Compare(right.RelativePath, left.RelativePath);
            // LINQ ranking was stable even when paths differ only by case; the heap is not.
            return path != 0 ? path : right.Ordinal.CompareTo(left.Ordinal);
        });

    private static int ScoreSymbol(ProjectSymbolEntry symbol, string term)
    {
        var score = 0;
        if (symbol.Name.Equals(term, StringComparison.OrdinalIgnoreCase)) score += 20;
        else if (symbol.Name.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 12;
        if (symbol.QualifiedName.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 6;
        if (symbol.Interfaces.Any(item => item.Contains(term, StringComparison.OrdinalIgnoreCase))) score += 5;
        if (symbol.BaseTypes.Any(item => item.Contains(term, StringComparison.OrdinalIgnoreCase))) score += 5;
        return score;
    }

    private static bool SymbolContains(ProjectSymbolEntry symbol, string term) =>
        symbol.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        symbol.QualifiedName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        symbol.Interfaces.Any(item => item.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
        symbol.BaseTypes.Any(item => item.Contains(term, StringComparison.OrdinalIgnoreCase));

    private IEnumerable<string> EnumerateFiles(string root, CancellationToken cancellationToken) =>
        SafeFileTree.EnumerateFiles(root, IgnoredDirectories, _options.MaxProjectTreeEntries, cancellationToken);

    private static int CountOccurrences(string content, string term)
    {
        var count = 0;
        var position = 0;
        while ((position = content.IndexOf(term, position, StringComparison.OrdinalIgnoreCase)) >= 0 && count < 20)
        {
            count++;
            position += term.Length;
        }
        return count;
    }
}





