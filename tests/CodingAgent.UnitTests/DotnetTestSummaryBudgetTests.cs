using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class DotnetTestSummaryBudgetTests
{
    private const string FailedFirst = @"(?:Failed|失败)\s*[:：]\s*(?<failed>\d+).*?(?:Passed|通过)\s*[:：]\s*(?<passed>\d+).*?(?:Skipped|已跳过)\s*[:：]\s*(?<skipped>\d+).*?(?:Total|总计)\s*[:：]\s*(?<total>\d+)";
    private const string TotalFirst = @"(?:Total tests|测试总数)\s*[:：]\s*(?<total>\d+).*?(?:Passed|通过)\s*[:：]\s*(?<passed>\d+).*?(?:Failed|失败)\s*[:：]\s*(?<failed>\d+).*?(?:Skipped|已跳过)\s*[:：]\s*(?<skipped>\d+)";
    private const string Summary = "Failed: 0, Passed: 3, Skipped: 1, Total: 4";
    private const RegexOptions LegacyOptions = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant;

    [Fact]
    public void ProductionExpressions_UseUnchangedPatterns_LinearEngine_AndFiniteTimeout()
    {
        AssertPattern("FailedFirstTestSummaryPattern", FailedFirst);
        AssertPattern("TotalFirstTestSummaryPattern", TotalFirst);
    }

    private static void AssertPattern(string name, string expected)
    {
        var field = typeof(DotnetTool).GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(field);
        Assert.True(field!.IsInitOnly);
        var pattern = Assert.IsType<Regex>(field.GetValue(null));
        Assert.Equal(expected, pattern.ToString());
        Assert.Equal(LegacyOptions | RegexOptions.NonBacktracking, pattern.Options);
        Assert.Equal(TimeSpan.FromMilliseconds(250), pattern.MatchTimeout);
    }

    public static TheoryData<string, string> FiniteCorpus => new()
    {
        { "", "" }, { "Build succeeded.", "" }, { Summary, "" }, { "", Summary },
        { "FAILED ： 0\nPASSED:3\r\nSkipped : 1\nTotal:4", "" },
        { "已通过! - 失败: 0，通过: 7，已跳过: 1，总计: 8，持续时间: 1 s", "" },
        { "Total tests: 4\nPassed:3\nFailed:0\nSkipped:1", "" },
        { "测试总数：4\n通过：3\n失败：0\n已跳过：1", "" },
        { "Failed:0 Passed:3", "Skipped:1 Total:4" },
        { "preamble\n" + Summary + "\nepilogue", "warning" },
        { "Total tests:1 Passed:1 Failed:0 Skipped:0\n" + Summary, "" },
        { Summary + "\nFailed:0 Passed:8 Skipped:0 Total:8", "" },
        { "Failed:0 Passed:0 Skipped:0 Total:0", "" },
        { "Failed:0 Passed:2147483647 Skipped:0 Total:2147483647", "" }
    };

    [Theory, MemberData(nameof(FiniteCorpus))]
    public void FiniteOutput_PreservesExistingCaptureAndFirstMatchOrder(string stdout, string stderr)
    {
        var text = stdout + "\n" + stderr;
        // Only short fixtures reach this reference backtracking engine, with an explicit timeout.
        var match = Regex.Match(text, FailedFirst, LegacyOptions, TimeSpan.FromSeconds(1));
        if (!match.Success)
            match = Regex.Match(text, TotalFirst, LegacyOptions, TimeSpan.FromSeconds(1));
        var result = Result(stdout, stderr);
        Parse(result);
        var actual = Counts(result);
        var expected = match.Success
            ? new[] { "total", "passed", "failed", "skipped" }
                .Select(name => (int?)int.Parse(match.Groups[name].Value, CultureInfo.InvariantCulture)).ToArray()
            : new int?[4];
        Assert.Equal(expected, actual);
        Assert.Equal(stdout, result.StandardOutput);
        Assert.Equal(stderr, result.StandardError);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
    }

    [Theory]
    [InlineData("total", "2147483648")]
    [InlineData("passed", "2147483648")]
    [InlineData("failed", "2147483648")]
    [InlineData("skipped", "2147483648")]
    [InlineData("total", "9999999999999999999999999999999999999999")]
    [InlineData("passed", "١")]
    [InlineData("failed", "２")]
    [InlineData("skipped", "०")]
    public void InvalidCounters_RejectWithoutThrowing_OrPublishingPartialCounts(string field, string value)
    {
        var fields = new Dictionary<string, string>
        {
            ["total"] = "4", ["passed"] = "3", ["failed"] = "0", ["skipped"] = "1"
        };
        fields[field] = value;
        var text = $"Failed:{fields["failed"]} Passed:{fields["passed"]} Skipped:{fields["skipped"]} Total:{fields["total"]}";
        var result = Result(text);
        SeedCounts(result);
        var error = Record.Exception(() => ApplyBoundary(result));
        Assert.Null(error);
        Assert.Equal(new int?[4], Counts(result));
        Assert.False(result.IsSuccess);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(text, result.StandardOutput);
        Assert.Equal(TimeSpan.FromSeconds(2), result.Duration);
    }

    [Theory]
    [InlineData(CommandExecutionStatus.Succeeded)]
    [InlineData(CommandExecutionStatus.Failed)]
    [InlineData(CommandExecutionStatus.TimedOut)]
    [InlineData(CommandExecutionStatus.Cancelled)]
    public void UnacceptedOutput_CannotReusePreexistingCounts_OrPromoteProcessFailure(CommandExecutionStatus status)
    {
        var result = Result("No summary was emitted.");
        result.Status = status;
        SeedCounts(result);
        ApplyBoundary(result);
        Assert.Equal(new int?[4], Counts(result));
        Assert.Equal(status == CommandExecutionStatus.Succeeded ? CommandExecutionStatus.Failed : status, result.Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OversizedStream_IsRejectedBeforeAcceptingAnEarlyOrLateSummary(bool stderr, bool lateSummary)
    {
        var padding = new string('x', AgentOptions.MaximumCommandOutputLength + 1);
        var text = lateSummary ? padding + Summary : Summary + padding;
        var result = stderr ? Result("", text) : Result(text);
        SeedCounts(result);
        ApplyBoundary(result);
        Assert.Equal(new int?[4], Counts(result));
        Assert.False(result.IsSuccess);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MaximumAdmittedStream_DoesNotDropAValidSummary(bool stderr)
    {
        ProductionExpressions_UseUnchangedPatterns_LinearEngine_AndFiniteTimeout();
        var text = new string('x', AgentOptions.MaximumCommandOutputLength - Summary.Length) + Summary;
        var result = stderr ? Result("", text) : Result(text);
        ApplyBoundary(result);
        Assert.Equal(new int?[] { 4, 3, 0, 1 }, Counts(result));
        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedNearMatches_CompleteWithinBudget_WithoutAFalseSuccess(bool totalFirst)
    {
        // Safety prerequisite: never dispatch the large adversarial input to legacy unbounded regex.
        ProductionExpressions_UseUnchangedPatterns_LinearEngine_AndFiniteTimeout();
        var fragment = totalFirst ? "Total tests:1 Passed:1 Failed:0 " : "Failed:0 Passed:1 Skipped:0 ";
        var text = string.Concat(Enumerable.Repeat(fragment, AgentOptions.MaximumCommandOutputLength / fragment.Length));
        var result = Result(text, text);
        SeedCounts(result);
        var started = Stopwatch.GetTimestamp();
        var error = Record.Exception(() => ApplyBoundary(result));
        Assert.Null(error);
        Assert.Equal(new int?[4], Counts(result));
        Assert.False(result.IsSuccess);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3), "Summary parsing exceeded the bounded response budget.");
    }

    [Theory]
    [InlineData("fallback")]
    [InlineData("configured")]
    [InlineData("discovered")]
    public async Task PublicTestPath_RejectsMalformedSummary_WithoutRerunningTheCommand(string pathKind)
    {
        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        var root = Path.Combine(tempRoot, "codingagent-summary-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            if (pathKind == "configured")
                await File.WriteAllTextAsync(Path.Combine(root, "codingagent.json"), "{\"test\":[\"test\",\"--nologo\"]}");
            if (pathKind == "discovered")
                await File.WriteAllTextAsync(Path.Combine(root, "Check.csproj"), "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
            var shell = new RecordingShell(Result("Failed:0 Passed:2147483648 Skipped:0 Total:1"));
            var sut = new DotnetTool(shell);
            CommandResult? result = null;
            var error = await Record.ExceptionAsync(async () => result = await sut.TestAsync(root, CancellationToken.None));
            Assert.Null(error);
            Assert.NotNull(result);
            Assert.False(result.IsSuccess);
            Assert.Equal(1, shell.Calls);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(TimeSpan.FromSeconds(2), result.Duration);
            Assert.Contains("未报告任何", result.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            // Delete only this fixture's generated child under the existing TEMP root.
            var full = Path.GetFullPath(root);
            Assert.StartsWith(Path.TrimEndingDirectorySeparator(tempRoot) + Path.DirectorySeparatorChar, full, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("codingagent-summary-budget-", Path.GetFileName(full), StringComparison.Ordinal);
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
    }

    private static CommandResult Result(string stdout, string stderr = "") => new()
    {
        Status = CommandExecutionStatus.Succeeded, FileName = "dotnet", Arguments = "test", ExitCode = 0,
        Duration = TimeSpan.FromSeconds(2), StandardOutput = stdout, StandardError = stderr
    };

    private static int?[] Counts(CommandResult result) => [result.TotalTests, result.PassedTests, result.FailedTests, result.SkippedTests];
    private static void SeedCounts(CommandResult result) => result.TotalTests = result.PassedTests = result.FailedTests = result.SkippedTests = 99;
    private static void Parse(CommandResult result) => Invoke("PopulateTestCounts", null, result);
    private static void ApplyBoundary(CommandResult result)
    {
        Parse(result);
        Invoke("EnsureTestsWereDiscovered", new DotnetTool(new RecordingShell(result)), result);
    }
    private static void Invoke(string name, object? target, CommandResult result)
    {
        try
        {
            typeof(DotnetTool).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)!
                .Invoke(target, [result]);
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
        }
    }
    private sealed class RecordingShell(CommandResult result) : IShellTool
    {
        public int Calls { get; private set; }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }
}
