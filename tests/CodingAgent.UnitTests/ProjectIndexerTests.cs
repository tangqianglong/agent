using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class ProjectIndexerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-index", Guid.NewGuid().ToString("N"));

    public ProjectIndexerTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        Directory.CreateDirectory(Path.Combine(_root, "src", "Contracts"));
        Directory.CreateDirectory(Path.Combine(_root, "src", "Services"));
        Directory.CreateDirectory(Path.Combine(_root, "src", "Controllers"));
        Directory.CreateDirectory(Path.Combine(_root, "tests"));
        Directory.CreateDirectory(Path.Combine(_root, "bin"));

        File.WriteAllText(Path.Combine(_root, "Sample.csproj"), """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageReference Include="Example.Package" Version="1.2.3" /></ItemGroup>
</Project>
""");
        File.WriteAllText(Path.Combine(_root, "tests", "Sample.Tests.csproj"), """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><ProjectReference Include="..\Sample.csproj" /></ItemGroup>
</Project>
""");
        File.WriteAllText(Path.Combine(_root, "src", "Contracts", "IUserRepository.cs"), """
namespace Sample.Contracts;
public interface IUserRepository
{
    void Save(string userName);
}
""");
        File.WriteAllText(Path.Combine(_root, "src", "Services", "UserService.cs"), """
using Sample.Contracts;
namespace Sample.Services;
public sealed class UserService(IUserRepository repository)
{
    public void Register(string userName) => repository.Save(userName);
}
""");
        File.WriteAllText(Path.Combine(_root, "src", "Controllers", "UserController.cs"), """
using Sample.Services;
namespace Sample.Controllers;
public sealed class UserController(UserService service)
{
    public void Post(string name) => service.Register(name);
}
""");
        File.WriteAllText(Path.Combine(_root, "README.md"), "User registration service");
        File.WriteAllText(Path.Combine(_root, "bin", "Ignored.cs"), "ignored");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "not indexed");
    }

    [Fact]
    public async Task BuildIndex_FiltersBuildOutput_AndSearchesCode()
    {
        var sut = new ProjectIndexer(new AgentOptions());
        var index = await sut.BuildIndexAsync(_root, CancellationToken.None);

        Assert.Contains(index.Files, item => item.RelativePath == "src/Services/UserService.cs");
        Assert.Contains(index.Files, item => item.RelativePath == "README.md");
        Assert.DoesNotContain(index.Files, item => item.RelativePath.Contains("Ignored", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(index.Files, item => item.RelativePath == "notes.txt");

        var results = await sut.SearchAsync(index, "Register UserService", 5, CancellationToken.None);
        var serviceResult = Assert.Single(results, item => item.RelativePath == "src/Services/UserService.cs");
        Assert.Contains(serviceResult.MatchedSymbols, item => item.Contains("UserService", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildIndex_CreatesRoslynSymbolReferenceCallAndProjectGraphs()
    {
        var sut = new ProjectIndexer(new AgentOptions());
        var index = await sut.BuildIndexAsync(_root, CancellationToken.None);

        Assert.Contains(index.Symbols, symbol =>
            symbol.QualifiedName.Contains("Sample.Services.UserService", StringComparison.Ordinal) && symbol.Kind == "Class");
        Assert.Contains(index.Symbols, symbol =>
            symbol.Name == "Register" && symbol.RelativePath == "src/Services/UserService.cs");
        Assert.Contains(index.Symbols, symbol =>
            symbol.Name == "IUserRepository" && symbol.Kind == "Interface");

        Assert.Contains(index.CallGraph, edge =>
            edge.CallerQualifiedName.Contains("UserService.Register", StringComparison.Ordinal) &&
            edge.CalleeQualifiedName.Contains("IUserRepository.Save", StringComparison.Ordinal));
        Assert.Contains(index.CallGraph, edge =>
            edge.CallerQualifiedName.Contains("UserController.Post", StringComparison.Ordinal) &&
            edge.CalleeQualifiedName.Contains("UserService.Register", StringComparison.Ordinal));
        Assert.Contains(index.SymbolReferences, reference =>
            reference.ReferenceKind == "TypeUsage" &&
            reference.TargetQualifiedName.Contains("IUserRepository", StringComparison.Ordinal));

        var application = Assert.Single(index.Projects, project => project.RelativePath == "Sample.csproj");
        Assert.Contains("net10.0", application.TargetFrameworks);
        Assert.Contains(application.PackageReferences, package => package.Name == "Example.Package" && package.Version == "1.2.3");
        var tests = Assert.Single(index.Projects, project => project.RelativePath == "tests/Sample.Tests.csproj");
        Assert.Contains("Sample.csproj", tests.ProjectReferences);
        Assert.Contains("Roslyn indexed", index.SemanticSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildIndex_SkipsFilesLargerThanConfiguredSourceLimit()
    {
        var oversized = Path.Combine(_root, "src", "Oversized.cs");
        await File.WriteAllTextAsync(oversized, new string('x', 256));
        var sut = new ProjectIndexer(new AgentOptions { MaxIndexFileBytes = 128 });

        var index = await sut.BuildIndexAsync(_root, CancellationToken.None);

        Assert.DoesNotContain(index.Files, item => item.RelativePath == "src/Oversized.cs");
    }

    [Fact]
    public async Task BuildIndex_SkipsSymbolicLinkTargetsOutsideProject()
    {
        var outside = Path.Combine(Path.GetTempPath(), "coding-agent-index-outside", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var secret = Path.Combine(outside, "Secret.cs");
        await File.WriteAllTextAsync(secret, "// external secret");
        var link = Path.Combine(_root, "src", "LinkedSecret.cs");
        try
        {
            try { File.CreateSymbolicLink(link, secret); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return;
            }

            var sut = new ProjectIndexer(new AgentOptions());
            var index = await sut.BuildIndexAsync(_root, CancellationToken.None);

            Assert.DoesNotContain(index.Files, item => item.RelativePath == "src/LinkedSecret.cs");
        }
        finally
        {
            if (File.Exists(link)) File.Delete(link);
            Directory.Delete(outside, true);
        }
    }
    [Fact]
    public async Task BuildIndex_DoesNotExposeSensitiveFileNamesOrContent()
    {
        Directory.CreateDirectory(Path.Combine(_root, "secrets"));
        await File.WriteAllTextAsync(Path.Combine(_root, "credentials.json"), "{\"token\":\"credential-value\"}");
        await File.WriteAllTextAsync(Path.Combine(_root, "cloud-service-account.json"), "{\"private_key\":\"cloud-secret\"}");
        await File.WriteAllTextAsync(Path.Combine(_root, "secrets", "Hidden.cs"), "class HiddenSecret { }");

        var sut = new ProjectIndexer(new AgentOptions());
        var index = await sut.BuildIndexAsync(_root, CancellationToken.None);
        var serializedPaths = string.Join("\n", index.Files.Select(file => file.RelativePath));
        var serializedContent = string.Join("\n", index.Files.Select(file => file.Content));

        Assert.DoesNotContain("credential", serializedPaths, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("service-account", serializedPaths, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secrets", serializedPaths, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("credential-value", serializedContent, StringComparison.Ordinal);
        Assert.DoesNotContain("cloud-secret", serializedContent, StringComparison.Ordinal);
        Assert.DoesNotContain("HiddenSecret", serializedContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildIndex_SkipsDirectoryJunctionTargets()
    {
        var outside = Path.Combine(Path.GetTempPath(), "coding-agent-index-junction", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "ExternalSecret.cs"), "class ExternalSecret { }");
        var link = Path.Combine(_root, "linked-directory");
        if (!FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(link, outside))
        {
            Directory.Delete(outside, true);
            return;
        }

        try
        {
            var index = await new ProjectIndexer(new AgentOptions()).BuildIndexAsync(_root, CancellationToken.None);
            Assert.DoesNotContain(index.Files, file => file.RelativePath.Contains("linked-directory", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(index.Files, file => file.Content.Contains("ExternalSecret", StringComparison.Ordinal));
        }
        finally
        {
            FileSecurityTestHelpers.DeleteDirectoryLinkIfPresent(link);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public async Task BuildIndex_RejectsProjectTreeEntryBudgetPlusOneWithoutLeakingRoot()
    {
        var sut = new ProjectIndexer(new AgentOptions { MaxProjectTreeEntries = 1 });

        var error = await Assert.ThrowsAsync<IOException>(() =>
            sut.BuildIndexAsync(_root, CancellationToken.None));

        Assert.Equal(SafeFileTree.EntryLimitExceededMessage, error.Message);
        Assert.DoesNotContain(_root, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BuildIndex_MissingRootFailsClosed()
    {
        var missing = Path.Combine(_root, "missing-root");
        await Assert.ThrowsAnyAsync<IOException>(() =>
            new ProjectIndexer(new AgentOptions()).BuildIndexAsync(missing, CancellationToken.None));
    }
    [Theory]
    [MemberData(nameof(FileToolSecurityTests.PuttyPrivateKeyInputs), MemberType = typeof(FileToolSecurityTests))]
    public async Task PuttyPrivateKey_IndexRedactsBeforePreviewAndSemanticAnalysis(string version, string encryption, int codec)
    {
        const string relative = "src/Disguised.cs";
        const string canary = "OwnedSyntheticPuttyCanary607";
        var path = Path.Combine(_root, relative);
        await File.WriteAllTextAsync(path, FileToolSecurityTests.PuttyTestContent(version, encryption, codec),
            FileToolSecurityTests.PuttyTestEncoding(codec));
        var before = await File.ReadAllBytesAsync(path);
        var sut = new ProjectIndexer(new AgentOptions { MaxIndexedFileCharacters = 128 });

        var index = await sut.BuildIndexAsync(_root, CancellationToken.None);

        var file = Assert.Single(index.Files, item => item.RelativePath == relative);
        Assert.True(file.IsSensitive);
        Assert.False(file.IsContentTruncated);
        Assert.Equal("[SENSITIVE CONTENT REDACTED FROM LLM CONTEXT]", file.Content);
        Assert.DoesNotContain(index.Symbols, item => item.RelativePath == relative);
        Assert.DoesNotContain(index.SymbolReferences, item => item.RelativePath == relative);
        Assert.Empty(await sut.SearchAsync(index, canary, 10, CancellationToken.None));
        Assert.DoesNotContain(canary, System.Text.Json.JsonSerializer.Serialize(index), StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("identity.ppk")]
    [InlineData("README.PPK")]
    public async Task PuttyPrivateKey_IndexOmitsOpaqueKeyPathsIncludingReadmeShortcut(string relative)
    {
        var path = Path.Combine(_root, relative);
        await File.WriteAllTextAsync(path, "OwnedOpaquePutty607");
        var index = await new ProjectIndexer(new AgentOptions()).BuildIndexAsync(_root, CancellationToken.None);
        Assert.DoesNotContain(index.Files, item => item.RelativePath == relative);
        Assert.Equal("OwnedOpaquePutty607", await File.ReadAllTextAsync(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}


