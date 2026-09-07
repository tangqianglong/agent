using System.Text.RegularExpressions;
using Xunit.Sdk;

namespace CodingAgent.UnitTests;

public sealed class ProductionFormattingCoverageTests
{
    private const string StepName = "      - name: Verify formatting\n";
    private const string Command = "dotnet format CodingAgent.slnx --verify-no-changes --no-restore";
    private const string ExpectedBody = "        run: " + Command;
    private const string ExpectedStep = StepName + ExpectedBody + "\n";

    [Theory]
    [InlineData(".github/workflows/production-ci.yml")]
    [InlineData(".github/workflows/release-image.yml")]
    public void Workflow_RequiresWholeSolutionFormattingWithoutFailureSuppression(string relativePath)
    {
        AssertSolutionWideFormatting(ReadWorkflow(relativePath));
    }

    public static IEnumerable<object[]> UnreviewedFormattingChanges()
    {
        string[] paths = [".github/workflows/production-ci.yml", ".github/workflows/release-image.yml"];
        string[] changes =
        [
            "include", "exclude", "diagnostics", "exclude-diagnostics", "severity",
            "whitespace-only", "style-only", "analyzers-only", "project-subset",
            "missing-verify", "missing-no-restore", "ignore-or", "ignore-semicolon",
            "comment-command", "echo-command", "skip-by-shell", "conditional-step",
            "continue-on-error", "step-env", "block-scalar", "renamed-step",
            "commented-step", "duplicate-step", "missing-step"
        ];
        foreach (var path in paths)
        {
            foreach (var change in changes)
            {
                yield return [path, change];
            }
        }
    }

    [Theory]
    [MemberData(nameof(UnreviewedFormattingChanges))]
    public void FormattingContract_RejectsUnreviewedScopeOrFailureBehavior(string relativePath, string change)
    {
        var workflow = ReadWorkflow(relativePath);
        AssertSolutionWideFormatting(workflow);
        Assert.Contains(ExpectedStep, workflow, StringComparison.Ordinal);

        var replacement = change switch
        {
            "include" => WithCommand(Command + " --include tests/CodingAgent.UnitTests/ProductionFormattingCoverageTests.cs"),
            "exclude" => WithCommand(Command + " --exclude src"),
            "diagnostics" => WithCommand(Command + " --diagnostics IDE0005"),
            "exclude-diagnostics" => WithCommand(Command + " --exclude-diagnostics WHITESPACE"),
            "severity" => WithCommand(Command + " --severity error"),
            "whitespace-only" => WithCommand(Command.Replace("dotnet format ", "dotnet format whitespace ", StringComparison.Ordinal)),
            "style-only" => WithCommand(Command.Replace("dotnet format ", "dotnet format style ", StringComparison.Ordinal)),
            "analyzers-only" => WithCommand(Command.Replace("dotnet format ", "dotnet format analyzers ", StringComparison.Ordinal)),
            "project-subset" => WithCommand(Command.Replace("CodingAgent.slnx", "src/CodingAgent.Domain/CodingAgent.Domain.csproj", StringComparison.Ordinal)),
            "missing-verify" => WithCommand(Command.Replace(" --verify-no-changes", "", StringComparison.Ordinal)),
            "missing-no-restore" => WithCommand(Command.Replace(" --no-restore", "", StringComparison.Ordinal)),
            "ignore-or" => WithCommand(Command + " || true"),
            "ignore-semicolon" => WithCommand(Command + "; true"),
            "comment-command" => StepName + "        # run: " + Command + "\n",
            "echo-command" => WithCommand("echo '" + Command + "'"),
            "skip-by-shell" => WithCommand("if false; then " + Command + "; fi"),
            "conditional-step" => StepName + "        if: false\n" + ExpectedBody + "\n",
            "continue-on-error" => StepName + "        continue-on-error: true\n" + ExpectedBody + "\n",
            "step-env" => StepName + "        env:\n          BASH_ENV: ./unchecked.sh\n" + ExpectedBody + "\n",
            "block-scalar" => StepName + "        run: |\n          " + Command + "\n",
            "renamed-step" => ExpectedStep.Replace("Verify formatting", "Optional formatting", StringComparison.Ordinal),
            "commented-step" => ExpectedStep.Replace("      - name:", "      # - name:", StringComparison.Ordinal),
            "duplicate-step" => ExpectedStep + "\n" + ExpectedStep,
            "missing-step" => "",
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
        var mutated = workflow.Replace(ExpectedStep, replacement, StringComparison.Ordinal);
        Assert.NotEqual(workflow, mutated);
        Assert.ThrowsAny<XunitException>(() => AssertSolutionWideFormatting(mutated));
    }

    internal static void AssertSolutionWideFormatting(string workflow)
    {
        // Require the reviewed executable step, not a command prefix hidden in a comment or echo.
        var steps = Regex.Matches(
            workflow,
            @"(?ms)^      - name: Verify formatting\n(?<body>.*?)(?=^      - |\z)",
            RegexOptions.CultureInvariant);
        var body = Assert.Single(steps.Cast<Match>()).Groups["body"].Value;
        Assert.Equal(ExpectedBody, body.TrimEnd('\n'));
    }

    private static string WithCommand(string command) => StepName + "        run: " + command + "\n";

    private static string ReadWorkflow(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryTestPaths.FindRepositoryRoot(), relativePath));
}
