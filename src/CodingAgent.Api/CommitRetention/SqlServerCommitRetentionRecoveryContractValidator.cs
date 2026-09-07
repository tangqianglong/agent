using System.Data;
using System.Text;
using CodingAgent.Api.Jobs;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.CommitRetention;

/// <summary>
/// Validates the append-only evidence and reviewed SQL authority used by the offline
/// CommitRetention ManualRecovery tool. The production runtime validates visible metadata
/// and proves that it cannot invoke the recovery authority or read/write recovery evidence.
/// </summary>
internal static class SqlServerCommitRetentionRecoveryContractValidator
{
    private const string SchemaName = "agent";
    private const string TableName = "AgentRetainedGitReferenceRecoveries";
    private const string ParentTableName = "AgentRetainedGitReferences";
    private const string TriggerName = "TR_AgentRetainedGitReferenceRecoveries_Immutable";
    private const string BinaryCollation = "Latin1_General_100_BIN2";

    internal static readonly string[] RequiredProcedures =
    [
        "GetRetainedGitReferenceForRecovery",
        "RecordRetainedGitReferenceRecovery"
    ];

    private static readonly ColumnSpecification[] RequiredColumns =
    [
        new("RecoveryId", "uniqueidentifier", 16, 0, false, null),
        new("RetentionId", "uniqueidentifier", 16, 0, false, null),
        new("ApprovalEnvelopeSha256", "char", 64, 0, false, BinaryCollation),
        new("ExpectedRevision", "bigint", 8, 0, false, null),
        new("JobId", "uniqueidentifier", 16, 0, false, null),
        new("RunId", "uniqueidentifier", 16, 0, false, null),
        new("RunAttemptId", "uniqueidentifier", 16, 0, false, null),
        new("WorkspaceId", "uniqueidentifier", 16, 0, false, null),
        new("WorkspaceGeneration", "uniqueidentifier", 16, 0, false, null),
        new("RepositoryIdentity", "char", 64, 0, false, BinaryCollation),
        new("SourceLockIdentity", "nvarchar", 1024, 0, false, BinaryCollation),
        new("ReferenceName", "nvarchar", 1536, 0, false, BinaryCollation),
        new("ExpectedObjectId", "varchar", 64, 0, false, BinaryCollation),
        new("ExpectedAdmissionControlVersion", "bigint", 8, 0, false, null),
        new("RecoveryContractVersion", "smallint", 2, 0, false, null),
        new("TransportVersion", "varchar", 64, 0, false, BinaryCollation),
        new("HandlerVersion", "varchar", 64, 0, false, BinaryCollation),
        new("ReplayManifestSha256", "char", 64, 0, false, BinaryCollation),
        new("AdmissionFreezeEvidenceSha256", "char", 64, 0, false, BinaryCollation),
        new("WorkerDrainEvidenceSha256", "char", 64, 0, false, BinaryCollation),
        new("WorkerFenceEvidenceSha256", "char", 64, 0, false, BinaryCollation),
        new("ApprovalEvidenceSha256", "char", 64, 0, false, BinaryCollation),
        new("ChangeTicketSha256", "char", 64, 0, false, BinaryCollation),
        new("ActorSha256", "char", 64, 0, false, BinaryCollation),
        new("ApprovalIssuedAt", "datetimeoffset", 10, 7, false, null),
        new("ApprovalExpiresAt", "datetimeoffset", 10, 7, false, null),
        new("BeforeStatus", "tinyint", 1, 0, false, null),
        new("BeforeObjectId", "varchar", 64, 0, true, BinaryCollation),
        new("DeleteStatus", "tinyint", 1, 0, false, null),
        new("AfterStatus", "tinyint", 1, 0, false, null),
        new("AfterObjectId", "varchar", 64, 0, true, BinaryCollation),
        new("OutcomeCode", "nvarchar", 128, 0, false, BinaryCollation),
        new("Completed", "bit", 1, 0, false, null),
        new("ResultingRevision", "bigint", 8, 0, false, null),
        new("ResultingStatus", "tinyint", 1, 0, false, null),
        new("RecordedAt", "datetimeoffset", 10, 7, false, null)
    ];

    private static readonly IndexSpecification[] RequiredIndexes =
    [
        new("PK_AgentRetainedGitReferenceRecoveries", 1, true, true, false, ["RecoveryId"]),
        new(
            "UQ_AgentRetainedGitReferenceRecoveries_RetentionRevision",
            2,
            true,
            false,
            true,
            ["RetentionId", "ExpectedRevision"])
    ];

    private static readonly CheckSpecification[] RequiredChecks =
    [
        new(
            "CK_AgentRetainedGitReferenceRecoveries_Identity",
            [
                "RecoveryId <> '00000000-0000-0000-0000-000000000000'",
                "RetentionId <> '00000000-0000-0000-0000-000000000000'",
                "JobId <> '00000000-0000-0000-0000-000000000000'",
                "RunId <> '00000000-0000-0000-0000-000000000000'",
                "RunAttemptId <> '00000000-0000-0000-0000-000000000000'",
                "WorkspaceId <> '00000000-0000-0000-0000-000000000000'",
                "WorkspaceGeneration <> '00000000-0000-0000-0000-000000000000'",
                "ExpectedRevision >= 0",
                "ExpectedAdmissionControlVersion >= 1",
                "RecoveryContractVersion = 1",
                "NULLIF(LTRIM(RTRIM(SourceLockIdentity)), N'') IS NOT NULL",
                "PATINDEX",
                "NCHAR(127)"
            ]),
        new(
            "CK_AgentRetainedGitReferenceRecoveries_Digests",
            [
                "RepositoryIdentity NOT LIKE '%[^0-9a-f]%'",
                "ApprovalEnvelopeSha256 NOT LIKE '%[^0-9a-f]%'",
                "ReplayManifestSha256 NOT LIKE '%[^0-9a-f]%'",
                "AdmissionFreezeEvidenceSha256 NOT LIKE '%[^0-9a-f]%'",
                "WorkerDrainEvidenceSha256 NOT LIKE '%[^0-9a-f]%'",
                "WorkerFenceEvidenceSha256 NOT LIKE '%[^0-9a-f]%'",
                "ApprovalEvidenceSha256 NOT LIKE '%[^0-9a-f]%'",
                "ChangeTicketSha256 NOT LIKE '%[^0-9a-f]%'",
                "ActorSha256 NOT LIKE '%[^0-9a-f]%'",
                "LEN(ExpectedObjectId) IN (40, 64)",
                "ExpectedObjectId NOT LIKE '%[^0-9a-f]%'"
            ]),
        new(
            "CK_AgentRetainedGitReferenceRecoveries_Reference",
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
            "CK_AgentRetainedGitReferenceRecoveries_Observation",
            [
                "BeforeStatus BETWEEN 0 AND 3",
                "AfterStatus BETWEEN 0 AND 3",
                "DeleteStatus BETWEEN 0 AND 5",
                "BeforeStatus = 2 AND BeforeObjectId IS NOT NULL",
                "BeforeStatus <> 2 AND BeforeObjectId IS NULL",
                "AfterStatus = 2 AND AfterObjectId IS NOT NULL",
                "AfterStatus <> 2 AND AfterObjectId IS NULL",
                "LEN(BeforeObjectId) IN (40, 64)",
                "LEN(AfterObjectId) IN (40, 64)"
            ]),
        new(
            "CK_AgentRetainedGitReferenceRecoveries_Outcome",
            [
                "N'reference-already-missing'",
                "N'reference-deleted'",
                "N'reference-moved'",
                "N'repository-safety-check-failed'",
                "N'reference-inspection-failed'",
                "N'delete-conflict'",
                "N'delete-command-failed'",
                "N'delete-outcome-indeterminate'",
                "N'delete-outcome-unverified'",
                "ResultingRevision = ExpectedRevision + 1",
                "Completed = 1 AND ResultingStatus = 2 AND AfterStatus = 1",
                "Completed = 0 AND ResultingStatus = 3"
            ]),
        new(
            "CK_AgentRetainedGitReferenceRecoveries_Time",
            [
                "ApprovalIssuedAt < ApprovalExpiresAt",
                "DATEDIFF_BIG(SECOND, ApprovalIssuedAt, ApprovalExpiresAt) BETWEEN 1 AND 86400",
                "RecordedAt >= ApprovalIssuedAt"
            ])
    ];

    internal static async Task ValidateAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(errors);
        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException(
                "CommitRetention recovery validation requires an open SQL connection.");
        }
        if (commandTimeoutSeconds is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(commandTimeoutSeconds));

        cancellationToken.ThrowIfCancellationRequested();
        await ValidateObjectSetAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateColumnsAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateDefaultConstraintsAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateIndexesAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateChecksAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateForeignKeysAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateTriggerAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateProceduresAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
        await ValidateRuntimePermissionsAsync(connection, commandTimeoutSeconds, errors, cancellationToken);
    }

    private static async Task ValidateObjectSetAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var found = new List<(string Name, string Type)>();
        await using var command = CreateCommand(connection, commandTimeoutSeconds);
        command.CommandText = """
            SELECT object_value.name, object_value.type
            FROM sys.schemas AS schema_value
            INNER JOIN sys.objects AS object_value ON object_value.schema_id = schema_value.schema_id
            WHERE schema_value.name = N'agent'
              AND object_value.name LIKE N'AgentRetainedGitReferenceRecover%'
            ORDER BY object_value.name;
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            found.Add((reader.GetString(0), reader.GetString(1).Trim()));

        var exact = found.Where(value =>
            string.Equals(value.Name, TableName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact.Length == 0)
            errors.Add($"missing TABLE:{SchemaName}.{TableName}");
        else if (exact.Length != 1 || !string.Equals(exact[0].Type, "U", StringComparison.Ordinal))
            errors.Add($"TABLE:{SchemaName}.{TableName} is not an ordinary user table");

        foreach (var unexpected in found.Where(value =>
                     !string.Equals(value.Name, TableName, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add($"unexpected RECOVERY_OBJECT:{SchemaName}.{unexpected.Name}:{unexpected.Type}");
        }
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
            SELECT column_value.name, type_value.name, column_value.max_length, column_value.scale,
                   column_value.is_nullable, column_value.collation_name, type_value.is_user_defined,
                   column_value.is_computed, column_value.is_identity, column_value.is_rowguidcol,
                   column_value.generated_always_type, column_value.is_hidden, column_value.is_masked,
                   column_value.is_filestream, column_value.is_sparse, column_value.is_column_set,
                   column_value.encryption_type, column_value.default_object_id,
                   column_value.rule_object_id
            FROM sys.schemas AS schema_value
            INNER JOIN sys.tables AS table_value ON table_value.schema_id = schema_value.schema_id
            INNER JOIN sys.columns AS column_value ON column_value.object_id = table_value.object_id
            INNER JOIN sys.types AS type_value ON type_value.user_type_id = column_value.user_type_id
            WHERE schema_value.name = N'agent'
              AND table_value.name = N'AgentRetainedGitReferenceRecoveries';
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

    private static async Task ValidateDefaultConstraintsAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, commandTimeoutSeconds);
        command.CommandText = """
            SELECT default_value.name, column_value.name
            FROM sys.schemas AS schema_value
            INNER JOIN sys.tables AS table_value ON table_value.schema_id = schema_value.schema_id
            INNER JOIN sys.default_constraints AS default_value
                ON default_value.parent_object_id = table_value.object_id
            INNER JOIN sys.columns AS column_value
                ON column_value.object_id = default_value.parent_object_id
               AND column_value.column_id = default_value.parent_column_id
            WHERE schema_value.name = N'agent'
              AND table_value.name = N'AgentRetainedGitReferenceRecoveries'
            ORDER BY default_value.name;
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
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
            SELECT index_value.name, index_value.type, index_value.is_unique,
                   index_value.is_primary_key, index_value.is_unique_constraint,
                   index_value.is_disabled, index_value.has_filter, index_value.filter_definition,
                   column_value.name, index_column.key_ordinal,
                   index_column.is_descending_key, index_column.is_included_column,
                   index_column.index_column_id
            FROM sys.schemas AS schema_value
            INNER JOIN sys.tables AS table_value ON table_value.schema_id = schema_value.schema_id
            INNER JOIN sys.indexes AS index_value ON index_value.object_id = table_value.object_id
            INNER JOIN sys.index_columns AS index_column
                ON index_column.object_id = index_value.object_id
               AND index_column.index_id = index_value.index_id
            INNER JOIN sys.columns AS column_value
                ON column_value.object_id = index_column.object_id
               AND column_value.column_id = index_column.column_id
            WHERE schema_value.name = N'agent'
              AND table_value.name = N'AgentRetainedGitReferenceRecoveries'
              AND index_value.name IS NOT NULL
            ORDER BY index_value.name, index_column.index_column_id;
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
            index.Columns.Add(new(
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
            var includes = found.Columns.Where(column => column.Included).ToArray();
            if (found.Type != expected.Type || found.Unique != expected.Unique ||
                found.PrimaryKey != expected.PrimaryKey ||
                found.UniqueConstraint != expected.UniqueConstraint || found.Disabled ||
                found.HasFilter || !string.IsNullOrWhiteSpace(found.FilterDefinition) ||
                keys.Any(column => column.Descending) || includes.Length != 0 ||
                !keys.Select(column => column.Name).SequenceEqual(
                    expected.KeyColumns,
                    StringComparer.OrdinalIgnoreCase))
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
            SELECT check_value.name, check_value.is_disabled, check_value.is_not_trusted,
                   check_value.is_not_for_replication, check_value.definition
            FROM sys.schemas AS schema_value
            INNER JOIN sys.tables AS table_value ON table_value.schema_id = schema_value.schema_id
            INNER JOIN sys.check_constraints AS check_value
                ON check_value.parent_object_id = table_value.object_id
            WHERE schema_value.name = N'agent'
              AND table_value.name = N'AgentRetainedGitReferenceRecoveries';
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            actual[reader.GetString(0)] = new(
                reader.GetBoolean(1),
                reader.GetBoolean(2),
                reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetString(4));
        }

        foreach (var expected in RequiredChecks)
        {
            if (!actual.TryGetValue(expected.Name, out var found))
            {
                errors.Add($"missing CHECK_CONSTRAINT:{SchemaName}.{TableName}.{expected.Name}");
                continue;
            }
            if (found.Disabled || found.NotTrusted || found.NotForReplication ||
                string.IsNullOrWhiteSpace(found.Definition))
            {
                errors.Add(
                    $"CHECK_CONSTRAINT:{SchemaName}.{TableName}.{expected.Name} " +
                    "must be enabled, trusted, enforced for replication, and visible");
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
                        $"CHECK_CONSTRAINT:{SchemaName}.{TableName}.{expected.Name} " +
                        $"is missing required predicate fragment: {fragment}");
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
            SELECT foreign_key.name, referenced_schema.name, referenced_table.name,
                   foreign_key.is_disabled, foreign_key.is_not_trusted,
                   foreign_key.is_not_for_replication,
                   foreign_key.delete_referential_action, foreign_key.update_referential_action,
                   parent_column.name, referenced_column.name,
                   foreign_key_column.constraint_column_id
            FROM sys.schemas AS parent_schema
            INNER JOIN sys.tables AS parent_table ON parent_table.schema_id = parent_schema.schema_id
            INNER JOIN sys.foreign_keys AS foreign_key
                ON foreign_key.parent_object_id = parent_table.object_id
            INNER JOIN sys.foreign_key_columns AS foreign_key_column
                ON foreign_key_column.constraint_object_id = foreign_key.object_id
            INNER JOIN sys.columns AS parent_column
                ON parent_column.object_id = parent_table.object_id
               AND parent_column.column_id = foreign_key_column.parent_column_id
            INNER JOIN sys.tables AS referenced_table
                ON referenced_table.object_id = foreign_key.referenced_object_id
            INNER JOIN sys.schemas AS referenced_schema
                ON referenced_schema.schema_id = referenced_table.schema_id
            INNER JOIN sys.columns AS referenced_column
                ON referenced_column.object_id = referenced_table.object_id
               AND referenced_column.column_id = foreign_key_column.referenced_column_id
            WHERE parent_schema.name = N'agent'
              AND parent_table.name = N'AgentRetainedGitReferenceRecoveries'
            ORDER BY foreign_key.name, foreign_key_column.constraint_column_id;
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            if (!actual.TryGetValue(name, out var foreignKey))
            {
                foreignKey = new(
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetBoolean(3),
                    reader.GetBoolean(4),
                    reader.GetBoolean(5),
                    reader.GetByte(6),
                    reader.GetByte(7));
                actual.Add(name, foreignKey);
            }
            foreignKey.Columns.Add(new(
                reader.GetString(8),
                reader.GetString(9),
                reader.GetInt32(10)));
        }

        const string expectedName = "FK_AgentRetainedGitReferenceRecoveries_Retention";
        if (!actual.TryGetValue(expectedName, out var found))
        {
            errors.Add($"missing FOREIGN_KEY:{SchemaName}.{TableName}.{expectedName}");
        }
        else
        {
            var columns = found.Columns.OrderBy(column => column.Ordinal).ToArray();
            if (!string.Equals(found.ReferencedSchema, SchemaName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(found.ReferencedTable, ParentTableName, StringComparison.OrdinalIgnoreCase) ||
                found.Disabled || found.NotTrusted || found.NotForReplication ||
                found.DeleteAction != 0 || found.UpdateAction != 0 || columns.Length != 1 ||
                !string.Equals(columns[0].ParentColumn, "RetentionId", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(columns[0].ReferencedColumn, "RetentionId", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"FOREIGN_KEY:{SchemaName}.{TableName}.{expectedName} has an incompatible definition or trust state");
            }
        }

        foreach (var unexpected in actual.Keys.Where(name =>
                     !string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add($"unexpected FOREIGN_KEY:{SchemaName}.{TableName}.{unexpected}");
        }
    }

    private static async Task ValidateTriggerAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, MutableTrigger>(StringComparer.OrdinalIgnoreCase);
        await using var command = CreateCommand(connection, commandTimeoutSeconds);
        command.CommandText = """
            SELECT trigger_value.name, trigger_value.is_disabled,
                   trigger_value.is_instead_of_trigger, trigger_value.is_not_for_replication,
                   module_value.definition, module_value.execute_as_principal_id,
                   event_value.type_desc
            FROM sys.schemas AS schema_value
            INNER JOIN sys.tables AS table_value ON table_value.schema_id = schema_value.schema_id
            INNER JOIN sys.triggers AS trigger_value ON trigger_value.parent_id = table_value.object_id
            LEFT JOIN sys.sql_modules AS module_value ON module_value.object_id = trigger_value.object_id
            LEFT JOIN sys.trigger_events AS event_value ON event_value.object_id = trigger_value.object_id
            WHERE schema_value.name = N'agent'
              AND table_value.name = N'AgentRetainedGitReferenceRecoveries'
              AND trigger_value.parent_class = 1
            ORDER BY trigger_value.name, event_value.type_desc;
            """;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            if (!actual.TryGetValue(name, out var trigger))
            {
                trigger = new(
                    reader.GetBoolean(1),
                    reader.GetBoolean(2),
                    reader.GetBoolean(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5));
                actual.Add(name, trigger);
            }
            if (!reader.IsDBNull(6))
                trigger.Events.Add(reader.GetString(6));
        }

        if (!actual.TryGetValue(TriggerName, out var found))
        {
            errors.Add($"missing TRIGGER:{SchemaName}.{TableName}.{TriggerName}");
        }
        else
        {
            var expectedEvents = new HashSet<string>(["DELETE", "UPDATE"], StringComparer.OrdinalIgnoreCase);
            if (found.Disabled || found.InsteadOf || found.NotForReplication ||
                found.ExecuteAsPrincipalId is not null ||
                !expectedEvents.SetEquals(found.Events) || string.IsNullOrWhiteSpace(found.Definition))
            {
                errors.Add(
                    $"TRIGGER:{SchemaName}.{TableName}.{TriggerName} must be enabled AFTER UPDATE/DELETE, " +
                    "execute as CALLER, and expose a definition");
            }
            else
            {
                var executable = NormalizeExecutableCode(found.Definition);
                if (!executable.Contains("SETNOCOUNTON", StringComparison.Ordinal) ||
                    !executable.Contains("THROW51430", StringComparison.Ordinal))
                {
                    errors.Add(
                        $"TRIGGER:{SchemaName}.{TableName}.{TriggerName} is missing the reviewed append-only guard");
                }
                if (executable.Contains("EXECUTEAS", StringComparison.Ordinal))
                    errors.Add($"TRIGGER:{SchemaName}.{TableName}.{TriggerName} must not use EXECUTE AS");
                if (ContainsDynamicSql(executable))
                    errors.Add($"TRIGGER:{SchemaName}.{TableName}.{TriggerName} must not use dynamic SQL");
            }
        }

        foreach (var unexpected in actual.Keys.Where(name =>
                     !string.Equals(name, TriggerName, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add($"unexpected TRIGGER:{SchemaName}.{TableName}.{unexpected}");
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
            SELECT procedure_value.name, module_value.definition,
                   module_value.execute_as_principal_id
            FROM sys.schemas AS schema_value
            INNER JOIN sys.procedures AS procedure_value
                ON procedure_value.schema_id = schema_value.schema_id
            LEFT JOIN sys.sql_modules AS module_value
                ON module_value.object_id = procedure_value.object_id
            WHERE schema_value.name = N'agent';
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
            foreach (var error in SqlServerCommitRetentionContractValidator.ValidateProcedureDefinition(
                         procedure,
                         found.Definition,
                         found.ExecuteAsPrincipalId))
            {
                errors.Add(error);
            }
        }

        foreach (var unexpected in actual.Keys.Where(IsUnexpectedRecoveryProcedure))
            errors.Add($"unexpected RECOVERY_PROCEDURE:{SchemaName}.{unexpected}");
    }

    private static bool IsUnexpectedRecoveryProcedure(string name) =>
        name.Contains("RetainedGitReference", StringComparison.OrdinalIgnoreCase) &&
        name.Contains("Recovery", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(name, "MarkRetainedGitReferenceManualRecovery", StringComparison.OrdinalIgnoreCase) &&
        !RequiredProcedures.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static async Task ValidateRuntimePermissionsAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        foreach (var procedure in RequiredProcedures)
        {
            await ValidatePermissionAsync(
                connection,
                commandTimeoutSeconds,
                $"{SchemaName}.{procedure}",
                "EXECUTE",
                false,
                errors,
                cancellationToken);
        }

        foreach (var permission in new[]
                 {
                     "SELECT", "INSERT", "UPDATE", "DELETE", "ALTER", "CONTROL", "TAKE OWNERSHIP"
                 })
        {
            await ValidatePermissionAsync(
                connection,
                commandTimeoutSeconds,
                $"{SchemaName}.{TableName}",
                permission,
                permission is "SELECT" or "INSERT" or "UPDATE",
                errors,
                cancellationToken);
        }
    }

    private static async Task ValidatePermissionAsync(
        SqlConnection connection,
        int commandTimeoutSeconds,
        string securable,
        string permission,
        bool includeColumnPermissions,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, commandTimeoutSeconds);
        command.CommandText = includeColumnPermissions
            ? """
                SELECT CONVERT(int,
                    CASE
                        WHEN HAS_PERMS_BY_NAME(@Securable, N'OBJECT', @Permission) IS NULL THEN NULL
                        WHEN HAS_PERMS_BY_NAME(@Securable, N'OBJECT', @Permission) = 1 THEN 1
                        WHEN EXISTS
                        (
                            SELECT 1
                            FROM sys.columns AS column_value
                            WHERE column_value.object_id = OBJECT_ID(@Securable, N'U')
                              AND HAS_PERMS_BY_NAME(
                                  @Securable,
                                  N'OBJECT',
                                  @Permission,
                                  column_value.name,
                                  N'COLUMN') = 1
                        ) THEN 1
                        ELSE 0
                    END);
                """
            : "SELECT CONVERT(int, HAS_PERMS_BY_NAME(@Securable, N'OBJECT', @Permission));";
        command.Parameters.Add(new SqlParameter("@Securable", SqlDbType.NVarChar, 776)
        { Value = securable });
        command.Parameters.Add(new SqlParameter("@Permission", SqlDbType.NVarChar, 60)
        { Value = permission });
        var result = await command.ExecuteScalarAsync(cancellationToken);
        var granted = result is int value ? value : (int?)null;
        if (granted != 0)
        {
            errors.Add(
                $"PERMISSION:{securable}:{permission} expected denied, actual " +
                $"{(granted is null ? "indeterminate" : granted == 1 ? "granted" : "denied")}");
        }
    }

    private static SqlCommand CreateCommand(SqlConnection connection, int commandTimeoutSeconds) =>
        new()
        {
            Connection = connection,
            CommandTimeout = commandTimeoutSeconds
        };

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
        string[] KeyColumns);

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
    private sealed record CheckDefinition(
        bool Disabled,
        bool NotTrusted,
        bool NotForReplication,
        string? Definition);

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

    private sealed class MutableTrigger(
        bool disabled,
        bool insteadOf,
        bool notForReplication,
        string? definition,
        int? executeAsPrincipalId)
    {
        public bool Disabled { get; } = disabled;
        public bool InsteadOf { get; } = insteadOf;
        public bool NotForReplication { get; } = notForReplication;
        public string? Definition { get; } = definition;
        public int? ExecuteAsPrincipalId { get; } = executeAsPrincipalId;
        public HashSet<string> Events { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record ProcedureDefinition(string? Definition, int? ExecuteAsPrincipalId);
}
