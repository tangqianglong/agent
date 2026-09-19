extern alias LlmTokenReservationRecovery;

using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PermissionValidationException = LlmTokenReservationRecovery::CodingAgent.LlmTokenReservationRecovery.LlmTokenReservationRecoveryPermissionValidationException;
using PermissionValidationFailureKind = LlmTokenReservationRecovery::CodingAgent.LlmTokenReservationRecovery.LlmTokenReservationRecoveryPermissionValidationFailureKind;
using PermissionValidator = LlmTokenReservationRecovery::CodingAgent.LlmTokenReservationRecovery.SqlServerLlmTokenReservationRecoveryPermissionValidator;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerLlmTokenReservationRecoveryPermissionValidatorSqlServerTests(
    SqlServerAgentJobStoreDatabase database)
{
    [SqlServerConfiguredFact]
    public async Task ValidateAsync_MinimalRecoveryOperatorPasses()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        await PermissionValidator.ValidateAsync(connection);
    }


    [SqlServerConfiguredFact]
    public async Task ValidateAsync_CustomDatabaseRoleWithoutAdditionalPermissionFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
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
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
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
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        var roleName = await identity.AddCustomServerRoleAsync();
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(roleName, exception.Message, StringComparison.Ordinal);
        Assert.Contains("additional server effective-role token", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_BroadDatabaseMetadataVisibilityFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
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
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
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
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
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
    public async Task ValidateAsync_PrivilegedServerRoleMembershipFailsClosed(string roleName)
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        await identity.AddServerRoleAsync(roleName);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(roleName, exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(SqlServerDatabasePrincipalMapping.Certificate)]
    [InlineData(SqlServerDatabasePrincipalMapping.AsymmetricKey)]
    public async Task CryptographicDatabaseUser_CannotBeTargetOfImpersonateGrantWithoutBroadMetadata(
        SqlServerDatabasePrincipalMapping mapping)
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        await using var target = await SqlServerDatabaseImpersonationTarget.CreateAsync(
            adminConnectionString,
            mapping);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        Assert.Equal(0, await CountVisibleDatabasePrincipalAsync(connection, target.UserName));
        Assert.Equal(0, await CountBroadDatabaseMetadataPermissionsAsync(connection));

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => target.GrantImpersonateAsync(identity.UserName));

        Assert.Equal(4606, exception.Number);
        Assert.Equal(0, await CountVisibleDatabasePrincipalAsync(connection, target.UserName));
        Assert.Equal(0, await CountBroadDatabaseMetadataPermissionsAsync(connection));
    }
    [SqlServerConfiguredTheory]
    [InlineData(SqlServerLoginPrincipalMapping.Certificate)]
    [InlineData(SqlServerLoginPrincipalMapping.AsymmetricKey)]
    public async Task CryptographicServerLogin_CannotBeTargetOfImpersonateGrantWithoutBroadMetadata(
        SqlServerLoginPrincipalMapping mapping)
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        await using var target = await SqlServerLoginImpersonationTarget.CreateAsync(
            adminConnectionString,
            mapping);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        Assert.Equal(0, await CountVisibleServerPrincipalAsync(connection, target.LoginName));
        Assert.Equal(0, await CountBroadServerMetadataPermissionsAsync(connection));

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => target.GrantImpersonateAsync(identity.LoginName));

        Assert.Equal(4606, exception.Number);
        Assert.Equal(0, await CountVisibleServerPrincipalAsync(connection, target.LoginName));
        Assert.Equal(0, await CountBroadServerMetadataPermissionsAsync(connection));
    }
    [SqlServerConfiguredTheory]
    [InlineData("EXECUTE")]
    [InlineData("SELECT")]
    [InlineData("CREATE PROCEDURE")]
    [InlineData("ALTER ANY SCHEMA")]
    public async Task ValidateAsync_BroadDatabasePermissionFailsClosed(string permission)
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        await identity.GrantDatabasePermissionAsync(permission);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(permission, exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("EXECUTE")]
    [InlineData("SELECT")]
    [InlineData("ALTER")]
    public async Task ValidateAsync_BroadAgentSchemaPermissionFailsClosed(string permission)
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        await identity.GrantAgentSchemaPermissionAsync(permission);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains(permission, exception.Message, StringComparison.Ordinal);
        Assert.Contains("SCHEMA::agent", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_MissingRequiredProcedureExecuteFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        await identity.DenyRequiredProcedureExecuteAsync();
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains("missing required EXECUTE", exception.Message, StringComparison.Ordinal);
        Assert.Contains(
            "agent.ReleaseAgentLlmPreDispatchTokenReservation",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_UnexpectedExecutableAgentProcedureFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        const string procedureName = "agent.FreezeAgentRunAttemptLlmBudget";
        await identity.GrantUnexpectedProcedureExecuteAsync(procedureName);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains("forbidden additional executable procedure", exception.Message, StringComparison.Ordinal);
        Assert.Contains("[agent].[FreezeAgentRunAttemptLlmBudget]", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_ProtectedTableAlterFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        await identity.GrantProtectedTableAlterAsync();
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains("forbidden ALTER", exception.Message, StringComparison.Ordinal);
        Assert.Contains("agent.AgentRunAttempts", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_ProtectedColumnSelectFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await CreateDatabaseAsync();
        await using var identity = await RecoveryOperatorLogin.CreateAsync(adminConnectionString);
        await identity.GrantProtectedColumnSelectAsync();
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<PermissionValidationException>(
            () => PermissionValidator.ValidateAsync(connection));

        Assert.Equal(PermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains("forbidden SELECT", exception.Message, StringComparison.Ordinal);
        Assert.Contains("any column of OBJECT::agent.AgentRunAttempts", exception.Message, StringComparison.Ordinal);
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

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class RecoveryOperatorLogin : IAsyncDisposable
    {
        private const string OperatorRole = "coding_agent_llm_token_reservation_operator";
        private readonly string _adminConnectionString;
        private readonly List<string> _additionalDatabaseRoles = [];
        private readonly List<string> _additionalServerRoles = [];
        private bool _disposed;

        private RecoveryOperatorLogin(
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

        public static async Task<RecoveryOperatorLogin> CreateAsync(string adminConnectionString)
        {
            var suffix = Guid.NewGuid().ToString("N");
            var loginName = $"coding_agent_llm_recovery_operator_{suffix}";
            var userName = loginName;
            var password = $"Recovery_{Guid.NewGuid():N}!9aA";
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
                return new RecoveryOperatorLogin(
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
                        "Recovery operator creation failed and cleanup was incomplete.",
                        creationException,
                        cleanupException);
                }

                throw;
            }
        }

        public async Task<string> AddCustomDatabaseRoleAsync()
        {
            var roleName = $"ca_cr_database_role_{Guid.NewGuid():N}";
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
            var childRole = $"ca_cr_database_child_{suffix}";
            var parentRole = $"ca_cr_database_parent_{suffix}";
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
            var roleName = $"ca_cr_server_role_{Guid.NewGuid():N}";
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
            if (permission is not "VIEW DEFINITION" and not "EXECUTE" and not "SELECT" and
                not "CREATE PROCEDURE" and not "ALTER ANY SCHEMA")
            {
                throw new ArgumentOutOfRangeException(nameof(permission));
            }

            if (permission is "CREATE PROCEDURE" or "ALTER ANY SCHEMA")
                await RevokeOperatorDatabasePermissionAsync(permission);

            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                DECLARE @Sql nvarchar(max) =
                    N'GRANT {permission} TO ' + QUOTENAME(@UserName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
            {
                Value = UserName
            });
            await command.ExecuteNonQueryAsync();
        }

        public async Task GrantAgentSchemaPermissionAsync(string permission)
        {
            if (permission is not "EXECUTE" and not "SELECT" and not "ALTER")
                throw new ArgumentOutOfRangeException(nameof(permission));

            if (permission == "ALTER")
                await RevokeOperatorDatabasePermissionAsync("ALTER ANY SCHEMA");

            await ExecuteDatabaseGrantAsync($"GRANT {permission} ON SCHEMA::agent TO ");
        }

        public Task DenyRequiredProcedureExecuteAsync() =>
            ExecuteDatabaseGrantAsync(
                "DENY EXECUTE ON OBJECT::agent.ReleaseAgentLlmPreDispatchTokenReservation TO ");

        public async Task GrantUnexpectedProcedureExecuteAsync(string procedureName)
        {
            if (!string.Equals(
                    procedureName,
                    "agent.FreezeAgentRunAttemptLlmBudget",
                    StringComparison.Ordinal))
            {
                throw new ArgumentOutOfRangeException(nameof(procedureName));
            }

            await ExecuteDatabaseGrantAsync(
                "GRANT EXECUTE ON OBJECT::agent.FreezeAgentRunAttemptLlmBudget TO ");
        }

        public async Task GrantProtectedTableAlterAsync()
        {
            await RevokeOperatorDatabasePermissionAsync("ALTER ANY SCHEMA");
            await ExecuteDatabaseGrantAsync("GRANT ALTER ON OBJECT::agent.AgentRunAttempts TO ");
        }

        public async Task GrantProtectedColumnSelectAsync()
        {
            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                REVOKE SELECT ON OBJECT::agent.AgentRunAttempts FROM [{OperatorRole}];
                DECLARE @Sql nvarchar(max) =
                    N'GRANT SELECT ON OBJECT::agent.AgentRunAttempts(RunAttemptId) TO ' +
                    QUOTENAME(@UserName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
            {
                Value = UserName
            });
            await command.ExecuteNonQueryAsync();
        }

        private async Task RevokeOperatorDatabasePermissionAsync(string permission)
        {
            if (permission is not "ALTER ANY SCHEMA" and not "CREATE PROCEDURE")
                throw new ArgumentOutOfRangeException(nameof(permission));

            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"REVOKE {permission} FROM [{OperatorRole}];";
            await command.ExecuteNonQueryAsync();
        }
        private async Task ExecuteDatabaseGrantAsync(string statementPrefix)
        {
            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @Sql nvarchar(max) =
                    @StatementPrefix + QUOTENAME(@UserName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(new SqlParameter("@StatementPrefix", SqlDbType.NVarChar, 512)
            {
                Value = statementPrefix
            });
            command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
            {
                Value = UserName
            });
            await command.ExecuteNonQueryAsync();
        }

        public async Task GrantServerPermissionAsync(string permission)
        {
            if (!string.Equals(permission, "VIEW ANY DEFINITION", StringComparison.Ordinal))
                throw new ArgumentOutOfRangeException(nameof(permission));

            await using var connection = new SqlConnection(new SqlConnectionStringBuilder(_adminConnectionString)
            {
                InitialCatalog = "master",
                Pooling = false
            }.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @Sql nvarchar(max) =
                    N'GRANT VIEW ANY DEFINITION TO ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
            {
                Value = LoginName
            });
            await command.ExecuteNonQueryAsync();
        }

        public async Task AddServerRoleAsync(string roleName)
        {
            if (roleName is not "securityadmin" and not "serveradmin")
                throw new ArgumentOutOfRangeException(nameof(roleName));

            await using var connection = new SqlConnection(new SqlConnectionStringBuilder(_adminConnectionString)
            {
                InitialCatalog = "master",
                Pooling = false
            }.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                DECLARE @Sql nvarchar(max) =
                    N'ALTER SERVER ROLE [{roleName}] ADD MEMBER ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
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
                    "LLM recovery operator cleanup was incomplete.",
                    cleanupFailures);
            }
        }
    }
}
