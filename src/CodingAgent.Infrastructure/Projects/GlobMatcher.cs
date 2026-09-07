using System.Text.RegularExpressions;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.Infrastructure.Projects;

internal static partial class GlobMatcher
{
    private const string BudgetMessage = "Allowed-path matching exceeded its safety budget.";
    private static readonly TimeSpan MatchBudget = TimeSpan.FromMilliseconds(250);

    public static bool IsMatch(string relativePath, IEnumerable<string> patterns)
    {
        ValidateLength(relativePath);
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        return patterns.Any(pattern => IsMatch(normalized, pattern));
    }

    public static bool IsMatch(string relativePath, string pattern)
    {
        // Bound raw inputs before normalization, escaping, or the unrestricted-pattern shortcut.
        ValidateLength(relativePath);
        ValidateLength(pattern);
        pattern = pattern.Replace('\\', '/').TrimStart('/');
        if (pattern is "**" or "*") return true;

        var regex = @"\A" + Regex.Escape(pattern)
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]") + @"\z";
        try
        {
            return Regex.IsMatch(relativePath, regex,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                MatchBudget);
        }
        catch (Exception error) when (error is RegexMatchTimeoutException or NotSupportedException)
        {
            // Engine complexity/timeout rejection is terminal; never fall back to backtracking or '*'.
            throw new InvalidOperationException(BudgetMessage);
        }
    }

    private static void ValidateLength(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > DeveloperSessionCompletionArtifactProtocol.MaximumFilePathCharacters)
            throw new InvalidOperationException(BudgetMessage);
    }
}
