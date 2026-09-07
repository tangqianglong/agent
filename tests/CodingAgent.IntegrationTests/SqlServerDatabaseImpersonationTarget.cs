using System.Data;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public enum SqlServerDatabasePrincipalMapping
{
    Certificate,
    AsymmetricKey
}

internal sealed class SqlServerDatabaseImpersonationTarget : IAsyncDisposable
{
    private readonly string _adminConnectionString;
    private readonly string _cryptographicObjectName;
    private readonly SqlServerDatabasePrincipalMapping _mapping;
    private bool _disposed;

    private SqlServerDatabaseImpersonationTarget(
        string adminConnectionString,
        string userName,
        string cryptographicObjectName,
        SqlServerDatabasePrincipalMapping mapping)
    {
        _adminConnectionString = adminConnectionString;
        UserName = userName;
        _cryptographicObjectName = cryptographicObjectName;
        _mapping = mapping;
    }

    public string UserName { get; }

    public static async Task<SqlServerDatabaseImpersonationTarget> CreateAsync(
        string adminConnectionString,
        SqlServerDatabasePrincipalMapping mapping)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var userName = $"coding_agent_crypto_user_{suffix}";
        var cryptographicObjectName = mapping switch
        {
            SqlServerDatabasePrincipalMapping.Certificate => $"coding_agent_test_cert_{suffix}",
            SqlServerDatabasePrincipalMapping.AsymmetricKey => $"coding_agent_test_key_{suffix}",
            _ => throw new ArgumentOutOfRangeException(nameof(mapping))
        };
        var password = $"Crypto_{Guid.NewGuid():N}!9aA";

        try
        {
            await using var connection = new SqlConnection(adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = mapping switch
            {
                SqlServerDatabasePrincipalMapping.Certificate => """
                    DECLARE @Sql nvarchar(max) =
                        N'CREATE CERTIFICATE ' + QUOTENAME(@ObjectName) +
                        N' ENCRYPTION BY PASSWORD = ' + QUOTENAME(@Password, NCHAR(39)) +
                        N' WITH SUBJECT = N''CodingAgent database impersonation mutation test'';' +
                        N'CREATE USER ' + QUOTENAME(@UserName) +
                        N' FOR CERTIFICATE ' + QUOTENAME(@ObjectName) + N';';
                    EXEC sys.sp_executesql @Sql;
                    """,
                SqlServerDatabasePrincipalMapping.AsymmetricKey => """
                    DECLARE @Sql nvarchar(max) =
                        N'CREATE ASYMMETRIC KEY ' + QUOTENAME(@ObjectName) +
                        N' WITH ALGORITHM = RSA_2048 ENCRYPTION BY PASSWORD = ' +
                        QUOTENAME(@Password, NCHAR(39)) + N';' +
                        N'CREATE USER ' + QUOTENAME(@UserName) +
                        N' FOR ASYMMETRIC KEY ' + QUOTENAME(@ObjectName) + N';';
                    EXEC sys.sp_executesql @Sql;
                    """,
                _ => throw new ArgumentOutOfRangeException(nameof(mapping))
            };
            command.Parameters.Add(
                new SqlParameter("@ObjectName", SqlDbType.NVarChar, 128)
                {
                    Value = cryptographicObjectName
                });
            command.Parameters.Add(
                new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
                {
                    Value = userName
                });
            command.Parameters.Add(
                new SqlParameter("@Password", SqlDbType.NVarChar, 128)
                {
                    Value = password
                });
            await command.ExecuteNonQueryAsync();
            return new SqlServerDatabaseImpersonationTarget(
                adminConnectionString,
                userName,
                cryptographicObjectName,
                mapping);
        }
        catch (Exception provisioningException)
        {
            try
            {
                await DropAsync(
                    adminConnectionString,
                    userName,
                    cryptographicObjectName,
                    mapping);
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(
                    "Database impersonation target provisioning and cleanup both failed.",
                    provisioningException,
                    cleanupException);
            }

            throw;
        }
    }

    public async Task GrantImpersonateAsync(string granteeUserName)
    {
        await using var connection = new SqlConnection(_adminConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @Sql nvarchar(max) =
                N'GRANT IMPERSONATE ON USER::' + QUOTENAME(@TargetUserName) +
                N' TO ' + QUOTENAME(@GranteeUserName) + N';';
            EXEC sys.sp_executesql @Sql;
            """;
        command.Parameters.Add(
            new SqlParameter("@TargetUserName", SqlDbType.NVarChar, 128)
            {
                Value = UserName
            });
        command.Parameters.Add(
            new SqlParameter("@GranteeUserName", SqlDbType.NVarChar, 128)
            {
                Value = granteeUserName
            });
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        SqlConnection.ClearAllPools();
        await DropAsync(
            _adminConnectionString,
            UserName,
            _cryptographicObjectName,
            _mapping);
    }

    private static async Task DropAsync(
        string adminConnectionString,
        string userName,
        string cryptographicObjectName,
        SqlServerDatabasePrincipalMapping mapping)
    {
        await using var connection = new SqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = mapping switch
        {
            SqlServerDatabasePrincipalMapping.Certificate => """
                DECLARE @Sql nvarchar(max) = N'';
                IF DATABASE_PRINCIPAL_ID(@UserName) IS NOT NULL
                    SET @Sql += N'DROP USER ' + QUOTENAME(@UserName) + N';';
                IF EXISTS (SELECT 1 FROM sys.certificates WHERE name = @ObjectName)
                    SET @Sql += N'DROP CERTIFICATE ' + QUOTENAME(@ObjectName) + N';';
                IF LEN(@Sql) > 0 EXEC sys.sp_executesql @Sql;
                """,
            SqlServerDatabasePrincipalMapping.AsymmetricKey => """
                DECLARE @Sql nvarchar(max) = N'';
                IF DATABASE_PRINCIPAL_ID(@UserName) IS NOT NULL
                    SET @Sql += N'DROP USER ' + QUOTENAME(@UserName) + N';';
                IF EXISTS (SELECT 1 FROM sys.asymmetric_keys WHERE name = @ObjectName)
                    SET @Sql += N'DROP ASYMMETRIC KEY ' + QUOTENAME(@ObjectName) + N';';
                IF LEN(@Sql) > 0 EXEC sys.sp_executesql @Sql;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(mapping))
        };
        command.Parameters.Add(
            new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
            {
                Value = userName
            });
        command.Parameters.Add(
            new SqlParameter("@ObjectName", SqlDbType.NVarChar, 128)
            {
                Value = cryptographicObjectName
            });
        await command.ExecuteNonQueryAsync();
    }
}
