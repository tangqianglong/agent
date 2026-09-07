using System.Xml.Linq;

namespace CodingAgent.UnitTests;

public sealed class ProductionRuntimeStateExclusionContractTests
{
    private const string RuntimeGlob = @"App_Data\**\*";

    [Fact]
    public void RuntimeState_IsExcludedFromRepositoryBuildPublishAndContainerInputs()
    {
        var repositoryRoot = RepositoryTestPaths.FindRepositoryRoot();
        var gitRules = ReadRules(Path.Combine(repositoryRoot, ".gitignore"));
        var dockerRules = ReadRules(Path.Combine(repositoryRoot, ".dockerignore"));

        Assert.Equal("**/App_Data/", gitRules[^1]);
        Assert.Single(gitRules, rule => rule.Contains("App_Data", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["**/App_Data", "**/App_Data/**"], dockerRules[^2..]);
        Assert.Equal(
            2,
            dockerRules.Count(rule => rule.Contains("App_Data", StringComparison.OrdinalIgnoreCase)));

        var projectPath = Path.Combine(repositoryRoot, "src", "CodingAgent.Api", "CodingAgent.Api.csproj");
        var document = XDocument.Load(projectPath, LoadOptions.PreserveWhitespace);
        var runtimeItems = document
            .Descendants()
            .Where(element => element.Attributes().Any(attribute =>
                attribute.Value.Contains("App_Data", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        Assert.Equal(2, runtimeItems.Length);
        foreach (var itemName in new[] { "Content", "None" })
        {
            var item = Assert.Single(runtimeItems, element => element.Name.LocalName == itemName);
            Assert.Equal(RuntimeGlob, (string?)item.Attribute("Update"));
            Assert.Equal("Never", (string?)item.Attribute("CopyToOutputDirectory"));
            Assert.Equal("Never", (string?)item.Attribute("CopyToPublishDirectory"));
        }

        var runtimeRoot = Path.Combine(repositoryRoot, "src", "CodingAgent.Api", "App_Data");
        AssertRuntimeDirectoryContainsNoPayloadsOrLinks(runtimeRoot);
    }

    [Fact]
    public void RuntimeStateValidator_IsFailClosedWiredAndMutationTested()
    {
        var validator = ReadRepositoryFile("tools", "ci", "validate_runtime_state_exclusion.py");
        var lint = ReadRepositoryFile("tools", "ci", "lint_github_actions.sh");
        var mutations = ReadRepositoryFile("tools", "ci", "tests", "test_runtime_state_exclusion.py");

        Assert.Contains("GITIGNORE_RULE = \"**/App_Data/\"", validator, StringComparison.Ordinal);
        Assert.Contains("DOCKERIGNORE_RULES = (\"**/App_Data\", \"**/App_Data/**\")", validator, StringComparison.Ordinal);
        Assert.Contains("MSBUILD_RUNTIME_GLOB = r\"App_Data\\**\\*\"", validator, StringComparison.Ordinal);
        Assert.Contains("source runtime payloads are forbidden", validator, StringComparison.Ordinal);
        Assert.Contains("runtime_state_exclusion_validator=", lint, StringComparison.Ordinal);
        Assert.Contains("\"${python_binary}\" \"${runtime_state_exclusion_validator}\"", lint, StringComparison.Ordinal);
        Assert.Contains("runtime-state exclusion contract rejected the repository", lint, StringComparison.Ordinal);

        foreach (var mutation in new[]
                 {
                     "test_rejects_job_only_gitignore_scope",
                     "test_rejects_gitignore_rule_followed_by_negation",
                     "test_rejects_missing_recursive_dockerignore_rule",
                     "test_rejects_dockerignore_rule_followed_by_negation",
                     "test_rejects_missing_output_exclusion",
                     "test_rejects_missing_publish_exclusion",
                     "test_rejects_remove_instead_of_update",
                     "test_rejects_duplicate_msbuild_runtime_item",
                     "test_rejects_source_runtime_payload",
                     "test_rejects_runtime_state_symlink",
                     "test_rejects_crlf_contract_input"
                 })
        {
            Assert.Contains(mutation, mutations, StringComparison.Ordinal);
        }
    }

    private static string[] ReadRules(string path) =>
        File.ReadAllLines(path)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToArray();

    private static void AssertRuntimeDirectoryContainsNoPayloadsOrLinks(string runtimeRoot)
    {
        if (!Directory.Exists(runtimeRoot))
        {
            return;
        }

        var pending = new Stack<string>();
        pending.Push(runtimeRoot);
        while (pending.TryPop(out var current))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attributes = File.GetAttributes(entry);
                Assert.False(
                    attributes.HasFlag(FileAttributes.ReparsePoint),
                    $"Runtime-state source entry must not be a link or junction: {entry}");
                Assert.True(
                    attributes.HasFlag(FileAttributes.Directory),
                    $"Runtime-state source payload is forbidden: {entry}");
                pending.Push(entry);
            }
        }
    }

    private static string ReadRepositoryFile(params string[] pathSegments) =>
        File.ReadAllText(Path.Combine([RepositoryTestPaths.FindRepositoryRoot(), .. pathSegments]));

}
