using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitSafetyPolicyCustodyTests : IDisposable
{
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
    private readonly string _root;
    private readonly string _project;
    private readonly string _common;
    private string? _attributePath;
    private byte[]? _attributeBytes;

    public GitSafetyPolicyCustodyTests()
    {
        AssertPlainAncestors(_scratch);
        _root = Path.Combine(_scratch, "git-safety-policy-" + _owner);
        Assert.False(Directory.Exists(_root) || File.Exists(_root));
        _project = Path.Combine(_root, "project");
        _common = Path.Combine(_root, "metadata");
        Directory.CreateDirectory(Path.Combine(_project, "child"));
        Directory.CreateDirectory(Path.Combine(_common, "info"));
        File.WriteAllText(Path.Combine(_root, ".fixture-owner"), _owner);
        File.WriteAllText(Path.Combine(_root, "keep.txt"), "synthetic-canary");
        File.WriteAllText(Path.Combine(_project, "A.cs"), "class A { } // 世界\n");
        File.WriteAllText(Path.Combine(_project, "child", "B.cs"), "class B { }\n");
    }

    private static string[] Surfaces() => ["directories", "worktree", "info"];
    private static AgentOptions Options() => new() { MaxWorkspaceFiles = 64, MaxIndexFileBytes = 256 };
    private static void Set(AgentOptions options, string surface, int value)
    {
        if (surface == "directories") options.MaxWorkspaceFiles = value;
        else options.MaxIndexFileBytes = value;
    }
    private void Configure(string surface, byte[]? content = null, bool nested = false)
    {
        if (surface == "directories") return;
        _attributePath = surface == "info" ? Path.Combine(_common, "info", "attributes")
            : Path.Combine(nested ? Path.Combine(_project, "child") : _project, ".gitattributes");
        _attributeBytes = content ?? Encoding.UTF8.GetBytes("*.cs text\n");
        File.WriteAllBytes(_attributePath, _attributeBytes);
    }
    private ProbeShell Shell() => new(_project, _common);

    public static IEnumerable<object[]> Mutations()
    {
        foreach (var surface in Surfaces())
            foreach (var phase in new[] { "after-construction", "root", "marker", "common" })
            {
                if (phase == "common" && surface != "info") continue;
                foreach (var mutation in new[] { "relax", "tighten", "zero", "negative" })
                    yield return [surface, phase, mutation];
            }
    }
    public static IEnumerable<object[]> Policies()
    {
        foreach (var surface in Surfaces())
            foreach (var reject in new[] { false, true }) yield return [surface, reject];
    }
    public static IEnumerable<object[]> InvalidPolicies()
    {
        foreach (var surface in Surfaces())
            foreach (var value in new[] { 0, -1 }) yield return [surface, value];
    }

    [Theory, MemberData(nameof(Mutations))]
    public async Task ScanRetainsPolicyAcrossCallerEditsAndActualShellAwaits(string surface, string phase, string mutation)
    {
        Configure(surface);
        var options = Options();
        var reject = mutation == "relax";
        Set(options, surface, reject ? 1 : 64);
        var shell = Shell();
        var sut = new GitTool(shell, options);
        var changed = mutation switch { "relax" => 64, "tighten" => 1, "zero" => 0, _ => -1 };
        var (result, error) = await AcrossBarrier(sut, shell, phase, () => Set(options, surface, changed));
        Assert.Null(error);
        AssertOutcome(result, surface, reject);
        Assert.Equal(reject ? surface == "info" ? ["root", "marker", "common"] : ["root", "marker"]
            : new[] { "root", "marker", "common", "grep" }, shell.Stages);
    }

    [Theory, MemberData(nameof(InvalidPolicies))]
    public async Task InitiallyInvalidPolicyCannotBeRepairedByCaller(string surface, int value)
    {
        Configure(surface);
        var options = Options();
        Set(options, surface, value);
        var sut = new GitTool(Shell(), options);
        Set(options, surface, 64);
        AssertOutcome(await sut.ValidateRepositorySafetyAsync(_project, CancellationToken.None), surface, true);
    }

    [Theory, InlineData("directories"), InlineData("worktree"), InlineData("info")]
    public async Task InstancesKeepSeparatePolicies(string surface)
    {
        Configure(surface);
        var options = Options();
        Set(options, surface, 1);
        var strict = new GitTool(Shell(), options);
        Set(options, surface, 64);
        var admitted = new GitTool(Shell(), options);
        Set(options, surface, 1);
        AssertOutcome(await strict.ValidateRepositorySafetyAsync(_project, CancellationToken.None), surface, true);
        AssertOutcome(await admitted.ValidateRepositorySafetyAsync(_project, CancellationToken.None), surface, false);
    }

    [Theory, MemberData(nameof(Policies))]
    public async Task LaterCallsUseTheSameConstructionPolicy(string surface, bool reject)
    {
        Configure(surface);
        var options = Options();
        Set(options, surface, reject ? 1 : 64);
        var sut = new GitTool(Shell(), options);
        AssertOutcome(await sut.ValidateRepositorySafetyAsync(_project, CancellationToken.None), surface, reject);
        Set(options, surface, reject ? 64 : 1);
        AssertOutcome(await sut.ValidateRepositorySafetyAsync(_project, CancellationToken.None), surface, reject);
    }

    [Fact]
    public void NullOptionsAreRejectedAtConstruction()
    {
        var shell = Shell();
        var error = Assert.Throws<ArgumentNullException>(() => new GitTool(shell, null!));
        Assert.Equal("options", error.ParamName);
        Assert.Empty(shell.Stages);
        AssertFixtureUnchanged();
    }

    [Theory, MemberData(nameof(Policies))]
    public async Task UnchangedAdmissionAndRejectionArePreserved(string surface, bool reject)
    {
        Configure(surface);
        var options = Options();
        Set(options, surface, reject ? 1 : 64);
        AssertOutcome(await new GitTool(Shell(), options).ValidateRepositorySafetyAsync(_project, CancellationToken.None), surface, reject);
    }

    [Theory, MemberData(nameof(InvalidPolicies))]
    public async Task UnchangedNonpositiveLimitsStillRejectAtUse(string surface, int value)
    {
        Configure(surface);
        var options = Options();
        Set(options, surface, value);
        var sut = new GitTool(Shell(), options);
        AssertOutcome(await sut.ValidateRepositorySafetyAsync(_project, CancellationToken.None), surface, true);
    }

    [Fact]
    public async Task DefaultConstructorStillAdmitsSafeRepository()
    {
        Configure("worktree");
        AssertOutcome(await new GitTool(Shell()).ValidateRepositorySafetyAsync(_project, CancellationToken.None), "worktree", false);
    }

    [Fact]
    public async Task UnrelatedOptionsDoNotAddGlobalValidation()
    {
        Configure("info");
        var options = Options();
        options.MaxProjectTreeEntries = 0;
        options.MaxPatchFiles = 0;
        options.WorkspaceRoot = null!;
        AssertOutcome(await new GitTool(Shell(), options).ValidateRepositorySafetyAsync(_project, CancellationToken.None), "info", false);
    }

    [Theory]
    [InlineData("worktree", false)]
    [InlineData("worktree", true)]
    [InlineData("info", false)]
    [InlineData("info", true)]
    public async Task PhysicalByteBoundaryIncludesUnicodeAndUtf8Preamble(string surface, bool bom)
    {
        var encoding = new UTF8Encoding(bom);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes("# 世界\n*.cs text\n")).ToArray();
        Configure(surface, bytes);
        var options = Options();
        options.MaxIndexFileBytes = bytes.Length;
        AssertOutcome(await new GitTool(Shell(), options).ValidateRepositorySafetyAsync(_project, CancellationToken.None), surface, false);
        options = Options();
        options.MaxIndexFileBytes = bytes.Length - 1;
        AssertOutcome(await new GitTool(Shell(), options).ValidateRepositorySafetyAsync(_project, CancellationToken.None), surface, true);
    }

    [Theory]
    [InlineData("root", "filter")]
    [InlineData("root", "merge")]
    [InlineData("nested", "filter")]
    [InlineData("nested", "merge")]
    [InlineData("info", "filter")]
    [InlineData("info", "merge")]
    public async Task DangerousAttributesStillRejectBeforeHeadSearch(string location, string attribute)
    {
        Configure(location == "info" ? "info" : "worktree", Encoding.UTF8.GetBytes($"*.cs {attribute}=synthetic-driver\n"), location == "nested");
        var shell = Shell();
        var result = await new GitTool(shell, Options()).ValidateRepositorySafetyAsync(_project, CancellationToken.None);
        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Equal("safety-check", result.Arguments);
        Assert.Contains("filter 或 merge driver", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("grep", shell.Stages);
        AssertFixtureUnchanged();
    }

    [Theory, InlineData("root"), InlineData("marker"), InlineData("common"), InlineData("grep")]
    public async Task DiagnosticGitEvidenceCannotAuthorizeSafety(string phase)
    {
        Configure("info");
        var shell = Shell();
        shell.DiagnosticAt = phase;
        var result = await new GitTool(shell, Options()).ValidateRepositorySafetyAsync(_project, CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.Equal(phase, shell.Stages[^1]);
        AssertFixtureUnchanged();
    }

    [Theory, InlineData("before"), InlineData("root"), InlineData("marker"), InlineData("common"), InlineData("grep")]
    public async Task CancellationStillStopsBeforeTheNextCommand(string phase)
    {
        Configure("info");
        var shell = Shell();
        var sut = new GitTool(shell, Options());
        using var cancellation = new CancellationTokenSource();
        if (phase == "before")
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.ValidateRepositorySafetyAsync(_project, cancellation.Token));
            Assert.Empty(shell.Stages);
        }
        else
        {
            var (_, error) = await AcrossBarrier(sut, shell, phase, cancellation.Cancel, cancellation.Token);
            Assert.IsAssignableFrom<OperationCanceledException>(error);
            Assert.Equal(phase, shell.Stages[^1]);
        }
        AssertFixtureUnchanged();
    }

    [Theory, InlineData("directories"), InlineData("worktree")]
    public async Task AlreadyCompletedWorkingTreeScanWasNotReevaluatedAtCommonAwait(string surface)
    {
        Configure(surface);
        var options = Options();
        var shell = Shell();
        var sut = new GitTool(shell, options);
        var (result, error) = await AcrossBarrier(sut, shell, "common", () => Set(options, surface, 0));
        Assert.Null(error);
        AssertOutcome(result, surface, false);
    }

    private async Task<(CommandResult?, Exception?)> AcrossBarrier(GitTool sut, ProbeShell shell, string phase,
        Action action, CancellationToken cancellationToken = default)
    {
        if (phase == "after-construction")
        {
            action();
            return (await sut.ValidateRepositorySafetyAsync(_project, cancellationToken), null);
        }
        shell.PauseAt = phase;
        var execution = sut.ValidateRepositorySafetyAsync(_project, cancellationToken);
        Exception? barrierError = null;
        try
        {
            barrierError = await Record.ExceptionAsync(async () =>
            {
                await shell.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(execution.IsCompleted);
                action();
            });
        }
        finally { shell.Release.TrySetResult(); }
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => { result = await execution; });
        Assert.Null(barrierError);
        return (result, error);
    }

    private void AssertOutcome(CommandResult? result, string surface, bool reject)
    {
        Assert.NotNull(result);
        Assert.Equal(reject ? CommandExecutionStatus.Rejected : CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(reject ? "safety-check" : "repository-safety-check", result.Arguments);
        if (reject)
            Assert.Equal(surface == "directories" ? "Git attributes 安全扫描超过目录上限。"
                : $"Git attributes 文件超过安全扫描上限：{_attributePath}", result.StandardError);
        else Assert.Equal(string.Empty, result.StandardError);
        AssertFixtureUnchanged();
    }
    private void AssertFixtureUnchanged()
    {
        Assert.Equal(_owner, File.ReadAllText(Path.Combine(_root, ".fixture-owner")));
        Assert.Equal("synthetic-canary", File.ReadAllText(Path.Combine(_root, "keep.txt")));
        Assert.Equal("class A { } // 世界\n", File.ReadAllText(Path.Combine(_project, "A.cs")));
        Assert.Equal("class B { }\n", File.ReadAllText(Path.Combine(_project, "child", "B.cs")));
        if (_attributePath is not null) Assert.Equal(_attributeBytes, File.ReadAllBytes(_attributePath));
    }

    private sealed class ProbeShell(string project, string common) : IShellTool
    {
        public List<string> Stages { get; } = [];
        public string? PauseAt { get; set; }
        public string? DiagnosticAt { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Assert.Equal("git", command.FileName);
            Assert.Equal(project, command.WorkingDirectory);
            Assert.True(command.ClearInheritedEnvironment);
            var args = command.Arguments;
            var phase = args.SequenceEqual(new[] { "rev-parse", "--show-toplevel" }) ? "root"
                : args.SequenceEqual(new[] { "rev-parse", "--git-common-dir" }) ? "common"
                : args.SequenceEqual(new[] { "ls-tree", "-z", "--name-only", "HEAD", "--", ":(top,literal).coding-agent-workspace.json" }) ? "marker"
                : args.SequenceEqual(new[] { "grep", "-a", "-n", "-E", "(^|[[:space:]])[-!]?(filter|merge)(=|[[:space:]]|$)", "HEAD", "--", ":(icase).gitattributes", ":(glob,icase)**/.gitattributes" }) ? "grep"
                : throw new InvalidOperationException("Fixture rejects every unknown or mutating Git command.");
            Stages.Add(phase);
            if (PauseAt == phase)
            {
                Entered.TrySetResult();
                // Deliberately finish after cancellation: the caller must recheck its token.
                await Release.Task;
            }
            return new CommandResult
            {
                FileName = "git", Arguments = string.Join(" ", args),
                Status = phase == "grep" ? CommandExecutionStatus.Failed : CommandExecutionStatus.Succeeded,
                ExitCode = phase == "grep" ? 1 : 0,
                StandardOutput = phase switch { "root" => project + "\n", "common" => common + "\n", _ => "" },
                StandardError = DiagnosticAt == phase ? "synthetic diagnostic" : ""
            };
        }
    }

    private static void AssertPlainAncestors(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
            Assert.False((current.Attributes & FileAttributes.ReparsePoint) != 0);
    }
    public void Dispose()
    {
        Assert.Equal(Path.Combine(_scratch, "git-safety-policy-" + _owner), Path.GetFullPath(_root));
        Assert.Equal("git-safety-policy-" + _owner, Path.GetRelativePath(_scratch, _root));
        AssertPlainAncestors(_root);
        Assert.Equal(_owner, File.ReadAllText(Path.Combine(_root, ".fixture-owner")));
        Assert.Equal("synthetic-canary", File.ReadAllText(Path.Combine(_root, "keep.txt")));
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
