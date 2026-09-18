using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class FileToolGitMetadataAdmissionTests : IDisposable
{
    // Never usable credentials, a real repository, or a gitdir pointing at an existing path.
    private const string Canary = "SYNTHETIC_GIT_AUTH_760";
    private const string PublicText = "Public documentation for the sample project.";
    private readonly string _parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-file-tool"));
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);
    private string Root => Path.Combine(_parent, "git-metadata-" + _owner);

    public FileToolGitMetadataAdmissionTests()
    {
        AssertPlainAncestors(Path.GetDirectoryName(_parent)!);
        Directory.CreateDirectory(_parent);
        AssertPlainAncestors(_parent);
        Assert.False(File.Exists(Root) || Directory.Exists(Root));
        Directory.CreateDirectory(Root);
        _directories.Add(Root);
        Write(".fixture-owner", _owner);
    }

    private static string[] MetadataPaths() =>
    [
        ".git/config", ".git/config.worktree", "nested/.git/modules/child/config",
        "nested/.GIT/worktrees/child/config.worktree", ".git", "nested/.GIT"
    ];

    public static IEnumerable<object[]> FileOperations()
    {
        foreach (var relative in MetadataPaths())
            foreach (var operation in new[] { "read", "hash", "list" })
                yield return [relative, operation];
    }

    public static IEnumerable<object[]> DeveloperOperations()
    {
        foreach (var relative in MetadataPaths())
            foreach (var operation in new[] { "read", "range" })
                yield return [relative, operation];
    }

    public static IEnumerable<object[]> Metadata() => MetadataPaths().Select(path => new object[] { path });

    private static string MetadataContent(string relative) =>
        relative.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? "gitdir: SYNTHETIC_NONEXISTENT_760/" + Canary + "\n"
            : "[http \"https://example.invalid/\"]\n\textraHeader = Authorization: Bearer " + Canary + "\n";

    [Theory]
    [MemberData(nameof(FileOperations))]
    public async Task FileTool_DeniesGitMetadataWithoutReadingOrHashingIt(string relative, string operation)
    {
        var content = MetadataContent(relative);
        Assert.False(SensitiveFilePolicy.ContainsSensitiveContent(content));
        var target = Write(relative, content);
        var (tool, _, _) = Tools();
        if (operation == "list")
        {
            var files = await tool.ListFilesAsync(Root, CancellationToken.None);
            Assert.DoesNotContain(relative, files);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => operation == "read"
                ? tool.ReadFileAsync(Root, relative, CancellationToken.None)
                : tool.ComputeFileHashAsync(Root, relative, CancellationToken.None));
            Assert.Null(error.InnerException);
            Assert.Empty(error.Data);
            Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(Root, error.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(_files[target], File.ReadAllBytes(target));
    }

    [Theory]
    [MemberData(nameof(DeveloperOperations))]
    public async Task Developer_ExistingIgnoredPathDenialCannotBeOverriddenByIndexOrAllowlist(string relative, string operation)
    {
        var target = Write(relative, MetadataContent(relative));
        var (_, executor, _) = Tools();
        var step = new TaskStep
        {
            Id = "step-760", Title = "Inspect public project files", RequiredRole = "Developer",
            AllowedPaths = ["**"], TargetFiles = [relative]
        };
        var index = new ProjectIndex { ProjectPath = Root };
        index.Files.Add(new ProjectFileEntry
        {
            RelativePath = relative, Content = "Stale public content", IsSensitive = false
        });
        var session = new DeveloperToolSession
        {
            SourcePath = Root, WorkingPath = Root, OwnsPhysicalWorkspace = false,
            Context = new DeveloperContext(step, new TaskPlan { Goal = step.Title, Steps = [step] }, index, null, null)
        };
        DeveloperAction action = operation == "read" ? new ReadFileAction { FilePath = relative }
            : new ReadFileRangeAction { FilePath = relative, StartLine = 1, EndLine = 1 };
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            executor.ExecuteAsync(session, action, CancellationToken.None));
        Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(session.ReadFiles);
        Assert.Empty(session.Changes);
        Assert.Equal(_files[target], File.ReadAllBytes(target));
    }

    [Theory]
    [MemberData(nameof(Metadata))]
    public async Task IndexAndSearch_ExistingMetadataOmissionIsPreserved(string relative)
    {
        var target = Write(relative, MetadataContent(relative));
        Write("public.md", PublicText);
        var (tool, _, indexer) = Tools();
        var index = await indexer.BuildIndexAsync(Root, CancellationToken.None);
        Assert.DoesNotContain(index.Files, file => file.RelativePath == relative);
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(index), StringComparison.Ordinal);
        Assert.Empty(await tool.SearchFilesAsync(Root, Canary, 10, CancellationToken.None));
        Assert.Contains(await tool.SearchFilesAsync(Root, "Public documentation", 10, CancellationToken.None),
            result => result.RelativePath == "public.md");
        Assert.Equal(_files[target], File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData(".github/docs.md")]
    [InlineData(".gitignore")]
    [InlineData(".gitattributes")]
    [InlineData(".gitmodules")]
    [InlineData("my.git/config")]
    [InlineData("docs/.git.example")]
    public async Task PublicNearNames_RemainReadableHashableAndListable(string relative)
    {
        var target = Write(relative, PublicText);
        var (tool, _, _) = Tools();
        Assert.Equal(PublicText, await tool.ReadFileAsync(Root, relative, CancellationToken.None));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PublicText))),
            await tool.ComputeFileHashAsync(Root, relative, CancellationToken.None));
        Assert.Contains(relative, await tool.ListFilesAsync(Root, CancellationToken.None));
        Assert.Equal(_files[target], File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("hash")]
    public async Task CancelledOrdinaryReads_PreserveCancellation(string operation)
    {
        var target = Write("public.md", PublicText);
        var (tool, _, _) = Tools();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation == "read"
            ? tool.ReadFileAsync(Root, "public.md", cancellation.Token)
            : tool.ComputeFileHashAsync(Root, "public.md", cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(_files[target], File.ReadAllBytes(target));
    }

    private (FileTool File, DeveloperToolExecutor Developer, ProjectIndexer Indexer) Tools()
    {
        var options = new AgentOptions();
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [Root] });
        var indexer = new ProjectIndexer(options);
        return (new FileTool(validator, indexer, options), new DeveloperToolExecutor(validator, new NoCommands(), options), indexer);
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
        Assert.Equal("git-metadata-" + _owner, Path.GetFileName(Root));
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
