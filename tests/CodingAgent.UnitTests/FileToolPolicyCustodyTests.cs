using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class FileToolPolicyCustodyTests : IDisposable
{
    private const string Content = "class A { } // 世界 🌍\n";
    private const string FilesMessage = "可列出的项目文件数量超过允许上限，已拒绝继续。";
    private const string TreeMessage = "项目文件树条目数量超过允许上限，已拒绝继续枚举。";
    private const string ReadMessage = "文件超过允许的模型读取大小限制，已拒绝读取。";
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
    private readonly string _root;
    private readonly string _project;

    public FileToolPolicyCustodyTests()
    {
        AssertPlainAncestors(_scratch);
        _root = Path.Combine(_scratch, "file-tool-policy-" + _owner);
        Assert.False(Directory.Exists(_root) || File.Exists(_root));
        _project = Path.Combine(_root, "project");
        Directory.CreateDirectory(_project);
        File.WriteAllText(Path.Combine(_root, ".fixture-owner"), _owner);
        File.WriteAllText(Path.Combine(_root, "keep.txt"), "synthetic-canary");
        File.WriteAllText(Path.Combine(_project, "A.cs"), Content, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_project, "B.cs"), Content, new UTF8Encoding(false));
    }

    private static string[] Operations() => ["files", "entries", "read", "hash"];
    private static AgentOptions Options() => new()
    { MaxWorkspaceFiles = 128, MaxProjectTreeEntries = 128, MaxIndexFileBytes = 128 };
    private static void Set(AgentOptions options, string operation, int value)
    {
        switch (operation)
        {
            case "files": options.MaxWorkspaceFiles = value; break;
            case "entries": options.MaxProjectTreeEntries = value; break;
            case "read": case "hash": options.MaxIndexFileBytes = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }
    private static string Expected(string operation) => operation switch
    {
        "files" or "entries" => "A.cs|B.cs", "read" => Content,
        "hash" => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Content))),
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };
    private CallbackValidator Validator(Action? callback = null) => new(
        new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_project] }), callback);
    private async Task<string> Apply(FileTool sut, string operation, CancellationToken cancellationToken = default) => operation switch
    {
        "files" or "entries" => string.Join("|", (await sut.ListFilesAsync(_project, cancellationToken)).Order(StringComparer.Ordinal)),
        "read" => await sut.ReadFileAsync(_project, "A.cs", cancellationToken),
        "hash" => await sut.ComputeFileHashAsync(_project, "A.cs", cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    public static IEnumerable<object[]> Mutations()
    {
        foreach (var operation in Operations())
            foreach (var phase in new[] { "after-construction", "path-validation" })
                foreach (var mutation in new[] { "relax", "tighten", "zero", "negative" })
                    yield return [operation, phase, mutation];
    }
    public static IEnumerable<object[]> InvalidPolicies()
    {
        foreach (var operation in Operations())
            foreach (var invalid in new[] { 0, -1 }) yield return [operation, invalid];
    }
    public static IEnumerable<object[]> UnchangedPolicies()
    {
        foreach (var operation in Operations())
            foreach (var reject in new[] { false, true }) yield return [operation, reject];
    }

    [Theory, MemberData(nameof(Mutations))]
    public async Task OperationRetainsConstructionPolicy(string operation, string phase, string mutation)
    {
        var options = Options();
        var reject = mutation == "relax";
        Set(options, operation, reject ? 1 : 128);
        var changed = mutation switch { "relax" => 128, "tighten" => 1, "zero" => 0, _ => -1 };
        Action mutate = () => Set(options, operation, changed);
        var validator = Validator(phase == "path-validation" ? mutate : null);
        var indexer = new ProbeIndexer(_project);
        var sut = new FileTool(validator, indexer, options);
        if (phase == "after-construction") mutate();
        if (reject) await AssertPolicyRejected(sut, operation, 1);
        else Assert.Equal(Expected(operation), await Apply(sut, operation));
        Assert.Equal(1, validator.Validations);
        Assert.Equal(0, indexer.Builds);
        Assert.Equal(0, indexer.Searches);
        AssertOriginalFiles();
    }

    [Theory, MemberData(nameof(InvalidPolicies))]
    public async Task InvalidCapturedPolicyCannotBeRepaired(string operation, int invalid)
    {
        var options = Options();
        Set(options, operation, invalid);
        var sut = new FileTool(Validator(), new ProbeIndexer(_project), options);
        Set(options, operation, 128);
        await AssertPolicyRejected(sut, operation, invalid);
        AssertOriginalFiles();
    }

    [Theory]
    [InlineData("files")]
    [InlineData("entries")]
    [InlineData("read")]
    [InlineData("hash")]
    public async Task InstancesHaveSeparatePolicies(string operation)
    {
        var options = Options();
        Set(options, operation, 1);
        var strict = new FileTool(Validator(), new ProbeIndexer(_project), options);
        Set(options, operation, 128);
        var admitted = new FileTool(Validator(), new ProbeIndexer(_project), options);
        Set(options, operation, 1);
        await AssertPolicyRejected(strict, operation, 1);
        Assert.Equal(Expected(operation), await Apply(admitted, operation));
        AssertOriginalFiles();
    }

    [Fact]
    public void NullOptionsAreRejectedBeforeUse()
    {
        var validator = Validator();
        var error = Assert.Throws<ArgumentNullException>(() => new FileTool(validator, new ProbeIndexer(_project), null!));
        Assert.Equal("options", error.ParamName);
        Assert.Equal(0, validator.Validations);
        AssertOriginalFiles();
    }

    [Theory, MemberData(nameof(UnchangedPolicies))]
    public async Task UnchangedAdmissionBehaviorIsPreserved(string operation, bool reject)
    {
        var options = Options();
        Set(options, operation, reject ? 1 : 128);
        var sut = new FileTool(Validator(), new ProbeIndexer(_project), options);
        if (reject) await AssertPolicyRejected(sut, operation, 1);
        else Assert.Equal(Expected(operation), await Apply(sut, operation));
        AssertOriginalFiles();
    }

    [Theory, MemberData(nameof(InvalidPolicies))]
    public async Task UnchangedInvalidPoliciesStillFailAtUse(string operation, int invalid)
    {
        var options = Options();
        Set(options, operation, invalid);
        var sut = new FileTool(Validator(), new ProbeIndexer(_project), options);
        await AssertPolicyRejected(sut, operation, invalid);
        AssertOriginalFiles();
    }

    private async Task AssertPolicyRejected(FileTool sut, string operation, int value)
    {
        if (value > 0 || (operation == "files" && value == 0))
        {
            var error = await Assert.ThrowsAsync<IOException>(() => Apply(sut, operation));
            Assert.Equal(operation switch { "files" => FilesMessage, "entries" => TreeMessage, _ => ReadMessage }, error.Message);
            Assert.DoesNotContain(_root, error.Message, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Apply(sut, operation));
            Assert.Equal(operation switch { "files" => "capacity", "entries" => "maxEntries", _ => "maximumBytes" }, error.ParamName);
        }
    }

    [Theory]
    [InlineData("read", false)]
    [InlineData("read", true)]
    [InlineData("hash", false)]
    [InlineData("hash", true)]
    public async Task UnicodeBomAndPhysicalByteBoundaryRemainUnchanged(string operation, bool bom)
    {
        var encoding = new UTF8Encoding(bom);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(Content)).ToArray();
        File.WriteAllBytes(Path.Combine(_project, "A.cs"), bytes);
        var options = Options();
        options.MaxIndexFileBytes = bytes.Length;
        var admitted = new FileTool(Validator(), new ProbeIndexer(_project), options);
        Assert.Equal(Expected(operation), await Apply(admitted, operation));
        options = Options();
        options.MaxIndexFileBytes = bytes.Length - 1;
        var rejected = new FileTool(Validator(), new ProbeIndexer(_project), options);
        await AssertPolicyRejected(rejected, operation, bytes.Length - 1);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(_project, "A.cs")));
    }

    [Theory]
    [InlineData("read", "../outside.txt")]
    [InlineData("hash", "../outside.txt")]
    [InlineData("read", ".env")]
    [InlineData("hash", ".env")]
    public async Task SensitiveAndTraversalPathsRemainRejected(string operation, string relative)
    {
        File.WriteAllText(Path.Combine(_root, "outside.txt"), "synthetic-outside-canary");
        File.WriteAllText(Path.Combine(_project, ".env"), "SYNTHETIC_ONLY=fixture-value");
        var sut = new FileTool(Validator(), new ProbeIndexer(_project), Options());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => operation == "read"
            ? sut.ReadFileAsync(_project, relative, CancellationToken.None)
            : sut.ComputeFileHashAsync(_project, relative, CancellationToken.None));
        Assert.Equal("synthetic-outside-canary", File.ReadAllText(Path.Combine(_root, "outside.txt")));
    }

    [Theory, InlineData("read"), InlineData("hash")]
    public async Task SensitiveContentRemainsRejected(string operation)
    {
        const string synthetic = "-----BEGIN PRIVATE KEY-----\nSYNTHETIC-NOT-A-REAL-KEY\n-----END PRIVATE KEY-----";
        File.WriteAllText(Path.Combine(_project, "A.cs"), synthetic);
        var sut = new FileTool(Validator(), new ProbeIndexer(_project), Options());
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Apply(sut, operation));
        Assert.DoesNotContain("SYNTHETIC", error.Message, StringComparison.Ordinal);
        Assert.Equal(synthetic, File.ReadAllText(Path.Combine(_project, "A.cs")));
    }

    [Fact]
    public async Task IgnoredAndSensitiveEntriesStillConsumeTreeButNotReadableFileBudget()
    {
        Directory.CreateDirectory(Path.Combine(_project, "node_modules"));
        File.WriteAllText(Path.Combine(_project, "node_modules", "hidden.cs"), Content);
        File.WriteAllText(Path.Combine(_project, ".env"), "SYNTHETIC_ONLY=fixture-value");
        var options = Options();
        options.MaxWorkspaceFiles = 2;
        options.MaxProjectTreeEntries = 4;
        Assert.Equal("A.cs|B.cs", await Apply(new FileTool(Validator(), new ProbeIndexer(_project), options), "files"));
        options = Options();
        options.MaxProjectTreeEntries = 3;
        await AssertPolicyRejected(new FileTool(Validator(), new ProbeIndexer(_project), options), "entries", 3);
    }

    [Theory]
    [InlineData("files")]
    [InlineData("entries")]
    [InlineData("read")]
    [InlineData("hash")]
    [InlineData("search")]
    public async Task PreCanceledCallsStillPropagateCancellation(string operation)
    {
        var indexer = new ProbeIndexer(_project);
        var sut = new FileTool(Validator(), indexer, Options());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation == "search"
            ? (Task)sut.SearchFilesAsync(_project, "public", 2, cancellation.Token)
            : Apply(sut, operation, cancellation.Token));
        Assert.Equal(0, indexer.Builds);
        Assert.Equal(0, indexer.Searches);
        AssertOriginalFiles();
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("mutate-build")]
    [InlineData("cancel-build")]
    [InlineData("cancel-search")]
    public async Task SearchDelegationAndAwaitCancellationRemainUnchanged(string mode)
    {
        var options = Options();
        var indexer = new ProbeIndexer(_project) { PauseAt = mode == "unchanged" ? null : mode == "cancel-search" ? "search" : "build" };
        var validator = Validator();
        var sut = new FileTool(validator, indexer, options);
        using var cancellation = new CancellationTokenSource();
        var execution = sut.SearchFilesAsync(_project, "public", 2, cancellation.Token);
        Exception? barrierError = null;
        try
        {
            if (indexer.PauseAt is not null)
                barrierError = await Record.ExceptionAsync(async () =>
                {
                    await indexer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.False(execution.IsCompleted);
                    options.MaxIndexFileBytes = options.MaxProjectTreeEntries = options.MaxWorkspaceFiles = 0;
                    if (mode.StartsWith("cancel", StringComparison.Ordinal)) cancellation.Cancel();
                });
        }
        finally { indexer.Release.TrySetResult(); }
        IReadOnlyList<ProjectSearchResult>? result = null;
        var executionError = await Record.ExceptionAsync(async () => { result = await execution; });
        Assert.Null(barrierError);
        if (mode.StartsWith("cancel", StringComparison.Ordinal)) Assert.IsAssignableFrom<OperationCanceledException>(executionError);
        else { Assert.Null(executionError); Assert.Same(indexer.Results, result); }
        Assert.Equal(1, validator.Validations);
        Assert.Equal(1, indexer.Builds);
        Assert.Equal(mode == "cancel-build" ? 0 : 1, indexer.Searches);
        AssertOriginalFiles();
    }

    [Theory, InlineData("null"), InlineData("too-long"), InlineData("bad-limit")]
    public async Task SearchAdmissionStillPrecedesValidatorAndIndexer(string kind)
    {
        var validator = Validator();
        var indexer = new ProbeIndexer(_project);
        var sut = new FileTool(validator, indexer, Options());
        var query = kind == "null" ? null! : kind == "too-long" ? new string('x', 4097) : "public";
        await Assert.ThrowsAnyAsync<ArgumentException>(() => sut.SearchFilesAsync(_project, query, kind == "bad-limit" ? 0 : 2, CancellationToken.None));
        Assert.Equal(0, validator.Validations);
        Assert.Equal(0, indexer.Builds);
        Assert.Equal(0, indexer.Searches);
        AssertOriginalFiles();
    }

    private void AssertOriginalFiles()
    {
        Assert.Equal(new[] { "A.cs", "B.cs" }, Directory.GetFiles(_project).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var name in new[] { "A.cs", "B.cs" }) Assert.Equal(Content, File.ReadAllText(Path.Combine(_project, name)));
    }
    private sealed class CallbackValidator(IProjectPathValidator inner, Action? callback) : IProjectPathValidator
    {
        public int Validations { get; private set; }
        public string ValidateAndNormalize(string projectPath)
        {
            Validations++;
            callback?.Invoke();
            return inner.ValidateAndNormalize(projectPath);
        }
        public string ResolveContainedPath(string projectPath, string relativePath) => inner.ResolveContainedPath(projectPath, relativePath);
    }
    private sealed class ProbeIndexer(string project) : IProjectIndexer
    {
        public string? PauseAt { get; init; }
        public int Builds { get; private set; }
        public int Searches { get; private set; }
        public ProjectIndex Index { get; } = new() { ProjectPath = project };
        public IReadOnlyList<ProjectSearchResult> Results { get; } = [new() { RelativePath = "A.cs", Snippet = Content }];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ProjectIndex> BuildIndexAsync(string projectPath, CancellationToken cancellationToken)
        {
            Assert.Equal(project, projectPath);
            Builds++;
            await Pause("build", cancellationToken);
            return Index;
        }
        public async Task<IReadOnlyList<ProjectSearchResult>> SearchAsync(ProjectIndex index, string query, int limit, CancellationToken cancellationToken)
        {
            Assert.Same(Index, index);
            Assert.Equal("public", query);
            Assert.Equal(2, limit);
            Searches++;
            await Pause("search", cancellationToken);
            return Results;
        }
        private async Task Pause(string phase, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PauseAt == phase)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
    private static void AssertPlainAncestors(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
            Assert.False((current.Attributes & FileAttributes.ReparsePoint) != 0);
    }
    public void Dispose()
    {
        Assert.Equal(Path.Combine(_scratch, "file-tool-policy-" + _owner), Path.GetFullPath(_root));
        Assert.Equal("file-tool-policy-" + _owner, Path.GetRelativePath(_scratch, _root));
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
