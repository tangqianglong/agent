namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Shared scalar-value boundary for text that participates in durable journal state or identity.
/// The contract rejects unpaired UTF-16 surrogates instead of allowing replacement fallback to
/// collapse malformed input onto a different, valid Unicode value.
/// </summary>
public static class DurableTextEncoding
{
    public static bool IsWellFormedUtf16(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (!char.IsSurrogate(character)) continue;
            if (!char.IsHighSurrogate(character) ||
                index + 1 >= value.Length ||
                !char.IsLowSurrogate(value[index + 1]))
                return false;
            index++;
        }
        return true;
    }
}
