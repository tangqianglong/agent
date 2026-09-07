using System.Data;
using System.Reflection;
using CodingAgent.LlmTokenLedgerAudit;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerLlmTokenLedgerAuditTests(SqlServerAgentJobStoreDatabase database)
{
    [SqlServerConfiguredFact]
    public async Task Source_FailsClosedWhenSnapshotIsolationIsUnavailable()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var environmentVariable = $"CODING_AGENT_LEDGER_AUDIT_TEST_{Guid.NewGuid():N}";
        using var environment = new EnvironmentVariableScope(environmentVariable, connectionString);

        var exception = await Assert.ThrowsAsync<LlmTokenLedgerSourceException>(() =>
            new SqlServerLlmTokenLedgerSource().ReadAsync(
                environmentVariable,
                commandTimeoutSeconds: 30,
                maximumRowsPerResultSet: 100,
                CancellationToken.None));

        Assert.Equal(
            LlmTokenLedgerSourceFailureCode.SnapshotIsolationUnavailable,
            exception.FailureCode);
    }

    [SqlServerConfiguredFact]
    public async Task Source_FailsClosedBeforePermissionOrLedgerReadsUnderImpersonatedServerContext()
    {
        database.RequireAvailable();
        var adminConnectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await EnableSnapshotIsolationAsync(adminConnectionString);
        var databaseName = new SqlConnectionStringBuilder(adminConnectionString).InitialCatalog;
        await using var identity = await LedgerAuditLogin.CreateAsync(
            adminConnectionString,
            databaseName);
        await using var connection = new SqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await ExecuteAsLoginAsync(connection, identity.LoginName);

        var exception = await Assert.ThrowsAsync<LlmTokenLedgerSourceException>(() =>
            ReadOpenConnectionAsync(
                connection,
                commandTimeoutSeconds: 30,
                maximumRowsPerResultSet: 100,
                CancellationToken.None));

        Assert.Equal(
            LlmTokenLedgerSourceFailureCode.ImpersonatedServerExecutionContext,
            exception.FailureCode);
    }

    [SqlServerConfiguredFact]
    public async Task Source_ReadsOneBoundedSnapshotAndDetectsPrivilegedIdentity()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await EnableSnapshotIsolationAsync(connectionString);
        var environmentVariable = $"CODING_AGENT_LEDGER_AUDIT_TEST_{Guid.NewGuid():N}";
        using var environment = new EnvironmentVariableScope(environmentVariable, connectionString);

        var snapshot = await new SqlServerLlmTokenLedgerSource().ReadAsync(
            environmentVariable,
            commandTimeoutSeconds: 30,
            maximumRowsPerResultSet: 100,
            CancellationToken.None);
        var report = LlmTokenLedgerAuditScanner.Scan(
            snapshot,
            LlmTokenLedgerAuditMode.Quiescent);

        Assert.Empty(snapshot.RunAttempts);
        Assert.Empty(snapshot.Operations);
        Assert.Empty(snapshot.Dispatches);
        Assert.False(snapshot.Permissions.IsSelectOnly);
        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.IdentityHasMutationPermissions);
    }

    [SqlServerConfiguredFact]
    public async Task Source_MinimalAuditorIdentityPassesAndSpecificLoginImpersonationFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await EnableSnapshotIsolationAsync(adminConnectionString);
        var databaseName = new SqlConnectionStringBuilder(adminConnectionString).InitialCatalog;
        await using var identity = await LedgerAuditLogin.CreateAsync(
            adminConnectionString,
            databaseName);
        var environmentVariable = $"CODING_AGENT_LEDGER_AUDIT_TEST_{Guid.NewGuid():N}";
        using var environment = new EnvironmentVariableScope(
            environmentVariable,
            identity.ConnectionString);
        var source = new SqlServerLlmTokenLedgerSource();

        await using (var permissionConnection = new SqlConnection(identity.ConnectionString))
        {
            await permissionConnection.OpenAsync();
            Assert.Equal(
                0,
                await CountVisibleServerPrincipalAsync(
                    permissionConnection,
                    identity.TargetLoginName));
            Assert.Equal(0, await CountBroadServerMetadataPermissionsAsync(permissionConnection));
        }

        var selectOnlySnapshot = await source.ReadAsync(
            environmentVariable,
            commandTimeoutSeconds: 30,
            maximumRowsPerResultSet: 100,
            CancellationToken.None);
        Assert.True(selectOnlySnapshot.Permissions.IsSelectOnly);
        Assert.True(
            LlmTokenLedgerAuditScanner.Scan(
                selectOnlySnapshot,
                LlmTokenLedgerAuditMode.Quiescent).Passed);

        await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            identity.ConnectionString,
            "UPDATE agent.AgentRunAttempts SET Status = Status;"));
        await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            identity.ConnectionString,
            "CREATE TABLE agent.LedgerAuditMutationProbe(Id int NOT NULL);"));
        Assert.Equal(
            0,
            await ScalarIntAsync(
                adminConnectionString,
                "SELECT COUNT(*) FROM sys.tables WHERE object_id = OBJECT_ID(N'agent.LedgerAuditMutationProbe');"));

        await identity.GrantTargetLoginImpersonationAsync();
        await using (var permissionConnection = new SqlConnection(identity.ConnectionString))
        {
            await permissionConnection.OpenAsync();
            Assert.Equal(
                1,
                await CountVisibleServerPrincipalAsync(
                    permissionConnection,
                    identity.TargetLoginName));
            Assert.Equal(0, await CountBroadServerMetadataPermissionsAsync(permissionConnection));
        }

        var privilegedSnapshot = await source.ReadAsync(
            environmentVariable,
            commandTimeoutSeconds: 30,
            maximumRowsPerResultSet: 100,
            CancellationToken.None);
        var privilegedReport = LlmTokenLedgerAuditScanner.Scan(
            privilegedSnapshot,
            LlmTokenLedgerAuditMode.Quiescent);

        Assert.False(privilegedSnapshot.Permissions.IsSelectOnly);
        Assert.Contains(
            "server:IMPERSONATE LOGIN",
            privilegedSnapshot.Permissions.EffectiveMutationPermissions);
        Assert.False(privilegedReport.Passed);
        Assert.Contains(
            privilegedReport.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.IdentityHasMutationPermissions);
    }

    [SqlServerConfiguredFact]
    public async Task Source_BroadDatabaseMetadataVisibilityPermissionFailsClosed()
    {
        database.RequireAvailable();
        var adminConnectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await EnableSnapshotIsolationAsync(adminConnectionString);
        var databaseName = new SqlConnectionStringBuilder(adminConnectionString).InitialCatalog;
        await using var identity = await LedgerAuditLogin.CreateAsync(
            adminConnectionString,
            databaseName);
        await identity.GrantDatabaseViewDefinitionAsync();
        var environmentVariable = $"CODING_AGENT_LEDGER_AUDIT_TEST_{Guid.NewGuid():N}";
        using var environment = new EnvironmentVariableScope(
            environmentVariable,
            identity.ConnectionString);

        await using (var permissionConnection = new SqlConnection(identity.ConnectionString))
        {
            await permissionConnection.OpenAsync();
            Assert.True(await CountBroadDatabaseMetadataPermissionsAsync(permissionConnection) > 0);
        }

        var exception = await Assert.ThrowsAsync<LlmTokenLedgerSourceException>(() =>
            new SqlServerLlmTokenLedgerSource().ReadAsync(
                environmentVariable,
                commandTimeoutSeconds: 30,
                maximumRowsPerResultSet: 100,
                CancellationToken.None));

        Assert.Equal(
            LlmTokenLedgerSourceFailureCode.ExcessiveMetadataVisibilityPermissions,
            exception.FailureCode);
    }

    [SqlServerConfiguredTheory]
    [InlineData(SqlServerDatabasePrincipalMapping.Certificate)]
    [InlineData(SqlServerDatabasePrincipalMapping.AsymmetricKey)]
    public async Task Source_CryptographicDatabaseUserImpersonationFailsClosed(
        SqlServerDatabasePrincipalMapping mapping)
    {
        database.RequireAvailable();
        var adminConnectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await EnableSnapshotIsolationAsync(adminConnectionString);
        var databaseName = new SqlConnectionStringBuilder(adminConnectionString).InitialCatalog;
        await using var identity = await LedgerAuditLogin.CreateAsync(
            adminConnectionString,
            databaseName);
        await using var target = await SqlServerDatabaseImpersonationTarget.CreateAsync(
            adminConnectionString,
            mapping);
        await using (var visibilityConnection = new SqlConnection(identity.ConnectionString))
        {
            await visibilityConnection.OpenAsync();
            Assert.Equal(
                0,
                await CountVisibleDatabasePrincipalAsync(
                    visibilityConnection,
                    target.UserName));
            Assert.Equal(0, await CountBroadDatabaseMetadataPermissionsAsync(visibilityConnection));
        }

        await target.GrantImpersonateAsync(identity.LoginName);
        await using (var visibilityConnection = new SqlConnection(identity.ConnectionString))
        {
            await visibilityConnection.OpenAsync();
            Assert.Equal(
                1,
                await CountVisibleDatabasePrincipalAsync(
                    visibilityConnection,
                    target.UserName));
            Assert.Equal(0, await CountBroadDatabaseMetadataPermissionsAsync(visibilityConnection));
        }

        var environmentVariable = $"CODING_AGENT_LEDGER_AUDIT_TEST_{Guid.NewGuid():N}";
        using var environment = new EnvironmentVariableScope(
            environmentVariable,
            identity.ConnectionString);

        var snapshot = await new SqlServerLlmTokenLedgerSource().ReadAsync(
            environmentVariable,
            commandTimeoutSeconds: 30,
            maximumRowsPerResultSet: 100,
            CancellationToken.None);
        var report = LlmTokenLedgerAuditScanner.Scan(
            snapshot,
            LlmTokenLedgerAuditMode.Quiescent);

        Assert.False(snapshot.Permissions.IsSelectOnly);
        Assert.Contains(
            "database:IMPERSONATE USER",
            snapshot.Permissions.EffectiveMutationPermissions);
        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.IdentityHasMutationPermissions);
    }

    [SqlServerConfiguredTheory]
    [InlineData(SqlServerLoginPrincipalMapping.Certificate)]
    [InlineData(SqlServerLoginPrincipalMapping.AsymmetricKey)]
    public async Task Source_CryptographicServerLoginImpersonationFailsClosed(
        SqlServerLoginPrincipalMapping mapping)
    {
        database.RequireAvailable();
        var adminConnectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await EnableSnapshotIsolationAsync(adminConnectionString);
        var databaseName = new SqlConnectionStringBuilder(adminConnectionString).InitialCatalog;
        await using var identity = await LedgerAuditLogin.CreateAsync(
            adminConnectionString,
            databaseName);
        await using var target = await SqlServerLoginImpersonationTarget.CreateAsync(
            adminConnectionString,
            mapping);
        await target.GrantImpersonateAsync(identity.LoginName);
        var environmentVariable = $"CODING_AGENT_LEDGER_AUDIT_TEST_{Guid.NewGuid():N}";
        using var environment = new EnvironmentVariableScope(
            environmentVariable,
            identity.ConnectionString);

        var snapshot = await new SqlServerLlmTokenLedgerSource().ReadAsync(
            environmentVariable,
            commandTimeoutSeconds: 30,
            maximumRowsPerResultSet: 100,
            CancellationToken.None);
        var report = LlmTokenLedgerAuditScanner.Scan(
            snapshot,
            LlmTokenLedgerAuditMode.Quiescent);

        Assert.False(snapshot.Permissions.IsSelectOnly);
        Assert.Contains(
            "server:IMPERSONATE LOGIN",
            snapshot.Permissions.EffectiveMutationPermissions);
        Assert.False(report.Passed);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == LlmTokenLedgerIssueCode.IdentityHasMutationPermissions);
    }

    [SqlServerConfiguredFact]
    public async Task TestIdentityProvisioning_PartialLoginCreationFailureCleansUpOnlyOwnedLogin()
    {
        database.RequireAvailable();
        var adminConnectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var databaseName = new SqlConnectionStringBuilder(adminConnectionString).InitialCatalog;
        var loginName = $"coding_agent_ledger_audit_{Guid.NewGuid():N}";
        var targetLoginName = $"coding_agent_ledger_target_{Guid.NewGuid():N}";
        var password = $"Ledger_{Guid.NewGuid():N}!9aA";

        await CreateServerLoginAsync(adminConnectionString, targetLoginName, password);
        try
        {
            await Assert.ThrowsAsync<SqlException>(() => LedgerAuditLogin.CreateAsync(
                adminConnectionString,
                databaseName,
                loginName,
                targetLoginName,
                password));

            Assert.False(await ServerLoginExistsAsync(adminConnectionString, loginName));
            Assert.True(await ServerLoginExistsAsync(adminConnectionString, targetLoginName));
        }
        finally
        {
            await DropServerLoginAsync(adminConnectionString, targetLoginName);
        }
    }

    private static Task<LlmTokenLedgerSourceSnapshot> ReadOpenConnectionAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        int maximumRowsPerResultSet,
        CancellationToken cancellationToken)
    {
        var method = typeof(SqlServerLlmTokenLedgerSource).GetMethod(
            "ReadOpenConnectionAsync",
            BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The SQL ledger source open-connection test seam was not found.");
        return (Task<LlmTokenLedgerSourceSnapshot>)(method.Invoke(
            null,
            [connection, commandTimeoutSeconds, maximumRowsPerResultSet, cancellationToken])
            ?? throw new InvalidOperationException("The SQL ledger source open-connection test seam returned null."));
    }

    private static async Task ExecuteAsLoginAsync(
        SqlConnection connection,
        string loginName)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @Sql nvarchar(max) =
                N'EXECUTE AS LOGIN = ' + QUOTENAME(@LoginName, NCHAR(39)) + N';';
            EXEC sys.sp_executesql @Sql;
            """;
        command.Parameters.Add(
            new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = loginName });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string commandText)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarIntAsync(string connectionString, string commandText)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> CountVisibleDatabasePrincipalAsync(
        SqlConnection connection,
        string principalName)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sys.database_principals WHERE name = @PrincipalName;";
        command.Parameters.Add(new SqlParameter("@PrincipalName", SqlDbType.NVarChar, 128)
        {
            Value = principalName
        });
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> CountVisibleServerPrincipalAsync(
        SqlConnection connection,
        string principalName)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sys.server_principals WHERE name = @PrincipalName;";
        command.Parameters.Add(new SqlParameter("@PrincipalName", SqlDbType.NVarChar, 128)
        {
            Value = principalName
        });
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> CountBroadDatabaseMetadataPermissionsAsync(
        SqlConnection connection)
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
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> CountBroadServerMetadataPermissionsAsync(
        SqlConnection connection)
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
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task CreateServerLoginAsync(
        string adminConnectionString,
        string loginName,
        string password)
    {
        var builder = new SqlConnectionStringBuilder(adminConnectionString)
        {
            InitialCatalog = "master",
            Pooling = false
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @Sql nvarchar(max) =
                N'CREATE LOGIN ' + QUOTENAME(@LoginName) +
                N' WITH PASSWORD = ' + QUOTENAME(@Password, NCHAR(39)) +
                N', CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF;';
            EXEC sys.sp_executesql @Sql;
            """;
        command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = loginName });
        command.Parameters.Add(new SqlParameter("@Password", SqlDbType.NVarChar, 128) { Value = password });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> ServerLoginExistsAsync(
        string adminConnectionString,
        string loginName)
    {
        var builder = new SqlConnectionStringBuilder(adminConnectionString)
        {
            InitialCatalog = "master",
            Pooling = false
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CONVERT(bit, CASE WHEN SUSER_ID(@LoginName) IS NULL THEN 0 ELSE 1 END);";
        command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = loginName });
        return Convert.ToBoolean(await command.ExecuteScalarAsync());
    }

    private static async Task DropServerLoginAsync(
        string adminConnectionString,
        string loginName)
    {
        var builder = new SqlConnectionStringBuilder(adminConnectionString)
        {
            InitialCatalog = "master",
            Pooling = false
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            IF SUSER_ID(@LoginName) IS NOT NULL
            BEGIN
                DECLARE @Sql nvarchar(max) = N'DROP LOGIN ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
            END;
            """;
        command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = loginName });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task EnableSnapshotIsolationAsync(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        var databaseName = builder.InitialCatalog;
        builder.InitialCatalog = "master";
        builder.ApplicationIntent = ApplicationIntent.ReadWrite;
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"ALTER DATABASE [{databaseName.Replace("]", "]]", StringComparison.Ordinal)}] SET ALLOW_SNAPSHOT_ISOLATION ON;";
        command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class LedgerAuditLogin : IAsyncDisposable
    {
        private readonly string _adminConnectionString;
        private bool _disposed;

        private LedgerAuditLogin(
            string adminConnectionString,
            string loginName,
            string targetLoginName,
            string connectionString)
        {
            _adminConnectionString = adminConnectionString;
            LoginName = loginName;
            TargetLoginName = targetLoginName;
            ConnectionString = connectionString;
        }

        public string LoginName { get; }
        public string TargetLoginName { get; }
        public string ConnectionString { get; }

        public static async Task<LedgerAuditLogin> CreateAsync(
            string adminConnectionString,
            string databaseName)
        {
            var loginName = $"coding_agent_ledger_audit_{Guid.NewGuid():N}";
            var targetLoginName = $"coding_agent_ledger_target_{Guid.NewGuid():N}";
            var password = $"Ledger_{Guid.NewGuid():N}!9aA";
            return await CreateAsync(
                adminConnectionString,
                databaseName,
                loginName,
                targetLoginName,
                password);
        }

        public static async Task<LedgerAuditLogin> CreateAsync(
            string adminConnectionString,
            string databaseName,
            string loginName,
            string targetLoginName,
            string password)
        {
            var masterBuilder = new SqlConnectionStringBuilder(adminConnectionString)
            {
                InitialCatalog = "master",
                Pooling = false
            };
            var loginExistedBefore = false;
            var targetLoginExistedBefore = false;

            try
            {
                await using (var masterConnection = new SqlConnection(masterBuilder.ConnectionString))
                {
                    await masterConnection.OpenAsync();
                    await using (var existence = masterConnection.CreateCommand())
                    {
                        existence.CommandText = """
                            SELECT
                                CONVERT(bit, CASE WHEN SUSER_ID(@LoginName) IS NULL THEN 0 ELSE 1 END),
                                CONVERT(bit, CASE WHEN SUSER_ID(@TargetLoginName) IS NULL THEN 0 ELSE 1 END);
                            """;
                        existence.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = loginName });
                        existence.Parameters.Add(new SqlParameter("@TargetLoginName", SqlDbType.NVarChar, 128) { Value = targetLoginName });
                        await using var reader = await existence.ExecuteReaderAsync();
                        if (!await reader.ReadAsync())
                        {
                            throw new InvalidOperationException("SQL Server did not return login existence state.");
                        }

                        loginExistedBefore = reader.GetBoolean(0);
                        targetLoginExistedBefore = reader.GetBoolean(1);
                    }

                    await using var createLogins = masterConnection.CreateCommand();
                    createLogins.CommandText = """
                        DECLARE @Sql nvarchar(max) =
                            N'CREATE LOGIN ' + QUOTENAME(@LoginName) +
                            N' WITH PASSWORD = ' + QUOTENAME(@Password, NCHAR(39)) +
                            N', CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF;' +
                            N'CREATE LOGIN ' + QUOTENAME(@TargetLoginName) +
                            N' WITH PASSWORD = ' + QUOTENAME(@Password, NCHAR(39)) +
                            N', CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF;';
                        EXEC sys.sp_executesql @Sql;
                        """;
                    createLogins.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = loginName });
                    createLogins.Parameters.Add(new SqlParameter("@TargetLoginName", SqlDbType.NVarChar, 128) { Value = targetLoginName });
                    createLogins.Parameters.Add(new SqlParameter("@Password", SqlDbType.NVarChar, 128) { Value = password });
                    await createLogins.ExecuteNonQueryAsync();
                }

                await using var connection = new SqlConnection(adminConnectionString);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    DECLARE @Sql nvarchar(max) =
                        N'CREATE USER ' + QUOTENAME(@LoginName) + N' FOR LOGIN ' + QUOTENAME(@LoginName) + N';' +
                        N'ALTER ROLE [coding_agent_llm_token_ledger_auditor] ADD MEMBER ' + QUOTENAME(@LoginName) + N';';
                    EXEC sys.sp_executesql @Sql;
                    """;
                command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = loginName });
                await command.ExecuteNonQueryAsync();

                var builder = new SqlConnectionStringBuilder(adminConnectionString)
                {
                    InitialCatalog = databaseName,
                    UserID = loginName,
                    Password = password,
                    IntegratedSecurity = false,
                    PersistSecurityInfo = false,
                    Pooling = false,
                    ApplicationName = "CodingAgent.LlmTokenLedgerAudit.IntegrationTests"
                };
                return new LedgerAuditLogin(
                    adminConnectionString,
                    loginName,
                    targetLoginName,
                    builder.ConnectionString);
            }
            catch (Exception provisioningException)
            {
                try
                {
                    await DropAsync(
                        adminConnectionString,
                        loginName,
                        targetLoginName,
                        dropLogin: !loginExistedBefore,
                        dropTargetLogin: !targetLoginExistedBefore);
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException(
                        "Ledger audit test identity provisioning and cleanup both failed.",
                        provisioningException,
                        cleanupException);
                }

                throw;
            }
        }

        public async Task GrantDatabaseViewDefinitionAsync()
        {
            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @Sql nvarchar(max) =
                    N'GRANT VIEW DEFINITION TO ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(
                new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = LoginName });
            await command.ExecuteNonQueryAsync();
        }

        public async Task GrantTargetLoginImpersonationAsync()
        {
            var builder = new SqlConnectionStringBuilder(_adminConnectionString)
            {
                InitialCatalog = "master",
                Pooling = false
            };
            await using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @Sql nvarchar(max) =
                    N'GRANT IMPERSONATE ON LOGIN::' + QUOTENAME(@TargetLoginName) +
                    N' TO ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = LoginName });
            command.Parameters.Add(new SqlParameter("@TargetLoginName", SqlDbType.NVarChar, 128) { Value = TargetLoginName });
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            SqlConnection.ClearAllPools();
            await DropAsync(_adminConnectionString, LoginName, TargetLoginName);
        }

        private static async Task DropAsync(
            string adminConnectionString,
            string loginName,
            string targetLoginName,
            bool dropLogin = true,
            bool dropTargetLogin = true)
        {
            await using (var connection = new SqlConnection(adminConnectionString))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    IF DATABASE_PRINCIPAL_ID(@LoginName) IS NOT NULL
                    BEGIN
                        DECLARE @Sql nvarchar(max) = N'DROP USER ' + QUOTENAME(@LoginName) + N';';
                        EXEC sys.sp_executesql @Sql;
                    END;
                    """;
                command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = loginName });
                await command.ExecuteNonQueryAsync();
            }

            var masterBuilder = new SqlConnectionStringBuilder(adminConnectionString)
            {
                InitialCatalog = "master",
                Pooling = false
            };
            await using var master = new SqlConnection(masterBuilder.ConnectionString);
            await master.OpenAsync();
            await using var drop = master.CreateCommand();
            drop.CommandText = """
                DECLARE @Sql nvarchar(max) = N'';
                IF @DropLogin = 1 AND SUSER_ID(@LoginName) IS NOT NULL
                    SET @Sql += N'DROP LOGIN ' + QUOTENAME(@LoginName) + N';';
                IF @DropTargetLogin = 1 AND SUSER_ID(@TargetLoginName) IS NOT NULL
                    SET @Sql += N'DROP LOGIN ' + QUOTENAME(@TargetLoginName) + N';';
                IF LEN(@Sql) > 0 EXEC sys.sp_executesql @Sql;
                """;
            drop.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = loginName });
            drop.Parameters.Add(new SqlParameter("@TargetLoginName", SqlDbType.NVarChar, 128) { Value = targetLoginName });
            drop.Parameters.Add(new SqlParameter("@DropLogin", SqlDbType.Bit) { Value = dropLogin });
            drop.Parameters.Add(new SqlParameter("@DropTargetLogin", SqlDbType.Bit) { Value = dropTargetLogin });
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class EnvironmentVariableScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _previousValue;

        public EnvironmentVariableScope(string name, string value)
        {
            _name = name;
            _previousValue = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previousValue);
    }
}
