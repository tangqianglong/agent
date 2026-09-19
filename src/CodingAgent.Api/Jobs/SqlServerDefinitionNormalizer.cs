using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.Api.Jobs;

internal static class SqlServerDefinitionNormalizer
{
    public static string Normalize(string? definition)
    {
        if (string.IsNullOrWhiteSpace(definition)) return string.Empty;

        var normalized = new StringBuilder(definition.Length);
        var inStringLiteral = false;
        var inBracketedIdentifier = false;

        for (var index = 0; index < definition.Length; index++)
        {
            var character = definition[index];

            if (inStringLiteral)
            {
                normalized.Append(character);
                if (character != '\'') continue;

                if (index + 1 < definition.Length && definition[index + 1] == '\'')
                {
                    normalized.Append(definition[++index]);
                    continue;
                }

                inStringLiteral = false;
                continue;
            }

            if (inBracketedIdentifier)
            {
                if (character != ']')
                {
                    normalized.Append(char.ToUpperInvariant(character));
                    continue;
                }

                if (index + 1 < definition.Length && definition[index + 1] == ']')
                {
                    normalized.Append(']');
                    index++;
                    continue;
                }

                inBracketedIdentifier = false;
                continue;
            }

            switch (character)
            {
                case '\'':
                    inStringLiteral = true;
                    normalized.Append(character);
                    break;
                case '[':
                    inBracketedIdentifier = true;
                    break;
                default:
                    if (!char.IsWhiteSpace(character))
                        normalized.Append(char.ToUpperInvariant(character));
                    break;
            }
        }

        return normalized.ToString();
    }

    public static string ComputeSha256(string? definition)
    {
        var normalized = Normalize(definition);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }
}
