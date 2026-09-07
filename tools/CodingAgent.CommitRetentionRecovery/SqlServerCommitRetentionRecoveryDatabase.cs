using System.Data;
using CodingAgent.Application.Abstractions;
using Microsoft.Data.SqlClient;

namespace CodingAgent.CommitRetentionRecovery;

internal enum CommitRetentionRecoveryDatabaseFailureKind
{
    Policy,
    Conflict,
    Database
}

internal sealed class CommitRetentionRecoveryDatabaseException(
    CommitRetentionRecoveryDatabaseFailureKind failureKind,
    string code) : Exception(code)
{
    internal CommitRetentionRecoveryDatabaseFailureKind FailureKind { get; } = failureKind;
    internal string Code { get; } = code;
}

internal sealed record CommitRetentionRecoverySessionOpenResult(
    ICommitRetentionRecoverySession Session,
    CommitRetentionRecoveryDatabaseResult? ExistingResult);

internal interface ICommitRetentionRecoveryDatabase
{
    Task<CommitRetentionRecoverySessionOpenResult> OpenAsync(
        CommitRetentionRecoveryApproval approval,
        string approvalEnvelopeSha256,
        CancellationToken cancellationToken);
}

internal interface ICommitRetentionRecoverySession : IAsyncDisposable
{
    Task<CommitRetentionRecoveryDatabaseResult> RecordAsync(
        CommitRetentionRecoveryObservation observation,
        CancellationToken cancellationToken);
}

internal sealed class SqlServerCommitRetentionRecoveryDatabase(string connectionString)
    : ICommitRetentionRecoveryDatabase
{
    private const int CommandTimeoutSeconds = 60;
    private const int LockTimeoutMilliseconds = 30000;

    public async Task<CommitRetentionRecoverySessionOpenResult> OpenAsync(
        CommitRetentionRecoveryApproval approval,
        string approvalEnvelopeSha256,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalEnvelopeSha256);

        SqlConnection? connection = null;
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString)
            {
                Pooling = false,
                ApplicationName = "CodingAgent.CommitRetentionRecovery"
            };
            connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await SqlServerCommitRetentionRecoveryPermissionValidator.ValidateAsync(
                connection,
                cancellationToken);
            var lockResource = SourceMutationLockResource.CreateExplicit(
                approval.SourceLockIdentity);
            await AcquireSourceLockAsync(connection, lockResource, cancellationToken);
            var existing = await LoadAsync(
                connection,
                approval,
                approvalEnvelopeSha256,
                cancellationToken);
            var session = new SqlServerCommitRetentionRecoverySession(
                connection,
                lockResource,
                approval,
                approvalEnvelopeSha256);
            connection = null;
            return new(session, existing);
        }
        catch (CommitRetentionRecoveryDatabaseException)
        {
            throw;
        }
        catch (CommitRetentionRecoveryPermissionValidationException exception)
        {
            throw ClassifyPermissionValidationFailure(exception.FailureKind);
        }
        catch (SqlException exception)
        {
            throw ClassifySqlFailure(exception.Number);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            throw Database("DatabaseOpenFailed");
        }
        finally
        {
            if (connection is not null)
                await connection.DisposeAsync();
        }
    }

    internal static CommitRetentionRecoveryDatabaseException ClassifyPermissionValidationFailure(
        CommitRetentionRecoveryPermissionValidationFailureKind failureKind) =>
        failureKind == CommitRetentionRecoveryPermissionValidationFailureKind.Contract
            ? Policy("OperatorPermissionContractViolation")
            : Database("OperatorPermissionValidationIndeterminate");

    internal static CommitRetentionRecoveryDatabaseException ClassifySqlFailure(int errorNumber) =>
        errorNumber switch
        {
            >= 51430 and <= 51439 => new(
                CommitRetentionRecoveryDatabaseFailureKind.Policy,
                $"StoredProcedurePolicy{errorNumber}"),
            >= 51440 and <= 51459 => new(
                CommitRetentionRecoveryDatabaseFailureKind.Conflict,
                $"StoredProcedureConflict{errorNumber}"),
            _ => Database("DatabaseOperationFailed")
        };

    private static async Task AcquireSourceLockAsync(
        SqlConnection connection,
        string resource,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @Result int;
            EXEC @Result = sys.sp_getapplock
                @Resource = @Resource,
                @LockMode = N'Exclusive',
                @LockOwner = N'Session',
                @LockTimeout = @LockTimeout,
                @DbPrincipal = N'public';
            SELECT @Result AS LockResult;
            """;
        command.CommandType = CommandType.Text;
        command.CommandTimeout = CommandTimeoutSeconds;
        Add(command, "@Resource", SqlDbType.NVarChar, resource, 255);
        Add(command, "@LockTimeout", SqlDbType.Int, LockTimeoutMilliseconds);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is not int lockResult || lockResult < 0)
            throw Conflict("SourceMutationLockUnavailable");
    }

    private static async Task<CommitRetentionRecoveryDatabaseResult?> LoadAsync(
        SqlConnection connection,
        CommitRetentionRecoveryApproval approval,
        string approvalEnvelopeSha256,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = CommitRetentionRecoveryProtocol.GetStoredProcedureName;
        command.CommandType = CommandType.StoredProcedure;
        command.CommandTimeout = CommandTimeoutSeconds;
        AddApprovalParameters(command, approval, approvalEnvelopeSha256);
        await using var reader = await command.ExecuteReaderAsync(
            CommandBehavior.SingleResult | CommandBehavior.SingleRow,
            cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw Database("GetStoredProcedureReturnedNoResult");

        var expectedColumns = new[]
        {
            "IsReplay", "RecoveryId", "RetentionId", "CurrentRevision", "CurrentStatus",
            "JobId", "RunId", "RunAttemptId", "WorkspaceId", "WorkspaceGeneration",
            "RepositoryIdentity", "SourceLockIdentity", "ReferenceName", "ExpectedObjectId",
            "ResultingRevision", "ResultingStatus", "RecordedAt", "BeforeStatus",
            "BeforeObjectId", "DeleteStatus", "AfterStatus", "AfterObjectId", "OutcomeCode",
            "Completed"
        };
        ValidateColumns(reader, expectedColumns);
        var isReplay = ReadBoolean(reader, 0);
        ValidateIdentity(reader, approval);
        CommitRetentionRecoveryDatabaseResult? existing = null;
        if (isReplay)
        {
            existing = new(
                false,
                ReadGuid(reader, 1),
                ReadGuid(reader, 2),
                ReadInt64(reader, 14),
                ReadByte(reader, 15),
                ReadDateTimeOffset(reader, 16),
                new(
                    ReadObservationStatus(reader, 17),
                    ReadNullableString(reader, 18),
                    ReadDeleteStatus(reader, 19),
                    ReadObservationStatus(reader, 20),
                    ReadNullableString(reader, 21),
                    ReadString(reader, 22),
                    ReadBoolean(reader, 23)));
            ValidateResult(existing, approval);
        }
        else if (Enumerable.Range(14, 10).Any(index => !reader.IsDBNull(index)))
        {
            throw Database("GetStoredProcedureUnexpectedReplayFields");
        }

        if (await reader.NextResultAsync(cancellationToken))
            throw Database("GetStoredProcedureReturnedAdditionalResultSet");
        return existing;
    }

    private static void ValidateIdentity(
        SqlDataReader reader,
        CommitRetentionRecoveryApproval approval)
    {
        if (ReadGuid(reader, 1) != approval.RecoveryId ||
            ReadGuid(reader, 2) != approval.RetentionId ||
            ReadInt64(reader, 3) != approval.ExpectedRevision ||
            ReadByte(reader, 4) != 3 ||
            ReadGuid(reader, 5) != approval.JobId ||
            ReadGuid(reader, 6) != approval.RunId ||
            ReadGuid(reader, 7) != approval.RunAttemptId ||
            ReadGuid(reader, 8) != approval.WorkspaceId ||
            ReadGuid(reader, 9) != approval.WorkspaceGeneration ||
            !string.Equals(ReadString(reader, 10), approval.RepositoryIdentity, StringComparison.Ordinal) ||
            !string.Equals(ReadString(reader, 11), approval.SourceLockIdentity, StringComparison.Ordinal) ||
            !string.Equals(ReadString(reader, 12), approval.ReferenceName, StringComparison.Ordinal) ||
            !string.Equals(ReadString(reader, 13), approval.ExpectedObjectId, StringComparison.Ordinal))
        {
            throw Database("GetStoredProcedureIdentityMismatch");
        }
    }

    internal static void AddApprovalParameters(
        SqlCommand command,
        CommitRetentionRecoveryApproval approval,
        string approvalEnvelopeSha256)
    {
        Add(command, "@RecoveryId", SqlDbType.UniqueIdentifier, approval.RecoveryId);
        Add(command, "@RetentionId", SqlDbType.UniqueIdentifier, approval.RetentionId);
        Add(command, "@ExpectedRevision", SqlDbType.BigInt, approval.ExpectedRevision);
        Add(command, "@JobId", SqlDbType.UniqueIdentifier, approval.JobId);
        Add(command, "@RunId", SqlDbType.UniqueIdentifier, approval.RunId);
        Add(command, "@RunAttemptId", SqlDbType.UniqueIdentifier, approval.RunAttemptId);
        Add(command, "@WorkspaceId", SqlDbType.UniqueIdentifier, approval.WorkspaceId);
        Add(command, "@WorkspaceGeneration", SqlDbType.UniqueIdentifier, approval.WorkspaceGeneration);
        Add(command, "@RepositoryIdentity", SqlDbType.Char, approval.RepositoryIdentity, 64);
        Add(command, "@SourceLockIdentity", SqlDbType.NVarChar, approval.SourceLockIdentity, 512);
        Add(command, "@SourceLockResource", SqlDbType.NVarChar,
            SourceMutationLockResource.CreateExplicit(approval.SourceLockIdentity), 255);
        Add(command, "@ReferenceName", SqlDbType.NVarChar, approval.ReferenceName, 768);
        Add(command, "@ExpectedObjectId", SqlDbType.VarChar, approval.ExpectedObjectId, 64);
        Add(command, "@ExpectedAdmissionControlVersion", SqlDbType.BigInt,
            approval.ExpectedAdmissionControlVersion);
        Add(command, "@RecoveryContractVersion", SqlDbType.SmallInt,
            approval.RecoveryContractVersion);
        Add(command, "@TransportVersion", SqlDbType.VarChar, approval.TransportVersion, 64);
        Add(command, "@HandlerVersion", SqlDbType.VarChar, approval.HandlerVersion, 64);
        Add(command, "@ReplayManifestSha256", SqlDbType.Char, approval.ReplayManifestSha256, 64);
        Add(command, "@ApprovalEnvelopeSha256", SqlDbType.Char, approvalEnvelopeSha256, 64);
        Add(command, "@AdmissionFreezeEvidenceSha256", SqlDbType.Char,
            approval.AdmissionFreezeEvidenceSha256, 64);
        Add(command, "@WorkerDrainEvidenceSha256", SqlDbType.Char,
            approval.WorkerDrainEvidenceSha256, 64);
        Add(command, "@WorkerFenceEvidenceSha256", SqlDbType.Char,
            approval.WorkerFenceEvidenceSha256, 64);
        Add(command, "@ApprovalEvidenceSha256", SqlDbType.Char,
            approval.ApprovalEvidenceSha256, 64);
        Add(command, "@ChangeTicketSha256", SqlDbType.Char, approval.ChangeTicketSha256, 64);
        Add(command, "@ActorSha256", SqlDbType.Char, approval.ActorSha256, 64);
        Add(command, "@ApprovalIssuedAt", SqlDbType.DateTimeOffset, approval.ApprovalIssuedAt);
        Add(command, "@ApprovalExpiresAt", SqlDbType.DateTimeOffset, approval.ApprovalExpiresAt);
    }

    internal static void Add(
        SqlCommand command,
        string name,
        SqlDbType type,
        object value,
        int? size = null)
    {
        var parameter = command.Parameters.Add(name, type);
        if (size.HasValue)
            parameter.Size = size.Value;
        parameter.Value = value;
    }

    internal static void AddNullable(
        SqlCommand command,
        string name,
        SqlDbType type,
        string? value,
        int size)
    {
        var parameter = command.Parameters.Add(name, type, size);
        parameter.Value = value is null ? DBNull.Value : value;
    }

    internal static void ValidateColumns(SqlDataReader reader, IReadOnlyList<string> expected)
    {
        if (reader.FieldCount != expected.Count)
            throw Database("StoredProcedureResultColumnCountInvalid");
        for (var index = 0; index < expected.Count; index++)
        {
            if (!string.Equals(reader.GetName(index), expected[index], StringComparison.Ordinal))
                throw Database("StoredProcedureResultSchemaInvalid");
        }
    }

    internal static void ValidateResult(
        CommitRetentionRecoveryDatabaseResult result,
        CommitRetentionRecoveryApproval approval)
    {
        if (result.RecoveryId != approval.RecoveryId || result.RetentionId != approval.RetentionId ||
            result.ResultingRevision != approval.ExpectedRevision + 1 ||
            result.ResultingStatus is not (2 or 3) ||
            result.Observation.Completed != (result.ResultingStatus == 2) ||
            !CommitRetentionRecoveryProtocol.AllowedOutcomeCodes.Contains(result.Observation.OutcomeCode))
        {
            throw Database("StoredProcedureResultInvalid");
        }
    }

    internal static Guid ReadGuid(SqlDataReader reader, int ordinal) =>
        !reader.IsDBNull(ordinal) && reader.GetFieldType(ordinal) == typeof(Guid)
            ? reader.GetGuid(ordinal)
            : throw Database("StoredProcedureResultGuidInvalid");
    internal static long ReadInt64(SqlDataReader reader, int ordinal) =>
        !reader.IsDBNull(ordinal) && reader.GetFieldType(ordinal) == typeof(long)
            ? reader.GetInt64(ordinal)
            : throw Database("StoredProcedureResultBigintInvalid");
    internal static byte ReadByte(SqlDataReader reader, int ordinal) =>
        !reader.IsDBNull(ordinal) && reader.GetFieldType(ordinal) == typeof(byte)
            ? reader.GetByte(ordinal)
            : throw Database("StoredProcedureResultTinyintInvalid");
    internal static bool ReadBoolean(SqlDataReader reader, int ordinal) =>
        !reader.IsDBNull(ordinal) && reader.GetFieldType(ordinal) == typeof(bool)
            ? reader.GetBoolean(ordinal)
            : throw Database("StoredProcedureResultBitInvalid");
    internal static string ReadString(SqlDataReader reader, int ordinal) =>
        !reader.IsDBNull(ordinal) && reader.GetFieldType(ordinal) == typeof(string)
            ? reader.GetString(ordinal)
            : throw Database("StoredProcedureResultStringInvalid");
    internal static string? ReadNullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? null
            : reader.GetFieldType(ordinal) == typeof(string)
                ? reader.GetString(ordinal)
                : throw Database("StoredProcedureResultNullableStringInvalid");
    internal static DateTimeOffset ReadDateTimeOffset(SqlDataReader reader, int ordinal) =>
        !reader.IsDBNull(ordinal) && reader.GetFieldType(ordinal) == typeof(DateTimeOffset)
            ? reader.GetFieldValue<DateTimeOffset>(ordinal).ToUniversalTime()
            : throw Database("StoredProcedureResultTimestampInvalid");
    internal static CommitRetentionRecoveryObservationStatus ReadObservationStatus(
        SqlDataReader reader,
        int ordinal)
    {
        var value = ReadByte(reader, ordinal);
        return Enum.IsDefined((CommitRetentionRecoveryObservationStatus)value)
            ? (CommitRetentionRecoveryObservationStatus)value
            : throw Database("StoredProcedureObservationStatusInvalid");
    }
    internal static CommitRetentionRecoveryDeleteStatus ReadDeleteStatus(
        SqlDataReader reader,
        int ordinal)
    {
        var value = ReadByte(reader, ordinal);
        return Enum.IsDefined((CommitRetentionRecoveryDeleteStatus)value)
            ? (CommitRetentionRecoveryDeleteStatus)value
            : throw Database("StoredProcedureDeleteStatusInvalid");
    }

    internal static CommitRetentionRecoveryDatabaseException Policy(string code) =>
        new(CommitRetentionRecoveryDatabaseFailureKind.Policy, code);
    internal static CommitRetentionRecoveryDatabaseException Conflict(string code) =>
        new(CommitRetentionRecoveryDatabaseFailureKind.Conflict, code);
    internal static CommitRetentionRecoveryDatabaseException Database(string code) =>
        new(CommitRetentionRecoveryDatabaseFailureKind.Database, code);
}

internal sealed class SqlServerCommitRetentionRecoverySession(
    SqlConnection connection,
    string lockResource,
    CommitRetentionRecoveryApproval approval,
    string approvalEnvelopeSha256) : ICommitRetentionRecoverySession
{
    private int _disposed;

    public async Task<CommitRetentionRecoveryDatabaseResult> RecordAsync(
        CommitRetentionRecoveryObservation observation,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(observation);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = CommitRetentionRecoveryProtocol.RecordStoredProcedureName;
            command.CommandType = CommandType.StoredProcedure;
            command.CommandTimeout = 60;
            SqlServerCommitRetentionRecoveryDatabase.AddApprovalParameters(
                command,
                approval,
                approvalEnvelopeSha256);
            SqlServerCommitRetentionRecoveryDatabase.Add(
                command, "@BeforeStatus", SqlDbType.TinyInt, (byte)observation.BeforeStatus);
            SqlServerCommitRetentionRecoveryDatabase.AddNullable(
                command, "@BeforeObjectId", SqlDbType.VarChar, observation.BeforeObjectId, 64);
            SqlServerCommitRetentionRecoveryDatabase.Add(
                command, "@DeleteStatus", SqlDbType.TinyInt, (byte)observation.DeleteStatus);
            SqlServerCommitRetentionRecoveryDatabase.Add(
                command, "@AfterStatus", SqlDbType.TinyInt, (byte)observation.AfterStatus);
            SqlServerCommitRetentionRecoveryDatabase.AddNullable(
                command, "@AfterObjectId", SqlDbType.VarChar, observation.AfterObjectId, 64);
            SqlServerCommitRetentionRecoveryDatabase.Add(
                command, "@OutcomeCode", SqlDbType.NVarChar, observation.OutcomeCode, 64);
            SqlServerCommitRetentionRecoveryDatabase.Add(
                command, "@Completed", SqlDbType.Bit, observation.Completed);

            await using var reader = await command.ExecuteReaderAsync(
                CommandBehavior.SingleResult | CommandBehavior.SingleRow,
                cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw SqlServerCommitRetentionRecoveryDatabase.Database(
                    "RecordStoredProcedureReturnedNoResult");
            SqlServerCommitRetentionRecoveryDatabase.ValidateColumns(reader,
            [
                "WasRecorded", "RecoveryId", "RetentionId", "ResultingRevision",
                "ResultingStatus", "RecordedAt", "BeforeStatus", "BeforeObjectId",
                "DeleteStatus", "AfterStatus", "AfterObjectId", "OutcomeCode", "Completed"
            ]);
            var result = new CommitRetentionRecoveryDatabaseResult(
                SqlServerCommitRetentionRecoveryDatabase.ReadBoolean(reader, 0),
                SqlServerCommitRetentionRecoveryDatabase.ReadGuid(reader, 1),
                SqlServerCommitRetentionRecoveryDatabase.ReadGuid(reader, 2),
                SqlServerCommitRetentionRecoveryDatabase.ReadInt64(reader, 3),
                SqlServerCommitRetentionRecoveryDatabase.ReadByte(reader, 4),
                SqlServerCommitRetentionRecoveryDatabase.ReadDateTimeOffset(reader, 5),
                new(
                    SqlServerCommitRetentionRecoveryDatabase.ReadObservationStatus(reader, 6),
                    SqlServerCommitRetentionRecoveryDatabase.ReadNullableString(reader, 7),
                    SqlServerCommitRetentionRecoveryDatabase.ReadDeleteStatus(reader, 8),
                    SqlServerCommitRetentionRecoveryDatabase.ReadObservationStatus(reader, 9),
                    SqlServerCommitRetentionRecoveryDatabase.ReadNullableString(reader, 10),
                    SqlServerCommitRetentionRecoveryDatabase.ReadString(reader, 11),
                    SqlServerCommitRetentionRecoveryDatabase.ReadBoolean(reader, 12)));
            SqlServerCommitRetentionRecoveryDatabase.ValidateResult(result, approval);
            if (await reader.NextResultAsync(cancellationToken))
                throw SqlServerCommitRetentionRecoveryDatabase.Database(
                    "RecordStoredProcedureReturnedAdditionalResultSet");
            return result;
        }
        catch (CommitRetentionRecoveryDatabaseException)
        {
            throw;
        }
        catch (SqlException exception)
        {
            throw SqlServerCommitRetentionRecoveryDatabase.ClassifySqlFailure(exception.Number);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            throw SqlServerCommitRetentionRecoveryDatabase.Database("DatabaseRecordFailed");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            if (connection.State == ConnectionState.Open)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "EXEC sys.sp_releaseapplock @Resource, N'Session', N'public';";
                command.CommandType = CommandType.Text;
                command.CommandTimeout = 15;
                SqlServerCommitRetentionRecoveryDatabase.Add(
                    command, "@Resource", SqlDbType.NVarChar, lockResource, 255);
                await command.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
        catch
        {
            // Closing the non-pooled session is the fail-closed release path.
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }
}
