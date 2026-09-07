using System.Text;

namespace CodingAgent.Application.Utilities;

/// <summary>
/// Accumulates arbitrarily large text while retaining only a bounded head and tail.
/// This keeps late compiler/test diagnostics without allowing tool output to grow memory without limit.
/// </summary>
public sealed class BoundedTextBuffer
{
    private const string TruncationMarker = "\n...[truncated]...\n";
    private readonly int _maxCharacters;
    private readonly int _headCapacity;
    private readonly int _tailCapacity;
    private StringBuilder? _complete = new();
    private string _head = string.Empty;
    private readonly StringBuilder _tail = new();

    public BoundedTextBuffer(int maxCharacters)
    {
        _maxCharacters = Math.Max(1, maxCharacters);
        if (_maxCharacters > TruncationMarker.Length + 2)
        {
            var retainedCharacters = _maxCharacters - TruncationMarker.Length;
            _headCapacity = (retainedCharacters + 1) / 2;
            _tailCapacity = retainedCharacters - _headCapacity;
        }
        else
        {
            _headCapacity = _maxCharacters;
        }
    }

    public bool IsTruncated => _complete is null;

    public void Append(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return;

        if (_complete is not null)
        {
            if ((long)_complete.Length + value.Length <= _maxCharacters)
            {
                _complete.Append(value);
                return;
            }

            _head = ReadPrefix(_complete, value, _headCapacity);
            ReplaceTail(_complete, value);
            _complete = null;
            return;
        }

        AppendTail(value);
    }

    public override string ToString()
    {
        if (_complete is not null) return _complete.ToString();
        if (_tailCapacity == 0) return _head;
        return _head + TruncationMarker + _tail;
    }

    private static string ReadPrefix(StringBuilder existing, ReadOnlySpan<char> incoming, int count)
    {
        if (count <= existing.Length) return existing.ToString(0, count);
        var prefix = new StringBuilder(count).Append(existing);
        prefix.Append(incoming[..Math.Min(incoming.Length, count - existing.Length)]);
        return prefix.ToString();
    }

    private void ReplaceTail(StringBuilder existing, ReadOnlySpan<char> incoming)
    {
        if (_tailCapacity == 0) return;
        if (incoming.Length >= _tailCapacity)
        {
            _tail.Append(incoming[^_tailCapacity..]);
            return;
        }

        var fromExisting = Math.Min(existing.Length, _tailCapacity - incoming.Length);
        if (fromExisting > 0)
            _tail.Append(existing.ToString(existing.Length - fromExisting, fromExisting));
        _tail.Append(incoming);
    }

    private void AppendTail(ReadOnlySpan<char> value)
    {
        if (_tailCapacity == 0) return;
        if (value.Length >= _tailCapacity)
        {
            _tail.Clear();
            _tail.Append(value[^_tailCapacity..]);
            return;
        }

        _tail.Append(value);
        var overflow = _tail.Length - _tailCapacity;
        if (overflow > 0) _tail.Remove(0, overflow);
    }
}

public static class BoundedText
{
    public static string TruncateMiddle(string value, int maxCharacters)
    {
        var buffer = new BoundedTextBuffer(maxCharacters);
        buffer.Append(value);
        return buffer.ToString();
    }
}
