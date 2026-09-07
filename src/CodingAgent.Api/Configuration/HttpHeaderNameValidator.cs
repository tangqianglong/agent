namespace CodingAgent.Api.Configuration;

internal static class HttpHeaderNameValidator
{
    public static bool IsValid(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.All(IsTokenCharacter);

    private static bool IsTokenCharacter(char value) =>
        char.IsAsciiLetterOrDigit(value) ||
        value is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
}
