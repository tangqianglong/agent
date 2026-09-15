using System.Collections;
using System.Reflection;
using System.Runtime.ExceptionServices;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitAttributeDirectoryDiscoveryBudgetTests
{
    private static GitTool Tool(int maximum) => new(new RejectShell(), new AgentOptions { MaxWorkspaceFiles = maximum });
    private static CommandResult? Queue(GitTool tool, IEnumerable<string> children, Stack<string> pending, int visited, CancellationToken token = default)
    {
        var method = typeof(GitTool).GetMethod("QueueAttributeDirectories", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(IEnumerable<string>), typeof(Stack<string>), typeof(int), typeof(CancellationToken)], null);
        Assert.NotNull(method);
        try { return (CommandResult?)method.Invoke(tool, [children, pending, visited, token]); }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
    private static void AssertLimit(CommandResult? result)
    {
        Assert.NotNull(result);
        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Equal("safety-check", result.Arguments);
        Assert.Equal("Git attributes 安全扫描超过目录上限。", result.StandardError);
    }
    public static IEnumerable<object[]> Budgets()
    {
        foreach (var maximum in new[] { 1, 2, 4, 9 })
            foreach (var visited in new[] { 1, maximum }.Distinct())
                foreach (var pending in new[] { 0, maximum - visited }.Distinct())
                    yield return [maximum, visited, pending];
    }

    [Theory, MemberData(nameof(Budgets))]
    public void DiscoveryStopsBeforePendingFrontierExceedsAllowance(int maximum, int visited, int pendingCount)
    {
        using var fixture = new TinyRepository();
        var pending = new Stack<string>(Enumerable.Repeat(fixture.Child, pendingCount));
        var available = maximum - visited - pendingCount;
        var children = new ProbeEnumerable(available + 3, _ => fixture.Child);
        AssertLimit(Queue(Tool(maximum), children, pending, visited));
        Assert.Equal(available + 1, children.MoveCalls);
        Assert.Equal(pendingCount + available, pending.Count);
        Assert.Equal(1, children.Disposals);
        fixture.AssertCanary();
    }

    [Theory, MemberData(nameof(Budgets))]
    public void ExactAllowanceStillAcceptsObservedEof(int maximum, int visited, int pendingCount)
    {
        using var fixture = new TinyRepository();
        var pending = new Stack<string>(Enumerable.Repeat(fixture.Child, pendingCount));
        var available = maximum - visited - pendingCount;
        var children = new ProbeEnumerable(available, _ => fixture.Child);
        Assert.Null(Queue(Tool(maximum), children, pending, visited));
        Assert.Equal(available + 1, children.MoveCalls);
        Assert.Equal(maximum - visited, pending.Count);
        Assert.True(children.EofObserved);
        Assert.Equal(1, children.Disposals);
    }

    [Theory, InlineData(1), InlineData(2), InlineData(4), InlineData(16)]
    public void ContinuouslyGrowingEnumerationStopsBeforeFiniteEscapeGuard(int maximum)
    {
        using var fixture = new TinyRepository();
        var children = new ProbeEnumerable(null, _ => fixture.Child) { EscapeAfter = maximum + 4 };
        var pending = new Stack<string>();
        CommandResult? result = null;
        var error = Record.Exception(() => result = Queue(Tool(maximum), children, pending, 1));
        Assert.Null(error);
        AssertLimit(result);
        Assert.Equal(maximum, children.MoveCalls);
        Assert.Equal(maximum - 1, pending.Count);
        Assert.False(children.EscapeReached);
        Assert.Equal(1, children.Disposals);
    }

    [Theory, InlineData("before"), InlineData("during"), InlineData("eof"), InlineData("excluded"), InlineData("excluded-eof")]
    public void CancellationBeforeDuringAndAtEofNeverAuthorizesEnumeration(string phase)
    {
        using var fixture = new TinyRepository();
        using var cancellation = new CancellationTokenSource();
        var children = new ProbeEnumerable(phase == "eof" ? 0 : 1,
            _ => phase.StartsWith("excluded", StringComparison.Ordinal) ? Path.Combine(fixture.Project, ".GiT") : fixture.Child);
        if (phase == "before") cancellation.Cancel();
        else children.AfterMove = hasNext =>
        {
            if ((phase is "eof" or "excluded-eof") ? !hasNext : hasNext) cancellation.Cancel();
        };
        var pending = new Stack<string>();
        Assert.ThrowsAny<OperationCanceledException>(() => Queue(Tool(8), children, pending, 1, cancellation.Token));
        Assert.Empty(pending);
        Assert.Equal(phase == "before" ? 0 : phase == "excluded-eof" ? 2 : 1, children.MoveCalls);
        Assert.Equal(phase == "before" ? 0 : 1, children.Disposals);
    }

    [Theory, InlineData(".git"), InlineData(".GIT"), InlineData(".GiT")]
    public void ExcludedNamesAndNonDirectoriesDoNotConsumeAllowance(string name)
    {
        using var fixture = new TinyRepository();
        var values = new[] { Path.Combine(fixture.Project, name), fixture.Canary, fixture.Child, Path.Combine(fixture.Project, name) };
        var children = new ProbeEnumerable(values.Length, i => values[i]);
        var pending = new Stack<string>();
        Assert.Null(Queue(Tool(2), children, pending, 1));
        Assert.Equal(new[] { fixture.Child }, pending.ToArray());
        Assert.Equal(5, children.MoveCalls);
        Assert.Equal(1, children.Disposals);
    }

    [Theory, InlineData("open", false), InlineData("open", true), InlineData("move", false), InlineData("move", true)]
    public void IteratorFailuresPropagateAndDisposeOnlyOpenedIterators(string phase, bool denied)
    {
        using var fixture = new TinyRepository();
        var error = denied ? (Exception)new UnauthorizedAccessException("synthetic-denial") : new IOException("synthetic-enumeration-failure");
        var children = new ProbeEnumerable(1, _ => fixture.Child) { OpenFailure = phase == "open" ? error : null, MoveFailure = phase == "move" ? error : null };
        var pending = new Stack<string>();
        Assert.Same(error, Record.Exception(() => Queue(Tool(8), children, pending, 1)));
        Assert.Empty(pending);
        Assert.Equal(phase == "open" ? 0 : 1, children.Disposals);
    }

    [Fact]
    public void MissingCandidateCannotBecomeSuccessfulNegativeEvidence()
    {
        using var fixture = new TinyRepository();
        var children = new ProbeEnumerable(1, _ => Path.Combine(fixture.Child, "missing"));
        Assert.ThrowsAny<IOException>(() => Queue(Tool(8), children, new Stack<string>(), 1));
        Assert.Equal(1, children.Disposals);
    }

    [Theory, InlineData(int.MaxValue), InlineData(int.MaxValue - 1)]
    public void RawLargeCeilingRejectsNextEntryWithoutArithmeticWrap(int maximum)
    {
        using var fixture = new TinyRepository();
        var pending = new Stack<string>([fixture.Child]);
        var children = new ProbeEnumerable(1, _ => fixture.Other);
        AssertLimit(Queue(Tool(maximum), children, pending, maximum - 1));
        Assert.Equal(new[] { fixture.Child }, pending.ToArray());
        Assert.Equal(1, children.Disposals);
    }

    [Theory, InlineData(int.MaxValue), InlineData(int.MaxValue - 1)]
    public void RawLargeExactCeilingStillAdmitsEmptyEnumeration(int maximum)
    {
        using var fixture = new TinyRepository();
        var pending = new Stack<string>([fixture.Child]);
        var children = new ProbeEnumerable(0, _ => fixture.Other);
        Assert.Null(Queue(Tool(maximum), children, pending, maximum - 1));
        Assert.True(children.EofObserved);
        Assert.Equal(1, children.Disposals);
    }

    [Fact]
    public void ReusedToolAccountsEachCurrentBacklogWithoutLeakingAllowance()
    {
        using var fixture = new TinyRepository();
        var tool = Tool(2);
        var full = new Stack<string>();
        Assert.Null(Queue(tool, new[] { fixture.Child }, full, 1));
        AssertLimit(Queue(tool, new[] { fixture.Other }, full, 1));
        Assert.Equal(new[] { fixture.Child }, full.ToArray());
        Assert.Null(Queue(tool, new[] { fixture.Other }, new Stack<string>(), 1));
    }

    [Fact]
    public void AdmittedChildrenKeepExistingLifoOrdering()
    {
        using var fixture = new TinyRepository();
        var pending = new Stack<string>();
        Assert.Null(Queue(Tool(3), new[] { fixture.Child, fixture.Other }, pending, 1));
        Assert.Equal(new[] { fixture.Other, fixture.Child }, pending.ToArray());
    }

    [Theory, InlineData(-1), InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(int.MaxValue)]
    public async Task PublicScannerRetainsRootCountingAndExactStaticTreeAdmission(int maximum)
    {
        using var fixture = new TinyRepository();
        foreach (var path in new[] { Path.Combine(fixture.Project, ".gitattributes"), Path.Combine(fixture.Child, ".gitattributes"), Path.Combine(fixture.Common, "info", "attributes") })
            File.WriteAllText(path, "# 世界\n*.cs text\n");
        var shell = new RepositoryShell(fixture.Project, fixture.Common);
        var tool = new GitTool(shell, new AgentOptions { MaxWorkspaceFiles = maximum, MaxIndexFileBytes = 128 });
        var result = await tool.ValidateRepositorySafetyAsync(fixture.Project, CancellationToken.None);
        if (maximum < 3) { AssertLimit(result); Assert.DoesNotContain("grep", shell.Stages); }
        else { Assert.Equal(CommandExecutionStatus.Succeeded, result.Status); Assert.Equal("grep", shell.Stages[^1]); }
        fixture.AssertCanary();
    }

    [Theory, InlineData("root"), InlineData("nested"), InlineData("info")]
    public async Task PublicScannerStillRejectsAttributeDriversAtEachSurface(string surface)
    {
        using var fixture = new TinyRepository();
        var path = surface == "info" ? Path.Combine(fixture.Common, "info", "attributes") : Path.Combine(surface == "root" ? fixture.Project : fixture.Child, ".gitattributes");
        File.WriteAllText(path, "*.cs filter=synthetic\n");
        var shell = new RepositoryShell(fixture.Project, fixture.Common);
        var tool = new GitTool(shell, new AgentOptions { MaxWorkspaceFiles = 3, MaxIndexFileBytes = 128 });
        var result = await tool.ValidateRepositorySafetyAsync(fixture.Project, CancellationToken.None);
        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Contains("filter 或 merge driver", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("grep", shell.Stages);
        fixture.AssertCanary();
    }

    private sealed class ProbeEnumerable(int? count, Func<int, string> name) : IEnumerable<string>
    {
        private readonly int? _count = count;
        private readonly Func<int, string> _name = name;
        public int MoveCalls { get; private set; }
        public int Disposals { get; private set; }
        public bool EofObserved { get; private set; }
        public bool EscapeReached { get; private set; }
        public int EscapeAfter { get; init; } = 1024;
        public Action<bool>? AfterMove { get; set; }
        public Exception? OpenFailure { get; init; }
        public Exception? MoveFailure { get; init; }
        public IEnumerator<string> GetEnumerator()
        {
            if (OpenFailure is not null) ExceptionDispatchInfo.Capture(OpenFailure).Throw();
            return new Cursor(this);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        private sealed class Cursor(ProbeEnumerable owner) : IEnumerator<string>
        {
            private int _index = -1;
            public string Current => owner._name(_index);
            object IEnumerator.Current => Current;
            public bool MoveNext()
            {
                owner.MoveCalls++;
                if (owner.MoveFailure is not null) ExceptionDispatchInfo.Capture(owner.MoveFailure).Throw();
                if (owner.MoveCalls > owner.EscapeAfter)
                {
                    owner.EscapeReached = true;
                    throw new IOException("Finite synthetic guard: old directory queue continued without enforcing its budget.");
                }
                _index++;
                var hasNext = owner._count is null || _index < owner._count.Value;
                if (!hasNext) owner.EofObserved = true;
                owner.AfterMove?.Invoke(hasNext);
                return hasNext;
            }
            public void Dispose() => owner.Disposals++;
            public void Reset() => throw new NotSupportedException();
        }
    }
    private sealed class RejectShell : IShellTool
    {
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Queue-only scanner tests cannot execute shell commands.");
    }
    private sealed class RepositoryShell(string project, string common) : IShellTool
    {
        public List<string> Stages { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Assert.Equal("git", command.FileName);
            Assert.Equal(project, command.WorkingDirectory);
            Assert.True(command.ClearInheritedEnvironment);
            var args = command.Arguments;
            var stage = args.SequenceEqual(new[] { "rev-parse", "--show-toplevel" }) ? "root"
                : args.SequenceEqual(new[] { "rev-parse", "--git-common-dir" }) ? "common"
                : args.SequenceEqual(new[] { "ls-tree", "-z", "--name-only", "HEAD", "--", ":(top,literal).coding-agent-workspace.json" }) ? "marker"
                : args.SequenceEqual(new[] { "grep", "-a", "-n", "-E", "(^|[[:space:]])[-!]?(filter|merge)(=|[[:space:]]|$)", "HEAD", "--", ":(icase).gitattributes", ":(glob,icase)**/.gitattributes" }) ? "grep"
                : throw new InvalidOperationException("Only exact read-only synthetic Git queries are allowed.");
            Stages.Add(stage);
            return Task.FromResult(new CommandResult
            {
                FileName = "git", Arguments = string.Join(" ", args), ExitCode = stage == "grep" ? 1 : 0,
                Status = stage == "grep" ? CommandExecutionStatus.Failed : CommandExecutionStatus.Succeeded,
                StandardOutput = stage switch { "root" => project + "\n", "common" => common + "\n", _ => "" }, StandardError = ""
            });
        }
    }
    private sealed class TinyRepository : IDisposable
    {
        private readonly string _owner = Guid.NewGuid().ToString("N");
        private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
        private readonly string _root;
        public string Project { get; }
        public string Common { get; }
        public string Child => Path.Combine(Project, "child");
        public string Other => Path.Combine(Project, "other");
        public string Canary => Path.Combine(_root, "keep.txt");
        public TinyRepository()
        {
            AssertPlainAncestors(_scratch);
            _root = Path.Combine(_scratch, "git-attribute-directory-" + _owner);
            Assert.False(Directory.Exists(_root) || File.Exists(_root));
            Project = Path.Combine(_root, "project");
            Common = Path.Combine(_root, "metadata");
            Directory.CreateDirectory(Child);
            Directory.CreateDirectory(Other);
            Directory.CreateDirectory(Path.Combine(Project, ".git"));
            Directory.CreateDirectory(Path.Combine(Common, "info"));
            File.WriteAllText(Path.Combine(_root, ".fixture-owner"), _owner);
            File.WriteAllText(Path.Combine(_root, "keep.txt"), "synthetic-canary");
        }
        public void AssertCanary()
        {
            Assert.Equal(_owner, File.ReadAllText(Path.Combine(_root, ".fixture-owner")));
            Assert.Equal("synthetic-canary", File.ReadAllText(Path.Combine(_root, "keep.txt")));
        }
        private static void AssertPlainAncestors(string path)
        {
            for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
                Assert.False((current.Attributes & FileAttributes.ReparsePoint) != 0);
        }
        public void Dispose()
        {
            Assert.Equal(Path.Combine(_scratch, "git-attribute-directory-" + _owner), Path.GetFullPath(_root));
            Assert.Equal("git-attribute-directory-" + _owner, Path.GetRelativePath(_scratch, _root));
            AssertPlainAncestors(_root);
            AssertCanary();
            var pending = new Stack<string>();
            pending.Push(_root);
            while (pending.TryPop(out var directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    Assert.StartsWith(_root + Path.DirectorySeparatorChar, Path.GetFullPath(entry), StringComparison.Ordinal);
                    var attributes = File.GetAttributes(entry);
                    Assert.False((attributes & FileAttributes.ReparsePoint) != 0);
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                }
            }
            Directory.Delete(_root, recursive: true);
        }
    }
}
