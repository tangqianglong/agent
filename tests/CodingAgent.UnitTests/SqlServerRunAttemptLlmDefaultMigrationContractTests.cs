using System.Text.RegularExpressions;

namespace CodingAgent.UnitTests;

public sealed class SqlServerRunAttemptLlmDefaultMigrationContractTests
{
    [Fact]
    public void DynamicDefaultDdl_ExecutesPrecomputedUnicodeSqlWithBothQuotedIdentifiers()
    {
        var migration = ReadMigration();

        // EXEC(string) accepts strings/variables, not QUOTENAME function expressions.
        Assert.Contains("DECLARE @RunAttemptDefaultSql nvarchar(max);", migration, StringComparison.Ordinal);
        Assert.Matches(
            @"(?s)BEGIN\s+SET @RunAttemptDefaultSql = N'ALTER TABLE agent\.AgentRunAttempts ADD CONSTRAINT ' \+ QUOTENAME\(@RunAttemptDefaultName\) \+\s+N' DEFAULT \(0\) FOR ' \+ QUOTENAME\(@RunAttemptDefaultColumn\) \+ N';';\s+EXEC\(@RunAttemptDefaultSql\);\s+END;",
            migration);
        Assert.DoesNotContain("EXEC(N'ALTER TABLE", migration, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DefaultRepair_RetainsReviewedMappingsExistenceGuardAndLocalCursor()
    {
        var migration = ReadMigration();
        string[] expectedColumns =
        [
            "MaxLlmDispatches", "AuthorizedLlmDispatches", "LlmTokenAccountingVersion",
            "MaxLlmInputTokens", "MaxLlmOutputTokens", "MaxLlmTotalTokens",
            "ReservedLlmInputTokens", "ReservedLlmOutputTokens", "ReservedLlmTotalTokens",
            "ConsumedLlmInputTokens", "ConsumedLlmOutputTokens", "ConsumedLlmTotalTokens"
        ];
        var mappings = Regex.Matches(migration, @"\(N'(DF_AgentRunAttempts_[^']+)', N'([^']+)'\)")
            .Select(match => (Constraint: match.Groups[1].Value, Column: match.Groups[2].Value))
            .ToArray();

        Assert.Equal(expectedColumns.Select(column => ($"DF_AgentRunAttempts_{column}", column)), mappings);
        Assert.Contains("CURSOR LOCAL FAST_FORWARD", migration, StringComparison.Ordinal);
        Assert.Matches(
            @"(?s)IF NOT EXISTS\s*\(\s*SELECT 1 FROM sys\.default_constraints AS dc\s+INNER JOIN sys\.columns AS c\s+ON c\.object_id = dc\.parent_object_id AND c\.column_id = dc\.parent_column_id\s+WHERE dc\.parent_object_id = OBJECT_ID\(N'agent\.AgentRunAttempts'\)\s+AND dc\.name = @RunAttemptDefaultName\s+AND c\.name = @RunAttemptDefaultColumn\s*\)",
            migration);
        Assert.Contains("CLOSE RunAttemptLlmDefaultCursor;", migration, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP CONSTRAINT", migration, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TRY", migration, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CATCH", migration, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadMigration()
    {
        var script = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("docs", "sql-server-schema.sql"));
        var start = script.IndexOf("DECLARE @AgentRunAttemptLlmDefaults TABLE", StringComparison.Ordinal);
        const string endMarker = "DEALLOCATE RunAttemptLlmDefaultCursor;";
        var end = script.IndexOf(endMarker, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        return script[start..(end + endMarker.Length)];
    }
}
