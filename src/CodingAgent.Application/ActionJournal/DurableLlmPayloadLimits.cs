namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Versioned hard limits for durable LLM payloads. These limits protect the journal and must stay
/// aligned with the SQL Server CHECK constraints and schema validator.
/// </summary>
public static class DurableLlmPayloadLimits
{
    public const int MaximumRawResponseCharacters = 2_000_000;
    public const int MaximumParsedResponseCharacters = 2_000_000;
    public const long MaximumRawResponseStorageBytes = MaximumRawResponseCharacters * 2L;
    public const long MaximumParsedResponseStorageBytes = MaximumParsedResponseCharacters * 2L;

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
