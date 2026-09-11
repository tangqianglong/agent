using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using System.Text.RegularExpressions;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class NativeGitHistoryFixtureTests(ITestOutputHelper output)
{
    private static string Id(int value, int length = 40) => value.ToString("x").PadLeft(length, '0');
    private static CommandResult Success(string text) => new() { Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = text };
    private static CommandResult Missing() => new() { Status = CommandExecutionStatus.Failed, ExitCode = 128, StandardError = "missing commit" };

    [Theory]
    [InlineData(40, false)]
    [InlineData(40, true)]
    [InlineData(64, false)]
    [InlineData(64, true)]
    public async Task NativeHistory_LinearPathUsesOnlyBoundedObjectReads(int length, bool crlf)
    {
        var graph = Graph.Linear(length);
        graph.Newline = crlf ? "\r\n" : "\n";
        var result = await NativeGitHistoryFixture.ReadAsync(graph.ReadAsync);
        Assert.Equal(new(graph.Head, Id(2, length), Id(3, length)), result);
        Assert.Equal(graph.Head, result.Resolve("head"));
        Assert.Equal(result.Parent, result.Resolve("parent"));
        Assert.Equal(result.Grandparent, result.Resolve("grandparent"));
        Assert.Throws<ArgumentOutOfRangeException>(() => result.Resolve("HEAD~1"));
        Assert.Equal(new[] {
            "rev-parse --verify HEAD",
            $"rev-list --parents --max-count=1 {graph.Head} --",
            $"rev-list --parents --max-count=1 {result.Parent} --",
            $"rev-parse --verify {result.Grandparent}^{{commit}}"
        }, graph.Commands.Select(args => string.Join(' ', args)));
        Assert.All(graph.Cancellable, Assert.True);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(15)]
    public async Task NativeHistory_PrMergeWithRootFirstParentsUsesActualSecondEdge(int rootCount)
    {
        var graph = Graph.Linear();
        var roots = Enumerable.Range(20, rootCount).Select(n => Id(n)).ToArray();
        foreach (var root in roots) graph.Parents[root] = [];
        graph.Parents[graph.Head] = [.. roots, Id(2)];
        var result = await NativeGitHistoryFixture.ReadAsync(graph.ReadAsync);
        Assert.Equal(new(graph.Head, Id(2), Id(3)), result);
        Assert.Equal(rootCount + 4, graph.Commands.Count);
        Assert.DoesNotContain(graph.Commands, args => args.Contains("HEAD~1") || args.Contains("HEAD~2"));
    }

    [Fact]
    public async Task NativeHistory_FirstUsableParentWinsWithoutReadingLaterBranches()
    {
        var graph = Graph.Linear();
        graph.Parents[graph.Head] = [Id(2), Id(9)]; // The later missing branch must not be visited.
        var result = await NativeGitHistoryFixture.ReadAsync(graph.ReadAsync);
        Assert.Equal(Id(2), result.Parent);
        Assert.Equal(4, graph.Commands.Count);
        Assert.DoesNotContain(graph.Commands, args => args.Contains(Id(9)));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("depth-one")]
    [InlineData("depth-two")]
    [InlineData("all-roots")]
    [InlineData("missing-parent")]
    [InlineData("missing-grandparent")]
    public async Task NativeHistory_UnavailableTwoEdgeHistoryFailsExplicitlyWithoutSkip(string mode)
    {
        var graph = Graph.Linear();
        if (mode is "root" or "depth-one") graph.Parents[graph.Head] = [];
        if (mode == "depth-two") graph.Parents[Id(2)] = [];
        if (mode == "all-roots") { graph.Parents[graph.Head] = [Id(2), Id(3)]; graph.Parents[Id(2)] = []; }
        if (mode == "missing-parent") graph.Parents.Remove(Id(2));
        if (mode == "missing-grandparent") graph.Parents.Remove(Id(3));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGitHistoryFixture.ReadAsync(graph.ReadAsync));
        Assert.Contains("fetch-depth: 3", error.Message);
        Assert.Contains("not a skip", error.Message);
        Assert.InRange(graph.Commands.Count, 2, 4);
    }

    public static IEnumerable<object[]> InvalidEvidence()
    {
        foreach (var stage in new[] { "head", "head-parents", "parent-parents", "grandparent" })
            foreach (var failure in new[] { "failed-zero", "success-nonzero", "stderr", "null-stderr", "null-output", "empty", "oversize", "unterminated", "multiline", "nul", "null-result" })
                yield return [stage, failure];
    }

    [Theory]
    [MemberData(nameof(InvalidEvidence))]
    public async Task NativeHistory_DiagnosticEvidenceAbortsInsteadOfFallingBack(string stage, string failure)
    {
        var graph = Graph.Linear();
        // A usable alternative cannot hide a diagnostic from the first parent.
        graph.Parents[graph.Head] = [Id(2), Id(4)];
        graph.Parents[Id(4)] = [Id(3)];
        graph.Transform = (args, result) => Stage(args) != stage ? result : failure switch
        {
            "failed-zero" => new() { Status = CommandExecutionStatus.Failed, ExitCode = 0, StandardOutput = result.StandardOutput },
            "success-nonzero" => new() { Status = CommandExecutionStatus.Succeeded, ExitCode = 1, StandardOutput = result.StandardOutput },
            "stderr" => new() { Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = result.StandardOutput, StandardError = "warning" },
            "null-stderr" => new() { Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = result.StandardOutput, StandardError = null! },
            "null-output" => Success(null!),
            "empty" => Success(""),
            "oversize" => Success(new string('a', 8192) + "\n"),
            "unterminated" => Success(result.StandardOutput.TrimEnd('\n', '\r')),
            "multiline" => Success(result.StandardOutput + "extra\n"),
            "nul" => Success(result.StandardOutput.TrimEnd('\n') + "\0\n"),
            "null-result" => null!,
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGitHistoryFixture.ReadAsync(graph.ReadAsync));
        Assert.DoesNotContain(graph.Commands, args => args.Length > 3 && args[0] == "rev-list" && args[3] == Id(4));
    }

    public static IEnumerable<object[]> InvalidParentRows()
    {
        foreach (var stage in new[] { "head-parents", "parent-parents" })
            foreach (var failure in new[] { "wrong-child", "zero", "uppercase", "short", "mixed-length", "duplicate", "self", "head-cycle", "double-space", "tab", "trailing-space", "too-many" })
                yield return [stage, failure];
    }

    [Theory]
    [MemberData(nameof(InvalidParentRows))]
    public async Task NativeHistory_ParentRowsRequireExactCanonicalBoundedAcyclicEdges(string stage, string failure)
    {
        var graph = Graph.Linear();
        graph.Transform = (args, result) =>
        {
            if (Stage(args) != stage) return result;
            var child = args[3];
            var parent = stage == "head-parents" ? Id(2) : Id(3);
            var row = failure switch
            {
                "wrong-child" => $"{Id(8)} {parent}",
                "zero" => $"{child} {new string('0', 40)}",
                "uppercase" => $"{child} {new string('A', 40)}",
                "short" => $"{child} abcdef0",
                "mixed-length" => $"{child} {Id(3, 64)}",
                "duplicate" => $"{child} {parent} {parent}",
                "self" => $"{child} {child}",
                "head-cycle" => $"{child} {parent} {graph.Head}",
                "double-space" => $"{child}  {parent}",
                "tab" => $"{child}\t{parent}",
                "trailing-space" => $"{child} {parent} ",
                "too-many" => $"{child} " + string.Join(' ', Enumerable.Range(20, 17).Select(n => Id(n))),
                _ => throw new ArgumentOutOfRangeException(nameof(failure))
            };
            return Success(row + "\n");
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGitHistoryFixture.ReadAsync(graph.ReadAsync));
        Assert.InRange(graph.Commands.Count, 2, 3);
    }

    [Theory]
    [InlineData("zero")]
    [InlineData("uppercase")]
    [InlineData("short")]
    [InlineData("mismatch")]
    public async Task NativeHistory_CommitObjectVerificationMustReturnExactFullId(string failure)
    {
        var graph = Graph.Linear();
        var bad = failure switch { "zero" => new string('0', 40), "uppercase" => new string('A', 40), "short" => "abcdef0", _ => Id(8) };
        graph.Transform = (args, result) => Stage(args) == "grandparent" ? Success(bad + "\n") : result;
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGitHistoryFixture.ReadAsync(graph.ReadAsync));
    }

    [Fact]
    public async Task NativeHistory_AllSixteenRootParentsFailWithinEighteenReads()
    {
        var graph = Graph.Linear();
        graph.Parents[graph.Head] = Enumerable.Range(20, 16).Select(n => Id(n)).ToArray();
        foreach (var root in graph.Parents[graph.Head]) graph.Parents[root] = [];
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGitHistoryFixture.ReadAsync(graph.ReadAsync));
        Assert.Equal(18, graph.Commands.Count);
    }

    [Fact]
    public async Task NativeHistory_CancellationBeforeDispatchPerformsNoRead()
    {
        var graph = Graph.Linear();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeGitHistoryFixture.ReadAsync(graph.ReadAsync, cancellation.Token));
        Assert.Empty(graph.Commands);
    }

    [Fact]
    public async Task NativeHistory_CancellationAfterDelegateResultCannotAdmitHistory()
    {
        var graph = Graph.Linear();
        using var cancellation = new CancellationTokenSource();
        graph.Transform = (_, result) => { cancellation.Cancel(); return result; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeGitHistoryFixture.ReadAsync(graph.ReadAsync, cancellation.Token));
        Assert.Single(graph.Commands);
    }

    [Fact]
    public async Task NativeHistory_CancellationBoundsAnUncooperativePendingRead()
    {
        using var cancellation = new CancellationTokenSource();
        var pending = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var discovery = NativeGitHistoryFixture.ReadAsync((_, token) => { Assert.True(token.CanBeCanceled); calls++; return pending.Task; }, cancellation.Token);
        cancellation.Cancel();
        try { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery.WaitAsync(TimeSpan.FromSeconds(2))); }
        finally { pending.TrySetResult(Success(Id(1) + "\n")); try { await discovery; } catch (OperationCanceledException) { } }
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task NativeHistory_NullDelegateIsRejected() =>
        await Assert.ThrowsAsync<ArgumentNullException>(() => NativeGitHistoryFixture.ReadAsync(null!));

    [Fact]
    public async Task NativeHistory_ExistingNativeHistoryHasActualAncestorEdges()
    {
        var history = await NativeGitHistoryFixture.ReadAsync(NativeReadAsync);
        foreach (var (ancestor, descendant) in new[] { (history.Parent, history.Head), (history.Grandparent, history.Parent), (history.Grandparent, history.Head) })
        {
            var oracle = await NativeReadAsync(["merge-base", "--is-ancestor", ancestor, descendant], CancellationToken.None);
            Assert.True(oracle.IsSuccess);
            Assert.Equal(0, oracle.ExitCode);
            Assert.Equal(string.Empty, oracle.StandardOutput);
            Assert.Equal(string.Empty, oracle.StandardError);
        }
        output.WriteLine("Native existing-history control: actual two-edge path agrees with merge-base; no mutation dispatch.");
    }

    [Fact]
    public async Task NativeHistory_ExistingNativeRootOrShallowBoundaryCannotSupplyTwoEdges()
    {
        // In shallow CI this returns a shallow boundary, not necessarily a natural root.
        var roots = await NativeReadAsync(["rev-list", "--max-parents=0", "--max-count=1", "HEAD", "--"], CancellationToken.None);
        Assert.True(roots.IsSuccess);
        Assert.Equal(0, roots.ExitCode);
        Assert.Equal(string.Empty, roots.StandardError);
        var root = roots.StandardOutput.TrimEnd('\r', '\n');
        Assert.Matches("\\A(?:[0-9a-f]{40}|[0-9a-f]{64})\\z", root);
        Task<CommandResult> AtRoot(string[] args, CancellationToken token)
        {
            var anchored = args.Select(arg => arg.StartsWith("HEAD", StringComparison.Ordinal) ? root + arg[4..] : arg).ToArray();
            return NativeReadAsync(anchored, token);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGitHistoryFixture.ReadAsync(AtRoot));
        output.WriteLine("Native root/boundary control: existing Git no-parent row fails explicitly; no shallow repository fabricated.");
    }

    [Fact]
    public void NativeHistory_MandatoryCheckoutHasBoundedDepthWithoutSkippingFullSqlTests()
    {
        var workflow = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(".github", "workflows", "production-ci.yml")).Replace("\r\n", "\n");
        var jobs = Regex.Matches(workflow, @"(?ms)^  test-build-scan:\n(?<body>.*?)(?=^  \S|\z)");
        var job = Assert.Single(jobs).Groups["body"].Value;
        var checkout = Step(job, "Check out source");
        Assert.Equal("      - name: Check out source\n        uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1\n        with:\n          persist-credentials: false\n          fetch-depth: 3", checkout);
        Assert.Single(Regex.Matches(job, @"(?m)^        uses: actions/checkout@"));
        var mandatory = Step(job, "Run all tests with mandatory SQL integration");
        Assert.Equal("      - name: Run all tests with mandatory SQL integration\n        id: mandatory_sql_tests\n        env:\n          CODING_AGENT_REQUIRE_SQL_TESTS: \"true\"\n          CODING_AGENT_SQL_TEST_MASTER_CONNECTION: \"Server=127.0.0.1,1433;Database=master;User Id=sa;Password=${{ env.SQL_SA_PASSWORD }};Encrypt=false;TrustServerCertificate=true;Connect Timeout=30\"\n        run: >-\n          dotnet test CodingAgent.slnx --configuration Release --no-build --no-restore --nologo\n          --logger \"console;verbosity=minimal\"\n          --logger trx\n          --results-directory artifacts/mandatory-sql-tests/raw", mandatory);
    }

    private static string Step(string job, string name) => Assert.Single(Regex.Matches(job,
        @"(?ms)^      - name: " + Regex.Escape(name) + @"\n(?:(?:        [^\n]*|)\n)*")).Value.TrimEnd('\n');
    private static string Stage(string[] args) => args[0] == "rev-list" ? (args[3] == Id(1) ? "head-parents" : "parent-parents") : args[2] == "HEAD" ? "head" : "grandparent";

    private sealed class Graph(string head, Dictionary<string, string[]> parents)
    {
        public string Head { get; } = head;
        public Dictionary<string, string[]> Parents { get; } = parents;
        public string Newline { get; set; } = "\n";
        public List<string[]> Commands { get; } = [];
        public List<bool> Cancellable { get; } = [];
        public Func<string[], CommandResult, CommandResult>? Transform { get; set; }
        public static Graph Linear(int length = 40) => new(Id(1, length), new() { [Id(1, length)] = [Id(2, length)], [Id(2, length)] = [Id(3, length)], [Id(3, length)] = [] });
        public Task<CommandResult> ReadAsync(string[] args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Commands.Add(args.ToArray());
            Cancellable.Add(token.CanBeCanceled);
            CommandResult result;
            if (args is ["rev-parse", "--verify", var revision])
            {
                // Faithfully support the OLD first-parent queries for the RED phase too.
                var current = Head;
                var depth = revision switch { "HEAD" => 0, "HEAD~1" => 1, "HEAD~2" => 2, _ => -1 };
                if (depth >= 0)
                {
                    for (var i = 0; i < depth; i++) current = Parents.TryGetValue(current, out var row) && row.Length > 0 ? row[0] : "";
                }
                else if (revision.EndsWith("^{commit}", StringComparison.Ordinal)) current = revision[..^9];
                else throw new InvalidOperationException("Unexpected read-only fixture query");
                result = Parents.ContainsKey(current) ? Success(current + Newline) : Missing();
            }
            else if (args is ["rev-list", "--parents", "--max-count=1", var child, "--"])
                result = Parents.TryGetValue(child, out var row) ? Success(string.Join(' ', new[] { child }.Concat(row)) + Newline) : Missing();
            else throw new InvalidOperationException("Unexpected read-only fixture query");
            return Task.FromResult(Transform is null ? result : Transform(args, result));
        }
    }

    private static Task<CommandResult> NativeReadAsync(string[] arguments, CancellationToken token)
    {
        var repository = RepositoryTestPaths.FindRepositoryRoot();
        var policy = GitCommandEnvironmentPolicy.CreateEnvironment();
        var environment = new Dictionary<string, string?>();
        foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" }) environment[key] = Environment.GetEnvironmentVariable(key);
        foreach (var pair in policy) environment[pair.Key] = pair.Value;
        var command = new ShellCommand("git", arguments, repository, Timeout: TimeSpan.FromSeconds(15), EnvironmentVariables: policy, ClearInheritedEnvironment: true);
        return new ProcessRunner(new AgentOptions { MaxCommandOutputLength = 8192 }).RunAsync(new ProcessInvocation("git", arguments, repository, environment, true), command, null, token);
    }
}
