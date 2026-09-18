using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class ModelProjectRootAdmissionTests : IDisposable
{
    private const string Canary = "SYNTHETIC-ROOT-762-NOT-A-CREDENTIAL";
    private const string Content = "Project fixture " + Canary;
    private readonly string _parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-file-tool"));
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);
    private string Root => Path.Combine(_parent, "model-root-" + _owner);

    public ModelProjectRootAdmissionTests()
    {
        AssertPlainAncestors(Path.GetDirectoryName(_parent)!);
        Directory.CreateDirectory(_parent);
        AssertPlainAncestors(_parent);
        Assert.False(File.Exists(Root) || Directory.Exists(Root));
        Directory.CreateDirectory(Root);
        _directories.Add(Root);
        Write(".fixture-owner", _owner);
    }

    public static IEnumerable<object[]> ReservedRootOperations()
    {
        foreach (var root in new[] { ".git", "nested/.GIT/modules/child", ".aws/profiles" })
            foreach (var operation in new[] { "read", "hash", "list", "search", "index" })
                yield return [root, operation];
    }

    [Theory]
    [MemberData(nameof(ReservedRootOperations))]
    public async Task ModelCallers_RejectRebasedReservedRoot(string relativeRoot, string operation)
    {
        var target = Write(relativeRoot + "/notes.md", Content);
        var project = Path.GetDirectoryName(target)!;
        var (validator, file, indexer, _) = Tools(Root);
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
        {
            // FileTool owns its actual validator/indexer; the direct index entry is tested too.
            _ = operation switch
            {
                "read" => await file.ReadFileAsync(project, "notes.md", CancellationToken.None),
                "hash" => await file.ComputeFileHashAsync(project, "notes.md", CancellationToken.None),
                "list" => JsonSerializer.Serialize(await file.ListFilesAsync(project, CancellationToken.None)),
                "search" => JsonSerializer.Serialize(await file.SearchFilesAsync(project, Canary, 10, CancellationToken.None)),
                "index" => JsonSerializer.Serialize(await indexer.BuildIndexAsync(project, CancellationToken.None)),
                _ => throw new InvalidOperationException()
            };
        });
        AssertPrivateDenial(error);
        Assert.Equal(_files[target], File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData(".git")]
    [InlineData(".aws")]
    [InlineData(".azure")]
    [InlineData(".gcloud")]
    [InlineData(".kube")]
    [InlineData(".docker")]
    [InlineData(".oci")]
    [InlineData(".secrets")]
    [InlineData(".credentials")]
    [InlineData("secrets")]
    [InlineData("credentials")]
    public void ConfiguredRoot_CannotEraseReservedAncestors(string reserved)
    {
        var target = Write("outer/" + reserved + "/nested/project/notes.md", Content);
        var project = Path.GetDirectoryName(target)!;
        // Even narrowing the trusted allowlist to this exact directory must not erase its ancestry.
        var (validator, _, _, _) = Tools(project);
        AssertPrivateDenial(Assert.Throws<UnauthorizedAccessException>(() => validator.ValidateAndNormalize(project)));
        AssertPrivateDenial(Assert.Throws<UnauthorizedAccessException>(() => validator.ResolveContainedPath(project, "notes.md")));
        Assert.Equal(_files[target], File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData(".git", false)]
    [InlineData(".git", true)]
    [InlineData("nested/.GIT/modules/child", false)]
    [InlineData("nested/.GIT/modules/child", true)]
    public async Task ActualIndexToDeveloperFlow_RejectsReservedRoot(string relativeRoot, bool range)
    {
        var target = Write(relativeRoot + "/notes.md", Content);
        var project = Path.GetDirectoryName(target)!;
        var (_, _, indexer, developer) = Tools(Root);
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ReadViaActualIndexAsync(project, indexer, developer, range));
        AssertPrivateDenial(error);
        Assert.Equal(_files[target], File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData(".github")]
    [InlineData(".git-project")]
    [InlineData("my.git")]
    [InlineData("credentials-project")]
    [InlineData(".aws.example")]
    public async Task OrdinaryNearNames_PreserveActualFileIndexAndDeveloperFlow(string relativeRoot)
    {
        var target = Write(relativeRoot + "/notes.md", Content);
        var project = Path.GetDirectoryName(target)!;
        var (validator, file, indexer, developer) = Tools(Root);
        Assert.Equal(project, validator.ValidateAndNormalize(project));
        Assert.Equal(Content, await file.ReadFileAsync(project, "notes.md", CancellationToken.None));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Content))),
            await file.ComputeFileHashAsync(project, "notes.md", CancellationToken.None));
        Assert.Contains("notes.md", await file.ListFilesAsync(project, CancellationToken.None));
        Assert.Contains(await file.SearchFilesAsync(project, Canary, 10, CancellationToken.None),
            result => result.RelativePath == "notes.md");
        Assert.Contains(Canary, JsonSerializer.Serialize(await indexer.BuildIndexAsync(project, CancellationToken.None)), StringComparison.Ordinal);
        Assert.Contains(Canary, await ReadViaActualIndexAsync(project, indexer, developer, false), StringComparison.Ordinal);
        Assert.Contains(Canary, await ReadViaActualIndexAsync(project, indexer, developer, true), StringComparison.Ordinal);
        Assert.Equal(_files[target], File.ReadAllBytes(target));
    }

    [Fact]
    public async Task OrdinaryParent_OmitsReservedDescendantsWithoutRejectingPublicProject()
    {
        Write(".git/notes.md", Content);
        Write(".aws/nested/notes.md", Content);
        Write("public.md", "Ordinary public project");
        var (validator, file, indexer, _) = Tools(Root);
        Assert.Equal(Root, validator.ValidateAndNormalize(Root));
        var listed = await file.ListFilesAsync(Root, CancellationToken.None);
        Assert.Contains("public.md", listed);
        Assert.DoesNotContain(listed, path => path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || path.StartsWith(".aws/", StringComparison.OrdinalIgnoreCase));
        var index = await indexer.BuildIndexAsync(Root, CancellationToken.None);
        Assert.Contains(index.Files, item => item.RelativePath == "public.md");
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(index), StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(await file.SearchFilesAsync(Root, Canary, 10, CancellationToken.None)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryProject_PreservesPrecancelledIndexAndSearch(bool search)
    {
        Write("notes.md", Content);
        var (_, file, indexer, _) = Tools(Root);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            if (search) await file.SearchFilesAsync(Root, Canary, 10, cancellation.Token);
            else await indexer.BuildIndexAsync(Root, cancellation.Token);
        });
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    private static async Task<string> ReadViaActualIndexAsync(string project, ProjectIndexer indexer, DeveloperToolExecutor developer, bool range)
    {
        var index = await indexer.BuildIndexAsync(project, CancellationToken.None);
        var step = new TaskStep { Id = "step-762", Title = "Inspect project", RequiredRole = "Developer", AllowedPaths = ["**"], TargetFiles = ["notes.md"] };
        var session = new DeveloperToolSession
        {
            SourcePath = project, WorkingPath = project, OwnsPhysicalWorkspace = false,
            Context = new DeveloperContext(step, new TaskPlan { Goal = step.Title, Steps = [step] }, index, null, null)
        };
        DeveloperAction action = range ? new ReadFileRangeAction { FilePath = "notes.md", StartLine = 1, EndLine = 1 }
            : new ReadFileAction { FilePath = "notes.md" };
        return (await developer.ExecuteAsync(session, action, CancellationToken.None)).Content;
    }

    private void AssertPrivateDenial(UnauthorizedAccessException error)
    {
        Assert.Null(error.InnerException);
        Assert.Empty(error.Data);
        Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Root, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private (ProjectPathValidator Validator, FileTool File, ProjectIndexer Indexer, DeveloperToolExecutor Developer) Tools(string allowedRoot)
    {
        var options = new AgentOptions();
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [allowedRoot] });
        var indexer = new ProjectIndexer(options);
        return (validator, new FileTool(validator, indexer, options), indexer,
            new DeveloperToolExecutor(validator, new NoCommands(), options));
    }

    private string Write(string relative, string content)
    {
        var path = Path.GetFullPath(Path.Combine(Root, relative));
        Assert.StartsWith(Root + Path.DirectorySeparatorChar, path, StringComparison.OrdinalIgnoreCase);
        var missing = new Stack<string>();
        for (var directory = Path.GetDirectoryName(path)!; !Directory.Exists(directory); directory = Path.GetDirectoryName(directory)!)
        {
            Assert.StartsWith(Root + Path.DirectorySeparatorChar, directory, StringComparison.OrdinalIgnoreCase);
            missing.Push(directory);
        }
        while (missing.TryPop(out var directory))
        {
            AssertPlainAncestors(Path.GetDirectoryName(directory)!);
            Directory.CreateDirectory(directory);
            _directories.Add(directory);
        }
        AssertPlainAncestors(Path.GetDirectoryName(path)!);
        Assert.False(File.Exists(path) || Directory.Exists(path));
        var bytes = new UTF8Encoding(false, true).GetBytes(content);
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(bytes);
        _files.Add(path, bytes);
        return path;
    }

    private static void AssertPlainAncestors(string directory)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(directory)); current is not null; current = current.Parent)
        {
            Assert.True(current.Exists);
            Assert.False(current.Attributes.HasFlag(FileAttributes.ReparsePoint));
        }
    }

    public void Dispose()
    {
        Assert.Equal(_parent, Path.GetDirectoryName(Root));
        Assert.Equal("model-root-" + _owner, Path.GetFileName(Root));
        AssertPlainAncestors(Root);
        Assert.Equal(_owner, File.ReadAllText(Path.Combine(Root, ".fixture-owner")));
        // Only known synthetic files and nonrecursive empty directories; never follow links.
        foreach (var pair in _files)
        {
            Assert.StartsWith(Root + Path.DirectorySeparatorChar, pair.Key, StringComparison.OrdinalIgnoreCase);
            AssertPlainAncestors(Path.GetDirectoryName(pair.Key)!);
            Assert.False(File.GetAttributes(pair.Key).HasFlag(FileAttributes.ReparsePoint));
            Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key));
        }
        foreach (var pair in _files) File.Delete(pair.Key);
        foreach (var directory in _directories.OrderByDescending(path => path.Length))
        {
            Assert.True(directory == Root || directory.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            AssertPlainAncestors(directory);
            Directory.Delete(directory, recursive: false);
        }
    }

    private sealed class NoCommands : IDotnetTool
    {
        public Task<CommandResult> RestoreAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in this fixture.");
        public Task<CommandResult> BuildAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in this fixture.");
        public Task<CommandResult> TestAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in this fixture.");
    }
}
