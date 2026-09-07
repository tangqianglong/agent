using System.Xml.Linq;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class ProjectXmlWhitespaceCompatibilityTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData(" xml:space='default'", false)]
    [InlineData(" xml:space='preserve'", true)]
    public async Task SafeReaderPreservesLegacyVersionWhitespaceSemantics(string spaceAttribute, bool preserve)
    {
        const string whitespace = " \t\n ";
        var xml = "<Project><ItemGroup><PackageReference Include='Example.Library'><Version" +
                  spaceAttribute + ">" + whitespace + "</Version></PackageReference></ItemGroup></Project>";
        // The old parser is a compatibility oracle only for these fixed, DTD-free literals.
        var legacy = XDocument.Parse(xml, LoadOptions.None).Descendants("Version").Single().Value;
        Assert.Equal(preserve ? whitespace : string.Empty, legacy);
        var index = new ProjectIndex
        {
            ProjectPath = Path.GetTempPath(),
            Files = [new ProjectFileEntry { RelativePath = "Source.csproj", Extension = ".csproj", Content = xml }]
        };

        await new RoslynProjectAnalyzer(new AgentOptions()).EnrichAsync(index, CancellationToken.None);

        var package = Assert.Single(Assert.Single(index.Projects).PackageReferences);
        Assert.Equal("Example.Library", package.Name);
        Assert.Empty(index.Diagnostics);
        Assert.Equal(legacy, package.Version);
    }
}
