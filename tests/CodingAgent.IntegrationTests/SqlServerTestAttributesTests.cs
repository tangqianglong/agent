using System.Text.RegularExpressions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerTestAttributesTests
{
    [Theory]
    [InlineData(null, null, true)]
    [InlineData("", "false", true)]
    [InlineData("   ", "no", true)]
    [InlineData(null, "1", false)]
    [InlineData(null, "true", false)]
    [InlineData(null, "YES", false)]
    [InlineData("Server=sql;Database=master", null, false)]
    public void SkipContract_IsExplicitAndRequiredModeFailsClosed(
        string? masterConnection,
        string? requireSqlTests,
        bool expectedSkip)
    {
        var reason = SqlServerTestEnvironment.GetSkipReason(masterConnection, requireSqlTests);

        Assert.Equal(expectedSkip, reason is not null);
        if (expectedSkip)
            Assert.Equal(SqlServerTestEnvironment.MissingConnectionReason, reason);
    }

    [Fact]
    public void SqlServerIntegrationTests_DoNotUseSilentUnavailableReturns()
    {
        var testDirectory = RepositoryTestPaths.GetRepositoryDirectory("tests", "CodingAgent.IntegrationTests");
        var offenders = Directory
            .EnumerateFiles(testDirectory, "SqlServer*Tests.cs", SearchOption.TopDirectoryOnly)
            .Where(path => Regex.IsMatch(
                File.ReadAllText(path),
                @"if\s*\(\s*!database\.IsAvailable\s*\)\s*return\s*;",
                RegexOptions.CultureInvariant))
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void SqlServerDatabaseTests_UseEnvironmentAwareFactAndTheoryAttributes()
    {
        var testDirectory = RepositoryTestPaths.GetRepositoryDirectory("tests", "CodingAgent.IntegrationTests");
        var offenders = new List<string>();
        var testAttributes = new HashSet<string>(StringComparer.Ordinal)
        {
            "[Fact]",
            "[Theory]",
            "[SqlServerConfiguredFact]",
            "[SqlServerConfiguredTheory]"
        };

        foreach (var path in Directory.EnumerateFiles(
                     testDirectory,
                     "SqlServer*Tests.cs",
                     SearchOption.TopDirectoryOnly))
        {
            var lines = File.ReadAllLines(path);
            for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
            {
                if (!string.Equals(
                        lines[lineIndex].Trim(),
                        "database.RequireAvailable();",
                        StringComparison.Ordinal))
                    continue;

                string? attribute = null;
                for (var candidateIndex = lineIndex - 1; candidateIndex >= 0; candidateIndex--)
                {
                    var candidate = lines[candidateIndex].Trim();
                    if (!testAttributes.Contains(candidate))
                        continue;

                    attribute = candidate;
                    break;
                }

                if (attribute is "[SqlServerConfiguredFact]" or "[SqlServerConfiguredTheory]")
                    continue;

                offenders.Add($"{Path.GetFileName(path)}:{lineIndex + 1}:{attribute ?? "missing"}");
            }
        }

        Assert.Empty(offenders.Order(StringComparer.Ordinal));
    }

}
