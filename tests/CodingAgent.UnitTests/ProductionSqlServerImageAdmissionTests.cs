using System.Text.RegularExpressions;

namespace CodingAgent.UnitTests;

public sealed class ProductionSqlServerImageAdmissionTests
{
    internal const string ApprovedImage =
        "mcr.microsoft.com/mssql/server:2022-CU26-ubuntu-22.04@" +
        "sha256:ba4c8329f48fb8f02e1416be6a930ebfd71268caee78aa985f3af4315e457c89";

    [Theory]
    [InlineData(".github/workflows/production-ci.yml", true)]
    [InlineData(".github/workflows/release-image.yml", true)]
    [InlineData("deploy/kubernetes/sql-migration-job.yaml", false)]
    [InlineData("deploy/kubernetes/operations/submission-admission-control-job.yaml", false)]
    public void SqlServerDeclaration_UsesReviewedDeployAndCiIdentity(string relativePath, bool workflow)
    {
        var root = RepositoryTestPaths.FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, relativePath));
        var sqlImages = Regex.Matches(
            source,
            @"(?m)^[ \t]*image:[ \t]*(mcr\.microsoft\.com/mssql/server[^\s#]*)[ \t]*$",
            RegexOptions.CultureInvariant);
        Assert.Equal(ApprovedImage, Assert.Single(sqlImages.Cast<Match>()).Groups[1].Value);

        if (!workflow) return;

        // The reviewed declaration must be the actual SQL service, not a comment or a run step.
        var services = Assert.Single(Regex.Matches(
            source,
            @"(?ms)^    services:\n(?<services>.*?)(?=^    steps:\n)",
            RegexOptions.CultureInvariant).Cast<Match>()).Groups["services"].Value;
        var sql = Assert.Single(Regex.Matches(
            services,
            @"(?ms)^      sqlserver:\n(?<sql>.*?)(?=^      [a-zA-Z0-9_-]+:|\z)",
            RegexOptions.CultureInvariant).Cast<Match>()).Groups["sql"].Value;
        Assert.Contains($"        image: {ApprovedImage}\n", sql, StringComparison.Ordinal);
        Assert.Contains("          ACCEPT_EULA: \"Y\"\n", sql, StringComparison.Ordinal);
        Assert.Contains("          MSSQL_PID: Developer\n", sql, StringComparison.Ordinal);
        Assert.Contains("          - 1433:1433\n", sql, StringComparison.Ordinal);
    }
}
