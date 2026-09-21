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

public sealed class ModelFileContentBoundaryTests(ITestOutputHelper output) : IDisposable
{
    private const string Canary = "owned-fake-value-446-not-a-real-credential";
    private const string Denial = "File content is sensitive and cannot be sent to the model.";
    private const string Relative = "src/Settings.json";
    private readonly string root = Path.Combine(Path.GetTempPath(), "coding-agent-content-446", Guid.NewGuid().ToString("N"));
    private bool testCompleted;
    private static readonly string[] Markers = ["api_key", "apikey", "api-key", "password", "clientsecret", "client_secret", "privatekey", "access_token", "refresh_token"];
    private static string Sensitive(int id, bool upper = false) =>
        Canary + "\n" + new string('x', 512) + "\n" + (upper ? Markers[id].ToUpperInvariant() : Markers[id]) + "=synthetic";

    public static IEnumerable<object[]> MarkerReads()
    {
        for (var id = 0; id < Markers.Length; id++)
            foreach (var upper in new[] { false, true })
                foreach (var hash in new[] { false, true }) yield return [id, upper, hash];
    }

    public static IEnumerable<object[]> SessionReads()
    {
        for (var id = 0; id < Markers.Length; id++)
            foreach (var stale in new[] { false, true })
                for (var mode = 0; mode < 3; mode++) yield return [id, stale, mode];
    }

    public static IEnumerable<object[]> IndexedDenials()
    {
        for (var id = 0; id < Markers.Length; id++)
            foreach (var list in new[] { false, true }) yield return [id, list];
    }

    public static IEnumerable<object[]> PathDenials()
    {
        foreach (var path in new[] { "src/.env", "src/credentials.json", "src/private.pem", "src/.aws/Settings.json" })
            for (var mode = 0; mode < 4; mode++) yield return [path, mode];
    }

    [Theory, MemberData(nameof(MarkerReads))]
    public async Task IndexedRedaction_CannotBeBypassedByExactFileReadOrHash(int id, bool upper, bool hash)
    {
        var (source, options, tool, executor) = Create();
        var content = Sensitive(id, upper);
        var path = await WriteAsync(source, Relative, Encoding.UTF8.GetBytes(content));
        var indexer = new ProjectIndexer(options);
        var index = await indexer.BuildIndexAsync(source, CancellationToken.None);
        var entry = Assert.Single(index.Files);
        Assert.True(entry.IsSensitive);
        Assert.Equal("[SENSITIVE CONTENT REDACTED FROM LLM CONTEXT]", entry.Content);
        Assert.Equal(Hash(content), entry.ContentHash);
        Assert.All(await tool.SearchFilesAsync(source, Canary, 20, CancellationToken.None),
            match => Assert.DoesNotContain(Canary, match.Snippet, StringComparison.Ordinal));
        var observation = await CaptureAsync(path, () => hash
            ? tool.ComputeFileHashAsync(source, Relative, CancellationToken.None)
            : tool.ReadFileAsync(source, Relative, CancellationToken.None));
        AssertDenied(observation.Error);
        Assert.Null(observation.Value);
        testCompleted = true;
    }

    [Theory, MemberData(nameof(SessionReads))]
    public async Task ActualSession_RechecksWholeSnapshotBeforeReadRangeOrSearch(int id, bool stale, int mode)
    {
        var (source, options, _, executor) = Create();
        if (stale) await WriteAsync(source, Relative, Encoding.UTF8.GetBytes("ordinary baseline"));
        var index = await new ProjectIndexer(options).BuildIndexAsync(source, CancellationToken.None);
        var session = await executor.OpenAsync(Context(index), CancellationToken.None);
        var path = await WriteAsync(session.WorkingPath, Relative, Encoding.UTF8.GetBytes(Sensitive(id, id % 2 == 1)));
        var result = await CaptureAsync(path, async () => JsonSerializer.Serialize(
            await executor.ExecuteAsync(session, Action(mode, Relative), CancellationToken.None)));
        Assert.Empty(session.ReadFiles);
        if (mode == 2)
        {
            Assert.Null(result.Error);
            var observation = JsonSerializer.Deserialize<DeveloperObservation>(result.Value!)!;
            Assert.True(observation.Success);
            Assert.False(observation.ProducedNewInformation);
            Assert.Empty(observation.Content);
            Assert.Empty(observation.Files);
        }
        else { AssertDenied(result.Error); Assert.Null(result.Value); }
        testCompleted = true;
    }

    [Theory, MemberData(nameof(IndexedDenials))]
    public async Task IndexedSensitiveDeny_CannotBeOverriddenByAllowedPaths(int id, bool list)
    {
        var (source, options, _, executor) = Create();
        await WriteAsync(source, Relative, Encoding.UTF8.GetBytes(Sensitive(id)));
        var index = await new ProjectIndexer(options).BuildIndexAsync(source, CancellationToken.None);
        Assert.True(Assert.Single(index.Files).IsSensitive);
        var session = await executor.OpenAsync(Context(index), CancellationToken.None);
        // Even a later benign snapshot cannot override the index's explicit sensitive deny.
        var path = await WriteAsync(session.WorkingPath, Relative, Encoding.UTF8.GetBytes(Canary));
        var result = await CaptureAsync(path, async () => JsonSerializer.Serialize(
            await executor.ExecuteAsync(session, Action(list ? 3 : 2, Relative), CancellationToken.None)));
        Assert.Null(result.Error);
        var observation = JsonSerializer.Deserialize<DeveloperObservation>(result.Value!)!;
        Assert.Empty(observation.Content);
        Assert.Empty(observation.Files);
        Assert.False(observation.ProducedNewInformation);
        testCompleted = true;
    }

    [Theory, MemberData(nameof(PathDenials))]
    public async Task SessionTargetAllowlist_CannotOverrideExistingSensitivePathPolicy(string relative, int mode)
    {
        var (source, options, _, executor) = Create();
        var index = await new ProjectIndexer(options).BuildIndexAsync(source, CancellationToken.None);
        var session = await executor.OpenAsync(Context(index), CancellationToken.None);
        var path = await WriteAsync(session.WorkingPath, relative, Encoding.UTF8.GetBytes(Canary));
        var result = await CaptureAsync(path, async () => JsonSerializer.Serialize(
            await executor.ExecuteAsync(session, Action(mode, relative), CancellationToken.None)));
        Assert.Empty(session.ReadFiles);
        if (mode < 2) Assert.IsType<UnauthorizedAccessException>(result.Error);
        else
        {
            Assert.Null(result.Error);
            var observation = JsonSerializer.Deserialize<DeveloperObservation>(result.Value!)!;
            Assert.Empty(observation.Content);
            Assert.Empty(observation.Files);
        }
        testCompleted = true;
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5)]
    public async Task HealthyUnicodeBomContent_RetainsExactReadHashRangeAndSearch(int encoding)
    {
        var (source, options, tool, executor) = Create();
        const string content = "hello 世界 🌍\nsecond line";
        Encoding codec = encoding switch
        {
            0 => new UTF8Encoding(false, true),
            1 => new UTF8Encoding(true, true),
            2 => new UnicodeEncoding(false, true, true),
            3 => new UnicodeEncoding(true, true, true),
            4 => new UTF32Encoding(false, true, true),
            _ => new UTF32Encoding(true, true, true)
        };
        var path = await WriteAsync(source, Relative, [.. codec.GetPreamble(), .. codec.GetBytes(content)]);
        Assert.Equal(content, await tool.ReadFileAsync(source, Relative, CancellationToken.None));
        Assert.Equal(Hash(content), await tool.ComputeFileHashAsync(source, Relative, CancellationToken.None));
        var index = await new ProjectIndexer(options).BuildIndexAsync(source, CancellationToken.None);
        Assert.False(Assert.Single(index.Files).IsSensitive);
        Assert.Equal(Hash(content), index.Files[0].ContentHash);
        var session = await executor.OpenAsync(Context(index), CancellationToken.None);
        var read = await executor.ExecuteAsync(session, Action(0, Relative), CancellationToken.None);
        Assert.Equal(content, read.Content);
        var range = await executor.ExecuteAsync(session, Action(1, Relative), CancellationToken.None);
        Assert.Equal("     1: hello 世界 🌍", range.Content);
        var search = await executor.ExecuteAsync(session, new SearchTextAction { Query = "hello", PathGlob = "src/**" }, CancellationToken.None);
        Assert.Contains("hello 世界 🌍", search.Content);
        Assert.Contains(Relative, search.Files);
        Assert.Contains(Relative, session.ReadFiles);
        var list = await executor.ExecuteAsync(session, Action(3, Relative), CancellationToken.None);
        Assert.Contains(Relative, list.Files);
        await CaptureAsync(path, () => tool.ReadFileAsync(source, Relative, CancellationToken.None));
        testCompleted = true;
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public async Task OversizedInput_RemainsBounded(int mode)
    {
        var result = await BoundaryAsync(mode, Encoding.UTF8.GetBytes(new string('x', 4097)), CancellationToken.None);
        if (mode == 4) { Assert.Null(result.Error); Assert.DoesNotContain(Canary, result.Value!); }
        else Assert.IsType<IOException>(result.Error);
        testCompleted = true;
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public async Task MalformedUnicode_RemainsFailClosed(int mode)
    {
        var result = await BoundaryAsync(mode, [0xc3, 0x28], CancellationToken.None);
        var error = Assert.IsType<InvalidDataException>(result.Error);
        Assert.Equal("Text content is not valid Unicode for its encoding.", error.Message);
        Assert.Null(error.InnerException);
        testCompleted = true;
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public async Task PreCancelledRead_RemainsCancelled(int mode)
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var result = await BoundaryAsync(mode, Encoding.UTF8.GetBytes(Sensitive(0)), cancellation.Token);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Error);
        testCompleted = true;
    }

    private async Task<(string? Value, Exception? Error)> BoundaryAsync(int mode, byte[] bytes, CancellationToken token)
    {
        var (source, options, tool, executor) = Create();
        if (mode < 2)
        {
            var path = await WriteAsync(source, Relative, bytes);
            return await CaptureAsync(path, () => mode == 0 ? tool.ReadFileAsync(source, Relative, token) : tool.ComputeFileHashAsync(source, Relative, token));
        }
        var index = await new ProjectIndexer(options).BuildIndexAsync(source, CancellationToken.None);
        var session = await executor.OpenAsync(Context(index), CancellationToken.None);
        var target = await WriteAsync(session.WorkingPath, Relative, bytes);
        return await CaptureAsync(target, async () => JsonSerializer.Serialize(await executor.ExecuteAsync(session, Action(mode - 2, Relative), token)));
    }

    private (string Source, AgentOptions Options, FileTool Tool, DeveloperToolExecutor Executor) Create()
    {
        var source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(root, "sessions"), MaxIndexFileBytes = 4096, MaxDeveloperObservationCharacters = 128, MaxIndexedFileCharacters = 64 };
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] });
        return (source, options, new FileTool(validator, new ProjectIndexer(options), options), new DeveloperToolExecutor(validator, new NoCommands(), options));
    }

    private static DeveloperContext Context(ProjectIndex index)
    {
        var step = new TaskStep { Id = "step-446", Title = "read", Description = "read only", RequiredRole = "Developer", AllowedPaths = ["src/**"], TargetFiles = [Relative] };
        return new DeveloperContext(step, new TaskPlan { Goal = "read safely", Steps = [step] }, index, null, null);
    }

    private static DeveloperAction Action(int mode, string relative) => mode switch
    {
        0 => new ReadFileAction { FilePath = relative },
        1 => new ReadFileRangeAction { FilePath = relative, StartLine = 1, EndLine = 1 },
        2 => new SearchTextAction { Query = Canary, PathGlob = "src/**", Limit = 20 },
        _ => new ListFilesAction { PathGlob = "src/**" }
    };

    private static async Task<string> WriteAsync(string folder, string relative, byte[] bytes)
    {
        var path = Path.Combine(folder, relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes); return path;
    }

    private async Task<(string? Value, Exception? Error)> CaptureAsync(string path, Func<Task<string>> action)
    {
        var before = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
        string? value = null; Exception? error = null;
        try { value = await action(); } catch (Exception caught) { error = caught; }
        var after = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
        output.WriteLine("CONTENT446 " + JsonSerializer.Serialize(new { path, before, after, returned = value is not null, canaryReturned = value?.Contains(Canary, StringComparison.Ordinal) == true, errorType = error?.GetType().FullName, errorMessage = error?.Message, hasInner = error?.InnerException is not null }));
        Assert.Equal(before, after);
        if (error is not null) Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        return (value, error);
    }

    private static void AssertDenied(Exception? error)
    {
        var denial = Assert.IsType<UnauthorizedAccessException>(error);
        Assert.Equal(Denial, denial.Message); Assert.Null(denial.InnerException); Assert.Empty(denial.Data);
    }
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private sealed class NoCommands : IDotnetTool
    {
        public Task<CommandResult> RestoreAsync(string path, CancellationToken token) => throw new InvalidOperationException("No command is permitted by this read-only fixture.");
        public Task<CommandResult> BuildAsync(string path, CancellationToken token) => throw new InvalidOperationException("No command is permitted by this read-only fixture.");
        public Task<CommandResult> TestAsync(string path, CancellationToken token) => throw new InvalidOperationException("No command is permitted by this read-only fixture.");
    }
    public void Dispose()
    {
        if (testCompleted && Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

}
