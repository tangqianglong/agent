namespace CodingAgent.Infrastructure.Agents;

// Retain admitted input strings; never create a normalized copy of an entire path.
// This bounds lookup metadata by the target-count policy, not the caller-owned strings.
internal sealed class ReviewerTargetPathLookup
{
    private readonly HashSet<string> _paths = new(SlashOrdinalIgnoreCaseComparer.Instance);

    private ReviewerTargetPathLookup() { }

    public static ReviewerTargetPathLookup Create(IReadOnlyCollection<string> paths, int maximumPaths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (maximumPaths <= 0) throw new ArgumentOutOfRangeException(nameof(maximumPaths));
        if (paths.Count > maximumPaths) throw TooManyTargets(maximumPaths);
        var lookup = new ReviewerTargetPathLookup();
        var seen = 0;
        foreach (var path in paths)
        {
            // Count entries, including duplicates, just as the orchestrator's plan policy does.
            // Recheck enumeration as well so a changed collection cannot grow lookup storage.
            if (++seen > maximumPaths) throw TooManyTargets(maximumPaths);
            ArgumentNullException.ThrowIfNull(path);
            lookup._paths.Add(path);
        }
        return lookup;
    }

    public bool Contains(string path)
    {
        // HashSet treats null as a possible key; the old Replace-based lookup rejected it.
        ArgumentNullException.ThrowIfNull(path);
        return _paths.Contains(path);
    }

    private static InvalidOperationException TooManyTargets(int maximumPaths) =>
        new($"Reviewer TargetFiles count exceeds the configured limit {maximumPaths}.");

    private sealed class SlashOrdinalIgnoreCaseComparer : IEqualityComparer<string>
    {
        public static SlashOrdinalIgnoreCaseComparer Instance { get; } = new();
        private const int ChunkCharacters = 64;

        public bool Equals(string? left, string? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null || right is null || left.Length != right.Length) return false;
            Span<char> leftBuffer = stackalloc char[ChunkCharacters];
            Span<char> rightBuffer = stackalloc char[ChunkCharacters];
            for (var offset = 0; offset < left.Length;)
            {
                var count = ChunkLength(left, offset);
                CopyNormalized(left, offset, leftBuffer[..count]);
                CopyNormalized(right, offset, rightBuffer[..count]);
                if (!MemoryExtensions.Equals(leftBuffer[..count], rightBuffer[..count], StringComparison.OrdinalIgnoreCase))
                    return false;
                offset += count;
            }
            return true;
        }

        public int GetHashCode(string path)
        {
            ArgumentNullException.ThrowIfNull(path);
            var hash = new HashCode();
            hash.Add(path.Length);
            Span<char> buffer = stackalloc char[ChunkCharacters];
            for (var offset = 0; offset < path.Length;)
            {
                var count = ChunkLength(path, offset);
                CopyNormalized(path, offset, buffer[..count]);
                // Delegate casing to the same ordinal contract on bounded spans. HashCode's
                // process-local hash is only for lookup; it is never a durable identity.
                hash.Add(string.GetHashCode(buffer[..count], StringComparison.OrdinalIgnoreCase));
                offset += count;
            }
            return hash.ToHashCode();
        }

        private static int ChunkLength(string path, int offset)
        {
            var count = Math.Min(ChunkCharacters, path.Length - offset);
            // Ordinal casing can include supplementary letters; never split a surrogate pair.
            if (offset + count < path.Length && char.IsHighSurrogate(path[offset + count - 1]) &&
                char.IsLowSurrogate(path[offset + count])) count--;
            return count;
        }

        private static void CopyNormalized(string path, int offset, Span<char> destination)
        {
            for (var i = 0; i < destination.Length; i++)
            {
                var character = path[offset + i];
                destination[i] = character == '\\' ? '/' : character;
            }
        }
    }
}
