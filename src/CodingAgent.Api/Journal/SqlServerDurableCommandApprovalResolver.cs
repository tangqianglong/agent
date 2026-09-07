using System.Data;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

/// <summary>
/// Resolves the effective state of an exact durable command approval through an ownership-chained
/// SQL Server procedure. The runtime identity never receives direct read access to approval tables.
/// </summary>
public sealed class SqlServerDurableCommandApprovalResolver : IDurableCommandApprovalResolver
{
    private const int LeaseOwnerMaximumCharacters = 400;
    private readonly string _connectionString;

    public SqlServerDurableCommandApprovalResolver(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));

        _connectionString = connectionString;
    }

    public Task<DurableCommandApprovalResolution> ResolveAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableCommandApprovalBinding expectedBinding,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(lease, operationId, expectedBinding);
        return SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.CommandApprovalResolver,
            retryCancellationToken => ResolveOnceAsync(
                lease,
                operationId,
                expectedBinding,
                retryCancellationToken),
            cancellationToken);
    }

    private async Task<DurableCommandApprovalResolution> ResolveOnceAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableCommandApprovalBinding expectedBinding,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.ResolveAgentCommandApproval";
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = lease.RunId });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = lease.RunAttemptId });
        command.Parameters.Add(new SqlParameter("@AttemptNo", SqlDbType.Int) { Value = lease.AttemptNo });
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, LeaseOwnerMaximumCharacters)
        {
            Value = lease.LeaseOwner
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return DurableCommandApprovalResolution.Missing;

            var persisted = ReadPersistedResolution(reader, operationId);
            if (await reader.ReadAsync(cancellationToken))
            {
                throw new DurableOperationIntegrityException(
                    $"Durable command approval resolver returned more than one request for operation {operationId}.");
            }

            return ValidateAndMap(persisted, lease, operationId, expectedBinding);
        }
        catch (SqlException exception) when (exception.Number == 51247)
        {
            throw new DurableOperationIntegrityException(
                $"Durable command approval resolver rejected the invocation contract for operation {operationId}.",
                exception);
        }
        catch (SqlException exception) when (exception.Number == 51248)
        {
            throw new DurableOperationLeaseRejectedException(
                $"Durable command approval operation {operationId} is not in the current active execution chain.",
                exception);
        }
        catch (SqlException exception) when (exception.Number == 51249)
        {
            throw new DurableOperationIntegrityException(
                $"Durable command approval operation {operationId} has an invalid approval/dispatch lifecycle pairing.",
                exception);
        }
    }

    private static PersistedResolution ReadPersistedResolution(SqlDataReader reader, Guid operationId)
    {
        try
        {
            var binding = new DurableCommandApprovalBinding(
                reader.GetInt16(reader.GetOrdinal("RequestSchemaVersion")),
                reader.GetInt16(reader.GetOrdinal("CommandFingerprintSchemaVersion")),
                reader.GetString(reader.GetOrdinal("CommandFingerprintSha256")),
                reader.GetInt16(reader.GetOrdinal("WorkspaceFingerprintSchemaVersion")),
                reader.GetString(reader.GetOrdinal("WorkspaceFingerprintSha256")),
                reader.GetInt16(reader.GetOrdinal("HardPolicySchemaVersion")),
                reader.GetString(reader.GetOrdinal("HardPolicySha256")),
                reader.GetInt16(reader.GetOrdinal("AuthorizationPolicySchemaVersion")),
                reader.GetString(reader.GetOrdinal("AuthorizationPolicySha256")),
                reader.GetInt16(reader.GetOrdinal("ExecutionEnvironmentSchemaVersion")),
                reader.GetString(reader.GetOrdinal("ExecutionEnvironmentSha256")),
                reader.GetInt16(reader.GetOrdinal("TargetEnvironmentSchemaVersion")),
                reader.GetString(reader.GetOrdinal("TargetEnvironmentSha256")),
                reader.GetInt16(reader.GetOrdinal("ToolArtifactSchemaVersion")),
                reader.GetString(reader.GetOrdinal("ToolArtifactSha256")),
                reader.GetString(reader.GetOrdinal("OperationInputHash")));

            return new PersistedResolution(
                reader.GetGuid(reader.GetOrdinal("ApprovalId")),
                reader.GetGuid(reader.GetOrdinal("JobId")),
                reader.GetGuid(reader.GetOrdinal("RunId")),
                reader.GetGuid(reader.GetOrdinal("RunAttemptId")),
                reader.GetGuid(reader.GetOrdinal("NodeExecutionId")),
                reader.GetGuid(reader.GetOrdinal("OperationId")),
                reader.GetByte(reader.GetOrdinal("OperationStatus")),
                reader.GetInt32(reader.GetOrdinal("OperationDispatchCount")),
                reader.GetString(reader.GetOrdinal("OperationLastLeaseOwner")),
                reader.GetInt64(reader.GetOrdinal("OperationLastFencingToken")),
                ReadNullableString(reader, "DispatchLeaseOwner"),
                ReadNullableInt64(reader, "DispatchFencingToken"),
                ReadNullableString(reader, "ConsumedLeaseOwner"),
                ReadNullableInt64(reader, "ConsumedFencingToken"),
                ReadNullableInt32(reader, "ConsumedDispatchCount"),
                reader.GetByte(reader.GetOrdinal("PersistedStatus")),
                reader.GetByte(reader.GetOrdinal("EffectiveStatus")),
                binding,
                reader.GetString(reader.GetOrdinal("FrozenOperationInputHash")),
                reader.GetDateTimeOffset(reader.GetOrdinal("ExpiresAt")),
                reader.GetDateTimeOffset(reader.GetOrdinal("SqlNow")));
        }
        catch (DurableOperationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidCastException or IndexOutOfRangeException)
        {
            throw new DurableOperationIntegrityException(
                $"Durable command approval resolver returned a malformed request for operation {operationId}.",
                exception);
        }
    }

    private static string? ReadNullableString(SqlDataReader reader, string columnName)
    {
        var ordinal = reader.GetOrdinal(columnName);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static long? ReadNullableInt64(SqlDataReader reader, string columnName)
    {
        var ordinal = reader.GetOrdinal(columnName);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    private static int? ReadNullableInt32(SqlDataReader reader, string columnName)
    {
        var ordinal = reader.GetOrdinal(columnName);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
    }

    private static DurableCommandApprovalResolution ValidateAndMap(
        PersistedResolution persisted,
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableCommandApprovalBinding expectedBinding)
    {
        if (persisted.ApprovalId == Guid.Empty || persisted.NodeExecutionId == Guid.Empty)
            throw Integrity(operationId, "contains an empty persisted identity");
        if (persisted.JobId != lease.JobId ||
            persisted.RunId != lease.RunId ||
            persisted.RunAttemptId != lease.RunAttemptId ||
            persisted.OperationId != operationId)
        {
            throw Integrity(operationId, "does not match the current execution chain");
        }
        if (!Equals(persisted.Binding, expectedBinding))
            throw new DurableOperationDeterminismException(
                $"Durable command approval request for operation {operationId} does not match the expected exact binding.");
        if (!string.Equals(
                persisted.Binding.OperationInputHash,
                persisted.FrozenOperationInputHash,
                StringComparison.Ordinal))
        {
            throw Integrity(operationId, "does not match the frozen operation input");
        }
        if (!Enum.IsDefined(typeof(DurableOperationStatus), persisted.OperationStatus) ||
            !Enum.IsDefined(typeof(DurableCommandApprovalStatus), persisted.PersistedStatus) ||
            !Enum.IsDefined(typeof(DurableCommandApprovalStatus), persisted.EffectiveStatus))
        {
            throw Integrity(operationId, "contains an unknown operation or approval status");
        }

        var operationStatus = (DurableOperationStatus)persisted.OperationStatus;
        var persistedStatus = (DurableCommandApprovalStatus)persisted.PersistedStatus;
        var effectiveStatus = (DurableCommandApprovalStatus)persisted.EffectiveStatus;
        if (operationStatus == DurableOperationStatus.Prepared)
        {
            if (persisted.OperationDispatchCount != 0 ||
                persisted.DispatchLeaseOwner is not null ||
                persisted.DispatchFencingToken is not null ||
                persisted.ConsumedLeaseOwner is not null ||
                persisted.ConsumedFencingToken is not null ||
                persisted.ConsumedDispatchCount is not null ||
                persistedStatus == DurableCommandApprovalStatus.Consumed)
            {
                throw Integrity(operationId, "pairs a prepared operation with dispatch or consumed approval state");
            }
        }
        else
        {
            if (persisted.OperationDispatchCount != 1 ||
                string.IsNullOrWhiteSpace(persisted.DispatchLeaseOwner) ||
                persisted.DispatchFencingToken is null or <= 0 ||
                string.IsNullOrWhiteSpace(persisted.ConsumedLeaseOwner) ||
                persisted.ConsumedFencingToken is null or <= 0 ||
                persisted.ConsumedDispatchCount != 1 ||
                persistedStatus != DurableCommandApprovalStatus.Consumed ||
                !string.Equals(
                    persisted.DispatchLeaseOwner,
                    persisted.ConsumedLeaseOwner,
                    StringComparison.Ordinal) ||
                persisted.DispatchFencingToken != persisted.ConsumedFencingToken)
            {
                throw Integrity(operationId, "does not pair one post-dispatch operation with its consumed approval identity");
            }

            if (operationStatus == DurableOperationStatus.Dispatched &&
                (!string.Equals(
                    persisted.OperationLastLeaseOwner,
                    persisted.DispatchLeaseOwner,
                    StringComparison.Ordinal) ||
                 persisted.OperationLastFencingToken != persisted.DispatchFencingToken))
            {
                throw Integrity(operationId, "does not preserve its immutable dispatch writer identity");
            }
        }

        var expectedEffectiveStatus =
            persistedStatus is DurableCommandApprovalStatus.Pending or DurableCommandApprovalStatus.Granted &&
            persisted.SqlNow >= persisted.ExpiresAt
                ? DurableCommandApprovalStatus.Expired
                : persistedStatus;
        if (effectiveStatus != expectedEffectiveStatus)
            throw Integrity(operationId, "contains an invalid SQL-clock effective status");

        return effectiveStatus switch
        {
            DurableCommandApprovalStatus.Pending => DurableCommandApprovalResolution.Pending,
            DurableCommandApprovalStatus.Granted => DurableCommandApprovalResolution.Granted(
                new DurableCommandApprovalProof(persisted.ApprovalId, persisted.Binding)),
            DurableCommandApprovalStatus.Denied => DurableCommandApprovalResolution.Denied,
            DurableCommandApprovalStatus.Expired => DurableCommandApprovalResolution.Expired,
            DurableCommandApprovalStatus.Consumed => DurableCommandApprovalResolution.Consumed,
            _ => throw Integrity(operationId, "contains an unknown effective status")
        };
    }

    private static void ValidateRequest(
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableCommandApprovalBinding expectedBinding)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(expectedBinding);
        if (lease.JobId == Guid.Empty || lease.RunId == Guid.Empty || lease.RunAttemptId == Guid.Empty)
            throw new ArgumentException("The durable command approval lease contains an empty identity.", nameof(lease));
        if (lease.AttemptNo <= 0 || lease.FencingToken <= 0)
            throw new ArgumentOutOfRangeException(nameof(lease), "The durable command approval lease contains an invalid attempt or fence.");
        if (string.IsNullOrWhiteSpace(lease.LeaseOwner) || lease.LeaseOwner.Length > LeaseOwnerMaximumCharacters)
            throw new ArgumentException("The durable command approval lease owner is invalid.", nameof(lease));
        if (operationId == Guid.Empty)
            throw new ArgumentException("OperationId cannot be empty.", nameof(operationId));
    }

    private static DurableOperationIntegrityException Integrity(Guid operationId, string problem) =>
        new($"Durable command approval request for operation {operationId} {problem}.");

    private sealed record PersistedResolution(
        Guid ApprovalId,
        Guid JobId,
        Guid RunId,
        Guid RunAttemptId,
        Guid NodeExecutionId,
        Guid OperationId,
        byte OperationStatus,
        int OperationDispatchCount,
        string OperationLastLeaseOwner,
        long OperationLastFencingToken,
        string? DispatchLeaseOwner,
        long? DispatchFencingToken,
        string? ConsumedLeaseOwner,
        long? ConsumedFencingToken,
        int? ConsumedDispatchCount,
        byte PersistedStatus,
        byte EffectiveStatus,
        DurableCommandApprovalBinding Binding,
        string FrozenOperationInputHash,
        DateTimeOffset ExpiresAt,
        DateTimeOffset SqlNow);
}
