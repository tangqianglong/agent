using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerRunAttemptLlmDefaultMigrationTests(SqlServerAgentJobStoreDatabase database)
{
    private static readonly string[] ExpectedColumns =
    [
        "MaxLlmDispatches", "AuthorizedLlmDispatches", "LlmTokenAccountingVersion",
        "MaxLlmInputTokens", "MaxLlmOutputTokens", "MaxLlmTotalTokens",
        "ReservedLlmInputTokens", "ReservedLlmOutputTokens", "ReservedLlmTotalTokens",
        "ConsumedLlmInputTokens", "ConsumedLlmOutputTokens", "ConsumedLlmTotalTokens"
    ];

    [SqlServerConfiguredTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(12)]
    public async Task SchemaMigration_RepairsMissingZeroDefaultsAndReappliesWithoutReplacingExistingOnes(int missingCount)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var before = await ReadDefaultsAsync(connectionString);
        AssertReviewedDefaults(before);
        var missingColumns = ExpectedColumns.Take(missingCount).ToHashSet(StringComparer.Ordinal);
        foreach (var column in missingColumns)
        {
            await ExecuteAsync(connectionString,
                $"ALTER TABLE agent.AgentRunAttempts DROP CONSTRAINT {QuoteIdentifier(before[column].Name)};");
        }
        var afterRemoval = await ReadDefaultsAsync(connectionString);
        Assert.Equal(ExpectedColumns.Length - missingCount, afterRemoval.Count);
        foreach (var column in missingColumns)
            Assert.False(afterRemoval.ContainsKey(column));

        // Execute the complete production migration, not a simplified test-only DDL fragment.
        await database.ApplySchemaAsync(connectionString);
        var repaired = await ReadDefaultsAsync(connectionString);
        AssertReviewedDefaults(repaired);
        foreach (var column in ExpectedColumns.Except(missingColumns, StringComparer.Ordinal))
            Assert.Equal(before[column], repaired[column]);

        await database.ApplySchemaAsync(connectionString);
        var reapplied = await ReadDefaultsAsync(connectionString);
        AssertReviewedDefaults(reapplied);
        foreach (var column in ExpectedColumns)
            Assert.Equal(repaired[column], reapplied[column]);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaMigration_ForeignDefaultCollisionFailsClosedWithoutReplacingIt()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var original = await ReadDefaultsAsync(connectionString);
        AssertReviewedDefaults(original);
        const string column = "MaxLlmDispatches";
        const string foreignName = "DF_Test_Foreign_MaxLlmDispatches";
        await ExecuteAsync(connectionString, $"""
            ALTER TABLE agent.AgentRunAttempts DROP CONSTRAINT {QuoteIdentifier(original[column].Name)};
            ALTER TABLE agent.AgentRunAttempts ADD CONSTRAINT {QuoteIdentifier(foreignName)} DEFAULT (0) FOR {QuoteIdentifier(column)};
            """);
        var before = await ReadDefaultsAsync(connectionString);
        Assert.Equal(foreignName, before[column].Name);

        var exception = await Assert.ThrowsAsync<SqlException>(() => database.ApplySchemaAsync(connectionString));
        Assert.Contains(exception.Errors.Cast<SqlError>(), error => error.Number == 1781);
        var after = await ReadDefaultsAsync(connectionString);
        Assert.Equal(ExpectedColumns.Length, after.Count);
        foreach (var expectedColumn in ExpectedColumns)
            Assert.Equal(before[expectedColumn], after[expectedColumn]);
    }

    private static void AssertReviewedDefaults(IReadOnlyDictionary<string, DefaultConstraint> defaults)
    {
        Assert.Equal(ExpectedColumns.Length, defaults.Count);
        foreach (var column in ExpectedColumns)
        {
            Assert.True(defaults.TryGetValue(column, out var constraint), $"Missing default for {column}.");
            Assert.Equal($"DF_AgentRunAttempts_{column}", constraint.Name);
            Assert.Equal("0", constraint.Definition.Replace("(", "", StringComparison.Ordinal)
                .Replace(")", "", StringComparison.Ordinal).Trim());
            Assert.True(constraint.ObjectId > 0);
        }
    }

    private static async Task<Dictionary<string, DefaultConstraint>> ReadDefaultsAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.name, dc.name, dc.object_id, dc.definition
            FROM sys.default_constraints AS dc
            INNER JOIN sys.columns AS c
                ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
            WHERE dc.parent_object_id = OBJECT_ID(N'agent.AgentRunAttempts');
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var result = new Dictionary<string, DefaultConstraint>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            var column = reader.GetString(0);
            if (ExpectedColumns.Contains(column, StringComparer.Ordinal))
                result.Add(column, new DefaultConstraint(reader.GetString(1), reader.GetInt32(2), reader.GetString(3)));
        }
        return result;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static string QuoteIdentifier(string value) => $"[{value.Replace("]", "]]", StringComparison.Ordinal)}]";

    private sealed record DefaultConstraint(string Name, int ObjectId, string Definition);
}
