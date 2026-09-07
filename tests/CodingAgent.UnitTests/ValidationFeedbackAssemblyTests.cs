using System.Globalization;
using System.Reflection;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class ValidationFeedbackAssemblyTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(48)]
    [InlineData(101)]
    [InlineData(120_000)]
    [InlineData(10_000_000)]
    public void FeedbackMatchesLegacyHeadTailAndMarker_AtBudgetBoundaries(int limit)
    {
        var build = CreateBuilder(limit);
        var summaries = new[]
        {
            new ValidationSummary(),
            new ValidationSummary { Restore = Result("R\r\n", "failed") },
            new ValidationSummary { Restore = Result(null!, null!), Build = Result("", ""), Test = Result("tail", null!) },
            new ValidationSummary
            {
                Restore = Result("restore\0\u2028\ud83d\ude80", "restore error"),
                Build = Result(new string('b', 150), "build\r\n"),
                Test = Result("test", "test error"),
                QualityGates = new Dictionary<string, CommandResult>
                {
                    ["lint"] = Result("lint first", "lint error"),
                    ["format"] = Result("format second", "latest diagnostic\ud800")
                }
            }
        };
        foreach (var summary in summaries)
        {
            var actual = build(summary);
            Assert.Equal(LegacyFeedback(summary, limit), actual);
            Assert.InRange(actual.Length, 0, Math.Max(1, limit));
        }
    }

    [Fact]
    public void CompleteFeedbackPreservesLabelsOrderAndExactNewlines()
    {
        var summary = new ValidationSummary
        {
            Restore = Result("r", "re"),
            Build = Result("b", "be"),
            Test = Result("t", "te"),
            QualityGates = new Dictionary<string, CommandResult>
            {
                ["lint"] = Result("l", "le"),
                ["format"] = Result("f", "fe")
            }
        };
        Assert.Equal("RESTORE:\nr\nre\nBUILD:\nb\nbe\nTEST:\nt\nte\nLINT:\nl\nle\nFORMAT:\nf\nfe",
            CreateBuilder(1000)(summary));
        Assert.Equal("RESTORE:\n\n\nBUILD:\n\n\nTEST:\n\n\n", CreateBuilder(1000)(new ValidationSummary()));
    }

    [Theory]
    [InlineData(100_000)]
    [InlineData(150_000)]
    public void ValidFiveCommandOutput_DoesNotAllocateFullIntermediateFeedback(int perStream)
    {
        const int limit = 120_000;
        const string lastDiagnostic = "Sample.cs(1): last463!!";
        var policy = new AgentOptions { MaxCommandOutputLength = perStream };
        policy.ValidateCommandExecutionPolicy();
        var summary = new ValidationSummary
        {
            Restore = Result(new string('R', perStream), new string('r', perStream)),
            Build = Result(new string('B', perStream), new string('b', perStream)),
            Test = Result(new string('T', perStream), new string('t', perStream)),
            QualityGates = new Dictionary<string, CommandResult>
            {
                ["format"] = Result(new string('F', perStream), new string('f', perStream)),
                ["lint"] = Result(new string('L', perStream), new string('l', perStream - lastDiagnostic.Length) + lastDiagnostic)
            }
        };
        foreach (var command in new[] { summary.Restore!, summary.Build!, summary.Test! }.Concat(summary.QualityGates.Values))
        {
            Assert.Equal(perStream, command.StandardOutput.Length);
            Assert.Equal(perStream, command.StandardError.Length);
        }
        var build = CreateBuilder(limit);
        var expected = LegacyFeedback(summary, limit);
        _ = build(new ValidationSummary());
        _ = build(summary); // Warm this synchronous path before measuring exactly one invocation.
        var start = GC.GetAllocatedBytesForCurrentThread();
        var actual = build(summary);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        const long budget = limit * 12L + 64_000;
        output.WriteLine($"FEEDBACK463 perStream={perStream} commandOutputCharacters={perStream * 10} outputCharacters={actual.Length} allocatedBytes={allocated} budgetBytes={budget}");
        Assert.Equal(expected, actual);
        Assert.EndsWith("Sample.cs(1): last463!!", actual, StringComparison.Ordinal);
        Assert.True(allocated <= budget, $"Feedback assembly allocated {allocated} bytes; budget {budget} excludes already-owned command strings.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public void GateLabelsRemainInvariant_AndDictionaryOrderIsNotSorted(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var summary = new ValidationSummary
            {
                QualityGates = new Dictionary<string, CommandResult>
                {
                    ["lint"] = Result("first", "one"),
                    ["format"] = Result("second", "two")
                }
            };
            var actual = CreateBuilder(120_000)(summary);
            Assert.Equal(LegacyFeedback(summary, 120_000), actual);
            Assert.EndsWith("LINT:\nfirst\none\nFORMAT:\nsecond\ntwo", actual, StringComparison.Ordinal);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void DeterministicMixedFragmentsMatchLegacyTextAcrossAllSmallBudgets()
    {
        var random = new Random(463);
        const string alphabet = "ab\r\n\t\0\u2028\ud83d\ude80\ud800";
        string Fragment() => new(Enumerable.Range(0, random.Next(0, 121))
            .Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
        for (var sample = 0; sample < 150; sample++)
        {
            var summary = new ValidationSummary
            {
                Restore = Result(Fragment(), Fragment()),
                Build = Result(Fragment(), Fragment()),
                Test = Result(Fragment(), Fragment()),
                QualityGates = new Dictionary<string, CommandResult>
                {
                    ["format"] = Result(Fragment(), Fragment()),
                    ["lint"] = Result(Fragment(), Fragment())
                }
            };
            var limit = sample + 1;
            Assert.Equal(LegacyFeedback(summary, limit), CreateBuilder(limit)(summary));
        }
    }

    [Fact]
    public void NullSummaryStillFailsWithoutReturningFeedback() =>
        Assert.Throws<NullReferenceException>(() => CreateBuilder(48)(null!));

    [Fact]
    public void NullGateCollectionStillFailsWithoutReturningPartialFeedback()
    {
        var error = Record.Exception(() => CreateBuilder(48)(new ValidationSummary { QualityGates = null! }));
        Assert.True(error is ArgumentNullException or NullReferenceException);
    }

    [Fact]
    public void NullGateValueStillFailsInsteadOfBecomingAnAbsentOptionalStage() =>
        Assert.Throws<NullReferenceException>(() => CreateBuilder(48)(new ValidationSummary
        {
            Restore = Result(new string('r', 100), "error"),
            QualityGates = new Dictionary<string, CommandResult> { ["lint"] = null! }
        }));

    internal static string LegacyFeedback(ValidationSummary summary, int limit)
    {
        // Frozen pre463 formatter; one-shot truncation is independent of production fragment boundaries.
        var text = $"RESTORE:\n{summary.Restore?.StandardOutput}\n{summary.Restore?.StandardError}\n" +
            $"BUILD:\n{summary.Build?.StandardOutput}\n{summary.Build?.StandardError}\n" +
            $"TEST:\n{summary.Test?.StandardOutput}\n{summary.Test?.StandardError}\n" +
            string.Join("\n", summary.QualityGates.Select(gate =>
                $"{gate.Key.ToUpperInvariant()}:\n{gate.Value.StandardOutput}\n{gate.Value.StandardError}"));
        return BoundedText.TruncateMiddle(text, limit);
    }

    private static CommandResult Result(string stdout, string stderr) => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        StandardOutput = stdout,
        StandardError = stderr
    };

    private static Func<ValidationSummary, string> CreateBuilder(int limit)
    {
        // Only this pure formatter is invoked; integration of feedback into RunAsync is tested separately.
        var orchestrator = new AgentOrchestrator(
            planner: null!, developer: null!, patchJudge: null!, reviewer: null!, indexer: null!,
            projectMemory: null!, conversationMemory: null!, pathValidator: null!, workspaceManager: null!,
            projectLockProvider: null!, patchApplier: null!, dotnetTool: null!, gitTool: null!,
            sourceIntegrationCoordinator: null!, sourceIntegrationFingerprintProvider: null!,
            executionLeaseAccessor: null!, executionBudget: null!,
            options: new AgentOptions { MaxValidationFeedbackCharacters = limit },
            logger: NullLogger<AgentOrchestrator>.Instance);
        var method = typeof(AgentOrchestrator).GetMethod("BuildValidationFeedback", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        return method.CreateDelegate<Func<ValidationSummary, string>>(orchestrator);
    }
}
