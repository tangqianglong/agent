using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Projects;

// A snapshot of the legacy caller|callee|path|formatted-line key, without the joined copy.
// Segment boundaries are NOT part of equality: embedded delimiters can alias in that contract.
internal readonly struct SemanticCallEdgeKey(string? caller, string? callee, string? path, string line)
{
    private readonly string? _caller = caller;
    private readonly string? _callee = callee;
    private readonly string? _path = path;
    private readonly string _line = line;
    private long Length => (long)(_caller?.Length ?? 0) + (_callee?.Length ?? 0) + (_path?.Length ?? 0) + _line.Length + 3;

    public static SemanticCallEdgeKey Capture(ProjectCallEdge edge) =>
        new(edge.CallerSymbolId, edge.CalleeSymbolId, edge.RelativePath, edge.Line.ToString());

    public static IEqualityComparer<SemanticCallEdgeKey> Comparer { get; } = new KeyComparer();

    private sealed class KeyComparer : IEqualityComparer<SemanticCallEdgeKey>
    {
        private const int ChunkCharacters = 64;

        public bool Equals(SemanticCallEdgeKey left, SemanticCallEdgeKey right)
        {
            if (left.Length != right.Length) return false;
            var leftCursor = new Cursor(left);
            var rightCursor = new Cursor(right);
            Span<char> leftChunk = stackalloc char[ChunkCharacters];
            Span<char> rightChunk = stackalloc char[ChunkCharacters];
            while (true)
            {
                var leftCount = leftCursor.Read(leftChunk);
                var rightCount = rightCursor.Read(rightChunk);
                if (leftCount != rightCount || !leftChunk[..leftCount].SequenceEqual(rightChunk[..rightCount])) return false;
                if (leftCount == 0) return true;
            }
        }

        public int GetHashCode(SemanticCallEdgeKey key)
        {
            var hash = new HashCode();
            hash.Add(key.Length);
            var cursor = new Cursor(key);
            Span<char> chunk = stackalloc char[ChunkCharacters];
            int count;
            while ((count = cursor.Read(chunk)) != 0)
            {
                // Chunk the virtual joined text, not its fields, so delimiter aliases hash equally.
                // Ordinal UTF16 identity permits split surrogate pairs; there is no casing transform.
                // This randomized lookup hash never participates in a persisted or Replay identity.
                hash.Add(string.GetHashCode(chunk[..count], StringComparison.Ordinal));
            }
            return hash.ToHashCode();
        }
    }

    private struct Cursor(SemanticCallEdgeKey key)
    {
        private int _part;
        private int _offset;

        public int Read(Span<char> destination)
        {
            var written = 0;
            while (written < destination.Length && _part < 7)
            {
                ReadOnlySpan<char> source = (_part switch
                {
                    0 => key._caller,
                    2 => key._callee,
                    4 => key._path,
                    6 => key._line,
                    _ => "|"
                }).AsSpan();
                source = source[_offset..];
                var count = Math.Min(source.Length, destination.Length - written);
                source[..count].CopyTo(destination[written..]);
                written += count;
                _offset += count;
                if (count == source.Length)
                {
                    _part++;
                    _offset = 0;
                }
            }
            return written;
        }
    }
}
