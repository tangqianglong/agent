using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerUpgradeCheckBindingTests(SqlServerAgentJobStoreDatabase database)
{
    [Theory]
    [InlineData("CK_AgentJobs_ResourceOwner")]
    [InlineData("CK_AgentConversationEntries_ResourceOwner")]
    [InlineData("CK_AgentConversationEntries_IdempotencyPair")]
    [InlineData("CK_AgentConversationEntries_IdempotencyHashFormats")]
    public void SchemaScript_DefersExactReviewedCheckInstallationUntilAfterColumnAddition(string constraintName)
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()).ReplaceLineEndings("\n");
        var deferred = Regex.Matches(script, @"EXEC sys\.sp_executesql N'(?<sql>(?:[^']|'')*)';",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        var installation = Assert.Single(deferred.Cast<Match>(), match =>
            match.Groups["sql"].Value.Contains($"ADD CONSTRAINT {constraintName} CHECK", StringComparison.Ordinal));
        var decoded = installation.Groups["sql"].Value.Replace("''", "'", StringComparison.Ordinal);
        Assert.Equal(ExpectedInstallation(constraintName), decoded);

        // No statically bound duplicate may refer to columns added by the preceding dynamic migration.
        var outerBatch = script;
        foreach (var match in deferred.Cast<Match>().Reverse())
            outerBatch = outerBatch.Remove(match.Index, match.Length);
        Assert.DoesNotContain($"ADD CONSTRAINT {constraintName} CHECK", outerBatch, StringComparison.Ordinal);
        var table = constraintName.StartsWith("CK_AgentJobs_", StringComparison.Ordinal)
            ? "AgentJobs" : "AgentConversationEntries";
        var columns = constraintName.Contains("Idempotency", StringComparison.Ordinal)
            ? new[] { "IdempotencyKeySha256", "IdempotencyRequestSha256" }
            : new[] { "TenantIdSha256", "PrincipalIdSha256" };
        foreach (var column in columns)
        {
            var columnAddition = script.IndexOf($"EXEC(N'ALTER TABLE agent.{table} ADD {column}", StringComparison.Ordinal);
            Assert.InRange(columnAddition, 0, installation.Index - 1);
        }
    }

    [SqlServerConfiguredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaMigration_FreshAndOriginalLegacyTablesInstallTrustedChecksAndReapply(bool originalLegacyTables)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(originalLegacyTables ? """
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentJobs
            (
                JobId uniqueidentifier NOT NULL CONSTRAINT PK_AgentJobs PRIMARY KEY,
                Payload nvarchar(max) NOT NULL,
                UpdatedAt datetimeoffset(7) NOT NULL
            );
            CREATE TABLE agent.AgentConversationEntries
            (
                ConversationId uniqueidentifier NOT NULL,
                EntryId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT PK_AgentConversationEntries PRIMARY KEY CLUSTERED (ConversationId ASC, Sequence ASC)
            );
            CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_EntryId
                ON agent.AgentConversationEntries (ConversationId ASC, EntryId ASC);
            """ : string.Empty);

        // Exercise the whole deployment script twice, including its real upgrade path and transaction boundaries.
        await database.ApplySchemaAsync(connectionString);
        await AssertReviewedChecksAsync(connectionString);
        await database.ApplySchemaAsync(connectionString);
        await AssertReviewedChecksAsync(connectionString);
    }

    private static async Task AssertReviewedChecksAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT OBJECT_SCHEMA_NAME(parent_object_id), OBJECT_NAME(parent_object_id), name,
                   is_disabled, is_not_trusted, is_not_for_replication
            FROM sys.check_constraints
            WHERE name IN
            (
                N'CK_AgentJobs_ResourceOwner', N'CK_AgentConversationEntries_ResourceOwner',
                N'CK_AgentConversationEntries_IdempotencyPair', N'CK_AgentConversationEntries_IdempotencyHashFormats'
            );
            """;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            Assert.Equal("agent", reader.GetString(0));
            var name = reader.GetString(2);
            Assert.True(seen.Add(name), $"Duplicate constraint: {name}");
            Assert.Equal(name == "CK_AgentJobs_ResourceOwner" ? "AgentJobs" : "AgentConversationEntries", reader.GetString(1));
            Assert.False(reader.GetBoolean(3), $"Disabled constraint: {name}");
            Assert.False(reader.GetBoolean(4), $"Untrusted constraint: {name}");
            Assert.False(reader.GetBoolean(5), $"NOT FOR REPLICATION constraint: {name}");
            Assert.NotEmpty(ExpectedInstallation(name));
        }
        Assert.Equal(4, seen.Count);
    }

    private static string ExpectedInstallation(string constraintName) => constraintName switch
    {
        "CK_AgentJobs_ResourceOwner" => """
            ALTER TABLE agent.AgentJobs WITH CHECK
                ADD CONSTRAINT CK_AgentJobs_ResourceOwner CHECK
                (
                    LEN(TenantIdSha256) = 64 AND
                    TenantIdSha256 NOT LIKE '%[^0-9a-f]%' AND
                    LEN(PrincipalIdSha256) = 64 AND
                    PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%'
                );
            ALTER TABLE agent.AgentJobs WITH CHECK
                CHECK CONSTRAINT CK_AgentJobs_ResourceOwner;
            """,
        "CK_AgentConversationEntries_ResourceOwner" => """
            ALTER TABLE agent.AgentConversationEntries WITH CHECK
                ADD CONSTRAINT CK_AgentConversationEntries_ResourceOwner CHECK
                (
                    LEN(TenantIdSha256) = 64 AND
                    TenantIdSha256 NOT LIKE '%[^0-9a-f]%' AND
                    LEN(PrincipalIdSha256) = 64 AND
                    PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%'
                );
            ALTER TABLE agent.AgentConversationEntries WITH CHECK
                CHECK CONSTRAINT CK_AgentConversationEntries_ResourceOwner;
            """,
        "CK_AgentConversationEntries_IdempotencyPair" => """
            ALTER TABLE agent.AgentConversationEntries WITH CHECK
                ADD CONSTRAINT CK_AgentConversationEntries_IdempotencyPair CHECK
                (
                    (IdempotencyKeySha256 IS NULL AND IdempotencyRequestSha256 IS NULL)
                    OR
                    (IdempotencyKeySha256 IS NOT NULL AND IdempotencyRequestSha256 IS NOT NULL)
                );
            ALTER TABLE agent.AgentConversationEntries WITH CHECK
                CHECK CONSTRAINT CK_AgentConversationEntries_IdempotencyPair;
            """,
        "CK_AgentConversationEntries_IdempotencyHashFormats" => """
            ALTER TABLE agent.AgentConversationEntries WITH CHECK
                ADD CONSTRAINT CK_AgentConversationEntries_IdempotencyHashFormats CHECK
                (
                    (IdempotencyKeySha256 IS NULL AND IdempotencyRequestSha256 IS NULL)
                    OR
                    (
                        LEN(IdempotencyKeySha256) = 64
                        AND IdempotencyKeySha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                        AND LEN(IdempotencyRequestSha256) = 64
                        AND IdempotencyRequestSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                    )
                );
            ALTER TABLE agent.AgentConversationEntries WITH CHECK
                CHECK CONSTRAINT CK_AgentConversationEntries_IdempotencyHashFormats;
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(constraintName))
    };
}
