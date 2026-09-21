using System.Text;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Api.Journal;

internal static class DurableLlmControlTextContract
{
    public static void ValidateRequired(string value, int maximumLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("The value cannot be empty or whitespace.", parameterName);
        if (value.Length > maximumLength)
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"The value cannot exceed {maximumLength} UTF-16 code units.");
        if (!DurableLlmPayloadLimits.IsWellFormedUtf16(value))
            throw new ArgumentException("The value contains malformed UTF-16.", parameterName);
    }

    public static void ValidateIdentity(string value, int maximumLength, string parameterName)
    {
        ValidateRequired(value, maximumLength, parameterName);
        var normalized = value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Normalize(NormalizationForm.FormC);
        if (normalized.Contains('\n'))
            throw new ArgumentException("A durable LLM identity component cannot contain line breaks.", parameterName);
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
            throw new ArgumentException("A durable LLM identity component must already be NFC normalized.", parameterName);
    }

    public static void ValidatePersistedRequired(
        Guid operationId,
        string value,
        int maximumLength,
        string field)
    {
        try
        {
            ValidateRequired(value, maximumLength, field);
        }
        catch (ArgumentException exception)
        {
            throw InvalidPersistedText(operationId, field, exception);
        }
    }

    public static void ValidatePersistedIdentity(
        Guid operationId,
        string value,
        int maximumLength,
        string field)
    {
        try
        {
            ValidateIdentity(value, maximumLength, field);
        }
        catch (ArgumentException exception)
        {
            throw InvalidPersistedText(operationId, field, exception);
        }
    }

    public static void ValidatePersistedOptional(
        Guid operationId,
        string? value,
        int maximumLength,
        string field)
    {
        if (value is null) return;
        ValidatePersistedRequired(operationId, value, maximumLength, field);
    }

    private static DurableOperationIntegrityException InvalidPersistedText(
        Guid operationId,
        string field,
        ArgumentException innerException) =>
        new($"Durable LLM operation {operationId} contains invalid {field} text.", innerException);
}