using System.Xml.Linq;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class ProjectReferenceSeparatorTests : IDisposable
{
    private const string Consumer = "src/tests/Consumer.csproj";
    private readonly string _root = CreateRoot();

    [Theory]
    [InlineData(@"..\Library.csproj", "src/Library.csproj")]
    [InlineData("../Library.csproj", "src/Library.csproj")]
    [InlineData(@"..\.\Library.csproj", "src/Library.csproj")]
    [InlineData(@"..\lib/../Library.csproj", "src/Library.csproj")]
    [InlineData(@"../lib\..\Library.csproj", "src/Library.csproj")]
    [InlineData("./../Library.csproj", "src/Library.csproj")]
    [InlineData(@"..\..\Library.csproj", "Library.csproj")]
    [InlineData(@".\Nested\Child.csproj", "src/tests/Nested/Child.csproj")]
    [InlineData(@"..\My Library\项目.csproj", "src/My Library/项目.csproj")]
    public async Task PublicIndexResolvesIncludeSeparatorsBeforeDotSegments(string include, string expected)
    {
        var project = Path.Combine(_root, Consumer.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        var xml = ProjectXml(include);
        await File.WriteAllTextAsync(project, xml);
        var index = await new ProjectIndexer(new AgentOptions()).BuildIndexAsync(_root, CancellationToken.None);

        Assert.Equal(_root, index.ProjectPath);
        var descriptor = Assert.Single(index.Projects);
        Assert.Equal(Consumer, descriptor.RelativePath);
        Assert.Equal(expected, Assert.Single(descriptor.ProjectReferences));
        Assert.Equal(xml, await File.ReadAllTextAsync(project));
        Assert.Empty(index.Diagnostics);
        // References are graph metadata, not permission to open or evaluate another project.
        Assert.False(File.Exists(Path.Combine(_root, expected.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Single(index.Files);
    }

    [Fact]
    public async Task EquivalentMixedSeparatorReferencesDeduplicateAfterNormalization()
    {
        var index = CachedProject(ProjectXml(@"..\Library.csproj", "../Library.csproj", @"..\lib/../Library.csproj"));
        await new RoslynProjectAnalyzer(new AgentOptions()).EnrichAsync(index, CancellationToken.None);
        Assert.Equal("src/Library.csproj", Assert.Single(Assert.Single(index.Projects).ProjectReferences));
    }

    [Fact]
    public async Task GraphUsesCachedXmlWithoutOpeningReferencesOrEvaluatingBuildInstructions()
    {
        var document = XDocument.Parse(ProjectXml(@"..\Library.csproj", "$(OtherRoot)/Thing.csproj"));
        document.Root!.Add(
            new XElement("PropertyGroup", new XElement("OtherRoot", "ShouldNotExpand")),
            new XElement("Import", new XAttribute("Project", "missing-import.targets")),
            new XElement("Target", new XAttribute("Name", "Build"),
                new XElement("Error", new XAttribute("Text", "OwnedSynthetic475MustNotExecute"))));
        var index = CachedProject(document.ToString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
        await new RoslynProjectAnalyzer(new AgentOptions()).EnrichAsync(index, CancellationToken.None);

        Assert.Equal(_root, index.ProjectPath);
        Assert.Equal(["src/Library.csproj", "src/tests/$(OtherRoot)/Thing.csproj"], Assert.Single(index.Projects).ProjectReferences);
        Assert.Empty(index.Diagnostics);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public void IncludeSeparatorsAreNormalizedBeforeNativeResolutionWithoutRewritingPhysicalRoot()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Infrastructure", "Projects", "RoslynProjectAnalyzer.cs"));
        var start = source.IndexOf("private static string NormalizeProjectReference(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("private static void AddDiagnostic(", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var method = source[start..end];
        const string conversion = "var includePath = include.Replace('\\\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);";
        Assert.Contains(conversion, method, StringComparison.Ordinal);
        var convert = method.IndexOf(conversion, StringComparison.Ordinal);
        var resolve = method.IndexOf("Path.GetFullPath(Path.Combine(projectDirectory, includePath))", StringComparison.Ordinal);
        Assert.True(resolve > convert);
        Assert.Contains("Path.Combine(root, projectRelativePath)", method, StringComparison.Ordinal);
        Assert.Contains("Path.GetRelativePath(root, fullPath)", method, StringComparison.Ordinal);
        Assert.DoesNotContain("root.Replace", method, StringComparison.Ordinal);
        Assert.DoesNotContain("File.", method, StringComparison.Ordinal);
        Assert.DoesNotContain("Directory.", method, StringComparison.Ordinal);
        Assert.DoesNotContain("catch", method, StringComparison.Ordinal);
    }

    private ProjectIndex CachedProject(string xml) => new()
    {
        ProjectPath = _root,
        Files = [new ProjectFileEntry { RelativePath = Consumer, Extension = ".csproj", Content = xml }]
    };

    private static string ProjectXml(params string[] includes) => new XDocument(
        new XElement("Project", new XElement("ItemGroup", includes.Select(include =>
            new XElement("ProjectReference", new XAttribute("Include", include)))))).ToString();

    private static string CreateRoot()
    {
        // A backslash is legal in a Unix physical directory name; do not normalize the root.
        var suffix = OperatingSystem.IsWindows() ? "physical-root" : @"physical\root";
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-project-ref-475-" + Guid.NewGuid().ToString("N") + suffix));
        Directory.CreateDirectory(root);
        return root;
    }

    public void Dispose()
    {
        var root = Path.GetFullPath(_root);
        Assert.True(SafePathGuard.IsContained(root, Path.GetFullPath(Path.GetTempPath())));
        Assert.StartsWith("coding-agent-project-ref-475-", Path.GetFileName(root), StringComparison.Ordinal);
        Assert.Equal((FileAttributes)0, File.GetAttributes(root) & FileAttributes.ReparsePoint);
        Directory.Delete(root, recursive: true);
    }
}
