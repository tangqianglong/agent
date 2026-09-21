using System.Data;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

internal enum SqlServerActionJournalChildMutationCommandKind
{
    ValidateNodeRunAttemptWriterArtifact,
    PrepareNodeSelectById,
    PrepareNodeSelectByStableKey,
    PrepareNodeInsert,
    ValidateActionNodeRunAttemptWriterArtifact,
    PrepareActionSelectById,
    PrepareActionSelectByStableKey,
    PrepareActionInsert,
    ValidateActionOperationRunAttemptWriterArtifact,
    TransitionActionSelect,
    AssertActionPhysicalDispatchAllowed,
    TransitionActionUpdate,
    AppendActionEvent
}

/// <summary>
/// Fenced SQL Server action journal. Runtime initialization validates schema only and never creates it.
/// </summary>
public sealed class SqlServerActionJournalRepository : IActionJournalRepository
{
    private const int MaximumLeaseOwnerLength = 200;
    private const int MaximumVersionLength = 64;
    private const int MaximumRunDurationSeconds = 604_800;
    private const int ActionDispatchDeadlineExceededSqlErrorNumber = 51046;
    private const string RunFinalizationFailureClass = "run_finalization";
    private const string RunFinalizationPreparedErrorCode = "run_attempt_finalized_before_dispatch";
    private const string RunFinalizationDispatchedFailureClass = "unknown_dispatch";
    private const string RunFinalizationDispatchedErrorCode = "run_finalization_missing_observation";
    private const string RunFinalizationObservedFailureClass = "unverified_observation";
    private const string RunFinalizationObservedErrorCode = "run_finalization_observation_unverified";
    private const string LlmRunFinalizationFailureClass = "run_finalization";
    private const string LlmRunFinalizationPreparedErrorCode = "run_attempt_finalized_before_llm_dispatch";
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly string _connectionString;
    private readonly AgentWriterArtifactIdentity _writerArtifactIdentity;
    private readonly AgentWriterArtifactCompatibilityPolicy _writerArtifactCompatibilityPolicy;
    private readonly TimeProvider _timeProvider;
    private readonly bool _validateRuntimePermissions;

    public SqlServerActionJournalRepository(
        string connectionString,
        bool validateRuntimePermissions = false)
        : this(
            connectionString,
            AgentWriterArtifactIdentityProvider.Shared,
            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
            TimeProvider.System,
            validateRuntimePermissions)
    {
    }

    public SqlServerActionJournalRepository(
        string connectionString,
        AgentWriterArtifactIdentity writerArtifactIdentity,
        bool validateRuntimePermissions = false)
        : this(
            connectionString,
            writerArtifactIdentity,
            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
            TimeProvider.System,
            validateRuntimePermissions)
    {
    }

    public SqlServerActionJournalRepository(
        string connectionString,
        AgentWriterArtifactIdentity writerArtifactIdentity,
        AgentWriterArtifactCompatibilityPolicy writerArtifactCompatibilityPolicy,
        TimeProvider timeProvider,
        bool validateRuntimePermissions = false)
    {
        _connectionString = !string.IsNullOrWhiteSpace(connectionString)
            ? connectionString
            : throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));
        _writerArtifactIdentity = AgentWriterArtifactIdentityProtocol.IsValid(writerArtifactIdentity)
            ? writerArtifactIdentity
            : throw new ArgumentException(
                "A current canonical writer artifact identity is required.",
                nameof(writerArtifactIdentity));
        _writerArtifactCompatibilityPolicy = writerArtifactCompatibilityPolicy
            ?? throw new ArgumentNullException(nameof(writerArtifactCompatibilityPolicy));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _validateRuntimePermissions = validateRuntimePermissions;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await SqlServerActionJournalSchemaValidator.ValidateAsync(connection, cancellationToken);
        if (_validateRuntimePermissions)
            await SqlServerRuntimePermissionValidator.ValidateAsync(connection, cancellationToken);
    }

    public Task<RunAttemptHandle> PrepareRunAttemptAsync(
        ActionJournalLease lease,
        RunAttemptDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateRunAttempt(definition);
        EnsureRunAttemptDefinitionUsesCurrentWriterArtifact(definition);
        EnsureRunAttemptCompatibility(lease, definition.OrchestratorVersion, definition.MinimumWorkerVersion);
        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await using (var selectById = connection.CreateCommand())
            {
                selectById.Transaction = transaction;
                selectById.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    SELECT r.RunAttemptId, r.JobId, r.AttemptNo, r.RunId, r.Status, r.InputHash,
                           r.OrchestratorVersion, r.MinimumWorkerVersion, r.JournalSchemaVersion,
                           r.WriterArtifactSchemaVersion, r.WriterArtifactSha256,
                           r.FinalizationTargetStatus, r.StartedAt, r.DeadlineAt, @Now AS ServerNow,
                           r.LlmTokenAccountingVersion, r.MaxLlmDispatches,
                           r.MaxLlmInputTokens, r.MaxLlmOutputTokens, r.MaxLlmTotalTokens
                    FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                    INNER JOIN agent.AgentJobs AS leaseJob WITH (UPDLOCK, HOLDLOCK)
                        ON leaseJob.JobId = @JobId
                    WHERE r.RunAttemptId = @RunAttemptId
                      AND leaseJob.LeaseOwner = @LeaseOwner
                      AND leaseJob.FencingToken = @FencingToken
                      AND leaseJob.LeaseExpiresAt > @Now;
                    """;
                AddLeaseParameters(selectById, lease);
                AddRunAttemptParameters(selectById, definition);
                await using var reader = await selectById.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    var existing = ReadRunAttempt(reader);
                    if (existing.JobId != lease.JobId || existing.AttemptNo != definition.AttemptNo)
                        throw new ActionJournalIntegrityException(
                            $"RunAttemptId {definition.RunAttemptId} is already mapped to a different stable key.");
                    EnsureRunAttemptContract(existing, lease, definition);
                    return ReadPreparedRunAttemptHandle(existing, reader);
                }
            }

            await using (var selectByRunId = connection.CreateCommand())
            {
                selectByRunId.Transaction = transaction;
                selectByRunId.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    SELECT r.RunAttemptId, r.JobId, r.AttemptNo, r.RunId, r.Status, r.InputHash,
                           r.OrchestratorVersion, r.MinimumWorkerVersion, r.JournalSchemaVersion,
                           r.WriterArtifactSchemaVersion, r.WriterArtifactSha256,
                           r.FinalizationTargetStatus, r.StartedAt, r.DeadlineAt, @Now AS ServerNow,
                           r.LlmTokenAccountingVersion, r.MaxLlmDispatches,
                           r.MaxLlmInputTokens, r.MaxLlmOutputTokens, r.MaxLlmTotalTokens
                    FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentRunAttempts_JobRun))
                    INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK) ON j.JobId = r.JobId
                    WHERE r.JobId = @JobId AND r.RunId = @RunId
                      AND j.LeaseOwner = @LeaseOwner AND j.FencingToken = @FencingToken
                      AND j.LeaseExpiresAt > @Now;
                    """;
                AddLeaseParameters(selectByRunId, lease);
                AddRunAttemptParameters(selectByRunId, definition);
                await using var reader = await selectByRunId.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    var existing = ReadRunAttempt(reader);
                    if (existing.AttemptNo != definition.AttemptNo)
                        throw new ActionJournalIntegrityException(
                            $"RunId {definition.RunId} is already mapped to a different run-attempt stable key for job {lease.JobId}.");
                    EnsureRunAttemptContract(existing, lease, definition);
                    return ReadPreparedRunAttemptHandle(existing, reader);
                }
            }

            await using (var selectByStableKey = connection.CreateCommand())
            {
                selectByStableKey.Transaction = transaction;
                selectByStableKey.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    SELECT r.RunAttemptId, r.JobId, r.AttemptNo, r.RunId, r.Status, r.InputHash,
                           r.OrchestratorVersion, r.MinimumWorkerVersion, r.JournalSchemaVersion,
                           r.WriterArtifactSchemaVersion, r.WriterArtifactSha256,
                           r.FinalizationTargetStatus, r.StartedAt, r.DeadlineAt, @Now AS ServerNow,
                           r.LlmTokenAccountingVersion, r.MaxLlmDispatches,
                           r.MaxLlmInputTokens, r.MaxLlmOutputTokens, r.MaxLlmTotalTokens
                    FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentRunAttempts_JobAttempt))
                    INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK) ON j.JobId = r.JobId
                    WHERE r.JobId = @JobId AND r.AttemptNo = @AttemptNo
                      AND j.LeaseOwner = @LeaseOwner AND j.FencingToken = @FencingToken
                      AND j.LeaseExpiresAt > @Now;
                    """;
                AddLeaseParameters(selectByStableKey, lease);
                AddRunAttemptParameters(selectByStableKey, definition);
                await using var reader = await selectByStableKey.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    var existing = ReadRunAttempt(reader);
                    EnsureRunAttemptContract(existing, lease, definition);
                    return ReadPreparedRunAttemptHandle(existing, reader);
                }
            }

            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                INSERT agent.AgentRunAttempts
                (
                    RunAttemptId, JobId, AttemptNo, RunId, InputHash, JournalMode, Status,
                    OrchestratorVersion, MinimumWorkerVersion, WorkerVersion, JournalSchemaVersion,
                    WriterArtifactSchemaVersion, WriterArtifactSha256,
                    LeaseOwner, LeaseExpiresAt, FencingToken, StartedAt, DeadlineAt, UpdatedAt, CompletedAt
                )
                OUTPUT inserted.RunAttemptId, inserted.JobId, inserted.AttemptNo, inserted.RunId, inserted.Status,
                       inserted.FinalizationTargetStatus, inserted.StartedAt, inserted.DeadlineAt, @Now AS ServerNow,
                       inserted.LlmTokenAccountingVersion, inserted.MaxLlmDispatches,
                       inserted.MaxLlmInputTokens, inserted.MaxLlmOutputTokens, inserted.MaxLlmTotalTokens
                SELECT @RunAttemptId, j.JobId, @AttemptNo, @RunId, @InputHash, 1, 0,
                       @OrchestratorVersion, @MinimumWorkerVersion, @WorkerVersion, @JournalSchemaVersion,
                       @WriterArtifactSchemaVersion, @WriterArtifactSha256,
                       j.LeaseOwner, j.LeaseExpiresAt, j.FencingToken, @Now,
                       DATEADD(SECOND, @MaxRunDurationSeconds, @Now), @Now, NULL
                FROM agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                WHERE j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
                  AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now;
                """;
            AddLeaseParameters(insert, lease);
            AddRunAttemptParameters(insert, definition);
            await using var inserted = await insert.ExecuteReaderAsync(cancellationToken);
            if (!await inserted.ReadAsync(cancellationToken))
                throw LeaseRejected(lease, "prepare run attempt");
            return WithFrozenLlmRunBudget(
                WithFrozenRunAttemptDeadline(
                    new RunAttemptHandle(
                        inserted.GetGuid(0), inserted.GetGuid(1), inserted.GetInt32(2), inserted.GetGuid(3),
                        ValidatePersistedEnum(
                            (RunAttemptStatus)inserted.GetByte(4),
                            $"run attempt {definition.RunAttemptId}",
                            nameof(RunAttemptHandle.Status)),
                        inserted.IsDBNull(5)
                            ? null
                            : ValidatePersistedEnum(
                                (RunAttemptStatus)inserted.GetByte(5),
                                $"run attempt {definition.RunAttemptId}",
                                nameof(RunAttemptHandle.FinalizationTargetStatus))),
                    inserted.GetFieldValue<DateTimeOffset>(6),
                    inserted.GetFieldValue<DateTimeOffset>(7),
                    inserted.GetFieldValue<DateTimeOffset>(8)),
                inserted,
                accountingVersionOrdinal: 9);
        }, cancellationToken);
    }

    public Task<RunAttemptHandle> BeginRunAttemptFinalizationAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        RunAttemptFinalization finalization,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        if (runAttemptId == Guid.Empty)
            throw new ArgumentException("RunAttemptId must not be empty.", nameof(runAttemptId));
        ArgumentNullException.ThrowIfNull(finalization);
        ValidateTerminalRunAttemptStatus(finalization.TargetStatus, nameof(finalization));

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            PersistedRunAttempt current;
            bool leaseIsValid;
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    SELECT r.RunAttemptId, r.JobId, r.AttemptNo, r.RunId, r.Status, r.InputHash,
                           r.OrchestratorVersion, r.MinimumWorkerVersion, r.JournalSchemaVersion,
                           r.WriterArtifactSchemaVersion, r.WriterArtifactSha256,
                           r.FinalizationTargetStatus,
                           CONVERT(bit, CASE WHEN j.LeaseOwner = @LeaseOwner
                                                  AND j.FencingToken = @FencingToken
                                                  AND j.LeaseExpiresAt > @Now THEN 1 ELSE 0 END)
                    FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                    INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK) ON j.JobId = r.JobId
                    WHERE r.RunAttemptId = @RunAttemptId AND r.JobId = @JobId;
                    """;
                AddLeaseParameters(select, lease);
                select.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    throw new ActionJournalIntegrityException(
                        $"Run attempt {runAttemptId} does not belong to job {lease.JobId}.");
                current = ReadRunAttempt(reader);
                leaseIsValid = reader.GetBoolean(12);
            }

            if (!leaseIsValid)
                throw LeaseRejected(lease, $"begin finalization for run attempt {runAttemptId}");
            if (finalization.TargetStatus != RunAttemptStatus.ManualRecovery)
            {
                EnsureRunAttemptCompatibility(lease, current.OrchestratorVersion, current.MinimumWorkerVersion);
                EnsureRunAttemptWriterArtifactCompatibility(current);
            }

            if (current.Status != RunAttemptStatus.Running)
            {
                if (current.Status == finalization.TargetStatus)
                {
                    EnsureTerminalRunAttemptFinalizationTargetInvariant(current);
                    await EnsureRunAttemptChildTerminalInvariantAsync(
                        connection,
                        transaction,
                        runAttemptId,
                        current.Status,
                        runAttemptIsTerminal: true,
                        cancellationToken);
                    return current.ToHandle();
                }
                throw new ActionJournalTransitionException(
                    $"Run attempt {runAttemptId} cannot begin {finalization.TargetStatus} finalization from {current.Status}.");
            }
            if (current.FinalizationTargetStatus == finalization.TargetStatus)
                return current.ToHandle();
            if (current.FinalizationTargetStatus is not null &&
                finalization.TargetStatus != RunAttemptStatus.ManualRecovery)
                throw new ActionJournalTransitionException(
                    $"Run attempt {runAttemptId} already froze finalization target {current.FinalizationTargetStatus}; " +
                    $"it cannot change to {finalization.TargetStatus}.");

            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                DECLARE @RunAttemptOutput TABLE
                (
                    RunAttemptId uniqueidentifier NOT NULL,
                    JobId uniqueidentifier NOT NULL,
                    AttemptNo int NOT NULL,
                    RunId uniqueidentifier NOT NULL,
                    Status tinyint NOT NULL,
                    FinalizationTargetStatus tinyint NULL
                );
                UPDATE r WITH (UPDLOCK, ROWLOCK)
                SET FinalizationTargetStatus = @TargetStatus,
                    FinalizationStartedAt = COALESCE(r.FinalizationStartedAt, @Now),
                    WorkerVersion = @WorkerVersion,
                    LeaseOwner = j.LeaseOwner,
                    LeaseExpiresAt = j.LeaseExpiresAt,
                    FencingToken = j.FencingToken,
                    UpdatedAt = @Now
                OUTPUT inserted.RunAttemptId, inserted.JobId, inserted.AttemptNo, inserted.RunId,
                       inserted.Status, inserted.FinalizationTargetStatus
                INTO @RunAttemptOutput (RunAttemptId, JobId, AttemptNo, RunId, Status, FinalizationTargetStatus)
                FROM agent.AgentRunAttempts AS r
                INNER JOIN agent.AgentJobs AS j ON j.JobId = r.JobId
                WHERE r.RunAttemptId = @RunAttemptId AND r.JobId = @JobId
                  AND r.Status = @Running
                  AND (@ExistingTargetStatus IS NULL AND r.FinalizationTargetStatus IS NULL
                       OR r.FinalizationTargetStatus = @ExistingTargetStatus)
                  AND j.LeaseOwner = @LeaseOwner AND j.FencingToken = @FencingToken
                  AND j.LeaseExpiresAt > @Now;
                SELECT RunAttemptId, JobId, AttemptNo, RunId, Status, FinalizationTargetStatus FROM @RunAttemptOutput;
                """;
            AddLeaseParameters(update, lease);
            update.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
            update.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
            update.Parameters.Add(new SqlParameter("@TargetStatus", SqlDbType.TinyInt) { Value = (byte)finalization.TargetStatus });
            update.Parameters.Add(new SqlParameter("@ExistingTargetStatus", SqlDbType.TinyInt)
            {
                Value = current.FinalizationTargetStatus is null
                    ? DBNull.Value
                    : (byte)current.FinalizationTargetStatus.Value
            });
            await using var updated = await update.ExecuteReaderAsync(cancellationToken);
            if (!await updated.ReadAsync(cancellationToken))
                throw LeaseRejected(lease, $"begin finalization for run attempt {runAttemptId}");
            return new RunAttemptHandle(
                updated.GetGuid(0), updated.GetGuid(1), updated.GetInt32(2), updated.GetGuid(3),
                ValidatePersistedEnum(
                    (RunAttemptStatus)updated.GetByte(4),
                    $"run attempt {runAttemptId}",
                    nameof(RunAttemptHandle.Status)),
                updated.IsDBNull(5)
                    ? null
                    : ValidatePersistedEnum(
                        (RunAttemptStatus)updated.GetByte(5),
                        $"run attempt {runAttemptId}",
                        nameof(RunAttemptHandle.FinalizationTargetStatus)));
        }, cancellationToken);
    }

    public Task<RunAttemptActionConvergence> ConvergeRunAttemptActionsAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        if (runAttemptId == Guid.Empty)
            throw new ArgumentException("RunAttemptId must not be empty.", nameof(runAttemptId));

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            PersistedRunAttempt current;
            bool leaseIsValid;
            await using (var selectRun = connection.CreateCommand())
            {
                selectRun.Transaction = transaction;
                selectRun.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    SELECT r.RunAttemptId, r.JobId, r.AttemptNo, r.RunId, r.Status, r.InputHash,
                           r.OrchestratorVersion, r.MinimumWorkerVersion, r.JournalSchemaVersion,
                           r.WriterArtifactSchemaVersion, r.WriterArtifactSha256,
                           r.FinalizationTargetStatus,
                           CONVERT(bit, CASE WHEN j.LeaseOwner = @LeaseOwner
                                                  AND j.FencingToken = @FencingToken
                                                  AND j.LeaseExpiresAt > @Now THEN 1 ELSE 0 END)
                    FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                    INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK) ON j.JobId = r.JobId
                    WHERE r.RunAttemptId = @RunAttemptId AND r.JobId = @JobId;
                    """;
                AddLeaseParameters(selectRun, lease);
                selectRun.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
                {
                    Value = runAttemptId
                });
                await using var reader = await selectRun.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    throw new ActionJournalIntegrityException(
                        $"Run attempt {runAttemptId} does not belong to job {lease.JobId}.");
                current = ReadRunAttempt(reader);
                leaseIsValid = reader.GetBoolean(12);
            }

            if (!leaseIsValid)
                throw LeaseRejected(lease, $"converge action operations for run attempt {runAttemptId}");
            if (current.FinalizationTargetStatus is null)
                throw new ActionJournalTransitionException(
                    $"Run attempt {runAttemptId} cannot converge action operations before its finalization target is frozen.");

            var operations = new List<RunFinalizationOperation>();
            await using (var selectOperations = connection.CreateCommand())
            {
                selectOperations.Transaction = transaction;
                selectOperations.CommandText = """
                    SELECT o.OperationId, o.Status, o.EventSequence, o.FailureClass, o.ErrorCode
                    FROM agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentNodeExecutions_KeyHash))
                    INNER JOIN agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentActionOperations))
                        ON o.NodeExecutionId = n.NodeExecutionId
                    WHERE n.RunAttemptId = @RunAttemptId
                    ORDER BY o.OperationId;
                    """;
                selectOperations.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
                {
                    Value = runAttemptId
                });
                await using var reader = await selectOperations.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var operationId = reader.GetGuid(0);
                    var entity = $"action operation {operationId}";
                    operations.Add(new RunFinalizationOperation(
                        operationId,
                        ValidatePersistedEnum(
                            (ActionOperationStatus)reader.GetByte(1), entity, nameof(RunFinalizationOperation.Status)),
                        ValidatePersistedInt32Range(
                            reader.GetInt32(2), 1, int.MaxValue, entity,
                            nameof(RunFinalizationOperation.EventSequence)),
                        ValidatePersistedOptionalText(
                            GetNullableString(reader, 3), 64, entity, nameof(RunFinalizationOperation.FailureClass)),
                        ValidatePersistedOptionalText(
                            GetNullableString(reader, 4), 128, entity, nameof(RunFinalizationOperation.ErrorCode))));
                }
            }

            if (current.Status != RunAttemptStatus.Running)
            {
                EnsureTerminalRunAttemptFinalizationTargetInvariant(current);
                await EnsureRunAttemptChildTerminalInvariantAsync(
                    connection,
                    transaction,
                    runAttemptId,
                    current.Status,
                    runAttemptIsTerminal: true,
                    cancellationToken);

                return new RunAttemptActionConvergence(
                    PreparedFailedCount: 0,
                    DispatchedManualRecoveryCount: 0,
                    ObservedManualRecoveryCount: 0,
                    ExistingFinalizationFailureCount: operations.Count(operation =>
                        operation.Status == ActionOperationStatus.Failed &&
                        string.Equals(operation.FailureClass, RunFinalizationFailureClass, StringComparison.Ordinal) &&
                        string.Equals(operation.ErrorCode, RunFinalizationPreparedErrorCode, StringComparison.Ordinal)),
                    ExistingManualRecoveryCount: operations.Count(operation =>
                        operation.Status == ActionOperationStatus.ManualRecovery));
            }

            var preparedFailed = 0;
            var dispatchedManualRecovery = 0;
            var observedManualRecovery = 0;
            var existingFinalizationFailure = 0;
            var existingManualRecovery = 0;

            foreach (var operation in operations)
            {
                switch (operation.Status)
                {
                    case ActionOperationStatus.Prepared:
                        await TerminalizeRunFinalizationOperationAsync(
                            connection,
                            transaction,
                            lease,
                            runAttemptId,
                            operation,
                            ActionOperationStatus.Failed,
                            RunFinalizationFailureClass,
                            "not_dispatched",
                            RunFinalizationPreparedErrorCode,
                            "RunFinalizationFailed",
                            cancellationToken);
                        preparedFailed++;
                        break;
                    case ActionOperationStatus.Dispatched:
                        await TerminalizeRunFinalizationOperationAsync(
                            connection,
                            transaction,
                            lease,
                            runAttemptId,
                            operation,
                            ActionOperationStatus.ManualRecovery,
                            RunFinalizationDispatchedFailureClass,
                            "manual_recovery",
                            RunFinalizationDispatchedErrorCode,
                            "RunFinalizationManualRecovery",
                            cancellationToken);
                        dispatchedManualRecovery++;
                        break;
                    case ActionOperationStatus.Observed:
                        await TerminalizeRunFinalizationOperationAsync(
                            connection,
                            transaction,
                            lease,
                            runAttemptId,
                            operation,
                            ActionOperationStatus.ManualRecovery,
                            RunFinalizationObservedFailureClass,
                            "manual_recovery",
                            RunFinalizationObservedErrorCode,
                            "RunFinalizationManualRecovery",
                            cancellationToken);
                        observedManualRecovery++;
                        break;
                    case ActionOperationStatus.Failed
                        when string.Equals(operation.FailureClass, RunFinalizationFailureClass, StringComparison.Ordinal) &&
                             string.Equals(operation.ErrorCode, RunFinalizationPreparedErrorCode, StringComparison.Ordinal):
                        existingFinalizationFailure++;
                        break;
                    case ActionOperationStatus.ManualRecovery:
                        existingManualRecovery++;
                        break;
                }
            }

            return new RunAttemptActionConvergence(
                preparedFailed,
                dispatchedManualRecovery,
                observedManualRecovery,
                existingFinalizationFailure,
                existingManualRecovery);
        }, cancellationToken);
    }

    public Task<RunAttemptHandle> TransitionRunAttemptAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        RunAttemptTransition transition,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        if (runAttemptId == Guid.Empty)
            throw new ArgumentException("RunAttemptId must not be empty.", nameof(runAttemptId));
        ArgumentNullException.ThrowIfNull(transition);
        ValidateTerminalRunAttemptStatus(transition.TargetStatus, nameof(transition));

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            PersistedRunAttempt current;
            bool leaseIsValid;
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    SELECT r.RunAttemptId, r.JobId, r.AttemptNo, r.RunId, r.Status, r.InputHash,
                           r.OrchestratorVersion, r.MinimumWorkerVersion, r.JournalSchemaVersion,
                           r.WriterArtifactSchemaVersion, r.WriterArtifactSha256,
                           r.FinalizationTargetStatus,
                           CONVERT(bit, CASE WHEN j.LeaseOwner = @LeaseOwner
                                                  AND j.FencingToken = @FencingToken
                                                  AND j.LeaseExpiresAt > @Now THEN 1 ELSE 0 END)
                    FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                    INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK) ON j.JobId = r.JobId
                    WHERE r.RunAttemptId = @RunAttemptId AND r.JobId = @JobId;
                    """;
                AddLeaseParameters(select, lease);
                select.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    throw new ActionJournalIntegrityException(
                        $"Run attempt {runAttemptId} does not belong to job {lease.JobId}.");
                current = ReadRunAttempt(reader);
                leaseIsValid = reader.GetBoolean(12);
            }

            if (!leaseIsValid)
                throw LeaseRejected(lease, $"transition run attempt {runAttemptId}");

            // An incompatible process may quarantine an attempt, but it must not claim a normal terminal outcome.
            if (transition.TargetStatus != RunAttemptStatus.ManualRecovery)
            {
                EnsureRunAttemptCompatibility(lease, current.OrchestratorVersion, current.MinimumWorkerVersion);
                EnsureRunAttemptWriterArtifactCompatibility(current);
            }

            if (current.Status == transition.TargetStatus)
            {
                EnsureTerminalRunAttemptFinalizationTargetInvariant(current);
                await EnsureRunAttemptChildTerminalInvariantAsync(
                    connection,
                    transaction,
                    runAttemptId,
                    transition.TargetStatus,
                    runAttemptIsTerminal: true,
                    cancellationToken);
                return current.ToHandle();
            }
            if (current.Status != RunAttemptStatus.Running)
                throw new ActionJournalTransitionException(
                    $"Run attempt {runAttemptId} cannot transition from {current.Status} to {transition.TargetStatus}.");
            if (current.FinalizationTargetStatus is not null &&
                current.FinalizationTargetStatus != transition.TargetStatus &&
                transition.TargetStatus != RunAttemptStatus.ManualRecovery)
                throw new ActionJournalTransitionException(
                    $"Run attempt {runAttemptId} froze finalization target {current.FinalizationTargetStatus}; " +
                    $"it cannot transition to {transition.TargetStatus}.");

            await EnsureRunAttemptChildTerminalInvariantAsync(
                connection,
                transaction,
                runAttemptId,
                transition.TargetStatus,
                runAttemptIsTerminal: false,
                cancellationToken);

            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                DECLARE @RunAttemptOutput TABLE
                (
                    RunAttemptId uniqueidentifier NOT NULL,
                    JobId uniqueidentifier NOT NULL,
                    AttemptNo int NOT NULL,
                    RunId uniqueidentifier NOT NULL,
                    Status tinyint NOT NULL,
                    FinalizationTargetStatus tinyint NULL
                );
                UPDATE r WITH (UPDLOCK, ROWLOCK)
                SET Status = @TargetStatus,
                    FinalizationTargetStatus = @TargetStatus,
                    FinalizationStartedAt = COALESCE(r.FinalizationStartedAt, @Now),
                    WorkerVersion = @WorkerVersion,
                    LeaseOwner = j.LeaseOwner,
                    LeaseExpiresAt = j.LeaseExpiresAt,
                    FencingToken = j.FencingToken,
                    UpdatedAt = @Now,
                    CompletedAt = @Now
                OUTPUT inserted.RunAttemptId, inserted.JobId, inserted.AttemptNo, inserted.RunId, inserted.Status,
                       inserted.FinalizationTargetStatus
                INTO @RunAttemptOutput (RunAttemptId, JobId, AttemptNo, RunId, Status, FinalizationTargetStatus)
                FROM agent.AgentRunAttempts AS r
                INNER JOIN agent.AgentJobs AS j ON j.JobId = r.JobId
                WHERE r.RunAttemptId = @RunAttemptId AND r.JobId = @JobId
                  AND r.Status = @ExpectedStatus
                  AND j.LeaseOwner = @LeaseOwner AND j.FencingToken = @FencingToken
                  AND j.LeaseExpiresAt > @Now;
                SELECT RunAttemptId, JobId, AttemptNo, RunId, Status, FinalizationTargetStatus FROM @RunAttemptOutput;
                """;
            AddLeaseParameters(update, lease);
            update.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
            update.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt) { Value = (byte)current.Status });
            update.Parameters.Add(new SqlParameter("@TargetStatus", SqlDbType.TinyInt) { Value = (byte)transition.TargetStatus });
            await using var updated = await update.ExecuteReaderAsync(cancellationToken);
            if (!await updated.ReadAsync(cancellationToken))
                throw LeaseRejected(lease, $"transition run attempt {runAttemptId}");
            return new RunAttemptHandle(
                updated.GetGuid(0), updated.GetGuid(1), updated.GetInt32(2), updated.GetGuid(3),
                ValidatePersistedEnum(
                    (RunAttemptStatus)updated.GetByte(4),
                    $"run attempt {runAttemptId}",
                    nameof(RunAttemptHandle.Status)),
                updated.IsDBNull(5)
                    ? null
                    : ValidatePersistedEnum(
                        (RunAttemptStatus)updated.GetByte(5),
                        $"run attempt {runAttemptId}",
                        nameof(RunAttemptHandle.FinalizationTargetStatus)));
        }, cancellationToken);
    }

    public Task<NodeExecutionHandle> PrepareNodeExecutionAsync(
        ActionJournalLease lease,
        NodeExecutionDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateNode(definition);
        var nodeKeyHash = HashKey(definition.NodeKey);
        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateChildMutationRunAttemptWriterArtifactAsync(
                connection,
                transaction,
                lease,
                SqlServerActionJournalChildMutationCommandKind.ValidateNodeRunAttemptWriterArtifact,
                definition.RunAttemptId,
                requireWriterArtifactCompatibility: true,
                cancellationToken: cancellationToken);

            await using (var selectById = CreateChildMutationCommand(
                             connection, transaction, lease,
                             SqlServerActionJournalChildMutationCommandKind.PrepareNodeSelectById))
            {
                AddNodeParameters(selectById, definition, nodeKeyHash);
                await using var reader = await selectById.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    var existing = ReadNodeExecution(reader);
                    if (existing.RunAttemptId != definition.RunAttemptId ||
                        !string.Equals(existing.NodeKey, definition.NodeKey, StringComparison.Ordinal))
                    {
                        throw new ActionJournalIntegrityException(
                            $"NodeExecutionId {definition.NodeExecutionId} is already mapped to a different stable key.");
                    }
                    EnsureNodeExecutionContract(existing, definition);
                    return existing.ToHandle();
                }
            }

            await using (var selectByStableKey = CreateChildMutationCommand(
                             connection, transaction, lease,
                             SqlServerActionJournalChildMutationCommandKind.PrepareNodeSelectByStableKey))
            {
                AddNodeParameters(selectByStableKey, definition, nodeKeyHash);
                await using var reader = await selectByStableKey.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    var existing = ReadNodeExecution(reader);
                    if (!string.Equals(existing.NodeKey, definition.NodeKey, StringComparison.Ordinal))
                        throw new ActionJournalIntegrityException("NodeKeyHash collision detected for an existing node execution.");
                    EnsureNodeExecutionContract(existing, definition);
                    return existing.ToHandle();
                }
            }

            await using var insert = CreateChildMutationCommand(
                connection, transaction, lease,
                SqlServerActionJournalChildMutationCommandKind.PrepareNodeInsert);
            AddNodeParameters(insert, definition, nodeKeyHash);
            await using var inserted = await insert.ExecuteReaderAsync(cancellationToken);
            if (!await inserted.ReadAsync(cancellationToken))
                throw LeaseRejected(lease, "prepare node execution");
            return new NodeExecutionHandle(
                inserted.GetGuid(0), inserted.GetGuid(1), inserted.GetString(2),
                ValidatePersistedEnum(
                    (NodeExecutionStatus)inserted.GetByte(3),
                    $"node execution {definition.NodeExecutionId}",
                    nameof(NodeExecutionHandle.Status)));
        }, cancellationToken);
    }

    public Task<ActionOperationHandle> PrepareActionOperationAsync(
        ActionJournalLease lease,
        ActionOperationDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateAction(definition);
        var actionKeyHash = HashKey(definition.ActionKey);
        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateChildMutationRunAttemptWriterArtifactAsync(
                connection,
                transaction,
                lease,
                SqlServerActionJournalChildMutationCommandKind.ValidateActionNodeRunAttemptWriterArtifact,
                definition.NodeExecutionId,
                requireWriterArtifactCompatibility: true,
                cancellationToken: cancellationToken);

            await using (var selectById = CreateChildMutationCommand(
                             connection, transaction, lease,
                             SqlServerActionJournalChildMutationCommandKind.PrepareActionSelectById))
            {
                AddActionParameters(selectById, definition, actionKeyHash);
                await using var reader = await selectById.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    var existing = ReadActionOperation(reader);
                    if (existing.NodeExecutionId != definition.NodeExecutionId ||
                        !string.Equals(existing.ActionKey, definition.ActionKey, StringComparison.Ordinal))
                    {
                        throw new ActionJournalIntegrityException(
                            $"OperationId {definition.OperationId} is already mapped to a different stable key.");
                    }
                    EnsureActionOperationContract(existing, definition);
                    EnsureOperationWriterArtifactCompatibility(existing);
                    return existing.ToHandle();
                }
            }

            await using (var selectByStableKey = CreateChildMutationCommand(
                             connection, transaction, lease,
                             SqlServerActionJournalChildMutationCommandKind.PrepareActionSelectByStableKey))
            {
                AddActionParameters(selectByStableKey, definition, actionKeyHash);
                await using var reader = await selectByStableKey.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    var existing = ReadActionOperation(reader);
                    if (!string.Equals(existing.ActionKey, definition.ActionKey, StringComparison.Ordinal))
                        throw new ActionJournalIntegrityException("ActionKeyHash collision detected for an existing action operation.");
                    EnsureActionOperationContract(existing, definition);
                    EnsureOperationWriterArtifactCompatibility(existing);
                    return existing.ToHandle();
                }
            }

            ActionOperationHandle handle;
            await using (var insert = CreateChildMutationCommand(
                             connection, transaction, lease,
                             SqlServerActionJournalChildMutationCommandKind.PrepareActionInsert))
            {
                AddActionParameters(insert, definition, actionKeyHash);
                AddWriterArtifactIdentity(insert, "Prepared", _writerArtifactIdentity);
                await using var inserted = await insert.ExecuteReaderAsync(cancellationToken);
                if (!await inserted.ReadAsync(cancellationToken))
                    throw LeaseRejected(lease, "prepare action operation");
                var entity = $"action operation {definition.OperationId}";
                handle = new ActionOperationHandle(
                    inserted.GetGuid(0), inserted.GetGuid(1),
                    ValidatePersistedEnum(
                        (ActionOperationStatus)inserted.GetByte(2), entity,
                        nameof(ActionOperationHandle.Status)),
                    ValidatePersistedInt32Range(
                        inserted.GetInt32(3), 0, 1, entity, nameof(ActionOperationHandle.DispatchCount)),
                    ValidatePersistedInt32Range(
                        inserted.GetInt32(4), 1, int.MaxValue, entity, nameof(ActionOperationHandle.EventSequence)));
            }

            await AppendEventAsync(
                connection, transaction, lease, handle.OperationId, null, ActionOperationStatus.Prepared,
                handle.EventSequence, "Prepared", null, null, null, cancellationToken);
            return handle;
        }, cancellationToken);
    }

    public Task<ActionOperationHandle> TransitionActionOperationAsync(
        ActionJournalLease lease,
        Guid operationId,
        ActionOperationTransition transition,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        if (operationId == Guid.Empty) throw new ArgumentException("OperationId must not be empty.", nameof(operationId));
        ArgumentNullException.ThrowIfNull(transition);
        ValidateTransitionPayload(transition);

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            var requireWriterArtifactCompatibility =
                transition.TargetStatus != ActionOperationStatus.ManualRecovery;
            await ValidateChildMutationRunAttemptWriterArtifactAsync(
                connection,
                transaction,
                lease,
                SqlServerActionJournalChildMutationCommandKind.ValidateActionOperationRunAttemptWriterArtifact,
                operationId,
                requireWriterArtifactCompatibility,
                cancellationToken);

            PersistedOperation current;
            await using (var select = CreateChildMutationCommand(
                             connection, transaction, lease,
                             SqlServerActionJournalChildMutationCommandKind.TransitionActionSelect))
            {
                select.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    throw LeaseRejected(lease, $"transition operation {operationId}");
                current = PersistedOperation.Read(reader, operationId);
            }
            EnsureOperationWriterArtifactCompatibility(current, requireWriterArtifactCompatibility);

            if (current.Status == transition.TargetStatus)
            {
                EnsureIdempotentTransition(current, transition);
                if (current.Status == ActionOperationStatus.Dispatched)
                {
                    await AssertPhysicalActionDispatchAllowedAsync(
                        connection,
                        transaction,
                        lease,
                        operationId,
                        cancellationToken);
                }
                return current.ToHandle(operationId);
            }
            if (!IsAllowedTransition(current.Status, transition.TargetStatus))
                throw new ActionJournalTransitionException(
                    $"Action operation {operationId} cannot transition from {current.Status} to {transition.TargetStatus}.");
            ValidateTransitionForCurrentState(current, transition);
            var nextEventSequence = AdvancePersistedEventSequence(
                current.EventSequence, $"action operation {operationId}");

            ActionOperationHandle updated;
            await using (var update = CreateChildMutationCommand(
                             connection, transaction, lease,
                             SqlServerActionJournalChildMutationCommandKind.TransitionActionUpdate))
            {
                update.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
                update.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt) { Value = (byte)current.Status });
                update.Parameters.Add(new SqlParameter("@NextEventSequence", SqlDbType.Int) { Value = nextEventSequence });
                AddTransitionParameters(update, transition);
                AddWriterArtifactIdentity(update, "Dispatch", _writerArtifactIdentity);
                try
                {
                    await using var reader = await update.ExecuteReaderAsync(cancellationToken);
                    if (!await reader.ReadAsync(cancellationToken))
                        throw LeaseRejected(lease, $"transition operation {operationId}");
                    var entity = $"action operation {operationId}";
                    updated = new ActionOperationHandle(
                        reader.GetGuid(0), reader.GetGuid(1),
                        ValidatePersistedEnum(
                            (ActionOperationStatus)reader.GetByte(2), entity,
                            nameof(ActionOperationHandle.Status)),
                        ValidatePersistedInt32Range(
                            reader.GetInt32(3), 0, 1, entity, nameof(ActionOperationHandle.DispatchCount)),
                        ValidatePersistedInt32Range(
                            reader.GetInt32(4), 1, int.MaxValue, entity, nameof(ActionOperationHandle.EventSequence)));
                }
                catch (SqlException exception) when (
                    exception.Number == ActionDispatchDeadlineExceededSqlErrorNumber)
                {
                    throw new ActionJournalDeadlineExceededException(
                        $"Action operation {operationId} cannot dispatch after its durable run-attempt deadline.",
                        exception);
                }
            }

            await AppendEventAsync(
                connection, transaction, lease, operationId, current.Status, transition.TargetStatus,
                updated.EventSequence, transition.TargetStatus.ToString(), transition.PublicSummary,
                transition.PayloadHash, transition.PayloadRef, cancellationToken);
            return updated;
        }, cancellationToken);
    }

    private static async Task AssertPhysicalActionDispatchAllowedAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ActionJournalLease lease,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateChildMutationCommand(
            connection,
            transaction,
            lease,
            SqlServerActionJournalChildMutationCommandKind.AssertActionPhysicalDispatchAllowed);
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
        {
            Value = operationId
        });
        try
        {
            var allowed = await command.ExecuteScalarAsync(cancellationToken);
            if (allowed is null or DBNull)
                throw LeaseRejected(lease, $"authorize physical dispatch for operation {operationId}");
        }
        catch (SqlException exception) when (
            exception.Number == ActionDispatchDeadlineExceededSqlErrorNumber)
        {
            throw new ActionJournalDeadlineExceededException(
                $"Action operation {operationId} cannot dispatch after its durable run-attempt deadline.",
                exception);
        }
    }

    private static async Task TerminalizeRunFinalizationOperationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ActionJournalLease lease,
        Guid runAttemptId,
        RunFinalizationOperation operation,
        ActionOperationStatus targetStatus,
        string failureClass,
        string retryDisposition,
        string errorCode,
        string eventType,
        CancellationToken cancellationToken)
    {
        var sequence = AdvancePersistedEventSequence(
            operation.EventSequence, $"action operation {operation.OperationId}");
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                UPDATE o WITH (UPDLOCK, ROWLOCK)
                SET Status = @TargetStatus,
                    EventSequence = @Sequence,
                    FailureClass = @FailureClass,
                    RetryDisposition = @RetryDisposition,
                    ErrorCode = @ErrorCode,
                    WorkerVersion = @WorkerVersion,
                    LastLeaseOwner = @LeaseOwner,
                    LastFencingToken = @FencingToken,
                    FailedAt = @Now
                FROM agent.AgentActionOperations AS o
                INNER JOIN agent.AgentNodeExecutions AS n ON n.NodeExecutionId = o.NodeExecutionId
                INNER JOIN agent.AgentRunAttempts AS r ON r.RunAttemptId = n.RunAttemptId
                INNER JOIN agent.AgentJobs AS j ON j.JobId = r.JobId
                WHERE o.OperationId = @OperationId
                  AND o.Status = @ExpectedStatus
                  AND r.RunAttemptId = @RunAttemptId
                  AND r.Status = @Running
                  AND r.FinalizationTargetStatus IS NOT NULL
                  AND j.JobId = @JobId
                  AND j.LeaseOwner = @LeaseOwner
                  AND j.FencingToken = @FencingToken
                  AND j.LeaseExpiresAt > @Now;
                """;
            AddLeaseParameters(update, lease);
            update.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
            {
                Value = runAttemptId
            });
            update.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
            {
                Value = operation.OperationId
            });
            update.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt)
            {
                Value = (byte)operation.Status
            });
            update.Parameters.Add(new SqlParameter("@TargetStatus", SqlDbType.TinyInt)
            {
                Value = (byte)targetStatus
            });
            update.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt)
            {
                Value = (byte)RunAttemptStatus.Running
            });
            update.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.Int) { Value = sequence });
            update.Parameters.Add(new SqlParameter("@FailureClass", SqlDbType.NVarChar, 64)
            {
                Value = failureClass
            });
            update.Parameters.Add(new SqlParameter("@RetryDisposition", SqlDbType.NVarChar, 64)
            {
                Value = retryDisposition
            });
            update.Parameters.Add(new SqlParameter("@ErrorCode", SqlDbType.NVarChar, 128)
            {
                Value = errorCode
            });
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw LeaseRejected(lease, $"terminalize operation {operation.OperationId} during run finalization");
        }

        await AppendEventAsync(
            connection,
            transaction,
            lease,
            operation.OperationId,
            operation.Status,
            targetStatus,
            sequence,
            eventType,
            publicSummary: null,
            payloadHash: null,
            payloadRef: null,
            cancellationToken);
    }

    private static void EnsureTerminalRunAttemptFinalizationTargetInvariant(PersistedRunAttempt runAttempt)
    {
        if (runAttempt.Status == RunAttemptStatus.Running)
            throw new ArgumentException("The run attempt must already be terminal.", nameof(runAttempt));
        if (runAttempt.FinalizationTargetStatus != runAttempt.Status)
            throw new ActionJournalIntegrityException(
                $"Terminal run attempt {runAttempt.RunAttemptId} has finalization target " +
                $"{runAttempt.FinalizationTargetStatus?.ToString() ?? "<null>"}, which does not match its status {runAttempt.Status}.");
    }

    private static async Task EnsureRunAttemptChildTerminalInvariantAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid runAttemptId,
        RunAttemptStatus targetStatus,
        bool runAttemptIsTerminal,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT
                COALESCE(SUM(CASE WHEN o.Status IN (@Prepared, @Dispatched, @Observed) THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN o.Status = @ManualRecovery THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN o.Status = @Failed
                                       AND o.FailureClass = @FinalizationFailureClass
                                       AND o.ErrorCode = @FinalizationPreparedErrorCode
                                  THEN 1 ELSE 0 END), 0)
            FROM agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentNodeExecutions_KeyHash))
            LEFT JOIN agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentActionOperations))
                ON o.NodeExecutionId = n.NodeExecutionId
            WHERE n.RunAttemptId = @RunAttemptId;
            """;
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = runAttemptId
        });
        command.Parameters.Add(new SqlParameter("@Prepared", SqlDbType.TinyInt)
        {
            Value = (byte)ActionOperationStatus.Prepared
        });
        command.Parameters.Add(new SqlParameter("@Dispatched", SqlDbType.TinyInt)
        {
            Value = (byte)ActionOperationStatus.Dispatched
        });
        command.Parameters.Add(new SqlParameter("@Observed", SqlDbType.TinyInt)
        {
            Value = (byte)ActionOperationStatus.Observed
        });
        command.Parameters.Add(new SqlParameter("@Failed", SqlDbType.TinyInt)
        {
            Value = (byte)ActionOperationStatus.Failed
        });
        command.Parameters.Add(new SqlParameter("@ManualRecovery", SqlDbType.TinyInt)
        {
            Value = (byte)ActionOperationStatus.ManualRecovery
        });
        command.Parameters.Add(new SqlParameter("@FinalizationFailureClass", SqlDbType.NVarChar, 64)
        {
            Value = RunFinalizationFailureClass
        });
        command.Parameters.Add(new SqlParameter("@FinalizationPreparedErrorCode", SqlDbType.NVarChar, 128)
        {
            Value = RunFinalizationPreparedErrorCode
        });

        int activeCount;
        int manualRecoveryCount;
        int finalizationFailureCount;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new ActionJournalIntegrityException(
                    $"Could not inspect action operations for run attempt {runAttemptId}.");
            activeCount = reader.GetInt32(0);
            manualRecoveryCount = reader.GetInt32(1);
            finalizationFailureCount = reader.GetInt32(2);
        }

        if (activeCount > 0)
            ThrowRunAttemptChildTerminalInvariantViolation(
                runAttemptIsTerminal,
                $"Run attempt {runAttemptId} {(runAttemptIsTerminal ? "is terminal" : "cannot become terminal")} while " +
                $"{activeCount} action operation(s) remain active.");
        if (targetStatus != RunAttemptStatus.ManualRecovery && manualRecoveryCount > 0)
            ThrowRunAttemptChildTerminalInvariantViolation(
                runAttemptIsTerminal,
                $"Run attempt {runAttemptId} {(runAttemptIsTerminal ? $"is terminal as {targetStatus}" : $"cannot become {targetStatus}")} " +
                $"because {manualRecoveryCount} action operation(s) require manual recovery.");
        if (targetStatus == RunAttemptStatus.Succeeded && finalizationFailureCount > 0)
            ThrowRunAttemptChildTerminalInvariantViolation(
                runAttemptIsTerminal,
                $"Run attempt {runAttemptId} {(runAttemptIsTerminal ? "is terminal as Succeeded" : "cannot succeed")} because " +
                $"{finalizationFailureCount} prepared action operation(s) were abandoned during finalization.");


        await using var llmCommand = connection.CreateCommand();
        llmCommand.Transaction = transaction;
        llmCommand.CommandText = """
            SELECT
                COALESCE(SUM(CASE WHEN Status IN (@LlmPrepared, @LlmDispatched, @LlmRawObserved) THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Status = @LlmManualRecovery THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Status = @LlmFailed
                                       AND FailureClass = @LlmFinalizationFailureClass
                                       AND ErrorCode = @LlmFinalizationPreparedErrorCode
                                  THEN 1 ELSE 0 END), 0)
            FROM agent.AgentLlmOperations WITH (UPDLOCK, HOLDLOCK, INDEX(IX_AgentLlmOperations_Resume))
            WHERE RunAttemptId = @RunAttemptId;
            """;
        llmCommand.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = runAttemptId
        });
        llmCommand.Parameters.Add(new SqlParameter("@LlmPrepared", SqlDbType.TinyInt)
        {
            Value = (byte)LlmOperationStatus.Prepared
        });
        llmCommand.Parameters.Add(new SqlParameter("@LlmDispatched", SqlDbType.TinyInt)
        {
            Value = (byte)LlmOperationStatus.Dispatched
        });
        llmCommand.Parameters.Add(new SqlParameter("@LlmRawObserved", SqlDbType.TinyInt)
        {
            Value = (byte)LlmOperationStatus.RawObserved
        });
        llmCommand.Parameters.Add(new SqlParameter("@LlmFailed", SqlDbType.TinyInt)
        {
            Value = (byte)LlmOperationStatus.Failed
        });
        llmCommand.Parameters.Add(new SqlParameter("@LlmManualRecovery", SqlDbType.TinyInt)
        {
            Value = (byte)LlmOperationStatus.ManualRecovery
        });
        llmCommand.Parameters.Add(new SqlParameter("@LlmFinalizationFailureClass", SqlDbType.NVarChar, 128)
        {
            Value = LlmRunFinalizationFailureClass
        });
        llmCommand.Parameters.Add(new SqlParameter("@LlmFinalizationPreparedErrorCode", SqlDbType.NVarChar, 256)
        {
            Value = LlmRunFinalizationPreparedErrorCode
        });

        int activeLlmCount;
        int manualRecoveryLlmCount;
        int finalizationFailureLlmCount;
        await using (var llmReader = await llmCommand.ExecuteReaderAsync(cancellationToken))
        {
            if (!await llmReader.ReadAsync(cancellationToken))
                throw new ActionJournalIntegrityException(
                    $"Could not inspect durable LLM operations for run attempt {runAttemptId}.");
            activeLlmCount = llmReader.GetInt32(0);
            manualRecoveryLlmCount = llmReader.GetInt32(1);
            finalizationFailureLlmCount = llmReader.GetInt32(2);
        }

        if (activeLlmCount > 0)
            ThrowRunAttemptChildTerminalInvariantViolation(
                runAttemptIsTerminal,
                $"Run attempt {runAttemptId} {(runAttemptIsTerminal ? "is terminal" : "cannot become terminal")} while " +
                $"{activeLlmCount} durable LLM operation(s) remain active.");
        if (targetStatus != RunAttemptStatus.ManualRecovery && manualRecoveryLlmCount > 0)
            ThrowRunAttemptChildTerminalInvariantViolation(
                runAttemptIsTerminal,
                $"Run attempt {runAttemptId} {(runAttemptIsTerminal ? $"is terminal as {targetStatus}" : $"cannot become {targetStatus}")} " +
                $"because {manualRecoveryLlmCount} durable LLM operation(s) require manual recovery.");
        if (targetStatus == RunAttemptStatus.Succeeded && finalizationFailureLlmCount > 0)
            ThrowRunAttemptChildTerminalInvariantViolation(
                runAttemptIsTerminal,
                $"Run attempt {runAttemptId} {(runAttemptIsTerminal ? "is terminal as Succeeded" : "cannot succeed")} because " +
                $"{finalizationFailureLlmCount} prepared durable LLM operation(s) were abandoned during finalization.");

        await using var developerSessionCommand = connection.CreateCommand();
        developerSessionCommand.Transaction = transaction;
        developerSessionCommand.CommandText = """
            SELECT c.SessionId, c.State, c.TerminationCode,
                   result_evidence.ResultCount,
                   step_evidence.StepCount,
                   step_evidence.PreparedStepCount
            FROM agent.AgentDeveloperSessionCheckpoints AS c
                 WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentDeveloperSessionCheckpoints_Node))
            OUTER APPLY
            (
                SELECT COUNT_BIG(*) AS ResultCount
                FROM agent.AgentDeveloperSessionResults AS result_row
                     WITH (UPDLOCK, HOLDLOCK, FORCESEEK, INDEX(PK_AgentDeveloperSessionResults))
                WHERE result_row.SessionId = c.SessionId
            ) AS result_evidence
            OUTER APPLY
            (
                SELECT COUNT_BIG(*) AS StepCount,
                       COALESCE(SUM(CASE WHEN step_row.State = @DeveloperStepPrepared
                                         THEN CONVERT(bigint, 1) ELSE CONVERT(bigint, 0) END), 0)
                           AS PreparedStepCount
                FROM agent.AgentDeveloperSessionSteps AS step_row
                     WITH (UPDLOCK, HOLDLOCK, FORCESEEK, INDEX(PK_AgentDeveloperSessionSteps))
                WHERE step_row.SessionId = c.SessionId
            ) AS step_evidence
            WHERE c.RunAttemptId = @RunAttemptId
            ORDER BY c.NodeKeyHash;
            """;
        developerSessionCommand.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = runAttemptId
        });
        developerSessionCommand.Parameters.Add(new SqlParameter("@DeveloperStepPrepared", SqlDbType.TinyInt)
        {
            Value = (byte)DeveloperSessionStepState.Prepared
        });

        var activeDeveloperSessionCount = 0;
        var manualRecoveryDeveloperSessionCount = 0;
        var finalizationAbortDeveloperSessionCount = 0;
        await using (var developerSessionReader = await developerSessionCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await developerSessionReader.ReadAsync(cancellationToken))
            {
                var sessionId = developerSessionReader.GetGuid(0);
                var state = (DeveloperSessionCheckpointState)developerSessionReader.GetByte(1);
                var terminationCode = developerSessionReader.IsDBNull(2)
                    ? null
                    : developerSessionReader.GetString(2);
                var resultCount = developerSessionReader.GetInt64(3);
                var stepCount = developerSessionReader.GetInt64(4);
                var preparedStepCount = developerSessionReader.GetInt64(5);

                if (state is DeveloperSessionCheckpointState.Prepared or
                    DeveloperSessionCheckpointState.Materialized)
                    activeDeveloperSessionCount++;
                if (state == DeveloperSessionCheckpointState.ManualRecovery)
                    manualRecoveryDeveloperSessionCount++;
                if (state == DeveloperSessionCheckpointState.Aborted &&
                    string.Equals(
                        terminationCode,
                        DeveloperSessionRunFinalizationProtocol.PreparedTerminationCode,
                        StringComparison.Ordinal))
                    finalizationAbortDeveloperSessionCount++;

                if (state == DeveloperSessionCheckpointState.Completed && resultCount != 1)
                    ThrowRunAttemptChildTerminalInvariantViolation(
                        runAttemptIsTerminal,
                        $"Developer session {sessionId} is Completed but has {resultCount} completion artifact row(s).");
                if (state != DeveloperSessionCheckpointState.Completed && resultCount != 0)
                    ThrowRunAttemptChildTerminalInvariantViolation(
                        runAttemptIsTerminal,
                        $"Developer session {sessionId} is {state} but has {resultCount} completion artifact row(s).");
                if (state == DeveloperSessionCheckpointState.Prepared && stepCount > 0)
                    ThrowRunAttemptChildTerminalInvariantViolation(
                        runAttemptIsTerminal,
                        $"Prepared Developer session {sessionId} has {stepCount} step row(s) before materialization.");
                if (state == DeveloperSessionCheckpointState.Completed && preparedStepCount > 0)
                    ThrowRunAttemptChildTerminalInvariantViolation(
                        runAttemptIsTerminal,
                        $"Completed Developer session {sessionId} has {preparedStepCount} unfinished step row(s).");
            }
        }

        if (activeDeveloperSessionCount > 0)
            ThrowRunAttemptChildTerminalInvariantViolation(
                runAttemptIsTerminal,
                $"Run attempt {runAttemptId} {(runAttemptIsTerminal ? "is terminal" : "cannot become terminal")} while " +
                $"{activeDeveloperSessionCount} Developer session checkpoint(s) remain active.");
        if (targetStatus != RunAttemptStatus.ManualRecovery && manualRecoveryDeveloperSessionCount > 0)
            ThrowRunAttemptChildTerminalInvariantViolation(
                runAttemptIsTerminal,
                $"Run attempt {runAttemptId} {(runAttemptIsTerminal ? $"is terminal as {targetStatus}" : $"cannot become {targetStatus}")} " +
                $"because {manualRecoveryDeveloperSessionCount} Developer session checkpoint(s) require manual recovery.");
        if (targetStatus == RunAttemptStatus.Succeeded && finalizationAbortDeveloperSessionCount > 0)
            ThrowRunAttemptChildTerminalInvariantViolation(
                runAttemptIsTerminal,
                $"Run attempt {runAttemptId} {(runAttemptIsTerminal ? "is terminal as Succeeded" : "cannot succeed")} because " +
                $"{finalizationAbortDeveloperSessionCount} prepared Developer session checkpoint(s) were abandoned during finalization.");
    }

    private static void ThrowRunAttemptChildTerminalInvariantViolation(
        bool runAttemptIsTerminal,
        string message)
    {
        if (runAttemptIsTerminal)
            throw new ActionJournalIntegrityException(message);
        throw new ActionJournalTransitionException(message);
    }

    public async Task<VerifiedActionOutput?> GetVerifiedOutputAsync(
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("OperationId must not be empty.", nameof(operationId));
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT OperationId, OutputHash, OutputRef, VerificationHash, VerificationRef
            FROM agent.AgentActionOperations
            WHERE OperationId = @OperationId AND Status = 3
              AND OutputHash IS NOT NULL AND VerificationHash IS NOT NULL;
            """;
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var persistedOperationId = reader.GetGuid(0);
        var entity = $"action operation {persistedOperationId}";
        return new VerifiedActionOutput(
            persistedOperationId,
            ValidatePersistedHash(reader.GetString(1), entity, nameof(VerifiedActionOutput.OutputHash)),
            ValidatePersistedOptionalText(
                GetNullableString(reader, 2), 1024, entity, nameof(VerifiedActionOutput.OutputRef)),
            ValidatePersistedHash(reader.GetString(3), entity, nameof(VerifiedActionOutput.VerificationHash)),
            ValidatePersistedOptionalText(
                GetNullableString(reader, 4), 1024, entity, nameof(VerifiedActionOutput.VerificationRef)));
    }

    public async Task<IReadOnlyList<ActionOperationEvent>> GetEventsAsync(
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("OperationId must not be empty.", nameof(operationId));
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT JournalEventId, JobId, RunAttemptId, NodeExecutionId, OperationId,
                   OperationSequence, EventType, FromStatus, ToStatus,
                   WorkerId, WorkerVersion, FencingToken, CreatedAt
            FROM agent.AgentActionOperationEvents
            WHERE OperationId = @OperationId
            ORDER BY OperationSequence;
            """;
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        var events = new List<ActionOperationEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var journalEventId = reader.GetInt64(0);
            var entity = $"action operation event {journalEventId}";
            events.Add(new ActionOperationEvent(
                journalEventId, reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4),
                ValidatePersistedInt32Range(
                    reader.GetInt32(5), 1, int.MaxValue, entity, nameof(ActionOperationEvent.OperationSequence)),
                ValidatePersistedRequiredText(
                    reader.GetString(6), 100, entity, nameof(ActionOperationEvent.EventType)),
                reader.IsDBNull(7)
                    ? null
                    : ValidatePersistedEnum(
                        (ActionOperationStatus)reader.GetByte(7), entity, nameof(ActionOperationEvent.FromStatus)),
                ValidatePersistedEnum(
                    (ActionOperationStatus)reader.GetByte(8), entity, nameof(ActionOperationEvent.ToStatus)),
                ValidatePersistedRequiredText(
                    reader.GetString(9), MaximumLeaseOwnerLength, entity, nameof(ActionOperationEvent.WorkerId)),
                ValidatePersistedRequiredText(
                    reader.GetString(10), MaximumVersionLength, entity, nameof(ActionOperationEvent.WorkerVersion)),
                reader.GetInt64(11), reader.GetFieldValue<DateTimeOffset>(12)));
        }
        return events;
    }

    private static async Task AppendEventAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ActionJournalLease lease,
        Guid operationId,
        ActionOperationStatus? fromStatus,
        ActionOperationStatus toStatus,
        int operationSequence,
        string eventType,
        string? publicSummary,
        string? payloadHash,
        string? payloadRef,
        CancellationToken cancellationToken)
    {
        await using var command = CreateChildMutationCommand(
            connection, transaction, lease,
            SqlServerActionJournalChildMutationCommandKind.AppendActionEvent);
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        command.Parameters.Add(new SqlParameter("@OperationSequence", SqlDbType.Int) { Value = operationSequence });
        command.Parameters.Add(new SqlParameter("@EventType", SqlDbType.NVarChar, 100) { Value = eventType });
        command.Parameters.Add(new SqlParameter("@FromStatus", SqlDbType.TinyInt)
        {
            Value = fromStatus is null ? DBNull.Value : (byte)fromStatus.Value
        });
        command.Parameters.Add(new SqlParameter("@ToStatus", SqlDbType.TinyInt) { Value = (byte)toStatus });
        AddNullableString(command, "@PublicSummary", 1000, publicSummary);
        AddNullableString(command, "@PayloadHash", 64, payloadHash, SqlDbType.Char);
        AddNullableString(command, "@PayloadRef", 1024, payloadRef);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw LeaseRejected(lease, $"append journal event for operation {operationId}");
    }

    private static PersistedRunAttempt ReadRunAttempt(SqlDataReader reader)
    {
        var runAttemptId = reader.GetGuid(0);
        var entity = $"run attempt {runAttemptId}";
        return new PersistedRunAttempt(
            runAttemptId,
            reader.GetGuid(1),
            reader.GetInt32(2),
            reader.GetGuid(3),
            ValidatePersistedEnum(
                (RunAttemptStatus)reader.GetByte(4), entity, nameof(PersistedRunAttempt.Status)),
            ValidatePersistedHash(reader.GetString(5), entity, nameof(PersistedRunAttempt.InputHash)),
            ValidatePersistedRequiredText(
                reader.GetString(6), MaximumVersionLength, entity, nameof(PersistedRunAttempt.OrchestratorVersion)),
            ValidatePersistedRequiredText(
                reader.GetString(7), MaximumVersionLength, entity, nameof(PersistedRunAttempt.MinimumWorkerVersion)),
            reader.GetInt16(8),
            reader.IsDBNull(9) ? null : reader.GetInt16(9),
            ValidatePersistedOptionalHash(
                GetNullableString(reader, 10), entity, nameof(PersistedRunAttempt.WriterArtifactSha256)),
            reader.IsDBNull(11)
                ? null
                : ValidatePersistedEnum(
                    (RunAttemptStatus)reader.GetByte(11),
                    entity,
                    nameof(PersistedRunAttempt.FinalizationTargetStatus)));
    }

    private static RunAttemptHandle ReadPreparedRunAttemptHandle(
        PersistedRunAttempt existing,
        SqlDataReader reader) =>
        WithFrozenLlmRunBudget(
            WithFrozenRunAttemptDeadline(
                existing.ToHandle(),
                reader.GetFieldValue<DateTimeOffset>(12),
                reader.GetFieldValue<DateTimeOffset>(13),
                reader.GetFieldValue<DateTimeOffset>(14)),
            reader,
            accountingVersionOrdinal: 15);

    private static RunAttemptHandle WithFrozenRunAttemptDeadline(
        RunAttemptHandle handle,
        DateTimeOffset startedAt,
        DateTimeOffset deadlineAt,
        DateTimeOffset serverNow)
    {
        var durationTicks = (deadlineAt - startedAt).Ticks;
        if (durationTicks <= 0 || durationTicks % TimeSpan.TicksPerSecond != 0)
            throw new ActionJournalIntegrityException(
                $"Run attempt {handle.RunAttemptId} has a non-positive or non-integral durable deadline budget.");

        var durationSeconds = durationTicks / TimeSpan.TicksPerSecond;
        if (durationSeconds > MaximumRunDurationSeconds)
            throw new ActionJournalIntegrityException(
                $"Run attempt {handle.RunAttemptId} has a durable deadline budget outside the supported range.");

        return handle with
        {
            StartedAt = startedAt,
            DeadlineAt = deadlineAt,
            MaxRunDurationSeconds = checked((int)durationSeconds),
            ServerNow = serverNow
        };
    }

    private static RunAttemptHandle WithFrozenLlmRunBudget(
        RunAttemptHandle handle,
        SqlDataReader reader,
        int accountingVersionOrdinal)
    {
        var accountingVersion = reader.GetInt16(accountingVersionOrdinal);
        var maxLlmDispatches = reader.GetInt32(accountingVersionOrdinal + 1);
        var maxLlmInputTokens = reader.GetInt64(accountingVersionOrdinal + 2);
        var maxLlmOutputTokens = reader.GetInt64(accountingVersionOrdinal + 3);
        var maxLlmTotalTokens = reader.GetInt64(accountingVersionOrdinal + 4);

        if (accountingVersion == 0)
        {
            if (maxLlmDispatches != 0 || maxLlmInputTokens != 0 ||
                maxLlmOutputTokens != 0 || maxLlmTotalTokens != 0)
            {
                throw new ActionJournalIntegrityException(
                    $"Run attempt {handle.RunAttemptId} has a partial version-0 durable LLM budget.");
            }
            return handle;
        }
        if (accountingVersion != 1)
        {
            throw new ActionJournalIntegrityException(
                $"Run attempt {handle.RunAttemptId} has unsupported durable LLM token-accounting version {accountingVersion}.");
        }

        long maximumDimensionSum;
        try
        {
            maximumDimensionSum = checked(maxLlmInputTokens + maxLlmOutputTokens);
        }
        catch (OverflowException exception)
        {
            throw new ActionJournalIntegrityException(
                $"Run attempt {handle.RunAttemptId} has overflowing frozen durable LLM token maxima ({exception.GetType().Name}).");
        }

        if (maxLlmDispatches <= 0 || maxLlmInputTokens <= 0 || maxLlmOutputTokens <= 0 ||
            maxLlmTotalTokens <= 0 || maxLlmTotalTokens > maximumDimensionSum)
        {
            throw new ActionJournalIntegrityException(
                $"Run attempt {handle.RunAttemptId} has invalid frozen durable LLM maxima.");
        }

        return handle with
        {
            FrozenLlmBudget = new RunAttemptLlmBudget(
                maxLlmDispatches,
                maxLlmInputTokens,
                maxLlmOutputTokens,
                maxLlmTotalTokens)
        };
    }

    private static PersistedNodeExecution ReadNodeExecution(SqlDataReader reader)
    {
        var nodeExecutionId = reader.GetGuid(0);
        var entity = $"node execution {nodeExecutionId}";
        return new PersistedNodeExecution(
            nodeExecutionId,
            reader.GetGuid(1),
            ValidatePersistedRequiredText(
                reader.GetString(2), 1024, entity, nameof(PersistedNodeExecution.NodeKey)),
            ValidatePersistedEnum(
                (NodeExecutionStatus)reader.GetByte(3), entity, nameof(PersistedNodeExecution.Status)),
            ValidatePersistedHash(reader.GetString(4), entity, nameof(PersistedNodeExecution.InputHash)),
            ValidatePersistedRequiredText(
                reader.GetString(5), 100, entity, nameof(PersistedNodeExecution.NodeType)),
            ValidatePersistedRequiredText(
                reader.GetString(6), MaximumVersionLength, entity, nameof(PersistedNodeExecution.HandlerVersion)),
            reader.GetInt16(7),
            reader.GetInt32(8));
    }

    private static PersistedPreparedAction ReadActionOperation(SqlDataReader reader)
    {
        var operationId = reader.GetGuid(0);
        var entity = $"action operation {operationId}";
        return new PersistedPreparedAction(
            operationId,
            reader.GetGuid(1),
            ValidatePersistedRequiredText(
                reader.GetString(2), 1024, entity, nameof(PersistedPreparedAction.ActionKey)),
            ValidatePersistedEnum(
                (ActionOperationStatus)reader.GetByte(3), entity, nameof(PersistedPreparedAction.Status)),
            ValidatePersistedInt32Range(
                reader.GetInt32(4), 0, 1, entity, nameof(PersistedPreparedAction.DispatchCount)),
            ValidatePersistedInt32Range(
                reader.GetInt32(5), 1, int.MaxValue, entity, nameof(PersistedPreparedAction.EventSequence)),
            ValidatePersistedHash(reader.GetString(6), entity, nameof(PersistedPreparedAction.InputHash)),
            ValidatePersistedRequiredText(
                reader.GetString(7), 100, entity, nameof(PersistedPreparedAction.ActionType)),
            ValidatePersistedEnum(
                (ActionReplayClass)reader.GetByte(8), entity, nameof(PersistedPreparedAction.ReplayClass)),
            ValidatePersistedRequiredText(
                reader.GetString(9), MaximumVersionLength, entity, nameof(PersistedPreparedAction.HandlerVersion)),
            reader.GetInt16(10),
            ValidatePersistedOptionalText(
                GetNullableString(reader, 11), 1024, entity, nameof(PersistedPreparedAction.InputRef)),
            reader.IsDBNull(12) ? null : reader.GetInt16(12),
            ValidatePersistedOptionalHash(
                GetNullableString(reader, 13), entity, nameof(PersistedPreparedAction.PreparedWriterArtifactSha256)),
            reader.IsDBNull(14) ? null : reader.GetInt16(14),
            ValidatePersistedOptionalHash(
                GetNullableString(reader, 15), entity, nameof(PersistedPreparedAction.DispatchWriterArtifactSha256)));
    }

    private void EnsureRunAttemptContract(
        PersistedRunAttempt existing,
        ActionJournalLease lease,
        RunAttemptDefinition definition)
    {
        var deterministicMismatches = new List<string>();
        if (existing.RunAttemptId != definition.RunAttemptId) deterministicMismatches.Add(nameof(definition.RunAttemptId));
        if (existing.RunId != definition.RunId) deterministicMismatches.Add(nameof(definition.RunId));
        if (!string.Equals(existing.InputHash, definition.InputHash, StringComparison.Ordinal)) deterministicMismatches.Add(nameof(definition.InputHash));
        ThrowDeterminismViolationIfAny(
            $"Run attempt stable key {lease.JobId}/{definition.AttemptNo}", deterministicMismatches);

        var compatibilityMismatches = new List<string>();
        if (!string.Equals(existing.OrchestratorVersion, definition.OrchestratorVersion, StringComparison.Ordinal))
            compatibilityMismatches.Add(nameof(definition.OrchestratorVersion));
        if (!string.Equals(existing.MinimumWorkerVersion, definition.MinimumWorkerVersion, StringComparison.Ordinal))
            compatibilityMismatches.Add(nameof(definition.MinimumWorkerVersion));
        if (existing.JournalSchemaVersion != definition.JournalSchemaVersion)
            compatibilityMismatches.Add(nameof(definition.JournalSchemaVersion));
        if (compatibilityMismatches.Count > 0)
            throw new ActionJournalVersionIncompatibilityException(
                $"Run attempt stable key {lease.JobId}/{definition.AttemptNo} has an incompatible frozen protocol contract: " +
                string.Join(", ", compatibilityMismatches) + ".");

        EnsureRunAttemptWriterArtifactCompatibility(existing);
        EnsureRunAttemptCompatibility(lease, existing.OrchestratorVersion, existing.MinimumWorkerVersion);
    }

    private void EnsureRunAttemptDefinitionUsesCurrentWriterArtifact(RunAttemptDefinition definition)
    {
        var supplied = new AgentWriterArtifactIdentity(
            definition.WriterArtifactSchemaVersion!.Value,
            definition.WriterArtifactSha256!);
        if (supplied != _writerArtifactIdentity)
        {
            throw new ArgumentException(
                "Run attempt writer-artifact provenance must match the current physical writer artifact.",
                nameof(definition));
        }
    }

    private void EnsureRunAttemptWriterArtifactCompatibility(PersistedRunAttempt runAttempt) =>
        EnsureRunAttemptWriterArtifactCompatibility(
            runAttempt.WriterArtifactSchemaVersion,
            runAttempt.WriterArtifactSha256,
            requireWriterArtifactCompatibility: true);

    private void EnsureRunAttemptWriterArtifactCompatibility(
        short? writerArtifactSchemaVersion,
        string? writerArtifactSha256,
        bool requireWriterArtifactCompatibility)
    {
        if (writerArtifactSchemaVersion is not short schemaVersion ||
            writerArtifactSha256 is not string sha256 ||
            !AgentWriterArtifactIdentityProtocol.IsValid(
                new AgentWriterArtifactIdentity(schemaVersion, sha256)))
        {
            throw new ActionJournalIntegrityException(
                "Run attempt contains invalid immutable writer-artifact provenance.");
        }

        if (!requireWriterArtifactCompatibility)
            return;

        var source = new AgentWriterArtifactIdentity(schemaVersion, sha256);
        var decision = _writerArtifactCompatibilityPolicy.Evaluate(
            new CompatibilityEvaluationContext(
                source,
                _writerArtifactIdentity,
                AgentWriterArtifactPhase.RunAttempt,
                _timeProvider.GetUtcNow()));
        if (!decision.IsCompatible)
        {
            throw new ActionJournalVersionIncompatibilityException(
                $"Run attempt writer-artifact compatibility was denied: {decision.Code}.");
        }
    }

    private static void EnsureNodeExecutionContract(
        PersistedNodeExecution existing,
        NodeExecutionDefinition definition)
    {
        var mismatches = new List<string>();
        if (existing.NodeExecutionId != definition.NodeExecutionId) mismatches.Add(nameof(definition.NodeExecutionId));
        if (!string.Equals(existing.InputHash, definition.InputHash, StringComparison.Ordinal)) mismatches.Add(nameof(definition.InputHash));
        if (!string.Equals(existing.NodeType, definition.NodeType, StringComparison.Ordinal)) mismatches.Add(nameof(definition.NodeType));
        if (!string.Equals(existing.HandlerVersion, definition.HandlerVersion, StringComparison.Ordinal)) mismatches.Add(nameof(definition.HandlerVersion));
        if (existing.SchemaVersion != definition.SchemaVersion) mismatches.Add(nameof(definition.SchemaVersion));
        if (existing.NodeAttemptNo != definition.NodeAttemptNo) mismatches.Add(nameof(definition.NodeAttemptNo));
        ThrowDeterminismViolationIfAny(
            $"Node stable key {definition.RunAttemptId}/{definition.NodeKey}", mismatches);
    }

    private static void EnsureActionOperationContract(
        PersistedPreparedAction existing,
        ActionOperationDefinition definition)
    {
        var mismatches = new List<string>();
        if (existing.OperationId != definition.OperationId) mismatches.Add(nameof(definition.OperationId));
        if (!string.Equals(existing.InputHash, definition.InputHash, StringComparison.Ordinal)) mismatches.Add(nameof(definition.InputHash));
        if (!string.Equals(existing.ActionType, definition.ActionType, StringComparison.Ordinal)) mismatches.Add(nameof(definition.ActionType));
        if (existing.ReplayClass != definition.ReplayClass) mismatches.Add(nameof(definition.ReplayClass));
        if (!string.Equals(existing.HandlerVersion, definition.HandlerVersion, StringComparison.Ordinal)) mismatches.Add(nameof(definition.HandlerVersion));
        if (existing.SchemaVersion != definition.SchemaVersion) mismatches.Add(nameof(definition.SchemaVersion));
        if (!string.Equals(existing.InputRef, definition.InputRef, StringComparison.Ordinal)) mismatches.Add(nameof(definition.InputRef));
        ThrowDeterminismViolationIfAny(
            $"Action stable key {definition.NodeExecutionId}/{definition.ActionKey}", mismatches);
    }

    private void EnsureOperationWriterArtifactCompatibility(PersistedPreparedAction operation)
    {
        EnsureOperationWriterArtifactCompatibility(
            operation.DispatchCount,
            operation.PreparedWriterArtifactSchemaVersion,
            operation.PreparedWriterArtifactSha256,
            operation.DispatchWriterArtifactSchemaVersion,
            operation.DispatchWriterArtifactSha256);
    }

    private void EnsureOperationWriterArtifactCompatibility(
        PersistedOperation operation,
        bool requireWriterArtifactCompatibility = true)
    {
        EnsureOperationWriterArtifactCompatibility(
            operation.DispatchCount,
            operation.PreparedWriterArtifactSchemaVersion,
            operation.PreparedWriterArtifactSha256,
            operation.DispatchWriterArtifactSchemaVersion,
            operation.DispatchWriterArtifactSha256,
            requireWriterArtifactCompatibility);
    }

    private void EnsureOperationWriterArtifactCompatibility(
        int dispatchCount,
        short? preparedSchemaVersion,
        string? preparedSha256,
        short? dispatchSchemaVersion,
        string? dispatchSha256,
        bool requireWriterArtifactCompatibility = true)
    {
        if (dispatchCount is < 0 or > 1)
            throw new ActionJournalIntegrityException("Action operation contains an invalid dispatch count.");

        EnsureWriterArtifactCompatibility(
            preparedSchemaVersion,
            preparedSha256,
            "prepare",
            required: true,
            requireWriterArtifactCompatibility: requireWriterArtifactCompatibility);
        EnsureWriterArtifactCompatibility(
            dispatchSchemaVersion,
            dispatchSha256,
            "dispatch",
            required: dispatchCount == 1,
            requireWriterArtifactCompatibility: requireWriterArtifactCompatibility);
    }

    private void EnsureWriterArtifactCompatibility(
        short? schemaVersion,
        string? sha256,
        string phase,
        bool required,
        bool requireWriterArtifactCompatibility = true)
    {
        if (schemaVersion is null && sha256 is null)
        {
            if (required)
            {
                throw new ActionJournalIntegrityException(
                    $"Action operation does not contain immutable {phase} writer-artifact provenance.");
            }
            return;
        }

        if (schemaVersion is null || sha256 is null ||
            !AgentWriterArtifactIdentityProtocol.IsValid(
                new AgentWriterArtifactIdentity(schemaVersion.Value, sha256)))
        {
            throw new ActionJournalIntegrityException(
                $"Action operation contains invalid immutable {phase} writer-artifact provenance.");
        }
        if (!required)
        {
            throw new ActionJournalIntegrityException(
                $"Action operation contains unexpected immutable {phase} writer-artifact provenance.");
        }
        if (!requireWriterArtifactCompatibility)
            return;

        var source = new AgentWriterArtifactIdentity(schemaVersion!.Value, sha256!);
        var artifactPhase = phase switch
        {
            "prepare" => AgentWriterArtifactPhase.Prepare,
            "dispatch" => AgentWriterArtifactPhase.Dispatch,
            _ => throw new InvalidOperationException("Unknown action-operation writer-artifact phase.")
        };
        var decision = _writerArtifactCompatibilityPolicy.Evaluate(
            new CompatibilityEvaluationContext(
                source,
                _writerArtifactIdentity,
                artifactPhase,
                _timeProvider.GetUtcNow()));
        if (!decision.IsCompatible)
        {
            throw new ActionJournalVersionIncompatibilityException(
                $"Action operation {phase} writer-artifact compatibility was denied: {decision.Code}.");
        }
    }

    private static void ThrowDeterminismViolationIfAny(string stableKey, IReadOnlyCollection<string> mismatches)
    {
        if (mismatches.Count == 0) return;
        throw new ActionJournalDeterminismException(
            $"{stableKey} was reused with different durable frozen contract fields: {string.Join(", ", mismatches)}.");
    }

    private Task<T> ExecuteSerializableAsync<T>(
        Func<SqlConnection, SqlTransaction, Task<T>> action,
        CancellationToken cancellationToken) =>
        SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.ActionJournal,
            async retryCancellationToken =>
            {
                await using var connection = await OpenConnectionAsync(retryCancellationToken);
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                    IsolationLevel.Serializable, retryCancellationToken);
                try
                {
                    var result = await action(connection, transaction);
                    await transaction.CommitAsync(retryCancellationToken);
                    return result;
                }
                catch
                {
                    await TryRollbackAsync(transaction);
                    throw;
                }
            },
            cancellationToken);

    private async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task TryRollbackAsync(SqlTransaction transaction)
    {
        try
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // The transaction may already be rolled back by XACT_ABORT or a broken connection.
        }
        catch (SqlException)
        {
            // Preserve the original persistence exception.
        }
    }

    private static bool IsAllowedTransition(ActionOperationStatus current, ActionOperationStatus target) =>
        current switch
        {
            ActionOperationStatus.Prepared => target is ActionOperationStatus.Dispatched or ActionOperationStatus.Failed or ActionOperationStatus.ManualRecovery,
            ActionOperationStatus.Dispatched => target is ActionOperationStatus.Observed or ActionOperationStatus.Failed or ActionOperationStatus.ManualRecovery,
            ActionOperationStatus.Observed => target is ActionOperationStatus.Verified or ActionOperationStatus.Failed or ActionOperationStatus.ManualRecovery,
            ActionOperationStatus.Verified => target == ActionOperationStatus.ManualRecovery,
            _ => false
        };

    private static void ValidateTransitionForCurrentState(
        PersistedOperation current,
        ActionOperationTransition transition)
    {
        if (transition.TargetStatus == ActionOperationStatus.Observed && string.IsNullOrWhiteSpace(transition.OutputHash))
            throw new ArgumentException("Observed transition requires OutputHash.", nameof(transition));
        if (transition.TargetStatus != ActionOperationStatus.Verified) return;
        if (string.IsNullOrWhiteSpace(current.OutputHash))
            throw new ActionJournalTransitionException("Verified transition requires a durable Observed output.");
        if (string.IsNullOrWhiteSpace(transition.VerificationHash))
            throw new ArgumentException("Verified transition requires VerificationHash.", nameof(transition));
        if (transition.OutputHash is not null && !string.Equals(transition.OutputHash, current.OutputHash, StringComparison.Ordinal))
            throw new ActionJournalDeterminismException("Verified transition attempted to replace the Observed OutputHash.");
        if (transition.OutputRef is not null && !string.Equals(transition.OutputRef, current.OutputRef, StringComparison.Ordinal))
            throw new ActionJournalDeterminismException("Verified transition attempted to replace the Observed OutputRef.");
    }

    private static void EnsureIdempotentTransition(PersistedOperation current, ActionOperationTransition transition)
    {
        static void EqualIfSpecified(string? requested, string? persisted, string field)
        {
            if (requested is not null && !string.Equals(requested, persisted, StringComparison.Ordinal))
                throw new ActionJournalDeterminismException(
                    $"Idempotent {field} transition supplied a value different from the durable journal value.");
        }

        EqualIfSpecified(transition.ExternalIdentity, current.ExternalIdentity, nameof(transition.ExternalIdentity));
        EqualIfSpecified(transition.OutputHash, current.OutputHash, nameof(transition.OutputHash));
        EqualIfSpecified(transition.OutputRef, current.OutputRef, nameof(transition.OutputRef));
        EqualIfSpecified(transition.VerificationHash, current.VerificationHash, nameof(transition.VerificationHash));
        EqualIfSpecified(transition.VerificationRef, current.VerificationRef, nameof(transition.VerificationRef));
        EqualIfSpecified(transition.FailureClass, current.FailureClass, nameof(transition.FailureClass));
        EqualIfSpecified(transition.RetryDisposition, current.RetryDisposition, nameof(transition.RetryDisposition));
        EqualIfSpecified(transition.ErrorCode, current.ErrorCode, nameof(transition.ErrorCode));
        EqualIfSpecified(transition.ErrorRef, current.ErrorRef, nameof(transition.ErrorRef));
    }

    private static void ValidateTransitionPayload(ActionOperationTransition transition)
    {
        if (!Enum.IsDefined(transition.TargetStatus))
            throw new ArgumentOutOfRangeException(nameof(transition), "Unknown action operation status.");
        // ExternalIdentity is a durable dispatch/reattach identity. It must be frozen by the
        // Dispatched record and cannot first appear (or be replaced) by an Observed transition.
        if (transition.ExternalIdentity is not null && transition.TargetStatus != ActionOperationStatus.Dispatched)
            throw new ArgumentException("ExternalIdentity may only be supplied by a Dispatched transition.", nameof(transition));
        ValidateOptionalHash(transition.OutputHash, nameof(transition.OutputHash));
        ValidateOptionalHash(transition.VerificationHash, nameof(transition.VerificationHash));
        ValidateOptionalHash(transition.PayloadHash, nameof(transition.PayloadHash));
        ValidateLength(transition.ExternalIdentity, 512, nameof(transition.ExternalIdentity));
        ValidateLength(transition.OutputRef, 1024, nameof(transition.OutputRef));
        ValidateLength(transition.VerificationRef, 1024, nameof(transition.VerificationRef));
        ValidateLength(transition.FailureClass, 64, nameof(transition.FailureClass));
        ValidateLength(transition.RetryDisposition, 64, nameof(transition.RetryDisposition));
        ValidateLength(transition.ErrorCode, 128, nameof(transition.ErrorCode));
        ValidateLength(transition.ErrorRef, 1024, nameof(transition.ErrorRef));
        ValidateLength(transition.PublicSummary, 1000, nameof(transition.PublicSummary));
        ValidateLength(transition.PayloadRef, 1024, nameof(transition.PayloadRef));
    }

    private static void ValidateLease(ActionJournalLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty) throw new ArgumentException("JobId must not be empty.", nameof(lease));
        if (string.IsNullOrWhiteSpace(lease.LeaseOwner)) throw new ArgumentException("LeaseOwner is required.", nameof(lease));
        if (lease.LeaseOwner.Length > MaximumLeaseOwnerLength)
            throw new ArgumentOutOfRangeException(nameof(lease), $"LeaseOwner must not exceed {MaximumLeaseOwnerLength} characters.");
        ValidateWellFormedUtf16(lease.LeaseOwner, nameof(lease.LeaseOwner));
        if (lease.FencingToken < 0) throw new ArgumentOutOfRangeException(nameof(lease), "FencingToken must be non-negative.");
        ValidateRequiredLength(lease.WorkerVersion, MaximumVersionLength, nameof(lease.WorkerVersion));
        ValidateRequiredLength(lease.OrchestratorVersion, MaximumVersionLength, nameof(lease.OrchestratorVersion));
    }

    private static void EnsureRunAttemptCompatibility(
        ActionJournalLease lease,
        string minimumOrchestratorVersion,
        string minimumWorkerVersion)
    {
        EnsureProtocolAtLeast(lease.WorkerVersion, minimumWorkerVersion, "worker", lease.JobId);
        EnsureProtocolAtLeast(lease.OrchestratorVersion, minimumOrchestratorVersion, "orchestrator", lease.JobId);
    }

    private static void EnsureProtocolAtLeast(
        string current,
        string minimum,
        string component,
        Guid jobId)
    {
        if (!TryParseProtocolVersion(current, out var currentFamily, out var currentParts) ||
            !TryParseProtocolVersion(minimum, out var minimumFamily, out var minimumParts) ||
            !string.Equals(currentFamily, minimumFamily, StringComparison.Ordinal) ||
            CompareVersionParts(currentParts, minimumParts) < 0)
        {
            throw new ActionJournalVersionIncompatibilityException(
                $"Job {jobId} requires {component} protocol {minimum} or newer, but the current {component} protocol is {current}.");
        }
    }

    private static bool TryParseProtocolVersion(
        string value,
        out string family,
        out int[] parts)
    {
        family = string.Empty;
        parts = [];
        var marker = value.LastIndexOf("/v", StringComparison.Ordinal);
        if (marker <= 0 || marker + 2 >= value.Length) return false;
        family = value[..marker];
        var tokens = value[(marker + 2)..].Split('.', StringSplitOptions.None);
        if (tokens.Length == 0) return false;
        parts = new int[tokens.Length];
        for (var index = 0; index < tokens.Length; index++)
        {
            if (!int.TryParse(tokens[index], out parts[index]) || parts[index] < 0)
                return false;
        }
        return true;
    }

    private static int CompareVersionParts(IReadOnlyList<int> left, IReadOnlyList<int> right)
    {
        var count = Math.Max(left.Count, right.Count);
        for (var index = 0; index < count; index++)
        {
            var leftPart = index < left.Count ? left[index] : 0;
            var rightPart = index < right.Count ? right[index] : 0;
            var comparison = leftPart.CompareTo(rightPart);
            if (comparison != 0) return comparison;
        }
        return 0;
    }

    private static void ValidateRunAttempt(RunAttemptDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.RunAttemptId == Guid.Empty) throw new ArgumentException("RunAttemptId must not be empty.", nameof(definition));
        if (definition.RunId == Guid.Empty) throw new ArgumentException("RunId must not be empty.", nameof(definition));
        if (definition.AttemptNo <= 0) throw new ArgumentOutOfRangeException(nameof(definition), "AttemptNo must be positive.");
        ValidateHash(definition.InputHash, nameof(definition.InputHash));
        ValidateRequiredLength(definition.OrchestratorVersion, MaximumVersionLength, nameof(definition.OrchestratorVersion));
        ValidateRequiredLength(definition.MinimumWorkerVersion, MaximumVersionLength, nameof(definition.MinimumWorkerVersion));
        if (definition.JournalSchemaVersion <= 0)
            throw new ArgumentOutOfRangeException(nameof(definition), "JournalSchemaVersion must be positive.");
        if (definition.MaxRunDurationSeconds is < 1 or > MaximumRunDurationSeconds)
            throw new ArgumentOutOfRangeException(
                nameof(definition),
                $"MaxRunDurationSeconds must be between 1 and {MaximumRunDurationSeconds}.");
        var writerIdentity = definition.WriterArtifactSchemaVersion is short writerSchema &&
            definition.WriterArtifactSha256 is string writerSha
                ? new AgentWriterArtifactIdentity(writerSchema, writerSha)
                : null;
        if (!AgentWriterArtifactIdentityProtocol.IsValid(writerIdentity))
            throw new ArgumentException(
                "A positive current writer artifact schema and canonical lowercase SHA-256 are required.",
                nameof(definition));
    }

    private static void ValidateNode(NodeExecutionDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.NodeExecutionId == Guid.Empty) throw new ArgumentException("NodeExecutionId must not be empty.", nameof(definition));
        if (definition.RunAttemptId == Guid.Empty) throw new ArgumentException("RunAttemptId must not be empty.", nameof(definition));
        ValidateRequiredLength(definition.NodeKey, 1024, nameof(definition.NodeKey));
        ValidateRequiredLength(definition.NodeType, 100, nameof(definition.NodeType));
        ValidateHash(definition.InputHash, nameof(definition.InputHash));
        ValidateRequiredLength(definition.HandlerVersion, MaximumVersionLength, nameof(definition.HandlerVersion));
        if (definition.SchemaVersion <= 0) throw new ArgumentOutOfRangeException(nameof(definition), "SchemaVersion must be positive.");
        if (definition.NodeAttemptNo <= 0) throw new ArgumentOutOfRangeException(nameof(definition), "NodeAttemptNo must be positive.");
    }

    private static void ValidateAction(ActionOperationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.OperationId == Guid.Empty) throw new ArgumentException("OperationId must not be empty.", nameof(definition));
        if (definition.NodeExecutionId == Guid.Empty) throw new ArgumentException("NodeExecutionId must not be empty.", nameof(definition));
        ValidateRequiredLength(definition.ActionKey, 1024, nameof(definition.ActionKey));
        ValidateRequiredLength(definition.ActionType, 100, nameof(definition.ActionType));
        ValidateHash(definition.InputHash, nameof(definition.InputHash));
        ValidateLength(definition.InputRef, 1024, nameof(definition.InputRef));
        ValidateRequiredLength(definition.HandlerVersion, MaximumVersionLength, nameof(definition.HandlerVersion));
        if (!Enum.IsDefined(definition.ReplayClass)) throw new ArgumentOutOfRangeException(nameof(definition), "Unknown replay class.");
        if (definition.SchemaVersion <= 0) throw new ArgumentOutOfRangeException(nameof(definition), "SchemaVersion must be positive.");
    }

    private static string HashKey(string value) =>
        Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(value))).ToLowerInvariant();

    private static void ValidateHash(string value, string parameterName)
    {
        if (value.Length != 64 || value.Any(character => !((character is >= '0' and <= '9') || (character is >= 'a' and <= 'f'))))
            throw new ArgumentException("Hash values must be 64 lowercase hexadecimal characters.", parameterName);
    }

    private static void ValidateOptionalHash(string? value, string parameterName)
    {
        if (value is not null) ValidateHash(value, parameterName);
    }

    private static void ValidateRequiredLength(string value, int maximumLength, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Value is required.", parameterName);
        ValidateLength(value, maximumLength, parameterName);
    }

    private static void AddWriterArtifactIdentity(
        SqlCommand command,
        string phase,
        AgentWriterArtifactIdentity identity)
    {
        command.Parameters.Add(new SqlParameter(
            $"@{phase}WriterArtifactSchemaVersion",
            SqlDbType.SmallInt)
        {
            Value = identity.SchemaVersion
        });
        command.Parameters.Add(new SqlParameter(
            $"@{phase}WriterArtifactSha256",
            SqlDbType.Char,
            64)
        {
            Value = identity.Sha256
        });
    }

    private static void ValidateLength(string? value, int maximumLength, string parameterName)
    {
        if (value is null) return;
        if (value.Length > maximumLength)
            throw new ArgumentOutOfRangeException(parameterName, $"Value must not exceed {maximumLength} characters.");
        ValidateWellFormedUtf16(value, parameterName);
    }

    private static void ValidateWellFormedUtf16(string value, string parameterName)
    {
        if (!DurableTextEncoding.IsWellFormedUtf16(value))
            throw new ArgumentException("Value contains malformed UTF-16.", parameterName);
    }

    internal static string ValidatePersistedRequiredText(
        string value,
        int maximumLength,
        string entity,
        string field)
    {
        try
        {
            ValidateRequiredLength(value, maximumLength, field);
            return value;
        }
        catch (ArgumentException exception)
        {
            throw InvalidPersistedText(entity, field, exception);
        }
    }

    internal static string? ValidatePersistedOptionalText(
        string? value,
        int maximumLength,
        string entity,
        string field)
    {
        if (value is null) return null;
        try
        {
            ValidateLength(value, maximumLength, field);
            return value;
        }
        catch (ArgumentException exception)
        {
            throw InvalidPersistedText(entity, field, exception);
        }
    }

    internal static string ValidatePersistedHash(string value, string entity, string field)
    {
        try
        {
            ValidateHash(value, field);
            return value;
        }
        catch (ArgumentException exception)
        {
            throw InvalidPersistedText(entity, field, exception);
        }
    }

    internal static string? ValidatePersistedOptionalHash(string? value, string entity, string field) =>
        value is null ? null : ValidatePersistedHash(value, entity, field);

    internal static TEnum ValidatePersistedEnum<TEnum>(TEnum value, string entity, string field)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(typeof(TEnum), value))
            throw new ActionJournalIntegrityException(
                $"Persisted {entity} contains invalid {field} enum value.");
        return value;
    }

    internal static int ValidatePersistedInt32Range(
        int value,
        int minimum,
        int maximum,
        string entity,
        string field)
    {
        if (value < minimum || value > maximum)
            throw new ActionJournalIntegrityException(
                $"Persisted {entity} contains invalid {field} integer value.");
        return value;
    }

    internal static int AdvancePersistedEventSequence(int value, string entity)
    {
        ValidatePersistedInt32Range(
            value, 1, int.MaxValue, entity, nameof(ActionOperationHandle.EventSequence));
        if (value == int.MaxValue)
            throw new ActionJournalIntegrityException(
                $"Persisted {entity} cannot advance {nameof(ActionOperationHandle.EventSequence)} because its capacity is exhausted.");
        return value + 1;
    }

    private static ActionJournalIntegrityException InvalidPersistedText(
        string entity,
        string field,
        ArgumentException innerException) =>
        new($"Persisted {entity} contains invalid {field} text.", innerException);

    private async Task ValidateChildMutationRunAttemptWriterArtifactAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ActionJournalLease lease,
        SqlServerActionJournalChildMutationCommandKind kind,
        Guid stableId,
        bool requireWriterArtifactCompatibility,
        CancellationToken cancellationToken)
    {
        await using var command = CreateChildMutationCommand(connection, transaction, lease, kind);
        var parameterName = kind switch
        {
            SqlServerActionJournalChildMutationCommandKind.ValidateNodeRunAttemptWriterArtifact => "@RunAttemptId",
            SqlServerActionJournalChildMutationCommandKind.ValidateActionNodeRunAttemptWriterArtifact => "@NodeExecutionId",
            SqlServerActionJournalChildMutationCommandKind.ValidateActionOperationRunAttemptWriterArtifact => "@OperationId",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown child run-attempt validation command kind.")
        };
        command.Parameters.Add(new SqlParameter(parameterName, SqlDbType.UniqueIdentifier) { Value = stableId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw LeaseRejected(lease, "validate the child mutation run attempt");

        EnsureRunAttemptWriterArtifactCompatibility(
            reader.IsDBNull(0) ? null : reader.GetInt16(0),
            GetNullableString(reader, 1),
            requireWriterArtifactCompatibility);
    }

    internal static SqlCommand CreateChildMutationCommand(
        SqlConnection connection,
        SqlTransaction? transaction,
        ActionJournalLease lease,
        SqlServerActionJournalChildMutationCommandKind kind)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = GetChildMutationCommandText(kind);
        AddLeaseParameters(command, lease);
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt)
        {
            Value = (byte)RunAttemptStatus.Running
        });
        return command;
    }

    private static string GetChildMutationCommandText(
        SqlServerActionJournalChildMutationCommandKind kind) => kind switch
        {
            SqlServerActionJournalChildMutationCommandKind.ValidateNodeRunAttemptWriterArtifact => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256
            FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE r.RunAttemptId = @RunAttemptId
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.PrepareNodeSelectById => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT n.NodeExecutionId, n.RunAttemptId, n.NodeKey, n.Status, n.InputHash,
                   n.NodeType, n.HandlerVersion, n.SchemaVersion, n.NodeAttemptNo
            FROM agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE n.NodeExecutionId = @NodeExecutionId
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.PrepareNodeSelectByStableKey => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT n.NodeExecutionId, n.RunAttemptId, n.NodeKey, n.Status, n.InputHash,
                   n.NodeType, n.HandlerVersion, n.SchemaVersion, n.NodeAttemptNo
            FROM agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentNodeExecutions_KeyHash))
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE n.RunAttemptId = @RunAttemptId
              AND n.NodeKeyHash = @NodeKeyHash
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.PrepareNodeInsert => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            INSERT agent.AgentNodeExecutions
            (
                NodeExecutionId, RunAttemptId, NodeKey, NodeKeyHash, NodeType, NodeAttemptNo,
                Status, InputHash, InputRef, OutputHash, OutputRef, HandlerVersion, SchemaVersion,
                LastFencingToken, PreparedAt, StartedAt, VerifiedAt, FailedAt
            )
            OUTPUT inserted.NodeExecutionId, inserted.RunAttemptId, inserted.NodeKey, inserted.Status
            SELECT @NodeExecutionId, r.RunAttemptId, @NodeKey, @NodeKeyHash, @NodeType, @NodeAttemptNo,
                   0, @InputHash, NULL, NULL, NULL, @HandlerVersion, @SchemaVersion,
                   j.FencingToken, @Now, NULL, NULL, NULL
            FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE r.RunAttemptId = @RunAttemptId
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.ValidateActionNodeRunAttemptWriterArtifact => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256
            FROM agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE n.NodeExecutionId = @NodeExecutionId
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.PrepareActionSelectById => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT o.OperationId, o.NodeExecutionId, o.ActionKey, o.Status,
                   o.DispatchCount, o.EventSequence, o.InputHash, o.ActionType,
                   o.ReplayClass, o.HandlerVersion, o.SchemaVersion, o.InputRef,
                   o.PreparedWriterArtifactSchemaVersion, o.PreparedWriterArtifactSha256,
                   o.DispatchWriterArtifactSchemaVersion, o.DispatchWriterArtifactSha256
            FROM agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentActionOperations))
            INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
                ON n.NodeExecutionId = o.NodeExecutionId
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE o.OperationId = @OperationId
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.PrepareActionSelectByStableKey => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT o.OperationId, o.NodeExecutionId, o.ActionKey, o.Status,
                   o.DispatchCount, o.EventSequence, o.InputHash, o.ActionType,
                   o.ReplayClass, o.HandlerVersion, o.SchemaVersion, o.InputRef,
                   o.PreparedWriterArtifactSchemaVersion, o.PreparedWriterArtifactSha256,
                   o.DispatchWriterArtifactSchemaVersion, o.DispatchWriterArtifactSha256
            FROM agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentActionOperations_ActionKey))
            INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
                ON n.NodeExecutionId = o.NodeExecutionId
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE o.NodeExecutionId = @NodeExecutionId
              AND o.ActionKeyHash = @ActionKeyHash
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.PrepareActionInsert => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            INSERT agent.AgentActionOperations
            (
                OperationId, NodeExecutionId, ActionKey, ActionKeyHash, ActionType, Status,
                ReplayClass, InputHash, InputRef, DispatchCount, EventSequence, ExternalIdentity,
                OutputHash, OutputRef, VerificationHash, VerificationRef, FailureClass,
                RetryDisposition, ErrorCode, ErrorRef, WorkerVersion, HandlerVersion, SchemaVersion,
                PreparedWriterArtifactSchemaVersion, PreparedWriterArtifactSha256,
                DispatchWriterArtifactSchemaVersion, DispatchWriterArtifactSha256,
                LastLeaseOwner, LastFencingToken, PreparedAt, DispatchedAt, ObservedAt, VerifiedAt, FailedAt
            )
            OUTPUT inserted.OperationId, inserted.NodeExecutionId, inserted.Status,
                   inserted.DispatchCount, inserted.EventSequence
            SELECT @OperationId, n.NodeExecutionId, @ActionKey, @ActionKeyHash, @ActionType, 0,
                   @ReplayClass, @InputHash, @InputRef, 0, 1, NULL,
                   NULL, NULL, NULL, NULL, NULL,
                   NULL, NULL, NULL, @WorkerVersion, @HandlerVersion, @SchemaVersion,
                   @PreparedWriterArtifactSchemaVersion, @PreparedWriterArtifactSha256, NULL, NULL,
                   j.LeaseOwner, j.FencingToken, @Now, NULL, NULL, NULL, NULL
            FROM agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE n.NodeExecutionId = @NodeExecutionId
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.ValidateActionOperationRunAttemptWriterArtifact => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256
            FROM agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentActionOperations))
            INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
                ON n.NodeExecutionId = o.NodeExecutionId
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE o.OperationId = @OperationId
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.TransitionActionSelect => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT o.NodeExecutionId, o.Status, o.DispatchCount, o.EventSequence,
                   o.ExternalIdentity, o.OutputHash, o.OutputRef,
                   o.VerificationHash, o.VerificationRef,
                   o.FailureClass, o.RetryDisposition, o.ErrorCode, o.ErrorRef,
                   o.PreparedWriterArtifactSchemaVersion, o.PreparedWriterArtifactSha256,
                   o.DispatchWriterArtifactSchemaVersion, o.DispatchWriterArtifactSha256
            FROM agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentActionOperations))
            INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
                ON n.NodeExecutionId = o.NodeExecutionId
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE o.OperationId = @OperationId
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.AssertActionPhysicalDispatchAllowed => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            IF EXISTS
            (
                SELECT 1
                FROM agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentActionOperations))
                INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
                    ON n.NodeExecutionId = o.NodeExecutionId
                INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                    ON r.RunAttemptId = n.RunAttemptId
                INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                    ON j.JobId = r.JobId
                WHERE o.OperationId = @OperationId
                  AND o.Status = 1
                  AND r.Status = @Running
                  AND r.DeadlineAt <= @Now
                  AND j.JobId = @JobId
                  AND j.LeaseOwner = @LeaseOwner
                  AND j.FencingToken = @FencingToken
                  AND j.LeaseExpiresAt > @Now
            )
                THROW 51046, 'Cannot dispatch a physical action after the durable run-attempt deadline.', 1;

            SELECT CAST(1 AS bit)
            FROM agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentActionOperations))
            INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
                ON n.NodeExecutionId = o.NodeExecutionId
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE o.OperationId = @OperationId
              AND o.Status = 1
              AND r.Status = @Running
              AND r.DeadlineAt > @Now
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.TransitionActionUpdate => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            IF @TargetStatus = 1 AND EXISTS
            (
                SELECT 1
                FROM agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentActionOperations))
                INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
                    ON n.NodeExecutionId = o.NodeExecutionId
                INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                    ON r.RunAttemptId = n.RunAttemptId
                INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                    ON j.JobId = r.JobId
                WHERE o.OperationId = @OperationId
                  AND o.Status = @ExpectedStatus
                  AND r.Status = @Running
                  AND r.DeadlineAt <= @Now
                  AND j.JobId = @JobId
                  AND j.LeaseOwner = @LeaseOwner
                  AND j.FencingToken = @FencingToken
                  AND j.LeaseExpiresAt > @Now
            )
                THROW 51046, 'Cannot dispatch a physical action after the durable run-attempt deadline.', 1;

            UPDATE o WITH (UPDLOCK, ROWLOCK)
            SET Status = @TargetStatus,
                DispatchCount = CASE WHEN @TargetStatus = 1 THEN o.DispatchCount + 1 ELSE o.DispatchCount END,
                EventSequence = @NextEventSequence,
                ExternalIdentity = CASE WHEN @TargetStatus = 1 THEN COALESCE(@ExternalIdentity, o.ExternalIdentity) ELSE o.ExternalIdentity END,
                DispatchWriterArtifactSchemaVersion = CASE
                    WHEN @TargetStatus = 1 THEN @DispatchWriterArtifactSchemaVersion
                    ELSE o.DispatchWriterArtifactSchemaVersion
                END,
                DispatchWriterArtifactSha256 = CASE
                    WHEN @TargetStatus = 1 THEN @DispatchWriterArtifactSha256
                    ELSE o.DispatchWriterArtifactSha256
                END,
                OutputHash = CASE WHEN @TargetStatus = 2 THEN @OutputHash ELSE o.OutputHash END,
                OutputRef = CASE WHEN @TargetStatus = 2 THEN @OutputRef ELSE o.OutputRef END,
                VerificationHash = CASE WHEN @TargetStatus = 3 THEN @VerificationHash ELSE o.VerificationHash END,
                VerificationRef = CASE WHEN @TargetStatus = 3 THEN @VerificationRef ELSE o.VerificationRef END,
                FailureClass = CASE WHEN @TargetStatus IN (4, 5) THEN @FailureClass ELSE o.FailureClass END,
                RetryDisposition = CASE WHEN @TargetStatus IN (4, 5) THEN @RetryDisposition ELSE o.RetryDisposition END,
                ErrorCode = CASE WHEN @TargetStatus IN (4, 5) THEN @ErrorCode ELSE o.ErrorCode END,
                ErrorRef = CASE WHEN @TargetStatus IN (4, 5) THEN @ErrorRef ELSE o.ErrorRef END,
                WorkerVersion = @WorkerVersion,
                LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken,
                DispatchedAt = CASE WHEN @TargetStatus = 1 THEN @Now ELSE o.DispatchedAt END,
                ObservedAt = CASE WHEN @TargetStatus = 2 THEN @Now ELSE o.ObservedAt END,
                VerifiedAt = CASE WHEN @TargetStatus = 3 THEN @Now ELSE o.VerifiedAt END,
                FailedAt = CASE WHEN @TargetStatus IN (4, 5) THEN @Now ELSE o.FailedAt END
            OUTPUT inserted.OperationId, inserted.NodeExecutionId, inserted.Status,
                   inserted.DispatchCount, inserted.EventSequence
            FROM agent.AgentActionOperations AS o
            INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
                ON n.NodeExecutionId = o.NodeExecutionId
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE o.OperationId = @OperationId
              AND o.Status = @ExpectedStatus
              AND r.Status = @Running
              AND (@TargetStatus <> 1 OR r.DeadlineAt > @Now)
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            SqlServerActionJournalChildMutationCommandKind.AppendActionEvent => """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            INSERT agent.AgentActionOperationEvents
            (
                JobId, RunAttemptId, NodeExecutionId, OperationId, OperationSequence,
                EventType, FromStatus, ToStatus, PublicSummary, PayloadHash, PayloadRef,
                WorkerId, WorkerVersion, FencingToken, CreatedAt
            )
            SELECT j.JobId, r.RunAttemptId, n.NodeExecutionId, o.OperationId, @OperationSequence,
                   @EventType, @FromStatus, @ToStatus, @PublicSummary, @PayloadHash, @PayloadRef,
                   @LeaseOwner, @WorkerVersion, @FencingToken, @Now
            FROM agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentActionOperations))
            INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentNodeExecutions))
                ON n.NodeExecutionId = o.NodeExecutionId
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)
                ON j.JobId = r.JobId
            WHERE o.OperationId = @OperationId
              AND o.EventSequence = @OperationSequence
              AND o.Status = @ToStatus
              AND r.Status = @Running
              AND j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now;
            """,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown child mutation SQL command kind.")
        };

    private static void AddLeaseParameters(SqlCommand command, ActionJournalLease lease)
    {
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, MaximumLeaseOwnerLength) { Value = lease.LeaseOwner });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });
        command.Parameters.Add(new SqlParameter("@WorkerVersion", SqlDbType.NVarChar, MaximumVersionLength) { Value = lease.WorkerVersion });
    }

    private void AddRunAttemptParameters(SqlCommand command, RunAttemptDefinition definition)
    {
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = definition.RunAttemptId });
        command.Parameters.Add(new SqlParameter("@AttemptNo", SqlDbType.Int) { Value = definition.AttemptNo });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = definition.RunId });
        command.Parameters.Add(new SqlParameter("@InputHash", SqlDbType.Char, 64) { Value = definition.InputHash });
        command.Parameters.Add(new SqlParameter("@OrchestratorVersion", SqlDbType.NVarChar, 64) { Value = definition.OrchestratorVersion });
        command.Parameters.Add(new SqlParameter("@MinimumWorkerVersion", SqlDbType.NVarChar, 64) { Value = definition.MinimumWorkerVersion });
        command.Parameters.Add(new SqlParameter("@JournalSchemaVersion", SqlDbType.SmallInt) { Value = definition.JournalSchemaVersion });
        command.Parameters.Add(new SqlParameter("@MaxRunDurationSeconds", SqlDbType.Int) { Value = definition.MaxRunDurationSeconds });
        command.Parameters.Add(new SqlParameter("@WriterArtifactSchemaVersion", SqlDbType.SmallInt)
        {
            Value = _writerArtifactIdentity.SchemaVersion
        });
        command.Parameters.Add(new SqlParameter("@WriterArtifactSha256", SqlDbType.Char, 64)
        {
            Value = _writerArtifactIdentity.Sha256
        });
    }

    private static void AddNodeParameters(SqlCommand command, NodeExecutionDefinition definition, string nodeKeyHash)
    {
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier) { Value = definition.NodeExecutionId });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = definition.RunAttemptId });
        command.Parameters.Add(new SqlParameter("@NodeKey", SqlDbType.NVarChar, 1024) { Value = definition.NodeKey });
        command.Parameters.Add(new SqlParameter("@NodeKeyHash", SqlDbType.Char, 64) { Value = nodeKeyHash });
        command.Parameters.Add(new SqlParameter("@NodeType", SqlDbType.NVarChar, 100) { Value = definition.NodeType });
        command.Parameters.Add(new SqlParameter("@NodeAttemptNo", SqlDbType.Int) { Value = definition.NodeAttemptNo });
        command.Parameters.Add(new SqlParameter("@InputHash", SqlDbType.Char, 64) { Value = definition.InputHash });
        command.Parameters.Add(new SqlParameter("@HandlerVersion", SqlDbType.NVarChar, 64) { Value = definition.HandlerVersion });
        command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt) { Value = definition.SchemaVersion });
    }

    private static void AddActionParameters(SqlCommand command, ActionOperationDefinition definition, string actionKeyHash)
    {
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId });
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier) { Value = definition.NodeExecutionId });
        command.Parameters.Add(new SqlParameter("@ActionKey", SqlDbType.NVarChar, 1024) { Value = definition.ActionKey });
        command.Parameters.Add(new SqlParameter("@ActionKeyHash", SqlDbType.Char, 64) { Value = actionKeyHash });
        command.Parameters.Add(new SqlParameter("@ActionType", SqlDbType.NVarChar, 100) { Value = definition.ActionType });
        command.Parameters.Add(new SqlParameter("@ReplayClass", SqlDbType.TinyInt) { Value = (byte)definition.ReplayClass });
        command.Parameters.Add(new SqlParameter("@InputHash", SqlDbType.Char, 64) { Value = definition.InputHash });
        AddNullableString(command, "@InputRef", 1024, definition.InputRef);
        command.Parameters.Add(new SqlParameter("@HandlerVersion", SqlDbType.NVarChar, 64) { Value = definition.HandlerVersion });
        command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt) { Value = definition.SchemaVersion });
    }

    private static void AddTransitionParameters(SqlCommand command, ActionOperationTransition transition)
    {
        command.Parameters.Add(new SqlParameter("@TargetStatus", SqlDbType.TinyInt) { Value = (byte)transition.TargetStatus });
        AddNullableString(command, "@ExternalIdentity", 512, transition.ExternalIdentity);
        AddNullableString(command, "@OutputHash", 64, transition.OutputHash, SqlDbType.Char);
        AddNullableString(command, "@OutputRef", 1024, transition.OutputRef);
        AddNullableString(command, "@VerificationHash", 64, transition.VerificationHash, SqlDbType.Char);
        AddNullableString(command, "@VerificationRef", 1024, transition.VerificationRef);
        AddNullableString(command, "@FailureClass", 64, transition.FailureClass);
        AddNullableString(command, "@RetryDisposition", 64, transition.RetryDisposition);
        AddNullableString(command, "@ErrorCode", 128, transition.ErrorCode);
        AddNullableString(command, "@ErrorRef", 1024, transition.ErrorRef);
    }

    private static void ValidateTerminalRunAttemptStatus(RunAttemptStatus status, string parameterName)
    {
        if (!Enum.IsDefined(status) || status == RunAttemptStatus.Running)
            throw new ArgumentOutOfRangeException(parameterName, "Run attempts may only finalize to a terminal status.");
    }

    private static void AddNullableString(
        SqlCommand command,
        string name,
        int length,
        string? value,
        SqlDbType type = SqlDbType.NVarChar) =>
        command.Parameters.Add(new SqlParameter(name, type, length) { Value = value is null ? DBNull.Value : value });

    private static string? GetNullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static ActionJournalLeaseRejectedException LeaseRejected(ActionJournalLease lease, string operation) =>
        new($"Action journal rejected {operation}: AgentJobs lease is missing, expired, owned by another worker, or fenced by a newer token " +
            $"for job {lease.JobId} (owner '{lease.LeaseOwner}', token {lease.FencingToken}).");

    private sealed record PersistedRunAttempt(
        Guid RunAttemptId,
        Guid JobId,
        int AttemptNo,
        Guid RunId,
        RunAttemptStatus Status,
        string InputHash,
        string OrchestratorVersion,
        string MinimumWorkerVersion,
        short JournalSchemaVersion,
        short? WriterArtifactSchemaVersion,
        string? WriterArtifactSha256,
        RunAttemptStatus? FinalizationTargetStatus)
    {
        public RunAttemptHandle ToHandle() =>
            new(RunAttemptId, JobId, AttemptNo, RunId, Status, FinalizationTargetStatus);
    }

    private sealed record RunFinalizationOperation(
        Guid OperationId,
        ActionOperationStatus Status,
        int EventSequence,
        string? FailureClass,
        string? ErrorCode);

    private sealed record PersistedNodeExecution(
        Guid NodeExecutionId,
        Guid RunAttemptId,
        string NodeKey,
        NodeExecutionStatus Status,
        string InputHash,
        string NodeType,
        string HandlerVersion,
        short SchemaVersion,
        int NodeAttemptNo)
    {
        public NodeExecutionHandle ToHandle() =>
            new(NodeExecutionId, RunAttemptId, NodeKey, Status);
    }

    private sealed record PersistedPreparedAction(
        Guid OperationId,
        Guid NodeExecutionId,
        string ActionKey,
        ActionOperationStatus Status,
        int DispatchCount,
        int EventSequence,
        string InputHash,
        string ActionType,
        ActionReplayClass ReplayClass,
        string HandlerVersion,
        short SchemaVersion,
        string? InputRef,
        short? PreparedWriterArtifactSchemaVersion,
        string? PreparedWriterArtifactSha256,
        short? DispatchWriterArtifactSchemaVersion,
        string? DispatchWriterArtifactSha256)
    {
        public ActionOperationHandle ToHandle() =>
            new(OperationId, NodeExecutionId, Status, DispatchCount, EventSequence);
    }

    private sealed record PersistedOperation(
        Guid NodeExecutionId,
        ActionOperationStatus Status,
        int DispatchCount,
        int EventSequence,
        string? ExternalIdentity,
        string? OutputHash,
        string? OutputRef,
        string? VerificationHash,
        string? VerificationRef,
        string? FailureClass,
        string? RetryDisposition,
        string? ErrorCode,
        string? ErrorRef,
        short? PreparedWriterArtifactSchemaVersion,
        string? PreparedWriterArtifactSha256,
        short? DispatchWriterArtifactSchemaVersion,
        string? DispatchWriterArtifactSha256)
    {
        public static PersistedOperation Read(SqlDataReader reader, Guid operationId)
        {
            var entity = $"action operation {operationId}";
            return new PersistedOperation(
                reader.GetGuid(0),
                ValidatePersistedEnum(
                    (ActionOperationStatus)reader.GetByte(1), entity, nameof(Status)),
                ValidatePersistedInt32Range(
                    reader.GetInt32(2), 0, 1, entity, nameof(DispatchCount)),
                ValidatePersistedInt32Range(
                    reader.GetInt32(3), 1, int.MaxValue, entity, nameof(EventSequence)),
                ValidatePersistedOptionalText(
                    GetNullableString(reader, 4), 512, entity, nameof(ExternalIdentity)),
                ValidatePersistedOptionalHash(GetNullableString(reader, 5), entity, nameof(OutputHash)),
                ValidatePersistedOptionalText(
                    GetNullableString(reader, 6), 1024, entity, nameof(OutputRef)),
                ValidatePersistedOptionalHash(GetNullableString(reader, 7), entity, nameof(VerificationHash)),
                ValidatePersistedOptionalText(
                    GetNullableString(reader, 8), 1024, entity, nameof(VerificationRef)),
                ValidatePersistedOptionalText(
                    GetNullableString(reader, 9), 64, entity, nameof(FailureClass)),
                ValidatePersistedOptionalText(
                    GetNullableString(reader, 10), 64, entity, nameof(RetryDisposition)),
                ValidatePersistedOptionalText(
                    GetNullableString(reader, 11), 128, entity, nameof(ErrorCode)),
                ValidatePersistedOptionalText(
                    GetNullableString(reader, 12), 1024, entity, nameof(ErrorRef)),
                reader.IsDBNull(13) ? null : reader.GetInt16(13),
                ValidatePersistedOptionalHash(
                    GetNullableString(reader, 14), entity, nameof(PreparedWriterArtifactSha256)),
                reader.IsDBNull(15) ? null : reader.GetInt16(15),
                ValidatePersistedOptionalHash(
                    GetNullableString(reader, 16), entity, nameof(DispatchWriterArtifactSha256)));
        }

        public ActionOperationHandle ToHandle(Guid operationId) =>
            new(operationId, NodeExecutionId, Status, DispatchCount, EventSequence);
    }
}
