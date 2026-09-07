using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class CommandArgumentPolicyTests
{
    [Fact]
    public void TryValidate_AcceptsArgumentCountAtBoundary()
    {
        var arguments = Enumerable.Repeat("a", CommandArgumentPolicy.MaximumArgumentCount).ToArray();

        Assert.True(CommandArgumentPolicy.TryValidate(arguments, out var error), error);
    }

    [Fact]
    public void TryValidate_RejectsArgumentCountOnePastBoundary()
    {
        var arguments = Enumerable.Repeat("a", CommandArgumentPolicy.MaximumArgumentCount + 1).ToArray();

        Assert.False(CommandArgumentPolicy.TryValidate(arguments, out var error));
        Assert.Contains("count", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryValidate_AcceptsSingleArgumentAtCharacterBoundary()
    {
        var arguments = new[] { new string('a', CommandArgumentPolicy.MaximumArgumentCharacters) };

        Assert.True(CommandArgumentPolicy.TryValidate(arguments, out var error), error);
    }

    [Fact]
    public void TryValidate_RejectsSingleArgumentOnePastCharacterBoundary()
    {
        var arguments = new[] { new string('a', CommandArgumentPolicy.MaximumArgumentCharacters + 1) };

        Assert.False(CommandArgumentPolicy.TryValidate(arguments, out var error));
        Assert.Contains("index 0", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryValidate_AcceptsAggregateCharactersAtBoundary()
    {
        var arguments = Enumerable.Repeat(
            new string('a', CommandArgumentPolicy.MaximumArgumentCharacters),
            CommandArgumentPolicy.MaximumAggregateArgumentCharacters /
            CommandArgumentPolicy.MaximumArgumentCharacters).ToArray();

        Assert.Equal(CommandArgumentPolicy.MaximumAggregateArgumentCharacters, arguments.Sum(value => value.Length));
        Assert.True(CommandArgumentPolicy.TryValidate(arguments, out var error), error);
    }

    [Fact]
    public void TryValidate_RejectsAggregateCharactersOnePastBoundary()
    {
        var arguments = new[]
        {
            new string('a', CommandArgumentPolicy.MaximumArgumentCharacters),
            new string('b', CommandArgumentPolicy.MaximumArgumentCharacters),
            new string('c', CommandArgumentPolicy.MaximumArgumentCharacters),
            new string('d', CommandArgumentPolicy.MaximumArgumentCharacters),
            "e"
        };

        Assert.Equal(CommandArgumentPolicy.MaximumAggregateArgumentCharacters + 1, arguments.Sum(value => value.Length));
        Assert.False(CommandArgumentPolicy.TryValidate(arguments, out var error));
        Assert.Contains("aggregate", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatArguments_AcceptsMaximumDerivedFormattedBoundary()
    {
        var argument = " " + new string('a', 63);
        var arguments = Enumerable.Repeat(argument, CommandArgumentPolicy.MaximumArgumentCount).ToArray();

        var formatted = CommandDisplay.FormatArguments(arguments);

        Assert.Equal(CommandArgumentPolicy.MaximumAggregateArgumentCharacters, arguments.Sum(value => value.Length));
        Assert.Equal(CommandArgumentPolicy.MaximumFormattedArgumentCharacters, formatted.Length);
    }

    [Fact]
    public void FormattedValidation_RejectsOnePastDerivedBoundary()
    {
        var formatted = new string('a', CommandArgumentPolicy.MaximumFormattedArgumentCharacters + 1);

        Assert.False(CommandArgumentPolicy.TryValidateFormatted(formatted, out var error));
        Assert.Contains("formatted", error, StringComparison.OrdinalIgnoreCase);
    }
}
