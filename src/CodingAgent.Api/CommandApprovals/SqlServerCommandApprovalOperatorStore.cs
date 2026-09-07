using System.Buffers.Binary;
using System.Data;
using System.Data.SqlTypes;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.CommandApprovals;

/// <summary>
/// Uses the isolated command-approval operator identity and ownership-chained procedures only.
/// Raw operator credentials, idempotency keys, and tickets are never persisted or sent to SQL.
/// </summary>
public sealed class SqlServerCommandApprovalOperatorStore : ICommandApprovalOperatorStore
{
    private const string ListProcedure = "agent.ListPendingAgentCommandApprovalsForOperator";
    private const string GetProcedure = "agent.GetAgentCommandApprovalForOperator";
    private const string DecideProcedure = "agent.DecideAgentCommandApprovalAndRequeueJob";
    private const byte CursorVersion = 1;
    private const int CursorLength = 25;
    private const int SqlMaximumPageSize = 100;

    private readonly string _connectionString;
    private readonly int _maximumPageSize;
    private readonly int _queryTimeoutSeconds;
    private readonly int _decisionTimeoutSeconds;

    public SqlServerCommandApprovalOperatorStore(
        string connectionString,
        AgentCommandApprovalOperatorOptions options)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A command-approval operator SQL Server connection string is required.", nameof(connectionString));
        ArgumentNullException.ThrowIfNull(options);
        if (options.QueryTimeoutSeconds is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(options), "QueryTimeoutSeconds must be between 1 and 30.");
        if (options.DecisionTimeoutSeconds is < 1 or > 60 ||
            options.DecisionTimeoutSeconds < options.QueryTimeoutSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(options),
                "DecisionTimeoutSeconds must be between 1 and 60 and at least QueryTimeoutSeconds.");
        }

        _connectionString = connectionString;
        _maximumPageSize = options.MaximumPageSize;
        _queryTimeoutSeconds = options.QueryTimeoutSeconds;
        _decisionTimeoutSeconds = options.DecisionTimeoutSeconds;
    }

    public async Task<CommandApprovalOperatorPage> ListPendingAsync(
        string projectScopeSha256,
        string? cursor,
        int pageSize,
        CancellationToken cancellationToken)
    {
        if (!IsLowerSha256(projectScopeSha256))
            throw new CommandApprovalOperatorInvalidRequestException("ProjectScopeSha256 is invalid.");
        if (pageSize < 1 || pageSize > _maximumPageSize || pageSize > SqlMaximumPageSize)
        {
            throw new CommandApprovalOperatorInvalidRequestException(
                $"pageSize must be between 1 and {Math.Min(_maximumPageSize, SqlMaximumPageSize)}.");
        }

        var decodedCursor = DecodeCursor(cursor);
        return await ExecuteWithDeadlineAsync(
            _queryTimeoutSeconds,
            token => ListPendingCoreAsync(projectScopeSha256, decodedCursor, pageSize, token),
            cancellationToken);
    }

    private async Task<CommandApprovalOperatorPage> ListPendingCoreAsync(
        string projectScopeSha256,
        CommandApprovalListCursor? decodedCursor,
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
            command.CommandTimeout = _queryTimeoutSeconds;
            AddDigest(command, "@ProjectScopeSha256", projectScopeSha256, 64);
            command.Parameters.Add(new SqlParameter("@AfterRequestedAt", SqlDbType.DateTimeOffset)
            {
                Value = decodedCursor is null ? DBNull.Value : decodedCursor.RequestedAt
            });
            command.Parameters.Add(new SqlParameter("@AfterApprovalId", SqlDbType.UniqueIdentifier)
            {
                Value = decodedCursor is null ? DBNull.Value : decodedCursor.ApprovalId
            });
            command.Parameters.Add(new SqlParameter("@PageSize", SqlDbType.Int) { Value = pageSize });

            var items = new List<CommandApprovalOperatorSummary>(pageSize + 1);
            var previousCursor = decodedCursor;
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (items.Count == pageSize + 1)
                {
                    throw new CommandApprovalOperatorUnavailableException(
                        "The command-approval list procedure returned more than the bounded look-ahead page.");
                }

                var item = ReadSummary(reader);
                if (item.Status != DurableCommandApprovalStatus.Pending)
                {
                    throw new CommandApprovalOperatorUnavailableException(
                        "The command-approval list procedure returned a non-pending record.");
                }

                var itemCursor = new CommandApprovalListCursor(item.RequestedAt, item.ApprovalId);
                if (previousCursor is not null && CompareListCursors(itemCursor, previousCursor) <= 0)
                {
                    throw new CommandApprovalOperatorUnavailableException(
                        "The command-approval list procedure returned a row outside the stable cursor order.");
                }

                previousCursor = itemCursor;
                items.Add(item);
            }

            await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);

            string? nextCursor = null;
            if (items.Count > pageSize)
            {
                items.RemoveAt(items.Count - 1);
                nextCursor = EncodeCursor(new CommandApprovalListCursor(
                    items[^1].RequestedAt,
                    items[^1].ApprovalId));
            }

            return new CommandApprovalOperatorPage(items, nextCursor);
        }
        catch (SqlException exception) when (exception.Number == 51210)
        {
            throw new CommandApprovalOperatorInvalidRequestException(
                "The command-approval list request is invalid.");
        }
        catch (SqlException exception)
        {
            throw new CommandApprovalOperatorUnavailableException(
                "The command-approval operator database is unavailable.",
                exception);
        }
        catch (CommandApprovalOperatorUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (IsReaderProtocolException(exception))
        {
            throw new CommandApprovalOperatorUnavailableException(
                "The command-approval list procedure returned an invalid response.",
                exception);
        }
    }

    public async Task<CommandApprovalOperatorDetail?> GetAsync(
        Guid approvalId,
        string projectScopeSha256,
        CancellationToken cancellationToken)
    {
        if (approvalId == Guid.Empty)
            throw new CommandApprovalOperatorInvalidRequestException("approvalId must not be empty.");
        if (!IsLowerSha256(projectScopeSha256))
            throw new CommandApprovalOperatorInvalidRequestException("ProjectScopeSha256 is invalid.");

        return await ExecuteWithDeadlineAsync(
            _queryTimeoutSeconds,
            token => GetCoreAsync(approvalId, projectScopeSha256, token),
            cancellationToken);
    }

    private async Task<CommandApprovalOperatorDetail?> GetCoreAsync(
        Guid approvalId,
        string projectScopeSha256,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = GetProcedure;
            command.CommandTimeout = _queryTimeoutSeconds;
            command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = approvalId });
            AddDigest(command, "@ProjectScopeSha256", projectScopeSha256, 64);

            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);
                return null;
            }

            var detail = ReadDetail(reader);
            if (detail.ApprovalId != approvalId)
            {
                throw new CommandApprovalOperatorUnavailableException(
                    "The command-approval detail procedure returned a mismatched record.");
            }

            if (await reader.ReadAsync(cancellationToken))
            {
                throw new CommandApprovalOperatorUnavailableException(
                    "The command-approval detail procedure returned more than one record.");
            }

            await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);
            return detail;
        }
        catch (SqlException exception) when (exception.Number == 51210)
        {
            throw new CommandApprovalOperatorInvalidRequestException(
                "The command-approval detail request is invalid.");
        }
        catch (SqlException exception)
        {
            throw new CommandApprovalOperatorUnavailableException(
                "The command-approval operator database is unavailable.",
                exception);
        }
        catch (CommandApprovalOperatorUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (IsReaderProtocolException(exception))
        {
            throw new CommandApprovalOperatorUnavailableException(
                "The command-approval detail procedure returned an invalid response.",
                exception);
        }
    }

    public async Task<CommandApprovalDecisionResponse> DecideAsync(
        CommandApprovalDecisionCommand decision,
        CancellationToken cancellationToken)
    {
        ValidateDecision(decision);
        var idempotencyKeySha256 = HashToLowerHex(decision.IdempotencyKey);
        var ticketSha256 = decision.Ticket is null ? null : HashToLowerHex(decision.Ticket);

        return await ExecuteWithDeadlineAsync(
            _decisionTimeoutSeconds,
            token => DecideCoreAsync(decision, idempotencyKeySha256, ticketSha256, token),
            cancellationToken);
    }

    private async Task<CommandApprovalDecisionResponse> DecideCoreAsync(
        CommandApprovalDecisionCommand decision,
        string idempotencyKeySha256,
        string? ticketSha256,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = DecideProcedure;
            command.CommandTimeout = _decisionTimeoutSeconds;
            command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = decision.ApprovalId });
            command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = decision.JobId });
            command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = decision.RunId });
            command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = decision.RunAttemptId });
            command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier) { Value = decision.NodeExecutionId });
            command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = decision.OperationId });
            command.Parameters.Add(new SqlParameter("@ProjectScopeSchemaVersion", SqlDbType.SmallInt)
            {
                Value = decision.ProjectScopeSchemaVersion
            });
            AddDigest(command, "@ProjectScopeSha256", decision.ProjectScopeSha256, 64);
            command.Parameters.Add(new SqlParameter("@AuthorizationContractVersion", SqlDbType.SmallInt)
            {
                Value = decision.AuthorizationContractVersion
            });
            command.Parameters.Add(new SqlParameter("@AuthorizationRole", SqlDbType.TinyInt)
            {
                Value = (byte)decision.AuthorizationRole
            });
            command.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt)
            {
                Value = (byte)DurableCommandApprovalStatus.Pending
            });
            command.Parameters.Add(new SqlParameter("@ExpectedUpdatedAt", SqlDbType.DateTimeOffset)
            {
                Value = decision.ExpectedUpdatedAt
            });
            command.Parameters.Add(new SqlParameter("@DecisionStatus", SqlDbType.TinyInt)
            {
                Value = (byte)decision.DecisionStatus
            });
            command.Parameters.Add(new SqlParameter("@DecisionReasonCode", SqlDbType.NVarChar, 256)
            {
                Value = decision.ReasonCode
            });
            AddDigest(command, "@ActorSha256", decision.ActorSha256, 64);
            AddDigest(command, "@DecisionAuthorizationSha256", decision.AuthorizationSha256, 64);
            command.Parameters.Add(new SqlParameter("@IdempotencyKeySha256", SqlDbType.VarChar, 128)
            {
                Value = idempotencyKeySha256
            });
            command.Parameters.Add(new SqlParameter("@TicketSha256", SqlDbType.VarChar, 128)
            {
                Value = ticketSha256 is null ? DBNull.Value : ticketSha256
            });

            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new CommandApprovalOperatorUnavailableException(
                    "The command-approval decision procedure returned no receipt.");
            }

            var response = ReadDecisionResponse(reader);
            if (response.ApprovalId != decision.ApprovalId ||
                response.OperationId != decision.OperationId ||
                response.Status != decision.DecisionStatus ||
                await reader.ReadAsync(cancellationToken))
            {
                throw new CommandApprovalOperatorUnavailableException(
                    "The command-approval decision procedure returned an invalid receipt.");
            }

            await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);
            return response;
        }
        catch (SqlException exception) when (exception.Number == 51210)
        {
            throw new CommandApprovalOperatorInvalidRequestException(
                "The command-approval decision request is invalid.");
        }
        catch (SqlException exception) when (exception.Number == 51211)
        {
            throw new CommandApprovalOperatorNotFoundException();
        }
        catch (SqlException exception) when (exception.Number is 51212 or 51213 or 51214)
        {
            throw new CommandApprovalOperatorConflictException(
                "The command approval is no longer pending for the exact submitted execution scope.");
        }
        catch (SqlException exception) when (exception.Number is 51215 or 51216 or 51217 or 51218)
        {
            throw new CommandApprovalOperatorUnavailableException(
                "The command-approval transition failed a durable integrity check.",
                exception);
        }
        catch (SqlException exception)
        {
            throw new CommandApprovalOperatorUnavailableException(
                "The command-approval operator database is unavailable.",
                exception);
        }
        catch (CommandApprovalOperatorUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (IsReaderProtocolException(exception))
        {
            throw new CommandApprovalOperatorUnavailableException(
                "The command-approval decision procedure returned an invalid response.",
                exception);
        }
    }

    // One cooperative budget covers open, execution, every read and awaited disposal.
    // Do not race the core against a timeout task: the caller still owns its SQL cleanup.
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
            var result = await operation(linked.Token);
            // Core completion includes reader/command/connection DisposeAsync. A late receipt
            // must not escape merely because a provider completed despite cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested)
        {
            // Provider tokens/errors are not the caller's cancellation authority.
            throw new OperationCanceledException(
                "The command-approval operator request was canceled.", exception, cancellationToken);
        }
        catch (Exception exception) when (deadline.IsCancellationRequested)
        {
            // A decision may already have committed. Never infer rollback or retry here.
            throw new CommandApprovalOperatorUnavailableException(
                "The command-approval operator deadline expired; any decision outcome must be reconciled.",
                exception);
        }
    }

    private static CommandApprovalOperatorSummary ReadSummary(SqlDataReader reader) => new(
        ReadGuid(reader, "ApprovalId"),
        ReadGuid(reader, "JobId"),
        ReadGuid(reader, "RunId"),
        ReadGuid(reader, "RunAttemptId"),
        ReadGuid(reader, "NodeExecutionId"),
        ReadGuid(reader, "OperationId"),
        ReadApprovalStatus(reader, "Status"),
        ReadString(reader, "RequestReasonCode"),
        ReadDateTimeOffset(reader, "RequestedAt"),
        ReadDateTimeOffset(reader, "ExpiresAt"),
        ReadDateTimeOffset(reader, "UpdatedAt"),
        ReadBoolean(reader, "IsExpired"),
        ReadJobStatus(reader, "JobStatus"),
        ReadDateTimeOffset(reader, "JobUpdatedAt"));

    private static CommandApprovalOperatorDetail ReadDetail(SqlDataReader reader) => new(
        ReadGuid(reader, "ApprovalId"),
        ReadGuid(reader, "JobId"),
        ReadGuid(reader, "RunId"),
        ReadGuid(reader, "RunAttemptId"),
        ReadGuid(reader, "NodeExecutionId"),
        ReadGuid(reader, "OperationId"),
        ReadApprovalStatus(reader, "Status"),
        ReadInt16(reader, "ProjectScopeSchemaVersion"),
        ReadString(reader, "ProjectScopeSha256"),
        ReadInt16(reader, "RequestSchemaVersion"),
        ReadInt16(reader, "CommandFingerprintSchemaVersion"),
        ReadString(reader, "CommandFingerprintSha256"),
        ReadInt16(reader, "WorkspaceFingerprintSchemaVersion"),
        ReadString(reader, "WorkspaceFingerprintSha256"),
        ReadInt16(reader, "HardPolicySchemaVersion"),
        ReadString(reader, "HardPolicySha256"),
        ReadInt16(reader, "AuthorizationPolicySchemaVersion"),
        ReadString(reader, "AuthorizationPolicySha256"),
        ReadInt16(reader, "ExecutionEnvironmentSchemaVersion"),
        ReadString(reader, "ExecutionEnvironmentSha256"),
        ReadInt16(reader, "TargetEnvironmentSchemaVersion"),
        ReadString(reader, "TargetEnvironmentSha256"),
        ReadInt16(reader, "ToolArtifactSchemaVersion"),
        ReadString(reader, "ToolArtifactSha256"),
        ReadString(reader, "OperationInputHash"),
        ReadString(reader, "RequestReasonCode"),
        ReadDateTimeOffset(reader, "RequestedAt"),
        ReadDateTimeOffset(reader, "ExpiresAt"),
        ReadNullableDateTimeOffset(reader, "DecisionAt"),
        ReadNullableString(reader, "DecisionActorSha256"),
        ReadNullableString(reader, "DecisionAuthorizationSha256"),
        ReadNullableString(reader, "DecisionReasonCode"),
        ReadNullableDateTimeOffset(reader, "ConsumedAt"),
        ReadDateTimeOffset(reader, "UpdatedAt"),
        ReadBoolean(reader, "IsExpired"),
        ReadJobStatus(reader, "JobStatus"),
        ReadDateTimeOffset(reader, "JobUpdatedAt"));

    private static CommandApprovalDecisionResponse ReadDecisionResponse(SqlDataReader reader) => new(
        ReadGuid(reader, "ApprovalId"),
        ReadGuid(reader, "OperationId"),
        ReadApprovalStatus(reader, "Status"),
        ReadDateTimeOffset(reader, "DecisionAt"),
        ReadDateTimeOffset(reader, "UpdatedAt"),
        ReadBoolean(reader, "IdempotentReplay"),
        ReadJobStatus(reader, "JobStatus"),
        ReadDateTimeOffset(reader, "JobUpdatedAt"),
        ReadBoolean(reader, "Requeued"));

    private static void ValidateDecision(CommandApprovalDecisionCommand decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.ApprovalId == Guid.Empty || decision.JobId == Guid.Empty ||
            decision.RunId == Guid.Empty || decision.RunAttemptId == Guid.Empty ||
            decision.NodeExecutionId == Guid.Empty || decision.OperationId == Guid.Empty ||
            decision.ExpectedUpdatedAt == default)
        {
            throw new CommandApprovalOperatorInvalidRequestException(
                "The exact command-approval execution scope and state token are required.");
        }

        if (decision.DecisionStatus is not (DurableCommandApprovalStatus.Granted or DurableCommandApprovalStatus.Denied))
            throw new CommandApprovalOperatorInvalidRequestException("DecisionStatus must be Granted or Denied.");
        if (!IsCanonicalReasonCode(decision.ReasonCode))
            throw new CommandApprovalOperatorInvalidRequestException("ReasonCode is not canonical.");
        if (decision.ProjectScopeSchemaVersion != AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion ||
            !IsLowerSha256(decision.ProjectScopeSha256))
        {
            throw new CommandApprovalOperatorInvalidRequestException("The authenticated project scope is invalid.");
        }
        if (decision.AuthorizationContractVersion != AgentCommandApprovalOperatorOptions.AuthorizationContractVersion ||
            !Enum.IsDefined(decision.AuthorizationRole) ||
            decision.DecisionStatus == DurableCommandApprovalStatus.Granted &&
            decision.AuthorizationRole != CommandApprovalOperatorRole.Approver ||
            decision.DecisionStatus == DurableCommandApprovalStatus.Denied &&
            decision.AuthorizationRole is not (CommandApprovalOperatorRole.Denier or CommandApprovalOperatorRole.Approver))
        {
            throw new CommandApprovalOperatorInvalidRequestException("The operator role does not authorize this decision.");
        }
        if (!IsLowerSha256(decision.ActorSha256) || !IsLowerSha256(decision.AuthorizationSha256) ||
            !CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(
                    decision.ActorSha256,
                    decision.AuthorizationRole,
                    decision.ProjectScopeSha256)
                .Equals(decision.AuthorizationSha256, StringComparison.Ordinal))
        {
            throw new CommandApprovalOperatorInvalidRequestException("The authenticated operator authorization is invalid.");
        }
        if (!AgentCommandApprovalOperatorOptions.IsValidDecisionHeaderValue(decision.IdempotencyKey) ||
            (decision.Ticket is not null && !AgentCommandApprovalOperatorOptions.IsValidDecisionHeaderValue(decision.Ticket)))
        {
            throw new CommandApprovalOperatorInvalidRequestException(
                "Decision idempotency and ticket headers must each be one canonical bounded value.");
        }
    }

    internal static bool IsCanonicalReasonCode(string? value) =>
        value is { Length: > 0 and <= 128 } &&
        value.All(character =>
            character is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or ':' or '-');

    private static bool IsLowerSha256(string? value) =>
        AgentCommandApprovalOperatorOptions.IsCanonicalLowerSha256(value);

    private static void AddDigest(SqlCommand command, string name, string value, int size) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.VarChar, size) { Value = value });

    private static string HashToLowerHex(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static CommandApprovalListCursor? DecodeCursor(string? value)
    {
        if (value is null)
            return null;
        if (value.Length == 0 || value.Length > 128 || !value.Equals(value.Trim(), StringComparison.Ordinal))
            throw new CommandApprovalOperatorInvalidRequestException("cursor is invalid.");

        byte[] bytes;
        try
        {
            bytes = WebEncoders.Base64UrlDecode(value);
        }
        catch (FormatException)
        {
            throw new CommandApprovalOperatorInvalidRequestException("cursor is invalid.");
        }

        if (bytes.Length != CursorLength || bytes[0] != CursorVersion ||
            !WebEncoders.Base64UrlEncode(bytes).Equals(value, StringComparison.Ordinal))
        {
            throw new CommandApprovalOperatorInvalidRequestException("cursor is invalid.");
        }

        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(1, 8));
        if (ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks)
            throw new CommandApprovalOperatorInvalidRequestException("cursor is invalid.");

        var approvalId = new Guid(bytes.AsSpan(9, 16));
        if (approvalId == Guid.Empty)
            throw new CommandApprovalOperatorInvalidRequestException("cursor is invalid.");

        return new CommandApprovalListCursor(new DateTimeOffset(ticks, TimeSpan.Zero), approvalId);
    }

    private static string EncodeCursor(CommandApprovalListCursor cursor)
    {
        Span<byte> bytes = stackalloc byte[CursorLength];
        bytes[0] = CursorVersion;
        BinaryPrimitives.WriteInt64BigEndian(bytes[1..9], cursor.RequestedAt.UtcTicks);
        cursor.ApprovalId.TryWriteBytes(bytes[9..25]);
        return WebEncoders.Base64UrlEncode(bytes.ToArray());
    }

    private static int CompareListCursors(CommandApprovalListCursor left, CommandApprovalListCursor right)
    {
        var requestedAtComparison = DateTimeOffset.Compare(left.RequestedAt, right.RequestedAt);
        return requestedAtComparison != 0
            ? requestedAtComparison
            : new SqlGuid(left.ApprovalId).CompareTo(new SqlGuid(right.ApprovalId));
    }

    private static async Task EnsureNoAdditionalResultSetsAsync(
        SqlDataReader reader,
        CancellationToken cancellationToken)
    {
        if (await reader.NextResultAsync(cancellationToken))
        {
            throw new CommandApprovalOperatorUnavailableException(
                "The command-approval procedure returned an unexpected additional result set.");
        }
    }

    private static bool IsReaderProtocolException(Exception exception) =>
        exception is InvalidOperationException or IndexOutOfRangeException or InvalidCastException or
            SqlNullValueException or OverflowException;

    private static Guid ReadGuid(SqlDataReader reader, string name) =>
        reader.GetGuid(reader.GetOrdinal(name));

    private static short ReadInt16(SqlDataReader reader, string name) =>
        reader.GetInt16(reader.GetOrdinal(name));

    private static string ReadString(SqlDataReader reader, string name) =>
        reader.GetString(reader.GetOrdinal(name));

    private static string? ReadNullableString(SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DateTimeOffset ReadDateTimeOffset(SqlDataReader reader, string name) =>
        reader.GetDateTimeOffset(reader.GetOrdinal(name));

    private static DateTimeOffset? ReadNullableDateTimeOffset(SqlDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetDateTimeOffset(ordinal);
    }

    private static bool ReadBoolean(SqlDataReader reader, string name) =>
        reader.GetBoolean(reader.GetOrdinal(name));

    private static DurableCommandApprovalStatus ReadApprovalStatus(SqlDataReader reader, string name)
    {
        var value = reader.GetByte(reader.GetOrdinal(name));
        if (!Enum.IsDefined(typeof(DurableCommandApprovalStatus), value))
            throw new CommandApprovalOperatorUnavailableException("The database returned an invalid approval status.");
        return (DurableCommandApprovalStatus)value;
    }

    private static AgentJobStatus ReadJobStatus(SqlDataReader reader, string name)
    {
        var value = reader.GetByte(reader.GetOrdinal(name));
        if (!Enum.IsDefined(typeof(AgentJobStatus), (int)value))
            throw new CommandApprovalOperatorUnavailableException("The database returned an invalid Job status.");
        return (AgentJobStatus)value;
    }
}
