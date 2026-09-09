using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.CommitRetention;

public sealed class SqlServerRetainedGitReferenceStore : IRetainedGitReferenceStore
{
    private const string RegisterProcedure = "agent.RegisterRetainedGitReference";
    private const string ListProcedure = "agent.ListReadyRetainedGitReferences";
    private const string ClaimProcedure = "agent.ClaimRetainedGitReferenceDeletion";
    private const string RetryProcedure = "agent.ScheduleRetainedGitReferenceRetry";
    private const string CompleteProcedure = "agent.CompleteRetainedGitReferenceDeletion";
    private const string ManualProcedure = "agent.MarkRetainedGitReferenceManualRecovery";
    private const string HealthProcedure = "agent.GetRetainedGitReferenceHealth";

    // Core SQL failures use this exact immediate domain wrapper and the shared SQL classifier;
    // immutable registration or the same revision CAS remains the retry authority.
    private static readonly SqlServerDeadlockRetryPolicy RetentionDeadlockRetryPolicy = new(
        deadlockDetector: exception => exception is RetainedGitReferenceStoreUnavailableException
        {
            InnerException: SqlException sqlException
        } && SqlServerDeadlockRetryPolicy.IsDeadlock(sqlException));

    private static readonly string[] SnapshotColumns =
    [
        "RetentionId", "JobId", "RunId", "RunAttemptId", "WorkspaceId", "WorkspaceGeneration",
        "RepositoryIdentity", "SourceLockIdentity", "ReferenceName", "ExpectedObjectId", "ExpiresAt",
        "CreatedAt", "Status", "Revision", "AttemptCount", "NextAttemptAt", "LastFailureCode",
        "UpdatedAt", "DispatchedAt", "CompletedAt", "ManualRecoveryAt"
    ];
    private static readonly string[] ReadyPageColumns = [.. SnapshotColumns, "ObservedAt"];
    private static readonly string[] RegistrationColumns = [.. SnapshotColumns, "IdempotentReplay"];
    private static readonly string[] TransitionColumns = ["Transitioned"];
    private static readonly string[] HealthColumns =
        ["ReadyCount", "ManualRecoveryCount", "OldestReadyAt", "ObservedAt"];

    private readonly string _connectionString;
    private readonly int _commandTimeoutSeconds;

    public SqlServerRetainedGitReferenceStore(string connectionString, AgentCommitRetentionOptions options)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A retained Git reference SQL Server connection string is required.", nameof(connectionString));
        ArgumentNullException.ThrowIfNull(options);
        if (options.CommandTimeoutSeconds is < 1 or > 300)
        {
            throw new ArgumentOutOfRangeException(nameof(options),
                "CommandTimeoutSeconds must be between 1 and 300.");
        }

        _connectionString = connectionString;
        _commandTimeoutSeconds = options.CommandTimeoutSeconds;
    }

    public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(
        RetainedGitReferenceDefinition definition,
        CancellationToken cancellationToken)
    {
        ValidateDefinition(definition);
        return ExecuteWithDeadlockRetryAsync(
            token => RegisterOnceAsync(definition, token), cancellationToken);
    }

    public Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(
        RetainedGitReferenceCursor? after,
        DateTimeOffset now,
        int pageSize,
        CancellationToken cancellationToken)
    {
        if (pageSize is < 1 or > AgentCommitRetentionOptions.SqlMaximumPageSize)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        return ExecuteWithDeadlockRetryAsync(
            token => ListOnceAsync(after, now, pageSize, token), cancellationToken);
    }

    public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(
        Guid retentionId,
        long expectedRevision,
        DateTimeOffset now,
        DateTimeOffset dispatchRecoveryAt,
        CancellationToken cancellationToken)
    {
        ValidateTransitionIdentity(retentionId, expectedRevision);
        if (dispatchRecoveryAt <= now) throw new ArgumentOutOfRangeException(nameof(dispatchRecoveryAt));
        return ExecuteWithDeadlockRetryAsync(
            token => ClaimOnceAsync(retentionId, expectedRevision, now, dispatchRecoveryAt, token), cancellationToken);
    }

    public Task<bool> TryScheduleRetryAsync(
        Guid retentionId,
        long expectedRevision,
        DateTimeOffset now,
        DateTimeOffset nextAttemptAt,
        string failureCode,
        CancellationToken cancellationToken)
    {
        ValidateTransitionIdentity(retentionId, expectedRevision);
        ValidateCode(failureCode);
        if (nextAttemptAt <= now) throw new ArgumentOutOfRangeException(nameof(nextAttemptAt));
        return ExecuteTransitionAsync(
            RetryProcedure, retentionId, expectedRevision, now, failureCode, nextAttemptAt, cancellationToken);
    }

    public Task<bool> TryCompleteAsync(
        Guid retentionId,
        long expectedRevision,
        DateTimeOffset now,
        string completionCode,
        CancellationToken cancellationToken)
    {
        ValidateTransitionIdentity(retentionId, expectedRevision);
        ValidateCode(completionCode);
        return ExecuteTransitionAsync(
            CompleteProcedure, retentionId, expectedRevision, now, completionCode, null, cancellationToken);
    }

    public Task<bool> TryMarkManualRecoveryAsync(
        Guid retentionId,
        long expectedRevision,
        DateTimeOffset now,
        string failureCode,
        CancellationToken cancellationToken)
    {
        ValidateTransitionIdentity(retentionId, expectedRevision);
        ValidateCode(failureCode);
        return ExecuteTransitionAsync(
            ManualProcedure, retentionId, expectedRevision, now, failureCode, null, cancellationToken);
    }

    public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(
        DateTimeOffset now,
        int readyCountLimit,
        CancellationToken cancellationToken)
    {
        if (readyCountLimit is < 1 or > 1_000_001) throw new ArgumentOutOfRangeException(nameof(readyCountLimit));
        return ExecuteWithDeadlockRetryAsync(
            token => GetHealthOnceAsync(now, readyCountLimit, token), cancellationToken);
    }

    // One cooperative deadline covers open, SQL reads, backoff and all attempts.
    // Always await owned cleanup: a canceled/failed receipt does not prove rollback.
    // Same-revision CAS replay may conservatively return null/false after a commit.
    private async Task<T> ExecuteWithDeadlockRetryAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(_commandTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            var result = await RetentionDeadlockRetryPolicy.ExecuteAsync(
                SqlServerDeadlockRetryComponent.CommitRetentionReaper,
                action,
                linked.Token);
            cancellationToken.ThrowIfCancellationRequested();
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "The retained Git reference operation was canceled.", exception, cancellationToken);
        }
        catch (Exception exception) when (deadline.IsCancellationRequested)
        {
            throw new RetainedGitReferenceStoreUnavailableException(
                "The retained Git reference deadline expired; any transition outcome must be reconciled.",
                exception);
        }
    }

    private async Task<RetainedGitReferenceRegistrationResult> RegisterOnceAsync(
        RetainedGitReferenceDefinition definition,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, RegisterProcedure);
            AddDefinitionParameters(command, definition);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
            ValidateColumns(reader, RegistrationColumns);
            if (!await reader.ReadAsync(cancellationToken)) throw InvalidResponse("registration returned no receipt");
            var snapshot = ReadSnapshot(reader);
            var replay = ReadBoolean(reader, 21);
            if (await reader.ReadAsync(cancellationToken)) throw InvalidResponse("registration returned multiple receipts");
            await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);
            if (snapshot.Definition != definition)
                throw new RetainedGitReferenceIntegrityException("The retained Git reference registration receipt drifted from its definition.");
            return new RetainedGitReferenceRegistrationResult(snapshot, replay);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (SqlException exception) when (IsIntegrityError(exception.Number))
        {
            throw new RetainedGitReferenceIntegrityException(
                "The retained Git reference registration violated its durable identity contract.", exception);
        }
        catch (RetainedGitReferenceIntegrityException) { throw; }
        catch (Exception exception) when (IsStoreFailure(exception))
        {
            throw new RetainedGitReferenceStoreUnavailableException(
                "The retained Git reference registration store is unavailable.", exception);
        }
    }

    private async Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListOnceAsync(
        RetainedGitReferenceCursor? after,
        DateTimeOffset now,
        int pageSize,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, ListProcedure);
            command.Parameters.Add(new SqlParameter("@Now", SqlDbType.DateTimeOffset) { Value = now });
            command.Parameters.Add(new SqlParameter("@AfterReadyAt", SqlDbType.DateTimeOffset)
            { Value = after is null ? DBNull.Value : after.ReadyAt });
            command.Parameters.Add(new SqlParameter("@AfterRetentionId", SqlDbType.UniqueIdentifier)
            { Value = after is null ? DBNull.Value : after.RetentionId });
            command.Parameters.Add(new SqlParameter("@PageSize", SqlDbType.Int) { Value = pageSize });
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
            return await ReadReadyPageAsync(reader, after, now, pageSize, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (RetainedGitReferenceStoreUnavailableException) { throw; }
        catch (Exception exception) when (IsStoreFailure(exception))
        {
            throw new RetainedGitReferenceStoreUnavailableException(
                "The retained Git reference ready query is unavailable.", exception);
        }
    }

    // The parser accepts DbDataReader so the actual admission path can be exercised
    // with deterministic typed receipts, without a separate test-only implementation.
    private static async Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ReadReadyPageAsync(
        DbDataReader reader,
        RetainedGitReferenceCursor? after,
        DateTimeOffset _,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var items = new List<RetainedGitReferenceSnapshot>(pageSize);
        var previous = after;
        ValidateColumns(reader, ReadyPageColumns);
        if (reader.GetFieldType(21) != typeof(DateTimeOffset))
            throw InvalidResponse("invalid datetimeoffset cutoff schema");
        DateTimeOffset? databaseCutoff = null;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (items.Count == pageSize) throw InvalidResponse("ready query exceeded its bounded page");
            var item = ReadSnapshot(reader);
            // The same SQL clock value must both filter and describe this whole page.
            // Never fall back to caller time, including when the caller is ahead.
            var observedAt = ReadDateTimeOffset(reader, 21);
            if (observedAt.Offset != TimeSpan.Zero) throw InvalidResponse("ready query cutoff must be UTC");
            if (databaseCutoff is { } cutoff && observedAt != cutoff)
                throw InvalidResponse("ready query cutoff drifted within its page");
            databaseCutoff = observedAt;
            if (item.Status is not (RetainedGitReferenceStatus.Pending or RetainedGitReferenceStatus.DeletionDispatched) ||
                item.NextAttemptAt > observedAt)
                throw InvalidResponse("ready query returned an ineligible record");
            if (previous is not null && RetainedGitReferenceReaper.CompareCursors(item.Cursor, previous) <= 0)
                throw InvalidResponse("ready query violated stable cursor order");
            previous = item.Cursor;
            items.Add(item);
        }
        await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);
        return items;
    }

    private async Task<RetainedGitReferenceSnapshot?> ClaimOnceAsync(
        Guid retentionId,
        long expectedRevision,
        DateTimeOffset now,
        DateTimeOffset dispatchRecoveryAt,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, ClaimProcedure);
            AddTransitionIdentity(command, retentionId, expectedRevision, now);
            command.Parameters.Add(new SqlParameter("@DispatchRecoveryAt", SqlDbType.DateTimeOffset)
            { Value = dispatchRecoveryAt });
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
            ValidateColumns(reader, SnapshotColumns);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);
                return null;
            }
            var snapshot = ReadSnapshot(reader);
            if (await reader.ReadAsync(cancellationToken)) throw InvalidResponse("claim returned multiple receipts");
            await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);
            if (snapshot.Status != RetainedGitReferenceStatus.DeletionDispatched ||
                snapshot.Revision != expectedRevision + 1 || snapshot.AttemptCount <= 0)
                throw InvalidResponse("claim returned an inconsistent receipt");
            return snapshot;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (IsStoreFailure(exception))
        {
            throw new RetainedGitReferenceStoreUnavailableException(
                "The retained Git reference deletion claim is unavailable.", exception);
        }
    }

    private Task<bool> ExecuteTransitionAsync(
        string procedure,
        Guid retentionId,
        long expectedRevision,
        DateTimeOffset now,
        string code,
        DateTimeOffset? nextAttemptAt,
        CancellationToken cancellationToken) =>
        ExecuteWithDeadlockRetryAsync(async token =>
        {
            try
            {
                await using var connection = await OpenAsync(token);
                await using var command = CreateCommand(connection, procedure);
                AddTransitionIdentity(command, retentionId, expectedRevision, now);
                command.Parameters.Add(new SqlParameter("@Code", SqlDbType.NVarChar, 128) { Value = code });
                if (nextAttemptAt is not null)
                    command.Parameters.Add(new SqlParameter("@NextAttemptAt", SqlDbType.DateTimeOffset)
                    { Value = nextAttemptAt.Value });
                return await ExecuteTransitionReceiptAsync(command, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (SqlException exception) when (IsIntegrityError(exception.Number))
            {
                throw new RetainedGitReferenceIntegrityException(
                    "The retained Git reference transition violated its state contract.", exception);
            }
            catch (RetainedGitReferenceIntegrityException) { throw; }
            catch (Exception exception) when (IsStoreFailure(exception))
            {
                throw new RetainedGitReferenceStoreUnavailableException(
                    "The retained Git reference transition store is unavailable.", exception);
            }
        }, cancellationToken);

    private async Task<RetainedGitReferenceHealthSnapshot> GetHealthOnceAsync(
        DateTimeOffset now,
        int readyCountLimit,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, HealthProcedure);
            command.Parameters.Add(new SqlParameter("@Now", SqlDbType.DateTimeOffset) { Value = now });
            command.Parameters.Add(new SqlParameter("@ReadyCountLimit", SqlDbType.Int) { Value = readyCountLimit });
            return await ExecuteHealthQueryAsync(command, readyCountLimit, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (IsStoreFailure(exception))
        {
            throw new RetainedGitReferenceStoreUnavailableException(
                "The retained Git reference health query is unavailable.", exception);
        }
    }

    private static async Task<bool> ExecuteTransitionReceiptAsync(
        DbCommand command, CancellationToken token)
    {
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        ValidateColumns(reader, TransitionColumns);
        if (!await reader.ReadAsync(token)) throw InvalidResponse("transition returned no receipt");
        var transitioned = ReadBoolean(reader, 0);
        if (await reader.ReadAsync(token)) throw InvalidResponse("transition returned multiple receipts");
        await EnsureNoAdditionalResultSetsAsync(reader, token);
        return transitioned;
    }

    private static async Task<RetainedGitReferenceHealthSnapshot> ExecuteHealthQueryAsync(
        DbCommand command, int readyCountLimit, CancellationToken cancellationToken)
    {
        var result = await ExecuteHealthReceiptAsync(command, cancellationToken);
        if (result.ReadyCount < 0 || result.ReadyCount > readyCountLimit ||
            result.ManualRecoveryCount < 0 || result.ManualRecoveryCount > readyCountLimit)
            throw InvalidResponse("health query returned counts outside the requested bound");
        if (result.ObservedAt.Offset != TimeSpan.Zero)
            throw InvalidResponse("health query returned a non-UTC database observation");
        if (result.OldestReadyAt is { } oldest && oldest > result.ObservedAt)
            throw InvalidResponse("health query returned oldest readiness after the database cutoff");
        return result;
    }

    private static async Task<RetainedGitReferenceHealthSnapshot> ExecuteHealthReceiptAsync(
        DbCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        ValidateColumns(reader, HealthColumns);
        if (!await reader.ReadAsync(cancellationToken)) throw InvalidResponse("health query returned no receipt");
        var result = new RetainedGitReferenceHealthSnapshot(
            ReadInt32(reader, 0), ReadInt32(reader, 1), ReadNullableDateTimeOffset(reader, 2),
            ReadDateTimeOffset(reader, 3));
        if (await reader.ReadAsync(cancellationToken)) throw InvalidResponse("health query returned multiple receipts");
        await EnsureNoAdditionalResultSetsAsync(reader, cancellationToken);
        return result;
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        try { await connection.OpenAsync(cancellationToken); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }

    private SqlCommand CreateCommand(SqlConnection connection, string procedure) => new()
    {
        Connection = connection,
        CommandType = CommandType.StoredProcedure,
        CommandText = procedure,
        CommandTimeout = _commandTimeoutSeconds
    };

    private static void AddDefinitionParameters(SqlCommand command, RetainedGitReferenceDefinition value)
    {
        command.Parameters.Add(new SqlParameter("@RetentionId", SqlDbType.UniqueIdentifier) { Value = value.RetentionId });
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = value.JobId });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = value.RunId });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = value.RunAttemptId });
        command.Parameters.Add(new SqlParameter("@WorkspaceId", SqlDbType.UniqueIdentifier) { Value = value.WorkspaceId });
        command.Parameters.Add(new SqlParameter("@WorkspaceGeneration", SqlDbType.UniqueIdentifier) { Value = value.WorkspaceGeneration });
        command.Parameters.Add(new SqlParameter("@RepositoryIdentity", SqlDbType.Char, 64) { Value = value.RepositoryIdentity });
        command.Parameters.Add(new SqlParameter("@SourceLockIdentity", SqlDbType.NVarChar, 512) { Value = value.SourceLockIdentity });
        command.Parameters.Add(new SqlParameter("@ReferenceName", SqlDbType.NVarChar, 768) { Value = value.ReferenceName });
        command.Parameters.Add(new SqlParameter("@ExpectedObjectId", SqlDbType.VarChar, 64) { Value = value.ExpectedObjectId });
        command.Parameters.Add(new SqlParameter("@ExpiresAt", SqlDbType.DateTimeOffset) { Value = value.ExpiresAt });
        command.Parameters.Add(new SqlParameter("@CreatedAt", SqlDbType.DateTimeOffset) { Value = value.CreatedAt });
    }

    private static void AddTransitionIdentity(
        SqlCommand command, Guid retentionId, long expectedRevision, DateTimeOffset now)
    {
        command.Parameters.Add(new SqlParameter("@RetentionId", SqlDbType.UniqueIdentifier) { Value = retentionId });
        command.Parameters.Add(new SqlParameter("@ExpectedRevision", SqlDbType.BigInt) { Value = expectedRevision });
        command.Parameters.Add(new SqlParameter("@Now", SqlDbType.DateTimeOffset) { Value = now });
    }

    private static RetainedGitReferenceSnapshot ReadSnapshot(DbDataReader reader)
    {
        var definition = new RetainedGitReferenceDefinition(
            ReadGuid(reader, 0), ReadGuid(reader, 1), ReadGuid(reader, 2), ReadGuid(reader, 3),
            ReadGuid(reader, 4), ReadGuid(reader, 5), ReadString(reader, 6), ReadString(reader, 7),
            ReadString(reader, 8), ReadString(reader, 9), ReadDateTimeOffset(reader, 10),
            ReadDateTimeOffset(reader, 11));
        var statusValue = ReadByte(reader, 12);
        if (!Enum.IsDefined(typeof(RetainedGitReferenceStatus), statusValue))
            throw InvalidResponse("snapshot status is outside the protocol range");
        return new RetainedGitReferenceSnapshot(
            definition, (RetainedGitReferenceStatus)statusValue, ReadInt64(reader, 13),
            ReadInt32(reader, 14), ReadDateTimeOffset(reader, 15), ReadNullableString(reader, 16),
            ReadDateTimeOffset(reader, 17), ReadNullableDateTimeOffset(reader, 18),
            ReadNullableDateTimeOffset(reader, 19), ReadNullableDateTimeOffset(reader, 20));
    }

    private static void ValidateDefinition(RetainedGitReferenceDefinition value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.RetentionId == Guid.Empty || value.JobId == Guid.Empty || value.RunId == Guid.Empty ||
            value.RunAttemptId == Guid.Empty || value.WorkspaceId == Guid.Empty || value.WorkspaceGeneration == Guid.Empty)
            throw new ArgumentException("Retained Git reference identifiers must be non-empty.", nameof(value));
        if (!IsCanonicalLowerHex(value.RepositoryIdentity, 64) ||
            string.IsNullOrWhiteSpace(value.SourceLockIdentity) || value.SourceLockIdentity.Length > 512 ||
            value.SourceLockIdentity.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(value.ReferenceName) || value.ReferenceName.Length > 768 ||
            value.ReferenceName.Any(char.IsControl) ||
            !value.ReferenceName.StartsWith("refs/heads/", StringComparison.Ordinal) ||
            !IsCanonicalLowerHex(value.ExpectedObjectId, 40, 64) ||
            value.ExpiresAt <= value.CreatedAt)
            throw new ArgumentException("Retained Git reference metadata is invalid.", nameof(value));
    }

    private static void ValidateTransitionIdentity(Guid id, long revision)
    {
        if (id == Guid.Empty) throw new ArgumentException("Retention identity must be non-empty.", nameof(id));
        if (revision < 0) throw new ArgumentOutOfRangeException(nameof(revision));
    }

    private static void ValidateCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 128 || code.Any(char.IsControl))
            throw new ArgumentException("Transition code is invalid.", nameof(code));
    }

    private static bool IsCanonicalLowerHex(string? value, params int[] lengths) =>
        value is not null && lengths.Contains(value.Length) &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsIntegrityError(int number) => number is >= 51260 and <= 51269;
    private static bool IsStoreFailure(Exception exception) =>
        exception is SqlException or InvalidOperationException or IndexOutOfRangeException or InvalidCastException or
            SqlNullValueException or OverflowException or InvalidDataException;
    private static RetainedGitReferenceStoreUnavailableException InvalidResponse(string detail) =>
        new($"The retained Git reference store returned an invalid response: {detail}.");

    private static void ValidateColumns(DbDataReader reader, IReadOnlyList<string> expected)
    {
        if (reader.FieldCount != expected.Count) throw InvalidResponse("unexpected column count");
        for (var index = 0; index < expected.Count; index++)
            if (!reader.GetName(index).Equals(expected[index], StringComparison.Ordinal))
                throw InvalidResponse("unexpected result schema");
    }

    private static async Task EnsureNoAdditionalResultSetsAsync(DbDataReader reader, CancellationToken token)
    {
        if (await reader.NextResultAsync(token)) throw InvalidResponse("unexpected additional result set");
    }

    private static Guid ReadGuid(DbDataReader r, int i) =>
        !r.IsDBNull(i) && r.GetFieldType(i) == typeof(Guid) ? r.GetGuid(i) : throw InvalidResponse("invalid guid");
    private static string ReadString(DbDataReader r, int i) =>
        !r.IsDBNull(i) && r.GetFieldType(i) == typeof(string) ? r.GetString(i) : throw InvalidResponse("invalid string");
    private static string? ReadNullableString(DbDataReader r, int i) =>
        r.IsDBNull(i) ? null : r.GetFieldType(i) == typeof(string) ? r.GetString(i) : throw InvalidResponse("invalid nullable string");
    private static byte ReadByte(DbDataReader r, int i) =>
        !r.IsDBNull(i) && r.GetFieldType(i) == typeof(byte) ? r.GetByte(i) : throw InvalidResponse("invalid byte");
    private static long ReadInt64(DbDataReader r, int i) =>
        !r.IsDBNull(i) && r.GetFieldType(i) == typeof(long) ? r.GetInt64(i) : throw InvalidResponse("invalid bigint");
    private static int ReadInt32(DbDataReader r, int i) =>
        !r.IsDBNull(i) && r.GetFieldType(i) == typeof(int) ? r.GetInt32(i) : throw InvalidResponse("invalid int");
    private static bool ReadBoolean(DbDataReader r, int i) =>
        !r.IsDBNull(i) && r.GetFieldType(i) == typeof(bool) ? r.GetBoolean(i) : throw InvalidResponse("invalid bit");
    private static DateTimeOffset ReadDateTimeOffset(DbDataReader r, int i) =>
        !r.IsDBNull(i) && r.GetFieldType(i) == typeof(DateTimeOffset)
            ? r.GetFieldValue<DateTimeOffset>(i) : throw InvalidResponse("invalid datetimeoffset");
    private static DateTimeOffset? ReadNullableDateTimeOffset(DbDataReader r, int i) =>
        r.IsDBNull(i) ? null : r.GetFieldType(i) == typeof(DateTimeOffset)
            ? r.GetFieldValue<DateTimeOffset>(i) : throw InvalidResponse("invalid nullable datetimeoffset");
}
