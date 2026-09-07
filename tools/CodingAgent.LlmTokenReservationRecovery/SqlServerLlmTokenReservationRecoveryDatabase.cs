using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace CodingAgent.LlmTokenReservationRecovery;

internal enum LlmTokenReservationRecoveryDatabaseFailureKind
{
    Policy,
    Conflict,
    Database
}

internal sealed class LlmTokenReservationRecoveryDatabaseException(
    LlmTokenReservationRecoveryDatabaseFailureKind failureKind,
    string code) : Exception(code)
{
    internal LlmTokenReservationRecoveryDatabaseFailureKind FailureKind { get; } = failureKind;

    internal string Code { get; } = code;
}

internal interface ILlmTokenReservationRecoveryDatabase
{
    Task<LlmTokenReservationRecoveryDatabaseResult> ApplyAsync(
        LlmTokenReservationRecoveryApproval approval,
        CancellationToken cancellationToken);
}

internal sealed class SqlServerLlmTokenReservationRecoveryDatabase(
    string connectionString) : ILlmTokenReservationRecoveryDatabase
{
    private const int CommandTimeoutSeconds = 60;

    public async Task<LlmTokenReservationRecoveryDatabaseResult> ApplyAsync(
        LlmTokenReservationRecoveryApproval approval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);

        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString)
            {
                Pooling = false,
                ApplicationName = "CodingAgent.LlmTokenReservationRecovery"
            };
            await using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await SqlServerLlmTokenReservationRecoveryPermissionValidator.ValidateAsync(
                connection,
                cancellationToken);
            await using var command = CreateCommand(connection, approval);
            await using var reader = await command.ExecuteReaderAsync(
                CommandBehavior.SequentialAccess,
                cancellationToken);
            return await ReadResultAsync(reader, approval.RecoveryId, cancellationToken);
        }
        catch (LlmTokenReservationRecoveryDatabaseException)
        {
            throw;
        }
        catch (LlmTokenReservationRecoveryPermissionValidationException exception)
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
            throw Database("DatabaseOperationFailed");
        }
    }

    internal static LlmTokenReservationRecoveryDatabaseException ClassifyPermissionValidationFailure(
        LlmTokenReservationRecoveryPermissionValidationFailureKind failureKind) =>
        failureKind switch
        {
            LlmTokenReservationRecoveryPermissionValidationFailureKind.Contract => new(
                LlmTokenReservationRecoveryDatabaseFailureKind.Policy,
                "OperatorPermissionContractViolation"),
            _ => Database("OperatorPermissionValidationIndeterminate")
        };

    internal static async Task<LlmTokenReservationRecoveryDatabaseResult> ReadResultAsync(
        DbDataReader reader,
        Guid expectedRecoveryId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();

        ValidateResultColumns(reader);
        if (!await reader.ReadAsync(cancellationToken))
            throw Database("StoredProcedureReturnedNoResult");

        if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2))
            throw Database("StoredProcedureResultInvalid");

        var result = new LlmTokenReservationRecoveryDatabaseResult(
            reader.GetBoolean(0),
            reader.GetGuid(1),
            reader.GetFieldValue<DateTimeOffset>(2).ToUniversalTime());

        if (await reader.ReadAsync(cancellationToken))
            throw Database("StoredProcedureReturnedAdditionalRow");
        if (await reader.NextResultAsync(cancellationToken))
            throw Database("StoredProcedureReturnedAdditionalResultSet");
        if (result.RecoveryId != expectedRecoveryId)
            throw Database("StoredProcedureRecoveryIdMismatch");
        if (result.AppliedAt == default)
            throw Database("StoredProcedureResultInvalid");

        return result;
    }

    private static void ValidateResultColumns(DbDataReader reader)
    {
        var expectedColumns = new (string Name, Type FieldType)[]
        {
            ("WasApplied", typeof(bool)),
            ("RecoveryId", typeof(Guid)),
            ("AppliedAt", typeof(DateTimeOffset))
        };

        if (reader.FieldCount != expectedColumns.Length)
            throw Database("StoredProcedureResultSchemaInvalid");

        for (var ordinal = 0; ordinal < expectedColumns.Length; ordinal++)
        {
            var expected = expectedColumns[ordinal];
            if (!string.Equals(reader.GetName(ordinal), expected.Name, StringComparison.Ordinal) ||
                reader.GetFieldType(ordinal) != expected.FieldType)
            {
                throw Database("StoredProcedureResultSchemaInvalid");
            }
        }
    }

    internal static LlmTokenReservationRecoveryDatabaseException ClassifySqlFailure(
        int errorNumber) =>
        errorNumber switch
        {
            >= 51356 and <= 51360 => new(
                LlmTokenReservationRecoveryDatabaseFailureKind.Policy,
                $"StoredProcedurePolicy{errorNumber}"),
            >= 51361 and <= 51368 => new(
                LlmTokenReservationRecoveryDatabaseFailureKind.Conflict,
                $"StoredProcedureConflict{errorNumber}"),
            _ => Database("DatabaseOperationFailed")
        };

    private static LlmTokenReservationRecoveryDatabaseException Database(string code) =>
        new(LlmTokenReservationRecoveryDatabaseFailureKind.Database, code);

    internal static SqlCommand CreateCommand(
        SqlConnection connection,
        LlmTokenReservationRecoveryApproval approval)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(approval);

        var command = connection.CreateCommand();
        command.CommandText = LlmTokenReservationRecoveryProtocol.StoredProcedureName;
        command.CommandType = CommandType.StoredProcedure;
        command.CommandTimeout = CommandTimeoutSeconds;

        Add(command, "@RecoveryId", SqlDbType.UniqueIdentifier, approval.RecoveryId);
        Add(command, "@RunAttemptId", SqlDbType.UniqueIdentifier, approval.RunAttemptId);
        Add(command, "@OperationId", SqlDbType.UniqueIdentifier, approval.OperationId);
        Add(command, "@DispatchNo", SqlDbType.Int, approval.DispatchNo);
        Add(
            command,
            "@RecoveryContractVersion",
            SqlDbType.SmallInt,
            approval.RecoveryContractVersion);
        Add(command, "@HandlerVersion", SqlDbType.NVarChar, approval.HandlerVersion, size: 256);
        Add(
            command,
            "@OperationInputHash",
            SqlDbType.VarChar,
            approval.OperationInputHash,
            size: 128);
        Add(command, "@RequestHash", SqlDbType.VarChar, approval.RequestHash, size: 128);
        Add(
            command,
            "@ExpectedRunAttemptFencingToken",
            SqlDbType.BigInt,
            approval.ExpectedRunAttemptFencingToken);
        Add(
            command,
            "@ExpectedDispatchFencingToken",
            SqlDbType.BigInt,
            approval.ExpectedDispatchFencingToken);
        Add(command, "@ReservedInputTokens", SqlDbType.BigInt, approval.ReservedInputTokens);
        Add(command, "@ReservedOutputTokens", SqlDbType.BigInt, approval.ReservedOutputTokens);
        Add(command, "@ReservedTotalTokens", SqlDbType.BigInt, approval.ReservedTotalTokens);
        Add(
            command,
            "@RunReservedInputTokensBefore",
            SqlDbType.BigInt,
            approval.RunReservedInputTokensBefore);
        Add(
            command,
            "@RunReservedOutputTokensBefore",
            SqlDbType.BigInt,
            approval.RunReservedOutputTokensBefore);
        Add(
            command,
            "@RunReservedTotalTokensBefore",
            SqlDbType.BigInt,
            approval.RunReservedTotalTokensBefore);
        Add(
            command,
            "@RunReservedInputTokensAfter",
            SqlDbType.BigInt,
            approval.RunReservedInputTokensAfter);
        Add(
            command,
            "@RunReservedOutputTokensAfter",
            SqlDbType.BigInt,
            approval.RunReservedOutputTokensAfter);
        Add(
            command,
            "@RunReservedTotalTokensAfter",
            SqlDbType.BigInt,
            approval.RunReservedTotalTokensAfter);
        Add(command, "@FailureClass", SqlDbType.NVarChar, approval.FailureClass, size: 256);
        Add(command, "@ErrorCode", SqlDbType.NVarChar, approval.ErrorCode, size: 512);
        Add(
            command,
            "@ApprovalEvidenceSha256",
            SqlDbType.VarChar,
            approval.ApprovalEvidenceSha256,
            size: 128);
        Add(
            command,
            "@ChangeTicketSha256",
            SqlDbType.VarChar,
            approval.ChangeTicketSha256,
            size: 128);
        Add(command, "@ActorSha256", SqlDbType.VarChar, approval.ActorSha256, size: 128);
        AddDateTimeOffset(command, "@ApprovalIssuedAt", approval.ApprovalIssuedAt);
        AddDateTimeOffset(command, "@ApprovalExpiresAt", approval.ApprovalExpiresAt);

        return command;
    }

    private static void Add(
        SqlCommand command,
        string name,
        SqlDbType type,
        object value,
        int? size = null)
    {
        var parameter = size.HasValue
            ? new SqlParameter(name, type, size.Value)
            : new SqlParameter(name, type);
        parameter.Direction = ParameterDirection.Input;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static void AddDateTimeOffset(
        SqlCommand command,
        string name,
        DateTimeOffset value)
    {
        var parameter = new SqlParameter(name, SqlDbType.DateTimeOffset)
        {
            Direction = ParameterDirection.Input,
            Scale = 7,
            Value = value.ToUniversalTime()
        };
        command.Parameters.Add(parameter);
    }
}
