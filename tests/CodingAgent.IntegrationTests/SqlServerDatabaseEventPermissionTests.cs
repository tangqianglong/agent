using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerDatabaseEventPermissionTests(SqlServerAgentJobStoreDatabase database)
{
    private const string EngineDeclaration =
        "DECLARE @SchemaPermissionEngineEdition int = TRY_CONVERT(int, SERVERPROPERTY(N'EngineEdition'));";
    private static readonly string[] CommonDenials =
    [
        "ALTER ANY DATABASE AUDIT", "ALTER ANY DATABASE SCOPED CONFIGURATION", "ALTER ANY ROLE",
        "ALTER ANY SCHEMA", "ALTER ANY USER", "CREATE PROCEDURE", "CREATE ROLE", "CREATE TABLE", "CREATE USER"
    ];

    [SqlServerConfiguredTheory]
    [InlineData("coding_agent_commit_retention_operator", false)]
    [InlineData("coding_agent_commit_retention_auditor", true)]
    [InlineData("coding_agent_llm_token_ledger_auditor", true)]
    public async Task SchemaDenials_OverrideInheritedGrantsAndSurviveFullReapplication(string role, bool auditor)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(ReadSchema());
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var engine = Convert.ToInt32(await ScalarAsync(connection, "SELECT SERVERPROPERTY(N'EngineEdition');"), CultureInfo.InvariantCulture);
        Assert.Contains(engine, new[] { 1, 2, 3, 4, 5, 8 });
        var expected = CommonDenials.ToList();
        if (auditor) expected.AddRange(["DELETE", "EXECUTE", "INSERT", "UPDATE"]);
        if (engine is 5 or 8) expected.Add("ALTER ANY DATABASE EVENT SESSION");
        await AssertExactDatabaseDenialsAsync(connection, role, expected);

        await ExecuteAsync(connection, $"""
            CREATE ROLE [test_event_permission_grantor] AUTHORIZATION dbo;
            CREATE USER [test_event_permission_user] WITHOUT LOGIN;
            ALTER ROLE [{role}] ADD MEMBER [test_event_permission_user];
            ALTER ROLE [test_event_permission_grantor] ADD MEMBER [test_event_permission_user];
            GRANT {string.Join(", ", expected)} TO [test_event_permission_grantor];
            """);
        await AssertEffectiveDenialsAsync(connection, expected);
        await database.ApplySchemaAsync(connectionString);
        await AssertExactDatabaseDenialsAsync(connection, role, expected);
        await AssertEffectiveDenialsAsync(connection, expected);
    }

    [SqlServerConfiguredTheory]
    [InlineData(null)]
    [InlineData(6)]
    [InlineData(9)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(99)]
    public async Task PermissionPreflights_RejectUnreviewedEngineBeforeFollowingStatements(int? engine)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync("");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var guards = Regex.Matches(ReadSchema(),
            @"DECLARE @SchemaPermissionEngineEdition int = .*?;\s*IF .*?\s*THROW 51510, '[^']+', 1;",
            RegexOptions.Singleline);
        Assert.Equal(2, guards.Count);
        foreach (Match guard in guards)
        {
            // Inject only platform metadata into each real production guard, not a fixture bypass.
            var sql = guard.Value.Replace(EngineDeclaration,
                $"DECLARE @SchemaPermissionEngineEdition int = {engine?.ToString(CultureInfo.InvariantCulture) ?? "NULL"};",
                StringComparison.Ordinal);
            var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(connection,
                sql + "\nCREATE TABLE dbo.PermissionGuardMustNotRun (Id int NOT NULL);"));
            Assert.Equal(51510, error.Number);
            Assert.Equal(DBNull.Value, await ScalarAsync(connection, "SELECT OBJECT_ID(N'dbo.PermissionGuardMustNotRun', N'U');"));
            Assert.Equal(0, Convert.ToInt32(await ScalarAsync(connection, "SELECT @@TRANCOUNT;"), CultureInfo.InvariantCulture));
        }
    }

    [SqlServerConfiguredTheory]
    [InlineData(5)]
    [InlineData(8)]
    public async Task DatabaseEventDenial_ExecutesRatherThanSilentlyIgnoringSelectedCloudBranch(int selectedEngine)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(ReadSchema());
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var actualEngine = Convert.ToInt32(await ScalarAsync(connection, "SELECT SERVERPROPERTY(N'EngineEdition');"), CultureInfo.InvariantCulture);
        var branch = Regex.Match(ReadSchema(),
            @"IF @SchemaPermissionEngineEdition IN \(5, 8\)\s*BEGIN\s*EXEC\(N'DENY ALTER ANY DATABASE EVENT SESSION.*?END;",
            RegexOptions.Singleline);
        Assert.True(branch.Success);
        var sql = $"DECLARE @SchemaPermissionEngineEdition int = {selectedEngine.ToString(CultureInfo.InvariantCulture)};\n" + branch.Value;
        if (actualEngine is 5 or 8)
        {
            await ExecuteAsync(connection, sql);
            Assert.Equal(3, Convert.ToInt32(await ScalarAsync(connection, """
                SELECT COUNT(*) FROM sys.database_permissions
                WHERE class = 0 AND permission_name = N'ALTER ANY DATABASE EVENT SESSION' AND state = 'D'
                  AND USER_NAME(grantee_principal_id) IN (N'coding_agent_commit_retention_operator',
                      N'coding_agent_commit_retention_auditor', N'coding_agent_llm_token_ledger_auditor');
                """), CultureInfo.InvariantCulture));
        }
        else
        {
            Assert.Contains(actualEngine, new[] { 1, 2, 3, 4 });
            // This is error propagation on SQL Server, not evidence of actual Azure acceptance.
            var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(connection, sql));
            Assert.Contains(error.Errors.Cast<SqlError>(), item => item.Class >= 11 &&
                item.Message.Contains("ALTER ANY DATABASE EVENT SESSION", StringComparison.Ordinal));
        }
    }

    private static async Task AssertExactDatabaseDenialsAsync(SqlConnection connection, string role, List<string> expected)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT permission_name, state_desc FROM sys.database_permissions
            WHERE class = 0 AND grantee_principal_id = DATABASE_PRINCIPAL_ID(@Role);
            """;
        command.Parameters.Add(new SqlParameter("@Role", System.Data.SqlDbType.NVarChar, 128) { Value = role });
        await using var reader = await command.ExecuteReaderAsync();
        var actual = new List<string>();
        while (await reader.ReadAsync())
        {
            Assert.Equal("DENY", reader.GetString(1));
            actual.Add(reader.GetString(0));
        }
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }

    private static async Task AssertEffectiveDenialsAsync(SqlConnection connection, List<string> expected)
    {
        await ExecuteAsync(connection, "EXECUTE AS USER = N'test_event_permission_user';");
        try
        {
            foreach (var permission in expected)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', @Permission);";
                command.Parameters.Add(new SqlParameter("@Permission", System.Data.SqlDbType.NVarChar, 128) { Value = permission });
                Assert.Equal(0, await command.ExecuteScalarAsync());
            }
        }
        finally
        {
            await ExecuteAsync(connection, "REVERT;");
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static string ReadSchema() => File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
}
