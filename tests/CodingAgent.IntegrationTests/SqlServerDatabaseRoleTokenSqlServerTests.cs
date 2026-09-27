using System.Data;
using Microsoft.Data.SqlClient;
using RoleRow = CodingAgent.IntegrationTests.SqlServerDatabaseRoleTokenContractTests.RoleRow;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerDatabaseRoleTokenSqlServerTests(SqlServerAgentJobStoreDatabase database)
{
    [SqlServerConfiguredTheory]
    [InlineData("Runtime")]
    [InlineData("CommandApproval")]
    [InlineData("CommitRecovery")]
    [InlineData("TokenRecovery")]
    public async Task Projection_MatchesNativeDocumentedRoleRowsWithoutClaimingStartupAcceptance(string validator)
    {
        database.RequireAvailable();
        // The fixture bootstrap connection owns the database; dbo can have no role
        // rows in sys.user_token. Probe a real loginless role member instead of
        // assuming the bootstrap token is a least-privilege application token.
        // Never pool this impersonating session, including if REVERT fails.
        var connectionString = new SqlConnectionStringBuilder(database.ConnectionString!) { Pooling = false };
        await using var connection = new SqlConnection(connectionString.ConnectionString);
        await connection.OpenAsync();
        await using var bootstrap = connection.CreateCommand();
        // SQL Server can expose USER_ID() as smallint. Pin the provider-facing
        // projection to Int32 for both identity capture and cleanup verification.
        bootstrap.CommandText = "SELECT CONVERT(int, USER_ID());";
        var bootstrapPrincipalId = Assert.IsType<int>(await bootstrap.ExecuteScalarAsync());
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var userName = "role_token_projection_" + Guid.NewGuid().ToString("N");
        var roleName = SqlServerDatabaseRoleTokenContractTests.RoleName(validator);
        await using var context = connection.CreateCommand();
        context.Transaction = transaction;
        // Both identifiers are generated here or come from the fixed validator map.
        // The user and membership exist only inside this fixture-owned transaction.
        context.CommandText = $"""
            CREATE USER [{userName}] WITHOUT LOGIN;
            ALTER ROLE [{roleName}] ADD MEMBER [{userName}];
            """;
        await context.ExecuteNonQueryAsync();
        var impersonating = false;
        try
        {
            context.CommandText = $"EXECUTE AS USER = N'{userName}';";
            await context.ExecuteNonQueryAsync();
            impersonating = true;
            await using var command = SqlServerPermissionFunctionContractTests.CreateCommand(validator, connection);
            command.Transaction = transaction;
            var projection = SqlServerDatabaseRoleTokenContractTests.GetProjection(command);
            command.CommandText = """
                SELECT CONVERT(int, principal_id), CONVERT(nvarchar(128), name), CONVERT(nvarchar(60), [usage])
                FROM sys.user_token
                WHERE [type] IN (N'ROLE', N'DATABASE ROLE')
                ORDER BY principal_id, name, [usage];
                """;
            List<RoleRow> expected;
            await using (var native = await command.ExecuteReaderAsync())
                expected = await ReadRowsAsync(native);
            Assert.Contains(expected, row => row.RoleName == "public");
            Assert.Contains(expected, row => row.RoleName == roleName);
            Assert.Empty(SqlServerDatabaseRoleTokenContractTests.Evaluate(validator, expected));
            command.CommandText = projection;
            await using var actual = await command.ExecuteReaderAsync();
            var projected = await ReadRowsAsync(actual);
            Assert.Equal(expected, projected);
            Assert.Empty(SqlServerDatabaseRoleTokenContractTests.Evaluate(validator, projected));
        }
        finally
        {
            try
            {
                if (impersonating)
                {
                    context.CommandText = "REVERT;";
                    await context.ExecuteNonQueryAsync();
                }
            }
            finally
            {
                // Roll back even when assertions or REVERT fail; connection disposal
                // is a final non-pooled session boundary if the server is unavailable.
                await transaction.RollbackAsync();
            }
        }

        context.Transaction = null;
        context.CommandText = """
            SELECT CONVERT(int, USER_ID()), @@TRANCOUNT,
                (SELECT COUNT(*) FROM sys.database_principals WHERE name = @UserName);
            """;
        context.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128) { Value = userName });
        await using var cleanup = await context.ExecuteReaderAsync();
        Assert.True(await cleanup.ReadAsync());
        Assert.Equal(typeof(int), cleanup.GetFieldType(0));
        Assert.Equal("int", cleanup.GetDataTypeName(0));
        Assert.Equal(bootstrapPrincipalId, cleanup.GetInt32(0));
        Assert.Equal(0, cleanup.GetInt32(1));
        Assert.Equal(0, cleanup.GetInt32(2));
        Assert.False(await cleanup.ReadAsync());
    }

    [SqlServerConfiguredTheory]
    [InlineData("Runtime")]
    [InlineData("CommandApproval")]
    [InlineData("CommitRecovery")]
    [InlineData("TokenRecovery")]
    public async Task Projection_DoesNotHideExtraDuplicateOrMalformedRolesFromActualPolicy(string validator)
    {
        database.RequireAvailable();
        await using var connection = new SqlConnection(database.ConnectionString!);
        await connection.OpenAsync();
        await using var command = SqlServerPermissionFunctionContractTests.CreateCommand(validator, connection);
        // Only the row source is replaced. The production projection, predicate and
        // ordering execute on SQL, then their exact raw results enter the real policy.
        var projection = SqlServerDatabaseRoleTokenContractTests.GetProjection(command)
            .Replace("FROM sys.user_token AS tokens", "FROM @Tokens AS tokens", StringComparison.Ordinal);
        var roleName = SqlServerDatabaseRoleTokenContractTests.RoleName(validator);
        command.Parameters.Add(new SqlParameter("@ExpectedRole", SqlDbType.NVarChar, 128) { Value = roleName });
        command.CommandText = """
            DECLARE @Tokens TABLE
            (
                principal_id int NULL,
                name nvarchar(128) NULL,
                [type] nvarchar(128) NULL,
                [usage] nvarchar(128) NULL
            );
            INSERT @Tokens VALUES
                (0, N'public', N'ROLE', N'GRANT OR DENY'),
                (101, @ExpectedRole, N'DATABASE ROLE', N'GRANT OR DENY'),
                (201, N'not-a-role', N'APPLICATION ROLE', N'GRANT OR DENY'),
                (202, N'not-a-role', N'SQL USER', N'GRANT OR DENY'),
                (203, N'not-a-role', N'WINDOWS GROUP', N'GRANT OR DENY'),
                (204, N'not-a-role', N'ROLE EXTRA', N'GRANT OR DENY'),
                (205, N'not-a-role', NULL, N'GRANT OR DENY');
            """ + projection + """
            INSERT @Tokens VALUES
                (102, N'extra-role', N'ROLE', N'DENY ONLY'),
                (102, N'extra-role', N'ROLE', N'DENY ONLY'),
                (NULL, N'null-id', N'DATABASE ROLE', NULL),
                (103, NULL, N'ROLE', N'AUTHENTICATOR');
            """ + projection;

        await using var reader = await command.ExecuteReaderAsync();
        var allowed = await ReadRowsAsync(reader);
        Assert.Equal(new RoleRow[] { new(0, "public", "GRANT OR DENY"), new(101, roleName, "GRANT OR DENY") }, allowed);
        Assert.Empty(SqlServerDatabaseRoleTokenContractTests.Evaluate(validator, allowed));
        Assert.True(await reader.NextResultAsync());
        var malformed = await ReadRowsAsync(reader);
        Assert.Equal(new RoleRow[]
        {
            new(null, "null-id", null),
            new(0, "public", "GRANT OR DENY"),
            new(101, roleName, "GRANT OR DENY"),
            new(102, "extra-role", "DENY ONLY"),
            new(102, "extra-role", "DENY ONLY"),
            new(103, null, "AUTHENTICATOR")
        }, malformed);
        var violations = SqlServerDatabaseRoleTokenContractTests.Evaluate(validator, malformed);
        Assert.Contains(violations, value => value.Contains("additional database effective-role token", StringComparison.Ordinal));
        Assert.Contains(violations, value => value.Contains("duplicate database effective-role token principal id", StringComparison.Ordinal));
        Assert.Contains(violations, value => value.Contains("invalid database effective-role token usage", StringComparison.Ordinal));
        Assert.Contains(violations, value => value.Contains("invalid database effective-role token principal id", StringComparison.Ordinal));
        Assert.Contains(violations, value => value.Contains("invalid database effective-role token name", StringComparison.Ordinal));
        Assert.False(await reader.NextResultAsync());
    }

    private static async Task<List<RoleRow>> ReadRowsAsync(SqlDataReader reader)
    {
        Assert.Equal(3, reader.FieldCount);
        var rows = new List<RoleRow>();
        while (await reader.ReadAsync())
            rows.Add(new(reader.IsDBNull(0) ? null : reader.GetInt32(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)));
        return rows;
    }
}
