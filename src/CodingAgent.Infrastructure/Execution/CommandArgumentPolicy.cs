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

    // CommandDisplay may add one separator and two surrounding quotes per argument.
    public const int MaximumFormattedArgumentCharacters =
        MaximumAggregateArgumentCharacters + (MaximumArgumentCount * 3) - 1;

    public static bool TryValidate(IReadOnlyList<string>? arguments, out string error)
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
        }

        error = string.Empty;
        return true;
    }

    public static void EnsureValid(IReadOnlyList<string>? arguments, string parameterName)
    {
        if (!TryValidate(arguments, out var error))
            throw new ArgumentException(error, parameterName);
    }

    public static bool TryValidateFormatted(string? arguments, out string error)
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

        error = string.Empty;
        return true;
    }

    public static void EnsureFormattedValid(string? arguments, string parameterName)
    {
        if (!TryValidateFormatted(arguments, out var error))
            throw new ArgumentException(error, parameterName);
    }
}
