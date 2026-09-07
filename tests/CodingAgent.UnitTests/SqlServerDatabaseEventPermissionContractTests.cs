using System.Text.RegularExpressions;

namespace CodingAgent.UnitTests;

public sealed class SqlServerDatabaseEventPermissionContractTests
{
    [Fact]
    public void PermissionPreflights_RejectNullAndUnreviewedPlatformsBeforeMutationOrGrants()
    {
        var schema = ReadSchema();
        const string guard = """
            DECLARE @SchemaPermissionEngineEdition int = TRY_CONVERT(int, SERVERPROPERTY(N'EngineEdition'));
            IF @SchemaPermissionEngineEdition IS NULL OR @SchemaPermissionEngineEdition NOT IN (1, 2, 3, 4, 5, 8)
                THROW 51510, 'Unsupported SQL engine edition for the reviewed schema permission contract.', 1;
            """;
        var occurrences = Regex.Matches(schema, Regex.Escape(guard));
        Assert.Equal(2, occurrences.Count);
        Assert.True(occurrences[0].Index < schema.IndexOf("BEGIN TRANSACTION;", StringComparison.Ordinal));
        var permissionStart = schema.IndexOf("GRANT EXECUTE ON OBJECT::agent.RegisterRetainedGitReference", StringComparison.Ordinal);
        Assert.True(occurrences[1].Index < permissionStart);
        Assert.True(occurrences[1].Index > schema.LastIndexOf("\nGO\n", permissionStart, StringComparison.Ordinal));
    }

    [Fact]
    public void DatabaseEventDenials_UseOnlyReviewedCloudEnginesAndLiteralDatabaseDdl()
    {
        var schema = ReadSchema();
        const string expected = """
            IF @SchemaPermissionEngineEdition IN (5, 8)
            BEGIN
                EXEC(N'DENY ALTER ANY DATABASE EVENT SESSION TO coding_agent_commit_retention_operator;');
                EXEC(N'DENY ALTER ANY DATABASE EVENT SESSION TO coding_agent_commit_retention_auditor;');
                EXEC(N'DENY ALTER ANY DATABASE EVENT SESSION TO coding_agent_llm_token_ledger_auditor;');
            END;
            """;
        Assert.Contains(expected, schema, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(schema, "ALTER ANY DATABASE EVENT SESSION").Count);
        var permissionBatch = schema[schema.LastIndexOf("DECLARE @SchemaPermissionEngineEdition", StringComparison.Ordinal)..];
        Assert.DoesNotContain("fn_builtin_permissions", permissionBatch, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CATCH", permissionBatch, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ON SERVER", permissionBatch, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("USE master", permissionBatch, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("coding_agent_commit_retention_operator", false)]
    [InlineData("coding_agent_commit_retention_auditor", true)]
    [InlineData("coding_agent_llm_token_ledger_auditor", true)]
    public void OtherDatabaseDenials_RemainUnconditionalAndComplete(string role, bool auditor)
    {
        var schema = ReadSchema();
        var suffix = auditor ? ", DELETE, EXECUTE, INSERT, UPDATE" : "";
        var expected = $"""
            DENY ALTER ANY DATABASE AUDIT,
                ALTER ANY DATABASE SCOPED CONFIGURATION, ALTER ANY ROLE, ALTER ANY SCHEMA, ALTER ANY USER,
                CREATE PROCEDURE, CREATE ROLE, CREATE TABLE, CREATE USER{suffix}
                TO {role};
            """;
        Assert.Contains(expected, schema, StringComparison.Ordinal);
        Assert.True(schema.IndexOf(expected, StringComparison.Ordinal) <
            schema.IndexOf("IF @SchemaPermissionEngineEdition IN (5, 8)", StringComparison.Ordinal));
    }

    private static string ReadSchema() => File.ReadAllText(
        RepositoryTestPaths.GetRepositoryFile("docs", "sql-server-schema.sql"));
}
