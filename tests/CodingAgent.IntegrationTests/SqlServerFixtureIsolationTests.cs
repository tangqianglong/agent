using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerFixtureIsolationTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public void Reset_PublishesOnlyAfterFreshSchemaAndAdmissionInitialization()
    {
        var method = ReadReset();
        var expected = SyntaxFactory.ParseStatement("""
            {
                if (ConnectionString is null) return;
                var connectionString = await CreateDatabaseAsync(File.ReadAllText(FindSchemaScript()));
                await SetSubmissionAdmissionModeAsync(connectionString, expectedVersion: 1, newMode: 0);
                ConnectionString = connectionString;
            }
            """);
        Assert.True(SyntaxFactory.AreEquivalent(expected, method.Body),
            "Reset must create and configure a fresh owned database before publishing it; failure must leave the previous connection unchanged.");
    }

    [Fact]
    public void Reset_DoesNotMutateExistingTablesOrBypassIntegrityGuards()
    {
        var method = ReadReset();
        Assert.Empty(method.DescendantNodes().OfType<ObjectCreationExpressionSyntax>());
        Assert.DoesNotContain(method.DescendantNodes().OfType<LiteralExpressionSyntax>(),
            literal => literal.IsKind(SyntaxKind.StringLiteralExpression));
        Assert.Empty(method.DescendantNodes().OfType<CatchClauseSyntax>());
        Assert.Equal(
            ["CreateDatabaseAsync", "File.ReadAllText", "FindSchemaScript", "SetSubmissionAdmissionModeAsync"],
            method.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(call => call.Expression.ToString()));
    }

    [Fact]
    public async Task Reset_UninitializedFixtureRemainsUnavailableWithoutConnecting()
    {
        var fixture = new SqlServerAgentJobStoreDatabase();
        var reason = fixture.UnavailableReason;
        await fixture.ResetAsync();
        Assert.False(fixture.IsAvailable);
        Assert.Null(fixture.ConnectionString);
        Assert.Equal(reason, fixture.UnavailableReason);
        await fixture.DisposeAsync();
    }

    [SqlServerConfiguredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reset_IsolatesGenerationsAndPreservesAppendOnlyGuards(bool populateCanary)
    {
        database.RequireAvailable();
        await database.ResetAsync();
        var previous = database.ConnectionString!;
        var previousName = new SqlConnectionStringBuilder(previous).InitialCatalog;
        var expectedTriggers = await ReadTriggersAsync(previous);
        Assert.NotEmpty(expectedTriggers);
        Assert.Contains(expectedTriggers, trigger =>
            trigger.StartsWith("TR_AgentRetainedGitReferenceRecoveries_Immutable:", StringComparison.Ordinal));
        await AssertHealthyAsync(previous);
        await AssertAppendOnlyAsync(previous);
        await ExecuteAsync(previous, "CREATE TABLE agent.FixtureIsolationCanary (Id int NOT NULL PRIMARY KEY);");
        if (populateCanary)
            await ExecuteAsync(previous, "INSERT INTO agent.FixtureIsolationCanary (Id) VALUES (1);");

        await database.ResetAsync();
        var current = database.ConnectionString!;
        var currentName = new SqlConnectionStringBuilder(current).InitialCatalog;
        Assert.StartsWith("CodingAgentStoreTest_", previousName, StringComparison.Ordinal);
        Assert.StartsWith("CodingAgentStoreTest_", currentName, StringComparison.Ordinal);
        Assert.NotEqual(previousName, currentName);
        Assert.Equal(populateCanary ? 1 : 0,
            await ScalarAsync(previous, "SELECT COUNT(*) FROM agent.FixtureIsolationCanary;"));
        Assert.Equal(0, await ScalarAsync(current,
            "SELECT COUNT(*) FROM sys.tables WHERE object_id = OBJECT_ID(N'agent.FixtureIsolationCanary', N'U');"));
        Assert.Equal(expectedTriggers, await ReadTriggersAsync(previous));
        Assert.Equal(expectedTriggers, await ReadTriggersAsync(current));
        await AssertHealthyAsync(previous);
        await AssertHealthyAsync(current);
        await AssertAppendOnlyAsync(previous);
        await AssertAppendOnlyAsync(current);
    }

    private static MethodDeclarationSyntax ReadReset()
    {
        var file = RepositoryTestPaths.GetRepositoryFile(
            "tests", "CodingAgent.IntegrationTests", "SqlServerAgentJobStoreTests.cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
        var fixture = Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>(),
            type => type.Identifier.ValueText == nameof(SqlServerAgentJobStoreDatabase));
        return Assert.Single(fixture.Members.OfType<MethodDeclarationSyntax>(),
            method => method.Identifier.ValueText == nameof(SqlServerAgentJobStoreDatabase.ResetAsync));
    }

    private static async Task AssertHealthyAsync(string connectionString)
    {
        Assert.Equal(1, await ScalarAsync(connectionString, """
            SELECT COUNT(*) FROM agent.AgentSubmissionAdmissionControl
            WHERE ControlId = 1 AND Mode = 0 AND Version = 2;
            """));
        Assert.Equal(2, await ScalarAsync(connectionString,
            "SELECT COUNT(*) FROM agent.AgentSubmissionAdmissionEvents;"));
        Assert.Equal(0, await ScalarAsync(connectionString, """
            SELECT COUNT(*) FROM
            (
                SELECT parent_object_id, is_disabled, is_not_trusted FROM sys.check_constraints
                UNION ALL
                SELECT parent_object_id, is_disabled, is_not_trusted FROM sys.foreign_keys
            ) AS constraints
            WHERE OBJECT_SCHEMA_NAME(parent_object_id) = N'agent'
                AND (is_disabled = 1 OR is_not_trusted = 1);
            """));
        Assert.Equal(0, await ScalarAsync(connectionString, """
            SELECT COUNT(*) FROM sys.triggers
            WHERE OBJECT_SCHEMA_NAME(parent_id) = N'agent' AND is_disabled = 1;
            """));
    }

    private static async Task AssertAppendOnlyAsync(string connectionString)
    {
        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(connectionString,
            "DELETE FROM agent.AgentRetainedGitReferenceRecoveries WHERE 1 = 0;"));
        Assert.Equal(51430, error.Number);
        Assert.Contains("Commit-retention recovery evidence is append-only.", error.Message, StringComparison.Ordinal);
    }

    private static async Task<string[]> ReadTriggersAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT triggerObject.name + ':' +
                CONVERT(varchar(64), HASHBYTES('SHA2_256', module.definition), 2)
            FROM sys.triggers AS triggerObject
            INNER JOIN sys.sql_modules AS module ON module.object_id = triggerObject.object_id
            WHERE OBJECT_SCHEMA_NAME(triggerObject.parent_id) = N'agent'
            ORDER BY triggerObject.name COLLATE Latin1_General_100_BIN2;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<string>();
        while (await reader.ReadAsync()) result.Add(reader.GetString(0));
        return result.ToArray();
    }

    private static async Task<int> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Assert.IsType<int>(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
