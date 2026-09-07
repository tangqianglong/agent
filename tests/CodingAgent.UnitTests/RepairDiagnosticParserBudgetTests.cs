using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class RepairDiagnosticParserBudgetTests(ITestOutputHelper output)
{
    private const string Pattern = @"(?<path>(?:[A-Za-z]:)?[^\r\n():]+\.(?:cs|csproj|props|targets))\s*\(";
    private const string BudgetMessage = "Repair diagnostic parsing exceeded its safety budget.";
    private const int Maximum = 10_000_000;
    private static readonly string ProjectRoot = Path.Combine(Path.GetTempPath(), "repair-diagnostic-parser-461");

    [Fact]
    public void FixedProductionExpression_HasNonBacktrackingAndFiniteTimeout()
    {
        var field = typeof(AgentOrchestrator).GetField("RepairDiagnosticPattern", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        Assert.True(field!.IsInitOnly);
        var regex = Assert.IsType<Regex>(field.GetValue(null));
        Assert.Equal(Pattern, regex.ToString());
        Assert.Equal(RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, regex.Options);
        Assert.Equal(TimeSpan.FromMilliseconds(250), regex.MatchTimeout);
    }

    [Theory]
    [InlineData("no-dot")]
    [InlineData("near-extension")]
    [InlineData("near-location")]
    public void FiniteNearMiss_DoesNotBlockRepairAdmission(string kind)
    {
        var feedback = kind switch
        {
            "no-dot" => new string('x', 16_380),
            "near-extension" => string.Concat(Enumerable.Repeat("x.csx", 3_276)),
            _ => string.Concat(Enumerable.Repeat("x.cs ", 3_276))
        };
        _ = Invoke("warmup.cs(1):", seed: true);
        var watch = Stopwatch.StartNew();
        var allowed = Invoke(feedback, seed: true);
        watch.Stop();
        output.WriteLine($"REPAIR461 kind={kind} characters={feedback.Length} elapsedMs={watch.Elapsed.TotalMilliseconds:F4}");
        Assert.Equal(["seed.cs"], allowed);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), "Finite diagnostic near-miss exceeded one second.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OversizedRawFeedback_FailsBeforeReturningAnyWriteAuthority(bool seed)
    {
        var feedback = "private-461.cs(1):\n" + new string('\n', Maximum);
        var error = Assert.Throws<InvalidOperationException>(() => Invoke(feedback, seed));
        Assert.Equal(BudgetMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private-461", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void ExistingValidatedFeedbackCeiling_IsNotLowered(int offset)
    {
        var options = new AgentOptions { MaxValidationFeedbackCharacters = Maximum + offset };
        options.ValidateProductionRanges();
        Assert.Equal(["seed.cs"], Invoke(new string('\n', Maximum + offset), seed: true));
        options.MaxValidationFeedbackCharacters = Maximum + 1;
        Assert.Throws<ArgumentOutOfRangeException>(() => options.ValidateProductionRanges());
    }

    public static TheoryData<string> BoundedCorpus => new()
    {
        "", "compiler message", "a.cs(1,2): error CS1000", "a.csproj(2): error", "a.props (2): error",
        "a.targets\t(2): error", "a.CS(2): error", "a.csx(2): error", "a.cs: error", "a.csx a.cs(1)",
        " a.cs (1)", "a.cs\n(1)", "a.cs\r\n(1)", "a.cs\u00a0(1)", "a.cs\v(1)",
        "src/b.cs(1): error", "src\\b.cs(1): error", "../outside.cs(1): error", "../a.cs(1): error",
        "missing.cs(1): error", "nested/a.cs(1): error", "src/../a.cs(1): error", "./a.cs(1): error",
        "a.cs(1): error\na.cs(2): error", "a.cs(1): error\nA.cs(2): error", "a.cs(1):b.targets(2)",
        "a.cs(1): error\n:src/b.cs(2): error", "a.cs(1): error\r\na.props(2): error", "a..cs(1)",
        "some file.cs(1): error", "中文.cs(1): error", "é.cs(1): error", "[a].cs(1): error", "(a).cs(1): error",
        Path.Combine(ProjectRoot, "a.cs") + "(1): error", Path.Combine(ProjectRoot, "src", "b.cs") + "(1): error",
        Path.Combine(Path.GetDirectoryName(ProjectRoot)!, "outside.cs") + "(1): error"
    };

    [Theory, MemberData(nameof(BoundedCorpus))]
    public void DiagnosticCaptureAndMembership_MatchFiniteLegacyReference(string feedback)
    {
        var index = Index();
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "seed.cs" };
        // Reference input is deliberately short; never run the old engine on adversarial large strings.
        foreach (Match match in Regex.Matches(feedback, Pattern, RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            var candidate = match.Groups["path"].Value.Trim().Replace('\\', '/');
            if (Path.IsPathRooted(candidate)) candidate = Path.GetRelativePath(index.ProjectPath, candidate).Replace('\\', '/').Trim();
            if (!candidate.StartsWith("..", StringComparison.Ordinal) &&
                index.Files.Any(file => file.RelativePath.Equals(candidate, StringComparison.OrdinalIgnoreCase))) expected.Add(candidate);
        }
        Assert.Equal(expected.OrderBy(x => x, StringComparer.OrdinalIgnoreCase), Invoke(feedback, seed: true));
    }

    [Fact]
    public void LaterDiagnosticIsNotLostAfterFiniteNearMiss()
    {
        var feedback = string.Concat(Enumerable.Repeat("x.csx", 3_276)) + "\na.cs(1): error";
        var watch = Stopwatch.StartNew();
        Assert.Equal(["a.cs", "seed.cs"], Invoke(feedback, seed: true));
        output.WriteLine($"REPAIR461 later-diagnostic elapsedMs={watch.Elapsed.TotalMilliseconds:F4}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), "Later diagnostic exceeded the finite scan budget.");
    }

    [Fact]
    public void DefaultSizedNearMiss_IsHandledWithoutDroppingLaterDiagnostics()
    {
        FixedProductionExpression_HasNonBacktrackingAndFiniteTimeout();
        var feedback = string.Concat(Enumerable.Repeat("x.csx", 23_990)) + "\na.cs(1): error";
        var watch = Stopwatch.StartNew();
        Assert.Equal(["a.cs", "seed.cs"], Invoke(feedback, seed: true));
        output.WriteLine($"REPAIR461 default characters={feedback.Length} elapsedMs={watch.Elapsed.TotalMilliseconds:F4}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void MaximumAdversarialInput_EitherCompletesOrRejectsWithoutPartialAuthorityOrSensitiveException()
    {
        FixedProductionExpression_HasNonBacktrackingAndFiniteTimeout();
        // Gate the large input on the linear engine: the red baseline must not run a 10MB quadratic probe.
        const string prefix = "a.cs(1):\n";
        const string fragment = "private461.csx ";
        var feedback = prefix + string.Concat(Enumerable.Repeat(fragment, (Maximum - prefix.Length) / fragment.Length));
        Assert.True(feedback.Length <= Maximum);
        List<string>? allowed = null;
        var watch = Stopwatch.StartNew();
        var error = Record.Exception(() => allowed = Invoke(feedback, seed: true));
        if (error is null) Assert.Equal(["a.cs", "seed.cs"], allowed);
        else
        {
            Assert.Null(allowed);
            Assert.IsType<InvalidOperationException>(error);
            Assert.Equal(BudgetMessage, error.Message);
            Assert.Null(error.InnerException);
            Assert.DoesNotContain("private461", error.ToString(), StringComparison.Ordinal);
        }
        output.WriteLine($"REPAIR461 maximum characters={feedback.Length} rejected={error is not null} elapsedMs={watch.Elapsed.TotalMilliseconds:F4}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void NoComputedAuthority_StillFailsClosed()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Invoke("missing.cs(1): error", seed: false));
        Assert.Equal("无法从原始工作项、已修改文件和失败诊断计算 BuildFixer 权限。", error.Message);
    }

    [Fact]
    public void PlannedAndChangedFiles_RetainUnionDeduplicationAndOrdering()
    {
        var plan = new TaskPlan { Steps = [new TaskStep { AllowedPaths = ["src/**"] }] };
        var result = new AgentRunResult { Changes = [new CodePatch { Changes = [new FilePatch { FilePath = "z.cs" }] }] };
        Assert.Equal(["a.cs", "src/b.cs", "z.cs"], InvokeCore(plan, Index(), result, "a.cs(1)\na.cs(2)"));
    }

    private static ProjectIndex Index() => new()
    {
        ProjectPath = ProjectRoot,
        Files = new[] { "a.cs", "a.csproj", "a.props", "a.targets", "b.targets", "src/b.cs", "some file.cs", "中文.cs", "é.cs", "[a].cs", "nested/a.cs" }
            .Select(path => new ProjectFileEntry { RelativePath = path }).ToList()
    };

    private static List<string> Invoke(string feedback, bool seed)
    {
        var result = new AgentRunResult();
        if (seed) result.Changes.Add(new CodePatch { Changes = [new FilePatch { FilePath = "seed.cs" }] });
        return InvokeCore(new TaskPlan(), Index(), result, feedback);
    }

    private static List<string> InvokeCore(TaskPlan plan, ProjectIndex index, AgentRunResult result, string feedback)
    {
        var method = typeof(AgentOrchestrator).GetMethod("BuildRepairAllowedPaths", BindingFlags.NonPublic | BindingFlags.Static)!;
        try { return (List<string>)method.Invoke(null, [plan, index, result, feedback])!; }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
}
