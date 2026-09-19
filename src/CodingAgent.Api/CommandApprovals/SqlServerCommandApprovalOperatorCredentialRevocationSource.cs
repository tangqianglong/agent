using System.Data;
using System.Data.SqlTypes;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using CodingAgent.Application.Observability;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.CommandApprovals;

/// <summary>
/// Reads the append-only central operator credential revocation ledger through one ownership-chained
/// procedure. Calls are serialized so process-local high-watermark rollback detection cannot produce
/// false positives from out-of-order concurrent query completion.
/// </summary>
public sealed class SqlServerCommandApprovalOperatorCredentialRevocationSource :
    ICommandApprovalOperatorCredentialRevocationSource,
    IDisposable
{
    internal const string ProcedureName =
        "agent.GetAgentCommandApprovalOperatorCredentialRevocations";
    internal const short ResultSchemaVersion = 1;

    private readonly string _connectionString;
    private readonly int _queryTimeoutSeconds;
    private readonly SemaphoreSlim _queryGate = new(1, 1);
    private readonly object _lifetimeLock = new();
    private long _highWatermark;
    private int _inFlightCalls;
    private bool _disposed;
    private bool _queryGateDisposed;

    public SqlServerCommandApprovalOperatorCredentialRevocationSource(
        string connectionString,
        AgentCommandApprovalOperatorOptions options)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException(
                "A command-approval operator SQL Server connection string is required.",
                nameof(connectionString));
        }

        ArgumentNullException.ThrowIfNull(options);
        if (options.QueryTimeoutSeconds is < 1 or > 30)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), "Operator revocation query timeout must be between 1 and 30 seconds.");
        }

        _connectionString = connectionString;
        _queryTimeoutSeconds = options.QueryTimeoutSeconds;
    }

    public async Task<CommandApprovalOperatorCredentialRevocationSnapshot> GetRevocationsAsync(
        IReadOnlyList<string> configuredCredentialIds,
        CancellationToken cancellationToken)
    {
        BeginCall();
        try
        {
            ValidateCredentialIds(configuredCredentialIds);
            cancellationToken.ThrowIfCancellationRequested();

            // One cooperative budget includes queueing, connection establishment and all reads.
            // Keep owning/awaiting the real query until it settles; never abandon it on timeout.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(_queryTimeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            var acquired = false;
            var phase = AgentOperatorRevocationDiagnostics.Phase.Queue;
            var outcome = AgentOperatorRevocationDiagnostics.Outcome.Unavailable;
            AgentOperatorRevocationDiagnostics.BeginQueue();
            try
            {
                await _queryGate.WaitAsync(linked.Token);
                acquired = true;
                ThrowIfAdmissionClosed();
                phase = AgentOperatorRevocationDiagnostics.Phase.Query;
                AgentOperatorRevocationDiagnostics.EnterQuery();
                linked.Token.ThrowIfCancellationRequested();
                var snapshot = await QueryAsync(configuredCredentialIds, linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                outcome = AgentOperatorRevocationDiagnostics.Outcome.Succeeded;
                return snapshot;
            }
            catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
            {
                outcome = AgentOperatorRevocationDiagnostics.Outcome.CallerCanceled;
                // SqlClient may use an internal token; expose only the original caller's cancellation.
                throw new OperationCanceledException(
                    "Command-approval operator credential revocation query was canceled.",
                    exception,
                    cancellationToken);
            }
            catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
            {
                outcome = AgentOperatorRevocationDiagnostics.Outcome.Deadline;
                // An internal deadline is an unavailable authority, not an invalid credential or a caller abort.
                throw new CommandApprovalOperatorCredentialRevocationUnavailableException(exception);
            }
            finally
            {
                // Primitive-only accounting cannot publish instruments or invoke observers, even cold.
                // QueryAsync (including async cleanup) is already settled; never detach it for telemetry.
                try { AgentOperatorRevocationDiagnostics.Settle(phase, outcome); }
                finally { if (acquired) _queryGate.Release(); }
            }
        }
        finally
        {
            EndCall();
        }
    }

    public void Dispose()
    {
        var disposeQueryGate = false;
        lock (_lifetimeLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            if (_inFlightCalls == 0)
            {
                _queryGateDisposed = true;
                disposeQueryGate = true;
            }
        }

        if (disposeQueryGate)
            _queryGate.Dispose();

        GC.SuppressFinalize(this);
    }

    private void BeginCall()
    {
        lock (_lifetimeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _inFlightCalls++;
        }
    }

    private void ThrowIfAdmissionClosed()
    {
        lock (_lifetimeLock)
            ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void EndCall()
    {
        var disposeQueryGate = false;
        lock (_lifetimeLock)
        {
            _inFlightCalls--;
            if (_disposed && _inFlightCalls == 0 && !_queryGateDisposed)
            {
                _queryGateDisposed = true;
                disposeQueryGate = true;
            }
        }

        if (disposeQueryGate)
            _queryGate.Dispose();
    }

    private async Task<CommandApprovalOperatorCredentialRevocationSnapshot> QueryAsync(
        IReadOnlyList<string> configuredCredentialIds,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, configuredCredentialIds);
            await using var reader = await command.ExecuteReaderAsync(
                CommandBehavior.SequentialAccess,
                cancellationToken);

            EnsureMetadataSchema(reader);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new CommandApprovalOperatorCredentialRevocationUnavailableException();
            }

            var schemaVersion = reader.GetInt16(0);
            var observedAtUtc = reader.GetDateTimeOffset(1);
            var highWatermark = reader.GetInt64(2);
            var requestedCount = reader.GetInt32(3);
            var revokedCount = reader.GetInt32(4);
            if (await reader.ReadAsync(cancellationToken) ||
                schemaVersion != ResultSchemaVersion ||
                observedAtUtc.Offset != TimeSpan.Zero ||
                highWatermark < 0 ||
                requestedCount != configuredCredentialIds.Count ||
                revokedCount < 0 || revokedCount > requestedCount)
            {
                throw new CommandApprovalOperatorCredentialRevocationUnavailableException();
            }

            if (!await reader.NextResultAsync(cancellationToken))
            {
                throw new CommandApprovalOperatorCredentialRevocationUnavailableException();
            }

            EnsureRevocationSchema(reader);
            var requestedIds = configuredCredentialIds.ToHashSet(StringComparer.Ordinal);
            var observedIds = new HashSet<string>(StringComparer.Ordinal);
            var revocations = new List<CommandApprovalOperatorCredentialRevocation>(revokedCount);
            long previousSequence = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                if (revocations.Count == revokedCount)
                {
                    throw new CommandApprovalOperatorCredentialRevocationUnavailableException();
                }

                var sequence = reader.GetInt64(0);
                var credentialIdSha256 = reader.GetString(1);
                var revokedAtUtc = reader.GetDateTimeOffset(2);
                if (sequence <= previousSequence || sequence > highWatermark ||
                    !AgentCommandApprovalOperatorOptions.IsCanonicalLowerSha256(credentialIdSha256) ||
                    !requestedIds.Contains(credentialIdSha256) ||
                    !observedIds.Add(credentialIdSha256) ||
                    revokedAtUtc.Offset != TimeSpan.Zero || revokedAtUtc > observedAtUtc)
                {
                    throw new CommandApprovalOperatorCredentialRevocationUnavailableException();
                }

                previousSequence = sequence;
                revocations.Add(new CommandApprovalOperatorCredentialRevocation(
                    sequence,
                    credentialIdSha256,
                    revokedAtUtc));
            }

            if (revocations.Count != revokedCount ||
                await reader.NextResultAsync(cancellationToken))
            {
                throw new CommandApprovalOperatorCredentialRevocationUnavailableException();
            }

            var previousHighWatermark = Volatile.Read(ref _highWatermark);
            if (highWatermark < previousHighWatermark)
            {
                throw new CommandApprovalOperatorCredentialRevocationUnavailableException();
            }

            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _highWatermark, highWatermark);
            return new CommandApprovalOperatorCredentialRevocationSnapshot(
                observedAtUtc,
                highWatermark,
                revocations);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "Command-approval operator credential revocation query was canceled.",
                cancellationToken);
        }
        catch (CommandApprovalOperatorCredentialRevocationUnavailableException)
        {
            throw;
        }
        catch (SqlException exception)
        {
            throw new CommandApprovalOperatorCredentialRevocationUnavailableException(exception);
        }
        catch (Exception exception) when (IsProtocolException(exception))
        {
            throw new CommandApprovalOperatorCredentialRevocationUnavailableException(exception);
        }
    }

    private SqlCommand CreateCommand(
        SqlConnection connection,
        IReadOnlyList<string> configuredCredentialIds)
    {
        var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = ProcedureName;
        command.CommandTimeout = _queryTimeoutSeconds;
        command.Parameters.Add(new SqlParameter("@CredentialIdsJson", SqlDbType.NVarChar, -1)
        {
            Value = JsonSerializer.Serialize(configuredCredentialIds)
        });
        return command;
    }

    private static void ValidateCredentialIds(IReadOnlyList<string> configuredCredentialIds)
    {
        ArgumentNullException.ThrowIfNull(configuredCredentialIds);
        if (configuredCredentialIds.Count is < 1 or > AgentCommandApprovalOperatorOptions.MaximumCredentialCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(configuredCredentialIds),
                $"Configured credential count must be between 1 and {AgentCommandApprovalOperatorOptions.MaximumCredentialCount}.");
        }

        var uniqueIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var credentialId in configuredCredentialIds)
        {
            if (!AgentCommandApprovalOperatorOptions.IsCanonicalLowerSha256(credentialId) ||
                !uniqueIds.Add(credentialId))
            {
                throw new ArgumentException(
                    "Configured credential IDs must be unique canonical lowercase SHA-256 values.",
                    nameof(configuredCredentialIds));
            }
        }
    }

    private static void EnsureMetadataSchema(SqlDataReader reader) => EnsureSchema(
        reader,
        ("SchemaVersion", typeof(short)),
        ("ObservedAtUtc", typeof(DateTimeOffset)),
        ("HighWatermark", typeof(long)),
        ("RequestedCredentialCount", typeof(int)),
        ("RevokedCredentialCount", typeof(int)));

    private static void EnsureRevocationSchema(SqlDataReader reader) => EnsureSchema(
        reader,
        ("RevocationSequence", typeof(long)),
        ("CredentialIdSha256", typeof(string)),
        ("RevokedAtUtc", typeof(DateTimeOffset)));

    private static void EnsureSchema(
        SqlDataReader reader,
        params (string Name, Type Type)[] expected)
    {
        if (reader.FieldCount != expected.Length)
            throw new CommandApprovalOperatorCredentialRevocationUnavailableException();

        for (var ordinal = 0; ordinal < expected.Length; ordinal++)
        {
            if (!reader.GetName(ordinal).Equals(expected[ordinal].Name, StringComparison.Ordinal) ||
                reader.GetFieldType(ordinal) != expected[ordinal].Type)
            {
                throw new CommandApprovalOperatorCredentialRevocationUnavailableException();
            }
        }
    }

    private static bool IsProtocolException(Exception exception) =>
        exception is InvalidOperationException or IndexOutOfRangeException or InvalidCastException or
            SqlNullValueException or OverflowException or JsonException;
}
