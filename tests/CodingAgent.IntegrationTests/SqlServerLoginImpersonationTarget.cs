using System.Data;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public enum SqlServerLoginPrincipalMapping
{
    Certificate,
    AsymmetricKey
}

internal sealed class SqlServerLoginImpersonationTarget : IAsyncDisposable
{
    private readonly string _masterConnectionString;
    private readonly string _cryptographicObjectName;
    private readonly SqlServerLoginPrincipalMapping _mapping;
    private bool _disposed;

    private SqlServerLoginImpersonationTarget(
        string masterConnectionString,
        string loginName,
        string cryptographicObjectName,
        SqlServerLoginPrincipalMapping mapping)
    {
        _masterConnectionString = masterConnectionString;
        LoginName = loginName;
        _cryptographicObjectName = cryptographicObjectName;
        _mapping = mapping;
    }

    public string LoginName { get; }

    public static async Task<SqlServerLoginImpersonationTarget> CreateAsync(
        string adminConnectionString,
        SqlServerLoginPrincipalMapping mapping)
    {
        var masterConnectionString = new SqlConnectionStringBuilder(adminConnectionString)
        {
            InitialCatalog = "master",
            Pooling = false
        }.ConnectionString;
        var suffix = Guid.NewGuid().ToString("N");
        var loginName = $"coding_agent_crypto_login_{suffix}";
        var cryptographicObjectName = mapping switch
        {
            SqlServerLoginPrincipalMapping.Certificate => $"coding_agent_server_cert_{suffix}",
            SqlServerLoginPrincipalMapping.AsymmetricKey => $"coding_agent_server_key_{suffix}",
            _ => throw new ArgumentOutOfRangeException(nameof(mapping))
        };
        var password = $"ServerCrypto_{Guid.NewGuid():N}!9aA";

        try
        {
            await using var connection = new SqlConnection(masterConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = mapping switch
            {
                SqlServerLoginPrincipalMapping.Certificate => """
                    DECLARE @Sql nvarchar(max) =
                        N'CREATE CERTIFICATE ' + QUOTENAME(@ObjectName) +
                        N' ENCRYPTION BY PASSWORD = ' + QUOTENAME(@Password, NCHAR(39)) +
                        N' WITH SUBJECT = N''CodingAgent server login impersonation mutation test'';' +
                        N'CREATE LOGIN ' + QUOTENAME(@LoginName) +
                        N' FROM CERTIFICATE ' + QUOTENAME(@ObjectName) + N';';
                    EXEC sys.sp_executesql @Sql;
                    """,
                SqlServerLoginPrincipalMapping.AsymmetricKey => """
                    DECLARE @Sql nvarchar(max) =
                        N'CREATE ASYMMETRIC KEY ' + QUOTENAME(@ObjectName) +
                        N' WITH ALGORITHM = RSA_2048 ENCRYPTION BY PASSWORD = ' +
                        QUOTENAME(@Password, NCHAR(39)) + N';' +
                        N'CREATE LOGIN ' + QUOTENAME(@LoginName) +
                        N' FROM ASYMMETRIC KEY ' + QUOTENAME(@ObjectName) + N';';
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
                new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
                {
                    Value = loginName
                });
            command.Parameters.Add(
                new SqlParameter("@Password", SqlDbType.NVarChar, 128)
                {
                    Value = password
                });
            await command.ExecuteNonQueryAsync();
            return new SqlServerLoginImpersonationTarget(
                masterConnectionString,
                loginName,
                cryptographicObjectName,
                mapping);
        }
        catch (Exception provisioningException)
        {
            try
            {
                await DropAsync(
                    masterConnectionString,
                    loginName,
                    cryptographicObjectName,
                    mapping);
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(
                    "Server login impersonation target provisioning and cleanup both failed.",
                    provisioningException,
                    cleanupException);
            }

            throw;
        }
    }

    public async Task GrantImpersonateAsync(string granteeLoginName)
    {
        await using var connection = new SqlConnection(_masterConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @Sql nvarchar(max) =
                N'GRANT IMPERSONATE ON LOGIN::' + QUOTENAME(@TargetLoginName) +
                N' TO ' + QUOTENAME(@GranteeLoginName) + N';';
            EXEC sys.sp_executesql @Sql;
            """;
        command.Parameters.Add(
            new SqlParameter("@TargetLoginName", SqlDbType.NVarChar, 128)
            {
                Value = LoginName
            });
        command.Parameters.Add(
            new SqlParameter("@GranteeLoginName", SqlDbType.NVarChar, 128)
            {
                Value = granteeLoginName
            });
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        SqlConnection.ClearAllPools();
        await DropAsync(
            _masterConnectionString,
            LoginName,
            _cryptographicObjectName,
            _mapping);
    }

    private static async Task DropAsync(
        string masterConnectionString,
        string loginName,
        string cryptographicObjectName,
        SqlServerLoginPrincipalMapping mapping)
    {
        await using var connection = new SqlConnection(masterConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = mapping switch
        {
            SqlServerLoginPrincipalMapping.Certificate => """
                DECLARE @Sql nvarchar(max) = N'';
                IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = @LoginName)
                    SET @Sql += N'DROP LOGIN ' + QUOTENAME(@LoginName) + N';';
                IF EXISTS (SELECT 1 FROM sys.certificates WHERE name = @ObjectName)
                    SET @Sql += N'DROP CERTIFICATE ' + QUOTENAME(@ObjectName) + N';';
                IF LEN(@Sql) > 0 EXEC sys.sp_executesql @Sql;
                """,
            SqlServerLoginPrincipalMapping.AsymmetricKey => """
                DECLARE @Sql nvarchar(max) = N'';
                IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = @LoginName)
                    SET @Sql += N'DROP LOGIN ' + QUOTENAME(@LoginName) + N';';
                IF EXISTS (SELECT 1 FROM sys.asymmetric_keys WHERE name = @ObjectName)
                    SET @Sql += N'DROP ASYMMETRIC KEY ' + QUOTENAME(@ObjectName) + N';';
                IF LEN(@Sql) > 0 EXEC sys.sp_executesql @Sql;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(mapping))
        };
        command.Parameters.Add(
            new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
            {
                Value = loginName
            });
        command.Parameters.Add(
            new SqlParameter("@ObjectName", SqlDbType.NVarChar, 128)
            {
                Value = cryptographicObjectName
            });
        await command.ExecuteNonQueryAsync();
    }
}
