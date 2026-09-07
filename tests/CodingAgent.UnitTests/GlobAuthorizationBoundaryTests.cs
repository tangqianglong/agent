using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Projects;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class GlobAuthorizationBoundaryTests(ITestOutputHelper output)
{
    private const string LimitMessage = "Allowed-path matching exceeded its safety budget.";
    private static readonly (string Path, string Pattern)[] Paths =
    [
        ("src/allowed.cs", "src/allowed.cs"),
        ("src/allowed.cs", "src/*.cs"),
        ("src/allowed.cs", "src/allo?ed.cs"),
        ("src/deep/allowed.cs", "src/**/allowed.cs"),
        ("src/[a](b)+$.cs", "src/[a](b)+$.cs"),
        ("SRC/É.cs", @"\src\?.cs")
    ];
    private static readonly MethodInfo ApplicationMatcher = typeof(AgentOrchestrator).GetMethod(
        "IsAllowedPath", BindingFlags.NonPublic | BindingFlags.Static)!;

    public static IEnumerable<object[]> PathCases() =>
        from id in Enumerable.Range(0, Paths.Length)
        from mode in Enumerable.Range(0, 3)
        select new object[] { id, mode };
    public static IEnumerable<object[]> TailCases() =>
        from id in Enumerable.Range(0, Paths.Length)
        from mode in Enumerable.Range(0, 3)
        from tail in new[] { "\r\n", "\n\n", "x" }
        select new object[] { id, mode, tail };
    public static IEnumerable<object[]> LimitCases() =>
        from id in Enumerable.Range(0, 6)
        from mode in Enumerable.Range(0, 3)
        select new object[] { id, mode };
    public static IEnumerable<object[]> BoundaryCases() =>
        from id in Enumerable.Range(0, 3)
        from mode in Enumerable.Range(0, 3)
        select new object[] { id, mode };
    public static IEnumerable<object[]> CallerCases() =>
        from id in Enumerable.Range(0, Paths.Length)
        from operation in new[] { PatchOperation.Create, PatchOperation.Update, PatchOperation.Delete }
        select new object[] { id, operation };

    [Theory, MemberData(nameof(PathCases))]
    public void TrailingLf_IsNotAnImplicitAuthorizationSuffix(int id, int mode)
    {
        var (path, pattern) = Paths[id];
        Assert.False(Match(path + "\n", pattern, mode), "Trailing LF was accepted outside the allowed pattern.");
    }

    [Theory, MemberData(nameof(PathCases))]
    public void CompleteAllowedPath_RemainsAuthorized(int id, int mode)
    {
        var (path, pattern) = Paths[id];
        Assert.True(Match(path, pattern, mode));
    }

    [Theory, MemberData(nameof(TailCases))]
    public void OtherUnauthorizedSuffixes_RemainDenied(int id, int mode, string tail)
    {
        var (path, pattern) = Paths[id];
        Assert.False(Match(path + tail, pattern, mode));
    }

    [Theory, MemberData(nameof(LimitCases))]
    public void RawOversizedInputs_RejectBeforeNormalizationOrWildcardShortcut(int id, int mode)
    {
        var pair = id switch
        {
            0 => (new string('a', 1025), "**"),
            1 => ("a", new string('a', 1025)),
            2 => ("a", new string('/', 1025) + "*"),
            3 => (new string('/', 1025) + "a", "**"),
            4 => ("a", new string(' ', 1025) + "*"),
            _ => (new string('a', 1025), new string('a', 1025))
        };
        var error = Assert.Throws<InvalidOperationException>(() => Match(pair.Item1, pair.Item2, mode));
        Assert.Equal(LimitMessage, error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory, MemberData(nameof(BoundaryCases))]
    public void SupportedLengthBoundary_RemainsUsable(int id, int mode)
    {
        var pair = id switch
        {
            0 => (new string('a', 1024), "**"),
            1 => ("abc", new string('/', 1021) + "abc"),
            _ => (new string('a', 512), new string('a', 512))
        };
        Assert.True(Match(pair.Item1, pair.Item2, mode));
    }

    [Theory, MemberData(nameof(CallerCases))]
    public void RealDeveloperActionValidator_RejectsTrailingLfBeforeExecution(int id, PatchOperation operation)
    {
        var (path, pattern) = Paths[id];
        var validator = new DeveloperActionValidator();
        var action = new ApplyTextEditsAction
        {
            Edits = [new TextEdit { FilePath = path + "\n", Operation = operation, Replacement = "bounded fixture" }]
        };
        var error = Assert.Throws<DeveloperActionRejectedException>(() => validator.Validate(
            action, new DeveloperSession(), new DeveloperExecutionBudget(), [pattern]));
        Assert.StartsWith("PATH_OUTSIDE_ALLOWED_PATHS:", error.Message);
        action.Edits[0].FilePath = path;
        validator.Validate(action, new DeveloperSession(), new DeveloperExecutionBudget(), [pattern]);
    }

    [Theory]
    [InlineData(false, PatchOperation.Create), InlineData(false, PatchOperation.Update), InlineData(false, PatchOperation.Delete)]
    [InlineData(true, PatchOperation.Create), InlineData(true, PatchOperation.Update), InlineData(true, PatchOperation.Delete)]
    public void RealDeveloperActionValidator_PropagatesBudgetRejection(bool patternOversized, PatchOperation operation)
    {
        var action = new ApplyTextEditsAction
        {
            Edits = [new TextEdit { FilePath = patternOversized ? "a" : new string('a', 1025), Operation = operation }]
        };
        var error = Assert.Throws<InvalidOperationException>(() => new DeveloperActionValidator().Validate(
            action, new DeveloperSession(), new DeveloperExecutionBudget(), [patternOversized ? new string('a', 1025) : "**"]));
        Assert.Equal(LimitMessage, error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    public void FiniteAdversarialNearMiss_CompletesWithoutBacktrackingDelay(int mode)
    {
        Assert.True(Match("warmup/file.cs", "warmup/*.cs", mode));
        // Deliberately finite depth14: baseline evidence takes seconds, not an unbounded test task.
        // Larger depth18/22 probes are isolated externally under a five-second owned-process deadline.
        var pattern = string.Concat(Enumerable.Repeat("*a", 14)) + "/x";
        var path = new string('a', 28) + "/y/x";
        var watch = Stopwatch.StartNew();
        var matched = Match(path, pattern, mode);
        var elapsed = watch.Elapsed;
        output.WriteLine($"Finite glob near-miss: mode={mode}; milliseconds={elapsed.TotalMilliseconds:F4}; matched={matched}");
        Assert.False(matched);
        Assert.True(elapsed < TimeSpan.FromSeconds(1), "Finite glob near-miss exceeded one second.");
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    public void ComplexNonMatch_NeverGrantsAuthorityOrLeaksPattern(int mode)
    {
        var pattern = string.Concat(Enumerable.Repeat("*a", 450)) + "/private-marker";
        bool? matched = null;
        var error = Record.Exception(() => matched = Match("different", pattern, mode));
        if (error is null) Assert.False(matched!.Value);
        else
        {
            Assert.IsType<InvalidOperationException>(error);
            Assert.Equal(LimitMessage, error.Message);
            Assert.Null(error.InnerException);
        }
        output.WriteLine($"Complex glob: mode={mode}; rejected={error is not null}; matched={matched}");
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    public void BoundedLegacySemanticCorpus_IsUnchanged(int mode)
    {
        // Independent finite reference uses the pre-hardening translation, never an adversarial regex.
        string[] patterns = ["*", "**", "a", "A", "?", "*.cs", "a/*", "a/**", "**/*.cs", "a?c", "a**b",
            "[a].cs", "(a)+$.cs", @"a\*.cs", "/a/*", "é.cs", "É.cs", "k.cs", "s.cs", "i.cs", "a b.cs"];
        string[] paths = ["", "a", "A", "abc", "ab", "acb", "a/b", "a/b/c", "file.cs", "a/file.cs", "a/deep/file.cs",
            "[a].cs", "(a)+$.cs", @"a\file.cs", "/a/file.cs", "é.cs", "É.cs", "e\u0301.cs", "K.cs", "K.cs", "S.cs", "ſ.cs", "i.cs", "I.cs", "İ.cs", "ı.cs", "a b.cs"];
        var comparisons = 0;
        foreach (var pattern in patterns)
            foreach (var path in paths)
            {
                var input = mode == 1 ? path.Replace('\\', '/').TrimStart('/') : path;
                var normalized = pattern.Replace('\\', '/');
                if (mode == 2) normalized = normalized.Trim();
                normalized = normalized.TrimStart('/');
                var expression = "^" + Regex.Escape(normalized).Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$";
                var expected = normalized is "*" or "**" || Regex.IsMatch(input, expression,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                Assert.Equal(expected, Match(path, pattern, mode));
                comparisons++;
            }
        output.WriteLine($"Legacy semantic comparisons: mode={mode}; count={comparisons}");
    }

    private static bool Match(string path, string pattern, int mode)
    {
        if (mode == 0) return GlobMatcher.IsMatch(path, pattern);
        if (mode == 1) return GlobMatcher.IsMatch(path, new[] { pattern });
        try { return (bool)ApplicationMatcher.Invoke(null, [path, new[] { pattern }])!; }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
}
