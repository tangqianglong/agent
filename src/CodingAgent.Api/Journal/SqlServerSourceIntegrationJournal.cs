using System.Data;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

/// <summary>
/// SQL Server-backed source-integration journal. Every mutation is serialized behind the current
/// AgentJobs lease and the Running AgentRunAttempts row before the source checkpoint is locked.
/// </summary>
public sealed class SqlServerSourceIntegrationJournal(string connectionString) : ISourceIntegrationJournal
{
    private const int LeaseOwnerMax = 200;
    private const int VersionMax = 64;
    private const int ReasonCodeMax = 128;
    private const int CommitShaMax = 64;
    private const int TargetReferenceNameMax = 1024;
    private readonly string _connectionString = !string.IsNullOrWhiteSpace(connectionString)
        ? connectionString
        : throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));

    public bool IsDurable => true;

    public Task<SourceIntegrationSnapshot> GetOrCreateAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ValidateDefinition(definition);
        ValidateLease(lease, definition);

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadAsync(connection, transaction, definition, cancellationToken);
            if (current is not null)
            {
                EnsureStableDefinition(current.Definition, definition);
                return ToSnapshot(await AcquireCoreAsync(
                    connection, transaction, lease, current, cancellationToken));
            }

            await InsertAsync(connection, transaction, lease, definition, cancellationToken);
            return ToSnapshot(await ReloadAsync(connection, transaction, definition, cancellationToken));
        }, cancellationToken);
    }

    public Task<SourceIntegrationSnapshot> AcquireAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ValidateDefinition(definition);
        ValidateLease(lease, definition);

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadAsync(connection, transaction, definition, cancellationToken)
                ?? throw NotFound(definition);
            EnsureStableDefinition(current.Definition, definition);
            return ToSnapshot(await AcquireCoreAsync(
                connection, transaction, lease, current, cancellationToken));
        }, cancellationToken);
    }

    public Task<SourceIntegrationSnapshot> TransitionAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationTransition transition,
        CancellationToken cancellationToken = default)
    {
        ValidateTransitionPayload(lease, transition);

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadAsync(connection, transaction, transition.Definition, cancellationToken)
                ?? throw NotFound(transition.Definition);
            EnsureStableDefinition(current.Definition, transition.Definition);
            EnsureCurrentLease(current, lease);

            if (current.State == transition.TargetState)
            {
                if (current.LastTransition == transition)
                    return ToSnapshot(current);

                throw new SourceIntegrationDeterminismException(
                    "Source integration transition retry changed its durable payload.");
            }

            if (IsTerminal(current.State) && transition.TargetState != SourceIntegrationState.ManualRecovery)
                throw InvalidTransition(current.State, transition.TargetState, "Terminal states cannot transition.");
            if (current.State != transition.ExpectedState)
            {
                throw InvalidTransition(
                    current.State,
                    transition.TargetState,
                    $"Expected state {transition.ExpectedState} does not match the durable state.");
            }
            if (!IsAllowedTransition(current.State, transition.TargetState, current.Definition))
                throw InvalidTransition(current.State, transition.TargetState, "The state-machine edge is not allowed.");

            await UpdateTransitionAsync(
                connection, transaction, current, lease, transition, cancellationToken);
            return ToSnapshot(await ReloadAsync(
                connection, transaction, transition.Definition, cancellationToken));
        }, cancellationToken);
    }

    public Task<SourceIntegrationSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        SourceIntegrationTransition transition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transition);
        if (transition.TargetState != SourceIntegrationState.ManualRecovery)
        {
            throw new ArgumentException(
                "Manual-recovery transition must target ManualRecovery.",
                nameof(transition));
        }

        return TransitionAsync(lease, transition, cancellationToken);
    }

    private static async Task ValidateLeaseAndAttemptAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken)
    {
        // Keep a single global lock order for every source-journal mutation: Job, RunAttempt,
        // then AgentSourceIntegrations. Separate statements prevent the optimizer from reversing
        // the first two lock acquisitions while the Serializable transaction keeps both locks held.
        await using (var job = connection.CreateCommand())
        {
            job.Transaction = transaction;
            job.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                SELECT 1
                FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobs))
                WHERE JobId = @JobId
                  AND LeaseOwner COLLATE Latin1_General_100_BIN2 = @LeaseOwner COLLATE Latin1_General_100_BIN2
                  AND FencingToken = @FencingToken
                  AND LeaseExpiresAt > @Now;
                """;
            AddLeaseParameters(job, lease);
            if (await job.ExecuteScalarAsync(cancellationToken) is null)
                throw LeaseRejected(lease);
        }

        await using var runAttempt = connection.CreateCommand();
        runAttempt.Transaction = transaction;
        runAttempt.CommandText = """
            SELECT 1
            FROM agent.AgentRunAttempts WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
            WHERE RunAttemptId = @RunAttemptId
              AND JobId = @JobId
              AND RunId = @RunId
              AND AttemptNo = @AttemptNo
              AND Status = @Running
              AND WorkerVersion COLLATE Latin1_General_100_BIN2 = @WorkerVersion COLLATE Latin1_General_100_BIN2
              AND OrchestratorVersion COLLATE Latin1_General_100_BIN2 = @OrchestratorVersion COLLATE Latin1_General_100_BIN2
              AND MaxLlmDispatches = @MaxLlmDispatches;
            """;
        AddLeaseParameters(runAttempt, lease);
        runAttempt.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt)
        {
            Value = (byte)RunAttemptStatus.Running
        });

        if (await runAttempt.ExecuteScalarAsync(cancellationToken) is null)
            throw LeaseRejected(lease);
    }

    private static async Task InsertAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        SourceIntegrationDefinition definition,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            INSERT agent.AgentSourceIntegrations
            (
                RunAttemptId, SourceId, JobId, RunId, AttemptNo, SourceGeneration,
                PreTreeHash, PostTreeHash, PatchSetHash, CommitRequested, BaseCommitSha, TargetReferenceName,
                State, Revision,
                LastLeaseOwner, LastFencingToken, LastWorkerVersion,
                LastOrchestratorVersion, LastMaxLlmDispatches,
                LastExpectedState, LastTargetState, LastTransitionLeaseOwner,
                LastTransitionFencingToken, LastTransitionWorkerVersion,
                LastTransitionOrchestratorVersion, LastTransitionMaxLlmDispatches,
                LastObservedTreeHash, LastValidationHash, LastCommitSha, LastReasonCode,
                PatchAppliedTreeHash, ValidationHash, CommitSha, RollbackTreeHash,
                CompletionTreeHash, ManualRecoveryReason, ManualRecoveryObservedTreeHash, CreatedAt, UpdatedAt
            )
            VALUES
            (
                @RunAttemptId, @SourceId, @JobId, @RunId, @AttemptNo, @SourceGeneration,
                @PreTreeHash, @PostTreeHash, @PatchSetHash, @CommitRequested, @BaseCommitSha, @TargetReferenceName,
                @Prepared, 1,
                @LeaseOwner, @FencingToken, @WorkerVersion,
                @OrchestratorVersion, @MaxLlmDispatches,
                NULL, NULL, NULL, NULL, NULL, NULL, NULL,
                NULL, NULL, NULL, NULL,
                NULL, NULL, NULL, NULL, NULL, NULL, NULL, @Now, @Now
            );
            """;
        AddDefinitionParameters(command, definition);
        AddLeaseParameters(command, lease);
        AddState(command, "@Prepared", SourceIntegrationState.Prepared);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new SourceIntegrationJournalException("The source integration checkpoint could not be created.");
    }

    private static async Task<PersistedSourceIntegration?> LoadAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        SourceIntegrationDefinition definition,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SourceIntegrationSelect + Environment.NewLine + """
            FROM agent.AgentSourceIntegrations WITH
                (UPDLOCK, HOLDLOCK, INDEX(PK_AgentSourceIntegrations))
            WHERE RunAttemptId = @RunAttemptId AND SourceId = @SourceId;
            """;
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.RunAttemptId
        });
        command.Parameters.Add(new SqlParameter("@SourceId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.SourceId
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var checkpoint = Read(reader);
        if (await reader.ReadAsync(cancellationToken))
        {
            throw new SourceIntegrationJournalException(
                "Multiple source integration checkpoints were found for one durable identity.");
        }
        return checkpoint;
    }

    private static async Task<PersistedSourceIntegration> ReloadAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        SourceIntegrationDefinition definition,
        CancellationToken cancellationToken) =>
        await LoadAsync(connection, transaction, definition, cancellationToken)
        ?? throw new SourceIntegrationJournalException(
            "The source integration checkpoint disappeared during a durable mutation.");

    private static async Task<PersistedSourceIntegration> AcquireCoreAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        PersistedSourceIntegration current,
        CancellationToken cancellationToken)
    {
        if (lease.FencingToken < current.LastLease.FencingToken)
            throw new SourceIntegrationConcurrencyException("Source integration rejected a stale fencing token.");
        if (lease.FencingToken == current.LastLease.FencingToken)
        {
            if (lease != current.LastLease)
            {
                throw new SourceIntegrationConcurrencyException(
                    "Source integration rejected same-fence lease owner, identity, or protocol drift.");
            }
            return current;
        }

        var nextRevision = AdvancePersistedRevision(current.Revision);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE agent.AgentSourceIntegrations
            SET LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken,
                LastWorkerVersion = @WorkerVersion,
                LastOrchestratorVersion = @OrchestratorVersion,
                LastMaxLlmDispatches = @MaxLlmDispatches,
                Revision = @NextRevision,
                UpdatedAt = SYSUTCDATETIME()
            WHERE RunAttemptId = @RunAttemptId
              AND SourceId = @SourceId
              AND Revision = @Revision
              AND LastFencingToken = @PreviousFencingToken;
            """;
        AddIdentityParameters(command, current.Definition);
        AddLeaseParameters(command, lease);
        command.Parameters.Add(new SqlParameter("@Revision", SqlDbType.BigInt) { Value = current.Revision });
        command.Parameters.Add(new SqlParameter("@NextRevision", SqlDbType.BigInt) { Value = nextRevision });
        command.Parameters.Add(new SqlParameter("@PreviousFencingToken", SqlDbType.BigInt)
        {
            Value = current.LastLease.FencingToken
        });
        await RequireSingleUpdateAsync(command, "acquire the source integration fence", cancellationToken);
        return await ReloadAsync(connection, transaction, current.Definition, cancellationToken);
    }

    private static async Task UpdateTransitionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        PersistedSourceIntegration current,
        AgentJournalExecutionLease lease,
        SourceIntegrationTransition transition,
        CancellationToken cancellationToken)
    {
        var nextRevision = AdvancePersistedRevision(current.Revision);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE agent.AgentSourceIntegrations
            SET State = @TargetState,
                Revision = @NextRevision,
                LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken,
                LastWorkerVersion = @WorkerVersion,
                LastOrchestratorVersion = @OrchestratorVersion,
                LastMaxLlmDispatches = @MaxLlmDispatches,
                LastExpectedState = @ExpectedState,
                LastTargetState = @TargetState,
                LastTransitionLeaseOwner = @LeaseOwner,
                LastTransitionFencingToken = @FencingToken,
                LastTransitionWorkerVersion = @WorkerVersion,
                LastTransitionOrchestratorVersion = @OrchestratorVersion,
                LastTransitionMaxLlmDispatches = @MaxLlmDispatches,
                LastObservedTreeHash = @ObservedTreeHash,
                LastValidationHash = @ValidationHash,
                LastCommitSha = @CommitSha,
                LastReasonCode = @ReasonCode,
                PatchAppliedTreeHash = CASE WHEN @TargetState = @PatchApplied
                    THEN @ObservedTreeHash ELSE PatchAppliedTreeHash END,
                ValidationHash = CASE WHEN @TargetState = @Validated
                    THEN @ValidationHash ELSE ValidationHash END,
                CommitSha = CASE WHEN @TargetState IN (@RefUpdatePending, @Committed)
                    THEN @CommitSha ELSE CommitSha END,
                RollbackTreeHash = CASE WHEN @TargetState = @RolledBack
                    THEN @ObservedTreeHash ELSE RollbackTreeHash END,
                CompletionTreeHash = CASE WHEN @TargetState = @Completed
                    THEN @ObservedTreeHash ELSE CompletionTreeHash END,
                ManualRecoveryReason = CASE WHEN @TargetState = @ManualRecovery
                    THEN @ReasonCode ELSE ManualRecoveryReason END,
                ManualRecoveryObservedTreeHash = CASE WHEN @TargetState = @ManualRecovery
                    THEN @ObservedTreeHash ELSE ManualRecoveryObservedTreeHash END,
                UpdatedAt = @Now
            WHERE RunAttemptId = @RunAttemptId
              AND SourceId = @SourceId
              AND Revision = @Revision
              AND State = @ExpectedState
              AND LastLeaseOwner COLLATE Latin1_General_100_BIN2 = @LeaseOwner COLLATE Latin1_General_100_BIN2
              AND LastFencingToken = @FencingToken
              AND LastWorkerVersion COLLATE Latin1_General_100_BIN2 = @WorkerVersion COLLATE Latin1_General_100_BIN2
              AND LastOrchestratorVersion COLLATE Latin1_General_100_BIN2 = @OrchestratorVersion COLLATE Latin1_General_100_BIN2
              AND LastMaxLlmDispatches = @MaxLlmDispatches;
            """;
        AddIdentityParameters(command, current.Definition);
        AddLeaseParameters(command, lease);
        AddState(command, "@ExpectedState", transition.ExpectedState);
        AddState(command, "@TargetState", transition.TargetState);
        AddState(command, "@PatchApplied", SourceIntegrationState.PatchApplied);
        AddState(command, "@Validated", SourceIntegrationState.Validated);
        AddState(command, "@RefUpdatePending", SourceIntegrationState.RefUpdatePending);
        AddState(command, "@Committed", SourceIntegrationState.Committed);
        AddState(command, "@RolledBack", SourceIntegrationState.RolledBack);
        AddState(command, "@Completed", SourceIntegrationState.Completed);
        AddState(command, "@ManualRecovery", SourceIntegrationState.ManualRecovery);
        command.Parameters.Add(new SqlParameter("@Revision", SqlDbType.BigInt) { Value = current.Revision });
        command.Parameters.Add(new SqlParameter("@NextRevision", SqlDbType.BigInt) { Value = nextRevision });
        AddNullable(command, "@ObservedTreeHash", SqlDbType.Char, 64, transition.ObservedTreeHash);
        AddNullable(command, "@ValidationHash", SqlDbType.Char, 64, transition.ValidationHash);
        AddNullable(command, "@CommitSha", SqlDbType.VarChar, CommitShaMax, transition.CommitSha);
        AddNullable(command, "@ReasonCode", SqlDbType.NVarChar, ReasonCodeMax, transition.ReasonCode);
        await RequireSingleUpdateAsync(command, "persist the source integration transition", cancellationToken);
    }

    private static long AdvancePersistedRevision(long revision)
    {
        if (revision == long.MaxValue)
        {
            throw new SourceIntegrationJournalException(
                "The persisted source integration revision capacity is exhausted.");
        }

        return checked(revision + 1);
    }

    private Task<T> ExecuteSerializableAsync<T>(
        Func<SqlConnection, SqlTransaction, Task<T>> action,
        CancellationToken cancellationToken) =>
        SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.SourceIntegrationJournal,
            async retryCancellationToken =>
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync(retryCancellationToken);
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    retryCancellationToken);
                try
                {
                    var result = await action(connection, transaction);
                    await transaction.CommitAsync(retryCancellationToken);
                    return result;
                }
                catch (SqlException exception) when (exception.Number is 2601 or 2627)
                {
                    await TryRollbackAsync(transaction);
                    throw new SourceIntegrationJournalException(
                        "SQL Server rejected a duplicate source integration identity.",
                        exception);
                }
                catch
                {
                    await TryRollbackAsync(transaction);
                    throw;
                }
            },
            cancellationToken);

    private static async Task TryRollbackAsync(SqlTransaction transaction)
    {
        try
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is InvalidOperationException or SqlException)
        {
            // Preserve the original persistence or concurrency exception.
        }
    }

    private static async Task RequireSingleUpdateAsync(
        SqlCommand command,
        string action,
        CancellationToken cancellationToken)
    {
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new SourceIntegrationConcurrencyException(
                $"SQL Server could not {action} because the fenced checkpoint changed concurrently.");
        }
    }

    private static PersistedSourceIntegration Read(SqlDataReader reader)
    {
        try
        {
            var definition = CreateDefinition(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                reader.GetInt32(4),
                reader.GetGuid(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetBoolean(36),
                GetNullableString(reader, 37),
                GetNullableString(reader, 38));
            ValidateDefinition(definition);

            var state = (SourceIntegrationState)reader.GetByte(9);
            if (!IsKnownState(state)) throw new ArgumentOutOfRangeException(nameof(state));
            var lastLease = new AgentJournalExecutionLease(
                definition.JobId,
                definition.RunId,
                definition.RunAttemptId,
                definition.AttemptNo,
                reader.GetString(11),
                reader.GetInt64(12),
                reader.GetString(13),
                reader.GetString(14),
                reader.GetInt32(15));
            ValidateLease(lastLease, definition);

            SourceIntegrationTransition? lastTransition = null;
            if (!reader.IsDBNull(17))
            {
                if (reader.IsDBNull(16) || reader.IsDBNull(18) || reader.IsDBNull(19) ||
                    reader.IsDBNull(20) || reader.IsDBNull(21) || reader.IsDBNull(22))
                {
                    throw new ArgumentException("Persisted source transition lease evidence is incomplete.");
                }

                var transitionLease = new AgentJournalExecutionLease(
                    definition.JobId,
                    definition.RunId,
                    definition.RunAttemptId,
                    definition.AttemptNo,
                    reader.GetString(18),
                    reader.GetInt64(19),
                    reader.GetString(20),
                    reader.GetString(21),
                    reader.GetInt32(22));
                lastTransition = new SourceIntegrationTransition
                {
                    Definition = definition,
                    Lease = transitionLease,
                    ExpectedState = (SourceIntegrationState)reader.GetByte(16),
                    TargetState = (SourceIntegrationState)reader.GetByte(17),
                    ObservedTreeHash = GetNullableString(reader, 23),
                    ValidationHash = GetNullableString(reader, 24),
                    CommitSha = GetNullableString(reader, 25),
                    ReasonCode = GetNullableString(reader, 26)
                };
                ValidateTransitionPayload(transitionLease, lastTransition);
            }
            else if (!reader.IsDBNull(16) || !reader.IsDBNull(18) || !reader.IsDBNull(19) ||
                     !reader.IsDBNull(20) || !reader.IsDBNull(21) || !reader.IsDBNull(22) ||
                     !reader.IsDBNull(23) || !reader.IsDBNull(24) || !reader.IsDBNull(25) ||
                     !reader.IsDBNull(26))
            {
                throw new ArgumentException("Persisted source transition evidence is partially populated.");
            }

            var persisted = new PersistedSourceIntegration(
                definition,
                state,
                reader.GetInt64(10),
                lastLease,
                lastTransition,
                GetNullableString(reader, 27),
                GetNullableString(reader, 28),
                GetNullableString(reader, 29),
                GetNullableString(reader, 30),
                GetNullableString(reader, 31),
                GetNullableString(reader, 32),
                GetNullableString(reader, 33),
                reader.GetDateTimeOffset(34),
                reader.GetDateTimeOffset(35));
            ValidatePersisted(persisted);
            return persisted;
        }
        catch (SourceIntegrationJournalException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidCastException)
        {
            throw new SourceIntegrationJournalException(
                "The persisted source integration checkpoint is invalid.",
                exception);
        }
    }

    private static void ValidatePersisted(PersistedSourceIntegration persisted)
    {
        if (persisted.Revision <= 0)
            throw new ArgumentOutOfRangeException(nameof(persisted.Revision));
        if (persisted.UpdatedAt < persisted.CreatedAt)
            throw new ArgumentException("Source integration timestamps are inconsistent.");
        if (persisted.LastTransition is null)
        {
            if (persisted.State != SourceIntegrationState.Prepared)
                throw new ArgumentException("A transitioned source checkpoint is missing its last transition.");
        }
        else if (persisted.LastTransition.TargetState != persisted.State)
            throw new ArgumentException("The last source transition does not match the durable state.");

        if (persisted.PatchAppliedTreeHash is not null)
        {
            ValidateHash(persisted.PatchAppliedTreeHash, nameof(persisted.PatchAppliedTreeHash));
            if (!string.Equals(
                    persisted.PatchAppliedTreeHash,
                    persisted.Definition.PostTreeHash,
                    StringComparison.Ordinal))
                throw new SourceIntegrationDeterminismException("Persisted patch tree evidence conflicts with the definition.");
        }
        if (persisted.ValidationHash is not null)
            ValidateHash(persisted.ValidationHash, nameof(persisted.ValidationHash));
        if (persisted.CommitSha is not null)
            ValidateCommitSha(persisted.CommitSha);
        if (persisted.RollbackTreeHash is not null)
        {
            ValidateHash(persisted.RollbackTreeHash, nameof(persisted.RollbackTreeHash));
            if (!string.Equals(
                    persisted.RollbackTreeHash,
                    persisted.Definition.PreTreeHash,
                    StringComparison.Ordinal))
                throw new SourceIntegrationDeterminismException("Persisted rollback tree evidence conflicts with the definition.");
        }
        if (persisted.CompletionTreeHash is not null)
        {
            ValidateHash(persisted.CompletionTreeHash, nameof(persisted.CompletionTreeHash));
            if (!string.Equals(
                    persisted.CompletionTreeHash,
                    persisted.Definition.PostTreeHash,
                    StringComparison.Ordinal))
            {
                throw new SourceIntegrationDeterminismException(
                    "Persisted completion tree evidence conflicts with the definition.");
            }
        }
        if (persisted.ManualRecoveryReason is not null)
            ValidateReasonCode(persisted.ManualRecoveryReason);
        if (persisted.ManualRecoveryObservedTreeHash is not null)
            ValidateHash(persisted.ManualRecoveryObservedTreeHash, nameof(persisted.ManualRecoveryObservedTreeHash));

        var (commitRequested, _) = GetCommitDefinition(persisted.Definition);
        if (persisted.State is SourceIntegrationState.Committing or
                SourceIntegrationState.CommitObjectCreating or
                SourceIntegrationState.RefUpdatePending or
                SourceIntegrationState.Committed &&
            !commitRequested)
        {
            throw new ArgumentException(
                "A non-commit source integration cannot enter a committing state.");
        }
        if (persisted.State is SourceIntegrationState.CommitObjectCreating or SourceIntegrationState.RefUpdatePending &&
            persisted.Definition.TargetReferenceName is null)
        {
            throw new ArgumentException("Atomic source integration state requires a frozen target reference.");
        }
        if (persisted.State == SourceIntegrationState.CommitObjectCreating && persisted.CommitSha is not null)
            throw new ArgumentException("Commit-object creation cannot already contain a candidate commit.");
        if (persisted.State is SourceIntegrationState.RefUpdatePending or SourceIntegrationState.Committed &&
            persisted.CommitSha is null)
        {
            throw new ArgumentException("Committed source integration evidence is incomplete.");
        }
        if (persisted.State == SourceIntegrationState.Completed)
        {
            if (commitRequested || persisted.PatchAppliedTreeHash is null ||
                persisted.ValidationHash is null || persisted.CommitSha is not null ||
                persisted.CompletionTreeHash != persisted.Definition.PostTreeHash ||
                persisted.LastTransition?.ObservedTreeHash != persisted.Definition.PostTreeHash)
            {
                throw new ArgumentException("Completed source integration evidence is incomplete or inconsistent.");
            }
        }
        if (persisted.State == SourceIntegrationState.RolledBack && persisted.RollbackTreeHash is null)
            throw new ArgumentException("Rolled-back source integration evidence is incomplete.");
        if (persisted.State == SourceIntegrationState.ManualRecovery && persisted.ManualRecoveryReason is null)
            throw new ArgumentException("Manual-recovery source integration evidence is incomplete.");
    }

    private static SourceIntegrationSnapshot ToSnapshot(PersistedSourceIntegration persisted) => new()
    {
        Definition = persisted.Definition,
        State = persisted.State,
        LastLease = persisted.LastLease,
        Revision = persisted.Revision,
        LastTransition = persisted.LastTransition,
        PatchAppliedTreeHash = persisted.PatchAppliedTreeHash,
        ValidationHash = persisted.ValidationHash,
        CommitSha = persisted.CommitSha,
        RollbackTreeHash = persisted.RollbackTreeHash,
        CompletionTreeHash = persisted.CompletionTreeHash,
        ManualRecoveryReason = persisted.ManualRecoveryReason,
        ManualRecoveryObservedTreeHash = persisted.ManualRecoveryObservedTreeHash,
        CreatedAt = persisted.CreatedAt,
        UpdatedAt = persisted.UpdatedAt
    };

    private static void EnsureCurrentLease(
        PersistedSourceIntegration current,
        AgentJournalExecutionLease lease)
    {
        if (current.LastLease != lease)
        {
            throw new SourceIntegrationConcurrencyException(
                "Source integration mutation rejected a stale, non-owner, or drifted lease. Acquire is required after takeover.");
        }
    }

    private static void ValidateTransitionPayload(
        AgentJournalExecutionLease lease,
        SourceIntegrationTransition transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ArgumentNullException.ThrowIfNull(transition.Definition);
        ArgumentNullException.ThrowIfNull(transition.Lease);
        ValidateDefinition(transition.Definition);
        ValidateLease(lease, transition.Definition);
        ValidateLease(transition.Lease, transition.Definition);

        if (lease != transition.Lease)
        {
            throw new SourceIntegrationConcurrencyException(
                "Transition payload lease does not exactly match the executing lease.");
        }
        if (!IsKnownState(transition.ExpectedState) || !IsKnownState(transition.TargetState))
            throw new ArgumentOutOfRangeException(nameof(transition), "Transition contains an unknown state value.");
        if (transition.ExpectedState == transition.TargetState)
            throw new ArgumentException("Transition must change state.", nameof(transition));

        ValidateTransitionEvidence(transition);
    }

    private static void ValidateTransitionEvidence(SourceIntegrationTransition transition)
    {
        switch (transition.TargetState)
        {
            case SourceIntegrationState.PatchApplied:
                RequireObservedTreeHash(transition, transition.Definition.PostTreeHash, "PatchApplied");
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.Validated:
                RequireObservedTreeHash(transition, transition.Definition.PostTreeHash, "Validated");
                ValidateHash(transition.ValidationHash, nameof(transition.ValidationHash));
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.RefUpdatePending:
                if (!transition.Definition.CommitRequested || transition.Definition.TargetReferenceName is null)
                {
                    throw new SourceIntegrationTransitionException(
                        "RefUpdatePending requires a commit request with a frozen target reference.");
                }
                EnsureNull(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash), transition.TargetState);
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                ValidateCommitSha(transition.CommitSha);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.Committed:
                if (!transition.Definition.CommitRequested)
                    throw new SourceIntegrationTransitionException("Committed is invalid when source commit was not requested.");
                RequireObservedTreeHash(transition, transition.Definition.PostTreeHash, "Committed");
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                ValidateCommitSha(transition.CommitSha);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.Completed:
                RequireObservedTreeHash(transition, transition.Definition.PostTreeHash, "Completed");
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.RolledBack:
                RequireObservedTreeHash(transition, transition.Definition.PreTreeHash, "RolledBack");
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.ManualRecovery:
                ValidateReasonCode(transition.ReasonCode);
                if (transition.ObservedTreeHash is not null)
                    ValidateHash(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash));
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                return;
            case SourceIntegrationState.Committing:
                if (!transition.Definition.CommitRequested)
                    throw new SourceIntegrationTransitionException("Committing is invalid when source commit was not requested.");
                EnsureNull(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash), transition.TargetState);
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            case SourceIntegrationState.CommitObjectCreating:
                if (!transition.Definition.CommitRequested || transition.Definition.TargetReferenceName is null)
                {
                    throw new SourceIntegrationTransitionException(
                        "CommitObjectCreating requires a commit request with a frozen target reference.");
                }
                EnsureNull(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash), transition.TargetState);
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
            default:
                EnsureNull(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash), transition.TargetState);
                EnsureNull(transition.ValidationHash, nameof(transition.ValidationHash), transition.TargetState);
                EnsureNull(transition.CommitSha, nameof(transition.CommitSha), transition.TargetState);
                EnsureNull(transition.ReasonCode, nameof(transition.ReasonCode), transition.TargetState);
                return;
        }
    }

    private static void RequireObservedTreeHash(
        SourceIntegrationTransition transition,
        string expectedHash,
        string phase)
    {
        ValidateHash(transition.ObservedTreeHash, nameof(transition.ObservedTreeHash));
        if (!string.Equals(transition.ObservedTreeHash, expectedHash, StringComparison.Ordinal))
        {
            throw new SourceIntegrationDeterminismException(
                $"{phase} observed tree hash does not match the immutable source integration definition.");
        }
    }

    private static void EnsureNull(string? value, string parameterName, SourceIntegrationState targetState)
    {
        if (value is not null)
        {
            throw new ArgumentException(
                $"{parameterName} is not valid for a transition to {targetState}.",
                parameterName);
        }
    }

    private static SourceIntegrationDefinition CreateDefinition(
        Guid runAttemptId,
        Guid sourceId,
        Guid jobId,
        Guid runId,
        int attemptNo,
        Guid sourceGeneration,
        string preTreeHash,
        string postTreeHash,
        string patchSetHash,
        bool commitRequested,
        string? baseCommitSha,
        string? targetReferenceName) => new()
        {
            RunAttemptId = runAttemptId,
            SourceId = sourceId,
            JobId = jobId,
            RunId = runId,
            AttemptNo = attemptNo,
            SourceGeneration = sourceGeneration,
            PreTreeHash = preTreeHash,
            PostTreeHash = postTreeHash,
            PatchSetHash = patchSetHash,
            CommitRequested = commitRequested,
            BaseCommitSha = baseCommitSha,
            TargetReferenceName = targetReferenceName
        };

    private static (bool CommitRequested, string? BaseCommitSha) GetCommitDefinition(
        SourceIntegrationDefinition definition) =>
        (definition.CommitRequested, definition.BaseCommitSha);

    private static void ValidateDefinition(SourceIntegrationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.JobId == Guid.Empty || definition.RunId == Guid.Empty ||
            definition.RunAttemptId == Guid.Empty || definition.SourceId == Guid.Empty ||
            definition.SourceGeneration == Guid.Empty)
        {
            throw new ArgumentException("Source integration identities cannot be empty.", nameof(definition));
        }
        if (definition.AttemptNo <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(definition),
                "Source integration attempt number must be positive.");
        }

        ValidateHash(definition.PreTreeHash, nameof(definition.PreTreeHash));
        ValidateHash(definition.PostTreeHash, nameof(definition.PostTreeHash));
        ValidateHash(definition.PatchSetHash, nameof(definition.PatchSetHash));

        var (commitRequested, baseCommitSha) = GetCommitDefinition(definition);
        if (commitRequested)
        {
            ValidateCommitSha(baseCommitSha, "BaseCommitSha");
            if (definition.TargetReferenceName is not null)
                ValidateTargetReferenceName(definition.TargetReferenceName);
        }
        else
        {
            if (baseCommitSha is not null)
                throw new ArgumentException("BaseCommitSha must be null when CommitRequested is false.", nameof(definition));
            if (definition.TargetReferenceName is not null)
            {
                throw new ArgumentException(
                    "TargetReferenceName must be null when CommitRequested is false.",
                    nameof(definition));
            }
        }
    }

    private static void EnsureStableDefinition(
        SourceIntegrationDefinition existing,
        SourceIntegrationDefinition proposed)
    {
        if (existing == proposed)
            return;

        // Rows created before target-reference fencing remain on the legacy publication path.
        // Accept a newer caller supplying the target, but keep the persisted null authoritative.
        if (existing.TargetReferenceName is null &&
            proposed.TargetReferenceName is not null &&
            existing == proposed with { TargetReferenceName = null })
        {
            return;
        }

        throw new SourceIntegrationDeterminismException(
            "Proposed source integration definition conflicts with the durable checkpoint.");
    }

    private static void ValidateLease(
        AgentJournalExecutionLease lease,
        SourceIntegrationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty || lease.RunId == Guid.Empty || lease.RunAttemptId == Guid.Empty)
            throw new ArgumentException("Execution lease identities cannot be empty.", nameof(lease));
        if (lease.AttemptNo <= 0 || lease.FencingToken <= 0 || lease.MaxLlmDispatches <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lease),
                "Execution lease attempt, fence, and dispatch budget must be positive.");
        }

        ValidateCanonicalText(lease.LeaseOwner, LeaseOwnerMax, nameof(lease.LeaseOwner));
        ValidateCanonicalText(lease.WorkerVersion, VersionMax, nameof(lease.WorkerVersion));
        ValidateCanonicalText(lease.OrchestratorVersion, VersionMax, nameof(lease.OrchestratorVersion));

        if (lease.JobId != definition.JobId || lease.RunId != definition.RunId ||
            lease.RunAttemptId != definition.RunAttemptId || lease.AttemptNo != definition.AttemptNo)
        {
            throw new SourceIntegrationConcurrencyException(
                "Execution lease identity does not match the source integration definition.");
        }
    }

    private static bool IsAllowedTransition(
        SourceIntegrationState current,
        SourceIntegrationState target,
        SourceIntegrationDefinition definition)
    {
        var (commitRequested, _) = GetCommitDefinition(definition);
        return current switch
        {
            SourceIntegrationState.Prepared => target == SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplying => target is
                SourceIntegrationState.PatchApplied or SourceIntegrationState.RollingBack,
            SourceIntegrationState.PatchApplied => target is
                SourceIntegrationState.Validating or SourceIntegrationState.RollingBack,
            SourceIntegrationState.Validating => target is
                SourceIntegrationState.Validated or SourceIntegrationState.RollingBack,
            SourceIntegrationState.Validated => target == SourceIntegrationState.RollingBack ||
                commitRequested && definition.TargetReferenceName is null &&
                    target == SourceIntegrationState.Committing ||
                commitRequested && definition.TargetReferenceName is not null &&
                    target == SourceIntegrationState.CommitObjectCreating ||
                !commitRequested && target == SourceIntegrationState.Completed,
            SourceIntegrationState.Committing => target == SourceIntegrationState.Committed,
            SourceIntegrationState.CommitObjectCreating => target == SourceIntegrationState.RefUpdatePending,
            SourceIntegrationState.RefUpdatePending => target == SourceIntegrationState.Committed,
            SourceIntegrationState.RollingBack => target == SourceIntegrationState.RolledBack,
            _ => false
        } || target == SourceIntegrationState.ManualRecovery && current != SourceIntegrationState.ManualRecovery;
    }

    private static bool IsKnownState(SourceIntegrationState state) =>
        Enum.IsDefined(state) || state == SourceIntegrationState.Completed;

    private static bool IsTerminal(SourceIntegrationState state) =>
        state is SourceIntegrationState.Committed or
            SourceIntegrationState.RolledBack or
            SourceIntegrationState.ManualRecovery ||
        state == SourceIntegrationState.Completed;

    private static string ValidateHash(string? hash, string parameterName)
    {
        if (hash is null || hash.Length != 64 || hash.Any(character => !Uri.IsHexDigit(character)) ||
            !string.Equals(hash, hash.ToLowerInvariant(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Hash must be a lowercase 64-character hexadecimal SHA-256 value.",
                parameterName);
        }

        return hash;
    }

    private static string ValidateCommitSha(string? commitSha, string parameterName = "commitSha")
    {
        if (commitSha is null || commitSha.Length is not (40 or 64) ||
            commitSha.Any(character => !Uri.IsHexDigit(character)) ||
            !string.Equals(commitSha, commitSha.ToLowerInvariant(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Commit SHA must be a lowercase 40- or 64-character hexadecimal Git object ID.",
                parameterName);
        }

        return commitSha;
    }

    private static string ValidateTargetReferenceName(string referenceName)
    {
        if (string.Equals(referenceName, "HEAD", StringComparison.Ordinal))
            return referenceName;
        if (string.IsNullOrWhiteSpace(referenceName) ||
            !referenceName.StartsWith("refs/heads/", StringComparison.Ordinal) ||
            referenceName.Length > TargetReferenceNameMax ||
            referenceName.Contains("..", StringComparison.Ordinal) ||
            referenceName.Contains("@{", StringComparison.Ordinal) ||
            referenceName.EndsWith(".", StringComparison.Ordinal) ||
            referenceName.EndsWith("/", StringComparison.Ordinal) ||
            referenceName.Any(character =>
                char.IsControl(character) || char.IsWhiteSpace(character) ||
                character is '~' or '^' or ':' or '?' or '*' or '[' or '\\') ||
            !referenceName.Split('/').All(segment =>
                segment.Length > 0 &&
                !segment.StartsWith(".", StringComparison.Ordinal) &&
                !segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                "Target reference must be HEAD or a canonical refs/heads/* name.",
                nameof(referenceName));
        }

        return referenceName;
    }

    private static string ValidateReasonCode(string? reasonCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        ValidateCanonicalText(reasonCode, ReasonCodeMax, nameof(reasonCode));
        return reasonCode;
    }

    private static string ValidateCanonicalText(string value, int maximumLength, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Value must not contain surrounding whitespace.", parameterName);
        if (value.Length > maximumLength)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value.Length,
                $"Value cannot exceed {maximumLength} characters.");
        }
        if (value.Contains('\0'))
            throw new ArgumentException("Value cannot contain a null character.", parameterName);
        return value;
    }

    private static void AddDefinitionParameters(SqlCommand command, SourceIntegrationDefinition definition)
    {
        AddIdentityParameters(command, definition);
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = definition.JobId });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = definition.RunId });
        command.Parameters.Add(new SqlParameter("@AttemptNo", SqlDbType.Int) { Value = definition.AttemptNo });
        command.Parameters.Add(new SqlParameter("@SourceGeneration", SqlDbType.UniqueIdentifier)
        {
            Value = definition.SourceGeneration
        });
        command.Parameters.Add(new SqlParameter("@PreTreeHash", SqlDbType.Char, 64) { Value = definition.PreTreeHash });
        command.Parameters.Add(new SqlParameter("@PostTreeHash", SqlDbType.Char, 64) { Value = definition.PostTreeHash });
        command.Parameters.Add(new SqlParameter("@PatchSetHash", SqlDbType.Char, 64) { Value = definition.PatchSetHash });
        var (commitRequested, baseCommitSha) = GetCommitDefinition(definition);
        command.Parameters.Add(new SqlParameter("@CommitRequested", SqlDbType.Bit) { Value = commitRequested });
        AddNullable(command, "@BaseCommitSha", SqlDbType.VarChar, CommitShaMax, baseCommitSha);
        AddNullable(
            command,
            "@TargetReferenceName",
            SqlDbType.NVarChar,
            TargetReferenceNameMax,
            definition.TargetReferenceName);
    }

    private static void AddIdentityParameters(SqlCommand command, SourceIntegrationDefinition definition)
    {
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.RunAttemptId
        });
        command.Parameters.Add(new SqlParameter("@SourceId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.SourceId
        });
    }

    private static void AddLeaseParameters(SqlCommand command, AgentJournalExecutionLease lease)
    {
        if (!command.Parameters.Contains("@JobId"))
            command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
        if (!command.Parameters.Contains("@RunId"))
            command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = lease.RunId });
        if (!command.Parameters.Contains("@RunAttemptId"))
        {
            command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
            {
                Value = lease.RunAttemptId
            });
        }
        if (!command.Parameters.Contains("@AttemptNo"))
            command.Parameters.Add(new SqlParameter("@AttemptNo", SqlDbType.Int) { Value = lease.AttemptNo });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, LeaseOwnerMax)
        {
            Value = lease.LeaseOwner
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });
        command.Parameters.Add(new SqlParameter("@WorkerVersion", SqlDbType.NVarChar, VersionMax)
        {
            Value = lease.WorkerVersion
        });
        command.Parameters.Add(new SqlParameter("@OrchestratorVersion", SqlDbType.NVarChar, VersionMax)
        {
            Value = lease.OrchestratorVersion
        });
        command.Parameters.Add(new SqlParameter("@MaxLlmDispatches", SqlDbType.Int)
        {
            Value = lease.MaxLlmDispatches
        });
    }

    private static void AddNullable(
        SqlCommand command,
        string name,
        SqlDbType type,
        int size,
        string? value) =>
        command.Parameters.Add(new SqlParameter(name, type, size) { Value = value ?? (object)DBNull.Value });

    private static void AddState(SqlCommand command, string name, SourceIntegrationState state) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.TinyInt) { Value = (byte)state });

    private static string? GetNullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static SourceIntegrationJournalException NotFound(SourceIntegrationDefinition definition) =>
        new(
            $"Source integration checkpoint for run attempt {definition.RunAttemptId:N} " +
            $"and source {definition.SourceId:N} was not found.");

    private static SourceIntegrationConcurrencyException LeaseRejected(AgentJournalExecutionLease lease) =>
        new(
            $"The source integration lease for job {lease.JobId}, run attempt {lease.RunAttemptId}, " +
            $"owner '{lease.LeaseOwner}', fencing token {lease.FencingToken}, worker '{lease.WorkerVersion}', " +
            $"orchestrator '{lease.OrchestratorVersion}', and LLM budget {lease.MaxLlmDispatches} is not current, " +
            "unexpired, protocol-identical, or attached to a Running run attempt.");

    private static SourceIntegrationTransitionException InvalidTransition(
        SourceIntegrationState current,
        SourceIntegrationState target,
        string detail) =>
        new($"Source integration cannot transition from {current} to {target}. {detail}");

    private const string SourceIntegrationSelect = """
        SELECT RunAttemptId, SourceId, JobId, RunId, AttemptNo, SourceGeneration,
               PreTreeHash, PostTreeHash, PatchSetHash, State, Revision,
               LastLeaseOwner, LastFencingToken, LastWorkerVersion,
               LastOrchestratorVersion, LastMaxLlmDispatches,
               LastExpectedState, LastTargetState, LastTransitionLeaseOwner,
               LastTransitionFencingToken, LastTransitionWorkerVersion,
               LastTransitionOrchestratorVersion, LastTransitionMaxLlmDispatches,
               LastObservedTreeHash, LastValidationHash, LastCommitSha, LastReasonCode,
               PatchAppliedTreeHash, ValidationHash, CommitSha, RollbackTreeHash,
               CompletionTreeHash, ManualRecoveryReason, ManualRecoveryObservedTreeHash, CreatedAt, UpdatedAt,
               CommitRequested, BaseCommitSha, TargetReferenceName
        """;

    private sealed record PersistedSourceIntegration(
        SourceIntegrationDefinition Definition,
        SourceIntegrationState State,
        long Revision,
        AgentJournalExecutionLease LastLease,
        SourceIntegrationTransition? LastTransition,
        string? PatchAppliedTreeHash,
        string? ValidationHash,
        string? CommitSha,
        string? RollbackTreeHash,
        string? CompletionTreeHash,
        string? ManualRecoveryReason,
        string? ManualRecoveryObservedTreeHash,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);
}

