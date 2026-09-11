namespace CodingAgent.Infrastructure.Projects;

/// <summary>Bounds search parsing and scoring multipliers before index construction or traversal.</summary>
internal static class ProjectSearchAdmission
{
    internal const int MaximumQueryCharacters = 4_096;
    internal const int MaximumDistinctTerms = 64;
    internal const int MaximumResults = 100;

    internal static string[] ValidateAndTokenize(string query, int limit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(query);
        if (query.Length > MaximumQueryCharacters)
            throw new ArgumentException("Project search query exceeds the 4096-character limit.", nameof(query));
        if (limit is < 1 or > MaximumResults)
            throw new ArgumentOutOfRangeException(nameof(limit), "Project search result limit must be between 1 and 100.");

        // Check characters before Split: a term limit alone would still admit unbounded parsing.
        var terms = query.Split([' ', '\t', '\r', '\n', '.', '/', '\\', '_', '-', ':', '(', ')', '<', '>'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (terms.Length > MaximumDistinctTerms)
            throw new ArgumentException("Project search query exceeds the 64-distinct-term limit.", nameof(query));
        cancellationToken.ThrowIfCancellationRequested();
        return terms;
    }
}
