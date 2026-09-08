using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerRunAttemptOutputContractTests
{
    [Theory]
    [InlineData("BeginRunAttemptFinalizationAsync")]
    [InlineData("TransitionRunAttemptAsync")]
    [InlineData("AuthorizeDispatchAsync")]
    public void Source_TriggerCompatibleCaptureIsTypedAndPreservesResultOrder(string method)
    {
        var sql = Normalize(GetSql(method));
        var scalar = method == "AuthorizeDispatchAsync";
        var table = scalar ? "@AuthorizedDispatchOutput" : "@RunAttemptOutput";
        var columns = scalar ? "AuthorizedLlmDispatches" :
            "RunAttemptId, JobId, AttemptNo, RunId, Status, FinalizationTargetStatus";
        var types = scalar ? "AuthorizedLlmDispatches int NOT NULL" :
            "RunAttemptId uniqueidentifier NOT NULL, JobId uniqueidentifier NOT NULL, " +
            "AttemptNo int NOT NULL, RunId uniqueidentifier NOT NULL, Status tinyint NOT NULL, " +
            "FinalizationTargetStatus tinyint NULL";

        Assert.Contains($"DECLARE {table} TABLE ( {types} );", sql, StringComparison.Ordinal);
        Assert.Contains($"INTO {table} ({columns})", sql, StringComparison.Ordinal);
        Assert.EndsWith($"SELECT {columns} FROM {table};", sql, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(sql, @"\bOUTPUT\b", RegexOptions.IgnoreCase).Cast<Match>());
        Assert.DoesNotContain("DISABLE TRIGGER", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DROP TRIGGER", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"INSERT {table}", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"INSERT INTO {table}", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("BeginRunAttemptFinalizationAsync", "6e29b6475b3db63baf735ed4b095bf78471b0885557e073d7b21b865fe071e4a")]
    [InlineData("TransitionRunAttemptAsync", "d8e23f49354a40d99c716d91ae19e985014d029eaa8be61c03614003746a7208")]
    [InlineData("AuthorizeDispatchAsync", "87e17037b8c3ccbef16788f8bbed9e2ffc6b4abcd122a0c2a51708b9deec4834")]
    public void Source_UpdatePreservesReviewedAssignmentsLocksPredicatesAndOutputColumns(string method, string expected)
    {
        var sql = GetSql(method);
        var start = sql.IndexOf("UPDATE ", StringComparison.Ordinal);
        var end = sql.IndexOf(';', start);
        Assert.True(start >= 0 && end > start);
        var update = sql[start..(end + 1)];
        // Only the reviewed capture destination may change, not fences, budget arithmetic,
        // returned values, or any existing SQL expression inside the UPDATE statement.
        update = Regex.Replace(update,
            @"\s+INTO @(?:RunAttemptOutput|AuthorizedDispatchOutput)\s*\([^)]*\)",
            string.Empty, RegexOptions.IgnoreCase);
        Assert.Equal(expected, Digest(update));
    }

    [Fact]
    public void Source_DeadlineTriggerRemainsExactlyReviewedAndEnabledForUpdate()
    {
        var schema = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("docs", "sql-server-schema.sql"));
        var trigger = Regex.Match(schema,
            @"CREATE OR ALTER TRIGGER agent\.TR_AgentRunAttempts_EnforceLlmDispatchDeadline.*?\nGO",
            RegexOptions.Singleline).Value;
        Assert.NotEmpty(trigger);
        Assert.Contains("AFTER UPDATE", trigger, StringComparison.Ordinal);
        Assert.Contains("THROW 51045", trigger, StringComparison.Ordinal);
        Assert.Equal("297e332409421764b8f433554ab3d9b676c7a065ef22390a904ea80b8df46fb9", Digest(trigger));
    }

    [Fact]
    public void Source_AllReturningRunAttemptUpdatesInTheseStoresAreCovered()
    {
        var count = 0;
        foreach (var file in new[] { "SqlServerActionJournalRepository.cs", "SqlServerLlmOperationStore.cs" })
        {
            var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "Journal", file));
            foreach (Match match in Regex.Matches(source, "\\w+\\.CommandText = \"\"\"(.*?)\"\"\";", RegexOptions.Singleline))
            {
                var sql = match.Groups[1].Value;
                if (!Regex.IsMatch(sql, @"\bOUTPUT\b", RegexOptions.IgnoreCase)) continue;
                if (Regex.IsMatch(sql, @"\bUPDATE\s+agent\.AgentRunAttempts\b", RegexOptions.IgnoreCase) ||
                    Regex.IsMatch(sql, @"\bUPDATE\s+r\s+WITH\b", RegexOptions.IgnoreCase) &&
                    sql.Contains("FROM agent.AgentRunAttempts AS r", StringComparison.Ordinal)) count++;
            }
        }
        Assert.Equal(3, count);
    }

    internal static string GetSql(string method)
    {
        var scalar = method == "AuthorizeDispatchAsync";
        var file = scalar ? "SqlServerLlmOperationStore.cs" : "SqlServerActionJournalRepository.cs";
        var variable = scalar ? "incrementBudget" : "update";
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "Journal", file));
        var start = source.IndexOf($" {method}(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("\n    public ", start + 1, StringComparison.Ordinal);
        var body = source[start..(end < 0 ? source.Length : end)];
        var matches = Regex.Matches(body, $"\\b{variable}\\.CommandText = \"\"\"(.*?)\"\"\";", RegexOptions.Singleline);
        return Assert.Single(matches.Cast<Match>()).Groups[1].Value;
    }

    private static string Normalize(string value) => Regex.Replace(value.Trim(), @"\s+", " ");
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(value))));
}
