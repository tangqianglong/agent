using System.Data;
using System.Diagnostics;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Observability;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

/// <summary>
/// SQL-backed, append-only Developer round journal. The exact LLM prompt is frozen before dispatch;
/// accepted action/observation payloads and post-round cursors are first-write-wins and fenced by the
/// current job lease. Payloads are private recovery data and must not be exported to telemetry.
/// </summary>
public sealed class SqlServerDeveloperSessionStepStore(string connectionString)
    : IDeveloperSessionStepStore
{
    private const int LeaseOwnerMax = 200;
    private readonly string _connectionString = !string.IsNullOrWhiteSpace(connectionString)
        ? connectionString
        : throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));

    public bool IsDurabilityEnabled => true;

    public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> GetStepsAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateIdentity(sessionId, sessionGeneration);
        return ExecuteSerializableAsync("load", async (connection, transaction, retryCancellationToken) =>
        {
            await ValidateCurrentSessionAsync(
                connection,
                transaction,
                lease,
                sessionId,
                sessionGeneration,
                retryCancellationToken);
            var steps = await LoadStepsAsync(
                connection,
                transaction,
                sessionId,
                retryCancellationToken);
            AgentDiagnostics.DeveloperStepJournalRounds.Record(
                steps.Count,
                new KeyValuePair<string, object?>("operation", "load"));
            ValidateStepSequence(steps, sessionId, sessionGeneration);
            return steps;
        }, cancellationToken);
    }

    public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionStepDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateStepDefinition(definition);
        return ExecuteSerializableAsync("prepare", async (connection, transaction, retryCancellationToken) =>
        {
            await ValidateCurrentSessionAsync(
                connection,
                transaction,
                lease,
                definition.SessionId,
                definition.SessionGeneration,
                retryCancellationToken);
            var summary = await LoadStepJournalSummaryAsync(
                connection,
                transaction,
                definition.SessionId,
                definition.SessionGeneration,
                retryCancellationToken);
            AgentDiagnostics.DeveloperStepJournalRounds.Record(
                summary.StepCount,
                new KeyValuePair<string, object?>("operation", "prepare"));
            ValidateStepJournalSummary(summary);

            DeveloperSessionStepSnapshot? existing = null;
            if (definition.RoundNo <= summary.MaximumRoundNo)
            {
                existing = await TryLoadStepAsync(
                    connection,
                    transaction,
                    definition.SessionId,
                    definition.RoundNo,
                    retryCancellationToken);
                if (existing is null)
                    throw new DeveloperSessionStepIntegrityException(
                        $"Developer session step {definition.RoundNo} is missing from a contiguous journal.");
                ValidateStepSnapshot(existing, definition.SessionId, definition.SessionGeneration);
            }

            if (existing is not null)
            {
                if (existing.Definition != definition)
                    throw new DeveloperSessionStepIntegrityException(
                        $"Developer session step {definition.RoundNo} was prepared with conflicting input.");
                return await AcquireStepAsync(
                    connection,
                    transaction,
                    lease,
                    existing,
                    retryCancellationToken);
            }

            var expectedRound = summary.GetNextRoundNo();
            if (definition.RoundNo != expectedRound || summary.PreparedCount != 0)
                throw new DeveloperSessionStepIntegrityException(
                    $"Developer session step {definition.RoundNo} is not the next contiguous round {expectedRound}.");

            await InsertPreparedStepAsync(
                connection,
                transaction,
                lease,
                definition,
                retryCancellationToken);
            return await ReloadStepAsync(
                connection,
                transaction,
                definition.SessionId,
                definition.RoundNo,
                retryCancellationToken);
        }, cancellationToken);
    }

    public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionStepCompletion completion,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateStepCompletion(completion);
        return ExecuteSerializableAsync("complete", async (connection, transaction, retryCancellationToken) =>
        {
            await ValidateCurrentSessionAsync(
                connection,
                transaction,
                lease,
                completion.SessionId,
                completion.SessionGeneration,
                retryCancellationToken);
            var summary = await LoadStepJournalSummaryAsync(
                connection,
                transaction,
                completion.SessionId,
                completion.SessionGeneration,
                retryCancellationToken);
            AgentDiagnostics.DeveloperStepJournalRounds.Record(
                summary.StepCount,
                new KeyValuePair<string, object?>("operation", "complete"));
            ValidateStepJournalSummary(summary);

            var existing = await TryLoadStepAsync(
                connection,
                transaction,
                completion.SessionId,
                completion.RoundNo,
                retryCancellationToken)
                ?? throw new DeveloperSessionStepIntegrityException(
                    $"Developer session step {completion.RoundNo} was not prepared before completion.");
            ValidateStepSnapshot(existing, completion.SessionId, completion.SessionGeneration);
            if (existing.Definition.SchemaVersion != completion.SchemaVersion)
                throw new DeveloperSessionStepIntegrityException(
                    $"Developer session step {completion.RoundNo} schema changed between prepare and complete.");

            DeveloperSessionStepCompletion? previous = null;
            if (completion.RoundNo > 1)
            {
                var previousSnapshot = await TryLoadStepAsync(
                    connection,
                    transaction,
                    completion.SessionId,
                    completion.RoundNo - 1,
                    retryCancellationToken)
                    ?? throw new DeveloperSessionStepIntegrityException(
                        $"Developer session step {completion.RoundNo - 1} is missing.");
                ValidateStepSnapshot(previousSnapshot, completion.SessionId, completion.SessionGeneration);
                previous = previousSnapshot.Completion;
                if (previous is null)
                    throw new DeveloperSessionStepIntegrityException(
                        $"Developer session step {completion.RoundNo - 1} is not completed.");
            }

            ValidateCompletionProgress(previous, completion);
            if (existing.State == DeveloperSessionStepState.Completed)
            {
                if (existing.Completion != completion)
                    throw new DeveloperSessionStepIntegrityException(
                        $"Developer session step {completion.RoundNo} was completed with conflicting output.");
                return await AcquireStepAsync(
                    connection,
                    transaction,
                    lease,
                    existing,
                    retryCancellationToken);
            }

            await UpdateCompletedStepAsync(
                connection,
                transaction,
                lease,
                completion,
                retryCancellationToken);
            return await ReloadStepAsync(
                connection,
                transaction,
                completion.SessionId,
                completion.RoundNo,
                retryCancellationToken);
        }, cancellationToken);
    }

    private static async Task ValidateCurrentSessionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken)
    {
        await using (var leaseCommand = connection.CreateCommand())
        {
            leaseCommand.Transaction = transaction;
            leaseCommand.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                SELECT 1
                FROM agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobs))
                INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                    ON r.JobId = j.JobId
                WHERE j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
                  AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now
                  AND r.RunAttemptId = @RunAttemptId AND r.RunId = @RunId
                  AND r.AttemptNo = @AttemptNo AND r.Status = @Running;
                """;
            AddExecutionLeaseParameters(leaseCommand, lease);
            leaseCommand.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt)
            {
                Value = (byte)RunAttemptStatus.Running
            });
            if (await leaseCommand.ExecuteScalarAsync(cancellationToken) is null)
                throw LeaseRejected(lease);
        }

        await using var checkpointCommand = connection.CreateCommand();
        checkpointCommand.Transaction = transaction;
        checkpointCommand.CommandText = """
            SELECT SessionGeneration, State, JobId, RunId, RunAttemptId, AttemptNo,
                   LastLeaseOwner, LastFencingToken
            FROM agent.AgentDeveloperSessionCheckpoints
                 WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentDeveloperSessionCheckpoints))
            WHERE SessionId = @SessionId;
            """;
        checkpointCommand.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier)
        {
            Value = sessionId
        });
        await using var reader = await checkpointCommand.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new DeveloperSessionStepException($"Developer session checkpoint {sessionId:D} does not exist.");

        var state = (DeveloperSessionCheckpointState)reader.GetByte(1);
        if (reader.GetGuid(0) != sessionGeneration)
            throw new DeveloperSessionStepIntegrityException(
                "Developer session generation conflicts with the step journal.");
        if (reader.GetGuid(2) != lease.JobId || reader.GetGuid(3) != lease.RunId ||
            reader.GetGuid(4) != lease.RunAttemptId || reader.GetInt32(5) != lease.AttemptNo)
            throw new DeveloperSessionStepConcurrencyException(
                "Developer session step lease identity does not match the durable checkpoint.");
        if (state != DeveloperSessionCheckpointState.Materialized)
            throw new DeveloperSessionStepException(
                $"Developer session steps cannot be accessed while checkpoint state is {state}.");
        if (!string.Equals(reader.GetString(6), NormalizeLeaseOwner(lease.LeaseOwner), StringComparison.Ordinal) ||
            reader.GetInt64(7) != lease.FencingToken)
            throw LeaseRejected(lease);
    }

    private static async Task<StepJournalSummary> LoadStepJournalSummaryAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = StepJournalSummarySelect;
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = sessionId });
        command.Parameters.Add(new SqlParameter("@SessionGeneration", SqlDbType.UniqueIdentifier)
        {
            Value = sessionGeneration
        });
        command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt)
        {
            Value = DeveloperSessionStepPayloadLimits.CurrentSchemaVersion
        });
        AddState(command, "@Prepared", DeveloperSessionStepState.Prepared);
        AddState(command, "@Completed", DeveloperSessionStepState.Completed);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new DeveloperSessionStepIntegrityException(
                "SQL Server did not return a Developer session step journal summary.");
        return new StepJournalSummary(
            reader.GetInt64(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt64(3),
            reader.IsDBNull(4) ? null : reader.GetInt32(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7));
    }

    private static async Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var result = new List<DeveloperSessionStepSnapshot>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = StepSelect + Environment.NewLine + """
            FROM agent.AgentDeveloperSessionSteps WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentDeveloperSessionSteps))
            WHERE SessionId = @SessionId
            ORDER BY RoundNo;
            """;
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = sessionId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(ReadStep(reader));
        return result;
    }

    private static async Task<DeveloperSessionStepSnapshot?> TryLoadStepAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid sessionId,
        int roundNo,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = StepSelect + Environment.NewLine + """
            FROM agent.AgentDeveloperSessionSteps WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentDeveloperSessionSteps))
            WHERE SessionId = @SessionId AND RoundNo = @RoundNo;
            """;
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = sessionId });
        command.Parameters.Add(new SqlParameter("@RoundNo", SqlDbType.Int) { Value = roundNo });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadStep(reader) : null;
    }

    private static async Task<DeveloperSessionStepSnapshot> ReloadStepAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid sessionId,
        int roundNo,
        CancellationToken cancellationToken) =>
        await TryLoadStepAsync(connection, transaction, sessionId, roundNo, cancellationToken)
        ?? throw new DeveloperSessionStepIntegrityException(
            $"Developer session step {roundNo} disappeared during a fenced transition.");

    private static async Task InsertPreparedStepAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        DeveloperSessionStepDefinition definition,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            INSERT agent.AgentDeveloperSessionSteps
            (
                SessionId, SessionGeneration, RoundNo, SchemaVersion, State,
                PromptPayload, PromptHash,
                ActionType, ActionPayload, ActionHash, ObservationPayload, ObservationHash,
                ActionCounted, LlmCalls, ReadFiles, Searches, Writes, Builds, Tests, TeamMessages,
                RepeatedActionCount, NoProgressCount, DiffInspected, HasChanges,
                LastLeaseOwner, LastFencingToken, CreatedAt, UpdatedAt, CompletedAt
            )
            VALUES
            (
                @SessionId, @SessionGeneration, @RoundNo, @SchemaVersion, @Prepared,
                @PromptPayload, @PromptHash,
                NULL, NULL, NULL, NULL, NULL,
                NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL,
                NULL, NULL, NULL, NULL,
                @LeaseOwner, @FencingToken, @Now, @Now, NULL
            );
            """;
        AddDefinitionParameters(command, definition);
        AddLeaseParameters(command, lease);
        AddState(command, "@Prepared", DeveloperSessionStepState.Prepared);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateCompletedStepAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        DeveloperSessionStepCompletion completion,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE agent.AgentDeveloperSessionSteps
            SET State = @Completed,
                ActionType = @ActionType,
                ActionPayload = @ActionPayload,
                ActionHash = @ActionHash,
                ObservationPayload = @ObservationPayload,
                ObservationHash = @ObservationHash,
                ActionCounted = @ActionCounted,
                LlmCalls = @LlmCalls,
                ReadFiles = @ReadFiles,
                Searches = @Searches,
                Writes = @Writes,
                Builds = @Builds,
                Tests = @Tests,
                TeamMessages = @TeamMessages,
                RepeatedActionCount = @RepeatedActionCount,
                NoProgressCount = @NoProgressCount,
                DiffInspected = @DiffInspected,
                HasChanges = @HasChanges,
                LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken,
                UpdatedAt = @Now,
                CompletedAt = @Now
            WHERE SessionId = @SessionId AND RoundNo = @RoundNo
              AND SessionGeneration = @SessionGeneration
              AND SchemaVersion = @SchemaVersion AND State = @Prepared;
            """;
        AddCompletionParameters(command, completion);
        AddLeaseParameters(command, lease);
        AddState(command, "@Prepared", DeveloperSessionStepState.Prepared);
        AddState(command, "@Completed", DeveloperSessionStepState.Completed);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DeveloperSessionStepConcurrencyException(
                $"Could not complete Developer session step {completion.RoundNo} because it changed concurrently.");
    }

    private static async Task<DeveloperSessionStepSnapshot> AcquireStepAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        DeveloperSessionStepSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var owner = NormalizeLeaseOwner(lease.LeaseOwner);
        if (lease.FencingToken < snapshot.LastFencingToken ||
            (lease.FencingToken == snapshot.LastFencingToken &&
             !string.Equals(owner, snapshot.LastLeaseOwner, StringComparison.Ordinal)))
            throw new DeveloperSessionStepConcurrencyException(
                $"Developer session step rejected stale lease fence {lease.FencingToken}; " +
                $"current fence is {snapshot.LastFencingToken}.");

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE agent.AgentDeveloperSessionSteps
            SET LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken,
                UpdatedAt = SYSUTCDATETIME()
            WHERE SessionId = @SessionId AND RoundNo = @RoundNo
              AND LastFencingToken = @PreviousFencingToken
              AND LastLeaseOwner = @PreviousLeaseOwner;
            """;
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier)
        {
            Value = snapshot.Definition.SessionId
        });
        command.Parameters.Add(new SqlParameter("@RoundNo", SqlDbType.Int)
        {
            Value = snapshot.Definition.RoundNo
        });
        command.Parameters.Add(new SqlParameter("@PreviousFencingToken", SqlDbType.BigInt)
        {
            Value = snapshot.LastFencingToken
        });
        command.Parameters.Add(new SqlParameter("@PreviousLeaseOwner", SqlDbType.NVarChar, LeaseOwnerMax)
        {
            Value = snapshot.LastLeaseOwner
        });
        AddLeaseParameters(command, lease);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DeveloperSessionStepConcurrencyException(
                $"Could not acquire Developer session step {snapshot.Definition.RoundNo} because it changed concurrently.");
        return await ReloadStepAsync(
            connection,
            transaction,
            snapshot.Definition.SessionId,
            snapshot.Definition.RoundNo,
            cancellationToken);
    }

    private async Task<T> ExecuteSerializableAsync<T>(
        string operation,
        Func<SqlConnection, SqlTransaction, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = "success";
        try
        {
            return await SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
                SqlServerDeadlockRetryComponent.DeveloperSessionStepStore,
                async retryCancellationToken =>
                {
                    await using var connection = new SqlConnection(_connectionString);
                    await connection.OpenAsync(retryCancellationToken);
                    await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                        IsolationLevel.Serializable,
                        retryCancellationToken);
                    try
                    {
                        var result = await action(connection, transaction, retryCancellationToken);
                        await transaction.CommitAsync(retryCancellationToken);
                        return result;
                    }
                    catch (SqlException exception) when (exception.Number is 2601 or 2627)
                    {
                        await TryRollbackAsync(transaction);
                        throw new DeveloperSessionStepIntegrityException(
                            "SQL Server rejected a conflicting Developer session step identity.",
                            exception);
                    }
                    catch
                    {
                        await TryRollbackAsync(transaction);
                        throw;
                    }
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        catch
        {
            outcome = "failure";
            AgentDiagnostics.DeveloperStepStoreErrors.Add(
                1,
                new KeyValuePair<string, object?>("operation", operation));
            throw;
        }
        finally
        {
            var tags = new TagList
            {
                { "operation", operation },
                { "outcome", outcome }
            };
            AgentDiagnostics.DeveloperStepStoreOperations.Add(1, tags);
            AgentDiagnostics.DeveloperStepStoreDurationMilliseconds.Record(
                Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                tags);
        }
    }

    private static async Task TryRollbackAsync(SqlTransaction transaction)
    {
        try
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (InvalidOperationException) { }
        catch (SqlException) { }
    }

    private static DeveloperSessionStepSnapshot ReadStep(SqlDataReader reader)
    {
        var definition = new DeveloperSessionStepDefinition
        {
            SessionId = reader.GetGuid(0),
            SessionGeneration = reader.GetGuid(1),
            RoundNo = reader.GetInt32(2),
            SchemaVersion = reader.GetInt16(3),
            PromptPayload = reader.GetString(5),
            PromptHash = reader.GetString(6)
        };
        var state = (DeveloperSessionStepState)reader.GetByte(4);
        ValidateStepState(state);
        DeveloperSessionStepCompletion? completion = null;
        if (state == DeveloperSessionStepState.Completed)
        {
            completion = new DeveloperSessionStepCompletion
            {
                SessionId = definition.SessionId,
                SessionGeneration = definition.SessionGeneration,
                RoundNo = definition.RoundNo,
                SchemaVersion = definition.SchemaVersion,
                ActionType = reader.GetString(7),
                ActionPayload = reader.GetString(8),
                ActionHash = reader.GetString(9),
                ObservationPayload = reader.GetString(10),
                ObservationHash = reader.GetString(11),
                ActionCounted = reader.GetBoolean(12),
                LlmCalls = reader.GetInt32(13),
                ReadFiles = reader.GetInt32(14),
                Searches = reader.GetInt32(15),
                Writes = reader.GetInt32(16),
                Builds = reader.GetInt32(17),
                Tests = reader.GetInt32(18),
                TeamMessages = reader.GetInt32(19),
                RepeatedActionCount = reader.GetInt32(20),
                NoProgressCount = reader.GetInt32(21),
                DiffInspected = reader.GetBoolean(22),
                HasChanges = reader.GetBoolean(23)
            };
        }

        return new DeveloperSessionStepSnapshot
        {
            Definition = definition,
            State = state,
            Completion = completion,
            LastLeaseOwner = reader.GetString(24),
            LastFencingToken = reader.GetInt64(25),
            CreatedAt = reader.GetDateTimeOffset(26),
            UpdatedAt = reader.GetDateTimeOffset(27),
            CompletedAt = reader.IsDBNull(28) ? null : reader.GetDateTimeOffset(28)
        };
    }

    private static void AddDefinitionParameters(SqlCommand command, DeveloperSessionStepDefinition definition)
    {
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.SessionId
        });
        command.Parameters.Add(new SqlParameter("@SessionGeneration", SqlDbType.UniqueIdentifier)
        {
            Value = definition.SessionGeneration
        });
        command.Parameters.Add(new SqlParameter("@RoundNo", SqlDbType.Int)
        {
            Value = definition.RoundNo
        });
        command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt)
        {
            Value = definition.SchemaVersion
        });
        command.Parameters.Add(new SqlParameter("@PromptPayload", SqlDbType.NVarChar, -1)
        {
            Value = definition.PromptPayload
        });
        command.Parameters.Add(new SqlParameter("@PromptHash", SqlDbType.Char, 64)
        {
            Value = definition.PromptHash
        });
    }

    private static void AddCompletionParameters(SqlCommand command, DeveloperSessionStepCompletion completion)
    {
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier)
        {
            Value = completion.SessionId
        });
        command.Parameters.Add(new SqlParameter("@SessionGeneration", SqlDbType.UniqueIdentifier)
        {
            Value = completion.SessionGeneration
        });
        command.Parameters.Add(new SqlParameter("@RoundNo", SqlDbType.Int) { Value = completion.RoundNo });
        command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt)
        {
            Value = completion.SchemaVersion
        });
        command.Parameters.Add(new SqlParameter("@ActionType", SqlDbType.NVarChar,
            DeveloperSessionStepPayloadLimits.MaximumActionTypeCharacters)
        {
            Value = completion.ActionType
        });
        command.Parameters.Add(new SqlParameter("@ActionPayload", SqlDbType.NVarChar, -1)
        {
            Value = completion.ActionPayload
        });
        command.Parameters.Add(new SqlParameter("@ActionHash", SqlDbType.Char, 64)
        {
            Value = completion.ActionHash
        });
        command.Parameters.Add(new SqlParameter("@ObservationPayload", SqlDbType.NVarChar, -1)
        {
            Value = completion.ObservationPayload
        });
        command.Parameters.Add(new SqlParameter("@ObservationHash", SqlDbType.Char, 64)
        {
            Value = completion.ObservationHash
        });
        command.Parameters.Add(new SqlParameter("@ActionCounted", SqlDbType.Bit)
        {
            Value = completion.ActionCounted
        });
        command.Parameters.Add(new SqlParameter("@LlmCalls", SqlDbType.Int) { Value = completion.LlmCalls });
        command.Parameters.Add(new SqlParameter("@ReadFiles", SqlDbType.Int) { Value = completion.ReadFiles });
        command.Parameters.Add(new SqlParameter("@Searches", SqlDbType.Int) { Value = completion.Searches });
        command.Parameters.Add(new SqlParameter("@Writes", SqlDbType.Int) { Value = completion.Writes });
        command.Parameters.Add(new SqlParameter("@Builds", SqlDbType.Int) { Value = completion.Builds });
        command.Parameters.Add(new SqlParameter("@Tests", SqlDbType.Int) { Value = completion.Tests });
        command.Parameters.Add(new SqlParameter("@TeamMessages", SqlDbType.Int) { Value = completion.TeamMessages });
        command.Parameters.Add(new SqlParameter("@RepeatedActionCount", SqlDbType.Int)
        {
            Value = completion.RepeatedActionCount
        });
        command.Parameters.Add(new SqlParameter("@NoProgressCount", SqlDbType.Int)
        {
            Value = completion.NoProgressCount
        });
        command.Parameters.Add(new SqlParameter("@DiffInspected", SqlDbType.Bit)
        {
            Value = completion.DiffInspected
        });
        command.Parameters.Add(new SqlParameter("@HasChanges", SqlDbType.Bit)
        {
            Value = completion.HasChanges
        });
    }

    private static void AddExecutionLeaseParameters(SqlCommand command, AgentJournalExecutionLease lease)
    {
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
        {
            Value = lease.JobId
        });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier)
        {
            Value = lease.RunId
        });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = lease.RunAttemptId
        });
        command.Parameters.Add(new SqlParameter("@AttemptNo", SqlDbType.Int)
        {
            Value = lease.AttemptNo
        });
        AddLeaseParameters(command, lease);
    }

    private static void AddLeaseParameters(SqlCommand command, AgentJournalExecutionLease lease)
    {
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, LeaseOwnerMax)
        {
            Value = NormalizeLeaseOwner(lease.LeaseOwner)
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt)
        {
            Value = lease.FencingToken
        });
    }

    private static void AddState(SqlCommand command, string name, DeveloperSessionStepState state) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.TinyInt) { Value = (byte)state });

    private static void ValidateStepJournalSummary(StepJournalSummary summary)
    {
        if (summary.InvalidStateCount != 0)
            throw new DeveloperSessionStepIntegrityException(
                "Developer session step journal contains an unsupported state.");
        if (summary.GenerationMismatchCount != 0)
            throw new DeveloperSessionStepIntegrityException(
                "Developer session step journal contains a conflicting session generation.");
        if (summary.SchemaMismatchCount != 0)
            throw new DeveloperSessionStepIntegrityException(
                "Developer session step journal contains an unsupported schema version.");

        if (summary.StepCount == 0)
        {
            if (summary.MinimumRoundNo != 0 || summary.MaximumRoundNo != 0 ||
                summary.PreparedCount != 0 || summary.PreparedRoundNo is not null)
                throw new DeveloperSessionStepIntegrityException(
                    "An empty Developer session step journal returned conflicting aggregate metadata.");
            return;
        }

        if (summary.MinimumRoundNo != 1 || summary.MaximumRoundNo <= 0 ||
            summary.StepCount != summary.MaximumRoundNo)
            throw new DeveloperSessionStepIntegrityException(
                "Developer session step journal contains a non-contiguous round sequence.");
        if (summary.PreparedCount is < 0 or > 1 ||
            (summary.PreparedCount == 0 && summary.PreparedRoundNo is not null) ||
            (summary.PreparedCount == 1 && summary.PreparedRoundNo != summary.MaximumRoundNo))
            throw new DeveloperSessionStepIntegrityException(
                "Developer session step journal contains a prepared step before its tail.");
    }

    private static void ValidateStepSequence(
        IReadOnlyList<DeveloperSessionStepSnapshot> snapshots,
        Guid sessionId,
        Guid sessionGeneration)
    {
        var expectedRound = 1;
        var preparedSeen = false;
        DeveloperSessionStepCompletion? previous = null;
        foreach (var snapshot in snapshots)
        {
            if (snapshot.Definition.RoundNo != expectedRound++)
                throw new DeveloperSessionStepIntegrityException(
                    "Developer session step journal contains a non-contiguous round sequence.");
            if (preparedSeen)
                throw new DeveloperSessionStepIntegrityException(
                    "Developer session step journal contains a prepared step before its tail.");
            ValidateStepSnapshot(snapshot, sessionId, sessionGeneration);
            preparedSeen = snapshot.State == DeveloperSessionStepState.Prepared;
            if (snapshot.Completion is not null)
            {
                ValidateCompletionProgress(previous, snapshot.Completion);
                previous = snapshot.Completion;
            }
        }
    }

    private static void ValidateStepSnapshot(
        DeveloperSessionStepSnapshot snapshot,
        Guid sessionId,
        Guid sessionGeneration)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Definition.SessionId != sessionId ||
            snapshot.Definition.SessionGeneration != sessionGeneration)
            throw new DeveloperSessionStepIntegrityException(
                "Developer session step identity conflicts with its checkpoint.");
        ValidateStepState(snapshot.State);
        if ((snapshot.State == DeveloperSessionStepState.Completed) != (snapshot.Completion is not null) ||
            (snapshot.State == DeveloperSessionStepState.Prepared) != (snapshot.CompletedAt is null))
            throw new DeveloperSessionStepIntegrityException(
                "Developer session step state and completion payload disagree.");
        if (snapshot.UpdatedAt < snapshot.CreatedAt ||
            (snapshot.CompletedAt is not null && snapshot.CompletedAt < snapshot.CreatedAt))
            throw new DeveloperSessionStepIntegrityException(
                "Developer session step timestamps violate the durable lifecycle.");

        ValidateStepDefinition(snapshot.Definition);
        if (snapshot.Completion is null) return;
        if (snapshot.Completion.SessionId != snapshot.Definition.SessionId ||
            snapshot.Completion.SessionGeneration != snapshot.Definition.SessionGeneration ||
            snapshot.Completion.RoundNo != snapshot.Definition.RoundNo ||
            snapshot.Completion.SchemaVersion != snapshot.Definition.SchemaVersion)
            throw new DeveloperSessionStepIntegrityException(
                "Developer session step completion identity conflicts with its frozen definition.");
        ValidateStepCompletion(snapshot.Completion);
    }

    private static void ValidateStepState(DeveloperSessionStepState state)
    {
        if (state is not DeveloperSessionStepState.Prepared and not DeveloperSessionStepState.Completed)
            throw new DeveloperSessionStepIntegrityException(
                $"Unsupported Developer session step state value {(byte)state}.");
    }

    private static void ValidateStepDefinition(DeveloperSessionStepDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ValidateIdentity(definition.SessionId, definition.SessionGeneration);
        if (definition.RoundNo <= 0)
            throw new ArgumentOutOfRangeException(nameof(definition), "Round number must be positive.");
        if (definition.SchemaVersion != DeveloperSessionStepPayloadLimits.CurrentSchemaVersion)
            throw new DeveloperSessionStepIntegrityException("Unsupported Developer session step schema version.");
        ValidatePayload(
            definition.PromptPayload,
            definition.PromptHash,
            DeveloperSessionStepPayloadLimits.MaximumPromptCharacters,
            nameof(definition.PromptPayload));
    }

    private static void ValidateStepCompletion(DeveloperSessionStepCompletion completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        ValidateIdentity(completion.SessionId, completion.SessionGeneration);
        if (completion.RoundNo <= 0)
            throw new ArgumentOutOfRangeException(nameof(completion), "Round number must be positive.");
        if (completion.SchemaVersion != DeveloperSessionStepPayloadLimits.CurrentSchemaVersion)
            throw new DeveloperSessionStepIntegrityException("Unsupported Developer session step schema version.");
        ArgumentException.ThrowIfNullOrWhiteSpace(completion.ActionType);
        if (completion.ActionType.Length > DeveloperSessionStepPayloadLimits.MaximumActionTypeCharacters)
            throw new DeveloperSessionStepIntegrityException("Developer action type exceeds the durable limit.");
        DeveloperSessionStepPayloadLimits.ValidateWellFormedUtf16(
            completion.ActionType,
            nameof(completion.ActionType));
        ValidatePayload(
            completion.ActionPayload,
            completion.ActionHash,
            DeveloperSessionStepPayloadLimits.MaximumActionCharacters,
            nameof(completion.ActionPayload));
        ValidatePayload(
            completion.ObservationPayload,
            completion.ObservationHash,
            DeveloperSessionStepPayloadLimits.MaximumObservationCharacters,
            nameof(completion.ObservationPayload));
        if (completion.LlmCalls < 0 || completion.ReadFiles < 0 || completion.Searches < 0 ||
            completion.Writes < 0 || completion.Builds < 0 || completion.Tests < 0 ||
            completion.TeamMessages < 0 || completion.RepeatedActionCount < 0 ||
            completion.NoProgressCount < 0)
            throw new DeveloperSessionStepIntegrityException("Developer session step counters cannot be negative.");
    }

    private static void ValidateCompletionProgress(
        DeveloperSessionStepCompletion? previous,
        DeveloperSessionStepCompletion current)
    {
        var priorLlmCalls = previous?.LlmCalls ?? 0;
        if (current.LlmCalls != priorLlmCalls + 1 || current.LlmCalls != current.RoundNo)
            throw new DeveloperSessionStepIntegrityException(
                "Developer LLM-call cursor is not contiguous with the round sequence.");

        var priorCounters = new[]
        {
            previous?.ReadFiles ?? 0,
            previous?.Searches ?? 0,
            previous?.Writes ?? 0,
            previous?.Builds ?? 0,
            previous?.Tests ?? 0,
            previous?.TeamMessages ?? 0
        };
        var currentCounters = new[]
        {
            current.ReadFiles,
            current.Searches,
            current.Writes,
            current.Builds,
            current.Tests,
            current.TeamMessages
        };
        var expectedDeltaIndex = current.ActionCounted ? CounterIndex(current.ActionType) : -1;
        for (var index = 0; index < currentCounters.Length; index++)
        {
            var expected = priorCounters[index] + (index == expectedDeltaIndex ? 1 : 0);
            if (currentCounters[index] != expected)
                throw new DeveloperSessionStepIntegrityException(
                    "Developer budget counters do not match the accepted action.");
        }

        var expectedRepeated = previous is not null &&
            string.Equals(previous.ActionHash, current.ActionHash, StringComparison.Ordinal)
                ? previous.RepeatedActionCount + 1
                : 0;
        if (current.RepeatedActionCount != expectedRepeated)
            throw new DeveloperSessionStepIntegrityException(
                "Developer repeated-action cursor does not match the action hash sequence.");
        var previousNoProgress = previous?.NoProgressCount ?? 0;
        if (current.NoProgressCount != 0 && current.NoProgressCount != previousNoProgress + 1)
            throw new DeveloperSessionStepIntegrityException(
                "Developer no-progress cursor is not monotonic.");
        if (previous?.HasChanges == true && !current.HasChanges)
            throw new DeveloperSessionStepIntegrityException(
                "Developer HasChanges cursor cannot move backwards.");
    }

    private static int CounterIndex(string actionType) => actionType switch
    {
        nameof(CodingAgent.Domain.Models.ReadFileAction) or
            nameof(CodingAgent.Domain.Models.ReadFileRangeAction) => 0,
        nameof(CodingAgent.Domain.Models.SearchTextAction) or
            nameof(CodingAgent.Domain.Models.ListFilesAction) or
            nameof(CodingAgent.Domain.Models.FindSymbolAction) or
            nameof(CodingAgent.Domain.Models.FindReferencesAction) or
            nameof(CodingAgent.Domain.Models.InspectProjectAction) => 1,
        nameof(CodingAgent.Domain.Models.ApplyTextEditsAction) => 2,
        nameof(CodingAgent.Domain.Models.BuildAction) => 3,
        nameof(CodingAgent.Domain.Models.TestAction) => 4,
        nameof(CodingAgent.Domain.Models.ReadTeamMessagesAction) or
            nameof(CodingAgent.Domain.Models.SendTeamMessageAction) => 5,
        _ => throw new DeveloperSessionStepIntegrityException(
            "A counted Developer action does not map to a durable budget counter.")
    };

    private static void ValidatePayload(string payload, string expectedHash, int maximumCharacters, string name)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length > maximumCharacters)
            throw new DeveloperSessionStepIntegrityException(
                $"{name} exceeds the durable payload limit of {maximumCharacters} characters.");
        DeveloperSessionStepPayloadLimits.ValidateWellFormedUtf16(payload, name);
        ValidateHash(expectedHash, name + "Hash");
        var actualHash = DeveloperSessionStepPayloadLimits.ComputeSha256(payload);
        if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
            throw new DeveloperSessionStepIntegrityException($"{name} hash does not match its payload.");
    }

    private static void ValidateLease(AgentJournalExecutionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty || lease.RunId == Guid.Empty || lease.RunAttemptId == Guid.Empty)
            throw new ArgumentException("Developer session step lease identities cannot be empty.", nameof(lease));
        if (lease.AttemptNo <= 0 || lease.FencingToken <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(lease),
                "Developer session step lease attempt and fence must be positive.");
        _ = NormalizeLeaseOwner(lease.LeaseOwner);
    }

    private static void ValidateIdentity(Guid sessionId, Guid generation)
    {
        if (sessionId == Guid.Empty || generation == Guid.Empty)
            throw new ArgumentException("Developer session identity cannot be empty.");
    }

    private static string ValidateHash(string? value, string parameterName)
    {
        if (value is null || value.Length != 64 || value.Any(character => !char.IsAsciiHexDigit(character)) ||
            !string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal))
            throw new DeveloperSessionStepIntegrityException(
                $"{parameterName} must be a lowercase 64-character hexadecimal SHA-256 value.");
        return value;
    }

    private static string NormalizeLeaseOwner(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var normalized = owner.Trim();
        if (normalized.Length > LeaseOwnerMax)
            throw new ArgumentOutOfRangeException(nameof(owner), "Lease owner is too long.");
        return normalized;
    }

    private static DeveloperSessionStepConcurrencyException LeaseRejected(AgentJournalExecutionLease lease) =>
        new(
            $"The Developer session step lease for job {lease.JobId}, run attempt " +
            $"{lease.RunAttemptId}, owner '{lease.LeaseOwner}', and fencing token " +
            $"{lease.FencingToken} is not current, unexpired, attached to a Running run attempt, " +
            "and already acquired by the Developer checkpoint.");

    private sealed record StepJournalSummary(
        long StepCount,
        int MinimumRoundNo,
        int MaximumRoundNo,
        long PreparedCount,
        int? PreparedRoundNo,
        long InvalidStateCount,
        long GenerationMismatchCount,
        long SchemaMismatchCount)
    {
        public int GetNextRoundNo()
        {
            if (MaximumRoundNo == int.MaxValue)
                throw new DeveloperSessionStepIntegrityException(
                    "Developer session step journal exhausted the SQL Server round-number range.");
            return MaximumRoundNo + 1;
        }
    }

    // Serializable + HOLDLOCK provides the session range lock; FORCESEEK keeps that lock scoped to the
    // clustered (SessionId, RoundNo) key range instead of allowing an accidental whole-index scan.
    // MAXDOP 1 also keeps lock acquisition deterministic for this short, per-session aggregate.
    private const string StepJournalSummarySelect = """
        SELECT COUNT_BIG(*) AS StepCount,
               COALESCE(MIN(RoundNo), 0) AS MinimumRoundNo,
               COALESCE(MAX(RoundNo), 0) AS MaximumRoundNo,
               COALESCE(SUM(CONVERT(bigint, CASE WHEN State = @Prepared THEN 1 ELSE 0 END)), 0)
                   AS PreparedCount,
               MAX(CASE WHEN State = @Prepared THEN RoundNo END) AS PreparedRoundNo,
               COALESCE(SUM(CONVERT(bigint,
                   CASE WHEN State NOT IN (@Prepared, @Completed) THEN 1 ELSE 0 END)), 0)
                   AS InvalidStateCount,
               COALESCE(SUM(CONVERT(bigint,
                   CASE WHEN SessionGeneration <> @SessionGeneration THEN 1 ELSE 0 END)), 0)
                   AS GenerationMismatchCount,
               COALESCE(SUM(CONVERT(bigint,
                   CASE WHEN SchemaVersion <> @SchemaVersion THEN 1 ELSE 0 END)), 0)
                   AS SchemaMismatchCount
        FROM agent.AgentDeveloperSessionSteps
             WITH (UPDLOCK, HOLDLOCK, FORCESEEK, INDEX(PK_AgentDeveloperSessionSteps))
        WHERE SessionId = @SessionId
        OPTION (MAXDOP 1);
        """;

    private const string StepSelect = """
        SELECT SessionId, SessionGeneration, RoundNo, SchemaVersion, State,
               PromptPayload, PromptHash,
               ActionType, ActionPayload, ActionHash, ObservationPayload, ObservationHash,
               ActionCounted, LlmCalls, ReadFiles, Searches, Writes, Builds, Tests, TeamMessages,
               RepeatedActionCount, NoProgressCount, DiffInspected, HasChanges,
               LastLeaseOwner, LastFencingToken, CreatedAt, UpdatedAt, CompletedAt
        """;
}


