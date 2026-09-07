using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Security;
using Microsoft.Data.SqlClient;

namespace CodingAgent.DeveloperSessionResultPreflight;

public sealed class SqlServerDeveloperSessionResultRecordSource(
    string connectionStringEnvironmentVariable,
    int commandTimeoutSeconds) : IDeveloperSessionResultRecordSource
{
    public const string DefaultConnectionStringEnvironmentVariable =
        "CODING_AGENT_DEVELOPER_RESULT_PREFLIGHT_CONNECTION";

    internal static readonly string Query = $"""
        SELECT
            checkpoint_row.SessionId AS CheckpointSessionId,
            checkpoint_row.SessionGeneration AS CheckpointSessionGeneration,
            checkpoint_row.State AS CheckpointState,
            result_row.SessionId AS ResultSessionId,
            result_row.SessionGeneration AS ResultSessionGeneration,
            result_row.SchemaVersion,
            CONVERT(bigint, DATALENGTH(result_row.PatchPayload)) AS PatchPayloadByteLength,
            CASE
                WHEN DATALENGTH(result_row.PatchPayload) <= {DeveloperSessionResultPreflightLimits.MaximumPatchPayloadBytes}
                    THEN result_row.PatchPayload
                ELSE NULL
            END AS PatchPayload,
            result_row.PatchHash
        FROM agent.AgentDeveloperSessionCheckpoints AS checkpoint_row
        FULL OUTER JOIN agent.AgentDeveloperSessionResults AS result_row
            ON result_row.SessionId = checkpoint_row.SessionId
        ORDER BY COALESCE(checkpoint_row.SessionId, result_row.SessionId);
        """;

    public async IAsyncEnumerable<DeveloperSessionResultRecord> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var connection = CreateConnection();
        await using (connection)
        {
            try
            {
                await connection.OpenAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IsSqlReadFailure(exception))
            {
                throw new DeveloperSessionResultScanException(
                    DeveloperSessionResultScanFailureCode.ConnectionFailed,
                    exception);
            }

            SqlTransaction transaction;
            try
            {
                transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IsSqlReadFailure(exception))
            {
                throw new DeveloperSessionResultScanException(
                    DeveloperSessionResultScanFailureCode.TransactionFailed,
                    exception);
            }

            await using (transaction)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandTimeout = commandTimeoutSeconds;
                command.CommandText = Query;

                DbDataReader reader;
                try
                {
                    reader = await command.ExecuteReaderAsync(
                        CommandBehavior.SequentialAccess | CommandBehavior.SingleResult,
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (IsSqlReadFailure(exception))
                {
                    throw new DeveloperSessionResultScanException(
                        DeveloperSessionResultScanFailureCode.QueryFailed,
                        exception);
                }

                await using (reader)
                {
                    while (true)
                    {
                        bool hasRow;
                        try
                        {
                            hasRow = await reader.ReadAsync(cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exception) when (IsSqlReadFailure(exception))
                        {
                            throw new DeveloperSessionResultScanException(
                                DeveloperSessionResultScanFailureCode.QueryFailed,
                                exception);
                        }

                        if (!hasRow)
                            break;

                        DeveloperSessionResultRecord record;
                        try
                        {
                            record = ReadRecord(reader);
                        }
                        catch (Exception exception) when (
                            exception is InvalidCastException or IndexOutOfRangeException)
                        {
                            throw new DeveloperSessionResultScanException(
                                DeveloperSessionResultScanFailureCode.QueryFailed,
                                exception);
                        }

                        yield return record;
                    }
                }

                try
                {
                    await transaction.CommitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (IsSqlReadFailure(exception))
                {
                    throw new DeveloperSessionResultScanException(
                        DeveloperSessionResultScanFailureCode.TransactionFailed,
                        exception);
                }
            }
        }
    }

    public static string BuildReadOnlyConnectionString(string configuredConnectionString)
    {
        if (string.IsNullOrWhiteSpace(configuredConnectionString))
        {
            throw new ArgumentException(
                "A configured SQL connection string is required.",
                nameof(configuredConnectionString));
        }

        var builder = new SqlConnectionStringBuilder(configuredConnectionString)
        {
            ApplicationName = "CodingAgent.DeveloperSessionResultPreflight",
            ApplicationIntent = ApplicationIntent.ReadOnly,
            ConnectRetryCount = 0,
            Pooling = false
        };
        return builder.ConnectionString;
    }

    private SqlConnection CreateConnection()
    {
        string? configured;
        try
        {
            configured = Environment.GetEnvironmentVariable(connectionStringEnvironmentVariable);
        }
        catch (Exception exception) when (exception is SecurityException or ArgumentException)
        {
            throw new DeveloperSessionResultScanException(
                DeveloperSessionResultScanFailureCode.SourceConfigurationInvalid,
                exception);
        }

        if (string.IsNullOrWhiteSpace(configured))
        {
            throw new DeveloperSessionResultScanException(
                DeveloperSessionResultScanFailureCode.SourceConfigurationInvalid);
        }

        try
        {
            return new SqlConnection(BuildReadOnlyConnectionString(configured));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            throw new DeveloperSessionResultScanException(
                DeveloperSessionResultScanFailureCode.SourceConfigurationInvalid,
                exception);
        }
    }

    private static DeveloperSessionResultRecord ReadRecord(DbDataReader reader) => new()
    {
        CheckpointSessionId = ReadNullableGuid(reader, 0),
        CheckpointSessionGeneration = ReadNullableGuid(reader, 1),
        CheckpointState = ReadNullableByte(reader, 2),
        ResultSessionId = ReadNullableGuid(reader, 3),
        ResultSessionGeneration = ReadNullableGuid(reader, 4),
        SchemaVersion = ReadNullableInt16(reader, 5),
        PatchPayloadByteLength = ReadNullableInt64(reader, 6),
        PatchPayload = ReadNullableString(reader, 7),
        PatchHash = ReadNullableString(reader, 8)
    };

    private static Guid? ReadNullableGuid(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);

    private static byte? ReadNullableByte(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetByte(ordinal);

    private static short? ReadNullableInt16(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt16(ordinal);

    private static long? ReadNullableInt64(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static string? ReadNullableString(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static bool IsSqlReadFailure(Exception exception) =>
        exception is SqlException or InvalidOperationException or IOException;
}
