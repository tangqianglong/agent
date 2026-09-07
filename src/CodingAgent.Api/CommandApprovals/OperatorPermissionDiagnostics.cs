using System.Collections;
using System.Globalization;
using System.Text;

namespace CodingAgent.Api.CommandApprovals;

/// <summary>
/// Bounds retained permission diagnostics, not the security scan itself. Overflow is a
/// permanent failure marker; callers must still consume and validate all result rows.
/// This per-validation buffer is not shared between concurrent validations.
/// </summary>
internal sealed class OperatorPermissionDiagnostics : IReadOnlyList<string>
{
    internal const int MaximumEntries = 32;
    internal const int MaximumMessageCharacters = 512;
    internal const int MaximumIdentifierCharacters = 256;
    private const string Overflow = "additional permission violations omitted; validation still fails closed";
    private const string Truncated = "[truncated]";
    private readonly List<string> _entries = new(MaximumEntries);
    private bool _overflowed;

    public int Count => _entries.Count + (_overflowed ? 1 : 0);

    public string this[int index]
    {
        get
        {
            if (index < 0 || index >= Count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return index == _entries.Count ? Overflow : _entries[index];
        }
    }

    public void Add(string violation)
    {
        ArgumentNullException.ThrowIfNull(violation);
        if (_entries.Count == MaximumEntries)
        {
            _overflowed = true;
            return;
        }

        _entries.Add(Format(violation, MaximumMessageCharacters));
    }

    public void AddRange(IEnumerable<string> violations)
    {
        ArgumentNullException.ThrowIfNull(violations);
        // Do not short-circuit enumeration: later failures must not be concealed by overflow.
        foreach (var violation in violations)
            Add(violation);
    }

    internal static string Quote(string? value) => value is null
        ? "<null>"
        : "'" + Format(value, MaximumIdentifierCharacters, escapeQuotes: true) + "'";

    private static string Format(string value, int maximumCharacters, bool escapeQuotes = false)
    {
        var result = new StringBuilder(Math.Min(value.Length, maximumCharacters));
        var truncationBoundary = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            var fragment = category is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                ? $"\\u{rune.Value:x4}"
                : escapeQuotes && rune.Value == '\'' ? "''" : rune.ToString();

            if (result.Length + fragment.Length > maximumCharacters)
            {
                // The saved boundary never splits a surrogate pair or an escape sequence.
                result.Length = truncationBoundary;
                result.Append(Truncated);
                return result.ToString();
            }

            result.Append(fragment);
            if (result.Length <= maximumCharacters - Truncated.Length)
                truncationBoundary = result.Length;
        }

        return result.ToString();
    }

    public IEnumerator<string> GetEnumerator()
    {
        foreach (var entry in _entries)
            yield return entry;
        if (_overflowed)
            yield return Overflow;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
