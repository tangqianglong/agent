using System.Data;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

/// <summary>
/// SQL-backed logical Developer-session checkpoint. It persists only stable identities and hashes;
/// every worker still materializes an isolated random physical session directory.
/// </summary>
public sealed class SqlServerDeveloperSessionCheckpointStore(string connectionString)
    : IDeveloperSessionCheckpointStore, IDeveloperSessionRunFinalizationStore
{
    private const int LeaseOwnerMax = 200;
    private const int ReasonMax = 128;
    private const string ManualRecoveryFailureClass = "developer-session-checkpoint";
    private readonly string _connectionString = !string.IsNullOrWhiteSpace(connectionString)
        ? connectionString
        : throw new ArgumentException(
            "A SQL Server connection string is required.",
            nameof(connectionString));

    public bool IsDurabilityEnabled => true;

    public async Task<RunAttemptDeveloperSessionConvergence> ConvergeRunAttemptDeveloperSessionsAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default)
    {
        ValidateFinalizationLease(lease);
        if (runAttemptId == Guid.Empty)
            throw new ArgumentException("RunAttemptId must not be empty.", nameof(runAttemptId));

        try
        {
            return await ExecuteSerializableAsync(async (connection, transaction) =>
            {
                var runAttempt = await LoadFinalizingRunAttemptAsync(
                    connection,
                    transaction,
                    lease,
                    runAttemptId,
                    cancellationToken);
                var checkpoints = await LoadRunAttemptCheckpointsAsync(
                    connection,
                    transaction,
                    runAttemptId,
                    cancellationToken);
                var evidence = new List<CheckpointEvidence>(checkpoints.Count);
                foreach (var checkpoint in checkpoints)
                {
                    var steps = await LoadStepEvidenceAsync(
                        connection,
                        transaction,
                        checkpoint.Definition.SessionId,
                        cancellationToken);
                    var completionArtifact = await LoadCompletionArtifactAsync(
                        connection,
                        transaction,
                        checkpoint.Definition.SessionId,
                        cancellationToken);
                    ValidateCheckpointEvidence(checkpoint, steps, completionArtifact);
                    evidence.Add(new CheckpointEvidence(checkpoint, steps, completionArtifact));
                }

                if (runAttempt.Status != RunAttemptStatus.Running)
                {
                    EnsureTerminalFinalizationTarget(runAttempt, runAttemptId);
                    EnsureTerminalRunAttemptDeveloperSessionInvariant(
                        runAttempt.Status,
                        evidence,
                        runAttemptId);
                    return BuildExistingConvergence(checkpoints);
                }
                if (runAttempt.FinalizationTargetStatus is null)
                {
                    throw new ActionJournalTransitionException(
                        $"Run attempt {runAttemptId} must freeze a finalization target before Developer sessions can converge.");
                }

                var executionLease = new AgentJournalExecutionLease(
                    lease.JobId,
                    runAttempt.RunId,
                    runAttemptId,
                    runAttempt.AttemptNo,
                    lease.LeaseOwner,
                    lease.FencingToken,
                    lease.WorkerVersion,
                    lease.OrchestratorVersion,
                    MaxLlmDispatches: 1);
                var preparedAborted = 0;
                var materializedManualRecovery = 0;
                var existingFinalizationAbort = 0;
                var existingManualRecovery = 0;

                foreach (var checkpoint in checkpoints)
                {
                    var acquired = await AcquireCoreAsync(
                        connection,
                        transaction,
                        executionLease,
                        checkpoint,
                        cancellationToken);
                    switch (acquired.State)
                    {
                        case DeveloperSessionCheckpointState.Prepared:
                            await UpdateStateAsync(
                                connection,
                                transaction,
                                executionLease,
                                acquired,
                                DeveloperSessionCheckpointState.Aborted,
                                DeveloperSessionRunFinalizationProtocol.PreparedTerminationCode,
                                cancellationToken);
                            preparedAborted++;
                            break;
                        case DeveloperSessionCheckpointState.Materialized:
                            await UpdateStateAsync(
                                connection,
                                transaction,
                                executionLease,
                                acquired,
                                DeveloperSessionCheckpointState.ManualRecovery,
                                DeveloperSessionRunFinalizationProtocol.MaterializedManualRecoveryCode,
                                cancellationToken);
                            materializedManualRecovery++;
                            break;
                        case DeveloperSessionCheckpointState.Aborted
                            when string.Equals(
                                acquired.TerminationReason,
                                DeveloperSessionRunFinalizationProtocol.PreparedTerminationCode,
                                StringComparison.Ordinal):
                            existingFinalizationAbort++;
                            break;
                        case DeveloperSessionCheckpointState.ManualRecovery:
                            existingManualRecovery++;
                            break;
                    }
                }

                return new RunAttemptDeveloperSessionConvergence(
                    preparedAborted,
                    materializedManualRecovery,
                    existingFinalizationAbort,
                    existingManualRecovery);
            }, cancellationToken);
        }
        catch (DeveloperSessionCheckpointConcurrencyException exception)
        {
            throw FinalizationLeaseRejected(lease, runAttemptId, exception.Message);
        }
    }


    public Task<DeveloperSessionCheckpointSnapshot?> GetExistingAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateSessionIdentity(sessionId, sessionGeneration);
        return ExecuteSerializableAsync<DeveloperSessionCheckpointSnapshot?>(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadBySessionAsync(
                connection,
                transaction,
                sessionId,
                cancellationToken);
            if (current is null) return null;
            if (current.Definition.SessionGeneration != sessionGeneration)
                throw new DeveloperSessionCheckpointException(
                    "Developer session generation conflicts with the durable checkpoint.");
            EnsureLeaseIdentity(lease, current.Definition);
            current = await AcquireCoreAsync(
                connection,
                transaction,
                lease,
                current,
                cancellationToken);
            return await ToSnapshotAsync(connection, transaction, current, cancellationToken);
        }, cancellationToken);
    }

    public Task<DeveloperSessionCheckpointSnapshot> GetOrCreateAsync(
        AgentJournalExecutionLease lease,
        DeveloperSessionCheckpointDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateDefinition(definition);
        EnsureLeaseIdentity(lease, definition);
        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadBySessionAsync(
                connection,
                transaction,
                definition.SessionId,
                cancellationToken);
            if (current is not null)
            {
                EnsureStableDefinition(current.Definition, definition);
                if (!IsTerminal(current.State) &&
                    !string.Equals(
                        current.Definition.ParentBaselineFingerprint,
                        definition.ParentBaselineFingerprint,
                        StringComparison.Ordinal))
                    throw new DeveloperSessionBaselineDriftException(
                        current.Definition.ParentBaselineFingerprint,
                        definition.ParentBaselineFingerprint);
                current = await AcquireCoreAsync(
                    connection,
                    transaction,
                    lease,
                    current,
                    cancellationToken);
                return await ToSnapshotAsync(connection, transaction, current, cancellationToken);
            }

            if (await LoadByNodeAsync(
                    connection,
                    transaction,
                    definition.RunAttemptId,
                    definition.NodeKeyHash,
                    cancellationToken) is not null)
                throw new DeveloperSessionCheckpointException(
                    "The proposed Developer node is already assigned to another logical session identity.");

            await InsertAsync(connection, transaction, lease, definition, cancellationToken);
            current = await ReloadAsync(
                connection,
                transaction,
                definition.SessionId,
                cancellationToken);
            EnsureStableDefinition(current.Definition, definition);
            return await ToSnapshotAsync(connection, transaction, current, cancellationToken);
        }, cancellationToken);
    }

    public Task<DeveloperSessionCheckpointSnapshot> MarkMaterializedAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        CancellationToken cancellationToken = default) =>
        MutateAsync(
            lease,
            sessionId,
            sessionGeneration,
            DeveloperSessionCheckpointState.Materialized,
            null,
            cancellationToken);

    public Task<DeveloperSessionCheckpointSnapshot> MarkCompletedAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        DeveloperSessionCompletionArtifact artifact,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateSessionIdentity(sessionId, sessionGeneration);
        DeveloperSessionCompletionArtifactProtocol.Validate(artifact);
        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadBySessionAsync(
                    connection,
                    transaction,
                    sessionId,
                    cancellationToken)
                ?? throw new DeveloperSessionCheckpointException(
                    $"Developer session checkpoint {sessionId:D} was not found.");
            if (current.Definition.SessionGeneration != sessionGeneration)
                throw new DeveloperSessionCheckpointException(
                    "Developer session generation conflicts with the durable checkpoint.");
            EnsureLeaseIdentity(lease, current.Definition);
            current = await AcquireCoreAsync(
                connection,
                transaction,
                lease,
                current,
                cancellationToken);

            var persistedArtifact = await LoadCompletionArtifactAsync(
                connection,
                transaction,
                sessionId,
                cancellationToken);
            if (current.State == DeveloperSessionCheckpointState.Completed)
            {
                EnsureSameArtifact(persistedArtifact, artifact);
                return ToSnapshot(current, persistedArtifact!.Artifact);
            }
            if (current.State != DeveloperSessionCheckpointState.Materialized)
                throw InvalidTransition(current.State, DeveloperSessionCheckpointState.Completed);
            if (persistedArtifact is not null)
                throw new DeveloperSessionCompletionArtifactIntegrityException(
                    "A non-completed Developer session already contains a completion artifact.");

            await InsertCompletionArtifactAsync(
                connection,
                transaction,
                lease,
                current,
                artifact,
                cancellationToken);
            await UpdateStateAsync(
                connection,
                transaction,
                lease,
                current,
                DeveloperSessionCheckpointState.Completed,
                null,
                cancellationToken);
            var completed = await ReloadAsync(connection, transaction, sessionId, cancellationToken);
            return ToSnapshot(completed, artifact);
        }, cancellationToken);
    }

    public Task<DeveloperSessionCheckpointSnapshot> MarkAbortedAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        string reasonCode,
        CancellationToken cancellationToken = default) =>
        MutateAsync(
            lease,
            sessionId,
            sessionGeneration,
            DeveloperSessionCheckpointState.Aborted,
            ValidateReason(reasonCode),
            cancellationToken);

    public Task<DeveloperSessionCheckpointSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        string reasonCode,
        CancellationToken cancellationToken = default) =>
        MutateAsync(
            lease,
            sessionId,
            sessionGeneration,
            DeveloperSessionCheckpointState.ManualRecovery,
            ValidateReason(reasonCode),
            cancellationToken);

    private Task<DeveloperSessionCheckpointSnapshot> MutateAsync(
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration,
        DeveloperSessionCheckpointState requestedState,
        string? reasonCode,
        CancellationToken cancellationToken)
    {
        ValidateLease(lease);
        ValidateSessionIdentity(sessionId, sessionGeneration);
        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadBySessionAsync(
                    connection,
                    transaction,
                    sessionId,
                    cancellationToken)
                ?? throw new DeveloperSessionCheckpointException(
                    $"Developer session checkpoint {sessionId:D} was not found.");
            if (current.Definition.SessionGeneration != sessionGeneration)
                throw new DeveloperSessionCheckpointException(
                    "Developer session generation conflicts with the durable checkpoint.");
            EnsureLeaseIdentity(lease, current.Definition);
            current = await AcquireCoreAsync(
                connection,
                transaction,
                lease,
                current,
                cancellationToken);

            var targetState = ResolveTransition(current.State, requestedState);
            var targetReason = targetState switch
            {
                DeveloperSessionCheckpointState.ManualRecovery =>
                    current.ManualRecoveryReason ?? reasonCode ?? throw new DeveloperSessionCheckpointException(
                        "Manual recovery requires a reason code."),
                DeveloperSessionCheckpointState.Aborted =>
                    current.TerminationReason ?? reasonCode ?? throw new DeveloperSessionCheckpointException(
                        "Developer session abort requires a reason code."),
                _ => null
            };
            if (targetState == current.State &&
                string.Equals(
                    targetReason,
                    targetState == DeveloperSessionCheckpointState.Aborted
                        ? current.TerminationReason
                        : current.ManualRecoveryReason,
                    StringComparison.Ordinal))
                return await ToSnapshotAsync(connection, transaction, current, cancellationToken);

            await UpdateStateAsync(
                connection,
                transaction,
                lease,
                current,
                targetState,
                targetReason,
                cancellationToken);
            return await ToSnapshotAsync(
                connection,
                transaction,
                await ReloadAsync(connection, transaction, sessionId, cancellationToken),
                cancellationToken);
        }, cancellationToken);
    }

    private static async Task<FinalizingDeveloperSessionRunAttempt> LoadFinalizingRunAttemptAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ActionJournalLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT r.RunId, r.AttemptNo, r.Status, r.FinalizationTargetStatus,
                   CONVERT(bit, CASE WHEN j.LeaseOwner = @LeaseOwner
                                          AND j.FencingToken = @FencingToken
                                          AND j.LeaseExpiresAt > @Now THEN 1 ELSE 0 END)
            FROM agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobs))
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.JobId = j.JobId
            WHERE j.JobId = @JobId
              AND r.RunAttemptId = @RunAttemptId;
            """;
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
        {
            Value = lease.JobId
        });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = runAttemptId
        });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, LeaseOwnerMax)
        {
            Value = lease.LeaseOwner.Trim()
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt)
        {
            Value = lease.FencingToken
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new ActionJournalIntegrityException(
                $"Run attempt {runAttemptId} does not belong to job {lease.JobId} while converging Developer sessions.");
        }

        var result = new FinalizingDeveloperSessionRunAttempt(
            reader.GetGuid(0),
            reader.GetInt32(1),
            (RunAttemptStatus)reader.GetByte(2),
            reader.IsDBNull(3) ? null : (RunAttemptStatus)reader.GetByte(3));
        if (!reader.GetBoolean(4))
            throw FinalizationLeaseRejected(lease, runAttemptId);
        return result;
    }

    private static async Task<IReadOnlyList<PersistedCheckpoint>> LoadRunAttemptCheckpointsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid runAttemptId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            {CheckpointSelect}
            FROM agent.AgentDeveloperSessionCheckpoints
                 WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentDeveloperSessionCheckpoints_Node))
            WHERE RunAttemptId = @RunAttemptId
            ORDER BY NodeKeyHash;
            """;
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = runAttemptId
        });
        var checkpoints = new List<PersistedCheckpoint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            checkpoints.Add(ReadCheckpoint(reader));
        return checkpoints;
    }

    private static async Task<DeveloperSessionStepEvidence> LoadStepEvidenceAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT_BIG(*),
                   COALESCE(SUM(CASE WHEN State = @Prepared THEN CONVERT(bigint, 1) ELSE CONVERT(bigint, 0) END), 0)
            FROM agent.AgentDeveloperSessionSteps
                 WITH (UPDLOCK, HOLDLOCK, FORCESEEK, INDEX(PK_AgentDeveloperSessionSteps))
            WHERE SessionId = @SessionId;
            """;
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier)
        {
            Value = sessionId
        });
        command.Parameters.Add(new SqlParameter("@Prepared", SqlDbType.TinyInt)
        {
            Value = (byte)DeveloperSessionStepState.Prepared
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new ActionJournalIntegrityException(
                $"Could not inspect Developer-session steps for session {sessionId}.");
        }
        return new DeveloperSessionStepEvidence(reader.GetInt64(0), reader.GetInt64(1));
    }

    private static void ValidateCheckpointEvidence(
        PersistedCheckpoint checkpoint,
        DeveloperSessionStepEvidence steps,
        PersistedCompletionArtifact? completionArtifact)
    {
        var sessionId = checkpoint.Definition.SessionId;
        if (checkpoint.State == DeveloperSessionCheckpointState.Completed)
        {
            if (completionArtifact is null)
            {
                throw new ActionJournalIntegrityException(
                    $"Completed Developer session {sessionId} is missing its immutable completion artifact.");
            }
            if (completionArtifact.SessionGeneration != checkpoint.Definition.SessionGeneration)
            {
                throw new ActionJournalIntegrityException(
                    $"Developer session {sessionId} completion artifact generation does not match its checkpoint.");
            }
            if (steps.PreparedCount > 0)
            {
                throw new ActionJournalIntegrityException(
                    $"Completed Developer session {sessionId} contains {steps.PreparedCount} unfinished step(s).");
            }
        }
        else if (completionArtifact is not null)
        {
            throw new ActionJournalIntegrityException(
                $"Non-completed Developer session {sessionId} contains an immutable completion artifact.");
        }

        if (checkpoint.State == DeveloperSessionCheckpointState.Prepared && steps.TotalCount > 0)
        {
            throw new ActionJournalIntegrityException(
                $"Prepared Developer session {sessionId} contains {steps.TotalCount} step row(s) before materialization.");
        }
    }

    private static void EnsureTerminalFinalizationTarget(
        FinalizingDeveloperSessionRunAttempt runAttempt,
        Guid runAttemptId)
    {
        if (runAttempt.FinalizationTargetStatus != runAttempt.Status)
        {
            throw new ActionJournalIntegrityException(
                $"Terminal run attempt {runAttemptId} has finalization target " +
                $"{runAttempt.FinalizationTargetStatus?.ToString() ?? "<null>"}, which does not match its status {runAttempt.Status}.");
        }
    }

    private static void EnsureTerminalRunAttemptDeveloperSessionInvariant(
        RunAttemptStatus targetStatus,
        IReadOnlyList<CheckpointEvidence> evidence,
        Guid runAttemptId)
    {
        var activeCount = evidence.Count(item =>
            item.Checkpoint.State is DeveloperSessionCheckpointState.Prepared or
                DeveloperSessionCheckpointState.Materialized);
        if (activeCount > 0)
        {
            throw new ActionJournalIntegrityException(
                $"Terminal run attempt {runAttemptId} contains {activeCount} active Developer session checkpoint(s).");
        }

        var manualRecoveryCount = evidence.Count(item =>
            item.Checkpoint.State == DeveloperSessionCheckpointState.ManualRecovery);
        if (targetStatus != RunAttemptStatus.ManualRecovery && manualRecoveryCount > 0)
        {
            throw new ActionJournalIntegrityException(
                $"Run attempt {runAttemptId} is terminal as {targetStatus} while " +
                $"{manualRecoveryCount} Developer session checkpoint(s) require manual recovery.");
        }

        var abandonedPreparedCount = evidence.Count(item =>
            item.Checkpoint.State == DeveloperSessionCheckpointState.Aborted &&
            string.Equals(
                item.Checkpoint.TerminationReason,
                DeveloperSessionRunFinalizationProtocol.PreparedTerminationCode,
                StringComparison.Ordinal));
        if (targetStatus == RunAttemptStatus.Succeeded && abandonedPreparedCount > 0)
        {
            throw new ActionJournalIntegrityException(
                $"Run attempt {runAttemptId} is terminal as Succeeded after " +
                $"{abandonedPreparedCount} prepared Developer session checkpoint(s) were abandoned during finalization.");
        }
    }

    private static RunAttemptDeveloperSessionConvergence BuildExistingConvergence(
        IReadOnlyList<PersistedCheckpoint> checkpoints) =>
        new(
            PreparedAbortedCount: 0,
            MaterializedManualRecoveryCount: 0,
            ExistingFinalizationAbortCount: checkpoints.Count(checkpoint =>
                checkpoint.State == DeveloperSessionCheckpointState.Aborted &&
                string.Equals(
                    checkpoint.TerminationReason,
                    DeveloperSessionRunFinalizationProtocol.PreparedTerminationCode,
                    StringComparison.Ordinal)),
            ExistingManualRecoveryCount: checkpoints.Count(checkpoint =>
                checkpoint.State == DeveloperSessionCheckpointState.ManualRecovery));

    private static void ValidateFinalizationLease(ActionJournalLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty)
            throw new ArgumentException("JobId must not be empty.", nameof(lease));
        if (string.IsNullOrWhiteSpace(lease.LeaseOwner) || lease.LeaseOwner.Trim().Length > LeaseOwnerMax)
            throw new ArgumentException("LeaseOwner is required and must fit the durable lease contract.", nameof(lease));
        if (lease.FencingToken <= 0)
            throw new ArgumentOutOfRangeException(nameof(lease), "FencingToken must be positive.");
        if (string.IsNullOrWhiteSpace(lease.WorkerVersion) || string.IsNullOrWhiteSpace(lease.OrchestratorVersion))
            throw new ArgumentException("Worker and orchestrator protocol versions are required.", nameof(lease));
    }

    private static ActionJournalLeaseRejectedException FinalizationLeaseRejected(
        ActionJournalLease lease,
        Guid runAttemptId,
        string? detail = null) =>
        new(
            $"The Developer-session finalization lease for job {lease.JobId}, run attempt {runAttemptId}, " +
            $"owner '{lease.LeaseOwner}', and fencing token {lease.FencingToken} is not current and unexpired." +
            (string.IsNullOrWhiteSpace(detail) ? string.Empty : $" {detail}"));

    private static DeveloperSessionCheckpointState ResolveTransition(
        DeveloperSessionCheckpointState current,
        DeveloperSessionCheckpointState requested)
    {
        if (current is DeveloperSessionCheckpointState.ManualRecovery or
            DeveloperSessionCheckpointState.Aborted)
        {
            if (requested == current) return current;
            throw InvalidTransition(current, requested);
        }
        if (requested == DeveloperSessionCheckpointState.ManualRecovery)
        {
            if (current == DeveloperSessionCheckpointState.Completed)
                throw InvalidTransition(current, requested);
            return requested;
        }
        if (requested == DeveloperSessionCheckpointState.Aborted)
        {
            if (current is DeveloperSessionCheckpointState.Prepared or
                DeveloperSessionCheckpointState.Materialized)
                return requested;
            throw InvalidTransition(current, requested);
        }
        if (requested == DeveloperSessionCheckpointState.Completed)
        {
            if (current == DeveloperSessionCheckpointState.Completed) return current;
            if (current == DeveloperSessionCheckpointState.Materialized) return requested;
            throw InvalidTransition(current, requested);
        }
        if (requested == DeveloperSessionCheckpointState.Materialized)
            return current == DeveloperSessionCheckpointState.Completed ? current : requested;
        throw InvalidTransition(current, requested);
    }

    private static async Task ValidateLeaseAndAttemptAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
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
        AddLeaseParameters(command, lease);
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt)
        {
            Value = (byte)RunAttemptStatus.Running
        });
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
            throw LeaseRejected(lease);
    }

    private static async Task InsertAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        DeveloperSessionCheckpointDefinition definition,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            INSERT agent.AgentDeveloperSessionCheckpoints
            (
                SessionId, RunAttemptId, JobId, RunId, AttemptNo, SessionGeneration,
                ParentWorkspaceId, ParentWorkspaceGeneration, NodeKeyHash,
                ParentBaselineFingerprint, FingerprintSchemaVersion,
                ToolSessionContractSchemaVersion, ToolSessionProtocolId,
                ToolSessionProviderId, ToolCatalogSha256, State,
                FailureClass, ErrorCode, TerminationCode, LastLeaseOwner, LastFencingToken,
                CreatedAt, UpdatedAt, MaterializedAt, CompletedAt, ManualRecoveryAt, AbortedAt
            )
            VALUES
            (
                @SessionId, @RunAttemptId, @JobId, @RunId, @AttemptNo, @SessionGeneration,
                @ParentWorkspaceId, @ParentWorkspaceGeneration, @NodeKeyHash,
                @ParentBaselineFingerprint, @FingerprintSchemaVersion,
                @ToolSessionContractSchemaVersion, @ToolSessionProtocolId,
                @ToolSessionProviderId, @ToolCatalogSha256, @Prepared,
                NULL, NULL, NULL, @LeaseOwner, @FencingToken,
                @Now, @Now, NULL, NULL, NULL, NULL
            );
            """;
        AddDefinitionParameters(command, definition);
        AddLeaseParameters(command, lease);
        AddState(command, "@Prepared", DeveloperSessionCheckpointState.Prepared);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<PersistedCheckpoint> AcquireCoreAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        PersistedCheckpoint current,
        CancellationToken cancellationToken)
    {
        if (lease.FencingToken < current.LastFencingToken ||
            (lease.FencingToken == current.LastFencingToken &&
             !string.Equals(lease.LeaseOwner.Trim(), current.LastLeaseOwner, StringComparison.Ordinal)))
            throw LeaseRejected(lease);
        if (lease.FencingToken == current.LastFencingToken &&
            string.Equals(lease.LeaseOwner.Trim(), current.LastLeaseOwner, StringComparison.Ordinal))
            return current;

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE agent.AgentDeveloperSessionCheckpoints
            SET LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken, UpdatedAt = @Now
            WHERE SessionId = @SessionId
              AND (LastFencingToken < @FencingToken
                   OR (LastFencingToken = @FencingToken AND LastLeaseOwner = @LeaseOwner));
            """;
        AddMutationParameters(
            command,
            lease,
            current.Definition.SessionId,
            current.Definition.SessionGeneration);
        await RequireSingleUpdateAsync(command, "acquire Developer session checkpoint", cancellationToken);
        return await ReloadAsync(
            connection,
            transaction,
            current.Definition.SessionId,
            cancellationToken);
    }

    private static async Task UpdateStateAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        PersistedCheckpoint current,
        DeveloperSessionCheckpointState targetState,
        string? reasonCode,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE agent.AgentDeveloperSessionCheckpoints
            SET State = @TargetState,
                FailureClass = CASE WHEN @TargetState = @ManualRecovery THEN @FailureClass ELSE NULL END,
                ErrorCode = CASE WHEN @TargetState = @ManualRecovery THEN @ReasonCode ELSE NULL END,
                TerminationCode = CASE WHEN @TargetState = @Aborted THEN @ReasonCode ELSE NULL END,
                MaterializedAt = CASE
                    WHEN @TargetState = @Materialized THEN COALESCE(MaterializedAt, @Now)
                    ELSE MaterializedAt END,
                CompletedAt = CASE
                    WHEN @TargetState = @Completed THEN COALESCE(CompletedAt, @Now)
                    ELSE CompletedAt END,
                ManualRecoveryAt = CASE
                    WHEN @TargetState = @ManualRecovery THEN COALESCE(ManualRecoveryAt, @Now)
                    ELSE ManualRecoveryAt END,
                AbortedAt = CASE
                    WHEN @TargetState = @Aborted THEN COALESCE(AbortedAt, @Now)
                    ELSE AbortedAt END,
                LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken,
                UpdatedAt = @Now
            WHERE SessionId = @SessionId AND SessionGeneration = @SessionGeneration
              AND LastLeaseOwner = @LeaseOwner AND LastFencingToken = @FencingToken;
            """;
        AddMutationParameters(
            command,
            lease,
            current.Definition.SessionId,
            current.Definition.SessionGeneration);
        AddState(command, "@TargetState", targetState);
        AddState(command, "@Materialized", DeveloperSessionCheckpointState.Materialized);
        AddState(command, "@Completed", DeveloperSessionCheckpointState.Completed);
        AddState(command, "@ManualRecovery", DeveloperSessionCheckpointState.ManualRecovery);
        AddState(command, "@Aborted", DeveloperSessionCheckpointState.Aborted);
        command.Parameters.Add(new SqlParameter("@FailureClass", SqlDbType.NVarChar, ReasonMax)
        {
            Value = ManualRecoveryFailureClass
        });
        command.Parameters.Add(new SqlParameter("@ReasonCode", SqlDbType.NVarChar, ReasonMax)
        {
            Value = reasonCode ?? (object)DBNull.Value
        });
        await RequireSingleUpdateAsync(command, "transition Developer session checkpoint", cancellationToken);
    }

    private static async Task InsertCompletionArtifactAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        PersistedCheckpoint current,
        DeveloperSessionCompletionArtifact artifact,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT agent.AgentDeveloperSessionResults
            (
                SessionId, SessionGeneration, SchemaVersion, PatchPayload, PatchHash,
                LastLeaseOwner, LastFencingToken, CreatedAt
            )
            VALUES
            (
                @SessionId, @SessionGeneration, @SchemaVersion, @PatchPayload, @PatchHash,
                @LeaseOwner, @FencingToken, SYSUTCDATETIME()
            );
            """;
        AddMutationParameters(
            command,
            lease,
            current.Definition.SessionId,
            current.Definition.SessionGeneration);
        command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt)
        {
            Value = artifact.SchemaVersion
        });
        command.Parameters.Add(new SqlParameter("@PatchPayload", SqlDbType.NVarChar, -1)
        {
            Value = artifact.PatchPayload
        });
        command.Parameters.Add(new SqlParameter("@PatchHash", SqlDbType.Char, 64)
        {
            Value = artifact.PatchHash
        });
        await RequireSingleUpdateAsync(command, "persist Developer session completion artifact", cancellationToken);
    }

    private static async Task<PersistedCompletionArtifact?> LoadCompletionArtifactAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT SessionGeneration, SchemaVersion, PatchPayload, PatchHash,
                   LastLeaseOwner, LastFencingToken, CreatedAt
            FROM agent.AgentDeveloperSessionResults WITH (UPDLOCK, HOLDLOCK)
            WHERE SessionId = @SessionId;
            """;
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier)
        {
            Value = sessionId
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var persisted = new PersistedCompletionArtifact(
            reader.GetGuid(0),
            new DeveloperSessionCompletionArtifact
            {
                SchemaVersion = reader.GetInt16(1),
                PatchPayload = reader.GetString(2),
                PatchHash = reader.GetString(3)
            },
            reader.GetString(4),
            reader.GetInt64(5),
            reader.GetDateTimeOffset(6));
        DeveloperSessionCompletionArtifactProtocol.Validate(persisted.Artifact);
        return persisted;
    }

    private static async Task<DeveloperSessionCheckpointSnapshot> ToSnapshotAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        PersistedCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        var persisted = await LoadCompletionArtifactAsync(
            connection,
            transaction,
            checkpoint.Definition.SessionId,
            cancellationToken);
        if (checkpoint.State != DeveloperSessionCheckpointState.Completed)
        {
            if (persisted is not null)
                throw new DeveloperSessionCompletionArtifactIntegrityException(
                    "Non-completed Developer session contains an unexpected immutable patch artifact.");
            return ToSnapshot(checkpoint, null);
        }
        if (persisted is null)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Completed Developer session is missing its immutable patch artifact.");
        if (persisted.SessionGeneration != checkpoint.Definition.SessionGeneration)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer completion artifact generation does not match its checkpoint.");
        return ToSnapshot(checkpoint, persisted.Artifact);
    }

    private static void EnsureSameArtifact(
        PersistedCompletionArtifact? existing,
        DeveloperSessionCompletionArtifact proposed)
    {
        if (existing is null)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Completed Developer session is missing its immutable patch artifact.");
        if (existing.Artifact.SchemaVersion != proposed.SchemaVersion ||
            !string.Equals(existing.Artifact.PatchHash, proposed.PatchHash, StringComparison.Ordinal) ||
            !string.Equals(existing.Artifact.PatchPayload, proposed.PatchPayload, StringComparison.Ordinal))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Developer session completion conflicts with the first committed patch artifact.");
    }

    private static Task<PersistedCheckpoint?> LoadBySessionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid sessionId,
        CancellationToken cancellationToken) =>
        LoadAsync(
            connection,
            transaction,
            "WHERE SessionId = @SessionId",
            command => command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier)
            {
                Value = sessionId
            }),
            cancellationToken);

    private static Task<PersistedCheckpoint?> LoadByNodeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid runAttemptId,
        string nodeKeyHash,
        CancellationToken cancellationToken) =>
        LoadAsync(
            connection,
            transaction,
            "WHERE RunAttemptId = @RunAttemptId AND NodeKeyHash = @NodeKeyHash",
            command =>
            {
                command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
                {
                    Value = runAttemptId
                });
                command.Parameters.Add(new SqlParameter("@NodeKeyHash", SqlDbType.Char, 64)
                {
                    Value = nodeKeyHash
                });
            },
            cancellationToken);

    private static async Task<PersistedCheckpoint?> LoadAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string predicate,
        Action<SqlCommand> addParameters,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"{CheckpointSelect} FROM agent.AgentDeveloperSessionCheckpoints " +
            $"WITH (UPDLOCK, HOLDLOCK) {predicate};";
        addParameters(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCheckpoint(reader) : null;
    }

    private static async Task<PersistedCheckpoint> ReloadAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid sessionId,
        CancellationToken cancellationToken) =>
        await LoadBySessionAsync(connection, transaction, sessionId, cancellationToken)
        ?? throw new DeveloperSessionCheckpointException(
            "Developer session checkpoint disappeared during a state transition.");

    private Task<T> ExecuteSerializableAsync<T>(
        Func<SqlConnection, SqlTransaction, Task<T>> action,
        CancellationToken cancellationToken) =>
        SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.DeveloperSessionCheckpointStore,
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
                    throw new DeveloperSessionCheckpointException(
                        "SQL Server rejected a duplicate Developer session checkpoint or immutable completion identity.",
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
        catch (InvalidOperationException) { }
        catch (SqlException) { }
    }

    private static async Task RequireSingleUpdateAsync(
        SqlCommand command,
        string action,
        CancellationToken cancellationToken)
    {
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DeveloperSessionCheckpointConcurrencyException(
                $"Could not {action} because the checkpoint changed concurrently.");
    }

    private static PersistedCheckpoint ReadCheckpoint(SqlDataReader reader)
    {
        var definition = new DeveloperSessionCheckpointDefinition
        {
            SessionId = reader.GetGuid(0),
            RunAttemptId = reader.GetGuid(1),
            JobId = reader.GetGuid(2),
            RunId = reader.GetGuid(3),
            AttemptNo = reader.GetInt32(4),
            SessionGeneration = reader.GetGuid(5),
            ParentWorkspaceId = reader.GetGuid(6),
            ParentWorkspaceGeneration = reader.GetGuid(7),
            NodeKeyHash = reader.GetString(8),
            ParentBaselineFingerprint = reader.GetString(9),
            FingerprintSchemaVersion = reader.GetInt16(10),
            ToolSessionContract = ReadToolSessionContract(reader, 11)
        };
        return new PersistedCheckpoint(
            definition,
            (DeveloperSessionCheckpointState)reader.GetByte(15),
            reader.IsDBNull(16) ? null : reader.GetString(16),
            reader.IsDBNull(17) ? null : reader.GetString(17),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.GetString(19),
            reader.GetInt64(20),
            reader.GetDateTimeOffset(21),
            reader.GetDateTimeOffset(22));
    }

    private static DurableToolSessionContract? ReadToolSessionContract(
        SqlDataReader reader,
        int startOrdinal)
    {
        var schemaVersionNull = reader.IsDBNull(startOrdinal);
        var protocolIdNull = reader.IsDBNull(startOrdinal + 1);
        var providerIdNull = reader.IsDBNull(startOrdinal + 2);
        var catalogSha256Null = reader.IsDBNull(startOrdinal + 3);
        if (schemaVersionNull && protocolIdNull && providerIdNull && catalogSha256Null)
            return null;
        if (schemaVersionNull || protocolIdNull || providerIdNull || catalogSha256Null)
            throw new DeveloperToolSessionContractIntegrityException(
                "Persisted Developer tool-session contract is partial.");

        var contract = new DurableToolSessionContract
        {
            SchemaVersion = reader.GetInt16(startOrdinal),
            ProtocolId = reader.GetString(startOrdinal + 1),
            ProviderId = reader.GetString(startOrdinal + 2),
            ToolCatalogSha256 = reader.GetString(startOrdinal + 3)
        };
        DeveloperToolSessionContractProtocol.Validate(contract);
        return contract;
    }

    private static DeveloperSessionCheckpointSnapshot ToSnapshot(
        PersistedCheckpoint checkpoint,
        DeveloperSessionCompletionArtifact? completionArtifact) =>
        new()
        {
            Definition = checkpoint.Definition,
            State = checkpoint.State,
            LastLeaseOwner = checkpoint.LastLeaseOwner,
            LastFencingToken = checkpoint.LastFencingToken,
            CompletionArtifact = completionArtifact,
            ManualRecoveryReason = checkpoint.State == DeveloperSessionCheckpointState.ManualRecovery
                ? checkpoint.ErrorCode
                : null,
            TerminationReason = checkpoint.State == DeveloperSessionCheckpointState.Aborted
                ? checkpoint.TerminationCode
                : null,
            CreatedAt = checkpoint.CreatedAt,
            UpdatedAt = checkpoint.UpdatedAt
        };

    private static void EnsureStableDefinition(
        DeveloperSessionCheckpointDefinition existing,
        DeveloperSessionCheckpointDefinition proposed)
    {
        if (existing.JobId != proposed.JobId || existing.RunId != proposed.RunId ||
            existing.RunAttemptId != proposed.RunAttemptId || existing.AttemptNo != proposed.AttemptNo ||
            existing.SessionGeneration != proposed.SessionGeneration ||
            existing.ParentWorkspaceId != proposed.ParentWorkspaceId ||
            existing.ParentWorkspaceGeneration != proposed.ParentWorkspaceGeneration ||
            existing.FingerprintSchemaVersion != proposed.FingerprintSchemaVersion ||
            !string.Equals(existing.NodeKeyHash, proposed.NodeKeyHash, StringComparison.Ordinal))
            throw new DeveloperSessionCheckpointException(
                "Proposed Developer session definition conflicts with the durable checkpoint.");
        DeveloperToolSessionContractProtocol.EnsureExactMatch(
            existing.ToolSessionContract,
            proposed.ToolSessionContract ?? DeveloperToolSessionContractProtocol.Current);
    }

    private static void EnsureLeaseIdentity(
        AgentJournalExecutionLease lease,
        DeveloperSessionCheckpointDefinition definition)
    {
        if (lease.JobId != definition.JobId || lease.RunId != definition.RunId ||
            lease.RunAttemptId != definition.RunAttemptId || lease.AttemptNo != definition.AttemptNo)
            throw new DeveloperSessionCheckpointConcurrencyException(
                "Developer session checkpoint lease identity does not match the run attempt.");
    }

    private static void ValidateLease(AgentJournalExecutionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty || lease.RunId == Guid.Empty || lease.RunAttemptId == Guid.Empty)
            throw new ArgumentException("Developer session checkpoint lease identities cannot be empty.");
        if (lease.AttemptNo <= 0 || lease.FencingToken <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(lease),
                "Developer session checkpoint lease attempt and fence must be positive.");
        _ = NormalizeLeaseOwner(lease.LeaseOwner);
    }

    private static void ValidateDefinition(DeveloperSessionCheckpointDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.JobId == Guid.Empty || definition.RunId == Guid.Empty ||
            definition.RunAttemptId == Guid.Empty || definition.SessionId == Guid.Empty ||
            definition.SessionGeneration == Guid.Empty || definition.ParentWorkspaceId == Guid.Empty ||
            definition.ParentWorkspaceGeneration == Guid.Empty)
            throw new ArgumentException(
                "Developer session checkpoint identities cannot be empty.",
                nameof(definition));
        if (definition.AttemptNo <= 0 || definition.FingerprintSchemaVersion <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(definition),
                "Attempt and fingerprint schema version must be positive.");
        ValidateHash(definition.NodeKeyHash, nameof(definition.NodeKeyHash));
        ValidateHash(
            definition.ParentBaselineFingerprint,
            nameof(definition.ParentBaselineFingerprint));
        DeveloperToolSessionContractProtocol.EnsureExactMatch(
            definition.ToolSessionContract,
            DeveloperToolSessionContractProtocol.Current);
    }

    private static void ValidateSessionIdentity(Guid sessionId, Guid generation)
    {
        if (sessionId == Guid.Empty || generation == Guid.Empty)
            throw new ArgumentException("Developer session identity cannot be empty.");
    }

    private static string ValidateHash(string? value, string parameterName)
    {
        if (value is null || value.Length != 64 || value.Any(character => !char.IsAsciiHexDigit(character)) ||
            !string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal))
            throw new ArgumentException(
                "Hash must be a lowercase 64-character hexadecimal SHA-256 value.",
                parameterName);
        return value;
    }

    private static string ValidateReason(string reasonCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        var normalized = reasonCode.Trim();
        if (normalized.Length > ReasonMax)
            throw new ArgumentOutOfRangeException(nameof(reasonCode), "Reason code is too long.");
        return normalized;
    }

    private static string NormalizeLeaseOwner(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var normalized = owner.Trim();
        if (normalized.Length > LeaseOwnerMax)
            throw new ArgumentOutOfRangeException(nameof(owner), "Lease owner is too long.");
        return normalized;
    }

    private static void AddDefinitionParameters(
        SqlCommand command,
        DeveloperSessionCheckpointDefinition definition)
    {
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.SessionId
        });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.RunAttemptId
        });
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.JobId
        });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.RunId
        });
        command.Parameters.Add(new SqlParameter("@AttemptNo", SqlDbType.Int)
        {
            Value = definition.AttemptNo
        });
        command.Parameters.Add(new SqlParameter("@SessionGeneration", SqlDbType.UniqueIdentifier)
        {
            Value = definition.SessionGeneration
        });
        command.Parameters.Add(new SqlParameter("@ParentWorkspaceId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.ParentWorkspaceId
        });
        command.Parameters.Add(new SqlParameter("@ParentWorkspaceGeneration", SqlDbType.UniqueIdentifier)
        {
            Value = definition.ParentWorkspaceGeneration
        });
        command.Parameters.Add(new SqlParameter("@NodeKeyHash", SqlDbType.Char, 64)
        {
            Value = definition.NodeKeyHash
        });
        command.Parameters.Add(new SqlParameter("@ParentBaselineFingerprint", SqlDbType.Char, 64)
        {
            Value = definition.ParentBaselineFingerprint
        });
        command.Parameters.Add(new SqlParameter("@FingerprintSchemaVersion", SqlDbType.SmallInt)
        {
            Value = definition.FingerprintSchemaVersion
        });
        var toolSessionContract = definition.ToolSessionContract;
        command.Parameters.Add(new SqlParameter("@ToolSessionContractSchemaVersion", SqlDbType.SmallInt)
        {
            Value = toolSessionContract is null ? DBNull.Value : toolSessionContract.SchemaVersion
        });
        command.Parameters.Add(new SqlParameter("@ToolSessionProtocolId", SqlDbType.NVarChar, 128)
        {
            Value = toolSessionContract is null ? DBNull.Value : toolSessionContract.ProtocolId
        });
        command.Parameters.Add(new SqlParameter("@ToolSessionProviderId", SqlDbType.NVarChar, 128)
        {
            Value = toolSessionContract is null ? DBNull.Value : toolSessionContract.ProviderId
        });
        command.Parameters.Add(new SqlParameter("@ToolCatalogSha256", SqlDbType.Char, 64)
        {
            Value = toolSessionContract is null ? DBNull.Value : toolSessionContract.ToolCatalogSha256
        });
    }

    private static void AddLeaseParameters(SqlCommand command, AgentJournalExecutionLease lease)
    {
        if (!command.Parameters.Contains("@JobId"))
            command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
            {
                Value = lease.JobId
            });
        if (!command.Parameters.Contains("@RunId"))
            command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier)
            {
                Value = lease.RunId
            });
        if (!command.Parameters.Contains("@RunAttemptId"))
            command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
            {
                Value = lease.RunAttemptId
            });
        if (!command.Parameters.Contains("@AttemptNo"))
            command.Parameters.Add(new SqlParameter("@AttemptNo", SqlDbType.Int)
            {
                Value = lease.AttemptNo
            });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, LeaseOwnerMax)
        {
            Value = NormalizeLeaseOwner(lease.LeaseOwner)
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt)
        {
            Value = lease.FencingToken
        });
    }

    private static void AddMutationParameters(
        SqlCommand command,
        AgentJournalExecutionLease lease,
        Guid sessionId,
        Guid sessionGeneration)
    {
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier)
        {
            Value = sessionId
        });
        command.Parameters.Add(new SqlParameter("@SessionGeneration", SqlDbType.UniqueIdentifier)
        {
            Value = sessionGeneration
        });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, LeaseOwnerMax)
        {
            Value = NormalizeLeaseOwner(lease.LeaseOwner)
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt)
        {
            Value = lease.FencingToken
        });
    }

    private static void AddState(
        SqlCommand command,
        string name,
        DeveloperSessionCheckpointState state) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.TinyInt) { Value = (byte)state });

    private static DeveloperSessionCheckpointConcurrencyException LeaseRejected(
        AgentJournalExecutionLease lease) =>
        new(
            $"The Developer session checkpoint lease for job {lease.JobId}, run attempt " +
            $"{lease.RunAttemptId}, owner '{lease.LeaseOwner}', and fencing token " +
            $"{lease.FencingToken} is not current, unexpired, or attached to a Running run attempt.");

    private static bool IsTerminal(DeveloperSessionCheckpointState state) =>
        state is DeveloperSessionCheckpointState.Completed or DeveloperSessionCheckpointState.Aborted;

    private static DeveloperSessionCheckpointException InvalidTransition(
        DeveloperSessionCheckpointState current,
        DeveloperSessionCheckpointState target) =>
        new($"Developer session checkpoint cannot transition from {current} to {target}.");

    private const string CheckpointSelect = """
        SELECT SessionId, RunAttemptId, JobId, RunId, AttemptNo, SessionGeneration,
               ParentWorkspaceId, ParentWorkspaceGeneration, NodeKeyHash,
               ParentBaselineFingerprint, FingerprintSchemaVersion,
               ToolSessionContractSchemaVersion, ToolSessionProtocolId,
               ToolSessionProviderId, ToolCatalogSha256, State,
               FailureClass, ErrorCode, TerminationCode, LastLeaseOwner, LastFencingToken,
               CreatedAt, UpdatedAt
        """;

    private sealed record FinalizingDeveloperSessionRunAttempt(
        Guid RunId,
        int AttemptNo,
        RunAttemptStatus Status,
        RunAttemptStatus? FinalizationTargetStatus);

    private sealed record DeveloperSessionStepEvidence(long TotalCount, long PreparedCount);

    private sealed record CheckpointEvidence(
        PersistedCheckpoint Checkpoint,
        DeveloperSessionStepEvidence Steps,
        PersistedCompletionArtifact? CompletionArtifact);

    private sealed record PersistedCompletionArtifact(
        Guid SessionGeneration,
        DeveloperSessionCompletionArtifact Artifact,
        string LastLeaseOwner,
        long LastFencingToken,
        DateTimeOffset CreatedAt);

    private sealed record PersistedCheckpoint(
        DeveloperSessionCheckpointDefinition Definition,
        DeveloperSessionCheckpointState State,
        string? FailureClass,
        string? ErrorCode,
        string? TerminationCode,
        string LastLeaseOwner,
        long LastFencingToken,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt)
    {
        public string? ManualRecoveryReason =>
            State == DeveloperSessionCheckpointState.ManualRecovery ? ErrorCode : null;

        public string? TerminationReason =>
            State == DeveloperSessionCheckpointState.Aborted ? TerminationCode : null;
    }
}
