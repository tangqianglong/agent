using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Projects;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class SemanticIndexAdmissionTests(ITestOutputHelper output) : IDisposable
{
    private const string Canary = "OwnedSynthetic466Canary";
    private const string Allowed = "namespace Approved466; public class Visible466 { public void Run() { } }";
    private const string DriftDenial = "Semantic source content changed after indexing; rebuild the project index.";
    private readonly string _root = CreateRoot();

    public static IEnumerable<object[]> SensitiveInputs()
    {
        foreach (var marker in new[] { "api_key", "ApIkEy", "API-KEY", "password", "ClientSecret", "client_secret", "PrivateKey", "ACCESS_TOKEN", "refresh_token", "-----BEGIN PRIVATE KEY-----", "-----BEGIN ENCRYPTED PRIVATE KEY-----", "-----BEGIN RSA PRIVATE KEY-----", "-----BEGIN DSA PRIVATE KEY-----", "-----BEGIN EC PRIVATE KEY-----", "-----BEGIN OPENSSH PRIVATE KEY-----", "-----BEGIN PGP PRIVATE KEY BLOCK-----" })
            foreach (var truncated in new[] { false, true })
                yield return [marker, truncated];
    }

    [Theory]
    [MemberData(nameof(SensitiveInputs))]
    public async Task PublicIndexSearchAndPlannerDoNotExposeDeniedSourceSemantics(string marker, bool truncated)
    {
        var options = new AgentOptions { MaxIndexedFileCharacters = truncated ? 8 : 100_000 };
        await WriteAsync("Allowed.cs", Allowed);
        var denied = await WriteAsync("Source.cs", SensitiveSource(marker));
        var before = await File.ReadAllBytesAsync(denied);
        var sut = new ProjectIndexer(options);
        var index = await sut.BuildIndexAsync(_root, CancellationToken.None);
        var entry = Assert.Single(index.Files, file => file.RelativePath == "Source.cs");
        Assert.True(entry.IsSensitive);
        Assert.Equal(truncated, entry.IsContentTruncated);
        Assert.DoesNotContain(Canary, entry.Content, StringComparison.Ordinal);
        Assert.Equal(Hash(SensitiveSource(marker)), entry.ContentHash);

        var search = await sut.SearchAsync(index, Canary, 10, CancellationToken.None);
        var visible = await sut.SearchAsync(index, "Visible466", 10, CancellationToken.None);
        var client = new RecordingClient();
        await new PlannerAgent(client, options).CreatePlanAsync(
            new PlannerContext("Inspect admitted code", index, []), CancellationToken.None);
        Assert.Equal(1, client.Calls);
        var surfaces = new Dictionary<string, string>
        {
            ["symbols"] = JsonSerializer.Serialize(index.Symbols),
            ["references"] = JsonSerializer.Serialize(index.SymbolReferences),
            ["calls"] = JsonSerializer.Serialize(index.CallGraph),
            ["diagnostics"] = JsonSerializer.Serialize(index.Diagnostics),
            ["overview"] = ProjectSemanticContextFormatter.FormatOverview(index),
            ["file-context"] = ProjectSemanticContextFormatter.FormatForFiles(index, ["Source.cs"]),
            ["search"] = JsonSerializer.Serialize(search),
            ["planner"] = client.Prompt
        };
        var exposed = surfaces.Where(pair => pair.Value.Contains(Canary, StringComparison.Ordinal)).Select(pair => pair.Key).ToArray();
        output.WriteLine($"SEMANTIC466_EXPOSURE marker={marker} truncated={truncated} surfaces={string.Join(',', exposed)}");
        Assert.Equal(before, await File.ReadAllBytesAsync(denied));
        Assert.Contains(index.Symbols, symbol => symbol.Name == "Visible466");
        Assert.Contains(visible, result => result.RelativePath == "Allowed.cs");
        Assert.Contains("Visible466", client.Prompt, StringComparison.Ordinal);
        Assert.Empty(exposed);
        Assert.Empty(search);
        Assert.DoesNotContain(index.Diagnostics, diagnostic => diagnostic.RelativePath == "Source.cs");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicIndexSkipsDeniedProjectDescriptorsInsteadOfParsingRedaction(bool truncated)
    {
        await WriteAsync("Source.CSPROJ", $"<Project><!-- password=fake-only --><ItemGroup><PackageReference Include=\"{Canary}\" Version=\"1.0.0\" /></ItemGroup></Project>");
        var index = await new ProjectIndexer(new AgentOptions { MaxIndexedFileCharacters = truncated ? 8 : 100_000 })
            .BuildIndexAsync(_root, CancellationToken.None);
        Assert.True(Assert.Single(index.Files).IsSensitive);
        Assert.Empty(index.Projects);
        Assert.Empty(index.Diagnostics);
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(index), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".cs")]
    [InlineData(".CS")]
    [InlineData(".csproj")]
    [InlineData(".CSPROJ")]
    public async Task AlreadyDeniedEntryIsNotReopenedOrParsed(string extension)
    {
        // No disk file exists: denial must be honored before any second read.
        var index = new ProjectIndex { ProjectPath = _root };
        index.Files.Add(new ProjectFileEntry
        {
            RelativePath = "Missing" + extension,
            Extension = extension,
            IsSensitive = true,
            Content = $"<Project><ItemGroup><PackageReference Include=\"{Canary}\" Version=\"1.0.0\" /></ItemGroup></Project>"
        });
        await new RoslynProjectAnalyzer(new AgentOptions()).EnrichAsync(index, CancellationToken.None);
        Assert.Empty(index.Projects);
        Assert.Empty(index.Symbols);
        Assert.Empty(index.SymbolReferences);
        Assert.Empty(index.CallGraph);
        Assert.Empty(index.Diagnostics);
    }

    [Theory]
    [InlineData("password", false)]
    [InlineData("API_KEY", false)]
    [InlineData("privatekey", false)]
    [InlineData("password", true)]
    public async Task RereadRechecksContentEvenWhenCachedFlagOrHashWouldAdmitIt(string marker, bool changedAfterAdmission)
    {
        var content = SensitiveSource(marker);
        var path = await WriteAsync("Source.cs", content);
        var before = await File.ReadAllBytesAsync(path);
        var index = new ProjectIndex { ProjectPath = _root };
        index.Files.Add(new ProjectFileEntry
        {
            RelativePath = "Source.cs",
            Extension = ".cs",
            IsSensitive = false,
            Content = Allowed,
            ContentHash = Hash(changedAfterAdmission ? Allowed : content)
        });
        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new RoslynProjectAnalyzer(new AgentOptions()).EnrichAsync(index, CancellationToken.None));
        Assert.Equal("File content is sensitive and cannot be sent to the model.", error.Message);
        AssertSanitized(error);
        Assert.Empty(index.Symbols);
        Assert.Empty(index.SymbolReferences);
        Assert.Empty(index.CallGraph);
        Assert.Empty(index.Diagnostics);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("same-length", false)]
    [InlineData("same-length", true)]
    [InlineData("newline", false)]
    [InlineData("unicode", false)]
    [InlineData("truncated-tail", false)]
    [InlineData("missing-hash", false)]
    [InlineData("invalid-hash", false)]
    public async Task RereadRejectsAdmissionDriftBeforePublishingAnySourceGraph(string mode, bool driftFirst)
    {
        var original = "public class Before466 { }";
        var current = "public class Change466 { }";
        if (mode == "newline") { original += "\r\n"; current = original.Replace("\r\n", "\n", StringComparison.Ordinal); }
        if (mode == "unicode") { original += " // \u00e9"; current = original.Replace("\u00e9", "e\u0301", StringComparison.Ordinal); }
        if (mode == "truncated-tail")
        {
            original = "// " + new string('x', 512) + "\n" + original;
            current = original.Replace("Before466", "Change466", StringComparison.Ordinal);
        }
        if (mode is "missing-hash" or "invalid-hash") current = original;
        var path = await WriteAsync("Source.cs", original);
        var stamp = File.GetLastWriteTimeUtc(path);
        var entry = new ProjectFileEntry
        {
            RelativePath = "Source.cs",
            Extension = ".cs",
            ContentHash = Hash(original),
            Content = mode == "truncated-tail" ? original[..8] : original,
            IsContentTruncated = mode == "truncated-tail",
            Size = new FileInfo(path).Length,
            LastWriteTime = stamp
        };
        if (mode == "missing-hash") entry.ContentHash = "";
        if (mode == "invalid-hash") entry.ContentHash = "not-a-valid-content-hash";
        await File.WriteAllTextAsync(path, current, new UTF8Encoding(false, true));
        File.SetLastWriteTimeUtc(path, stamp);
        var bytes = await File.ReadAllBytesAsync(path);
        var stable = await WriteAsync("Allowed.cs", Allowed);
        var admitted = new ProjectFileEntry { RelativePath = "Allowed.cs", Extension = ".cs", ContentHash = Hash(Allowed), Content = Allowed };
        var index = new ProjectIndex { ProjectPath = _root, Files = driftFirst ? [entry, admitted] : [admitted, entry] };
        if (mode == "same-length") Assert.Equal(entry.Size, new FileInfo(path).Length);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        var error = await Assert.ThrowsAsync<IOException>(() =>
            new RoslynProjectAnalyzer(new AgentOptions()).EnrichAsync(index, CancellationToken.None));
        Assert.Equal(DriftDenial, error.Message);
        AssertSanitized(error);
        if (entry.ContentHash.Length != 0)
            Assert.DoesNotContain(entry.ContentHash, error.Message, StringComparison.Ordinal);
        Assert.Empty(index.Symbols);
        Assert.Empty(index.SymbolReferences);
        Assert.Empty(index.CallGraph);
        Assert.Empty(index.Diagnostics);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(Allowed, await File.ReadAllTextAsync(stable));
    }

    public static IEnumerable<object[]> EncodingInputs()
    {
        foreach (var encoding in new[] { "utf8", "utf8-bom", "utf16-le", "utf16-be", "utf32-le", "utf32-be" })
            foreach (var truncated in new[] { false, true })
                yield return [encoding, truncated];
    }

    [Theory]
    [MemberData(nameof(EncodingInputs))]
    public async Task UnchangedAdmittedTextPreservesFullGraphAcrossEncodingAndIndexTruncation(string encodingName, bool truncated)
    {
        var content = "// é \U0001f642\r\n" + Allowed;
        Encoding encoding = encodingName switch
        {
            "utf8" => new UTF8Encoding(false, true),
            "utf8-bom" => new UTF8Encoding(true, true),
            "utf16-le" => new UnicodeEncoding(false, true, true),
            "utf16-be" => new UnicodeEncoding(true, true, true),
            "utf32-le" => new UTF32Encoding(false, true, true),
            "utf32-be" => new UTF32Encoding(true, true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(encodingName))
        };
        var path = Path.Combine(_root, "Allowed.CS");
        await File.WriteAllTextAsync(path, content, encoding);
        var bytes = await File.ReadAllBytesAsync(path);
        var options = new AgentOptions { MaxIndexedFileCharacters = truncated ? 8 : 100_000 };
        var index = await new ProjectIndexer(options).BuildIndexAsync(_root, CancellationToken.None);
        var file = Assert.Single(index.Files);
        Assert.False(file.IsSensitive);
        Assert.Equal(truncated, file.IsContentTruncated);
        Assert.Equal(Hash(content), file.ContentHash);
        if (truncated) Assert.NotEqual(Hash(file.Content), file.ContentHash);
        else Assert.Equal(content, file.Content);
        Assert.Contains(index.Symbols, symbol => symbol.Name == "Visible466");
        Assert.Contains(index.Symbols, symbol => symbol.Name == "Run");
        Assert.DoesNotContain(index.Diagnostics, diagnostic => diagnostic.Severity == "Error");
        var graph = JsonSerializer.Serialize(new { index.Symbols, index.SymbolReferences, index.CallGraph, index.Diagnostics, index.SemanticSummary });
        var overview = ProjectSemanticContextFormatter.FormatOverview(index);
        var client = new RecordingClient();
        await new PlannerAgent(client, options).CreatePlanAsync(
            new PlannerContext("Inspect admitted code", index, []), CancellationToken.None);
        output.WriteLine($"SEMANTIC466_COMPAT encoding={encodingName} truncated={truncated} graph={Hash(graph)} overview={Hash(overview)} planner={Hash(client.Prompt)}");
        Assert.Contains("Visible466", client.Prompt, StringComparison.Ordinal);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task MetadataOnlyChangeDoesNotRejectUnchangedDecodedSource()
    {
        var path = await WriteAsync("Source.cs", Allowed);
        var file = new ProjectFileEntry
        {
            RelativePath = "Source.cs",
            Extension = ".cs",
            Content = Allowed,
            ContentHash = Hash(Allowed),
            Size = new FileInfo(path).Length,
            LastWriteTime = File.GetLastWriteTimeUtc(path)
        };
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        // A BOM/encoding change is also allowed when the strictly decoded text is identical.
        await File.WriteAllTextAsync(path, Allowed, new UnicodeEncoding(false, true, true));
        var index = new ProjectIndex { ProjectPath = _root, Files = [file] };
        await new RoslynProjectAnalyzer(new AgentOptions()).EnrichAsync(index, CancellationToken.None);
        Assert.Contains(index.Symbols, symbol => symbol.Name == "Visible466");
    }

    private static string SensitiveSource(string marker) =>
        $"// {marker}=owned-fake-value-not-a-real-credential\nnamespace Denied466; public class {Canary} {{ public void Run() {{ var other = new {Canary}(); other.Run(); }} public {Canary}Unknown Build() => null; }}";

    private void AssertSanitized(Exception error)
    {
        Assert.Null(error.InnerException);
        Assert.Empty(error.Data);
        Assert.DoesNotContain(_root, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Canary, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Source.cs", error.Message, StringComparison.Ordinal);
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false, true).GetBytes(text)));
    private async Task<string> WriteAsync(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(false, true));
        return path;
    }
    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "semantic-index-admission466", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
    public void Dispose()
    {
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "semantic-index-admission466")) + Path.DirectorySeparatorChar;
        var resolved = Path.GetFullPath(_root);
        if (!resolved.StartsWith(parent, StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Fixture cleanup escaped its owned root.");
        Directory.Delete(resolved, recursive: true);
    }
    private sealed class RecordingClient : IAgentJsonClient
    {
        public string Prompt { get; private set; } = "";
        public int Calls { get; private set; }
        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Calls++;
            Prompt = userPrompt;
            return Task.FromResult((T)(object)new TaskPlan());
        }
    }
}
