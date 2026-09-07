using System.Text;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Projects;

/// <summary>把可序列化语义图压缩为适合 LLM 的确定性文本上下文。</summary>
internal static class ProjectSemanticContextFormatter
{
    public static string FormatOverview(ProjectIndex index, int maxSymbols = 500, int maxCharacters = int.MaxValue)
    {
        var builder = new SemanticTextBuilder(maxCharacters)
            .AppendLine(index.SemanticSummary)
            .AppendLine("Project dependency graph:");

        foreach (var project in index.Projects.Take(100))
        {
            builder.Append("- ").Append(project.RelativePath)
                .Append(" | tfm=").AppendSeparated(",", project.TargetFrameworks)
                .Append(" | projectRefs=").AppendSeparated(",", project.ProjectReferences)
                .Append(" | packages=");
            var firstPackage = true;
            foreach (var package in project.PackageReferences)
            {
                if (!firstPackage) builder.Append(',');
                firstPackage = false;
                builder.Append(package.Name).Append('@').Append(package.Version);
            }
            builder.AppendLine();
        }

        builder.AppendLine("Important declared symbols:");
        foreach (var symbol in index.Symbols
                     .Where(item => item.Kind is "Class" or "Interface" or "Struct" or "Record" or "Enum" or "Delegate")
                     .OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(item => item.Line)
                     .Take(maxSymbols))
        {
            builder.Append("- ").Append(symbol.Kind).Append(' ').Append(symbol.QualifiedName)
                .Append(" @ ").Append(symbol.RelativePath).Append(':').Append(symbol.Line);
            if (symbol.BaseTypes.Count > 0) builder.Append(" | bases=").AppendSeparated(",", symbol.BaseTypes);
            if (symbol.Interfaces.Count > 0) builder.Append(" | interfaces=").AppendSeparated(",", symbol.Interfaces);
            builder.AppendLine();
        }

        return builder.ToString();
    }

    public static string FormatForFiles(ProjectIndex index, IEnumerable<string> filePaths, int maxEdges = 300, int maxCharacters = int.MaxValue)
    {
        var paths = filePaths.Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var symbols = index.Symbols.Where(item => paths.Contains(item.RelativePath)).ToArray();
        var symbolIds = symbols.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var builder = new SemanticTextBuilder(maxCharacters).AppendLine("Roslyn semantic context for selected files:");

        foreach (var symbol in symbols.OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Line))
        {
            builder.Append("- DEFINE ").Append(symbol.Kind).Append(' ').Append(symbol.QualifiedName)
                .Append(" @ ").Append(symbol.RelativePath).Append(':').Append(symbol.Line);
            if (symbol.Interfaces.Count > 0) builder.Append(" implements ").AppendSeparated(", ", symbol.Interfaces);
            if (symbol.BaseTypes.Count > 0) builder.Append(" extends ").AppendSeparated(", ", symbol.BaseTypes);
            builder.AppendLine();
        }

        foreach (var edge in index.CallGraph
                     .Where(item => paths.Contains(item.RelativePath) ||
                                    symbolIds.Contains(item.CallerSymbolId) ||
                                    symbolIds.Contains(item.CalleeSymbolId))
                     .DistinctBy(item => $"{item.CallerSymbolId}|{item.CalleeSymbolId}|{item.RelativePath}|{item.Line}")
                     .Take(maxEdges))
        {
            builder.Append("- CALL ").Append(edge.CallerQualifiedName).Append(" -> ").Append(edge.CalleeQualifiedName)
                .Append(" @ ").Append(edge.RelativePath).Append(':').AppendLine(edge.Line.ToString());
        }

        var inboundReferences = index.SymbolReferences
            .Where(item => symbolIds.Contains(item.TargetSymbolId) && !paths.Contains(item.RelativePath))
            .Take(maxEdges);
        foreach (var reference in inboundReferences)
        {
            builder.Append("- INBOUND ").Append(reference.ReferenceKind).Append(" from ")
                .Append(reference.RelativePath).Append(':').Append(reference.Line)
                .Append(" to ").AppendLine(reference.TargetQualifiedName);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Checks each text fragment before copying it; never materialize a joined list merely to reject it.
    /// This bounds semantic output, not the already-owned index or LINQ selection metadata.
    /// </summary>
    private sealed class SemanticTextBuilder
    {
        private readonly int _maximumCharacters;
        private readonly StringBuilder _builder = new();

        public SemanticTextBuilder(int maximumCharacters)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maximumCharacters);
            _maximumCharacters = maximumCharacters;
        }

        public SemanticTextBuilder Append(string? value)
        {
            EnsureFits(value?.Length ?? 0);
            _builder.Append(value);
            return this;
        }

        public SemanticTextBuilder Append(char value)
        {
            EnsureFits(1);
            _builder.Append(value);
            return this;
        }

        // Preserve StringBuilder's current-culture integer formatting.
        public SemanticTextBuilder Append(int value) => Append(value.ToString());
        public SemanticTextBuilder AppendLine() => Append(Environment.NewLine);
        public SemanticTextBuilder AppendLine(string? value) => Append(value).AppendLine();

        public SemanticTextBuilder AppendSeparated(string separator, IEnumerable<string> values)
        {
            var first = true;
            foreach (var value in values)
            {
                if (!first) Append(separator);
                first = false;
                Append(value);
            }
            return this;
        }

        private void EnsureFits(int characters)
        {
            if ((long)_builder.Length + characters > _maximumCharacters)
                throw new InvalidOperationException($"Semantic context 超过硬上限 {_maximumCharacters} 字符；拒绝构建不完整上下文。");
        }

        public override string ToString() => _builder.ToString();
    }

    public static IReadOnlyList<ProjectFileEntry> SelectRelevantFiles(ProjectIndex index, TaskStep step, int limit)
    {
        var terms = Tokenize(step.Title + " " + step.Description + " " + step.Module + " " + string.Join(' ', step.TargetFiles));
        var symbolScores = index.Symbols
            .GroupBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Sum(symbol => terms.Sum(term => ScoreSymbol(symbol, term))),
                StringComparer.OrdinalIgnoreCase);

        var initial = index.Files.Select(file =>
        {
            symbolScores.TryGetValue(file.RelativePath, out var semanticScore);
            return new RankedFile(
                file,
                GlobMatcher.IsMatch(file.RelativePath, step.AllowedPaths),
                step.TargetFiles.Any(path => file.RelativePath.Equals(NormalizePath(path), StringComparison.OrdinalIgnoreCase)),
                terms.Count(term => file.RelativePath.Contains(term, StringComparison.OrdinalIgnoreCase)) * 6 +
                terms.Count(term => file.Content.Contains(term, StringComparison.OrdinalIgnoreCase)) + semanticScore);
        }).ToArray();

        // 从直接命中的符号沿调用图和引用图扩展一跳，把接口实现、调用方和被调用方一起交给开发角色。
        var seedPaths = initial.Where(item => item.Target || item.Allowed || item.Score > 0)
            .OrderByDescending(item => item.Target)
            .ThenByDescending(item => item.Score)
            .Take(Math.Max(8, limit / 2))
            .Select(item => item.File.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seedSymbolIds = index.Symbols.Where(item => seedPaths.Contains(item.RelativePath))
            .Select(item => item.Id)
            .ToHashSet(StringComparer.Ordinal);
        var neighborSymbolIds = index.CallGraph
            .Where(edge => seedSymbolIds.Contains(edge.CallerSymbolId) || seedSymbolIds.Contains(edge.CalleeSymbolId))
            .SelectMany(edge => new[] { edge.CallerSymbolId, edge.CalleeSymbolId })
            .Concat(index.SymbolReferences.Where(reference => seedSymbolIds.Contains(reference.TargetSymbolId))
                .Select(reference => reference.SourceSymbolId))
            .ToHashSet(StringComparer.Ordinal);
        var neighborPaths = index.Symbols.Where(item => neighborSymbolIds.Contains(item.Id))
            .Select(item => item.RelativePath)
            .Concat(index.SymbolReferences.Where(item => seedSymbolIds.Contains(item.TargetSymbolId)).Select(item => item.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return initial
            .Select(item => item with { Score = item.Score + (neighborPaths.Contains(item.File.RelativePath) ? 15 : 0) })
            .Where(item => item.Allowed || item.Target || item.Score > 0)
            .OrderByDescending(item => item.Target)
            .ThenByDescending(item => item.Allowed)
            .ThenByDescending(item => item.Score)
            .ThenBy(item => item.File.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(item => item.File)
            .ToArray();
    }

    private static int ScoreSymbol(ProjectSymbolEntry symbol, string term)
    {
        var score = 0;
        if (symbol.Name.Equals(term, StringComparison.OrdinalIgnoreCase)) score += 20;
        else if (symbol.Name.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 10;
        if (symbol.QualifiedName.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 5;
        if (symbol.Interfaces.Any(item => item.Contains(term, StringComparison.OrdinalIgnoreCase))) score += 5;
        if (symbol.BaseTypes.Any(item => item.Contains(term, StringComparison.OrdinalIgnoreCase))) score += 5;
        return score;
    }

    private static string[] Tokenize(string value) => value
        .Split([' ', '\t', '\r', '\n', '.', '/', '\\', '_', '-', ':', '(', ')', '<', '>'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static string NormalizePath(string path) => path.Replace('\\', '/');

    private sealed record RankedFile(ProjectFileEntry File, bool Allowed, bool Target, int Score);
}
