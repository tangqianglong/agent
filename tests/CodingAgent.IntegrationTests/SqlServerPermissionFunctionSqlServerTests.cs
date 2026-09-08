using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerPermissionFunctionSqlServerTests(SqlServerAgentJobStoreDatabase database)
{
    [SqlServerConfiguredTheory]
    [InlineData("Runtime")]
    [InlineData("CommandApproval")]
    [InlineData("CommitRecovery")]
    [InlineData("TokenRecovery")]
    public async Task Command_ServerRowsMatchNativeFunctionWithoutHidingDangerousGrants(string validator)
    {
        database.RequireAvailable();
        await using var connection = new SqlConnection(database.ConnectionString!);
        await connection.OpenAsync();

        // This fixture is a dedicated administrative test connection, not a production
        // identity. Positive native grants must remain 1 (forbidden), never zeroed out.
        var native = new Dictionary<string, int>(StringComparer.Ordinal);
        await using (var reference = connection.CreateCommand())
        {
            reference.CommandText = """
                SELECT permissions.PermissionName,
                       CONVERT(int, HAS_PERMS_BY_NAME(NULL, NULL, permissions.PermissionName)),
                       CONVERT(int, HAS_PERMS_BY_NAME(NULL, N'SERVER', permissions.PermissionName))
                FROM (VALUES (N'CONTROL SERVER'), (N'ALTER ANY LOGIN'), (N'IMPERSONATE ANY LOGIN'))
                     AS permissions(PermissionName);
                """;
            await using var reader = await reference.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                Assert.False(reader.IsDBNull(1));
                Assert.Equal(1, reader.GetInt32(1));
                Assert.True(reader.IsDBNull(2));
                native.Add(reader.GetString(0), reader.GetInt32(1));
            }
        }

        await using var command = SqlServerPermissionFunctionContractTests.CreateCommand(validator, connection);
        await using var actual = await command.ExecuteReaderAsync();
        // Identity, database tokens, server tokens, then the permission projection.
        for (var result = 0; result < 3; result++)
            Assert.True(await actual.NextResultAsync());

        var observed = new HashSet<string>(StringComparer.Ordinal);
        var classOrdinal = actual.GetOrdinal("SecurableClass");
        var permissionOrdinal = actual.GetOrdinal("PermissionName");
        var expectedOrdinal = actual.GetOrdinal("ExpectedGranted");
        var effectiveOrdinal = actual.GetOrdinal("EffectiveGranted");
        while (await actual.ReadAsync())
        {
            if (actual.GetString(classOrdinal) != "SERVER") continue;
            var permission = actual.GetString(permissionOrdinal);
            Assert.True(observed.Add(permission));
            Assert.False(actual.GetBoolean(expectedOrdinal));
            Assert.False(actual.IsDBNull(effectiveOrdinal));
            Assert.Equal(native[permission], actual.GetInt32(effectiveOrdinal));
        }

        Assert.Equal(new[] { "ALTER ANY LOGIN", "CONTROL SERVER", "IMPERSONATE ANY LOGIN" },
            observed.OrderBy(value => value, StringComparer.Ordinal));
    }
}
