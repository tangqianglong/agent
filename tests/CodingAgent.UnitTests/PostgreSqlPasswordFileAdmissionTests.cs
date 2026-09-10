using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class PostgreSqlPasswordFileAdmissionTests(ITestOutputHelper output) : IDisposable
{
    // Synthetic only: no real account, endpoint, or usable credential. The colon-delimited
    // value deliberately has no content-heuristic marker such as a named password field.
    private const string Canary = "SYNTHETIC_PG_597";
    private const string SecretText = "db.example.invalid:5432:exampledb:exampleuser:" + Canary;
    private const string PublicText = "Public deployment notes for a local example.";
    private readonly string fixtureRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-file-tool"));
    private readonly string fixtureId = Guid.NewGuid().ToString("N");
    private string Container => Path.Combine(fixtureRoot, fixtureId);
    private string Project => Path.Combine(Container, "project");

    public static IEnumerable<object[]> FileToolCases()
    {
        foreach (var path in StandardPaths())
            foreach (var operation in new[] { "read", "hash", "list" })
                yield return [path, operation];
    }

    public static IEnumerable<object[]> DeveloperCases()
    {
        foreach (var path in StandardPaths())
            foreach (var operation in new[] { "read", "range", "search", "list" })
                foreach (var admissionMode in Enumerable.Range(0, 3))
                    yield return [path, operation, admissionMode];
    }

    private static string[] StandardPaths() => [".pgpass", "pgpass.conf", "src/.PGPASS", "src/nested/PGPASS.CONF"];

    [Theory]
    [InlineData(".pgpass")]
    [InlineData("pgpass.conf")]
    [InlineData(".PGPASS")]
    [InlineData("PGPASS.CONF")]
    [InlineData("src/.pgpass")]
    [InlineData("src/pgpass.conf")]
    [InlineData(@"src\nested\.PgPaSs")]
    [InlineData(@"src\nested\pGpAsS.CoNf")]
    public void Policy_RejectsStandardNamesRegardlessOfCasingOrSeparator(string path)
    {
        Assert.False(SensitiveFilePolicy.ContainsSensitiveContent(SecretText));
        Assert.True(SensitiveFilePolicy.IsSensitiveRelativePath(path), "Standard PostgreSQL filename was admitted.");
    }

    [Theory]
    [InlineData(".pgpass.example")]
    [InlineData("pgpass.conf.example")]
    [InlineData("docs/pgpass.md")]
    [InlineData("src/.pgpass.txt")]
    [InlineData("src/pgpass.config")]
    [InlineData(@"docs\PGPASS.CONF.md")]
    public void Policy_DoesNotReplaceExactNamesWithAnOverbroadSubstringRule(string path) =>
        Assert.False(SensitiveFilePolicy.IsSensitiveRelativePath(path));

    [Theory]
    [MemberData(nameof(FileToolCases))]
    public async Task FileTool_RejectsStandardNamesWithoutReturningContentsHashOrListing(string relative, string operation)
    {
        var path = await WriteAsync(relative, SecretText);
        var before = await File.ReadAllBytesAsync(path);
        var (tool, _, _) = Tools();
        Assert.False(SensitiveFilePolicy.ContainsSensitiveContent(SecretText));

        string? returned = null;
        IReadOnlyList<string>? files = null;
        var error = await Record.ExceptionAsync(async () =>
        {
            if (operation == "list") files = await tool.ListFilesAsync(Project, CancellationToken.None);
            else returned = operation == "read"
                ? await tool.ReadFileAsync(Project, relative, CancellationToken.None)
                : await tool.ComputeFileHashAsync(Project, relative, CancellationToken.None);
        });
        output.WriteLine("PGPASS597 " + JsonSerializer.Serialize(new
        {
            boundary = "FileTool", relative, operation, returned = returned is not null,
            canaryReturned = returned?.Contains(Canary, StringComparison.Ordinal) == true,
            hashReturned = returned == Hash(SecretText), listed = files?.Contains(relative) == true,
            errorType = error?.GetType().Name
        }));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        if (operation == "list")
        {
            Assert.Null(error);
            Assert.NotNull(files);
            Assert.DoesNotContain(relative, files);
        }
        else
        {
            AssertDenied(error);
            Assert.Null(returned);
        }
    }

    [Theory]
    [MemberData(nameof(DeveloperCases))]
    public async Task DeveloperTools_DenyBeforeAllowlistOrReadableIndex(string relative, string operation, int admissionMode)
    {
        var path = await WriteAsync(relative, SecretText);
        var before = await File.ReadAllBytesAsync(path);
        var (_, executor, _) = Tools();
        var session = Session(relative, admissionMode);
        Assert.False(SensitiveFilePolicy.ContainsSensitiveContent(SecretText));
        Assert.Empty(session.ReadFiles);

        DeveloperObservation? observation = null;
        var error = await Record.ExceptionAsync(async () =>
        {
            observation = await executor.ExecuteAsync(session, Action(operation, relative), CancellationToken.None);
        });
        var wire = observation is null ? string.Empty : JsonSerializer.Serialize(observation);
        output.WriteLine("PGPASS597 " + JsonSerializer.Serialize(new
        {
            boundary = "Developer", relative, operation, admissionMode,
            returned = observation is not null, canaryReturned = wire.Contains(Canary, StringComparison.Ordinal),
            listed = observation?.Files.Contains(relative) == true,
            readRecorded = session.ReadFiles.Contains(relative), errorType = error?.GetType().Name
        }));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        if (operation is "read" or "range")
        {
            AssertDenied(error);
            Assert.Null(observation);
        }
        else
        {
            Assert.Null(error);
            Assert.NotNull(observation);
            Assert.True(observation.Success);
            Assert.DoesNotContain(Canary, wire, StringComparison.Ordinal);
            Assert.DoesNotContain(relative, observation.Content, StringComparison.Ordinal);
            Assert.Empty(observation.Files);
        }
        Assert.Empty(session.ReadFiles);
        Assert.Empty(session.Changes);
    }

    [Theory]
    [InlineData(".pgpass.example")]
    [InlineData("docs/pgpass.conf.example")]
    public async Task BenignExamples_RemainReadableHashableSearchableAndListable(string relative)
    {
        // These contain public prose, not renamed credentials. This is not a DLP claim.
        var path = await WriteAsync(relative, PublicText);
        var before = await File.ReadAllBytesAsync(path);
        var (tool, executor, _) = Tools();
        Assert.Equal(PublicText, await tool.ReadFileAsync(Project, relative, CancellationToken.None));
        Assert.Equal(Hash(PublicText), await tool.ComputeFileHashAsync(Project, relative, CancellationToken.None));
        Assert.Contains(relative, await tool.ListFilesAsync(Project, CancellationToken.None));
        var session = Session(relative, 0);
        foreach (var operation in new[] { "read", "range", "search", "list" })
        {
            var action = operation == "search" ? new SearchTextAction { Query = "Public deployment", PathGlob = "**" } : Action(operation, relative);
            var result = await executor.ExecuteAsync(session, action, CancellationToken.None);
            Assert.True(result.Success);
            Assert.Contains(relative, result.Files);
            if (operation != "list") Assert.Contains(PublicText, result.Content, StringComparison.Ordinal);
        }
        Assert.Contains(relative, session.ReadFiles);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(".pgpass")]
    [InlineData("pgpass.conf")]
    public async Task ProjectIndexer_PreservesExistingExtensionBasedOmission(string relative)
    {
        // Already omitted before this repair: do not count indexing as a reproduced leak.
        var path = await WriteAsync(relative, SecretText);
        var before = await File.ReadAllBytesAsync(path);
        await WriteAsync("docs/public.md", PublicText);
        var (tool, _, indexer) = Tools();
        var index = await indexer.BuildIndexAsync(Project, CancellationToken.None);
        Assert.DoesNotContain(index.Files, file => file.RelativePath == relative);
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(index), StringComparison.Ordinal);
        Assert.Contains(index.Files, file => file.RelativePath == "docs/public.md");
        Assert.Empty(await tool.SearchFilesAsync(Project, Canary, 10, CancellationToken.None));
        Assert.Contains(await tool.SearchFilesAsync(Project, "Public deployment", 10, CancellationToken.None),
            match => match.RelativePath == "docs/public.md");
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    private (FileTool File, DeveloperToolExecutor Developer, ProjectIndexer Indexer) Tools()
    {
        var options = new AgentOptions();
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [Container] });
        var indexer = new ProjectIndexer(options);
        return (new FileTool(validator, indexer, options), new DeveloperToolExecutor(validator, new NoCommands(), options), indexer);
    }

    private DeveloperToolSession Session(string relative, int admissionMode)
    {
        // 0: broad allowlist only; 1: stale readable index only; 2: both.
        // No OpenAsync: no copied workspace or additional source snapshot is required.
        var step = new TaskStep
        {
            Id = "step-597", Title = "Inspect synthetic files", RequiredRole = "Developer",
            AllowedPaths = admissionMode == 1 ? ["not-the-target/**"] : ["**"], TargetFiles = [relative]
        };
        var index = new ProjectIndex { ProjectPath = Project };
        if (admissionMode != 0)
            index.Files.Add(new ProjectFileEntry { RelativePath = relative, Content = "Stale public index entry", IsSensitive = false });
        return new DeveloperToolSession
        {
            SourcePath = Project, WorkingPath = Project, OwnsPhysicalWorkspace = false,
            Context = new DeveloperContext(step, new TaskPlan { Goal = "Inspect synthetic files", Steps = [step] }, index, null, null)
        };
    }

    private static DeveloperAction Action(string operation, string relative) => operation switch
    {
        "read" => new ReadFileAction { FilePath = relative },
        "range" => new ReadFileRangeAction { FilePath = relative, StartLine = 1, EndLine = 1 },
        "search" => new SearchTextAction { Query = Canary, PathGlob = "**", Limit = 10 },
        "list" => new ListFilesAction { PathGlob = "**" },
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private async Task<string> WriteAsync(string relative, string content)
    {
        var path = Path.GetFullPath(Path.Combine(Project, relative));
        Assert.StartsWith(Path.GetFullPath(Project) + Path.DirectorySeparatorChar, path, StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(false, true));
        return path;
    }

    private void AssertDenied(Exception? error)
    {
        Assert.True(error is UnauthorizedAccessException, "Standard PostgreSQL file operation was not denied; actual error: " + error?.GetType().Name);
        var denial = Assert.IsType<UnauthorizedAccessException>(error);
        Assert.Null(denial.InnerException);
        Assert.Empty(denial.Data);
        Assert.DoesNotContain(Canary, denial.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Project, denial.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public void Dispose()
    {
        var target = Path.GetFullPath(Container);
        if (!Directory.Exists(target)) return;
        // Delete only this fixture's owned GUID directory after absolute-path validation.
        Assert.True(Guid.TryParseExact(Path.GetFileName(target), "N", out _));
        Assert.Equal(fixtureId, Path.GetFileName(target));
        Assert.Equal(fixtureRoot, Directory.GetParent(target)!.FullName);
        Assert.StartsWith(fixtureRoot + Path.DirectorySeparatorChar, target, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.GetAttributes(fixtureRoot).HasFlag(FileAttributes.ReparsePoint));
        Assert.False(File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint));
        foreach (var entry in Directory.EnumerateFileSystemEntries(target, "*", SearchOption.AllDirectories))
            Assert.False(File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint));
        Directory.Delete(target, recursive: true);
    }

    private sealed class NoCommands : IDotnetTool
    {
        public Task<CommandResult> RestoreAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in this fixture.");
        public Task<CommandResult> BuildAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in this fixture.");
        public Task<CommandResult> TestAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in this fixture.");
    }
}
