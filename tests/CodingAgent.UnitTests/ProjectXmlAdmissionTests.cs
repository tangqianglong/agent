using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class ProjectXmlAdmissionTests : IDisposable
{
    private const string Canary = "OwnedSynthetic503";
    private const string Denial = "Project XML was rejected by the safe dependency parser.";
    private readonly string _root = Path.GetFullPath(Path.Combine(
        Path.GetTempPath(), "coding-agent-project-xml-503-" + Guid.NewGuid().ToString("N")));

    public static IEnumerable<object[]> DtdInputs()
    {
        var inputs = new[]
        {
            "<!DOCTYPE Project []><Project />",
            "<!DOCTYPE Project [<!ENTITY owned 'net503'>]><Project><PropertyGroup><TargetFramework>&owned;</TargetFramework></PropertyGroup></Project>",
            "<!DOCTYPE Project [<!ENTITY a '" + Canary + "'><!ENTITY b '&a;&a;&a;&a;'><!ENTITY c '&b;&b;&b;&b;'>]><Project><ItemGroup><PackageReference Include='&c;' Version='1.0' /></ItemGroup></Project>",
            "<!DOCTYPE Project [<!ATTLIST PackageReference Include CDATA '" + Canary + "'>]><Project><ItemGroup><PackageReference Version='1.0' /></ItemGroup></Project>"
        };
        foreach (var xml in inputs)
            foreach (var utf16 in new[] { false, true })
                foreach (var extension in new[] { ".csproj", ".CSPROJ" })
                    yield return [xml, utf16, extension];
    }

    [Theory]
    [MemberData(nameof(DtdInputs))]
    public async Task PublicIndexRejectsDtdDerivedDescriptors(string xml, bool utf16, string extension)
    {
        var path = "Source" + extension;
        var original = await WriteAsync(path, xml, utf16);
        var index = await new ProjectIndexer(new AgentOptions()).BuildIndexAsync(_root, CancellationToken.None);

        Assert.Empty(index.Projects);
        AssertRejected(index, path);
        Assert.False(Assert.Single(index.Files).IsSensitive);
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(_root, path)));
    }

    public static IEnumerable<object[]> MalformedInputs()
    {
        foreach (var xml in new[]
        {
            "<Project><" + Canary + "></Wrong></Project>",
            "<Project>&" + Canary + ";</Project>",
            "<Project " + Canary + "='a' " + Canary + "='b' />"
        })
            foreach (var utf16 in new[] { false, true })
                yield return [xml, utf16];
    }

    [Theory]
    [MemberData(nameof(MalformedInputs))]
    public async Task PublicIndexDoesNotReflectMalformedXmlInDiagnostic(string xml, bool utf16)
    {
        var original = await WriteAsync("Source.csproj", xml, utf16);
        var index = await new ProjectIndexer(new AgentOptions()).BuildIndexAsync(_root, CancellationToken.None);

        Assert.Empty(index.Projects);
        var diagnostic = Assert.Single(index.Diagnostics);
        Assert.DoesNotContain(Canary, diagnostic.Message, StringComparison.Ordinal);
        AssertRejected(index, "Source.csproj");
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(_root, "Source.csproj")));
    }

    public static IEnumerable<object[]> OrdinaryInputs()
    {
        const string body = "<PropertyGroup><TargetFrameworks>net10.0;net9.0</TargetFrameworks></PropertyGroup><ItemGroup><PackageReference Include='Example&amp;Library' Version='1.0' /><ProjectReference Include='Library.csproj' /></ItemGroup>";
        foreach (var xml in new[]
        {
            "<Project>" + body + "</Project>",
            "<?xml version='1.0'?><Project>" + body + "</Project>",
            "<Project xmlns='http://schemas.microsoft.com/developer/msbuild/2003'>" + body + "</Project>",
            "<Project><!-- <!DOCTYPE Project []> -->" + body + "</Project>",
            "<Project><PropertyGroup><Description><![CDATA[<!DOCTYPE Project []>]]></Description></PropertyGroup>" + body + "</Project>"
        })
            foreach (var utf16 in new[] { false, true })
                yield return [xml, utf16];
    }

    [Theory]
    [MemberData(nameof(OrdinaryInputs))]
    public async Task OrdinaryXmlRetainsDependencySemantics(string xml, bool utf16)
    {
        var original = await WriteAsync("Source.csproj", xml, utf16);
        var index = await new ProjectIndexer(new AgentOptions()).BuildIndexAsync(_root, CancellationToken.None);
        var descriptor = Assert.Single(index.Projects);

        Assert.Equal("Source", descriptor.Name);
        Assert.Equal("Source.csproj", descriptor.RelativePath);
        Assert.Equal(["net10.0", "net9.0"], descriptor.TargetFrameworks);
        Assert.Equal(["Library.csproj"], descriptor.ProjectReferences);
        var package = Assert.Single(descriptor.PackageReferences);
        Assert.Equal("Example&Library", package.Name);
        Assert.Equal("1.0", package.Version);
        Assert.Empty(index.Diagnostics);
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(_root, "Source.csproj")));
    }

    [Theory]
    [InlineData("<!DOCTYPE Project []><Project />")]
    [InlineData("<Project><Broken></Project>")]
    public async Task RejectedProjectDoesNotSuppressIndependentSiblingGraphs(string rejected)
    {
        var index = new ProjectIndex
        {
            ProjectPath = _root,
            Files =
            [
                Entry("Before.csproj", "<Project />"),
                Entry("Denied.csproj", rejected),
                Entry("After.csproj", "<Project />")
            ]
        };

        await new RoslynProjectAnalyzer(new AgentOptions()).EnrichAsync(index, CancellationToken.None);

        Assert.Equal(["Before.csproj", "After.csproj"], index.Projects.Select(project => project.RelativePath));
        AssertRejected(index, "Denied.csproj");
    }

    private static ProjectFileEntry Entry(string path, string xml) => new()
    {
        RelativePath = path,
        Extension = ".csproj",
        Content = xml
    };

    private static void AssertRejected(ProjectIndex index, string path)
    {
        var diagnostic = Assert.Single(index.Diagnostics);
        Assert.Equal("INDEX002", diagnostic.Id);
        Assert.Equal("Warning", diagnostic.Severity);
        Assert.Equal(Denial, diagnostic.Message);
        Assert.Equal(path, diagnostic.RelativePath);
        Assert.Null(diagnostic.Line);
    }

    private async Task<byte[]> WriteAsync(string relativePath, string xml, bool utf16)
    {
        Directory.CreateDirectory(_root);
        var encoding = utf16 ? (Encoding)new UnicodeEncoding(false, true) : new UTF8Encoding(false);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(xml)).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(_root, relativePath), bytes);
        return bytes;
    }

    public void Dispose()
    {
        var expectedParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        var actualParent = Path.GetDirectoryName(Path.GetFullPath(_root));
        Assert.Equal(expectedParent, actualParent);
        Assert.StartsWith("coding-agent-project-xml-503-", Path.GetFileName(_root), StringComparison.Ordinal);
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
