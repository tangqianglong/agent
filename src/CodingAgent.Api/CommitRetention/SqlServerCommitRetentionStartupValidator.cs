using System.Data;
using System.Text;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.CommitRetention;

/// <summary>
/// Fails Worker startup before any claim/reaper loop when the durable CommitOnly retained-reference
/// ledger, reviewed procedures, or effective runtime permissions drift from the production contract.
/// </summary>
public sealed class SqlServerCommitRetentionStartupValidator(
    IConfiguration configuration,
    AgentCommitRetentionOptions options,
    ILogger<SqlServerCommitRetentionStartupValidator> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled)
            return;

        var connectionString = configuration.GetConnectionString("CodingAgent");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "Enabled AgentCommitRetention requires ConnectionStrings:CodingAgent for startup validation.");
        }

        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await SqlServerCommitRetentionContractValidator.ValidateAsync(
                connection,
                options.CommandTimeoutSeconds,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlException exception)
        {
            throw new InvalidOperationException(
                $"CommitOnly Git reference retention startup validation could not be completed " +
                $"(SQL Server error {exception.Number}).");
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException(
                "CommitOnly Git reference retention startup validation could not be completed " +
                "because the SQL Server connection configuration is invalid.");
        }

        logger.LogInformation(
            "SQL Server CommitOnly Git reference retention startup validation succeeded");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static class SqlServerCommitRetentionContractValidator
{
    private const string SchemaName = "agent";
    private const string TableName = "AgentRetainedGitReferences";
    private const string BinaryCollation = "Latin1_General_100_BIN2";

    internal static readonly string[] RequiredProcedures =
    [
        "RegisterRetainedGitReference",
        "ListReadyRetainedGitReferences",
        "ClaimRetainedGitReferenceDeletion",
        "ScheduleRetainedGitReferenceRetry",
        "CompleteRetainedGitReferenceDeletion",
        "MarkRetainedGitReferenceManualRecovery",
        "GetRetainedGitReferenceHealth"
    ];

    private static readonly ColumnSpecification[] RequiredColumns =
    [
        new("RetentionId", "uniqueidentifier", 16, 0, false, null),
        new("JobId", "uniqueidentifier", 16, 0, false, null),
        new("RunId", "uniqueidentifier", 16, 0, false, null),
        new("RunAttemptId", "uniqueidentifier", 16, 0, false, null),
        new("WorkspaceId", "uniqueidentifier", 16, 0, false, null),
        new("WorkspaceGeneration", "uniqueidentifier", 16, 0, false, null),
        new("RepositoryIdentity", "char", 64, 0, false, BinaryCollation),
        new("SourceLockIdentity", "nvarchar", 1024, 0, false, BinaryCollation),
        new("ReferenceName", "nvarchar", 1536, 0, false, BinaryCollation),
        new("ExpectedObjectId", "varchar", 64, 0, false, BinaryCollation),
        new("ExpiresAt", "datetimeoffset", 10, 7, false, null),
        new("Status", "tinyint", 1, 0, false, null),
        new("Revision", "bigint", 8, 0, false, null),
        new("AttemptCount", "int", 4, 0, false, null),
        new("NextAttemptAt", "datetimeoffset", 10, 7, false, null),
        new("LastFailureCode", "nvarchar", 256, 0, true, BinaryCollation),
        new("CreatedAt", "datetimeoffset", 10, 7, false, null),
        new("UpdatedAt", "datetimeoffset", 10, 7, false, null),
        new("DispatchedAt", "datetimeoffset", 10, 7, true, null),
        new("CompletedAt", "datetimeoffset", 10, 7, true, null),
        new("ManualRecoveryAt", "datetimeoffset", 10, 7, true, null)
    ];

    private static readonly IndexSpecification[] RequiredIndexes =
    [
        new("PK_AgentRetainedGitReferences", 1, true, true, false, ["RetentionId"], []),
        new(
            "UQ_AgentRetainedGitReferences_WorkspaceGeneration",
            2,
            true,
            false,
            true,
            ["WorkspaceId", "WorkspaceGeneration"],
            []),
        new(
            "IX_AgentRetainedGitReferences_Ready",
            2,
            false,
            false,
            false,
            ["Status", "NextAttemptAt", "RetentionId"],
            [
                "Revision", "AttemptCount", "JobId", "RunId", "RunAttemptId", "WorkspaceId",
                "WorkspaceGeneration", "ExpiresAt", "UpdatedAt"
            ])
    ];

    private static readonly CheckSpecification[] RequiredChecks =
    [
        new(
            "CK_AgentRetainedGitReferences_Identity",
            [
                "RetentionId <> '00000000-0000-0000-0000-000000000000'",
                "JobId <> '00000000-0000-0000-0000-000000000000'",
                "RunId <> '00000000-0000-0000-0000-000000000000'",
                "RunAttemptId <> '00000000-0000-0000-0000-000000000000'",
                "WorkspaceId <> '00000000-0000-0000-0000-000000000000'",
                "WorkspaceGeneration <> '00000000-0000-0000-0000-000000000000'",
                "RepositoryIdentity NOT LIKE '%[^0-9a-f]%'",
                "NULLIF(LTRIM(RTRIM(SourceLockIdentity)), N'') IS NOT NULL",
                "PATINDEX",
                "NCHAR(127)"
            ]),
        new("CK_AgentRetainedGitReferences_Status", ["Status BETWEEN 0 AND 3"]),
        new("CK_AgentRetainedGitReferences_Revision", ["Revision >= 0"]),
        new("CK_AgentRetainedGitReferences_Attempts", ["AttemptCount >= 0"]),
        new(
            "CK_AgentRetainedGitReferences_Reference",
            [
                "ReferenceName LIKE N'refs/heads/%'",
                "LEN(ReferenceName) BETWEEN 12 AND 768",
                "ReferenceName NOT LIKE N'%..%'",
                "ReferenceName NOT LIKE N'%@{%'",
                "ReferenceName NOT LIKE N'%//%'",
                "ReferenceName NOT LIKE N'%/.%'",
                "LOWER(ReferenceName) NOT LIKE N'%.lock/%'",
                "LOWER(ReferenceName) NOT LIKE N'%.lock'",
                "RIGHT(ReferenceName, 1) NOT IN (N'.', N'/')",
                "PATINDEX",
                "CHARINDEX(NCHAR(127), ReferenceName",
                "CHARINDEX(N'~', ReferenceName",
                "CHARINDEX(N'^', ReferenceName",
                "CHARINDEX(N':', ReferenceName",
                "CHARINDEX(N'?', ReferenceName",
                "CHARINDEX(N'*', ReferenceName",
                "CHARINDEX(N'[', ReferenceName",
                "CHARINDEX(N'\\', ReferenceName"
            ]),
        new(
            "CK_AgentRetainedGitReferences_ObjectId",
            ["LEN(ExpectedObjectId) IN (40, 64)", "ExpectedObjectId NOT LIKE '%[^0-9a-f]%'"]),
        new(
            "CK_AgentRetainedGitReferences_Time",
            ["CreatedAt < ExpiresAt", "UpdatedAt >= CreatedAt", "NextAttemptAt >= CreatedAt"]),
        new(
            "CK_AgentRetainedGitReferences_Lifecycle",
            [
                "Status = 0 AND DispatchedAt IS NULL AND CompletedAt IS NULL AND ManualRecoveryAt IS NULL",
                "Status = 1 AND DispatchedAt IS NOT NULL AND CompletedAt IS NULL AND ManualRecoveryAt IS NULL",
                "Status = 2 AND DispatchedAt IS NOT NULL AND CompletedAt IS NOT NULL AND ManualRecoveryAt IS NULL",
                "Status = 3 AND CompletedAt IS NULL AND ManualRecoveryAt IS NOT NULL AND LastFailureCode IS NOT NULL"
            ])
    ];

    private static readonly ForeignKeySpecification[] RequiredForeignKeys =
    [
        new("FK_AgentRetainedGitReferences_Job", "AgentJobs", ["JobId"], ["JobId"]),
        new(
            "FK_AgentRetainedGitReferences_RunAttempt",
            "AgentRunAttempts",
            ["RunAttemptId", "JobId", "RunId"],
            ["RunAttemptId", "JobId", "RunId"]),
        new(
            "FK_AgentRetainedGitReferences_Workspace",
            "AgentWorkspaceCheckpoints",
            ["WorkspaceId"],
            ["WorkspaceId"])
    ];
    private static readonly IReadOnlyDictionary<string, string[]> RequiredProcedureFragments =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["RegisterRetainedGitReference"] =
            [
                "SET XACT_ABORT ON",
                "@RepositoryIdentity LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2",
                "PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(31) + NCHAR(127) + N']%', @SourceLockIdentity COLLATE Latin1_General_100_BIN2) <> 0",
                "LEN(@ReferenceName) NOT BETWEEN 12 AND 768",
                "LOWER(@ReferenceName) LIKE N'%.lock' COLLATE Latin1_General_100_BIN2",
                "LEN(@ExpectedObjectId) NOT IN (40, 64)",
                "@ExpiresAt <= @CreatedAt",
                "FROM agent.AgentWorkspaceCheckpoints WITH (UPDLOCK, HOLDLOCK)",
                "WorkspaceId = @WorkspaceId",
                "Generation = @WorkspaceGeneration",
                "RepositoryIdentity = @RepositoryIdentity COLLATE Latin1_General_100_BIN2",
                "N'refs/heads/' + TemporaryBranch = @ReferenceName COLLATE Latin1_General_100_BIN2",
                "CleanupMode = 1",
                "CleanupBranchHeadObjectId = @ExpectedObjectId COLLATE Latin1_General_100_BIN2",
                "State = 3",
                "THROW 51261",
                "FROM agent.AgentRetainedGitReferences WITH (UPDLOCK, HOLDLOCK)",
                "THROW 51262",
                "INSERT agent.AgentRetainedGitReferences",
                "@IdempotentReplay AS IdempotentReplay",
                "COMMIT TRANSACTION"
            ],
            ["ListReadyRetainedGitReferences"] =
            [
                "DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME()",
                "@PageSize > 500",
                "THROW 51263",
                "FROM agent.AgentRetainedGitReferences WITH (READPAST)",
                "Status IN (0, 1)",
                "NextAttemptAt <= @DatabaseNow",
                "NextAttemptAt > @AfterReadyAt",
                "RetentionId > @AfterRetentionId",
                "ORDER BY NextAttemptAt, RetentionId"
            ],
            ["ClaimRetainedGitReferenceDeletion"] =
            [
                "SET XACT_ABORT ON",
                "DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME()",
                "DATEDIFF_BIG(SECOND, @Now, @DispatchRecoveryAt)",
                "@RecoveryDelaySeconds < 1",
                "@RecoveryDelaySeconds > 86400",
                "THROW 51264",
                "DATEADD(SECOND, CONVERT(int, @RecoveryDelaySeconds), @DatabaseNow)",
                "UPDATE agent.AgentRetainedGitReferences WITH (UPDLOCK, ROWLOCK)",
                "Status = 1",
                "Revision = Revision + 1",
                "AttemptCount = AttemptCount + 1",
                "DispatchedAt = @DatabaseNow",
                "Revision = @ExpectedRevision",
                "NextAttemptAt <= @DatabaseNow",
                "OUTPUT inserted.RetentionId INTO @Claimed(RetentionId)"
            ],
            ["ScheduleRetainedGitReferenceRetry"] =
            [
                "DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME()",
                "DATEDIFF_BIG(SECOND, @Now, @NextAttemptAt)",
                "@RetryDelaySeconds < 1",
                "@RetryDelaySeconds > 86400",
                "THROW 51265",
                "DATEADD(SECOND, CONVERT(int, @RetryDelaySeconds), @DatabaseNow)",
                "UPDATE agent.AgentRetainedGitReferences WITH (UPDLOCK, ROWLOCK)",
                "Revision = Revision + 1",
                "NextAttemptAt = @DatabaseNextAttemptAt",
                "LastFailureCode = @Code",
                "UpdatedAt = @DatabaseNow",
                "RetentionId = @RetentionId AND Revision = @ExpectedRevision AND Status = 1",
                "AS Transitioned"
            ],
            ["CompleteRetainedGitReferenceDeletion"] =
            [
                "DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME()",
                "THROW 51266",
                "UPDATE agent.AgentRetainedGitReferences WITH (UPDLOCK, ROWLOCK)",
                "Status = 2",
                "Revision = Revision + 1",
                "UpdatedAt = @DatabaseNow",
                "CompletedAt = @DatabaseNow",
                "RetentionId = @RetentionId AND Revision = @ExpectedRevision AND Status = 1",
                "AS Transitioned"
            ],
            ["MarkRetainedGitReferenceManualRecovery"] =
            [
                "DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME()",
                "THROW 51267",
                "UPDATE agent.AgentRetainedGitReferences WITH (UPDLOCK, ROWLOCK)",
                "Status = 3",
                "Revision = Revision + 1",
                "UpdatedAt = @DatabaseNow",
                "ManualRecoveryAt = @DatabaseNow",
                "RetentionId = @RetentionId AND Revision = @ExpectedRevision AND Status IN (0, 1)",
                "AS Transitioned"
            ],
            ["GetRetainedGitReferenceHealth"] =
            [
                "DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME()",
                "@ReadyCountLimit > 1000001",
                "THROW 51268",
                "SELECT TOP (@ReadyCountLimit) RetentionId",
                "Status IN (0, 1) AND NextAttemptAt <= @DatabaseNow",
                "WHERE Status = 3",
                "SELECT MIN(NextAttemptAt)",
                "@DatabaseNow AS ObservedAt"
            ],
            ["GetRetainedGitReferenceForRecovery"] =
            [
                "SET XACT_ABORT ON",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "@RecoveryContractVersion IS NULL OR @RecoveryContractVersion <> 1",
                "@TransportVersion IS NULL OR @TransportVersion <> 'openai-transport/v8'",
                "@HandlerVersion IS NULL OR @HandlerVersion <> 'semantic-kernel-json/v10'",
                "@ReplayManifestSha256 <> 'bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec'",
                "LEN(@ReferenceName) NOT BETWEEN 12 AND 768",
                "@SourceLockResource <> @ExpectedSourceLockResource COLLATE Latin1_General_100_BIN2",
                "HASHBYTES('SHA2_256'",
                "COLLATE Latin1_General_100_BIN2_UTF8",
                "APPLOCK_MODE(N'public', @SourceLockResource, N'Session') <> N'Exclusive'",
                "THROW 51431",
                "THROW 51432",
                "THROW 51433",
                "FROM agent.AgentSubmissionAdmissionControl WITH (UPDLOCK, HOLDLOCK)",
                "@AdmissionMode <> 1 OR @AdmissionVersion <> @ExpectedAdmissionControlVersion",
                "FROM agent.AgentRetainedGitReferenceRecoveries WITH (UPDLOCK, HOLDLOCK)",
                "THROW 51440",
                "THROW 51441",
                "@CurrentRevision <> @ExpectedRevision OR @CurrentStatus <> 3",
                "THROW 51443",
                "THROW 51444",
                "COMMIT TRANSACTION"
            ],
            ["RecordRetainedGitReferenceRecovery"] =
            [
                "SET XACT_ABORT ON",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "@RecoveryContractVersion IS NULL OR @RecoveryContractVersion <> 1",
                "@TransportVersion IS NULL OR @TransportVersion <> 'openai-transport/v8'",
                "@HandlerVersion IS NULL OR @HandlerVersion <> 'semantic-kernel-json/v10'",
                "@ReplayManifestSha256 <> 'bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec'",
                "LEN(@ReferenceName) NOT BETWEEN 12 AND 768",
                "@SourceLockResource <> @ExpectedSourceLockResource COLLATE Latin1_General_100_BIN2",
                "HASHBYTES('SHA2_256'",
                "COLLATE Latin1_General_100_BIN2_UTF8",
                "APPLOCK_MODE(N'public', @SourceLockResource, N'Session') <> N'Exclusive'",
                "@BeforeStatus IS NULL OR @BeforeStatus NOT BETWEEN 0 AND 3",
                "@DeleteStatus IS NULL OR @DeleteStatus NOT BETWEEN 0 AND 5",
                "N'reference-already-missing', N'reference-deleted'",
                "THROW 51435",
                "FROM agent.AgentSubmissionAdmissionControl WITH (UPDLOCK, HOLDLOCK)",
                "@AdmissionMode <> 1 OR @AdmissionVersion <> @ExpectedAdmissionControlVersion",
                "FROM agent.AgentRetainedGitReferenceRecoveries WITH (UPDLOCK, HOLDLOCK)",
                "THROW 51440",
                "THROW 51441",
                "Revision = @ExpectedRevision AND Status = 3",
                "THROW 51445",
                "SET Status = @ResultingStatus",
                "Revision = @ResultingRevision",
                "INSERT agent.AgentRetainedGitReferenceRecoveries",
                "@OutcomeCode, @Completed, @ResultingRevision, @ResultingStatus, @DatabaseNow",
                "COMMIT TRANSACTION"
            ]
        };

    private static readonly PermissionRule[] PermissionRules = CreatePermissionRules();

    public static async Task ValidateAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException(
                "CommitOnly Git reference retention validation requires an open SQL connection.");
        }
        if (commandTimeoutSeconds is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(commandTimeoutSeconds));

        cancellationToken.ThrowIfCancellationRequested();
        var errors = new List<string>();
        await ValidateColumnsAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateTableSideEffectsAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateIndexesAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateChecksAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateForeignKeysAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateProceduresAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await SqlServerCommitRetentionRecoveryContractValidator.ValidateAsync(
            connection,
            commandTimeoutSeconds,
            errors,
            cancellationToken);
        await ValidatePermissionsAsync(connection, commandTimeoutSeconds, errors, cancellationToken);

        if (errors.Count == 0)
            return;

        throw new InvalidOperationException(
            $"CommitOnly Git reference retention SQL contract validation failed ({errors.Count} violation(s)): " +
            string.Join("; ", errors));
    }

    private static async Task ValidateColumnsAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, ColumnDefinition>(StringComparer.OrdinalIgnoreCase);
        await using var command = CreateCommand(connection, commandTimeoutSeconds);
        command.CommandText = """
            SELECT c.name, ty.name, c.max_length, c.scale, c.is_nullable, c.collation_name,
                   ty.is_user_defined, c.is_computed, c.is_identity, c.is_rowguidcol,
                   c.generated_always_type, c.is_hidden, c.is_masked, c.is_filestream,
                   c.is_sparse, c.is_column_set, c.encryption_type, c.default_object_id,
                   c.rule_object_id
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            INNER JOIN sys.columns AS c ON c.object_id = t.object_id
            INNER JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
            WHERE s.name = N'agent' AND t.name = N'AgentRetainedGitReferences';
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var column = new ColumnDefinition(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt16(2),
                reader.GetByte(3),
                reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetBoolean(6),
                reader.GetBoolean(7),
                reader.GetBoolean(8),
                reader.GetBoolean(9),
                reader.GetByte(10),
                reader.GetBoolean(11),
                reader.GetBoolean(12),
                reader.GetBoolean(13),
                reader.GetBoolean(14),
                reader.GetBoolean(15),
                reader.IsDBNull(16) ? null : reader.GetInt32(16),
                reader.GetInt32(17),
                reader.GetInt32(18));
            actual[column.Name] = column;
        }

        foreach (var expected in RequiredColumns)
        {
            if (!actual.TryGetValue(expected.Name, out var found))
            {
                errors.Add($"missing COLUMN:{SchemaName}.{TableName}.{expected.Name}");
                continue;
            }
            if (!expected.Matches(found))
            {
                errors.Add(
                    $"COLUMN:{SchemaName}.{TableName}.{expected.Name} expected {expected.Description}, " +
                    $"actual {found.Description}");
            }
        }

        foreach (var unexpected in actual.Keys.Except(
                     RequiredColumns.Select(column => column.Name),
                     StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"unexpected COLUMN:{SchemaName}.{TableName}.{unexpected}");
        }
    }

    private static async Task ValidateTableSideEffectsAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, commandTimeoutSeconds);
        command.CommandText = """
            SELECT trigger_value.name
            FROM sys.schemas AS schema_value
            INNER JOIN sys.tables AS table_value ON table_value.schema_id = schema_value.schema_id
            INNER JOIN sys.triggers AS trigger_value ON trigger_value.parent_id = table_value.object_id
            WHERE schema_value.name = N'agent'
              AND table_value.name = N'AgentRetainedGitReferences'
              AND trigger_value.parent_class = 1
            ORDER BY trigger_value.name;

            SELECT default_value.name, column_value.name
            FROM sys.schemas AS schema_value
            INNER JOIN sys.tables AS table_value ON table_value.schema_id = schema_value.schema_id
            INNER JOIN sys.default_constraints AS default_value
                ON default_value.parent_object_id = table_value.object_id
            INNER JOIN sys.columns AS column_value
                ON column_value.object_id = default_value.parent_object_id
               AND column_value.column_id = default_value.parent_column_id
            WHERE schema_value.name = N'agent'
              AND table_value.name = N'AgentRetainedGitReferences'
            ORDER BY default_value.name;
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            errors.Add($"unexpected TRIGGER:{SchemaName}.{TableName}.{reader.GetString(0)}");

        if (!await reader.NextResultAsync(cancellationToken))
            return;

        while (await reader.ReadAsync(cancellationToken))
        {
            errors.Add(
                $"unexpected DEFAULT_CONSTRAINT:{SchemaName}.{TableName}.{reader.GetString(0)} " +
                $"on COLUMN:{reader.GetString(1)}");
        }
    }

    private static async Task ValidateIndexesAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, MutableIndex>(StringComparer.OrdinalIgnoreCase);
        await using var command = CreateCommand(connection, commandTimeoutSeconds);
        command.CommandText = """
            SELECT i.name, i.type, i.is_unique, i.is_primary_key, i.is_unique_constraint,
                   i.is_disabled, i.has_filter, i.filter_definition,
                   c.name, ic.key_ordinal, ic.is_descending_key, ic.is_included_column,
                   ic.index_column_id
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
            INNER JOIN sys.index_columns AS ic
                ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            INNER JOIN sys.columns AS c
                ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE s.name = N'agent'
              AND t.name = N'AgentRetainedGitReferences'
              AND i.name IS NOT NULL
            ORDER BY i.name, ic.index_column_id;
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            if (!actual.TryGetValue(name, out var index))
            {
                index = new MutableIndex(
                    reader.GetByte(1),
                    reader.GetBoolean(2),
                    reader.GetBoolean(3),
                    reader.GetBoolean(4),
                    reader.GetBoolean(5),
                    reader.GetBoolean(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7));
                actual.Add(name, index);
            }

            index.Columns.Add(new IndexColumn(
                reader.GetString(8),
                reader.GetByte(9),
                reader.GetBoolean(10),
                reader.GetBoolean(11),
                reader.GetInt32(12)));
        }

        foreach (var expected in RequiredIndexes)
        {
            if (!actual.TryGetValue(expected.Name, out var found))
            {
                errors.Add($"missing INDEX:{SchemaName}.{TableName}.{expected.Name}");
                continue;
            }

            var keys = found.Columns
                .Where(column => !column.Included)
                .OrderBy(column => column.KeyOrdinal)
                .ToArray();
            var includes = found.Columns
                .Where(column => column.Included)
                .Select(column => column.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (found.Type != expected.Type || found.Unique != expected.Unique ||
                found.PrimaryKey != expected.PrimaryKey ||
                found.UniqueConstraint != expected.UniqueConstraint || found.Disabled ||
                found.HasFilter || !string.IsNullOrWhiteSpace(found.FilterDefinition) ||
                keys.Any(column => column.Descending) ||
                !keys.Select(column => column.Name).SequenceEqual(
                    expected.KeyColumns,
                    StringComparer.OrdinalIgnoreCase) ||
                !includes.SetEquals(expected.IncludedColumns))
            {
                errors.Add($"INDEX:{SchemaName}.{TableName}.{expected.Name} has an incompatible definition");
            }
        }

        foreach (var unexpected in actual.Keys.Except(
                     RequiredIndexes.Select(index => index.Name),
                     StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"unexpected INDEX:{SchemaName}.{TableName}.{unexpected}");
        }
    }

    private static async Task ValidateChecksAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, CheckDefinition>(StringComparer.OrdinalIgnoreCase);
        await using var command = CreateCommand(connection, commandTimeoutSeconds);
        command.CommandText = """
            SELECT cc.name, cc.is_disabled, cc.is_not_trusted, cc.definition
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
            WHERE s.name = N'agent' AND t.name = N'AgentRetainedGitReferences';
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            actual[reader.GetString(0)] = new(
                reader.GetBoolean(1),
                reader.GetBoolean(2),
                reader.IsDBNull(3) ? null : reader.GetString(3));
        }

        foreach (var expected in RequiredChecks)
        {
            if (!actual.TryGetValue(expected.Name, out var found))
            {
                errors.Add($"missing CHECK_CONSTRAINT:{SchemaName}.{TableName}.{expected.Name}");
                continue;
            }
            if (found.Disabled)
                errors.Add($"CHECK_CONSTRAINT:{SchemaName}.{TableName}.{expected.Name} must be enabled");
            if (found.NotTrusted)
                errors.Add($"CHECK_CONSTRAINT:{SchemaName}.{TableName}.{expected.Name} must be trusted");
            if (string.IsNullOrWhiteSpace(found.Definition))
            {
                errors.Add($"CHECK_CONSTRAINT:{SchemaName}.{TableName}.{expected.Name} definition is unavailable");
                continue;
            }

            var normalized = SqlServerDefinitionNormalizer.Normalize(found.Definition);
            foreach (var fragment in expected.RequiredFragments)
            {
                if (!normalized.Contains(
                        SqlServerDefinitionNormalizer.Normalize(fragment),
                        StringComparison.Ordinal))
                {
                    errors.Add(
                        $"CHECK_CONSTRAINT:{SchemaName}.{TableName}.{expected.Name} is missing required predicate fragment: {fragment}");
                }
            }
        }

        foreach (var unexpected in actual.Keys.Except(
                     RequiredChecks.Select(check => check.Name),
                     StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"unexpected CHECK_CONSTRAINT:{SchemaName}.{TableName}.{unexpected}");
        }
    }

    private static async Task ValidateForeignKeysAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, MutableForeignKey>(StringComparer.OrdinalIgnoreCase);
        await using var command = CreateCommand(connection, commandTimeoutSeconds);
        command.CommandText = """
            SELECT fk.name, referenced_schema.name, referenced_table.name,
                   fk.is_disabled, fk.is_not_trusted, fk.is_not_for_replication,
                   fk.delete_referential_action, fk.update_referential_action,
                   parent_column.name, referenced_column.name, fkc.constraint_column_id
            FROM sys.schemas AS parent_schema
            INNER JOIN sys.tables AS parent_table ON parent_table.schema_id = parent_schema.schema_id
            INNER JOIN sys.foreign_keys AS fk ON fk.parent_object_id = parent_table.object_id
            INNER JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id
            INNER JOIN sys.columns AS parent_column
                ON parent_column.object_id = parent_table.object_id
               AND parent_column.column_id = fkc.parent_column_id
            INNER JOIN sys.tables AS referenced_table ON referenced_table.object_id = fk.referenced_object_id
            INNER JOIN sys.schemas AS referenced_schema ON referenced_schema.schema_id = referenced_table.schema_id
            INNER JOIN sys.columns AS referenced_column
                ON referenced_column.object_id = referenced_table.object_id
               AND referenced_column.column_id = fkc.referenced_column_id
            WHERE parent_schema.name = N'agent'
              AND parent_table.name = N'AgentRetainedGitReferences'
            ORDER BY fk.name, fkc.constraint_column_id;
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            if (!actual.TryGetValue(name, out var foreignKey))
            {
                foreignKey = new MutableForeignKey(
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetBoolean(3),
                    reader.GetBoolean(4),
                    reader.GetBoolean(5),
                    reader.GetByte(6),
                    reader.GetByte(7));
                actual.Add(name, foreignKey);
            }

            foreignKey.Columns.Add(new ForeignKeyColumn(
                reader.GetString(8),
                reader.GetString(9),
                reader.GetInt32(10)));
        }

        foreach (var expected in RequiredForeignKeys)
        {
            if (!actual.TryGetValue(expected.Name, out var found))
            {
                errors.Add($"missing FOREIGN_KEY:{SchemaName}.{TableName}.{expected.Name}");
                continue;
            }

            var ordered = found.Columns.OrderBy(column => column.Ordinal).ToArray();
            if (!string.Equals(found.ReferencedSchema, SchemaName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(found.ReferencedTable, expected.ReferencedTable, StringComparison.OrdinalIgnoreCase) ||
                found.Disabled || found.NotTrusted || found.NotForReplication ||
                found.DeleteAction != 0 || found.UpdateAction != 0 ||
                !ordered.Select(column => column.ParentColumn).SequenceEqual(
                    expected.ParentColumns,
                    StringComparer.OrdinalIgnoreCase) ||
                !ordered.Select(column => column.ReferencedColumn).SequenceEqual(
                    expected.ReferencedColumns,
                    StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"FOREIGN_KEY:{SchemaName}.{TableName}.{expected.Name} has an incompatible definition or trust state");
            }
        }

        foreach (var unexpected in actual.Keys.Except(
                     RequiredForeignKeys.Select(foreignKey => foreignKey.Name),
                     StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"unexpected FOREIGN_KEY:{SchemaName}.{TableName}.{unexpected}");
        }
    }

    private static async Task ValidateProceduresAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, ProcedureDefinition>(StringComparer.OrdinalIgnoreCase);
        await using var command = CreateCommand(connection, commandTimeoutSeconds);
        command.CommandText = """
            SELECT p.name, module.definition, module.execute_as_principal_id
            FROM sys.schemas AS s
            INNER JOIN sys.procedures AS p ON p.schema_id = s.schema_id
            LEFT JOIN sys.sql_modules AS module ON module.object_id = p.object_id
            WHERE s.name = N'agent';
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            actual[reader.GetString(0)] = new(
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2));
        }

        foreach (var procedure in RequiredProcedures)
        {
            if (!actual.TryGetValue(procedure, out var found))
            {
                errors.Add($"missing PROCEDURE:{SchemaName}.{procedure}");
                continue;
            }
            foreach (var error in ValidateProcedureDefinition(
                         procedure,
                         found.Definition,
                         found.ExecuteAsPrincipalId))
            {
                errors.Add(error);
            }
        }
    }

    internal static IReadOnlyList<string> ValidateProcedureDefinition(
        string procedure,
        string? definition,
        int? executeAsPrincipalId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(procedure);
        var errors = new List<string>();
        if (executeAsPrincipalId is not null)
            errors.Add($"PROCEDURE:{SchemaName}.{procedure} must execute as CALLER");
        if (string.IsNullOrWhiteSpace(definition))
        {
            errors.Add($"PROCEDURE:{SchemaName}.{procedure} definition is unavailable");
            return errors;
        }

        if (!RequiredProcedureFragments.TryGetValue(procedure, out var fragments) || fragments.Length == 0)
        {
            errors.Add($"PROCEDURE:{SchemaName}.{procedure} has no reviewed definition contract");
            return errors;
        }

        var normalized = SqlServerDefinitionNormalizer.Normalize(definition);
        foreach (var fragment in fragments)
        {
            if (!normalized.Contains(
                    SqlServerDefinitionNormalizer.Normalize(fragment),
                    StringComparison.Ordinal))
            {
                errors.Add(
                    $"PROCEDURE:{SchemaName}.{procedure} is missing required definition fragment: {fragment}");
            }
        }

        var executableCode = NormalizeExecutableCode(definition);
        if (procedure.Equals("ListReadyRetainedGitReferences", StringComparison.Ordinal) &&
            !executableCode.Contains(NormalizeExecutableCode("""
                ManualRecoveryAt, @DatabaseNow AS ObservedAt
                FROM agent.AgentRetainedGitReferences WITH (READPAST)
                WHERE Status IN (0, 1)
                  AND NextAttemptAt <= @DatabaseNow
                """), StringComparison.Ordinal))
        {
            // Comments and string literals cannot stand in for the actual receipt.
            errors.Add($"PROCEDURE:{SchemaName}.{procedure} is missing the reviewed active database cutoff projection");
        }
        if (executableCode.Contains("EXECUTEAS", StringComparison.Ordinal))
            errors.Add($"PROCEDURE:{SchemaName}.{procedure} must not use EXECUTE AS");
        if (ContainsDynamicSql(executableCode))
            errors.Add($"PROCEDURE:{SchemaName}.{procedure} must not use dynamic SQL");
        return errors;
    }

    private static async Task ValidatePermissionsAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        await using (var identityCommand = CreateCommand(connection, commandTimeoutSeconds))
        {
            identityCommand.CommandText =
                "SELECT CONVERT(int, IS_ROLEMEMBER(N'coding_agent_runtime'));";
            var membership = await identityCommand.ExecuteScalarAsync(cancellationToken);
            if (membership is not int value || value != 1)
            {
                errors.Add("current SQL database user must be a member of coding_agent_runtime");
            }
        }

        foreach (var rule in PermissionRules)
        {
            await using var command = CreateCommand(connection, commandTimeoutSeconds);
            command.CommandText = rule.IncludeColumnPermissions
                ? """
                    SELECT CONVERT(int,
                        CASE
                            WHEN HAS_PERMS_BY_NAME(@Securable, N'OBJECT', @Permission) IS NULL THEN NULL
                            WHEN HAS_PERMS_BY_NAME(@Securable, N'OBJECT', @Permission) = 1 THEN 1
                            WHEN EXISTS
                            (
                                SELECT 1
                                FROM sys.columns AS columns
                                WHERE columns.object_id = OBJECT_ID(@Securable, N'U')
                                  AND HAS_PERMS_BY_NAME(
                                      @Securable,
                                      N'OBJECT',
                                      @Permission,
                                      columns.name,
                                      N'COLUMN') = 1
                            ) THEN 1
                            ELSE 0
                        END);
                    """
                : "SELECT CONVERT(int, HAS_PERMS_BY_NAME(@Securable, N'OBJECT', @Permission));";
            command.Parameters.Add(new SqlParameter("@Securable", SqlDbType.NVarChar, 776)
            { Value = rule.Securable });
            command.Parameters.Add(new SqlParameter("@Permission", SqlDbType.NVarChar, 60)
            { Value = rule.Permission });
            var result = await command.ExecuteScalarAsync(cancellationToken);
            var granted = result is int value ? value : (int?)null;
            if (granted != rule.ExpectedGranted)
            {
                errors.Add(
                    $"PERMISSION:{rule.Securable}:{rule.Permission} expected " +
                    $"{(rule.ExpectedGranted == 1 ? "granted" : "denied")}, actual " +
                    $"{(granted is null ? "indeterminate" : granted == 1 ? "granted" : "denied")}");
            }
        }
    }
    private static SqlCommand CreateCommand(SqlConnection connection, int commandTimeoutSeconds) =>
        new()
        {
            Connection = connection,
            CommandTimeout = commandTimeoutSeconds
        };

    private static PermissionRule[] CreatePermissionRules()
    {
        var rules = new List<PermissionRule>();
        foreach (var procedure in RequiredProcedures)
        {
            rules.Add(new(
                $"{SchemaName}.{procedure}",
                "EXECUTE",
                IncludeColumnPermissions: false,
                ExpectedGranted: 1));
        }

        foreach (var permission in new[]
                 {
                     "SELECT", "INSERT", "UPDATE", "DELETE", "ALTER", "CONTROL", "TAKE OWNERSHIP"
                 })
        {
            rules.Add(new(
                $"{SchemaName}.{TableName}",
                permission,
                IncludeColumnPermissions: permission is "SELECT" or "INSERT" or "UPDATE",
                ExpectedGranted: 0));
        }

        return [.. rules];
    }

    private static string NormalizeExecutableCode(string definition)
    {
        var normalized = new StringBuilder(definition.Length);
        var blockCommentDepth = 0;
        var inLineComment = false;
        var inString = false;
        var inBracketedIdentifier = false;

        for (var index = 0; index < definition.Length; index++)
        {
            var character = definition[index];
            var next = index + 1 < definition.Length ? definition[index + 1] : '\0';

            if (inLineComment)
            {
                if (character is '\r' or '\n') inLineComment = false;
                continue;
            }
            if (blockCommentDepth > 0)
            {
                if (character == '/' && next == '*')
                {
                    blockCommentDepth++;
                    index++;
                }
                else if (character == '*' && next == '/')
                {
                    blockCommentDepth--;
                    index++;
                }
                continue;
            }
            if (inString)
            {
                if (character != '\'') continue;
                if (next == '\'')
                {
                    index++;
                    continue;
                }
                inString = false;
                continue;
            }
            if (inBracketedIdentifier)
            {
                if (character != ']')
                {
                    normalized.Append(char.ToUpperInvariant(character));
                    continue;
                }
                if (next == ']')
                {
                    normalized.Append(']');
                    index++;
                    continue;
                }
                inBracketedIdentifier = false;
                continue;
            }
            if (character == '-' && next == '-')
            {
                inLineComment = true;
                index++;
                continue;
            }
            if (character == '/' && next == '*')
            {
                blockCommentDepth = 1;
                index++;
                continue;
            }
            if (character == '\'')
            {
                inString = true;
                continue;
            }
            if (character == '[')
            {
                inBracketedIdentifier = true;
                continue;
            }
            if (!char.IsWhiteSpace(character))
                normalized.Append(char.ToUpperInvariant(character));
        }

        return normalized.ToString();
    }

    private static bool ContainsDynamicSql(string executableCode) =>
        executableCode.Contains("SP_EXECUTESQL", StringComparison.Ordinal) ||
        executableCode.Contains("EXEC(", StringComparison.Ordinal) ||
        executableCode.Contains("EXECUTE(", StringComparison.Ordinal) ||
        executableCode.Contains("EXEC@", StringComparison.Ordinal) ||
        executableCode.Contains("EXECUTE@", StringComparison.Ordinal);

    private sealed record ColumnSpecification(
        string Name,
        string Type,
        short MaxLength,
        byte Scale,
        bool Nullable,
        string? Collation)
    {
        public bool Matches(ColumnDefinition actual) =>
            string.Equals(Type, actual.Type, StringComparison.OrdinalIgnoreCase) &&
            MaxLength == actual.MaxLength && Scale == actual.Scale && Nullable == actual.Nullable &&
            string.Equals(Collation, actual.Collation, StringComparison.OrdinalIgnoreCase) &&
            !actual.UserDefined && !actual.Computed && !actual.Identity && !actual.RowGuid &&
            actual.GeneratedAlwaysType == 0 && !actual.Hidden && !actual.Masked &&
            !actual.FileStream && !actual.Sparse && !actual.ColumnSet &&
            actual.EncryptionType is null && actual.DefaultObjectId == 0 && actual.RuleObjectId == 0;

        public string Description =>
            $"{Type}(max_length={MaxLength},scale={Scale},nullable={Nullable}," +
            $"collation={Collation ?? "none"},implicit_behavior=none)";
    }

    private sealed record ColumnDefinition(
        string Name,
        string Type,
        short MaxLength,
        byte Scale,
        bool Nullable,
        string? Collation,
        bool UserDefined,
        bool Computed,
        bool Identity,
        bool RowGuid,
        byte GeneratedAlwaysType,
        bool Hidden,
        bool Masked,
        bool FileStream,
        bool Sparse,
        bool ColumnSet,
        int? EncryptionType,
        int DefaultObjectId,
        int RuleObjectId)
    {
        public string Description =>
            $"{Type}(max_length={MaxLength},scale={Scale},nullable={Nullable}," +
            $"collation={Collation ?? "none"},user_defined={UserDefined},computed={Computed}," +
            $"identity={Identity},rowguid={RowGuid},generated_always_type={GeneratedAlwaysType}," +
            $"hidden={Hidden},masked={Masked},filestream={FileStream},sparse={Sparse}," +
            $"column_set={ColumnSet},encrypted={EncryptionType is not null}," +
            $"default_object={(DefaultObjectId == 0 ? "none" : "present")}," +
            $"rule_object={(RuleObjectId == 0 ? "none" : "present")})";
    }

    private sealed record IndexSpecification(
        string Name,
        byte Type,
        bool Unique,
        bool PrimaryKey,
        bool UniqueConstraint,
        string[] KeyColumns,
        string[] IncludedColumns);

    private sealed record IndexColumn(
        string Name,
        byte KeyOrdinal,
        bool Descending,
        bool Included,
        int IndexColumnId);

    private sealed class MutableIndex(
        byte type,
        bool unique,
        bool primaryKey,
        bool uniqueConstraint,
        bool disabled,
        bool hasFilter,
        string? filterDefinition)
    {
        public byte Type { get; } = type;
        public bool Unique { get; } = unique;
        public bool PrimaryKey { get; } = primaryKey;
        public bool UniqueConstraint { get; } = uniqueConstraint;
        public bool Disabled { get; } = disabled;
        public bool HasFilter { get; } = hasFilter;
        public string? FilterDefinition { get; } = filterDefinition;
        public List<IndexColumn> Columns { get; } = [];
    }

    private sealed record CheckSpecification(string Name, string[] RequiredFragments);
    private sealed record CheckDefinition(bool Disabled, bool NotTrusted, string? Definition);

    private sealed record ForeignKeySpecification(
        string Name,
        string ReferencedTable,
        string[] ParentColumns,
        string[] ReferencedColumns);

    private sealed record ForeignKeyColumn(string ParentColumn, string ReferencedColumn, int Ordinal);

    private sealed class MutableForeignKey(
        string referencedSchema,
        string referencedTable,
        bool disabled,
        bool notTrusted,
        bool notForReplication,
        byte deleteAction,
        byte updateAction)
    {
        public string ReferencedSchema { get; } = referencedSchema;
        public string ReferencedTable { get; } = referencedTable;
        public bool Disabled { get; } = disabled;
        public bool NotTrusted { get; } = notTrusted;
        public bool NotForReplication { get; } = notForReplication;
        public byte DeleteAction { get; } = deleteAction;
        public byte UpdateAction { get; } = updateAction;
        public List<ForeignKeyColumn> Columns { get; } = [];
    }

    private sealed record ProcedureDefinition(string? Definition, int? ExecuteAsPrincipalId);

    private sealed record PermissionRule(
        string Securable,
        string Permission,
        bool IncludeColumnPermissions,
        int ExpectedGranted);
}
