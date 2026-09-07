using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PermissionValidationException = CodingAgent.Api.CommandApprovals.CommandApprovalOperatorPermissionValidationException;
using PermissionValidationFailureKind = CodingAgent.Api.CommandApprovals.CommandApprovalOperatorPermissionValidationFailureKind;
using PermissionValidator = CodingAgent.Api.CommandApprovals.SqlServerCommandApprovalOperatorPermissionValidator;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerCommandApprovalOperatorPermissionValidatorSqlServerTests(
    SqlServerAgentJobStoreDatabase database)
{
    private const string OperatorRole = "coding_agent_command_approval_operator";

    private static readonly string[] RequiredProcedures =
    [
        "ListPendingAgentCommandApprovalsForOperator",
        "GetAgentCommandApprovalForOperator",
        "GetAgentCommandApprovalOperatorCredentialRevocations",
        "DecideAgentCommandApprovalAndRequeueJob"
    ];

    private static readonly string[] ForbiddenProcedures =
    [
        "DecideAgentCommandApprovalRequest",
        "CreateAgentCommandApprovalRequest",
        "SuspendAgentJobForCommandApproval",
        "ListExpiredAgentCommandApprovalsForReaper",
        "ExpireAgentCommandApprovalAndRequeueJob",
        "ExpireAgentCommandApprovalRequest",
        "RequestAgentJobCancellation",
        "AssertAgentJobCancellationAcknowledgement",
        "ResolveAgentCommandApproval",
        "LoadAgentCommandApprovalForDispatch",
        "AssertNoAgentCommandApprovalForDispatch",
        "ConsumeAgentCommandApprovalForDispatch",
        "RevokeAgentCommandApprovalOperatorCredential"
    ];

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_MinimalCommandApprovalOperatorPasses()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        await PermissionValidator.ValidateAsync(connection);
    }


    [SqlServerConfiguredFact]
    public async Task ValidateAsync_CustomDatabaseRoleWithoutAdditionalPermissionFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        var roleName = await identity.AddCustomDatabaseRoleAsync();
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(roleName, exception.Message, StringComparison.Ordinal);
        Assert.Contains("additional database effective-role token", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_NestedCustomDatabaseRoleFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        var roles = await identity.AddNestedCustomDatabaseRolesAsync();
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(roles.ChildRole, exception.Message, StringComparison.Ordinal);
        Assert.Contains(roles.ParentRole, exception.Message, StringComparison.Ordinal);
        Assert.Contains("additional database effective-role token", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_UserDefinedServerRoleWithoutAdditionalPermissionFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        var roleName = await identity.AddCustomServerRoleAsync();
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(roleName, exception.Message, StringComparison.Ordinal);
        Assert.Contains("additional server effective-role token", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("coding_agent_runtime")]
    [InlineData("db_owner")]
    [InlineData("db_securityadmin")]
    [InlineData("db_ddladmin")]
    [InlineData("db_datareader")]
    [InlineData("db_datawriter")]
    public async Task ValidateAsync_AdditionalBuiltInOrApplicationDatabaseRoleFailsClosed(string roleName)
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await identity.AddDatabaseRoleAsync(roleName);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(roleName, exception.Message, StringComparison.Ordinal);
        Assert.Contains("additional database effective-role token", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_BroadDatabaseMutationPermissionFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await identity.GrantDatabasePermissionAsync("ALTER");
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains("forbidden ALTER", exception.Message, StringComparison.Ordinal);
        Assert.Contains("DATABASE::<current-database>", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("EXECUTE")]
    [InlineData("ALTER")]
    public async Task ValidateAsync_BroadSchemaPermissionFailsClosed(string permission)
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await identity.GrantSchemaPermissionAsync(permission);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains($"forbidden {permission}", exception.Message, StringComparison.Ordinal);
        Assert.Contains("SCHEMA::agent", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_BroadServerMutationPermissionFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await identity.GrantServerPermissionAsync("ALTER ANY LOGIN");
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains("ALTER ANY LOGIN", exception.Message, StringComparison.Ordinal);
    }
    [SqlServerConfiguredFact]
    public async Task ValidateAsync_BroadDatabaseMetadataVisibilityFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await identity.GrantDatabasePermissionAsync("VIEW DEFINITION");
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains("VIEW DEFINITION", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_BroadServerMetadataVisibilityFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await identity.GrantServerPermissionAsync("VIEW ANY DEFINITION");
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains("VIEW ANY DEFINITION", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_ExecuteAsLoginFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await using var connection = new SqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await ExecuteAsLoginAsync(connection, identity.LoginName);

        try
        {
            var exception = await Assert.ThrowsAsync<PermissionValidationException>(
                () => PermissionValidator.ValidateAsync(connection));

            Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
            Assert.Contains("server execution context is impersonated", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(connection, "REVERT;");
        }
    }

    [SqlServerConfiguredTheory]
    [InlineData("securityadmin")]
    [InlineData("serveradmin")]
    [InlineData("sysadmin")]
    public async Task ValidateAsync_PrivilegedServerRoleMembershipFailsClosed(string roleName)
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await identity.AddServerRoleAsync(roleName);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(roleName, exception.Message, StringComparison.Ordinal);
        Assert.Contains("additional server effective-role token", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(SqlServerDatabasePrincipalMapping.Certificate)]
    [InlineData(SqlServerDatabasePrincipalMapping.AsymmetricKey)]
    public async Task ValidateAsync_CryptographicDatabaseUserImpersonationFailsWithoutBroadMetadata(
        SqlServerDatabasePrincipalMapping mapping)
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await using var target = await SqlServerDatabaseImpersonationTarget.CreateAsync(
            adminConnectionString,
            mapping);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        Assert.Equal(0, await CountVisibleDatabasePrincipalAsync(connection, target.UserName));
        Assert.Equal(0, await CountBroadDatabaseMetadataPermissionsAsync(connection));

        await target.GrantImpersonateAsync(identity.UserName);

        Assert.Equal(1, await CountVisibleDatabasePrincipalAsync(connection, target.UserName));
        Assert.Equal(0, await CountBroadDatabaseMetadataPermissionsAsync(connection));
        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));
        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(target.UserName, exception.Message, StringComparison.Ordinal);
        Assert.Contains("forbidden IMPERSONATE", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(SqlServerLoginPrincipalMapping.Certificate)]
    [InlineData(SqlServerLoginPrincipalMapping.AsymmetricKey)]
    public async Task ValidateAsync_CryptographicServerLoginImpersonationFailsWithoutBroadMetadata(
        SqlServerLoginPrincipalMapping mapping)
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await using var target = await SqlServerLoginImpersonationTarget.CreateAsync(
            adminConnectionString,
            mapping);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        Assert.Equal(0, await CountVisibleServerPrincipalAsync(connection, target.LoginName));
        Assert.Equal(0, await CountBroadServerMetadataPermissionsAsync(connection));

        await target.GrantImpersonateAsync(identity.LoginName);

        Assert.Equal(1, await CountVisibleServerPrincipalAsync(connection, target.LoginName));
        Assert.Equal(0, await CountBroadServerMetadataPermissionsAsync(connection));
        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));
        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(target.LoginName, exception.Message, StringComparison.Ordinal);
        Assert.Contains("forbidden IMPERSONATE", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_ForbiddenPrimitiveExecutePermissionsFailClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await using var admin = new SqlConnection(adminConnectionString);
        await admin.OpenAsync();
        var quotedUser = QuoteIdentifier(identity.UserName);

        foreach (var procedure in ForbiddenProcedures)
        {
            await ExecuteAsync(
                admin,
                $"REVOKE EXECUTE ON OBJECT::agent.{procedure} FROM [{OperatorRole}]; " +
                $"GRANT EXECUTE ON OBJECT::agent.{procedure} TO {quotedUser};");
            try
            {
                await using var connection = new SqlConnection(identity.ConnectionString);
                await connection.OpenAsync();
                Assert.Equal(
                    1,
                    await ReadEffectivePermissionAsync(
                        connection,
                        $"SELECT CONVERT(int, HAS_PERMS_BY_NAME(N'agent.{procedure}', N'OBJECT', N'EXECUTE'));"));
                var exception = await Assert.ThrowsAsync<PermissionValidationException>(
                    () => PermissionValidator.ValidateAsync(connection));
                Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
                Assert.Contains("forbidden EXECUTE", exception.Message, StringComparison.Ordinal);
                Assert.Contains($"agent.{procedure}", exception.Message, StringComparison.Ordinal);
            }
            finally
            {
                await ExecuteAsync(
                    admin,
                    $"REVOKE EXECUTE ON OBJECT::agent.{procedure} FROM {quotedUser}; " +
                    $"DENY EXECUTE ON OBJECT::agent.{procedure} TO [{OperatorRole}];");
            }
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_TableAndColumnDataPermissionsFailClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await using var admin = new SqlConnection(adminConnectionString);
        await admin.OpenAsync();
        var quotedUser = QuoteIdentifier(identity.UserName);

        const string table = "AgentCommandApprovalRequests";
        await RemoveOperatorTableDeniesAsync(admin, table);
        await ExecuteAsync(admin, $"GRANT SELECT ON OBJECT::agent.{table} TO {quotedUser};");
        try
        {
            await using var connection = new SqlConnection(identity.ConnectionString);
            await connection.OpenAsync();
            Assert.Equal(
                1,
                await ReadEffectivePermissionAsync(
                    connection,
                    $"SELECT CONVERT(int, HAS_PERMS_BY_NAME(N'agent.{table}', N'OBJECT', N'SELECT'));"));
            var exception = await Assert.ThrowsAsync<PermissionValidationException>(
                () => PermissionValidator.ValidateAsync(connection));
            Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
            Assert.Contains("forbidden SELECT", exception.Message, StringComparison.Ordinal);
            Assert.Contains($"agent.{table}", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(admin, $"REVOKE SELECT ON OBJECT::agent.{table} FROM {quotedUser};");
            await RestoreOperatorTableDeniesAsync(admin, table);
        }

        const string columnTable = "AgentJobs";
        await RemoveOperatorTableDeniesAsync(admin, columnTable);
        await ExecuteAsync(admin, $"GRANT UPDATE (Status) ON OBJECT::agent.{columnTable} TO {quotedUser};");
        try
        {
            await using var connection = new SqlConnection(identity.ConnectionString);
            await connection.OpenAsync();
            Assert.Equal(
                1,
                await ReadEffectivePermissionAsync(
                    connection,
                    $"SELECT CONVERT(int, HAS_PERMS_BY_NAME(N'agent.{columnTable}', N'OBJECT', N'UPDATE', N'Status', N'COLUMN'));"));
            var exception = await Assert.ThrowsAsync<PermissionValidationException>(
                () => PermissionValidator.ValidateAsync(connection));
            Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
            Assert.Contains("forbidden UPDATE", exception.Message, StringComparison.Ordinal);
            Assert.Contains($"agent.{columnTable}", exception.Message, StringComparison.Ordinal);
            Assert.Contains("any column", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(admin, $"REVOKE UPDATE (Status) ON OBJECT::agent.{columnTable} FROM {quotedUser};");
            await RestoreOperatorTableDeniesAsync(admin, columnTable);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_MissingRequiredOperatorProcedureExecuteFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await CommandApprovalOperatorLogin.CreateAsync(adminConnectionString);
        await using var admin = new SqlConnection(adminConnectionString);
        await admin.OpenAsync();

        foreach (var procedure in RequiredProcedures)
        {
            await ExecuteAsync(admin, $"REVOKE EXECUTE ON OBJECT::agent.{procedure} FROM [{OperatorRole}];");
            try
            {
                await using var connection = new SqlConnection(identity.ConnectionString);
                await connection.OpenAsync();
                Assert.Equal(
                    0,
                    await ReadEffectivePermissionAsync(
                        connection,
                        $"SELECT CONVERT(int, HAS_PERMS_BY_NAME(N'agent.{procedure}', N'OBJECT', N'EXECUTE'));"));
                var exception = await Assert.ThrowsAsync<PermissionValidationException>(
                    () => PermissionValidator.ValidateAsync(connection));
                Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
                Assert.Contains("missing required EXECUTE", exception.Message, StringComparison.Ordinal);
                Assert.Contains($"agent.{procedure}", exception.Message, StringComparison.Ordinal);
            }
            finally
            {
                await ExecuteAsync(admin, $"GRANT EXECUTE ON OBJECT::agent.{procedure} TO [{OperatorRole}];");
            }
        }
    }
    private Task<string> CreateDatabaseAsync() =>
        database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));

    private static async Task ExecuteAsLoginAsync(SqlConnection connection, string loginName)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "DECLARE @Sql nvarchar(max) = N'EXECUTE AS LOGIN = ' + " +
            "QUOTENAME(@LoginName, NCHAR(39)) + N';'; EXEC sys.sp_executesql @Sql;";
        command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
        {
            Value = loginName
        });
        await command.ExecuteNonQueryAsync();
    }

    private static Task<int> CountVisibleDatabasePrincipalAsync(
        SqlConnection connection,
        string principalName) =>
        ExecuteScalarInt32Async(
            connection,
            "SELECT COUNT(*) FROM sys.database_principals WHERE name = @PrincipalName;",
            principalName);

    private static Task<int> CountVisibleServerPrincipalAsync(
        SqlConnection connection,
        string principalName) =>
        ExecuteScalarInt32Async(
            connection,
            "SELECT COUNT(*) FROM sys.server_principals WHERE name = @PrincipalName;",
            principalName);

    private static async Task<int> CountBroadDatabaseMetadataPermissionsAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM sys.fn_my_permissions(NULL, N'DATABASE')
            WHERE permission_name IN
            (
                N'VIEW DEFINITION',
                N'VIEW SECURITY DEFINITION',
                N'VIEW PERFORMANCE DEFINITION',
                N'VIEW CRYPTOGRAPHICALLY SECURED DEFINITION'
            );
            """;
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<int> CountBroadServerMetadataPermissionsAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM sys.fn_my_permissions(NULL, N'SERVER')
            WHERE permission_name IN
            (
                N'VIEW ANY DEFINITION',
                N'VIEW ANY SECURITY DEFINITION',
                N'VIEW ANY PERFORMANCE DEFINITION',
                N'VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION'
            );
            """;
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<int> ExecuteScalarInt32Async(
        SqlConnection connection,
        string sql,
        string principalName)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add(new SqlParameter("@PrincipalName", SqlDbType.NVarChar, 128)
        {
            Value = principalName
        });
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<int> ReadEffectivePermissionAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 30;
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static Task RemoveOperatorTableDeniesAsync(SqlConnection connection, string table) =>
        ExecuteAsync(
            connection,
            $"REVOKE SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP " +
            $"ON OBJECT::agent.{table} FROM [{OperatorRole}];");

    private static Task RestoreOperatorTableDeniesAsync(SqlConnection connection, string table) =>
        ExecuteAsync(
            connection,
            $"DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP " +
            $"ON OBJECT::agent.{table} TO [{OperatorRole}];");

    private static string QuoteIdentifier(string value) =>
        new SqlCommandBuilder().QuoteIdentifier(value);
    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 30;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class CommandApprovalOperatorLogin : IAsyncDisposable
    {
        private const string OperatorRole = "coding_agent_command_approval_operator";
        private readonly string _adminConnectionString;
        private readonly List<string> _additionalDatabaseRoles = [];
        private readonly List<string> _additionalServerRoles = [];
        private bool _disposed;

        private CommandApprovalOperatorLogin(
            string adminConnectionString,
            string loginName,
            string userName,
            string password,
            string connectionString)
        {
            _adminConnectionString = adminConnectionString;
            LoginName = loginName;
            UserName = userName;
            Password = password;
            ConnectionString = connectionString;
        }

        public string LoginName { get; }
        public string UserName { get; }
        public string Password { get; }
        public string ConnectionString { get; }

        public static async Task<CommandApprovalOperatorLogin> CreateAsync(string adminConnectionString)
        {
            var suffix = Guid.NewGuid().ToString("N");
            var loginName = $"coding_agent_approval_operator_{suffix}";
            var userName = loginName;
            var password = $"Approval_{Guid.NewGuid():N}!9aA";
            var masterConnectionString = new SqlConnectionStringBuilder(adminConnectionString)
            {
                InitialCatalog = "master",
                Pooling = false
            }.ConnectionString;

            try
            {
                await using (var master = new SqlConnection(masterConnectionString))
                {
                    await master.OpenAsync();
                    await using var command = master.CreateCommand();
                    command.CommandText = """
                        DECLARE @Sql nvarchar(max) =
                            N'CREATE LOGIN ' + QUOTENAME(@LoginName) +
                            N' WITH PASSWORD = ' + QUOTENAME(@Password, NCHAR(39)) +
                            N', CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF;';
                        EXEC sys.sp_executesql @Sql;
                        """;
                    command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
                    {
                        Value = loginName
                    });
                    command.Parameters.Add(new SqlParameter("@Password", SqlDbType.NVarChar, 128)
                    {
                        Value = password
                    });
                    await command.ExecuteNonQueryAsync();
                }

                await using (var database = new SqlConnection(adminConnectionString))
                {
                    await database.OpenAsync();
                    await using var command = database.CreateCommand();
                    command.CommandText = $"""
                        DECLARE @Sql nvarchar(max) =
                            N'CREATE USER ' + QUOTENAME(@UserName) +
                            N' FOR LOGIN ' + QUOTENAME(@LoginName) + N';' +
                            N'ALTER ROLE [{OperatorRole}] ADD MEMBER ' + QUOTENAME(@UserName) + N';';
                        EXEC sys.sp_executesql @Sql;
                        """;
                    command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
                    {
                        Value = loginName
                    });
                    command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
                    {
                        Value = userName
                    });
                    await command.ExecuteNonQueryAsync();
                }

                var connectionString = new SqlConnectionStringBuilder(adminConnectionString)
                {
                    IntegratedSecurity = false,
                    UserID = loginName,
                    Password = password,
                    Pooling = false,
                    TrustServerCertificate = true
                }.ConnectionString;
                return new CommandApprovalOperatorLogin(
                    adminConnectionString,
                    loginName,
                    userName,
                    password,
                    connectionString);
            }
            catch (Exception creationException)
            {
                try
                {
                    await DropAsync(adminConnectionString, loginName, userName, [], []);
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException(
                        "Command-approval operator creation failed and cleanup was incomplete.",
                        creationException,
                        cleanupException);
                }

                throw;
            }
        }

        public async Task AddDatabaseRoleAsync(string roleName)
        {
            if (string.IsNullOrWhiteSpace(roleName))
                throw new ArgumentException("Role name is required.", nameof(roleName));

            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @Sql nvarchar(max) =
                    N'ALTER ROLE ' + QUOTENAME(@RoleName) +
                    N' ADD MEMBER ' + QUOTENAME(@UserName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(new SqlParameter("@RoleName", SqlDbType.NVarChar, 128)
            {
                Value = roleName
            });
            command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
            {
                Value = UserName
            });
            await command.ExecuteNonQueryAsync();
        }
        public async Task<string> AddCustomDatabaseRoleAsync()
        {
            var roleName = $"ca_approval_database_role_{Guid.NewGuid():N}";
            _additionalDatabaseRoles.Add(roleName);
            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @Sql nvarchar(max) =
                    N'CREATE ROLE ' + QUOTENAME(@RoleName) + N';' +
                    N'ALTER ROLE ' + QUOTENAME(@RoleName) +
                    N' ADD MEMBER ' + QUOTENAME(@UserName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(new SqlParameter("@RoleName", SqlDbType.NVarChar, 128)
            {
                Value = roleName
            });
            command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
            {
                Value = UserName
            });
            await command.ExecuteNonQueryAsync();
            return roleName;
        }

        public async Task<(string ChildRole, string ParentRole)> AddNestedCustomDatabaseRolesAsync()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var childRole = $"ca_approval_database_child_{suffix}";
            var parentRole = $"ca_approval_database_parent_{suffix}";
            _additionalDatabaseRoles.Add(childRole);
            _additionalDatabaseRoles.Add(parentRole);
            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @Sql nvarchar(max) =
                    N'CREATE ROLE ' + QUOTENAME(@ChildRole) + N';' +
                    N'CREATE ROLE ' + QUOTENAME(@ParentRole) + N';' +
                    N'ALTER ROLE ' + QUOTENAME(@ChildRole) +
                    N' ADD MEMBER ' + QUOTENAME(@UserName) + N';' +
                    N'ALTER ROLE ' + QUOTENAME(@ParentRole) +
                    N' ADD MEMBER ' + QUOTENAME(@ChildRole) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(new SqlParameter("@ChildRole", SqlDbType.NVarChar, 128)
            {
                Value = childRole
            });
            command.Parameters.Add(new SqlParameter("@ParentRole", SqlDbType.NVarChar, 128)
            {
                Value = parentRole
            });
            command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
            {
                Value = UserName
            });
            await command.ExecuteNonQueryAsync();
            return (childRole, parentRole);
        }

        public async Task<string> AddCustomServerRoleAsync()
        {
            var roleName = $"ca_approval_server_role_{Guid.NewGuid():N}";
            _additionalServerRoles.Add(roleName);
            await using var connection = new SqlConnection(new SqlConnectionStringBuilder(_adminConnectionString)
            {
                InitialCatalog = "master",
                Pooling = false
            }.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @Sql nvarchar(max) =
                    N'CREATE SERVER ROLE ' + QUOTENAME(@RoleName) + N';' +
                    N'ALTER SERVER ROLE ' + QUOTENAME(@RoleName) +
                    N' ADD MEMBER ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(new SqlParameter("@RoleName", SqlDbType.NVarChar, 128)
            {
                Value = roleName
            });
            command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
            {
                Value = LoginName
            });
            await command.ExecuteNonQueryAsync();
            return roleName;
        }

        public async Task GrantDatabasePermissionAsync(string permission)
        {
            if (permission is not "ALTER" and not "VIEW DEFINITION")
                throw new ArgumentOutOfRangeException(nameof(permission));

            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                DECLARE @Sql nvarchar(max) =
                    N'GRANT {permission} TO ' + QUOTENAME(@UserName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.CommandTimeout = 30;
            command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
            {
                Value = UserName
            });
            await command.ExecuteNonQueryAsync();
        }

        public async Task GrantSchemaPermissionAsync(string permission)
        {
            if (permission is not "ALTER" and not "EXECUTE")
                throw new ArgumentOutOfRangeException(nameof(permission));

            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                DECLARE @Sql nvarchar(max) =
                    N'GRANT {permission} ON SCHEMA::agent TO ' + QUOTENAME(@UserName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.CommandTimeout = 30;
            command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
            {
                Value = UserName
            });
            await command.ExecuteNonQueryAsync();
        }

        public async Task GrantServerPermissionAsync(string permission)
        {
            if (permission is not "ALTER ANY LOGIN" and not "VIEW ANY DEFINITION")
                throw new ArgumentOutOfRangeException(nameof(permission));

            await using var connection = new SqlConnection(new SqlConnectionStringBuilder(_adminConnectionString)
            {
                InitialCatalog = "master",
                Pooling = false
            }.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                DECLARE @Sql nvarchar(max) =
                    N'GRANT {permission} TO ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.CommandTimeout = 30;
            command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
            {
                Value = LoginName
            });
            await command.ExecuteNonQueryAsync();
        }

        public async Task AddServerRoleAsync(string roleName)
        {
            if (roleName is not "securityadmin" and not "serveradmin" and not "sysadmin")
                throw new ArgumentOutOfRangeException(nameof(roleName));

            await using var connection = new SqlConnection(new SqlConnectionStringBuilder(_adminConnectionString)
            {
                InitialCatalog = "master",
                Pooling = false
            }.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @Sql nvarchar(max) =
                    N'ALTER SERVER ROLE ' + QUOTENAME(@RoleName) +
                    N' ADD MEMBER ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.CommandTimeout = 30;
            command.Parameters.Add(new SqlParameter("@RoleName", SqlDbType.NVarChar, 128)
            {
                Value = roleName
            });
            command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
            {
                Value = LoginName
            });
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;

            _disposed = true;
            SqlConnection.ClearAllPools();
            await DropAsync(
                _adminConnectionString,
                LoginName,
                UserName,
                _additionalDatabaseRoles,
                _additionalServerRoles);
        }

        private static async Task DropAsync(
            string adminConnectionString,
            string loginName,
            string userName,
            IReadOnlyCollection<string> additionalDatabaseRoles,
            IReadOnlyCollection<string> additionalServerRoles)
        {
            var cleanupFailures = new List<Exception>();

            try
            {
                await using var database = new SqlConnection(adminConnectionString);
                await database.OpenAsync();
                await using var command = database.CreateCommand();
                command.CommandText = """
                    DECLARE @RoleNames table (RoleName sysname PRIMARY KEY);
                    INSERT INTO @RoleNames (RoleName)
                    SELECT CONVERT(sysname, roles.[value])
                    FROM OPENJSON(@AdditionalRolesJson) AS roles
                    WHERE roles.[type] = 1;

                    DECLARE @Sql nvarchar(max) = N'';
                    SELECT @Sql +=
                        N'ALTER ROLE ' + QUOTENAME(parent_role.name) +
                        N' DROP MEMBER ' + QUOTENAME(member_principal.name) + N';'
                    FROM sys.database_role_members AS memberships
                    INNER JOIN sys.database_principals AS parent_role
                        ON parent_role.principal_id = memberships.role_principal_id
                    INNER JOIN sys.database_principals AS member_principal
                        ON member_principal.principal_id = memberships.member_principal_id
                    WHERE member_principal.name = @UserName
                       OR EXISTS (SELECT 1 FROM @RoleNames AS roles WHERE roles.RoleName = parent_role.name)
                       OR EXISTS (SELECT 1 FROM @RoleNames AS roles WHERE roles.RoleName = member_principal.name)
                    ORDER BY parent_role.principal_id, member_principal.principal_id;
                    IF @Sql <> N''
                        EXEC sys.sp_executesql @Sql;

                    IF DATABASE_PRINCIPAL_ID(@UserName) IS NOT NULL
                    BEGIN
                        SET @Sql = N'DROP USER ' + QUOTENAME(@UserName) + N';';
                        EXEC sys.sp_executesql @Sql;
                    END;

                    SET @Sql = N'';
                    SELECT @Sql += N'DROP ROLE ' + QUOTENAME(roles.RoleName) + N';'
                    FROM @RoleNames AS roles
                    INNER JOIN sys.database_principals AS principals
                        ON principals.name = roles.RoleName
                       AND principals.type = N'R'
                    ORDER BY principals.principal_id DESC;
                    IF @Sql <> N''
                        EXEC sys.sp_executesql @Sql;
                    """;
                command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
                {
                    Value = userName
                });
                command.Parameters.Add(new SqlParameter("@AdditionalRolesJson", SqlDbType.NVarChar, -1)
                {
                    Value = JsonSerializer.Serialize(additionalDatabaseRoles)
                });
                await command.ExecuteNonQueryAsync();
            }
            catch (Exception exception)
            {
                cleanupFailures.Add(exception);
            }

            try
            {
                var masterConnectionString = new SqlConnectionStringBuilder(adminConnectionString)
                {
                    InitialCatalog = "master",
                    Pooling = false
                }.ConnectionString;
                await using var master = new SqlConnection(masterConnectionString);
                await master.OpenAsync();
                await using var drop = master.CreateCommand();
                drop.CommandText = """
                DECLARE @RoleNames table (RoleName sysname PRIMARY KEY);
                INSERT INTO @RoleNames (RoleName)
                SELECT CONVERT(sysname, roles.[value])
                FROM OPENJSON(@AdditionalRolesJson) AS roles
                WHERE roles.[type] = 1;

                DECLARE @Sql nvarchar(max) = N'';
                SELECT @Sql +=
                    N'ALTER SERVER ROLE ' + QUOTENAME(parent_role.name) +
                    N' DROP MEMBER ' + QUOTENAME(member_principal.name) + N';'
                FROM sys.server_role_members AS memberships
                INNER JOIN sys.server_principals AS parent_role
                    ON parent_role.principal_id = memberships.role_principal_id
                INNER JOIN sys.server_principals AS member_principal
                    ON member_principal.principal_id = memberships.member_principal_id
                WHERE member_principal.name = @LoginName
                   OR EXISTS (SELECT 1 FROM @RoleNames AS roles WHERE roles.RoleName = parent_role.name)
                   OR EXISTS (SELECT 1 FROM @RoleNames AS roles WHERE roles.RoleName = member_principal.name)
                ORDER BY parent_role.principal_id, member_principal.principal_id;
                IF @Sql <> N''
                    EXEC sys.sp_executesql @Sql;

                SET @Sql = N'';
                SELECT @Sql += N'DROP SERVER ROLE ' + QUOTENAME(roles.RoleName) + N';'
                FROM @RoleNames AS roles
                INNER JOIN sys.server_principals AS principals
                    ON principals.name = roles.RoleName
                   AND principals.type = N'R'
                ORDER BY principals.principal_id DESC;
                IF @Sql <> N''
                    EXEC sys.sp_executesql @Sql;

                IF SUSER_ID(@LoginName) IS NOT NULL
                BEGIN
                    SET @Sql = N'DROP LOGIN ' + QUOTENAME(@LoginName) + N';';
                    EXEC sys.sp_executesql @Sql;
                END;
                """;
                drop.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
                {
                    Value = loginName
                });
                drop.Parameters.Add(new SqlParameter("@AdditionalRolesJson", SqlDbType.NVarChar, -1)
                {
                    Value = JsonSerializer.Serialize(additionalServerRoles)
                });
                await drop.ExecuteNonQueryAsync();
            }
            catch (Exception exception)
            {
                cleanupFailures.Add(exception);
            }

            if (cleanupFailures.Count > 0)
            {
                throw new AggregateException(
                    "Command-approval operator cleanup was incomplete.",
                    cleanupFailures);
            }
        }
    }
}
