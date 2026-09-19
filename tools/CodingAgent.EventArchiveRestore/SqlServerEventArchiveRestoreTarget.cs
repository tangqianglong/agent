using System.Data;
using System.Text.Json;
using CodingAgent.Domain.Models;
using CodingAgent.EventArchive;
using Microsoft.Data.SqlClient;

namespace CodingAgent.EventArchiveRestore;

internal sealed class SqlServerEventArchiveRestoreTarget : IEventArchiveRestoreTarget
{
    private const string ApplicationName = "CodingAgent.EventArchiveRestore";
    internal const string PermissionValidationSql = """
        DECLARE @RequiredRole sysname =
            CASE WHEN @RecoveryReadOnly = 1
                THEN N'coding_agent_event_archive_restore_recovery'
                ELSE N'coding_agent_event_archive_restore'
            END;
        DECLARE @EngineEdition int = TRY_CONVERT(int, SERVERPROPERTY(N'EngineEdition'));

        IF @EngineEdition IS NULL OR @EngineEdition NOT IN (1, 2, 3, 4, 5, 8)
            THROW 51214, 'The SQL Server engine edition is unsupported for restore permission validation.', 1;

        IF ORIGINAL_LOGIN() IS NULL OR SUSER_SNAME() IS NULL OR NOT EXISTS
        (
            SELECT 1
            FROM sys.dm_exec_sessions AS session_context
            WHERE session_context.session_id = @@SPID
              AND session_context.security_id IS NOT NULL
              AND session_context.original_security_id IS NOT NULL
              AND session_context.security_id = session_context.original_security_id
        )
            THROW 51215, 'An impersonated server execution context cannot be used for restore.', 1;

        IF EXISTS
        (
            SELECT 1
            FROM
            (
                VALUES
                    (N'agent.EventArchiveRestoreTarget', N'INSERT', CONVERT(bit, 0)),
                    (N'agent.EventArchiveRestoreTarget', N'UPDATE', CONVERT(bit, 0)),
                    (N'agent.AgentJobs', N'UPDATE', CONVERT(bit, 0)),
                    (N'agent.AgentJobEvents', N'UPDATE', CONVERT(bit, 0)),
                    (N'agent.AgentJobs', N'INSERT', CONVERT(bit, 1)),
                    (N'agent.AgentJobEvents', N'INSERT', CONVERT(bit, 1))
            ) AS checks(ObjectName, PermissionName, RecoveryOnly)
            INNER JOIN sys.columns AS column_info
                ON column_info.object_id = OBJECT_ID(checks.ObjectName, N'U')
            WHERE (checks.RecoveryOnly = 0 OR @RecoveryReadOnly = 1)
              AND HAS_PERMS_BY_NAME(
                    checks.ObjectName,
                    N'OBJECT',
                    checks.PermissionName,
                    column_info.name,
                    N'COLUMN') = 1
        )
        BEGIN
            IF @RecoveryReadOnly = 1
                THROW 51210, 'The evidence-recovery identity has prohibited column-level target mutation permission.', 1;
            THROW 51206, 'The restore identity has prohibited column-level target mutation permission.', 1;
        END;

        IF EXISTS
        (
            SELECT 1
            FROM sys.database_permissions AS permissions
            INNER JOIN sys.user_token AS tokens
                ON tokens.principal_id = permissions.grantee_principal_id
            INNER JOIN sys.database_principals AS target_principal
                ON permissions.class = 4
               AND target_principal.principal_id = permissions.major_id
            WHERE permissions.permission_name IN
                  (N'IMPERSONATE', N'CONTROL', N'ALTER', N'TAKE OWNERSHIP')
              AND target_principal.principal_id <> DATABASE_PRINCIPAL_ID()
              AND target_principal.type IN (N'S', N'U', N'G', N'C', N'K', N'E', N'X')
              AND HAS_PERMS_BY_NAME(target_principal.name, N'USER', N'IMPERSONATE') = 1
        )
        BEGIN
            IF @RecoveryReadOnly = 1
                THROW 51211, 'The evidence-recovery identity has prohibited IMPERSONATE on a database user.', 1;
            THROW 51206, 'The restore identity has prohibited IMPERSONATE on a database user.', 1;
        END;

        IF @EngineEdition IN (1, 2, 3, 4, 8)
        BEGIN
            IF EXISTS
            (
                SELECT 1
                FROM sys.server_principals AS target_principal
                CROSS APPLY sys.fn_my_permissions(
                    QUOTENAME(target_principal.name),
                    N'LOGIN') AS login_permission
                WHERE target_principal.name <> SUSER_SNAME()
                  AND target_principal.type IN (N'S', N'U', N'G', N'C', N'K', N'E', N'X')
                  AND login_permission.permission_name = N'IMPERSONATE'
            )
            BEGIN
                IF @RecoveryReadOnly = 1
                    THROW 51211, 'The evidence-recovery identity has prohibited IMPERSONATE on a server login.', 1;
                THROW 51206, 'The restore identity has prohibited IMPERSONATE on a server login.', 1;
            END;
        END;

        IF EXISTS
        (
            SELECT 1
            FROM sys.fn_my_permissions(NULL, N'DATABASE') AS database_permission
            WHERE database_permission.permission_name IN
            (
                N'ALTER', N'ALTER ANY ROLE', N'ALTER ANY SCHEMA', N'ALTER ANY USER',
                N'CONTROL', N'CREATE FUNCTION', N'CREATE PROCEDURE', N'CREATE ROLE',
                N'CREATE TABLE', N'CREATE USER', N'CREATE VIEW', N'DELETE', N'EXECUTE',
                N'INSERT', N'SELECT', N'TAKE OWNERSHIP', N'UPDATE',
                N'VIEW DEFINITION', N'VIEW SECURITY DEFINITION',
                N'VIEW PERFORMANCE DEFINITION', N'VIEW CRYPTOGRAPHICALLY SECURED DEFINITION'
            )
        ) OR EXISTS
        (
            SELECT 1
            FROM sys.fn_my_permissions(N'agent', N'SCHEMA') AS schema_permission
            WHERE schema_permission.permission_name IN
                (N'ALTER', N'CONTROL', N'DELETE', N'EXECUTE', N'INSERT', N'SELECT', N'TAKE OWNERSHIP', N'UPDATE')
        ) OR EXISTS
        (
            SELECT 1
            FROM sys.objects AS object_name
            INNER JOIN sys.schemas AS schema_name
                ON schema_name.schema_id = object_name.schema_id
            CROSS APPLY sys.fn_my_permissions(
                QUOTENAME(schema_name.name) + N'.' + QUOTENAME(object_name.name),
                N'OBJECT') AS object_permission
            WHERE schema_name.name = N'agent'
              AND object_permission.permission_name = N'EXECUTE'
        ) OR
        (
            @EngineEdition IN (1, 2, 3, 4, 8) AND EXISTS
            (
                SELECT 1
                FROM sys.fn_my_permissions(NULL, N'SERVER') AS server_permission
                WHERE server_permission.permission_name IN
                (
                    N'ALTER ANY LOGIN', N'ALTER ANY SERVER ROLE', N'CONTROL SERVER',
                    N'IMPERSONATE ANY LOGIN', N'VIEW ANY DEFINITION',
                    N'VIEW ANY SECURITY DEFINITION', N'VIEW ANY PERFORMANCE DEFINITION',
                    N'VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION'
                )
            )
        )
        BEGIN
            IF @RecoveryReadOnly = 1
                THROW 51211, 'The restore or evidence-recovery identity has prohibited privilege-management permission.', 1;
            THROW 51206, 'The restore identity has prohibited mutation or privilege-management permission.', 1;
        END;

        IF IS_ROLEMEMBER(@RequiredRole) IS NULL OR IS_ROLEMEMBER(@RequiredRole) <> 1
            THROW 51212, 'The restore identity is not a member of the required isolated database role.', 1;

        IF EXISTS
        (
            SELECT 1
            FROM sys.user_token AS tokens
            INNER JOIN sys.database_principals AS principals
                ON principals.principal_id = tokens.principal_id
            WHERE principals.type = N'R'
              AND principals.name NOT IN (N'public', @RequiredRole)
        )
            THROW 51213, 'The restore identity belongs to an additional database role.', 1;

        """;
    private readonly string _connectionString;
    private readonly string _expectedDatabase;
    private readonly string _markerSha256;
    private readonly int _timeoutSeconds;
    private readonly int _maximumJobs;
    private readonly int _maximumEventsPerJob;
    private readonly bool _recoveryReadOnly;
    private SqlConnection? _connection;
    private SqlTransaction? _transaction;
    private int _expectedJobs;
    private long _expectedEvents;
    private bool _committed;

    public SqlServerEventArchiveRestoreTarget(
        string connectionString,
        string expectedDatabase,
        string markerSha256,
        int timeoutSeconds,
        int maximumJobs,
        int maximumEventsPerJob,
        bool recoveryReadOnly,
        byte[] evidenceKey)
    {
        if (string.IsNullOrWhiteSpace(expectedDatabase) || expectedDatabase.Length > 128 ||
            expectedDatabase.Contains('\0', StringComparison.Ordinal))
        {
            throw new EventArchiveReadWriteException("The expected SQL restore database name is invalid.");
        }
        if (!IsUpperSha256(markerSha256))
            throw new EventArchiveReadWriteException("The SQL restore target marker must be an uppercase SHA-256 digest.");
        if (timeoutSeconds is < 1 or > 600)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
        if (maximumJobs <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumJobs));
        if (maximumEventsPerJob <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumEventsPerJob));

        _expectedDatabase = expectedDatabase;
        _markerSha256 = markerSha256;
        _timeoutSeconds = timeoutSeconds;
        _maximumJobs = maximumJobs;
        _maximumEventsPerJob = maximumEventsPerJob;
        _recoveryReadOnly = recoveryReadOnly;
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString)
            {
                ApplicationIntent = recoveryReadOnly
                    ? ApplicationIntent.ReadOnly
                    : ApplicationIntent.ReadWrite,
                ApplicationName = recoveryReadOnly
                    ? $"{ApplicationName}.EvidenceRecovery"
                    : ApplicationName,
                InitialCatalog = expectedDatabase
            };
            if (string.IsNullOrWhiteSpace(builder.DataSource))
                throw new ArgumentException("A SQL data source is required.", nameof(connectionString));
            _connectionString = builder.ConnectionString;
            IdentityHmacSha256 = EventArchiveRestoreCrypto.ComputeTargetIdentity(
                evidenceKey,
                $"sqlserver\0{builder.DataSource}\0{expectedDatabase}");
        }
        catch (ArgumentException exception)
        {
            throw new EventArchiveReadWriteException(
                "The SQL connection string from the configured environment variable is invalid.",
                exception);
        }
    }

    public EventArchiveRestoreTargetProvider Provider => EventArchiveRestoreTargetProvider.SqlServer;
    public string IdentityHmacSha256 { get; }
    public string IntentMarkerSha256 => _markerSha256;
    public bool Transactional => true;
    public bool AtomicPublish => false;

    public async Task InitializeAsync(EventArchiveManifest manifest, CancellationToken cancellationToken)
    {
        if (_recoveryReadOnly)
            throw new InvalidOperationException("A read-only SQL recovery target cannot be initialized for restore.");
        if (_connection is not null)
            throw new InvalidOperationException("The SQL restore target is already initialized.");
        if (!string.Equals(manifest.Provider, "SqlServer", StringComparison.Ordinal))
        {
            throw new EventArchiveIntegrityException(
                "A SQL Server restore target accepts only SQL Server-provider archives so UpdatedAt eligibility remains authoritative.");
        }
        _expectedJobs = manifest.Content.Jobs;
        _expectedEvents = manifest.Content.Events;
        if (_expectedJobs > _maximumJobs)
            throw new EventArchiveIntegrityException("The archive exceeds the configured SQL restore Job limit.");

        try
        {
            _connection = new SqlConnection(_connectionString);
            await _connection.OpenAsync(cancellationToken);
            if (!string.Equals(_connection.Database, _expectedDatabase, StringComparison.Ordinal))
                throw new EventArchiveIntegrityException("The connected SQL database does not match --expected-database.");
            _transaction = (SqlTransaction)await _connection.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken);
            await ValidateAndLockEmptyTargetAsync(cancellationToken);
        }
        catch (SqlException exception)
        {
            await RollbackAndCloseAsync();
            throw CreateSqlFailure("initialization", exception);
        }
        catch
        {
            await RollbackAndCloseAsync();
            throw;
        }
    }

    public async Task WriteAsync(EventArchiveEnvelope envelope, CancellationToken cancellationToken)
    {
        if (_recoveryReadOnly)
            throw new InvalidOperationException("A read-only SQL recovery target cannot write rows.");
        var connection = RequireConnection();
        var transaction = RequireTransaction();
        var snapshot = envelope.Snapshot;
        if (snapshot.Job.NextAttemptAt is not null)
        {
            throw new EventArchiveIntegrityException(
                "A terminal SQL restore Job must not contain a retry eligibility timestamp.");
        }

        try
        {
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandTimeout = _timeoutSeconds;
                command.CommandText = """
                    INSERT INTO agent.AgentJobs
                    (
                        JobId, TenantIdSha256, PrincipalIdSha256,
                        Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                        NextAttemptAt, LeaseOwner, LeaseExpiresAt, FencingToken,
                        IdempotencyKeyHash, IdempotencyRequestHash,
                        DeploymentRouteSchemaVersion, DeploymentRouteSha256
                    )
                    VALUES
                    (
                        @JobId, @TenantIdSha256, @PrincipalIdSha256,
                        @Status, @Payload, @CreatedAt, @UpdatedAt, @CancellationRequested,
                        NULL, NULL, NULL, 0,
                        @IdempotencyKeyHash, @IdempotencyRequestHash,
                        NULL, NULL
                    );
                    """;
                AddJobParameters(command, envelope);
                if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new EventArchiveIntegrityException("A restored SQL Job insert affected an unexpected row count.");
            }

            foreach (var jobEvent in snapshot.Events.OrderBy(item => item.Sequence))
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandTimeout = _timeoutSeconds;
                command.CommandText = """
                    INSERT INTO agent.AgentJobEvents(JobId, Sequence, Payload, CreatedAt)
                    VALUES(@JobId, @Sequence, @Payload, @CreatedAt);
                    """;
                command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
                {
                    Value = snapshot.Job.JobId
                });
                command.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.BigInt)
                {
                    Value = jobEvent.Sequence
                });
                command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1)
                {
                    Value = JsonSerializer.Serialize(jobEvent, EventArchiveJson.CreatePersistenceOptions())
                });
                command.Parameters.Add(new SqlParameter("@CreatedAt", SqlDbType.DateTimeOffset)
                {
                    Value = jobEvent.Progress.Timestamp
                });
                if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new EventArchiveIntegrityException(
                        "A restored SQL Event insert affected an unexpected row count.");
                }
            }
        }
        catch (SqlException exception)
        {
            throw CreateSqlFailure("write", exception);
        }
    }

    public async Task<EventArchiveRestoreTargetReadback> ReadBackAsync(
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        if (_recoveryReadOnly)
            throw new InvalidOperationException("A read-only SQL recovery target has no pre-commit readback.");
        var connection = RequireConnection();
        var transaction = RequireTransaction();
        try
        {
            return await ReadTargetAsync(
                connection,
                transaction,
                _expectedJobs,
                _expectedEvents,
                evidenceKey,
                cancellationToken);
        }
        catch (SqlException exception)
        {
            throw CreateSqlFailure("readback", exception);
        }
    }

    public async Task<EventArchiveRestoreTargetReadback> ReadCommittedAsync(
        EventArchiveManifest manifest,
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(manifest.Provider, "SqlServer", StringComparison.Ordinal))
        {
            throw new EventArchiveIntegrityException(
                "A SQL Server committed-target readback accepts only SQL Server-provider archives.");
        }
        if (manifest.Content.Jobs > _maximumJobs)
            throw new EventArchiveIntegrityException("The archive exceeds the configured SQL restore Job limit.");

        await using var connection = new SqlConnection(_connectionString);
        SqlTransaction? transaction = null;
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (!string.Equals(connection.Database, _expectedDatabase, StringComparison.Ordinal))
                throw new EventArchiveIntegrityException("The connected SQL database does not match --expected-database.");
            transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken);
            await ValidateAndLockCommittedTargetAsync(connection, transaction, cancellationToken);
            var readback = await ReadTargetAsync(
                connection,
                transaction,
                manifest.Content.Jobs,
                manifest.Content.Events,
                evidenceKey,
                cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
            await transaction.DisposeAsync();
            transaction = null;
            return readback;
        }
        catch (SqlException exception)
        {
            if (transaction is not null)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (SqlException)
                {
                    // Preserve the primary SQL failure; disposing the connection abandons the transaction.
                }
            }
            throw CreateSqlFailure("committed-target readback", exception);
        }
        finally
        {
            if (transaction is not null) await transaction.DisposeAsync();
        }
    }

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (_recoveryReadOnly)
            throw new InvalidOperationException("A read-only SQL recovery target cannot commit restore rows.");
        var transaction = RequireTransaction();
        if (_committed)
            throw new InvalidOperationException("The SQL restore target is already committed.");
        try
        {
            await transaction.CommitAsync(cancellationToken);
            _committed = true;
            await transaction.DisposeAsync();
            _transaction = null;
            if (_connection is not null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }
        }
        catch (SqlException exception)
        {
            throw CreateSqlFailure("commit", exception);
        }
    }

    public async ValueTask DisposeAsync() => await RollbackAndCloseAsync();

    private async Task<EventArchiveRestoreTargetReadback> ReadTargetAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        int expectedJobs,
        long expectedEvents,
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        var snapshots = await ReadJobsAsync(connection, transaction, cancellationToken);
        await ReadEventsAsync(connection, transaction, snapshots, cancellationToken);
        if (snapshots.Count != expectedJobs)
            throw new EventArchiveIntegrityException("The SQL restore target Job count does not match the archive.");

        var semanticEntries = new List<EventArchiveRestoreSemanticEntry>(snapshots.Count);
        long events = 0;
        foreach (var item in snapshots.Values.OrderBy(value => value.EligibilityTimestampUtc)
                     .ThenBy(value => value.Snapshot.Job.JobId))
        {
            var envelope = new EventArchiveEnvelope(
                EventArchiveCreator.RecordSchemaVersion,
                item.EligibilityTimestampUtc,
                item.Snapshot);
            semanticEntries.Add(EventArchiveRestoreCrypto.CreateSemanticEntry(evidenceKey, envelope));
            events += item.Snapshot.Events.LongCount();
        }
        if (events != expectedEvents)
            throw new EventArchiveIntegrityException("The SQL restore target Event count does not match the archive.");
        return new EventArchiveRestoreTargetReadback(semanticEntries, semanticEntries.Count, events);
    }

    private async Task ValidateAndLockCommittedTargetAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = _timeoutSeconds;
        command.CommandText = """
            SET XACT_ABORT ON;

            IF DB_NAME() IN (N'master', N'model', N'msdb', N'tempdb')
                THROW 51200, 'System databases cannot be restore targets.', 1;
            IF OBJECT_ID(N'agent.EventArchiveRestoreTarget', N'U') IS NULL
                THROW 51201, 'The restore target marker table is missing.', 1;
            IF NOT EXISTS
            (
                SELECT 1
                FROM agent.EventArchiveRestoreTarget WITH (HOLDLOCK)
                WHERE ControlId = 1 AND MarkerSha256 = @MarkerSha256
            )
                THROW 51202, 'The restore target marker does not match.', 1;

            IF COALESCE(IS_SRVROLEMEMBER(N'sysadmin'), 0) = 1 OR
               COALESCE(IS_SRVROLEMEMBER(N'securityadmin'), 0) = 1 OR
               COALESCE(IS_SRVROLEMEMBER(N'serveradmin'), 0) = 1
                THROW 51203, 'A privileged server role cannot be used for restore.', 1;
            IF COALESCE(IS_ROLEMEMBER(N'db_owner'), 0) = 1 OR
               COALESCE(IS_ROLEMEMBER(N'db_securityadmin'), 0) = 1 OR
               COALESCE(IS_ROLEMEMBER(N'db_ddladmin'), 0) = 1
                THROW 51204, 'A privileged database role cannot be used for restore.', 1;

            IF @RecoveryReadOnly = 1
            BEGIN
                IF COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'SELECT'), 0) <> 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'SELECT'), 0) <> 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'SELECT'), 0) <> 1
                    THROW 51209, 'The evidence-recovery identity lacks required SELECT permission.', 1;

                IF COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'INSERT'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'UPDATE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'DELETE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'ALTER'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'INSERT'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'UPDATE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'DELETE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'ALTER'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'INSERT'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'UPDATE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'DELETE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'ALTER'), 0) = 1
                    THROW 51210, 'The evidence-recovery identity has prohibited target mutation permission.', 1;
            END
            ELSE
            BEGIN
                IF COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'SELECT'), 0) <> 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'SELECT'), 0) <> 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'INSERT'), 0) <> 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'SELECT'), 0) <> 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'INSERT'), 0) <> 1
                    THROW 51205, 'The restore identity lacks required SELECT or INSERT permission.', 1;

                IF COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'INSERT'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'UPDATE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'DELETE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'ALTER'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'UPDATE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'DELETE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'ALTER'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'UPDATE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'DELETE'), 0) = 1 OR
                   COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'ALTER'), 0) = 1
                    THROW 51206, 'The restore identity has prohibited target mutation permission.', 1;
            END;

            """ + PermissionValidationSql + """
            SELECT TOP (0)
                JobId, Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                NextAttemptAt, LeaseOwner, LeaseExpiresAt, FencingToken,
                IdempotencyKeyHash, IdempotencyRequestHash,
                DeploymentRouteSchemaVersion, DeploymentRouteSha256,
                TenantIdSha256, PrincipalIdSha256
            FROM agent.AgentJobs;

            SELECT TOP (0) JobId, Sequence, Payload, CreatedAt
            FROM agent.AgentJobEvents;
            """;
        command.Parameters.Add(new SqlParameter("@MarkerSha256", SqlDbType.Char, 64)
        {
            Value = _markerSha256
        });
        command.Parameters.Add(new SqlParameter("@RecoveryReadOnly", SqlDbType.Bit)
        {
            Value = _recoveryReadOnly
        });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task ValidateAndLockEmptyTargetAsync(CancellationToken cancellationToken)
    {
        var connection = RequireConnection();
        var transaction = RequireTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = _timeoutSeconds;
        command.CommandText = """
            SET XACT_ABORT ON;

            IF DB_NAME() IN (N'master', N'model', N'msdb', N'tempdb')
                THROW 51200, 'System databases cannot be restore targets.', 1;
            IF OBJECT_ID(N'agent.EventArchiveRestoreTarget', N'U') IS NULL
                THROW 51201, 'The restore target marker table is missing.', 1;
            IF NOT EXISTS
            (
                SELECT 1
                FROM agent.EventArchiveRestoreTarget WITH (HOLDLOCK)
                WHERE ControlId = 1 AND MarkerSha256 = @MarkerSha256
            )
                THROW 51202, 'The restore target marker does not match.', 1;

            IF COALESCE(IS_SRVROLEMEMBER(N'sysadmin'), 0) = 1 OR
               COALESCE(IS_SRVROLEMEMBER(N'securityadmin'), 0) = 1 OR
               COALESCE(IS_SRVROLEMEMBER(N'serveradmin'), 0) = 1
                THROW 51203, 'A privileged server role cannot be used for restore.', 1;
            IF COALESCE(IS_ROLEMEMBER(N'db_owner'), 0) = 1 OR
               COALESCE(IS_ROLEMEMBER(N'db_securityadmin'), 0) = 1 OR
               COALESCE(IS_ROLEMEMBER(N'db_ddladmin'), 0) = 1
                THROW 51204, 'A privileged database role cannot be used for restore.', 1;

            IF COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'SELECT'), 0) <> 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'SELECT'), 0) <> 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'INSERT'), 0) <> 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'SELECT'), 0) <> 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'INSERT'), 0) <> 1
                THROW 51205, 'The restore identity lacks required SELECT or INSERT permission.', 1;

            IF COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'INSERT'), 0) = 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'UPDATE'), 0) = 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'DELETE'), 0) = 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.EventArchiveRestoreTarget', N'OBJECT', N'ALTER'), 0) = 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'UPDATE'), 0) = 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'DELETE'), 0) = 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'ALTER'), 0) = 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'UPDATE'), 0) = 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'DELETE'), 0) = 1 OR
               COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'ALTER'), 0) = 1
                THROW 51206, 'The restore identity has prohibited mutation permission.', 1;

            """ + PermissionValidationSql + """
            SELECT TOP (0)
                JobId, Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                NextAttemptAt, LeaseOwner, LeaseExpiresAt, FencingToken,
                IdempotencyKeyHash, IdempotencyRequestHash,
                DeploymentRouteSchemaVersion, DeploymentRouteSha256,
                TenantIdSha256, PrincipalIdSha256
            FROM agent.AgentJobs;

            SELECT TOP (0) JobId, Sequence, Payload, CreatedAt
            FROM agent.AgentJobEvents;

            IF EXISTS (SELECT 1 FROM agent.AgentJobs WITH (TABLOCKX, HOLDLOCK))
                THROW 51207, 'The restore target AgentJobs table is not empty.', 1;
            IF EXISTS (SELECT 1 FROM agent.AgentJobEvents WITH (TABLOCKX, HOLDLOCK))
                THROW 51208, 'The restore target AgentJobEvents table is not empty.', 1;
            """;
        command.Parameters.Add(new SqlParameter("@MarkerSha256", SqlDbType.Char, 64)
        {
            Value = _markerSha256
        });
        command.Parameters.Add(new SqlParameter("@RecoveryReadOnly", SqlDbType.Bit)
        {
            Value = _recoveryReadOnly
        });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<Dictionary<Guid, SqlRestoreSnapshot>> ReadJobsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var snapshots = new Dictionary<Guid, SqlRestoreSnapshot>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = _timeoutSeconds;
        command.CommandText = """
            SELECT
                JobId, Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                NextAttemptAt, LeaseOwner, LeaseExpiresAt, FencingToken,
                IdempotencyKeyHash, IdempotencyRequestHash,
                DeploymentRouteSchemaVersion, DeploymentRouteSha256,
                TenantIdSha256, PrincipalIdSha256
            FROM agent.AgentJobs WITH (HOLDLOCK)
            ORDER BY UpdatedAt, JobId;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (snapshots.Count >= _maximumJobs)
                throw new EventArchiveIntegrityException("The SQL restore readback exceeds the configured Job limit.");
            var jobId = reader.GetGuid(0);
            var statusValue = reader.GetByte(1);
            if (!Enum.IsDefined(typeof(AgentJobStatus), (int)statusValue))
                throw new EventArchiveIntegrityException("A restored SQL Job has an invalid status.");
            AgentRunJob job;
            try
            {
                job = JsonSerializer.Deserialize<AgentRunJob>(
                    reader.GetString(2),
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException("A restored SQL Job payload is empty.");
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException("A restored SQL Job payload contains invalid JSON.", exception);
            }
            var createdAt = reader.GetFieldValue<DateTimeOffset>(3);
            var updatedAt = reader.GetFieldValue<DateTimeOffset>(4);
            var cancellationRequested = reader.GetBoolean(5);
            DateTimeOffset? nextAttemptAt = reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6);
            if (job.JobId != jobId || job.Status != (AgentJobStatus)statusValue ||
                job.CreatedAt != createdAt || job.CancellationRequested != cancellationRequested ||
                job.NextAttemptAt != nextAttemptAt || !reader.IsDBNull(7) || !reader.IsDBNull(8) ||
                reader.GetInt64(9) != 0 || !reader.IsDBNull(12) || !reader.IsDBNull(13))
            {
                throw new EventArchiveIntegrityException(
                    "A restored SQL Job payload or isolation column is inconsistent with the authoritative row.");
            }
            var idempotency = ReadIdempotency(reader, 10, 11);
            AgentResourceOwner owner;
            try
            {
                owner = new AgentResourceOwner(reader.GetString(14), reader.GetString(15));
            }
            catch (ArgumentException exception)
            {
                throw new EventArchiveIntegrityException(
                    "A restored SQL Job has invalid authoritative owner identity.",
                    exception);
            }
            var snapshot = new AgentJobSnapshot(job, [])
            {
                Idempotency = idempotency,
                Owner = owner
            };
            if (!snapshots.TryAdd(jobId, new SqlRestoreSnapshot(updatedAt, snapshot)))
                throw new EventArchiveIntegrityException("The SQL restore readback contains a duplicate Job identifier.");
        }
        return snapshots;
    }

    private async Task ReadEventsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Dictionary<Guid, SqlRestoreSnapshot> snapshots,
        CancellationToken cancellationToken)
    {
        var perJobCounts = new Dictionary<Guid, int>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = _timeoutSeconds;
        command.CommandText = """
            SELECT JobId, Sequence, Payload, CreatedAt
            FROM agent.AgentJobEvents WITH (HOLDLOCK)
            ORDER BY JobId, Sequence;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var jobId = reader.GetGuid(0);
            if (!snapshots.TryGetValue(jobId, out var item))
                throw new EventArchiveIntegrityException("A restored SQL Event references an unknown Job.");
            var count = perJobCounts.GetValueOrDefault(jobId);
            if (count >= _maximumEventsPerJob)
                throw new EventArchiveIntegrityException("A restored SQL Job exceeds the configured Event limit.");
            var sequence = reader.GetInt64(1);
            AgentJobEvent jobEvent;
            try
            {
                jobEvent = JsonSerializer.Deserialize<AgentJobEvent>(
                    reader.GetString(2),
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException("A restored SQL Event payload is empty.");
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException("A restored SQL Event payload contains invalid JSON.", exception);
            }
            var createdAt = reader.GetFieldValue<DateTimeOffset>(3);
            if (jobEvent.JobId != jobId || jobEvent.Sequence != sequence ||
                jobEvent.Progress.Timestamp != createdAt || sequence != count + 1L)
            {
                throw new EventArchiveIntegrityException(
                    "A restored SQL Event payload, timestamp, or sequence is inconsistent with its row.");
            }
            item.Snapshot.Events.Add(jobEvent);
            perJobCounts[jobId] = count + 1;
        }
    }

    private static AgentJobIdempotency? ReadIdempotency(
        SqlDataReader reader,
        int keyOrdinal,
        int requestOrdinal)
    {
        var keyIsNull = reader.IsDBNull(keyOrdinal);
        var requestIsNull = reader.IsDBNull(requestOrdinal);
        if (keyIsNull != requestIsNull)
            throw new EventArchiveIntegrityException("A restored SQL Job has partial idempotency metadata.");
        if (keyIsNull) return null;
        var key = reader.GetString(keyOrdinal);
        var request = reader.GetString(requestOrdinal);
        if (!IsLowerSha256(key) || !IsLowerSha256(request))
            throw new EventArchiveIntegrityException("A restored SQL Job has invalid idempotency metadata.");
        return new AgentJobIdempotency(key, request);
    }

    private static void AddJobParameters(SqlCommand command, EventArchiveEnvelope envelope)
    {
        var snapshot = envelope.Snapshot;
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
        {
            Value = snapshot.Job.JobId
        });
        command.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.Char, 64)
        {
            Value = snapshot.Owner.TenantIdSha256
        });
        command.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.Char, 64)
        {
            Value = snapshot.Owner.PrincipalIdSha256
        });
        command.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt)
        {
            Value = (byte)snapshot.Job.Status
        });
        command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1)
        {
            Value = JsonSerializer.Serialize(snapshot.Job, EventArchiveJson.CreatePersistenceOptions())
        });
        command.Parameters.Add(new SqlParameter("@CreatedAt", SqlDbType.DateTimeOffset)
        {
            Value = snapshot.Job.CreatedAt
        });
        command.Parameters.Add(new SqlParameter("@UpdatedAt", SqlDbType.DateTimeOffset)
        {
            Value = envelope.EligibilityTimestampUtc
        });
        command.Parameters.Add(new SqlParameter("@CancellationRequested", SqlDbType.Bit)
        {
            Value = snapshot.Job.CancellationRequested
        });
        command.Parameters.Add(new SqlParameter("@IdempotencyKeyHash", SqlDbType.Char, 64)
        {
            Value = snapshot.Idempotency?.KeyHash is { } key ? key : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@IdempotencyRequestHash", SqlDbType.Char, 64)
        {
            Value = snapshot.Idempotency?.RequestHash is { } request ? request : DBNull.Value
        });
    }

    private SqlConnection RequireConnection() =>
        _connection ?? throw new InvalidOperationException("The SQL restore target is not initialized.");

    private SqlTransaction RequireTransaction() =>
        _transaction ?? throw new InvalidOperationException("The SQL restore transaction is not active.");

    private async Task RollbackAndCloseAsync()
    {
        if (_transaction is not null)
        {
            try
            {
                if (!_committed) await _transaction.RollbackAsync();
            }
            catch (SqlException)
            {
                // Preserve the primary failure. The connection close below also abandons the transaction.
            }
            await _transaction.DisposeAsync();
            _transaction = null;
        }
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
    }

    private static EventArchiveReadWriteException CreateSqlFailure(string operation, SqlException exception) =>
        new($"SQL restore target {operation} failed (error {exception.Number}).", exception);

    private static bool IsUpperSha256(string value) =>
        value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static bool IsLowerSha256(string value) =>
        value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private sealed record SqlRestoreSnapshot(
        DateTimeOffset EligibilityTimestampUtc,
        AgentJobSnapshot Snapshot);
}
