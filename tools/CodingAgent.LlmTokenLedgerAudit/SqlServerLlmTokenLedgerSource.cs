using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace CodingAgent.LlmTokenLedgerAudit;

public sealed class SqlServerLlmTokenLedgerSource : ILlmTokenLedgerSource
{
    internal const string CapabilitySql = """
        SELECT
            DB_NAME() AS DatabaseName,
            database_context.snapshot_isolation_state,
            CONVERT(int, SERVERPROPERTY(N'EngineEdition')) AS EngineEdition,
            ORIGINAL_LOGIN() AS OriginalLogin,
            SUSER_SNAME() AS SessionLogin,
            CONVERT(bit, CASE
                WHEN session_context.security_id IS NOT NULL
                 AND session_context.original_security_id IS NOT NULL
                 AND session_context.security_id = session_context.original_security_id
                    THEN 1
                ELSE 0
            END) AS ServerExecutionContextIsOriginal
        FROM sys.databases AS database_context
        LEFT JOIN sys.dm_exec_sessions AS session_context
            ON session_context.session_id = @@SPID
        WHERE database_context.database_id = DB_ID();
        """;

    // Resolve mixed catalog/permission collations before DISTINCT and ORDER BY without
    // folding case/accent-distinct identities before the ordinal client-side set.
    internal const string PermissionSql = """
        SELECT DISTINCT PermissionIdentity COLLATE Latin1_General_100_BIN2 AS PermissionIdentity
        FROM
        (
            SELECT N'object:agent.AgentRunAttempts:' + permission_name AS PermissionIdentity
            FROM sys.fn_my_permissions(N'agent.AgentRunAttempts', N'OBJECT')
            WHERE permission_name IN (N'ALTER', N'CONTROL', N'DELETE', N'INSERT', N'TAKE OWNERSHIP', N'UPDATE')

            UNION ALL

            SELECT N'object:agent.AgentLlmOperations:' + permission_name
            FROM sys.fn_my_permissions(N'agent.AgentLlmOperations', N'OBJECT')
            WHERE permission_name IN (N'ALTER', N'CONTROL', N'DELETE', N'INSERT', N'TAKE OWNERSHIP', N'UPDATE')

            UNION ALL

            SELECT N'object:agent.AgentLlmDispatchAttempts:' + permission_name
            FROM sys.fn_my_permissions(N'agent.AgentLlmDispatchAttempts', N'OBJECT')
            WHERE permission_name IN (N'ALTER', N'CONTROL', N'DELETE', N'INSERT', N'TAKE OWNERSHIP', N'UPDATE')

            UNION ALL

            SELECT N'object:agent.AgentLlmTokenReservationRecoveries:' + permission_name
            FROM sys.fn_my_permissions(N'agent.AgentLlmTokenReservationRecoveries', N'OBJECT')
            WHERE permission_name IN (N'ALTER', N'CONTROL', N'DELETE', N'INSERT', N'TAKE OWNERSHIP', N'UPDATE')

            UNION ALL

            SELECT N'schema:agent:' + permission_name
            FROM sys.fn_my_permissions(N'agent', N'SCHEMA')
            WHERE permission_name IN (N'ALTER', N'CONTROL', N'DELETE', N'EXECUTE', N'INSERT', N'TAKE OWNERSHIP', N'UPDATE')

            UNION ALL

            SELECT N'object:' + schema_name.name + N'.' + object_name.name + N':EXECUTE'
            FROM sys.objects AS object_name
            INNER JOIN sys.schemas AS schema_name ON schema_name.schema_id = object_name.schema_id
            CROSS APPLY sys.fn_my_permissions(
                QUOTENAME(schema_name.name) + N'.' + QUOTENAME(object_name.name),
                N'OBJECT') AS object_permission
            WHERE schema_name.name = N'agent'
              AND object_permission.permission_name = N'EXECUTE'

            UNION ALL

            SELECT N'database:' + permission_name
            FROM sys.fn_my_permissions(NULL, N'DATABASE')
            WHERE permission_name LIKE N'ALTER%'
               OR permission_name LIKE N'CREATE%'
               OR permission_name LIKE N'EXECUTE%'
               OR permission_name IN
               (
                   N'CONTROL', N'DELETE', N'INSERT', N'TAKE OWNERSHIP', N'UPDATE'
               )

            UNION ALL

            SELECT N'database:IMPERSONATE USER'
            FROM sys.database_principals AS target_principal
            CROSS APPLY sys.fn_my_permissions(
                QUOTENAME(target_principal.name),
                N'USER') AS user_permission
            WHERE target_principal.principal_id <> DATABASE_PRINCIPAL_ID()
              AND target_principal.type IN (N'S', N'U', N'G', N'C', N'K', N'E', N'X')
              AND user_permission.permission_name = N'IMPERSONATE'
        ) AS effective_permissions
        ORDER BY PermissionIdentity;
        """;

    internal const string ServerPermissionSql = """
        SELECT DISTINCT N'server:' + permission_name AS PermissionIdentity
        FROM sys.fn_my_permissions(NULL, N'SERVER')
        WHERE permission_name LIKE N'ALTER%'
           OR permission_name LIKE N'CREATE%'
           OR permission_name LIKE N'EXECUTE%'
           OR permission_name IN
           (
               N'ADMINISTER BULK OPERATIONS', N'CONTROL SERVER', N'EXTERNAL ACCESS ASSEMBLY',
               N'IMPERSONATE ANY LOGIN', N'SHUTDOWN', N'UNSAFE ASSEMBLY'
           )
        ORDER BY PermissionIdentity;
        """;

    internal const string DatabaseMetadataVisibilityPermissionSql = """
        SELECT DISTINCT N'database:' + permission_name AS PermissionIdentity
        FROM sys.fn_my_permissions(NULL, N'DATABASE')
        WHERE permission_name IN
        (
            N'VIEW DEFINITION',
            N'VIEW SECURITY DEFINITION',
            N'VIEW PERFORMANCE DEFINITION',
            N'VIEW CRYPTOGRAPHICALLY SECURED DEFINITION'
        )
        ORDER BY PermissionIdentity;
        """;

    internal const string ServerMetadataVisibilityPermissionSql = """
        SELECT DISTINCT N'server:' + permission_name AS PermissionIdentity
        FROM sys.fn_my_permissions(NULL, N'SERVER')
        WHERE permission_name IN
        (
            N'VIEW ANY DEFINITION',
            N'VIEW ANY SECURITY DEFINITION',
            N'VIEW ANY PERFORMANCE DEFINITION',
            N'VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION'
        )
        ORDER BY PermissionIdentity;
        """;

    internal const string ServerLoginImpersonationPermissionSql = """
        SELECT DISTINCT N'server:IMPERSONATE LOGIN' AS PermissionIdentity
        FROM sys.server_principals AS target_principal
        CROSS APPLY sys.fn_my_permissions(
            QUOTENAME(target_principal.name),
            N'LOGIN') AS login_permission
        WHERE target_principal.name <> SUSER_SNAME()
          AND target_principal.type IN (N'S', N'U', N'G', N'C', N'K', N'E', N'X')
          AND login_permission.permission_name = N'IMPERSONATE';
        """;

    private const string CapturedAtSql = "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00');";

    private const string RunAttemptSql = """
        SELECT TOP (@ReadLimit)
            RunAttemptId,
            Status,
            MaxLlmDispatches,
            AuthorizedLlmDispatches,
            LlmTokenAccountingVersion,
            MaxLlmInputTokens,
            MaxLlmOutputTokens,
            MaxLlmTotalTokens,
            ReservedLlmInputTokens,
            ReservedLlmOutputTokens,
            ReservedLlmTotalTokens,
            ConsumedLlmInputTokens,
            ConsumedLlmOutputTokens,
            ConsumedLlmTotalTokens,
            DeadlineAt,
            FencingToken
        FROM agent.AgentRunAttempts
        ORDER BY RunAttemptId;
        """;

    private const string OperationSql = """
        SELECT TOP (@ReadLimit)
            operation.OperationId,
            operation.RunAttemptId,
            CAST(CASE WHEN run_attempt.RunAttemptId IS NULL THEN 0 ELSE 1 END AS bit) AS RunAttemptExists,
            operation.Status,
            operation.AuthorizedDispatches,
            operation.WinnerDispatchNo,
            operation.HandlerVersion,
            operation.InputHash,
            operation.FailureClass,
            operation.ErrorCode,
            operation.LastFencingToken
        FROM agent.AgentLlmOperations AS operation
        LEFT JOIN agent.AgentRunAttempts AS run_attempt
            ON run_attempt.RunAttemptId = operation.RunAttemptId
        ORDER BY operation.OperationId;
        """;

    private const string DispatchSql = """
        SELECT TOP (@ReadLimit)
            dispatch.OperationId,
            dispatch.DispatchNo,
            operation.RunAttemptId,
            CAST(CASE WHEN operation.OperationId IS NULL THEN 0 ELSE 1 END AS bit) AS OperationExists,
            CAST(CASE WHEN run_attempt.RunAttemptId IS NULL THEN 0 ELSE 1 END AS bit) AS RunAttemptExists,
            dispatch.Status,
            dispatch.LlmTokenAccountingVersion,
            dispatch.TokenAccountingState,
            dispatch.ReservedInputTokens,
            dispatch.ReservedOutputTokens,
            dispatch.ReservedTotalTokens,
            dispatch.InputTokens,
            dispatch.OutputTokens,
            dispatch.TotalTokens,
            dispatch.TokenUsageSettledAt,
            dispatch.AuthorizedAt,
            dispatch.RequestHash,
            dispatch.FailureClass,
            dispatch.ErrorCode,
            dispatch.LastFencingToken
        FROM agent.AgentLlmDispatchAttempts AS dispatch
        LEFT JOIN agent.AgentLlmOperations AS operation
            ON operation.OperationId = dispatch.OperationId
        LEFT JOIN agent.AgentRunAttempts AS run_attempt
            ON run_attempt.RunAttemptId = operation.RunAttemptId
        ORDER BY dispatch.OperationId, dispatch.DispatchNo;
        """;

    private const string RecoverySql = """
        SELECT TOP (@ReadLimit)
            RecoveryId,
            RunAttemptId,
            OperationId,
            DispatchNo,
            RecoveryContractVersion,
            HandlerVersion,
            OperationInputHash,
            RequestHash,
            ExpectedRunAttemptFencingToken,
            ExpectedDispatchFencingToken,
            ReservedInputTokens,
            ReservedOutputTokens,
            ReservedTotalTokens,
            RunReservedInputTokensBefore,
            RunReservedOutputTokensBefore,
            RunReservedTotalTokensBefore,
            RunReservedInputTokensAfter,
            RunReservedOutputTokensAfter,
            RunReservedTotalTokensAfter,
            FailureClass,
            ErrorCode,
            ApprovalEvidenceSha256,
            ChangeTicketSha256,
            ActorSha256,
            ApprovalIssuedAt,
            ApprovalExpiresAt,
            AppliedAt
        FROM agent.AgentLlmTokenReservationRecoveries
        ORDER BY RecoveryId;
        """;

    public async Task<LlmTokenLedgerSourceSnapshot> ReadAsync(
        string connectionStringEnvironmentVariable,
        int commandTimeoutSeconds,
        int maximumRowsPerResultSet,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connectionStringEnvironmentVariable))
            throw new ArgumentException("A connection-string environment variable is required.", nameof(connectionStringEnvironmentVariable));
        if (commandTimeoutSeconds is < 1 or > 600)
            throw new ArgumentOutOfRangeException(nameof(commandTimeoutSeconds));
        if (maximumRowsPerResultSet is < 1 or > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(maximumRowsPerResultSet));

        var rawConnectionString = Environment.GetEnvironmentVariable(connectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(rawConnectionString))
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.MissingConnectionString);
        }

        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(rawConnectionString)
            {
                ApplicationIntent = ApplicationIntent.ReadOnly
            };
        }
        catch (ArgumentException exception)
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.InvalidConnectionString,
                exception);
        }

        try
        {
            await using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken);

            return await ReadOpenConnectionAsync(
                connection,
                commandTimeoutSeconds,
                maximumRowsPerResultSet,
                cancellationToken);
        }
        catch (LlmTokenLedgerSourceException)
        {
            throw;
        }
        catch (LlmTokenLedgerLimitExceededException)
        {
            throw;
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or DbException)
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.QueryFailed,
                exception);
        }
    }

    private static async Task<LlmTokenLedgerSourceSnapshot> ReadOpenConnectionAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        int maximumRowsPerResultSet,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State != ConnectionState.Open)
            throw new ArgumentException("An open SQL connection is required.", nameof(connection));

        var capability = await ReadCapabilityAsync(
            connection,
            commandTimeoutSeconds,
            cancellationToken);
        ValidateInitialServerExecutionContext(capability);
        if (capability.SnapshotIsolationState != 1)
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.SnapshotIsolationUnavailable);
        }

        var supportsLoginSecurablePermissionScan =
            SupportsLoginSecurablePermissionScan(capability.EngineEdition);
        var permissionSnapshot = await ReadPermissionsAsync(
            connection,
            commandTimeoutSeconds,
            supportsLoginSecurablePermissionScan,
            cancellationToken);
        ValidateNoBroadMetadataVisibilityPermissions(
            permissionSnapshot.BroadMetadataVisibilityPermissions);

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Snapshot,
            cancellationToken);
        try
        {
            var capturedAtUtc = await ReadCapturedAtAsync(
                connection,
                transaction,
                commandTimeoutSeconds,
                cancellationToken);
            var readLimit = checked(maximumRowsPerResultSet + 1);
            var runAttempts = await ReadRunAttemptsAsync(
                connection,
                transaction,
                commandTimeoutSeconds,
                readLimit,
                maximumRowsPerResultSet,
                cancellationToken);
            var operations = await ReadOperationsAsync(
                connection,
                transaction,
                commandTimeoutSeconds,
                readLimit,
                maximumRowsPerResultSet,
                cancellationToken);
            var dispatches = await ReadDispatchesAsync(
                connection,
                transaction,
                commandTimeoutSeconds,
                readLimit,
                maximumRowsPerResultSet,
                cancellationToken);
            var recoveries = await ReadRecoveriesAsync(
                connection,
                transaction,
                commandTimeoutSeconds,
                readLimit,
                maximumRowsPerResultSet,
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            var capabilityAfterRead = await ReadCapabilityAsync(
                connection,
                commandTimeoutSeconds,
                cancellationToken);
            ValidateSourceContextUnchanged(capability, capabilityAfterRead);

            var permissionSnapshotAfterRead = await ReadPermissionsAsync(
                connection,
                commandTimeoutSeconds,
                supportsLoginSecurablePermissionScan,
                cancellationToken);
            ValidateNoBroadMetadataVisibilityPermissions(
                permissionSnapshotAfterRead.BroadMetadataVisibilityPermissions);
            if (!permissionSnapshot.EffectiveMutationPermissions.SequenceEqual(
                    permissionSnapshotAfterRead.EffectiveMutationPermissions,
                    StringComparer.Ordinal))
            {
                throw new LlmTokenLedgerSourceException(
                    LlmTokenLedgerSourceFailureCode.PermissionSetChangedDuringRead);
            }

            return new LlmTokenLedgerSourceSnapshot(
                capturedAtUtc,
                capability.DatabaseName,
                new LlmTokenLedgerPermissionSnapshot(permissionSnapshot.EffectiveMutationPermissions),
                runAttempts,
                operations,
                dispatches,
                recoveries);
        }
        catch
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch
            {
            }
            throw;
        }
    }

    private static async Task<SqlServerLlmTokenLedgerSourceCapability> ReadCapabilityAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, null, CapabilitySql, commandTimeoutSeconds);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) ||
            reader.IsDBNull(0) ||
            reader.IsDBNull(1) ||
            reader.IsDBNull(2))
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.InvalidSourceShape);
        }

        SqlServerLlmTokenLedgerSourceCapability capability;
        try
        {
            capability = new SqlServerLlmTokenLedgerSourceCapability(
                reader.GetString(0),
                reader.GetByte(1),
                reader.GetInt32(2),
                GetNullableString(reader, 3),
                GetNullableString(reader, 4),
                GetNullableBoolean(reader, 5));
        }
        catch (Exception exception) when (IsReaderShapeFailure(exception))
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.InvalidSourceShape,
                exception);
        }

        if (await reader.ReadAsync(cancellationToken))
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.InvalidSourceShape);
        }

        return capability;
    }

    internal static void ValidateInitialServerExecutionContext(
        SqlServerLlmTokenLedgerSourceCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        if (!HasUnimpersonatedServerExecutionContext(capability))
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.ImpersonatedServerExecutionContext);
        }
    }

    internal static void ValidateSourceContextUnchanged(
        SqlServerLlmTokenLedgerSourceCapability beforeRead,
        SqlServerLlmTokenLedgerSourceCapability afterRead)
    {
        ArgumentNullException.ThrowIfNull(beforeRead);
        ArgumentNullException.ThrowIfNull(afterRead);
        if (!HasUnimpersonatedServerExecutionContext(afterRead) || beforeRead != afterRead)
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.SourceContextChangedDuringRead);
        }
    }

    private static bool HasUnimpersonatedServerExecutionContext(
        SqlServerLlmTokenLedgerSourceCapability capability) =>
        !string.IsNullOrWhiteSpace(capability.OriginalLogin) &&
        !string.IsNullOrWhiteSpace(capability.SessionLogin) &&
        capability.ServerExecutionContextIsOriginal is true;

    internal static bool SupportsLoginSecurablePermissionScan(int engineEdition) =>
        engineEdition switch
        {
            1 or 2 or 3 or 4 or 8 => true,
            5 => false,
            _ => throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.UnsupportedEngineEdition)
        };

    private static async Task<SqlServerLlmTokenLedgerPermissionSnapshot> ReadPermissionsAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        bool supportsLoginSecurablePermissionScan,
        CancellationToken cancellationToken)
    {
        var effectiveMutationPermissions = new SortedSet<string>(StringComparer.Ordinal);
        var broadMetadataVisibilityPermissions = new SortedSet<string>(StringComparer.Ordinal);
        await AddPermissionsAsync(
            connection,
            PermissionSql,
            commandTimeoutSeconds,
            effectiveMutationPermissions,
            cancellationToken);
        await AddPermissionsAsync(
            connection,
            DatabaseMetadataVisibilityPermissionSql,
            commandTimeoutSeconds,
            broadMetadataVisibilityPermissions,
            cancellationToken);
        if (supportsLoginSecurablePermissionScan)
        {
            await AddPermissionsAsync(
                connection,
                ServerPermissionSql,
                commandTimeoutSeconds,
                effectiveMutationPermissions,
                cancellationToken);
            await AddPermissionsAsync(
                connection,
                ServerLoginImpersonationPermissionSql,
                commandTimeoutSeconds,
                effectiveMutationPermissions,
                cancellationToken);
            await AddPermissionsAsync(
                connection,
                ServerMetadataVisibilityPermissionSql,
                commandTimeoutSeconds,
                broadMetadataVisibilityPermissions,
                cancellationToken);
        }
        return new SqlServerLlmTokenLedgerPermissionSnapshot(
            effectiveMutationPermissions.ToArray(),
            broadMetadataVisibilityPermissions.ToArray());
    }

    internal static void ValidateNoBroadMetadataVisibilityPermissions(
        IReadOnlyCollection<string> permissions)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        if (permissions.Count != 0)
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.ExcessiveMetadataVisibilityPermissions);
        }
    }

    private static async Task AddPermissionsAsync(
        SqlConnection connection,
        string commandText,
        int commandTimeoutSeconds,
        ISet<string> permissions,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, null, commandText, commandTimeoutSeconds);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(0))
            {
                throw new LlmTokenLedgerSourceException(
                    LlmTokenLedgerSourceFailureCode.InvalidSourceShape);
            }
            permissions.Add(reader.GetString(0));
        }
    }

    private static async Task<DateTimeOffset> ReadCapturedAtAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, CapturedAtSql, commandTimeoutSeconds);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is not DateTimeOffset capturedAtUtc)
        {
            throw new LlmTokenLedgerSourceException(
                LlmTokenLedgerSourceFailureCode.InvalidSourceShape);
        }
        return capturedAtUtc.ToUniversalTime();
    }

    private static async Task<IReadOnlyList<LlmTokenLedgerRunAttemptRecord>> ReadRunAttemptsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        int commandTimeoutSeconds,
        int readLimit,
        int maximumRows,
        CancellationToken cancellationToken)
    {
        var rows = new List<LlmTokenLedgerRunAttemptRecord>();
        await using var command = CreateBoundedCommand(
            connection,
            transaction,
            RunAttemptSql,
            commandTimeoutSeconds,
            readLimit);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count >= maximumRows)
                throw new LlmTokenLedgerLimitExceededException("run-attempt", maximumRows);
            try
            {
                rows.Add(new LlmTokenLedgerRunAttemptRecord(
                    reader.GetGuid(0),
                    reader.GetByte(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.GetInt16(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    reader.GetInt64(7),
                    reader.GetInt64(8),
                    reader.GetInt64(9),
                    reader.GetInt64(10),
                    reader.GetInt64(11),
                    reader.GetInt64(12),
                    reader.GetInt64(13),
                    reader.GetFieldValue<DateTimeOffset>(14),
                    reader.GetInt64(15)));
            }
            catch (Exception exception) when (IsReaderShapeFailure(exception))
            {
                throw new LlmTokenLedgerSourceException(
                    LlmTokenLedgerSourceFailureCode.InvalidSourceShape,
                    exception);
            }
        }
        return rows;
    }

    private static async Task<IReadOnlyList<LlmTokenLedgerOperationRecord>> ReadOperationsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        int commandTimeoutSeconds,
        int readLimit,
        int maximumRows,
        CancellationToken cancellationToken)
    {
        var rows = new List<LlmTokenLedgerOperationRecord>();
        await using var command = CreateBoundedCommand(
            connection,
            transaction,
            OperationSql,
            commandTimeoutSeconds,
            readLimit);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count >= maximumRows)
                throw new LlmTokenLedgerLimitExceededException("LLM-operation", maximumRows);
            try
            {
                rows.Add(new LlmTokenLedgerOperationRecord(
                    reader.GetGuid(0),
                    reader.IsDBNull(1) ? null : reader.GetGuid(1),
                    reader.GetBoolean(2),
                    reader.GetByte(3),
                    reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    GetNullableString(reader, 8),
                    GetNullableString(reader, 9),
                    reader.GetInt64(10)));
            }
            catch (Exception exception) when (IsReaderShapeFailure(exception))
            {
                throw new LlmTokenLedgerSourceException(
                    LlmTokenLedgerSourceFailureCode.InvalidSourceShape,
                    exception);
            }
        }
        return rows;
    }

    private static async Task<IReadOnlyList<LlmTokenLedgerDispatchRecord>> ReadDispatchesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        int commandTimeoutSeconds,
        int readLimit,
        int maximumRows,
        CancellationToken cancellationToken)
    {
        var rows = new List<LlmTokenLedgerDispatchRecord>();
        await using var command = CreateBoundedCommand(
            connection,
            transaction,
            DispatchSql,
            commandTimeoutSeconds,
            readLimit);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count >= maximumRows)
                throw new LlmTokenLedgerLimitExceededException("LLM-dispatch", maximumRows);
            try
            {
                rows.Add(new LlmTokenLedgerDispatchRecord(
                    reader.GetGuid(0),
                    reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.GetBoolean(3),
                    reader.GetBoolean(4),
                    reader.GetByte(5),
                    reader.GetInt16(6),
                    GetNullableByte(reader, 7),
                    GetNullableInt64(reader, 8),
                    GetNullableInt64(reader, 9),
                    GetNullableInt64(reader, 10),
                    GetNullableInt64(reader, 11),
                    GetNullableInt64(reader, 12),
                    GetNullableInt64(reader, 13),
                    GetNullableDateTimeOffset(reader, 14),
                    reader.GetFieldValue<DateTimeOffset>(15),
                    reader.GetString(16),
                    GetNullableString(reader, 17),
                    GetNullableString(reader, 18),
                    reader.GetInt64(19)));
            }
            catch (Exception exception) when (IsReaderShapeFailure(exception))
            {
                throw new LlmTokenLedgerSourceException(
                    LlmTokenLedgerSourceFailureCode.InvalidSourceShape,
                    exception);
            }
        }
        return rows;
    }



    private static async Task<IReadOnlyList<LlmTokenReservationRecoveryRecord>> ReadRecoveriesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        int commandTimeoutSeconds,
        int readLimit,
        int maximumRows,
        CancellationToken cancellationToken)
    {
        var rows = new List<LlmTokenReservationRecoveryRecord>();
        await using var command = CreateBoundedCommand(
            connection,
            transaction,
            RecoverySql,
            commandTimeoutSeconds,
            readLimit);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count >= maximumRows)
                throw new LlmTokenLedgerLimitExceededException("token-reservation-recovery", maximumRows);
            try
            {
                rows.Add(new LlmTokenReservationRecoveryRecord(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetGuid(2),
                    reader.GetInt32(3),
                    reader.GetInt16(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    reader.GetInt64(8),
                    reader.GetInt64(9),
                    reader.GetInt64(10),
                    reader.GetInt64(11),
                    reader.GetInt64(12),
                    reader.GetInt64(13),
                    reader.GetInt64(14),
                    reader.GetInt64(15),
                    reader.GetInt64(16),
                    reader.GetInt64(17),
                    reader.GetInt64(18),
                    reader.GetString(19),
                    reader.GetString(20),
                    reader.GetString(21),
                    reader.GetString(22),
                    reader.GetString(23),
                    reader.GetFieldValue<DateTimeOffset>(24),
                    reader.GetFieldValue<DateTimeOffset>(25),
                    reader.GetFieldValue<DateTimeOffset>(26)));
            }
            catch (Exception exception) when (IsReaderShapeFailure(exception))
            {
                throw new LlmTokenLedgerSourceException(
                    LlmTokenLedgerSourceFailureCode.InvalidSourceShape,
                    exception);
            }
        }
        return rows;
    }

    private static SqlCommand CreateBoundedCommand(
        SqlConnection connection,
        SqlTransaction transaction,
        string commandText,
        int commandTimeoutSeconds,
        int readLimit)
    {
        var command = CreateCommand(connection, transaction, commandText, commandTimeoutSeconds);
        command.Parameters.Add(new SqlParameter("@ReadLimit", SqlDbType.Int) { Value = readLimit });
        return command;
    }

    private static SqlCommand CreateCommand(
        SqlConnection connection,
        SqlTransaction? transaction,
        string commandText,
        int commandTimeoutSeconds) =>
        new(commandText, connection, transaction)
        {
            CommandType = CommandType.Text,
            CommandTimeout = commandTimeoutSeconds
        };

    private static byte? GetNullableByte(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetByte(ordinal);

    private static bool? GetNullableBoolean(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetBoolean(ordinal);

    private static long? GetNullableInt64(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static string? GetNullableString(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? GetNullableDateTimeOffset(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);

    private static bool IsReaderShapeFailure(Exception exception) =>
        exception is InvalidCastException or IndexOutOfRangeException or ArgumentOutOfRangeException;
}

internal sealed record SqlServerLlmTokenLedgerPermissionSnapshot(
    IReadOnlyList<string> EffectiveMutationPermissions,
    IReadOnlyList<string> BroadMetadataVisibilityPermissions);

internal sealed record SqlServerLlmTokenLedgerSourceCapability(
    string DatabaseName,
    byte SnapshotIsolationState,
    int EngineEdition,
    string? OriginalLogin,
    string? SessionLogin,
    bool? ServerExecutionContextIsOriginal);
