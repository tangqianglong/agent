using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

// Frozen verbatim search/scoring implementation from d742e494; no optimized helpers.
internal static class Round729ProjectSearchOracle
{
    internal static Task<IReadOnlyList<ProjectSearchResult>> SearchAsync(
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

        var results = index.Files.Select(file =>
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
                Score = textScore + semanticScore,
                Snippet = length > 0 ? file.Content.Substring(start, length) : string.Empty,
                MatchedSymbols = matchedSymbols
            };
        })
            .Where(result => result.Score > 0)
            .OrderByDescending(result => result.Score)
            .ThenBy(result => result.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToArray();

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<ProjectSearchResult>>(results);
    }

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
