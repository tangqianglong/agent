using System.Data;
using System.Data.SqlTypes;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.CommandApprovals;

/// <summary>
/// Reconciles expired approvals through ownership-chained procedures. The runtime identity receives
/// no direct DML permission on approval tables, so all state transitions remain inside one SQL transaction.
/// </summary>
public sealed class SqlServerCommandApprovalExpiryStore : ICommandApprovalExpiryStore
{
    private const string ListProcedure = "agent.ListExpiredAgentCommandApprovalsForReaper";
    private const string ExpireProcedure = "agent.ExpireAgentCommandApprovalAndRequeueJob";

    // The core deliberately preserves SQL failures inside its domain-unavailable wrapper.
    // Keep the exact immediate wrapper and the shared whole-error-collection retry boundary.
    private static readonly SqlServerDeadlockRetryPolicy ExpiryDeadlockRetryPolicy = new(
        deadlockDetector: exception => exception is CommandApprovalExpiryUnavailableException
        {
            InnerException: SqlException sqlException
        } && SqlServerDeadlockRetryPolicy.IsDeadlock(sqlException));

    private static readonly string[] ListColumns =
    [
        "ApprovalId", "JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId",
        "Status", "ExpiresAt", "UpdatedAt"
    ];

    private static readonly string[] ResultColumns =
    [
        "ApprovalId", "OperationId", "Status", "DecisionAt", "UpdatedAt", "IdempotentReplay",
        "JobStatus", "JobUpdatedAt", "Requeued"
    ];

    private readonly string _connectionString;
    private readonly int _commandTimeoutSeconds;

    public SqlServerCommandApprovalExpiryStore(
        string connectionString,
        AgentCommandApprovalExpiryOptions options)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A command-approval expiry SQL Server connection string is required.", nameof(connectionString));
        ArgumentNullException.ThrowIfNull(options);
        if (options.CommandTimeoutSeconds is < 1 or > 60)
        {
            throw new ArgumentOutOfRangeException(nameof(options),
                "CommandTimeoutSeconds must be between 1 and 60.");
        }

        _connectionString = connectionString;
        _commandTimeoutSeconds = options.CommandTimeoutSeconds;
    }

    public Task<IReadOnlyList<CommandApprovalExpiryCandidate>> ListExpiredAsync(
        CommandApprovalExpiryCursor? after,
        int pageSize,
        CancellationToken cancellationToken)
    {
        if (pageSize is < 1 or > AgentCommandApprovalExpiryOptions.SqlMaximumPageSize)
            throw new ArgumentOutOfRangeException(nameof(pageSize));

        return ExecuteWithDeadlineAsync(
            _commandTimeoutSeconds,
            retryCancellationToken => ListExpiredOnceAsync(after, pageSize, retryCancellationToken),
            cancellationToken);
    }

    public Task<CommandApprovalExpiryResult> ExpireAndRequeueAsync(
        CommandApprovalExpiryCandidate candidate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Status != DurableCommandApprovalStatus.Pending)
            throw new ArgumentException("Only pending command approvals can be submitted to the expiry transition.", nameof(candidate));

        return ExecuteWithDeadlineAsync(
            _commandTimeoutSeconds,
            retryCancellationToken => ExpireAndRequeueOnceAsync(candidate, retryCancellationToken),
            cancellationToken);
    }

    // Await the complete retry unit, including each attempt's SQL cleanup. A timeout
    // is not evidence of rollback and must never create a new logical operation.
    private static async Task<T> ExecuteWithDeadlineAsync<T>(
        int timeoutSeconds,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            var result = await ExpiryDeadlockRetryPolicy.ExecuteAsync(
                SqlServerDeadlockRetryComponent.CommandApprovalExpiryReaper,
                operation,
                linked.Token);
            cancellationToken.ThrowIfCancellationRequested();
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "The command-approval expiry operation was canceled.", exception, cancellationToken);
        }
        catch (Exception exception) when (deadline.IsCancellationRequested)
        {
            throw new CommandApprovalExpiryUnavailableException(
                "The command-approval expiry deadline expired; any transition outcome must be reconciled.",
                exception);
        }
    }

    private async Task<IReadOnlyList<CommandApprovalExpiryCandidate>> ListExpiredOnceAsync(
        CommandApprovalExpiryCursor? after,
        int pageSize,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = ListProcedure;
            command.CommandTimeout = _commandTimeoutSeconds;
            command.Parameters.Add(new SqlParameter("@AfterExpiresAt", SqlDbType.DateTimeOffset)
            {
                Value = after is null ? DBNull.Value : after.ExpiresAt
            });
            command.Parameters.Add(new SqlParameter("@AfterApprovalId", SqlDbType.UniqueIdentifier)
            {
                Value = after is null ? DBNull.Value : after.ApprovalId
            });
            command.Parameters.Add(new SqlParameter("@PageSize", SqlDbType.Int) { Value = pageSize });

            var items = new List<CommandApprovalExpiryCandidate>(pageSize);
            var previous = after;
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
            ValidateColumns(reader, ListColumns);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (items.Count == pageSize)
                {
                    throw new CommandApprovalExpiryUnavailableException(
                        "The command-approval expiry query returned more than the requested bounded page.");
                }

                var item = ReadCandidate(reader);
                if (item.Status != DurableCommandApprovalStatus.Pending)
                {
                    throw new CommandApprovalExpiryUnavailableException(
                        "The command-approval expiry query returned a non-pending record.");
                }

                if (previous is not null && CompareCursors(item.Cursor, previous) <= 0)
                {
                    throw new CommandApprovalExpiryUnavailableException(
                        "The command-approval expiry query violated its stable cursor order.");
                }

                previous = item.Cursor;
                items.Add(item);
            }

            await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);
            return items;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlException exception) when (exception.Number == 51220)
        {
            throw new CommandApprovalExpiryIntegrityException(
                exception.Number,
                "The command-approval expiry query rejected its internal request contract.",
                exception);
        }
        catch (SqlException exception)
        {
            throw new CommandApprovalExpiryUnavailableException(
                "The command-approval expiry database query is unavailable.",
                exception);
        }
        catch (CommandApprovalExpiryUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (IsReaderProtocolException(exception))
        {
            throw new CommandApprovalExpiryUnavailableException(
                "The command-approval expiry query returned an invalid response.",
                exception);
        }
    }

    private async Task<CommandApprovalExpiryResult> ExpireAndRequeueOnceAsync(
        CommandApprovalExpiryCandidate candidate,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = ExpireProcedure;
            command.CommandTimeout = _commandTimeoutSeconds;
            command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = candidate.ApprovalId });
            command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = candidate.JobId });
            command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = candidate.RunId });
            command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = candidate.RunAttemptId });
            command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier) { Value = candidate.NodeExecutionId });
            command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = candidate.OperationId });
            command.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt) { Value = (byte)candidate.Status });
            command.Parameters.Add(new SqlParameter("@ExpectedUpdatedAt", SqlDbType.DateTimeOffset) { Value = candidate.UpdatedAt });

            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
            ValidateColumns(reader, ResultColumns);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new CommandApprovalExpiryUnavailableException(
                    "The command-approval expiry transition returned no durable receipt.");
            }

            var result = ReadResult(reader);
            if (await reader.ReadAsync(cancellationToken))
            {
                throw new CommandApprovalExpiryUnavailableException(
                    "The command-approval expiry transition returned multiple receipts.");
            }

            await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);
            ValidateResult(candidate, result);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlException exception) when (exception.Number is 51221 or 51222 or 51223)
        {
            throw new CommandApprovalExpiryConflictException(
                exception.Number,
                "The command approval no longer matches the expired pending execution snapshot.",
                exception);
        }
        catch (SqlException exception) when (exception.Number is 51220 or 51224 or 51225 or 51226 or 51227)
        {
            throw new CommandApprovalExpiryIntegrityException(
                exception.Number,
                "The command-approval expiry transition failed a durable integrity check.",
                exception);
        }
        catch (SqlException exception)
        {
            throw new CommandApprovalExpiryUnavailableException(
                "The command-approval expiry database transition is unavailable.",
                exception);
        }
        catch (CommandApprovalExpiryUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (IsReaderProtocolException(exception))
        {
            throw new CommandApprovalExpiryUnavailableException(
                "The command-approval expiry transition returned an invalid response.",
                exception);
        }
    }

    internal static int CompareCursors(CommandApprovalExpiryCursor left, CommandApprovalExpiryCursor right)
    {
        var expiresAt = left.ExpiresAt.CompareTo(right.ExpiresAt);
        return expiresAt != 0
            ? expiresAt
            : new SqlGuid(left.ApprovalId).CompareTo(new SqlGuid(right.ApprovalId));
    }

    private static CommandApprovalExpiryCandidate ReadCandidate(SqlDataReader reader) => new(
        ReadGuid(reader, 0),
        ReadGuid(reader, 1),
        ReadGuid(reader, 2),
        ReadGuid(reader, 3),
        ReadGuid(reader, 4),
        ReadGuid(reader, 5),
        ReadApprovalStatus(reader, 6),
        ReadDateTimeOffset(reader, 7),
        ReadDateTimeOffset(reader, 8));

    private static CommandApprovalExpiryResult ReadResult(SqlDataReader reader) => new(
        ReadGuid(reader, 0),
        ReadGuid(reader, 1),
        ReadApprovalStatus(reader, 2),
        ReadDateTimeOffset(reader, 3),
        ReadDateTimeOffset(reader, 4),
        ReadBoolean(reader, 5),
        ReadJobStatus(reader, 6),
        ReadDateTimeOffset(reader, 7),
        ReadBoolean(reader, 8));

    private static void ValidateResult(
        CommandApprovalExpiryCandidate candidate,
        CommandApprovalExpiryResult result)
    {
        if (result.ApprovalId != candidate.ApprovalId ||
            result.OperationId != candidate.OperationId ||
            result.Status != DurableCommandApprovalStatus.Expired ||
            result.DecisionAt > result.UpdatedAt ||
            result.UpdatedAt > result.JobUpdatedAt ||
            (!result.IdempotentReplay && !result.Requeued) ||
            (result.Requeued && result.JobStatus != AgentJobStatus.Queued))
        {
            throw new CommandApprovalExpiryUnavailableException(
                "The command-approval expiry transition returned an inconsistent durable receipt.");
        }
    }

    private static void ValidateColumns(SqlDataReader reader, IReadOnlyList<string> expected)
    {
        if (reader.FieldCount != expected.Count)
            throw new InvalidDataException("Unexpected command-approval expiry result column count.");

        for (var index = 0; index < expected.Count; index++)
        {
            if (!reader.GetName(index).Equals(expected[index], StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected command-approval expiry result schema.");
        }
    }

    private static async Task EnsureNoAdditionalResultSetsAsync(
        SqlDataReader reader,
        CancellationToken cancellationToken)
    {
        if (await reader.NextResultAsync(cancellationToken))
        {
            throw new CommandApprovalExpiryUnavailableException(
                "The command-approval expiry procedure returned an unexpected additional result set.");
        }
    }

    private static Guid ReadGuid(SqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(Guid))
            throw new InvalidDataException("A required command-approval expiry identifier is missing or invalid.");
        return reader.GetGuid(ordinal);
    }

    private static DateTimeOffset ReadDateTimeOffset(SqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(DateTimeOffset))
            throw new InvalidDataException("A required command-approval expiry timestamp is missing or invalid.");
        return reader.GetFieldValue<DateTimeOffset>(ordinal);
    }

    private static bool ReadBoolean(SqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(bool))
            throw new InvalidDataException("A required command-approval expiry flag is missing or invalid.");
        return reader.GetBoolean(ordinal);
    }

    private static DurableCommandApprovalStatus ReadApprovalStatus(SqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(byte))
            throw new InvalidDataException("A required command-approval expiry status is missing or invalid.");
        var value = reader.GetByte(ordinal);
        if (!Enum.IsDefined(typeof(DurableCommandApprovalStatus), value))
            throw new InvalidDataException("The command-approval expiry status is outside the protocol range.");
        return (DurableCommandApprovalStatus)value;
    }

    private static AgentJobStatus ReadJobStatus(SqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(byte))
            throw new InvalidDataException("A required command-approval expiry job status is missing or invalid.");
        var value = reader.GetByte(ordinal);
        if (!Enum.IsDefined(typeof(AgentJobStatus), (int)value))
            throw new InvalidDataException("The command-approval expiry job status is outside the protocol range.");
        return (AgentJobStatus)value;
    }

    private static bool IsReaderProtocolException(Exception exception) =>
        exception is InvalidOperationException or IndexOutOfRangeException or InvalidCastException or
            SqlNullValueException or OverflowException or InvalidDataException;
}
