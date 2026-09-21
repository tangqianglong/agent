using System.Text;

namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// Defines the immutable production boundary for command argument vectors before formatting,
/// process launch, durable identity generation, or receipt serialization.
/// </summary>
internal static class CommandArgumentPolicy
{
    public const int MaximumArgumentCount = 256;
    public const int MaximumArgumentCharacters = 4_096;
    public const int MaximumAggregateArgumentCharacters = 16_384;

    // Canonical quoting can double every admitted character, then add two quotes and one
    // separator per argument. The raw vector limits remain the authoritative allocation bound.
    public const int MaximumFormattedArgumentCharacters =
        (MaximumAggregateArgumentCharacters * 2) + (MaximumArgumentCount * 3) - 1;

    public static bool TryValidate(IReadOnlyList<string>? arguments, out string error) =>
        TryValidate(arguments, requireCanonicalUnicode: true, out error);

    private static bool TryValidate(
        IReadOnlyList<string>? arguments, bool requireCanonicalUnicode, out string error)
    {
        if (arguments is null)
        {
            error = "Command arguments are required.";
            return false;
        }

        if (arguments.Count > MaximumArgumentCount)
        {
            error = $"Command argument count exceeds the production maximum of {MaximumArgumentCount}.";
            return false;
        }

        long aggregateCharacters = 0;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument is null)
            {
                error = $"Command argument at index {index} is null.";
                return false;
            }

            if (argument.Length > MaximumArgumentCharacters)
            {
                error =
                    $"Command argument at index {index} exceeds the production maximum of " +
                    $"{MaximumArgumentCharacters} characters.";
                return false;
            }

            aggregateCharacters += argument.Length;
            if (aggregateCharacters > MaximumAggregateArgumentCharacters)
            {
                error =
                    $"Command arguments exceed the production aggregate maximum of " +
                    $"{MaximumAggregateArgumentCharacters} characters.";
                return false;
            }

            if (!IsAdmissibleUnicode(argument, requireCanonicalUnicode))
            {
                error = $"Command argument at index {index} must be well-formed Unicode" +
                    (requireCanonicalUnicode ? " in NFC." : ".");
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    public static void EnsureValid(IReadOnlyList<string>? arguments, string parameterName)
    {
        if (!TryValidate(arguments, out var error))
            throw new ArgumentException(error, parameterName);
    }

    // Raw process transport does not create a durable identity. It must preserve
    // well-formed, non-NFC filenames used by internal Git evidence probes.
    public static void EnsureProcessTransportValid(IReadOnlyList<string>? arguments, string parameterName)
    {
        if (!TryValidate(arguments, requireCanonicalUnicode: false, out var error))
            throw new ArgumentException(error, parameterName);

        // Native argument transport cannot represent an embedded string terminator.
        // Do not let a child execute a truncated alias of the admitted managed text.
        for (var index = 0; index < arguments!.Count; index++)
        {
            if (arguments[index].Contains('\0'))
                throw new ArgumentException(
                    $"Process argument at index {index} must not contain NUL characters.", parameterName);
        }
    }

    // IReadOnlyList does not promise stable contents or a matching enumerator.
    // Validate exactly the bounded indexed values that downstream consumers use.
    public static string[] CaptureValid(IReadOnlyList<string>? arguments, string parameterName)
    {
        var captured = CaptureBoundedArguments(arguments, parameterName);
        EnsureValid(captured, parameterName);
        return captured;
    }

    public static string[] CaptureProcessTransportValid(IReadOnlyList<string>? arguments, string parameterName)
    {
        var captured = CaptureBoundedArguments(arguments, parameterName);
        EnsureProcessTransportValid(captured, parameterName);
        return captured;
    }

    private static string[] CaptureBoundedArguments(IReadOnlyList<string>? arguments, string parameterName)
    {
        if (arguments is null)
            throw new ArgumentException("Command arguments are required.", parameterName);

        var count = arguments.Count;
        if (count < 0)
            throw new ArgumentException("Command argument count must not be negative.", parameterName);
        if (count > MaximumArgumentCount)
            throw new ArgumentException(
                $"Command argument count exceeds the production maximum of {MaximumArgumentCount}.", parameterName);

        var captured = new string[count];
        for (var index = 0; index < count; index++) captured[index] = arguments[index];
        return captured;
    }

    public static bool TryValidateFormatted(string? arguments, out string error) =>
        TryValidateFormatted(arguments, requireCanonicalUnicode: true, out error);

    private static bool TryValidateFormatted(
        string? arguments, bool requireCanonicalUnicode, out string error)
    {
        if (arguments is null)
        {
            error = "Formatted command arguments are required.";
            return false;
        }

        if (arguments.Length > MaximumFormattedArgumentCharacters)
        {
            error =
                $"Formatted command arguments exceed the production maximum of " +
                $"{MaximumFormattedArgumentCharacters} characters.";
            return false;
        }

        if (!IsAdmissibleUnicode(arguments, requireCanonicalUnicode))
        {
            error = "Formatted command arguments must be well-formed Unicode" +
                (requireCanonicalUnicode ? " in NFC." : ".");
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool IsAdmissibleUnicode(string value, bool requireCanonicalUnicode)
    {
        // Check UTF16 explicitly even when globalization-invariant mode is enabled.
        for (var index = 0; index < value.Length; index++)
        {
            if (!char.IsSurrogate(value[index])) continue;
            if (!char.IsHighSurrogate(value[index]) || index + 1 == value.Length ||
                !char.IsLowSurrogate(value[++index]))
                return false;
        }

        if (!requireCanonicalUnicode) return true;
        try
        {
            // Identities normalize strings to NFC; commands must not be silently
            // rewritten or admitted as aliases of an already approved command.
            return value.IsNormalized(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static void EnsureFormattedProcessTransportValid(string? arguments, string parameterName)
    {
        if (!TryValidateFormatted(arguments, requireCanonicalUnicode: false, out var error))
            throw new ArgumentException(error, parameterName);

        if (arguments!.Contains('\0'))
            throw new ArgumentException(
                "Formatted process arguments must not contain NUL characters.", parameterName);
    }

    public static void EnsureFormattedValid(string? arguments, string parameterName)
    {
        if (!TryValidateFormatted(arguments, out var error))
            throw new ArgumentException(error, parameterName);
    }
}
