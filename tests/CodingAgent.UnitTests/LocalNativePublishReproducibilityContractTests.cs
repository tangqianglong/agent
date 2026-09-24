using System.Xml.Linq;

namespace CodingAgent.UnitTests;

public sealed class LocalNativePublishReproducibilityContractTests
{
    [Fact]
    public void ApiProject_DisablesTimestampBearingSdkCompressionAndRetainsConsoleSources()
    {
        var repositoryRoot = RepositoryTestPaths.FindRepositoryRoot();
        var projectPath = Path.Combine(repositoryRoot, "src", "CodingAgent.Api", "CodingAgent.Api.csproj");
        var project = XDocument.Load(projectPath, LoadOptions.PreserveWhitespace);

        var compression = Assert.Single(
            project.Descendants(),
            element => element.Name.LocalName == "CompressionEnabled");
        Assert.Equal("false", compression.Value);

        var developmentSettings = Assert.Single(
            project.Descendants(),
            element => element.Name.LocalName == "Content" &&
                       string.Equals(
                           (string?)element.Attribute("Update"),
                           "appsettings.Development.json",
                           StringComparison.Ordinal));
        Assert.Equal("Never", (string?)developmentSettings.Attribute("CopyToPublishDirectory"));

        var program = File.ReadAllText(Path.Combine(repositoryRoot, "src", "CodingAgent.Api", "Program.cs"));
        Assert.Contains("app.UseDefaultFiles();", program, StringComparison.Ordinal);
        Assert.Contains("app.UseStaticFiles();", program, StringComparison.Ordinal);
        Assert.Contains("app.MapFallbackToFile(\"index.html\");", program, StringComparison.Ordinal);
        Assert.DoesNotContain("MapStaticAssets(", program, StringComparison.Ordinal);

        var webRoot = Path.Combine(repositoryRoot, "src", "CodingAgent.Api", "wwwroot");
        foreach (var asset in new[] { "index.html", "app.js", "styles.css", "sse-event-contract.js" })
        {
            var path = Path.Combine(webRoot, asset);
            Assert.True(File.Exists(path), $"Required console asset is missing: {asset}");
            Assert.True(new FileInfo(path).Length > 0, $"Required console asset is empty: {asset}");
        }
    }
}
