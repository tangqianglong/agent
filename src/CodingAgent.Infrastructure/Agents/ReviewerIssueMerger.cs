using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Agents;

// Inputs are the Reviewer's private completed-result snapshots, not client-owned DTOs.
internal static class ReviewerIssueMerger
{
    public static List<ReviewIssue> Merge(IReadOnlyList<ReviewResult> reviews)
    {
        var positions = new Dictionary<IssueKey, int>(IssueKeyComparer.Instance);
        var winners = new List<ReviewIssue>();
        foreach (var review in reviews)
        foreach (var issue in review.Issues)
        {
            var key = new IssueKey(issue.FilePath, issue.Line, issue.Category, issue.Problem);
            // Preserve the old null-path/problem rejection, including its exception type.
            // AsSpan alone would turn a null string into an accepted empty key.
            _ = key.Path.Length;
            _ = key.Problem.Length;
            if (positions.TryGetValue(key, out var position))
            {
                // The first highest-severity occurrence wins ties, as in stable OrderBy.
                if (issue.Severity > winners[position].Severity) winners[position] = issue;
            }
            else
            {
                positions.Add(key, winners.Count);
                winners.Add(issue);
            }
        }
        // Retain first group order for equal final sort keys; don't rely on dictionary order.
        return winners.OrderByDescending(issue => issue.Severity)
            .ThenBy(issue => issue.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(issue => issue.Line).ToList();
    }

    private readonly record struct IssueKey(string Path, int? Line, ReviewCategory Category, string Problem);

    private sealed class IssueKeyComparer : IEqualityComparer<IssueKey>
    {
        public static IssueKeyComparer Instance { get; } = new();
        private const int ChunkCharacters = 64;

        public bool Equals(IssueKey left, IssueKey right) =>
            left.Line == right.Line && left.Category == right.Category &&
            EqualUpper(left.Path.AsSpan(), right.Path.AsSpan(), normalizeSlashes: true) &&
            EqualUpper(left.Problem.AsSpan().Trim(), right.Problem.AsSpan().Trim(), normalizeSlashes: false);

        public int GetHashCode(IssueKey key)
        {
            var hash = new HashCode();
            hash.Add(key.Line);
            hash.Add(key.Category);
            AddUpperHash(ref hash, key.Path.AsSpan(), normalizeSlashes: true);
            AddUpperHash(ref hash, key.Problem.AsSpan().Trim(), normalizeSlashes: false);
            return hash.ToHashCode();
        }

        private static bool EqualUpper(ReadOnlySpan<char> left, ReadOnlySpan<char> right, bool normalizeSlashes)
        {
            if (left.Length != right.Length) return false;
            Span<char> scratch = stackalloc char[ChunkCharacters];
            Span<char> leftUpper = stackalloc char[ChunkCharacters];
            Span<char> rightUpper = stackalloc char[ChunkCharacters];
            for (var offset = 0; offset < left.Length;)
            {
                var count = ChunkLength(left, offset);
                CopyUpper(left.Slice(offset, count), scratch[..count], leftUpper[..count], normalizeSlashes);
                CopyUpper(right.Slice(offset, count), scratch[..count], rightUpper[..count], normalizeSlashes);
                if (!leftUpper[..count].SequenceEqual(rightUpper[..count])) return false;
                offset += count;
            }
            return true;
        }

        private static void AddUpperHash(ref HashCode hash, ReadOnlySpan<char> text, bool normalizeSlashes)
        {
            hash.Add(text.Length);
            Span<char> scratch = stackalloc char[ChunkCharacters];
            Span<char> upper = stackalloc char[ChunkCharacters];
            for (var offset = 0; offset < text.Length;)
            {
                var count = ChunkLength(text, offset);
                CopyUpper(text.Slice(offset, count), scratch[..count], upper[..count], normalizeSlashes);
                // Match legacy ToUpperInvariant + ordinal key equality, not OrdinalIgnoreCase.
                // This randomized lookup hash is never serialized or used as durable identity.
                hash.Add(string.GetHashCode(upper[..count], StringComparison.Ordinal));
                offset += count;
            }
        }

        private static int ChunkLength(ReadOnlySpan<char> text, int offset)
        {
            var count = Math.Min(ChunkCharacters, text.Length - offset);
            if (offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1]) &&
                char.IsLowSurrogate(text[offset + count])) count--;
            return count;
        }

        private static void CopyUpper(ReadOnlySpan<char> source, Span<char> scratch, Span<char> destination, bool normalizeSlashes)
        {
            if (normalizeSlashes)
            {
                for (var i = 0; i < source.Length; i++) scratch[i] = source[i] == '\\' ? '/' : source[i];
                source = scratch;
            }
            if (MemoryExtensions.ToUpperInvariant(source, destination) != destination.Length)
                throw new InvalidOperationException("Reviewer issue-key invariant casing did not preserve the bounded span length.");
        }
    }
}
