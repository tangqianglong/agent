using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

/// <summary>
/// SQL Server persistence boundary for durable LLM operations. Every method validates and locks the
/// current AgentJobs lease/fence and the Running run attempt before reading state that can influence
/// a provider side effect or mutating durable state.
/// </summary>
public sealed class SqlServerLlmOperationStore(string connectionString) : ILlmOperationStore, ILlmRunFinalizationStore
{
    private const string StructuredOutputUnsupportedCode = "structured_output_unsupported";
    private const string FinalizationFailureClass = "run_finalization";
    private const string FinalizationPreparedErrorCode = "run_attempt_finalized_before_llm_dispatch";
    private const string FinalizationDispatchErrorCode = "run_attempt_finalized_before_llm_observation";
    private const string FinalizationDispatchedReasonCode = "run_attempt_finalized_with_incomplete_llm_dispatch";
    private const string FinalizationRawObservedReasonCode = "run_attempt_finalized_before_llm_verification";
    private const string RecoverableHandlerVersion = "semantic-kernel-json/v10";
    private const string RequestBufferAdmissionFailureClass = "local_request_buffer_admission";
    private const string RequestBufferUnavailableErrorCode = "request_buffer_unavailable";
    private const string RequestBodyLimitFailureClass = "local_request_body_limit";
    private const string RequestBodyTooLargeErrorCode = "request_body_too_large";
    private const int MaximumLeaseOwnerLength = 200;
    private const int MaximumLogicalKeyLength = 400;
    private const int MaximumActionTypeLength = 128;
    private const int MaximumVersionLength = 128;
    private const int MaximumContractIdLength = 256;
    private const int MaximumModelIdLength = 256;
    private const int MaximumFailureClassLength = 128;
    private const int MaximumErrorCodeLength = 256;
    private const int MaximumReasonCodeLength = 256;
    private const int LlmDispatchDeadlineExceededSqlErrorNumber = 51045;

    private readonly string _connectionString = !string.IsNullOrWhiteSpace(connectionString)
        ? connectionString
        : throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));

    public bool IsDurable => true;

    public Task<RunAttemptLlmOperationConvergence> ConvergeRunAttemptLlmOperationsAsync(
        ActionJournalLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default)
    {
        ValidateFinalizationLease(lease);
        if (runAttemptId == Guid.Empty)
            throw new ArgumentException("RunAttemptId must not be empty.", nameof(runAttemptId));

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            var runAttempt = await LoadFinalizingRunAttemptAsync(
                connection,
                transaction,
                lease,
                runAttemptId,
                cancellationToken);
            var operations = await LoadOperationsForRunAttemptAsync(
                connection,
                transaction,
                runAttemptId,
                cancellationToken);
            var snapshots = new List<(PersistedOperation Operation, IReadOnlyList<PersistedDispatch> Dispatches)>(operations.Count);
            foreach (var operation in operations)
            {
                var dispatches = await LoadDispatchesAsync(
                    connection,
                    transaction,
                    operation.OperationId,
                    cancellationToken);
                ValidateOperationIntegrity(operation, dispatches);
                snapshots.Add((operation, dispatches));
            }

            if (runAttempt.Status != RunAttemptStatus.Running)
            {
                EnsureTerminalFinalizationTarget(runAttempt);
                EnsureTerminalRunAttemptLlmInvariant(runAttempt.Status, snapshots, runAttemptId);
                return BuildExistingConvergence(snapshots);
            }
            if (runAttempt.FinalizationTargetStatus is null)
            {
                throw new ActionJournalTransitionException(
                    $"Run attempt {runAttemptId} must freeze a finalization target before LLM operations can converge.");
            }

            var preparedFailed = 0;
            var dispatchedManualRecovery = 0;
            var rawObservedManualRecovery = 0;
            var existingFinalizationFailure = CountExistingFinalizationFailures(snapshots);
            var existingManualRecovery = snapshots.Count(item =>
                item.Operation.Status == LlmOperationStatus.ManualRecovery);

            foreach (var (operation, dispatches) in snapshots)
            {
                switch (operation.Status)
                {
                    case LlmOperationStatus.Prepared:
                        await FailPreparedDuringFinalizationAsync(
                            connection,
                            transaction,
                            lease,
                            runAttemptId,
                            operation.OperationId,
                            cancellationToken);
                        preparedFailed++;
                        break;
                    case LlmOperationStatus.Dispatched:
                        var latest = dispatches.LastOrDefault()
                            ?? throw Integrity(operation, "is Dispatched without an authorized provider attempt");
                        if (latest.Status == LlmDispatchStatus.Authorized)
                        {
                            await MarkAuthorizedDispatchIndeterminateDuringFinalizationAsync(
                                connection,
                                transaction,
                                lease,
                                runAttemptId,
                                operation.OperationId,
                                latest.DispatchNo,
                                cancellationToken);
                        }
                        await MarkOperationManualRecoveryDuringFinalizationAsync(
                            connection,
                            transaction,
                            lease,
                            runAttemptId,
                            operation.OperationId,
                            LlmOperationStatus.Dispatched,
                            FinalizationDispatchedReasonCode,
                            cancellationToken);
                        dispatchedManualRecovery++;
                        break;
                    case LlmOperationStatus.RawObserved:
                        await MarkOperationManualRecoveryDuringFinalizationAsync(
                            connection,
                            transaction,
                            lease,
                            runAttemptId,
                            operation.OperationId,
                            LlmOperationStatus.RawObserved,
                            FinalizationRawObservedReasonCode,
                            cancellationToken);
                        rawObservedManualRecovery++;
                        break;
                }
            }

            var convergedOperations = await LoadOperationsForRunAttemptAsync(
                connection,
                transaction,
                runAttemptId,
                cancellationToken);
            var convergedSnapshots = new List<(PersistedOperation Operation, IReadOnlyList<PersistedDispatch> Dispatches)>(convergedOperations.Count);
            foreach (var operation in convergedOperations)
            {
                var dispatches = await LoadDispatchesAsync(
                    connection,
                    transaction,
                    operation.OperationId,
                    cancellationToken);
                ValidateOperationIntegrity(operation, dispatches);
                convergedSnapshots.Add((operation, dispatches));
            }
            EnsureTerminalRunAttemptLlmInvariant(
                runAttempt.FinalizationTargetStatus.Value,
                convergedSnapshots,
                runAttemptId,
                runAttemptIsTerminal: false);

            return new RunAttemptLlmOperationConvergence(
                preparedFailed,
                dispatchedManualRecovery,
                rawObservedManualRecovery,
                existingFinalizationFailure,
                existingManualRecovery);
        }, cancellationToken);
    }

    public Task<LlmOperationSnapshot?> GetByLogicalKeyAsync(
        AgentJournalExecutionLease lease,
        string nodeKey,
        string actionKey,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateIdentityComponent(nodeKey, MaximumLogicalKeyLength, nameof(nodeKey));
        ValidateIdentityComponent(actionKey, MaximumLogicalKeyLength, nameof(actionKey));

        return ExecuteSerializableAsync<LlmOperationSnapshot?>(async (connection, transaction) =>
        {
            var budget = await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var operation = await LoadOperationByLogicalKeyAsync(
                connection, transaction, lease.RunAttemptId, nodeKey, actionKey, cancellationToken);
            if (operation is null) return null;

            EnsureFrozenBudget(lease, budget, operation.OperationId);
            return await LoadAndValidateSnapshotAsync(connection, transaction, operation, cancellationToken);
        }, cancellationToken);
    }

    public Task<LlmOperationSnapshot> GetAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateOperationId(operationId);

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            var budget = await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var operation = await LoadOperationByIdAsync(
                connection, transaction, operationId, cancellationToken)
                ?? throw new DurableOperationIntegrityException(
                    $"Durable LLM operation {operationId} does not exist.");
            EnsureOperationBelongsToLease(operation, lease);
            EnsureFrozenBudget(lease, budget, operation.OperationId);
            return await LoadAndValidateSnapshotAsync(connection, transaction, operation, cancellationToken);
        }, cancellationToken);
    }

    public Task<LlmOperationSnapshot> GetOrPrepareAsync(
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateDefinition(lease, definition);
        var nodeKeyHash = ComputeHash(definition.NodeKey);
        var actionKeyHash = ComputeHash(definition.ActionKey);

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            var budget = await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            budget = await FreezeBudgetAsync(connection, transaction, lease, budget, cancellationToken);

            var byLogicalKey = await LoadOperationByLogicalKeyAsync(
                connection, transaction, lease.RunAttemptId,
                definition.NodeKey, definition.ActionKey, cancellationToken);
            if (byLogicalKey is not null)
            {
                await EnsureNoLogicalHashCollisionAsync(
                    connection, transaction, lease.RunAttemptId,
                    definition.NodeKey, definition.ActionKey,
                    nodeKeyHash, actionKeyHash, cancellationToken);
                var snapshot = await LoadAndValidateSnapshotAsync(
                    connection, transaction, byLogicalKey, cancellationToken);
                EnsureFrozenContract(byLogicalKey, definition);
                EnsureFrozenBudget(lease, budget, byLogicalKey.OperationId);
                return snapshot;
            }

            var byOperationId = await LoadOperationByIdAsync(
                connection, transaction, definition.OperationId, cancellationToken);
            if (byOperationId is not null)
            {
                await LoadAndValidateSnapshotAsync(connection, transaction, byOperationId, cancellationToken);
                throw new DurableOperationIntegrityException(
                    $"OperationId {definition.OperationId} is already mapped to logical key " +
                    $"({byOperationId.RunAttemptId}, {byOperationId.NodeKey}, {byOperationId.ActionKey}).");
            }

            await EnsureNoLogicalHashCollisionAsync(
                connection, transaction, lease.RunAttemptId,
                definition.NodeKey, definition.ActionKey,
                nodeKeyHash, actionKeyHash, cancellationToken);

            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    INSERT agent.AgentLlmOperations
                    (
                        OperationId, RunAttemptId, NodeKey, NodeKeyHash, ActionKey, ActionKeyHash,
                        InputHash, ActionType, HandlerVersion, ResponseContractId,
                        ResponseContractVersion, ParserVersion, ValidatorVersion,
                        RouteModelId, RouteFingerprint, StructuredOutput,
                        SystemPromptHash, UserPromptHash, Status, AuthorizedDispatches,
                        WinnerDispatchNo, ParsedResponse, ParsedResponseHash,
                        ManualRecoveryReasonCode, LastLeaseOwner, LastFencingToken,
                        PreparedAt, UpdatedAt, VerifiedAt, FailedAt, ManualRecoveryAt
                    )
                    VALUES
                    (
                        @OperationId, @RunAttemptId, @NodeKey, @NodeKeyHash, @ActionKey, @ActionKeyHash,
                        @InputHash, @ActionType, @HandlerVersion, @ResponseContractId,
                        @ResponseContractVersion, @ParserVersion, @ValidatorVersion,
                        @RouteModelId, @RouteFingerprint, @StructuredOutput,
                        @SystemPromptHash, @UserPromptHash, @Prepared, 0,
                        NULL, NULL, NULL, NULL, @LeaseOwner, @FencingToken,
                        @Now, @Now, NULL, NULL, NULL
                    );
                    """;
                AddDefinitionParameters(insert, lease, definition, nodeKeyHash, actionKeyHash);
                insert.Parameters.Add(new SqlParameter("@Prepared", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmOperationStatus.Prepared
                });
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            var inserted = await LoadOperationByIdAsync(
                connection, transaction, definition.OperationId, cancellationToken)
                ?? throw new DurableOperationIntegrityException(
                    $"Durable LLM operation {definition.OperationId} was not readable after insertion.");
            EnsureFrozenBudget(lease, budget, inserted.OperationId);
            EnsureFrozenContract(inserted, definition);
            return await LoadAndValidateSnapshotAsync(connection, transaction, inserted, cancellationToken);
        }, cancellationToken);
    }

    public Task<LlmDispatchAuthorization> AuthorizeDispatchAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        LlmDispatchAttemptDefinition attempt,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateOperationId(operationId);
        ValidateDispatchAttempt(attempt);

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            var budget = await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var operation = await RequireOperationAsync(
                connection, transaction, lease, operationId, cancellationToken);
            EnsureFrozenBudget(lease, budget, operationId);
            var dispatches = await LoadDispatchesAsync(
                connection, transaction, operationId, cancellationToken);
            ValidateOperationIntegrity(operation, dispatches);

            if (operation.Status is LlmOperationStatus.Verified or LlmOperationStatus.Failed or LlmOperationStatus.ManualRecovery)
                throw new DurableOperationDeterminismException(
                    $"Durable LLM operation {operationId} is terminal ({operation.Status}) and cannot authorize another dispatch.");

            var latest = dispatches.LastOrDefault();
            if (latest?.Status is LlmDispatchStatus.Authorized or LlmDispatchStatus.Indeterminate)
                throw new DurableOperationUnknownDispatchException(
                    $"Durable LLM operation {operationId} dispatch {latest.DispatchNo} has no safely replayable provider outcome.");
            if (latest?.Status is LlmDispatchStatus.RawObserved or LlmDispatchStatus.Accepted)
                throw new DurableOperationIntegrityException(
                    $"Durable LLM operation {operationId} cannot authorize while dispatch {latest.DispatchNo} is {latest.Status}.");
            if (latest?.Status == LlmDispatchStatus.DefinitiveFailure &&
                !string.Equals(latest.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal))
                throw new DurableOperationIntegrityException(
                    $"Durable LLM operation {operationId} remained nonterminal after an ordinary definitive failure.");

            EnsureDispatchRoute(operation, dispatches, attempt);

            var denialReasons = GetDispatchDenialReasons(budget, attempt);
            if (denialReasons != LlmDispatchDenialReason.None)
                return CreateDeniedAuthorization(budget, denialReasons);

            var dispatchNo = checked(operation.AuthorizedDispatches + 1);
            int authorizedDispatches;
            await using (var incrementBudget = connection.CreateCommand())
            {
                incrementBudget.Transaction = transaction;
                incrementBudget.CommandText = """
                    DECLARE @AuthorizedDispatchOutput TABLE
                    (
                        AuthorizedLlmDispatches int NOT NULL
                    );
                    UPDATE agent.AgentRunAttempts
                    SET AuthorizedLlmDispatches = AuthorizedLlmDispatches + 1,
                        ReservedLlmInputTokens = ReservedLlmInputTokens + @ReservedInputTokens,
                        ReservedLlmOutputTokens = ReservedLlmOutputTokens + @ReservedOutputTokens,
                        ReservedLlmTotalTokens = ReservedLlmTotalTokens + @ReservedTotalTokens,
                        UpdatedAt = SYSUTCDATETIME()
                    OUTPUT INSERTED.AuthorizedLlmDispatches
                    INTO @AuthorizedDispatchOutput (AuthorizedLlmDispatches)
                    WHERE RunAttemptId = @RunAttemptId
                      AND LlmTokenAccountingVersion = 1
                      AND MaxLlmDispatches = @MaxLlmDispatches
                      AND MaxLlmInputTokens = @MaxLlmInputTokens
                      AND MaxLlmOutputTokens = @MaxLlmOutputTokens
                      AND MaxLlmTotalTokens = @MaxLlmTotalTokens
                      AND AuthorizedLlmDispatches < MaxLlmDispatches
                      AND @ReservedInputTokens <= MaxLlmInputTokens - ConsumedLlmInputTokens - ReservedLlmInputTokens
                      AND @ReservedOutputTokens <= MaxLlmOutputTokens - ConsumedLlmOutputTokens - ReservedLlmOutputTokens
                      AND @ReservedTotalTokens <= MaxLlmTotalTokens - ConsumedLlmTotalTokens - ReservedLlmTotalTokens;
                    SELECT AuthorizedLlmDispatches FROM @AuthorizedDispatchOutput;
                    """;
                incrementBudget.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
                {
                    Value = lease.RunAttemptId
                });
                AddFrozenBudgetParameters(incrementBudget, lease);
                incrementBudget.Parameters.Add(new SqlParameter("@ReservedInputTokens", SqlDbType.BigInt)
                {
                    Value = attempt.ReservedInputTokens
                });
                incrementBudget.Parameters.Add(new SqlParameter("@ReservedOutputTokens", SqlDbType.BigInt)
                {
                    Value = attempt.ReservedOutputTokens
                });
                incrementBudget.Parameters.Add(new SqlParameter("@ReservedTotalTokens", SqlDbType.BigInt)
                {
                    Value = attempt.ReservedTotalTokens
                });
                object? incremented;
                try
                {
                    incremented = await incrementBudget.ExecuteScalarAsync(cancellationToken);
                }
                catch (SqlException exception) when (
                    exception.Number == LlmDispatchDeadlineExceededSqlErrorNumber)
                {
                    throw new DurableOperationDeadlineExceededException(
                        $"Durable LLM operation {operationId} cannot authorize a provider dispatch after its run-attempt deadline.",
                        exception);
                }
                if (incremented is null or DBNull)
                {
                    var currentBudget = await ValidateLeaseAndAttemptAsync(
                        connection,
                        transaction,
                        lease,
                        cancellationToken);
                    var currentDenialReasons = GetDispatchDenialReasons(currentBudget, attempt);
                    if (currentDenialReasons == LlmDispatchDenialReason.None)
                    {
                        throw new DurableOperationIntegrityException(
                            $"Run attempt {lease.RunAttemptId} failed durable LLM authorization without an authoritative budget denial.");
                    }

                    return CreateDeniedAuthorization(currentBudget, currentDenialReasons);
                }
                authorizedDispatches = Convert.ToInt32(incremented);
            }

            await using (var insertDispatch = connection.CreateCommand())
            {
                insertDispatch.Transaction = transaction;
                insertDispatch.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    INSERT agent.AgentLlmDispatchAttempts
                    (
                        OperationId, DispatchNo, Status, ModelId, RouteFingerprint,
                        StructuredOutput, RequestHash, LlmTokenAccountingVersion,
                        TokenAccountingState, ReservedInputTokens, ReservedOutputTokens,
                        ReservedTotalTokens, InputTokens, OutputTokens, TotalTokens,
                        TokenUsageSettledAt, RawResponse, RawResponseHash,
                        FailureClass, ErrorCode, LastLeaseOwner, LastFencingToken,
                        AuthorizedAt, ObservedAt, CompletedAt
                    )
                    VALUES
                    (
                        @OperationId, @DispatchNo, @Authorized, @ModelId, @RouteFingerprint,
                        @StructuredOutput, @RequestHash, 1, @Held,
                        @ReservedInputTokens, @ReservedOutputTokens, @ReservedTotalTokens,
                        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL,
                        @LeaseOwner, @FencingToken, @Now, NULL, NULL
                    );
                    """;
                AddOperationLeaseParameters(insertDispatch, lease, operationId);
                AddDispatchAttemptParameters(insertDispatch, attempt);
                insertDispatch.Parameters.Add(new SqlParameter("@DispatchNo", SqlDbType.Int) { Value = dispatchNo });
                insertDispatch.Parameters.Add(new SqlParameter("@Authorized", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmDispatchStatus.Authorized
                });
                insertDispatch.Parameters.Add(new SqlParameter("@Held", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmTokenAccountingState.Held
                });
                await insertDispatch.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var updateOperation = connection.CreateCommand())
            {
                updateOperation.Transaction = transaction;
                updateOperation.CommandText = """
                    UPDATE agent.AgentLlmOperations
                    SET Status = @Dispatched,
                        AuthorizedDispatches = @DispatchNo,
                        LastLeaseOwner = @LeaseOwner,
                        LastFencingToken = @FencingToken,
                        UpdatedAt = SYSUTCDATETIME()
                    WHERE OperationId = @OperationId
                      AND AuthorizedDispatches = @PreviousDispatches;
                    """;
                AddOperationLeaseParameters(updateOperation, lease, operationId);
                updateOperation.Parameters.Add(new SqlParameter("@Dispatched", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmOperationStatus.Dispatched
                });
                updateOperation.Parameters.Add(new SqlParameter("@DispatchNo", SqlDbType.Int) { Value = dispatchNo });
                updateOperation.Parameters.Add(new SqlParameter("@PreviousDispatches", SqlDbType.Int)
                {
                    Value = operation.AuthorizedDispatches
                });
                if (await updateOperation.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new DurableOperationIntegrityException(
                        $"Durable LLM operation {operationId} dispatch sequence changed during authorization.");
            }

            return new LlmDispatchAuthorization(
                true, dispatchNo, authorizedDispatches, budget.MaxLlmDispatches);
        }, cancellationToken);
    }

    public Task<LlmOperationSettlementResult> RecordRawResponseAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string rawResponse,
        string rawResponseHash,
        LlmTokenUsage usage,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateOperationId(operationId);
        ValidateDispatchNo(dispatchNo);
        ArgumentNullException.ThrowIfNull(rawResponse);
        ValidatePayloadLength(
            rawResponse,
            DurableLlmPayloadLimits.MaximumRawResponseCharacters,
            nameof(rawResponse));
        ValidateWellFormedUtf16(rawResponse, "raw response");
        ValidateHash(rawResponseHash, nameof(rawResponseHash));
        EnsurePayloadHash(rawResponse, rawResponseHash, "raw response");
        ValidateTokenUsage(usage);

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            var budget = await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var operation = await RequireOperationAsync(
                connection, transaction, lease, operationId, cancellationToken);
            EnsureFrozenBudget(lease, budget, operationId);
            var dispatches = await LoadDispatchesAsync(connection, transaction, operationId, cancellationToken);
            ValidateOperationIntegrity(operation, dispatches);
            var dispatch = RequireDispatch(dispatches, operationId, dispatchNo);

            if (dispatch.Status is LlmDispatchStatus.RawObserved or LlmDispatchStatus.Accepted or LlmDispatchStatus.Rejected)
            {
                EnsureSameRawObservation(dispatch, rawResponse, rawResponseHash, usage);
                return new LlmOperationSettlementResult(ToSnapshot(operation, dispatches), false);
            }
            if (dispatch.Status != LlmDispatchStatus.Authorized)
                throw new DurableOperationDeterminismException(
                    $"Dispatch {dispatchNo} is {dispatch.Status} and cannot acquire a raw response.");
            EnsureNonterminal(operation, "record a raw response");
            EnsureLatestDispatch(operation, dispatchNo);
            EnsureHeldTokenReservation(operation, dispatch);
            EnsureUsageWithinReservation(dispatch, usage);

            await SettleRunBudgetAsync(
                connection,
                transaction,
                lease.RunAttemptId,
                dispatch,
                usage,
                cancellationToken);

            await using (var updateDispatch = connection.CreateCommand())
            {
                updateDispatch.Transaction = transaction;
                updateDispatch.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    UPDATE agent.AgentLlmDispatchAttempts
                    SET Status = @RawObserved,
                        TokenAccountingState = @Settled,
                        InputTokens = @InputTokens,
                        OutputTokens = @OutputTokens,
                        TotalTokens = @TotalTokens,
                        TokenUsageSettledAt = @Now,
                        RawResponse = @RawResponse,
                        RawResponseHash = @RawResponseHash,
                        LastLeaseOwner = @LeaseOwner,
                        LastFencingToken = @FencingToken,
                        ObservedAt = @Now
                    WHERE OperationId = @OperationId
                      AND DispatchNo = @DispatchNo
                      AND Status = @Authorized
                      AND LlmTokenAccountingVersion = 1
                      AND TokenAccountingState = @Held
                      AND ReservedInputTokens = @ReservedInputTokens
                      AND ReservedOutputTokens = @ReservedOutputTokens
                      AND ReservedTotalTokens = @ReservedTotalTokens
                      AND InputTokens IS NULL
                      AND OutputTokens IS NULL
                      AND TotalTokens IS NULL
                      AND TokenUsageSettledAt IS NULL;
                    """;
                AddOperationLeaseParameters(updateDispatch, lease, operationId);
                AddSettlementParameters(updateDispatch, dispatch, usage);
                updateDispatch.Parameters.Add(new SqlParameter("@DispatchNo", SqlDbType.Int) { Value = dispatchNo });
                updateDispatch.Parameters.Add(new SqlParameter("@RawObserved", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmDispatchStatus.RawObserved
                });
                updateDispatch.Parameters.Add(new SqlParameter("@Authorized", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmDispatchStatus.Authorized
                });
                updateDispatch.Parameters.Add(new SqlParameter("@Held", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmTokenAccountingState.Held
                });
                updateDispatch.Parameters.Add(new SqlParameter("@Settled", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmTokenAccountingState.Settled
                });
                updateDispatch.Parameters.Add(new SqlParameter("@RawResponse", SqlDbType.NVarChar, -1)
                {
                    Value = rawResponse
                });
                updateDispatch.Parameters.Add(new SqlParameter("@RawResponseHash", SqlDbType.Char, 64)
                {
                    Value = rawResponseHash
                });
                if (await updateDispatch.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new DurableOperationIntegrityException(
                        $"Dispatch {dispatchNo} changed while recording its raw response and token usage.");
            }

            await UpdateOperationStatusAsync(
                connection, transaction, lease, operationId,
                LlmOperationStatus.RawObserved, cancellationToken);
            var snapshot = await ReloadSnapshotAsync(connection, transaction, operationId, cancellationToken);
            return new LlmOperationSettlementResult(snapshot, true);
        }, cancellationToken);
    }

    public async Task<LlmOperationSnapshot> RecordRejectedAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string failureClass,
        string errorCode,
        CancellationToken cancellationToken = default) =>
        (await RecordFailureAsync(
            lease, operationId, dispatchNo, failureClass, errorCode,
            LlmDispatchStatus.Rejected, null, cancellationToken)).Snapshot;

    public async Task<LlmOperationSnapshot> RecordDefinitiveFailureAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string failureClass,
        string errorCode,
        CancellationToken cancellationToken = default) =>
        (await RecordFailureAsync(
            lease, operationId, dispatchNo, failureClass, errorCode,
            LlmDispatchStatus.DefinitiveFailure, null, cancellationToken)).Snapshot;

    public Task<LlmOperationSettlementResult> RecordDefinitiveFailureWithUsageAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string failureClass,
        string errorCode,
        LlmTokenUsage usage,
        CancellationToken cancellationToken = default) =>
        RecordFailureAsync(
            lease, operationId, dispatchNo, failureClass, errorCode,
            LlmDispatchStatus.DefinitiveFailure, usage, cancellationToken);

    public async Task<LlmOperationSnapshot> RecordIndeterminateAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string failureClass,
        string errorCode,
        CancellationToken cancellationToken = default) =>
        (await RecordFailureAsync(
            lease, operationId, dispatchNo, failureClass, errorCode,
            LlmDispatchStatus.Indeterminate, null, cancellationToken)).Snapshot;

    public Task<LlmOperationSnapshot> VerifyAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string parsedResponse,
        string parsedResponseHash,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateOperationId(operationId);
        ValidateDispatchNo(dispatchNo);
        ArgumentNullException.ThrowIfNull(parsedResponse);
        ValidatePayloadLength(
            parsedResponse,
            DurableLlmPayloadLimits.MaximumParsedResponseCharacters,
            nameof(parsedResponse));
        ValidateWellFormedUtf16(parsedResponse, "verified canonical response");
        ValidateHash(parsedResponseHash, nameof(parsedResponseHash));
        EnsurePayloadHash(parsedResponse, parsedResponseHash, "verified canonical response");
        EnsureCanonicalJson(parsedResponse);

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            var budget = await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var operation = await RequireOperationAsync(
                connection, transaction, lease, operationId, cancellationToken);
            EnsureFrozenBudget(lease, budget, operationId);
            var dispatches = await LoadDispatchesAsync(connection, transaction, operationId, cancellationToken);
            ValidateOperationIntegrity(operation, dispatches);
            var dispatch = RequireDispatch(dispatches, operationId, dispatchNo);

            if (operation.Status == LlmOperationStatus.Verified)
            {
                if (operation.WinnerDispatchNo == dispatchNo &&
                    dispatch.Status == LlmDispatchStatus.Accepted &&
                    string.Equals(operation.ParsedResponse, parsedResponse, StringComparison.Ordinal) &&
                    string.Equals(operation.ParsedResponseHash, parsedResponseHash, StringComparison.Ordinal))
                    return ToSnapshot(operation, dispatches);

                throw new DurableOperationDeterminismException(
                    $"Verified durable LLM operation {operationId} cannot change its winning dispatch or canonical response.");
            }
            EnsureNonterminal(operation, "verify a response");
            if (dispatch.Status != LlmDispatchStatus.RawObserved)
                throw new DurableOperationDeterminismException(
                    $"Dispatch {dispatchNo} is {dispatch.Status}; only RawObserved can be verified.");
            EnsureLatestDispatch(operation, dispatchNo);

            await using (var updateDispatch = connection.CreateCommand())
            {
                updateDispatch.Transaction = transaction;
                updateDispatch.CommandText = """
                    UPDATE agent.AgentLlmDispatchAttempts
                    SET Status = @Accepted,
                        LastLeaseOwner = @LeaseOwner,
                        LastFencingToken = @FencingToken,
                        CompletedAt = SYSUTCDATETIME()
                    WHERE OperationId = @OperationId AND DispatchNo = @DispatchNo AND Status = @RawObserved;
                    """;
                AddOperationLeaseParameters(updateDispatch, lease, operationId);
                updateDispatch.Parameters.Add(new SqlParameter("@DispatchNo", SqlDbType.Int) { Value = dispatchNo });
                updateDispatch.Parameters.Add(new SqlParameter("@Accepted", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmDispatchStatus.Accepted
                });
                updateDispatch.Parameters.Add(new SqlParameter("@RawObserved", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmDispatchStatus.RawObserved
                });
                if (await updateDispatch.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new DurableOperationIntegrityException(
                        $"Dispatch {dispatchNo} changed while verifying its response.");
            }

            await using (var updateOperation = connection.CreateCommand())
            {
                updateOperation.Transaction = transaction;
                updateOperation.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    UPDATE agent.AgentLlmOperations
                    SET Status = @Verified,
                        WinnerDispatchNo = @DispatchNo,
                        ParsedResponse = @ParsedResponse,
                        ParsedResponseHash = @ParsedResponseHash,
                        LastLeaseOwner = @LeaseOwner,
                        LastFencingToken = @FencingToken,
                        UpdatedAt = @Now,
                        VerifiedAt = @Now
                    WHERE OperationId = @OperationId AND Status = @RawObserved;
                    """;
                AddOperationLeaseParameters(updateOperation, lease, operationId);
                updateOperation.Parameters.Add(new SqlParameter("@DispatchNo", SqlDbType.Int) { Value = dispatchNo });
                updateOperation.Parameters.Add(new SqlParameter("@Verified", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmOperationStatus.Verified
                });
                updateOperation.Parameters.Add(new SqlParameter("@RawObserved", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmOperationStatus.RawObserved
                });
                updateOperation.Parameters.Add(new SqlParameter("@ParsedResponse", SqlDbType.NVarChar, -1)
                {
                    Value = parsedResponse
                });
                updateOperation.Parameters.Add(new SqlParameter("@ParsedResponseHash", SqlDbType.Char, 64)
                {
                    Value = parsedResponseHash
                });
                if (await updateOperation.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new DurableOperationIntegrityException(
                        $"Durable LLM operation {operationId} changed while accepting dispatch {dispatchNo}.");
            }

            return await ReloadSnapshotAsync(connection, transaction, operationId, cancellationToken);
        }, cancellationToken);
    }

    public Task<LlmOperationSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string reasonCode,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateOperationId(operationId);
        ValidateRequiredLength(reasonCode, MaximumReasonCodeLength, nameof(reasonCode));

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            var budget = await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var operation = await RequireOperationAsync(
                connection, transaction, lease, operationId, cancellationToken);
            EnsureFrozenBudget(lease, budget, operationId);
            var dispatches = await LoadDispatchesAsync(connection, transaction, operationId, cancellationToken);
            ValidateOperationIntegrity(operation, dispatches);

            if (operation.Status == LlmOperationStatus.ManualRecovery)
            {
                if (string.Equals(operation.ManualRecoveryReasonCode, reasonCode, StringComparison.Ordinal))
                    return ToSnapshot(operation, dispatches);
                throw new DurableOperationDeterminismException(
                    $"Durable LLM operation {operationId} manual-recovery reason is already frozen.");
            }
            if (operation.Status is LlmOperationStatus.Verified or LlmOperationStatus.Failed)
                throw new DurableOperationDeterminismException(
                    $"Terminal durable LLM operation {operationId} cannot switch from {operation.Status} to ManualRecovery.");

            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    UPDATE agent.AgentLlmOperations
                    SET Status = @ManualRecovery,
                        ManualRecoveryReasonCode = @ReasonCode,
                        LastLeaseOwner = @LeaseOwner,
                        LastFencingToken = @FencingToken,
                        UpdatedAt = @Now,
                        ManualRecoveryAt = @Now
                    WHERE OperationId = @OperationId AND Status NOT IN (@Verified, @Failed, @ManualRecovery);
                    """;
                AddOperationLeaseParameters(update, lease, operationId);
                update.Parameters.Add(new SqlParameter("@ReasonCode", SqlDbType.NVarChar, MaximumReasonCodeLength)
                {
                    Value = reasonCode
                });
                update.Parameters.Add(new SqlParameter("@ManualRecovery", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmOperationStatus.ManualRecovery
                });
                update.Parameters.Add(new SqlParameter("@Verified", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmOperationStatus.Verified
                });
                update.Parameters.Add(new SqlParameter("@Failed", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmOperationStatus.Failed
                });
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new DurableOperationIntegrityException(
                        $"Durable LLM operation {operationId} changed while entering manual recovery.");
            }

            return await ReloadSnapshotAsync(connection, transaction, operationId, cancellationToken);
        }, cancellationToken);
    }

    private Task<LlmOperationSettlementResult> RecordFailureAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string failureClass,
        string errorCode,
        LlmDispatchStatus targetStatus,
        LlmTokenUsage? usage,
        CancellationToken cancellationToken)
    {
        ValidateLease(lease);
        ValidateOperationId(operationId);
        ValidateDispatchNo(dispatchNo);
        ValidateRequiredLength(failureClass, MaximumFailureClassLength, nameof(failureClass));
        ValidateRequiredLength(errorCode, MaximumErrorCodeLength, nameof(errorCode));
        if (targetStatus is not (LlmDispatchStatus.Rejected or LlmDispatchStatus.DefinitiveFailure or LlmDispatchStatus.Indeterminate))
            throw new ArgumentOutOfRangeException(nameof(targetStatus));
        if (usage is not null)
        {
            if (targetStatus != LlmDispatchStatus.DefinitiveFailure)
                throw new ArgumentException("Token usage settlement is only valid for definitive failure.", nameof(usage));
            ValidateTokenUsage(usage);
        }

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            var budget = await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var operation = await RequireOperationAsync(
                connection, transaction, lease, operationId, cancellationToken);
            EnsureFrozenBudget(lease, budget, operationId);
            var dispatches = await LoadDispatchesAsync(connection, transaction, operationId, cancellationToken);
            ValidateOperationIntegrity(operation, dispatches);
            var dispatch = RequireDispatch(dispatches, operationId, dispatchNo);

            if (dispatch.Status == targetStatus)
            {
                if (!string.Equals(dispatch.FailureClass, failureClass, StringComparison.Ordinal) ||
                    !string.Equals(dispatch.ErrorCode, errorCode, StringComparison.Ordinal))
                {
                    throw new DurableOperationDeterminismException(
                        $"Dispatch {dispatchNo} {targetStatus} observation is already frozen with different failure data.");
                }

                if (targetStatus == LlmDispatchStatus.DefinitiveFailure)
                {
                    if (usage is null && dispatch.TokenAccountingState != LlmTokenAccountingState.Held)
                        throw new DurableOperationDeterminismException(
                            $"Dispatch {dispatchNo} definitive failure is already frozen with settled token usage.");
                    if (usage is not null)
                        EnsureSameTokenSettlement(dispatch, usage);
                }
                return new LlmOperationSettlementResult(ToSnapshot(operation, dispatches), false);
            }

            EnsureNonterminal(operation, $"record {targetStatus}");
            EnsureLatestDispatch(operation, dispatchNo);
            var requiredSource = targetStatus == LlmDispatchStatus.Rejected
                ? LlmDispatchStatus.RawObserved
                : LlmDispatchStatus.Authorized;
            if (dispatch.Status != requiredSource)
                throw new DurableOperationDeterminismException(
                    $"Dispatch {dispatchNo} is {dispatch.Status}; {targetStatus} requires {requiredSource}.");

            if (targetStatus == LlmDispatchStatus.Rejected)
            {
                if (dispatch.TokenAccountingState != LlmTokenAccountingState.Settled)
                    throw Integrity(operation, $"raw-observed dispatch {dispatchNo} has unsettled token accounting");
            }
            else
            {
                EnsureHeldTokenReservation(operation, dispatch);
            }

            var structuredOutputFallback = targetStatus == LlmDispatchStatus.DefinitiveFailure &&
                string.Equals(errorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal);
            if (structuredOutputFallback && (!operation.StructuredOutput || !dispatch.StructuredOutput))
                throw new DurableOperationDeterminismException(
                    "structured_output_unsupported may only be recorded for a structured-output dispatch.");

            if (usage is not null)
            {
                EnsureUsageWithinReservation(dispatch, usage);
                await SettleRunBudgetAsync(
                    connection,
                    transaction,
                    lease.RunAttemptId,
                    dispatch,
                    usage,
                    cancellationToken);
            }

            await using (var updateDispatch = connection.CreateCommand())
            {
                updateDispatch.Transaction = transaction;
                updateDispatch.CommandText = usage is null
                    ? """
                        DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                        UPDATE agent.AgentLlmDispatchAttempts
                        SET Status = @TargetStatus,
                            FailureClass = @FailureClass,
                            ErrorCode = @ErrorCode,
                            LastLeaseOwner = @LeaseOwner,
                            LastFencingToken = @FencingToken,
                            ObservedAt = @Now,
                            CompletedAt = @Now
                        WHERE OperationId = @OperationId
                          AND DispatchNo = @DispatchNo
                          AND Status = @SourceStatus;
                        """
                    : """
                        DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                        UPDATE agent.AgentLlmDispatchAttempts
                        SET Status = @TargetStatus,
                            TokenAccountingState = @Settled,
                            InputTokens = @InputTokens,
                            OutputTokens = @OutputTokens,
                            TotalTokens = @TotalTokens,
                            TokenUsageSettledAt = @Now,
                            FailureClass = @FailureClass,
                            ErrorCode = @ErrorCode,
                            LastLeaseOwner = @LeaseOwner,
                            LastFencingToken = @FencingToken,
                            ObservedAt = @Now,
                            CompletedAt = @Now
                        WHERE OperationId = @OperationId
                          AND DispatchNo = @DispatchNo
                          AND Status = @SourceStatus
                          AND LlmTokenAccountingVersion = 1
                          AND TokenAccountingState = @Held
                          AND ReservedInputTokens = @ReservedInputTokens
                          AND ReservedOutputTokens = @ReservedOutputTokens
                          AND ReservedTotalTokens = @ReservedTotalTokens
                          AND InputTokens IS NULL
                          AND OutputTokens IS NULL
                          AND TotalTokens IS NULL
                          AND TokenUsageSettledAt IS NULL;
                        """;
                AddOperationLeaseParameters(updateDispatch, lease, operationId);
                updateDispatch.Parameters.Add(new SqlParameter("@DispatchNo", SqlDbType.Int) { Value = dispatchNo });
                updateDispatch.Parameters.Add(new SqlParameter("@TargetStatus", SqlDbType.TinyInt)
                {
                    Value = (byte)targetStatus
                });
                updateDispatch.Parameters.Add(new SqlParameter("@SourceStatus", SqlDbType.TinyInt)
                {
                    Value = (byte)requiredSource
                });
                updateDispatch.Parameters.Add(new SqlParameter("@FailureClass", SqlDbType.NVarChar, MaximumFailureClassLength)
                {
                    Value = failureClass
                });
                updateDispatch.Parameters.Add(new SqlParameter("@ErrorCode", SqlDbType.NVarChar, MaximumErrorCodeLength)
                {
                    Value = errorCode
                });
                if (usage is not null)
                {
                    AddSettlementParameters(updateDispatch, dispatch, usage);
                    updateDispatch.Parameters.Add(new SqlParameter("@Held", SqlDbType.TinyInt)
                    {
                        Value = (byte)LlmTokenAccountingState.Held
                    });
                    updateDispatch.Parameters.Add(new SqlParameter("@Settled", SqlDbType.TinyInt)
                    {
                        Value = (byte)LlmTokenAccountingState.Settled
                    });
                }
                if (await updateDispatch.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new DurableOperationIntegrityException(
                        $"Dispatch {dispatchNo} changed while recording {targetStatus}.");
            }

            if (targetStatus == LlmDispatchStatus.DefinitiveFailure && !structuredOutputFallback)
            {
                await using var failOperation = connection.CreateCommand();
                failOperation.Transaction = transaction;
                failOperation.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    UPDATE agent.AgentLlmOperations
                    SET Status = @Failed,
                        FailureClass = @FailureClass,
                        ErrorCode = @ErrorCode,
                        LastLeaseOwner = @LeaseOwner,
                        LastFencingToken = @FencingToken,
                        UpdatedAt = @Now,
                        FailedAt = @Now
                    WHERE OperationId = @OperationId AND Status NOT IN (@Verified, @Failed, @ManualRecovery);
                    """;
                AddOperationLeaseParameters(failOperation, lease, operationId);
                failOperation.Parameters.Add(new SqlParameter("@FailureClass", SqlDbType.NVarChar, MaximumFailureClassLength)
                {
                    Value = failureClass
                });
                failOperation.Parameters.Add(new SqlParameter("@ErrorCode", SqlDbType.NVarChar, MaximumErrorCodeLength)
                {
                    Value = errorCode
                });
                failOperation.Parameters.Add(new SqlParameter("@Failed", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmOperationStatus.Failed
                });
                failOperation.Parameters.Add(new SqlParameter("@Verified", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmOperationStatus.Verified
                });
                failOperation.Parameters.Add(new SqlParameter("@ManualRecovery", SqlDbType.TinyInt)
                {
                    Value = (byte)LlmOperationStatus.ManualRecovery
                });
                if (await failOperation.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new DurableOperationIntegrityException(
                        $"Durable LLM operation {operationId} changed while recording definitive failure.");
            }
            else
            {
                await UpdateOperationStatusAsync(
                    connection, transaction, lease, operationId,
                    LlmOperationStatus.Dispatched, cancellationToken);
            }

            var snapshot = await ReloadSnapshotAsync(connection, transaction, operationId, cancellationToken);
            return new LlmOperationSettlementResult(snapshot, usage is not null);
        }, cancellationToken);
    }

    private static async Task<FinalizingRunAttempt> LoadFinalizingRunAttemptAsync(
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
            SELECT r.Status, r.FinalizationTargetStatus,
                   CONVERT(bit, CASE WHEN j.LeaseOwner = @LeaseOwner
                                          AND j.FencingToken = @FencingToken
                                          AND j.LeaseExpiresAt > @Now THEN 1 ELSE 0 END)
            FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
            INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobs))
                ON j.JobId = r.JobId
            WHERE r.RunAttemptId = @RunAttemptId
              AND r.JobId = @JobId;
            """;
        AddFinalizationLeaseParameters(command, lease, runAttemptId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DurableOperationIntegrityException(
                $"Run attempt {runAttemptId} does not belong to job {lease.JobId} while converging durable LLM operations.");
        }

        var result = new FinalizingRunAttempt(
            (RunAttemptStatus)reader.GetByte(0),
            reader.IsDBNull(1) ? null : (RunAttemptStatus)reader.GetByte(1));
        if (!reader.GetBoolean(2))
            throw FinalizationLeaseRejected(lease, runAttemptId);
        return result;
    }

    private static async Task<IReadOnlyList<PersistedOperation>> LoadOperationsForRunAttemptAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid runAttemptId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = OperationSelect + """
            FROM agent.AgentLlmOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(IX_AgentLlmOperations_Resume))
            WHERE o.RunAttemptId = @RunAttemptId
            ORDER BY o.OperationId;
            """;
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = runAttemptId
        });
        var operations = new List<PersistedOperation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            operations.Add(ReadOperation(reader));
        return operations;
    }

    private static async Task FailPreparedDuringFinalizationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ActionJournalLease lease,
        Guid runAttemptId,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE operation WITH (UPDLOCK, ROWLOCK)
            SET Status = @Failed,
                FailureClass = @FailureClass,
                ErrorCode = @ErrorCode,
                LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken,
                UpdatedAt = @Now,
                FailedAt = @Now
            FROM agent.AgentLlmOperations AS operation
            INNER JOIN agent.AgentRunAttempts AS runAttempt ON runAttempt.RunAttemptId = operation.RunAttemptId
            INNER JOIN agent.AgentJobs AS job ON job.JobId = runAttempt.JobId
            WHERE operation.OperationId = @OperationId
              AND operation.RunAttemptId = @RunAttemptId
              AND operation.Status = @Prepared
              AND operation.AuthorizedDispatches = 0
              AND runAttempt.Status = @Running
              AND runAttempt.FinalizationTargetStatus IS NOT NULL
              AND job.JobId = @JobId
              AND job.LeaseOwner = @LeaseOwner
              AND job.FencingToken = @FencingToken
              AND job.LeaseExpiresAt > @Now;
            """;
        AddFinalizationLeaseParameters(command, lease, runAttemptId);
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        command.Parameters.Add(new SqlParameter("@Prepared", SqlDbType.TinyInt) { Value = (byte)LlmOperationStatus.Prepared });
        command.Parameters.Add(new SqlParameter("@Failed", SqlDbType.TinyInt) { Value = (byte)LlmOperationStatus.Failed });
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
        command.Parameters.Add(new SqlParameter("@FailureClass", SqlDbType.NVarChar, MaximumFailureClassLength)
        {
            Value = FinalizationFailureClass
        });
        command.Parameters.Add(new SqlParameter("@ErrorCode", SqlDbType.NVarChar, MaximumErrorCodeLength)
        {
            Value = FinalizationPreparedErrorCode
        });
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw FinalizationLeaseRejected(lease, runAttemptId, operationId);
    }

    private static async Task MarkAuthorizedDispatchIndeterminateDuringFinalizationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ActionJournalLease lease,
        Guid runAttemptId,
        Guid operationId,
        int dispatchNo,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE dispatch WITH (UPDLOCK, ROWLOCK)
            SET Status = @Indeterminate,
                FailureClass = @FailureClass,
                ErrorCode = @ErrorCode,
                LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken,
                ObservedAt = @Now,
                CompletedAt = @Now
            FROM agent.AgentLlmDispatchAttempts AS dispatch
            INNER JOIN agent.AgentLlmOperations AS operation ON operation.OperationId = dispatch.OperationId
            INNER JOIN agent.AgentRunAttempts AS runAttempt ON runAttempt.RunAttemptId = operation.RunAttemptId
            INNER JOIN agent.AgentJobs AS job ON job.JobId = runAttempt.JobId
            WHERE dispatch.OperationId = @OperationId
              AND dispatch.DispatchNo = @DispatchNo
              AND dispatch.Status = @Authorized
              AND operation.Status = @Dispatched
              AND operation.AuthorizedDispatches = dispatch.DispatchNo
              AND operation.RunAttemptId = @RunAttemptId
              AND runAttempt.Status = @Running
              AND runAttempt.FinalizationTargetStatus IS NOT NULL
              AND job.JobId = @JobId
              AND job.LeaseOwner = @LeaseOwner
              AND job.FencingToken = @FencingToken
              AND job.LeaseExpiresAt > @Now;
            """;
        AddFinalizationLeaseParameters(command, lease, runAttemptId);
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        command.Parameters.Add(new SqlParameter("@DispatchNo", SqlDbType.Int) { Value = dispatchNo });
        command.Parameters.Add(new SqlParameter("@Authorized", SqlDbType.TinyInt) { Value = (byte)LlmDispatchStatus.Authorized });
        command.Parameters.Add(new SqlParameter("@Dispatched", SqlDbType.TinyInt) { Value = (byte)LlmOperationStatus.Dispatched });
        command.Parameters.Add(new SqlParameter("@Indeterminate", SqlDbType.TinyInt) { Value = (byte)LlmDispatchStatus.Indeterminate });
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
        command.Parameters.Add(new SqlParameter("@FailureClass", SqlDbType.NVarChar, MaximumFailureClassLength)
        {
            Value = FinalizationFailureClass
        });
        command.Parameters.Add(new SqlParameter("@ErrorCode", SqlDbType.NVarChar, MaximumErrorCodeLength)
        {
            Value = FinalizationDispatchErrorCode
        });
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw FinalizationLeaseRejected(lease, runAttemptId, operationId);
    }

    private static async Task MarkOperationManualRecoveryDuringFinalizationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ActionJournalLease lease,
        Guid runAttemptId,
        Guid operationId,
        LlmOperationStatus expectedStatus,
        string reasonCode,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE operation WITH (UPDLOCK, ROWLOCK)
            SET Status = @ManualRecovery,
                ManualRecoveryReasonCode = @ReasonCode,
                LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken,
                UpdatedAt = @Now,
                ManualRecoveryAt = @Now
            FROM agent.AgentLlmOperations AS operation
            INNER JOIN agent.AgentRunAttempts AS runAttempt ON runAttempt.RunAttemptId = operation.RunAttemptId
            INNER JOIN agent.AgentJobs AS job ON job.JobId = runAttempt.JobId
            WHERE operation.OperationId = @OperationId
              AND operation.RunAttemptId = @RunAttemptId
              AND operation.Status = @ExpectedStatus
              AND runAttempt.Status = @Running
              AND runAttempt.FinalizationTargetStatus IS NOT NULL
              AND job.JobId = @JobId
              AND job.LeaseOwner = @LeaseOwner
              AND job.FencingToken = @FencingToken
              AND job.LeaseExpiresAt > @Now;
            """;
        AddFinalizationLeaseParameters(command, lease, runAttemptId);
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        command.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt) { Value = (byte)expectedStatus });
        command.Parameters.Add(new SqlParameter("@ManualRecovery", SqlDbType.TinyInt) { Value = (byte)LlmOperationStatus.ManualRecovery });
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
        command.Parameters.Add(new SqlParameter("@ReasonCode", SqlDbType.NVarChar, MaximumReasonCodeLength)
        {
            Value = reasonCode
        });
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw FinalizationLeaseRejected(lease, runAttemptId, operationId);
    }

    private static RunAttemptLlmOperationConvergence BuildExistingConvergence(
        IReadOnlyList<(PersistedOperation Operation, IReadOnlyList<PersistedDispatch> Dispatches)> snapshots) =>
        new(
            0,
            0,
            0,
            CountExistingFinalizationFailures(snapshots),
            snapshots.Count(item => item.Operation.Status == LlmOperationStatus.ManualRecovery));

    private static int CountExistingFinalizationFailures(
        IReadOnlyList<(PersistedOperation Operation, IReadOnlyList<PersistedDispatch> Dispatches)> snapshots) =>
        snapshots.Count(item =>
            item.Operation.Status == LlmOperationStatus.Failed &&
            string.Equals(item.Operation.FailureClass, FinalizationFailureClass, StringComparison.Ordinal) &&
            string.Equals(item.Operation.ErrorCode, FinalizationPreparedErrorCode, StringComparison.Ordinal));

    private static void EnsureTerminalFinalizationTarget(FinalizingRunAttempt runAttempt)
    {
        if (runAttempt.FinalizationTargetStatus != runAttempt.Status)
        {
            throw new DurableOperationIntegrityException(
                $"Terminal RunAttempt has finalization target {runAttempt.FinalizationTargetStatus?.ToString() ?? "<null>"}, " +
                $"which does not match status {runAttempt.Status}.");
        }
    }

    private static void EnsureTerminalRunAttemptLlmInvariant(
        RunAttemptStatus targetStatus,
        IReadOnlyList<(PersistedOperation Operation, IReadOnlyList<PersistedDispatch> Dispatches)> snapshots,
        Guid runAttemptId,
        bool runAttemptIsTerminal = true)
    {
        var active = snapshots.Count(item => item.Operation.Status is
            LlmOperationStatus.Prepared or LlmOperationStatus.Dispatched or LlmOperationStatus.RawObserved);
        if (active > 0)
        {
            throw new DurableOperationIntegrityException(
                $"Run attempt {runAttemptId} {(runAttemptIsTerminal ? "is terminal with" : "still has")} " +
                $"{active} active durable LLM operation(s).");
        }
        if (!runAttemptIsTerminal) return;

        var manualRecovery = snapshots.Count(item =>
            item.Operation.Status == LlmOperationStatus.ManualRecovery);
        if (manualRecovery > 0 && targetStatus != RunAttemptStatus.ManualRecovery)
        {
            throw new DurableOperationIntegrityException(
                $"Terminal run attempt {runAttemptId} is {targetStatus} but contains " +
                $"{manualRecovery} durable LLM operation(s) in ManualRecovery.");
        }
        var finalizationFailures = CountExistingFinalizationFailures(snapshots);
        if (targetStatus == RunAttemptStatus.Succeeded && finalizationFailures > 0)
        {
            throw new DurableOperationIntegrityException(
                $"Succeeded run attempt {runAttemptId} contains {finalizationFailures} durable LLM " +
                "operation(s) failed by finalization before provider dispatch.");
        }
    }

    private static void AddFinalizationLeaseParameters(
        SqlCommand command,
        ActionJournalLease lease,
        Guid runAttemptId)
    {
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, MaximumLeaseOwnerLength)
        {
            Value = lease.LeaseOwner
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });
    }

    private static void ValidateFinalizationLease(ActionJournalLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty || lease.FencingToken <= 0)
            throw new ArgumentOutOfRangeException(nameof(lease), "Finalization lease identity and fence must be positive.");
        ValidateRequiredLength(lease.LeaseOwner, MaximumLeaseOwnerLength, nameof(lease.LeaseOwner));
        ValidateRequiredLength(lease.WorkerVersion, MaximumVersionLength, nameof(lease.WorkerVersion));
        ValidateRequiredLength(lease.OrchestratorVersion, MaximumVersionLength, nameof(lease.OrchestratorVersion));
    }

    private static ActionJournalLeaseRejectedException FinalizationLeaseRejected(
        ActionJournalLease lease,
        Guid runAttemptId,
        Guid? operationId = null) =>
        new(
            $"The durable LLM finalization lease for job {lease.JobId}, run attempt {runAttemptId}, " +
            $"owner '{lease.LeaseOwner}', and fencing token {lease.FencingToken} is no longer current" +
            (operationId is null ? "." : $" while converging operation {operationId}."));

    private static async Task<RunBudget> ValidateLeaseAndAttemptAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT r.MaxLlmDispatches,
                   r.AuthorizedLlmDispatches,
                   r.LlmTokenAccountingVersion,
                   r.MaxLlmInputTokens,
                   r.MaxLlmOutputTokens,
                   r.MaxLlmTotalTokens,
                   r.ReservedLlmInputTokens,
                   r.ReservedLlmOutputTokens,
                   r.ReservedLlmTotalTokens,
                   r.ConsumedLlmInputTokens,
                   r.ConsumedLlmOutputTokens,
                   r.ConsumedLlmTotalTokens
            FROM agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobs))
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.JobId = j.JobId
            WHERE j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now
              AND r.RunAttemptId = @RunAttemptId
              AND r.RunId = @RunId
              AND r.AttemptNo = @AttemptNo
              AND r.Status = @Running
              AND r.FinalizationTargetStatus IS NULL;
            """;
        AddLeaseParameters(command, lease);
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt)
        {
            Value = (byte)RunAttemptStatus.Running
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw LeaseRejected(lease);

        var budget = new RunBudget(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt16(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetInt64(8),
            reader.GetInt64(9),
            reader.GetInt64(10),
            reader.GetInt64(11));
        ValidateRunBudgetIntegrity(lease.RunAttemptId, budget);
        return budget;
    }

    private static async Task<RunBudget> FreezeBudgetAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        RunBudget budget,
        CancellationToken cancellationToken)
    {
        if (budget.LlmTokenAccountingVersion == 1)
        {
            EnsureFrozenBudgetMatchesLease(lease, budget);
            return budget;
        }
        if (budget.LlmTokenAccountingVersion != 0)
            throw new DurableOperationIntegrityException(
                $"Run attempt {lease.RunAttemptId} has unsupported durable LLM token-accounting version " +
                $"{budget.LlmTokenAccountingVersion}.");
        if (budget.MaxLlmDispatches != 0 || budget.AuthorizedDispatches != 0 ||
            budget.MaxLlmInputTokens != 0 || budget.MaxLlmOutputTokens != 0 || budget.MaxLlmTotalTokens != 0 ||
            budget.ReservedLlmInputTokens != 0 || budget.ReservedLlmOutputTokens != 0 ||
            budget.ReservedLlmTotalTokens != 0 || budget.ConsumedLlmInputTokens != 0 ||
            budget.ConsumedLlmOutputTokens != 0 || budget.ConsumedLlmTotalTokens != 0)
        {
            throw new DurableOperationIntegrityException(
                $"Run attempt {lease.RunAttemptId} has a partial or legacy durable LLM budget and cannot be upgraded safely.");
        }

        await using (var freeze = connection.CreateCommand())
        {
            freeze.Transaction = transaction;
            freeze.CommandType = CommandType.StoredProcedure;
            freeze.CommandText = "agent.FreezeAgentRunAttemptLlmBudget";
            AddLeaseParameters(freeze, lease);
            AddFrozenBudgetParameters(freeze, lease);
            try
            {
                await freeze.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqlException exception) when (exception.Number == 51047)
            {
                throw new DurableOperationIntegrityException(
                    $"Run attempt {lease.RunAttemptId} durable LLM budget is stale, partially frozen, or has legacy dispatch history.",
                    exception);
            }
            catch (SqlException exception) when (exception.Number == 51049)
            {
                throw new DurableOperationDeterminismException(
                    $"Run attempt {lease.RunAttemptId} rejected the requested durable LLM token maxima.",
                    exception);
            }
        }

        var frozen = await ValidateLeaseAndAttemptAsync(
            connection,
            transaction,
            lease,
            cancellationToken);
        EnsureFrozenBudgetMatchesLease(lease, frozen);
        return frozen;
    }

    private static void EnsureFrozenBudget(
        AgentJournalExecutionLease lease,
        RunBudget budget,
        Guid operationId)
    {
        if (budget.LlmTokenAccountingVersion != 1)
            throw new DurableOperationIntegrityException(
                $"Durable LLM operation {operationId} exists before its run-attempt token budget was frozen.");
        EnsureFrozenBudgetMatchesLease(lease, budget);
    }

    private static void EnsureFrozenBudgetMatchesLease(
        AgentJournalExecutionLease lease,
        RunBudget budget)
    {
        if (budget.MaxLlmDispatches != lease.MaxLlmDispatches ||
            budget.MaxLlmInputTokens != lease.MaxLlmInputTokens ||
            budget.MaxLlmOutputTokens != lease.MaxLlmOutputTokens ||
            budget.MaxLlmTotalTokens != lease.MaxLlmTotalTokens)
        {
            throw new DurableOperationDeterminismException(
                $"Run attempt {lease.RunAttemptId} durable LLM budget is frozen at " +
                $"dispatches={budget.MaxLlmDispatches}, input={budget.MaxLlmInputTokens}, " +
                $"output={budget.MaxLlmOutputTokens}, total={budget.MaxLlmTotalTokens}; requested " +
                $"dispatches={lease.MaxLlmDispatches}, input={lease.MaxLlmInputTokens}, " +
                $"output={lease.MaxLlmOutputTokens}, total={lease.MaxLlmTotalTokens}.");
        }
    }

    private static void ValidateRunBudgetIntegrity(Guid runAttemptId, RunBudget budget)
    {
        if (budget.MaxLlmDispatches < 0 || budget.AuthorizedDispatches < 0 ||
            budget.AuthorizedDispatches > budget.MaxLlmDispatches ||
            budget.LlmTokenAccountingVersion is not (0 or 1))
        {
            throw new DurableOperationIntegrityException(
                $"Run attempt {runAttemptId} contains invalid durable LLM dispatch counters or token-accounting version.");
        }

        if (budget.MaxLlmInputTokens < 0 || budget.MaxLlmOutputTokens < 0 || budget.MaxLlmTotalTokens < 0 ||
            budget.ReservedLlmInputTokens < 0 || budget.ReservedLlmOutputTokens < 0 ||
            budget.ReservedLlmTotalTokens < 0 || budget.ConsumedLlmInputTokens < 0 ||
            budget.ConsumedLlmOutputTokens < 0 || budget.ConsumedLlmTotalTokens < 0 ||
            !IsAdditiveTriple(
                budget.ReservedLlmInputTokens,
                budget.ReservedLlmOutputTokens,
                budget.ReservedLlmTotalTokens) ||
            !IsAdditiveTriple(
                budget.ConsumedLlmInputTokens,
                budget.ConsumedLlmOutputTokens,
                budget.ConsumedLlmTotalTokens))
        {
            throw new DurableOperationIntegrityException(
                $"Run attempt {runAttemptId} contains malformed durable LLM token counters.");
        }

        if (budget.LlmTokenAccountingVersion == 0)
        {
            if (budget.MaxLlmInputTokens != 0 || budget.MaxLlmOutputTokens != 0 ||
                budget.MaxLlmTotalTokens != 0 || budget.ReservedLlmInputTokens != 0 ||
                budget.ReservedLlmOutputTokens != 0 || budget.ReservedLlmTotalTokens != 0 ||
                budget.ConsumedLlmInputTokens != 0 || budget.ConsumedLlmOutputTokens != 0 ||
                budget.ConsumedLlmTotalTokens != 0)
            {
                throw new DurableOperationIntegrityException(
                    $"Run attempt {runAttemptId} version-0 durable LLM token counters are not all zero.");
            }
            return;
        }

        if (budget.MaxLlmDispatches <= 0 || budget.MaxLlmInputTokens <= 0 ||
            budget.MaxLlmOutputTokens <= 0 || budget.MaxLlmTotalTokens <= 0 ||
            budget.MaxLlmTotalTokens - budget.MaxLlmInputTokens > budget.MaxLlmOutputTokens ||
            budget.ConsumedLlmInputTokens > budget.MaxLlmInputTokens ||
            budget.ReservedLlmInputTokens > budget.MaxLlmInputTokens - budget.ConsumedLlmInputTokens ||
            budget.ConsumedLlmOutputTokens > budget.MaxLlmOutputTokens ||
            budget.ReservedLlmOutputTokens > budget.MaxLlmOutputTokens - budget.ConsumedLlmOutputTokens ||
            budget.ConsumedLlmTotalTokens > budget.MaxLlmTotalTokens ||
            budget.ReservedLlmTotalTokens > budget.MaxLlmTotalTokens - budget.ConsumedLlmTotalTokens)
        {
            throw new DurableOperationIntegrityException(
                $"Run attempt {runAttemptId} contains invalid frozen durable LLM maxima or aggregate accounting.");
        }
    }

    private static LlmDispatchDenialReason GetDispatchDenialReasons(
        RunBudget budget,
        LlmDispatchAttemptDefinition attempt)
    {
        var reasons = LlmDispatchDenialReason.None;
        if (budget.AuthorizedDispatches >= budget.MaxLlmDispatches)
            reasons |= LlmDispatchDenialReason.DispatchLimit;
        if (attempt.ReservedInputTokens > budget.MaxLlmInputTokens -
            budget.ConsumedLlmInputTokens - budget.ReservedLlmInputTokens)
        {
            reasons |= LlmDispatchDenialReason.InputTokenBudget;
        }
        if (attempt.ReservedOutputTokens > budget.MaxLlmOutputTokens -
            budget.ConsumedLlmOutputTokens - budget.ReservedLlmOutputTokens)
        {
            reasons |= LlmDispatchDenialReason.OutputTokenBudget;
        }
        if (attempt.ReservedTotalTokens > budget.MaxLlmTotalTokens -
            budget.ConsumedLlmTotalTokens - budget.ReservedLlmTotalTokens)
        {
            reasons |= LlmDispatchDenialReason.TotalTokenBudget;
        }

        return reasons;
    }

    private static LlmDispatchAuthorization CreateDeniedAuthorization(
        RunBudget budget,
        LlmDispatchDenialReason denialReasons) =>
        new(
            false,
            0,
            budget.AuthorizedDispatches,
            budget.MaxLlmDispatches,
            denialReasons);

    private static async Task SettleRunBudgetAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid runAttemptId,
        PersistedDispatch dispatch,
        LlmTokenUsage usage,
        CancellationToken cancellationToken)
    {
        await using var settle = connection.CreateCommand();
        settle.Transaction = transaction;
        settle.CommandText = """
            UPDATE agent.AgentRunAttempts
            SET ReservedLlmInputTokens = ReservedLlmInputTokens - @ReservedInputTokens,
                ReservedLlmOutputTokens = ReservedLlmOutputTokens - @ReservedOutputTokens,
                ReservedLlmTotalTokens = ReservedLlmTotalTokens - @ReservedTotalTokens,
                ConsumedLlmInputTokens = ConsumedLlmInputTokens + @InputTokens,
                ConsumedLlmOutputTokens = ConsumedLlmOutputTokens + @OutputTokens,
                ConsumedLlmTotalTokens = ConsumedLlmTotalTokens + @TotalTokens,
                UpdatedAt = SYSUTCDATETIME()
            WHERE RunAttemptId = @RunAttemptId
              AND LlmTokenAccountingVersion = 1
              AND ReservedLlmInputTokens >= @ReservedInputTokens
              AND ReservedLlmOutputTokens >= @ReservedOutputTokens
              AND ReservedLlmTotalTokens >= @ReservedTotalTokens
              AND @InputTokens <= MaxLlmInputTokens - ConsumedLlmInputTokens
              AND @OutputTokens <= MaxLlmOutputTokens - ConsumedLlmOutputTokens
              AND @TotalTokens <= MaxLlmTotalTokens - ConsumedLlmTotalTokens;
            """;
        settle.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = runAttemptId
        });
        AddSettlementParameters(settle, dispatch, usage);
        if (await settle.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DurableOperationIntegrityException(
                $"Run attempt {runAttemptId} token aggregates changed while settling dispatch {dispatch.DispatchNo}.");
        }
    }

    private static async Task<PersistedOperation?> LoadOperationByLogicalKeyAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid runAttemptId,
        string nodeKey,
        string actionKey,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = OperationSelect + """
            FROM agent.AgentLlmOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentLlmOperations_LogicalKey))
            WHERE o.RunAttemptId = @RunAttemptId AND o.NodeKey = @NodeKey AND o.ActionKey = @ActionKey;
            """;
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
        command.Parameters.Add(new SqlParameter("@NodeKey", SqlDbType.NVarChar, MaximumLogicalKeyLength) { Value = nodeKey });
        command.Parameters.Add(new SqlParameter("@ActionKey", SqlDbType.NVarChar, MaximumLogicalKeyLength) { Value = actionKey });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var operation = ReadOperation(reader);
        if (operation.RunAttemptId != runAttemptId ||
            !string.Equals(operation.NodeKey, nodeKey, StringComparison.Ordinal) ||
            !string.Equals(operation.ActionKey, actionKey, StringComparison.Ordinal))
        {
            throw Integrity(
                operation,
                "was returned for a different ordinal logical key; the SQL collation or unique index is incompatible");
        }
        return operation;
    }

    private static async Task<PersistedOperation?> LoadOperationByIdAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = OperationSelect + """
            FROM agent.AgentLlmOperations AS o WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentLlmOperations))
            WHERE o.OperationId = @OperationId;
            """;
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadOperation(reader) : null;
    }

    private static async Task EnsureNoLogicalHashCollisionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid runAttemptId,
        string nodeKey,
        string actionKey,
        string nodeKeyHash,
        string actionKeyHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT TOP (1) OperationId, NodeKey, ActionKey
            FROM agent.AgentLlmOperations WITH (UPDLOCK, HOLDLOCK, INDEX(IX_AgentLlmOperations_HashIntegrity))
            WHERE RunAttemptId = @RunAttemptId
              AND NodeKeyHash = @NodeKeyHash
              AND ActionKeyHash = @ActionKeyHash;
            """;
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
        command.Parameters.Add(new SqlParameter("@NodeKeyHash", SqlDbType.Char, 64) { Value = nodeKeyHash });
        command.Parameters.Add(new SqlParameter("@ActionKeyHash", SqlDbType.Char, 64) { Value = actionKeyHash });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return;
        var existingNodeKey = reader.GetString(1);
        var existingActionKey = reader.GetString(2);
        if (!string.Equals(existingNodeKey, nodeKey, StringComparison.Ordinal) ||
            !string.Equals(existingActionKey, actionKey, StringComparison.Ordinal))
        {
            throw new DurableOperationIntegrityException(
                $"A durable LLM logical-key SHA-256 collision was detected against operation {reader.GetGuid(0)}.");
        }
    }

    private static async Task<List<PersistedDispatch>> LoadDispatchesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        var dispatches = new List<PersistedDispatch>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT DispatchNo, Status, ModelId, RouteFingerprint, StructuredOutput, RequestHash,
                   CASE
                       WHEN RawResponse IS NULL
                         OR DATALENGTH(RawResponse) <= {DurableLlmPayloadLimits.MaximumRawResponseStorageBytes}
                       THEN RawResponse
                       ELSE NULL
                   END,
                   CONVERT(bigint, DATALENGTH(RawResponse)),
                   RawResponseHash, FailureClass, ErrorCode,
                   LlmTokenAccountingVersion, TokenAccountingState,
                   ReservedInputTokens, ReservedOutputTokens, ReservedTotalTokens,
                   InputTokens, OutputTokens, TotalTokens, TokenUsageSettledAt
            FROM agent.AgentLlmDispatchAttempts WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentLlmDispatchAttempts))
            WHERE OperationId = @OperationId
            ORDER BY DispatchNo;
            """;
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var rawResponseBytes = GetNullableInt64(reader, 7);
            if (rawResponseBytes is > DurableLlmPayloadLimits.MaximumRawResponseStorageBytes)
                throw new DurableOperationIntegrityException(
                    $"Durable LLM operation {operationId} dispatch {reader.GetInt32(0)} raw response " +
                    $"uses {rawResponseBytes} storage bytes, above the durable limit " +
                    $"{DurableLlmPayloadLimits.MaximumRawResponseStorageBytes}.");

            dispatches.Add(new PersistedDispatch(
                reader.GetInt32(0), (LlmDispatchStatus)reader.GetByte(1),
                reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.GetString(5),
                GetNullableString(reader, 6), rawResponseBytes, GetNullableString(reader, 8),
                GetNullableString(reader, 9), GetNullableString(reader, 10), reader.GetInt16(11),
                GetNullableByte(reader, 12) is { } accountingState
                    ? (LlmTokenAccountingState?)accountingState
                    : null,
                GetNullableInt64(reader, 13), GetNullableInt64(reader, 14), GetNullableInt64(reader, 15),
                GetNullableInt64(reader, 16), GetNullableInt64(reader, 17), GetNullableInt64(reader, 18),
                GetNullableDateTimeOffset(reader, 19)));
        }
        return dispatches;
    }

    private static async Task<PersistedOperation> RequireOperationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        var operation = await LoadOperationByIdAsync(connection, transaction, operationId, cancellationToken)
            ?? throw new DurableOperationIntegrityException(
                $"Durable LLM operation {operationId} does not exist.");
        EnsureOperationBelongsToLease(operation, lease);
        return operation;
    }

    private static async Task<LlmOperationSnapshot> LoadAndValidateSnapshotAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        PersistedOperation operation,
        CancellationToken cancellationToken)
    {
        var dispatches = await LoadDispatchesAsync(
            connection, transaction, operation.OperationId, cancellationToken);
        ValidateOperationIntegrity(operation, dispatches);
        return ToSnapshot(operation, dispatches);
    }

    private static async Task<LlmOperationSnapshot> ReloadSnapshotAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        var operation = await LoadOperationByIdAsync(connection, transaction, operationId, cancellationToken)
            ?? throw new DurableOperationIntegrityException(
                $"Durable LLM operation {operationId} disappeared during a state transition.");
        return await LoadAndValidateSnapshotAsync(connection, transaction, operation, cancellationToken);
    }

    private static async Task UpdateOperationStatusAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        Guid operationId,
        LlmOperationStatus status,
        CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE agent.AgentLlmOperations
            SET Status = @Status,
                LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken,
                UpdatedAt = SYSUTCDATETIME()
            WHERE OperationId = @OperationId;
            """;
        AddOperationLeaseParameters(update, lease, operationId);
        update.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt) { Value = (byte)status });
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DurableOperationIntegrityException(
                $"Durable LLM operation {operationId} disappeared during a state transition.");
    }

    private Task<T> ExecuteSerializableAsync<T>(
        Func<SqlConnection, SqlTransaction, Task<T>> action,
        CancellationToken cancellationToken) =>
        SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.LlmOperationStore,
            async retryCancellationToken =>
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync(retryCancellationToken);
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                    IsolationLevel.Serializable, retryCancellationToken);
                try
                {
                    var result = await action(connection, transaction);
                    await transaction.CommitAsync(retryCancellationToken);
                    return result;
                }
                catch (SqlException exception) when (exception.Number is 2601 or 2627)
                {
                    await TryRollbackAsync(transaction);
                    throw new DurableOperationIntegrityException(
                        "SQL Server rejected a durable LLM stable-key or dispatch identity collision.",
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
        catch (InvalidOperationException)
        {
            // The transaction may already be rolled back by SQL Server or a broken connection.
        }
        catch (SqlException)
        {
            // Preserve the original persistence exception.
        }
    }

    private static void EnsureFrozenContract(PersistedOperation operation, LlmOperationDefinition definition)
    {
        var mismatches = new List<string>();
        Compare(operation.OperationId, definition.OperationId, nameof(definition.OperationId));
        Compare(operation.InputHash, definition.InputHash, nameof(definition.InputHash));
        Compare(operation.ActionType, definition.ActionType, nameof(definition.ActionType));
        Compare(operation.HandlerVersion, definition.HandlerVersion, nameof(definition.HandlerVersion));
        Compare(operation.ResponseContractId, definition.ResponseContractId, nameof(definition.ResponseContractId));
        Compare(operation.ResponseContractVersion, definition.ResponseContractVersion, nameof(definition.ResponseContractVersion));
        Compare(operation.ParserVersion, definition.ParserVersion, nameof(definition.ParserVersion));
        Compare(operation.ValidatorVersion, definition.ValidatorVersion, nameof(definition.ValidatorVersion));
        Compare(operation.RouteModelId, definition.RouteModelId, nameof(definition.RouteModelId));
        Compare(operation.RouteFingerprint, definition.RouteFingerprint, nameof(definition.RouteFingerprint));
        Compare(operation.StructuredOutput, definition.StructuredOutput, nameof(definition.StructuredOutput));
        Compare(operation.SystemPromptHash, definition.SystemPromptHash, nameof(definition.SystemPromptHash));
        Compare(operation.UserPromptHash, definition.UserPromptHash, nameof(definition.UserPromptHash));

        if (mismatches.Count != 0)
            throw new DurableOperationDeterminismException(
                $"Durable LLM logical key ({definition.NodeKey}, {definition.ActionKey}) was reused with " +
                $"different frozen fields: {string.Join(", ", mismatches)}.");

        void Compare<T>(T persisted, T requested, string field)
        {
            if (!EqualityComparer<T>.Default.Equals(persisted, requested)) mismatches.Add(field);
        }
    }

    private static void EnsureDispatchRoute(
        PersistedOperation operation,
        IReadOnlyList<PersistedDispatch> dispatches,
        LlmDispatchAttemptDefinition attempt)
    {
        if (!string.Equals(operation.RouteModelId, attempt.ModelId, StringComparison.Ordinal) ||
            !string.Equals(operation.RouteFingerprint, attempt.RouteFingerprint, StringComparison.Ordinal))
            throw new DurableOperationDeterminismException(
                $"Durable LLM operation {operation.OperationId} attempted to change its frozen route.");

        var fallbackAuthorized = dispatches.Any(dispatch =>
            dispatch.Status == LlmDispatchStatus.DefinitiveFailure &&
            string.Equals(dispatch.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal));
        var expectedStructuredOutput = operation.StructuredOutput && !fallbackAuthorized;
        if (attempt.StructuredOutput != expectedStructuredOutput)
        {
            throw new DurableOperationDeterminismException(
                fallbackAuthorized
                    ? "After structured_output_unsupported, durable LLM dispatches must remain non-structured."
                    : "A durable LLM dispatch cannot change the frozen structured-output policy.");
        }
    }

    private static void ValidateOperationIntegrity(
        PersistedOperation operation,
        IReadOnlyList<PersistedDispatch> dispatches)
    {
        ValidatePersistedOperationFields(operation);
        if (!Enum.IsDefined(operation.Status))
            throw Integrity(operation, "contains an unknown operation status");
        if (!string.Equals(operation.NodeKeyHash, ComputeHash(operation.NodeKey), StringComparison.Ordinal) ||
            !string.Equals(operation.ActionKeyHash, ComputeHash(operation.ActionKey), StringComparison.Ordinal))
            throw Integrity(operation, "logical-key hash does not match the original key");
        if (operation.OperationId != OperationIdentity.CreateOperationId(
                operation.RunAttemptId, operation.NodeKey, operation.ActionKey,
                operation.ActionType, operation.InputHash))
            throw Integrity(operation, "OperationId does not match its deterministic identity fields");

        ValidatePersistedHash(operation, operation.InputHash, nameof(operation.InputHash));
        ValidatePersistedHash(operation, operation.RouteFingerprint, nameof(operation.RouteFingerprint));
        ValidatePersistedHash(operation, operation.SystemPromptHash, nameof(operation.SystemPromptHash));
        ValidatePersistedHash(operation, operation.UserPromptHash, nameof(operation.UserPromptHash));
        if (operation.ResponseContractVersion <= 0 || operation.AuthorizedDispatches < 0)
            throw Integrity(operation, "contains an invalid response-contract version or dispatch count");
        if (dispatches.Count != operation.AuthorizedDispatches)
            throw Integrity(operation, "authorized dispatch count does not match physical dispatch rows");

        ValidatePersistedOptionalText(
            operation, operation.FailureClass, MaximumFailureClassLength, nameof(operation.FailureClass));
        ValidatePersistedOptionalText(
            operation, operation.ErrorCode, MaximumErrorCodeLength, nameof(operation.ErrorCode));
        ValidatePersistedOptionalText(
            operation, operation.ManualRecoveryReasonCode, MaximumReasonCodeLength,
            nameof(operation.ManualRecoveryReasonCode));

        var fallbackSeen = false;
        for (var index = 0; index < dispatches.Count; index++)
        {
            var dispatch = dispatches[index];
            ValidatePersistedRequiredText(
                operation, dispatch.ModelId, MaximumModelIdLength,
                $"dispatch {dispatch.DispatchNo} ModelId");
            ValidatePersistedOptionalText(
                operation, dispatch.FailureClass, MaximumFailureClassLength,
                $"dispatch {dispatch.DispatchNo} FailureClass");
            ValidatePersistedOptionalText(
                operation, dispatch.ErrorCode, MaximumErrorCodeLength,
                $"dispatch {dispatch.DispatchNo} ErrorCode");
            if (dispatch.DispatchNo != index + 1 || !Enum.IsDefined(dispatch.Status))
                throw Integrity(operation, "contains a non-contiguous or unknown dispatch sequence");
            if (!string.Equals(dispatch.ModelId, operation.RouteModelId, StringComparison.Ordinal) ||
                !string.Equals(dispatch.RouteFingerprint, operation.RouteFingerprint, StringComparison.Ordinal))
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} changed the frozen route");
            ValidatePersistedHash(operation, dispatch.RouteFingerprint, $"dispatch {dispatch.DispatchNo} RouteFingerprint");
            ValidatePersistedHash(operation, dispatch.RequestHash, $"dispatch {dispatch.DispatchNo} RequestHash");
            ValidateDispatchTokenAccounting(operation, dispatch);

            var expectedStructuredOutput = operation.StructuredOutput && !fallbackSeen;
            if (dispatch.StructuredOutput != expectedStructuredOutput)
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} violates structured-output evolution");

            var hasAnyRaw = dispatch.RawResponse is not null || dispatch.RawResponseBytes is not null ||
                            dispatch.RawResponseHash is not null;
            var hasRaw = dispatch.RawResponse is not null && dispatch.RawResponseBytes is not null &&
                         dispatch.RawResponseHash is not null;
            var hasFailure = !string.IsNullOrWhiteSpace(dispatch.FailureClass) &&
                             !string.IsNullOrWhiteSpace(dispatch.ErrorCode);
            switch (dispatch.Status)
            {
                case LlmDispatchStatus.Authorized:
                    if (hasAnyRaw || hasFailure) throw Integrity(operation, $"authorized dispatch {dispatch.DispatchNo} contains an observation");
                    break;
                case LlmDispatchStatus.RawObserved:
                case LlmDispatchStatus.Accepted:
                    if (!hasRaw || hasFailure) throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has an invalid raw observation");
                    ValidateRawPayload(operation, dispatch);
                    break;
                case LlmDispatchStatus.Rejected:
                    if (!hasRaw || !hasFailure) throw Integrity(operation, $"rejected dispatch {dispatch.DispatchNo} has incomplete evidence");
                    ValidateRawPayload(operation, dispatch);
                    break;
                case LlmDispatchStatus.DefinitiveFailure:
                case LlmDispatchStatus.Indeterminate:
                    if (hasAnyRaw || !hasFailure) throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has invalid failure evidence");
                    break;
            }

            if (string.Equals(dispatch.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal))
            {
                if (dispatch.Status != LlmDispatchStatus.DefinitiveFailure || !dispatch.StructuredOutput || fallbackSeen)
                    throw Integrity(operation, "contains an invalid structured-output fallback marker");
                fallbackSeen = true;
            }

            if (index < dispatches.Count - 1 &&
                dispatch.Status != LlmDispatchStatus.Rejected &&
                !(dispatch.Status == LlmDispatchStatus.DefinitiveFailure &&
                  string.Equals(dispatch.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal)))
            {
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} is nonterminal but is followed by another dispatch");
            }
        }

        if (operation.AuthorizedDispatches == 0)
        {
            if (operation.Status is not (LlmOperationStatus.Prepared or LlmOperationStatus.Failed or LlmOperationStatus.ManualRecovery))
                throw Integrity(operation, "has no dispatch but is neither Prepared, finalization-Failed, nor ManualRecovery");
        }
        else if (operation.Status == LlmOperationStatus.Prepared)
        {
            throw Integrity(operation, "is Prepared after a physical dispatch was authorized");
        }

        var acceptedDispatches = dispatches.Count(dispatch => dispatch.Status == LlmDispatchStatus.Accepted);
        if (operation.Status == LlmOperationStatus.Verified)
        {
            if (operation.WinnerDispatchNo is null || operation.ParsedResponse is null ||
                operation.ParsedResponseBytes is null || operation.ParsedResponseHash is null)
                throw Integrity(operation, "is Verified without a complete canonical result");
            if (operation.WinnerDispatchNo <= 0 || operation.WinnerDispatchNo > dispatches.Count ||
                dispatches[operation.WinnerDispatchNo.Value - 1].Status != LlmDispatchStatus.Accepted)
                throw Integrity(operation, "has an invalid winning dispatch");
            if (acceptedDispatches != 1)
                throw Integrity(operation, "does not have exactly one accepted dispatch");
            if (operation.ParsedResponseBytes != operation.ParsedResponse.Length * 2L)
                throw Integrity(operation, "parsed response storage length does not match its UTF-16 payload");
            if (!DurableLlmPayloadLimits.IsWellFormedUtf16(operation.ParsedResponse))
                throw Integrity(operation, "parsed response contains malformed UTF-16");
            ValidatePersistedHash(operation, operation.ParsedResponseHash, nameof(operation.ParsedResponseHash));
            if (!string.Equals(ComputeHash(operation.ParsedResponse), operation.ParsedResponseHash, StringComparison.Ordinal))
                throw Integrity(operation, "parsed response hash does not match its payload");
            EnsureCanonicalPersistedJson(operation, operation.ParsedResponse);
        }
        else
        {
            if (operation.WinnerDispatchNo is not null || operation.ParsedResponse is not null ||
                operation.ParsedResponseBytes is not null || operation.ParsedResponseHash is not null)
                throw Integrity(operation, "contains a verified result while not Verified");
            if (acceptedDispatches != 0)
                throw Integrity(operation, "contains an accepted dispatch while the operation is not Verified");
        }

        if (operation.Status == LlmOperationStatus.Failed)
        {
            if (string.IsNullOrWhiteSpace(operation.FailureClass) ||
                string.IsNullOrWhiteSpace(operation.ErrorCode))
                throw Integrity(operation, "is Failed without complete logical failure evidence");
            if (operation.FailureClass.Length > MaximumFailureClassLength ||
                operation.ErrorCode.Length > MaximumErrorCodeLength)
                throw Integrity(operation, "contains oversized logical failure evidence");

            var failedLatest = dispatches.LastOrDefault();
            if (dispatches.Count == 0)
            {
                if (!string.Equals(operation.FailureClass, FinalizationFailureClass, StringComparison.Ordinal) ||
                    !string.Equals(operation.ErrorCode, FinalizationPreparedErrorCode, StringComparison.Ordinal))
                    throw Integrity(operation, "failed without a dispatch using an unknown finalization reason");
            }
            else if (failedLatest?.Status != LlmDispatchStatus.DefinitiveFailure ||
                     string.Equals(failedLatest.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal) ||
                     !string.Equals(operation.FailureClass, failedLatest.FailureClass, StringComparison.Ordinal) ||
                     !string.Equals(operation.ErrorCode, failedLatest.ErrorCode, StringComparison.Ordinal))
            {
                throw Integrity(operation, "logical failure evidence does not match its ordinary definitive failure dispatch");
            }
        }
        else if (operation.FailureClass is not null || operation.ErrorCode is not null)
        {
            throw Integrity(operation, "contains logical failure evidence while not Failed");
        }

        if (operation.Status == LlmOperationStatus.ManualRecovery)
        {
            if (string.IsNullOrWhiteSpace(operation.ManualRecoveryReasonCode))
                throw Integrity(operation, "is in ManualRecovery without a reason");
        }
        else if (operation.ManualRecoveryReasonCode is not null)
        {
            throw Integrity(operation, "contains a manual-recovery reason while not quarantined");
        }

        var latest = dispatches.LastOrDefault();
        if (operation.Status == LlmOperationStatus.RawObserved && latest?.Status != LlmDispatchStatus.RawObserved)
            throw Integrity(operation, "RawObserved status does not match the latest dispatch");
        if (operation.Status == LlmOperationStatus.Dispatched &&
            (latest?.Status is not (LlmDispatchStatus.Authorized or LlmDispatchStatus.Rejected or
                 LlmDispatchStatus.DefinitiveFailure or LlmDispatchStatus.Indeterminate) ||
             latest.Status == LlmDispatchStatus.DefinitiveFailure &&
             !string.Equals(latest.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal)))
            throw Integrity(operation, "Dispatched status does not match a replayable or unknown latest dispatch");
        if (operation.Status == LlmOperationStatus.Verified && latest?.Status != LlmDispatchStatus.Accepted)
            throw Integrity(operation, "Verified status does not match the latest dispatch");
    }

    private static void ValidateDispatchTokenAccounting(
        PersistedOperation operation,
        PersistedDispatch dispatch)
    {
        if (dispatch.LlmTokenAccountingVersion == 0)
        {
            if (dispatch.TokenAccountingState is not null || dispatch.ReservedInputTokens is not null ||
                dispatch.ReservedOutputTokens is not null || dispatch.ReservedTotalTokens is not null ||
                dispatch.InputTokens is not null || dispatch.OutputTokens is not null ||
                dispatch.TotalTokens is not null || dispatch.TokenUsageSettledAt is not null)
            {
                throw Integrity(operation, $"historical dispatch {dispatch.DispatchNo} contains fabricated token accounting");
            }
            return;
        }

        if (dispatch.LlmTokenAccountingVersion != 1 ||
            dispatch.TokenAccountingState is not (LlmTokenAccountingState.Held or
                LlmTokenAccountingState.Settled or LlmTokenAccountingState.Released) ||
            dispatch.ReservedInputTokens is null || dispatch.ReservedOutputTokens is null ||
            dispatch.ReservedTotalTokens is null || dispatch.ReservedInputTokens < 0 ||
            dispatch.ReservedOutputTokens < 0 || dispatch.ReservedTotalTokens <= 0 ||
            !IsAdditiveTriple(
                dispatch.ReservedInputTokens.Value,
                dispatch.ReservedOutputTokens.Value,
                dispatch.ReservedTotalTokens.Value))
        {
            throw Integrity(operation, $"dispatch {dispatch.DispatchNo} contains an invalid frozen token reservation");
        }

        if (dispatch.TokenAccountingState == LlmTokenAccountingState.Held)
        {
            if (dispatch.Status is not (LlmDispatchStatus.Authorized or
                    LlmDispatchStatus.DefinitiveFailure or LlmDispatchStatus.Indeterminate) ||
                dispatch.InputTokens is not null || dispatch.OutputTokens is not null ||
                dispatch.TotalTokens is not null || dispatch.TokenUsageSettledAt is not null)
            {
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} contains an invalid held token reservation");
            }
            return;
        }

        if (dispatch.TokenAccountingState == LlmTokenAccountingState.Released)
        {
            if (operation.Status != LlmOperationStatus.Failed ||
                !string.Equals(operation.HandlerVersion, RecoverableHandlerVersion, StringComparison.Ordinal) ||
                dispatch.Status != LlmDispatchStatus.DefinitiveFailure ||
                !IsRecoverablePreDispatchFailure(dispatch.FailureClass, dispatch.ErrorCode) ||
                !string.Equals(operation.FailureClass, dispatch.FailureClass, StringComparison.Ordinal) ||
                !string.Equals(operation.ErrorCode, dispatch.ErrorCode, StringComparison.Ordinal) ||
                dispatch.InputTokens is not null || dispatch.OutputTokens is not null ||
                dispatch.TotalTokens is not null || dispatch.TokenUsageSettledAt is not null)
            {
                throw Integrity(operation,
                    $"dispatch {dispatch.DispatchNo} contains an invalid recovered token reservation");
            }
            return;
        }

        if (dispatch.Status is not (LlmDispatchStatus.RawObserved or LlmDispatchStatus.Accepted or
                LlmDispatchStatus.Rejected or LlmDispatchStatus.DefinitiveFailure) ||
            dispatch.InputTokens is null || dispatch.OutputTokens is null || dispatch.TotalTokens is null ||
            dispatch.TokenUsageSettledAt is null ||
            !IsAdditiveTriple(
                dispatch.InputTokens.Value,
                dispatch.OutputTokens.Value,
                dispatch.TotalTokens.Value) ||
            dispatch.InputTokens > dispatch.ReservedInputTokens ||
            dispatch.OutputTokens > dispatch.ReservedOutputTokens ||
            dispatch.TotalTokens > dispatch.ReservedTotalTokens)
        {
            throw Integrity(operation, $"dispatch {dispatch.DispatchNo} contains invalid settled token usage");
        }
    }

    private static bool IsRecoverablePreDispatchFailure(string? failureClass, string? errorCode) =>
        string.Equals(failureClass, RequestBufferAdmissionFailureClass, StringComparison.Ordinal) &&
        string.Equals(errorCode, RequestBufferUnavailableErrorCode, StringComparison.Ordinal) ||
        string.Equals(failureClass, RequestBodyLimitFailureClass, StringComparison.Ordinal) &&
        string.Equals(errorCode, RequestBodyTooLargeErrorCode, StringComparison.Ordinal);

    private static void ValidateRawPayload(PersistedOperation operation, PersistedDispatch dispatch)
    {
        if (dispatch.RawResponseBytes != dispatch.RawResponse!.Length * 2L)
            throw Integrity(operation, $"dispatch {dispatch.DispatchNo} raw response storage length does not match its UTF-16 payload");
        if (!DurableLlmPayloadLimits.IsWellFormedUtf16(dispatch.RawResponse))
            throw Integrity(operation, $"dispatch {dispatch.DispatchNo} raw response contains malformed UTF-16");
        ValidatePersistedHash(operation, dispatch.RawResponseHash!, $"dispatch {dispatch.DispatchNo} RawResponseHash");
        if (!string.Equals(ComputeHash(dispatch.RawResponse!), dispatch.RawResponseHash, StringComparison.Ordinal))
            throw Integrity(operation, $"dispatch {dispatch.DispatchNo} raw response hash does not match its payload");
    }

    private static void EnsureCanonicalPersistedJson(PersistedOperation operation, string value)
    {
        try
        {
            EnsureCanonicalJson(value);
        }
        catch (DurableOperationDeterminismException exception)
        {
            throw Integrity(operation, "parsed response is not canonical JSON", exception);
        }
    }

    private static void EnsureCanonicalJson(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                throw new DurableOperationDeterminismException("Verified canonical JSON cannot be null or undefined.");
            var canonical = CanonicalJsonV1.Serialize(document.RootElement);
            if (!string.Equals(canonical, value, StringComparison.Ordinal))
                throw new DurableOperationDeterminismException(
                    $"Verified response is not canonical under {CanonicalJsonV1.VersionName}.");
        }
        catch (JsonException exception)
        {
            throw new DurableOperationDeterminismException("Verified response is not valid JSON.", exception);
        }
    }

    private static void EnsureSameRawObservation(
        PersistedDispatch dispatch,
        string rawResponse,
        string rawResponseHash,
        LlmTokenUsage usage)
    {
        if (!string.Equals(dispatch.RawResponse, rawResponse, StringComparison.Ordinal) ||
            !string.Equals(dispatch.RawResponseHash, rawResponseHash, StringComparison.Ordinal))
        {
            throw new DurableOperationDeterminismException(
                $"Dispatch {dispatch.DispatchNo} raw response observation is already frozen with different bytes.");
        }
        EnsureSameTokenSettlement(dispatch, usage);
    }

    private static void EnsureHeldTokenReservation(
        PersistedOperation operation,
        PersistedDispatch dispatch)
    {
        if (dispatch.LlmTokenAccountingVersion != 1 ||
            dispatch.TokenAccountingState != LlmTokenAccountingState.Held ||
            dispatch.ReservedInputTokens is null || dispatch.ReservedOutputTokens is null ||
            dispatch.ReservedTotalTokens is null || dispatch.InputTokens is not null ||
            dispatch.OutputTokens is not null || dispatch.TotalTokens is not null ||
            dispatch.TokenUsageSettledAt is not null)
        {
            throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has no valid held token reservation");
        }
    }

    private static void EnsureUsageWithinReservation(
        PersistedDispatch dispatch,
        LlmTokenUsage usage)
    {
        if (dispatch.ReservedInputTokens is null || dispatch.ReservedOutputTokens is null ||
            dispatch.ReservedTotalTokens is null || usage.InputTokens > dispatch.ReservedInputTokens.Value ||
            usage.OutputTokens > dispatch.ReservedOutputTokens.Value ||
            usage.TotalTokens > dispatch.ReservedTotalTokens.Value)
        {
            throw new DurableOperationDeterminismException(
                $"Dispatch {dispatch.DispatchNo} token usage exceeds its frozen reservation.");
        }
    }

    private static void EnsureSameTokenSettlement(
        PersistedDispatch dispatch,
        LlmTokenUsage usage)
    {
        if (dispatch.TokenAccountingState != LlmTokenAccountingState.Settled ||
            dispatch.InputTokens != usage.InputTokens ||
            dispatch.OutputTokens != usage.OutputTokens ||
            dispatch.TotalTokens != usage.TotalTokens ||
            dispatch.TokenUsageSettledAt is null)
        {
            throw new DurableOperationDeterminismException(
                $"Dispatch {dispatch.DispatchNo} token usage is already frozen with different accounting.");
        }
    }

    private static void EnsurePayloadHash(string payload, string suppliedHash, string description)
    {
        if (!string.Equals(ComputeHash(payload), suppliedHash, StringComparison.Ordinal))
            throw new DurableOperationDeterminismException(
                $"The supplied {description} hash does not match the UTF-8 payload bytes.");
    }

    private static void EnsureOperationBelongsToLease(
        PersistedOperation operation,
        AgentJournalExecutionLease lease)
    {
        if (operation.RunAttemptId != lease.RunAttemptId)
            throw new DurableOperationIntegrityException(
                $"Durable LLM operation {operation.OperationId} belongs to run attempt {operation.RunAttemptId}, " +
                $"not {lease.RunAttemptId}.");
    }

    private static void EnsureNonterminal(PersistedOperation operation, string action)
    {
        if (operation.Status is LlmOperationStatus.Verified or LlmOperationStatus.Failed or LlmOperationStatus.ManualRecovery)
            throw new DurableOperationDeterminismException(
                $"Terminal durable LLM operation {operation.OperationId} cannot {action} from {operation.Status}.");
    }

    private static void EnsureLatestDispatch(PersistedOperation operation, int dispatchNo)
    {
        if (dispatchNo != operation.AuthorizedDispatches)
            throw new DurableOperationDeterminismException(
                $"Dispatch {dispatchNo} is not the latest authorized dispatch for operation {operation.OperationId}.");
    }

    private static PersistedDispatch RequireDispatch(
        IReadOnlyList<PersistedDispatch> dispatches,
        Guid operationId,
        int dispatchNo) =>
        dispatches.FirstOrDefault(item => item.DispatchNo == dispatchNo)
        ?? throw new DurableOperationUnknownDispatchException(
            $"Durable LLM operation {operationId} has no dispatch {dispatchNo}.");

    private static LlmOperationSnapshot ToSnapshot(
        PersistedOperation operation,
        IReadOnlyList<PersistedDispatch> dispatches) =>
        new(
            operation.OperationId,
            operation.RunAttemptId,
            operation.NodeKey,
            operation.ActionKey,
            operation.InputHash,
            operation.Status,
            operation.RouteModelId,
            operation.RouteFingerprint,
            operation.StructuredOutput,
            operation.AuthorizedDispatches,
            operation.WinnerDispatchNo,
            operation.ParsedResponse,
            operation.ParsedResponseHash,
            dispatches.Select(dispatch => new LlmDispatchSnapshot(
                dispatch.DispatchNo,
                dispatch.Status,
                dispatch.ModelId,
                dispatch.RouteFingerprint,
                dispatch.StructuredOutput,
                dispatch.RequestHash,
                dispatch.RawResponse,
                dispatch.RawResponseHash,
                dispatch.FailureClass,
                dispatch.ErrorCode,
                dispatch.ReservedInputTokens ?? 0,
                dispatch.ReservedOutputTokens ?? 0,
                dispatch.ReservedTotalTokens ?? 0,
                dispatch.TokenAccountingState,
                dispatch.InputTokens,
                dispatch.OutputTokens,
                dispatch.TotalTokens)).ToArray(),
            operation.FailureClass,
            operation.ErrorCode);

    private static PersistedOperation ReadOperation(SqlDataReader reader)
    {
        var parsedResponseBytes = GetNullableInt64(reader, 22);
        if (parsedResponseBytes is > DurableLlmPayloadLimits.MaximumParsedResponseStorageBytes)
            throw new DurableOperationIntegrityException(
                $"Durable LLM operation {reader.GetGuid(0)} parsed response uses {parsedResponseBytes} storage bytes, " +
                $"above the durable limit {DurableLlmPayloadLimits.MaximumParsedResponseStorageBytes}.");

        return new PersistedOperation(
            reader.GetGuid(0), reader.GetGuid(1),
            reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5),
            reader.GetString(6), reader.GetString(7), reader.GetString(8),
            reader.GetString(9), reader.GetInt32(10), reader.GetString(11), reader.GetString(12),
            reader.GetString(13), reader.GetString(14), reader.GetBoolean(15),
            reader.GetString(16), reader.GetString(17), (LlmOperationStatus)reader.GetByte(18),
            reader.GetInt32(19), GetNullableInt32(reader, 20),
            GetNullableString(reader, 21), parsedResponseBytes,
            GetNullableString(reader, 23), GetNullableString(reader, 24),
            GetNullableString(reader, 25), GetNullableString(reader, 26));
    }

    private static void AddLeaseParameters(SqlCommand command, AgentJournalExecutionLease lease)
    {
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = lease.RunId });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = lease.RunAttemptId });
        command.Parameters.Add(new SqlParameter("@AttemptNo", SqlDbType.Int) { Value = lease.AttemptNo });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, MaximumLeaseOwnerLength)
        {
            Value = lease.LeaseOwner
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });
    }

    private static void AddOperationLeaseParameters(
        SqlCommand command,
        AgentJournalExecutionLease lease,
        Guid operationId)
    {
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, MaximumLeaseOwnerLength)
        {
            Value = lease.LeaseOwner
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });
    }

    private static void AddFrozenBudgetParameters(
        SqlCommand command,
        AgentJournalExecutionLease lease)
    {
        command.Parameters.Add(new SqlParameter("@MaxLlmDispatches", SqlDbType.Int)
        {
            Value = lease.MaxLlmDispatches
        });
        command.Parameters.Add(new SqlParameter("@MaxLlmInputTokens", SqlDbType.BigInt)
        {
            Value = lease.MaxLlmInputTokens
        });
        command.Parameters.Add(new SqlParameter("@MaxLlmOutputTokens", SqlDbType.BigInt)
        {
            Value = lease.MaxLlmOutputTokens
        });
        command.Parameters.Add(new SqlParameter("@MaxLlmTotalTokens", SqlDbType.BigInt)
        {
            Value = lease.MaxLlmTotalTokens
        });
    }

    private static void AddSettlementParameters(
        SqlCommand command,
        PersistedDispatch dispatch,
        LlmTokenUsage usage)
    {
        command.Parameters.Add(new SqlParameter("@ReservedInputTokens", SqlDbType.BigInt)
        {
            Value = dispatch.ReservedInputTokens!.Value
        });
        command.Parameters.Add(new SqlParameter("@ReservedOutputTokens", SqlDbType.BigInt)
        {
            Value = dispatch.ReservedOutputTokens!.Value
        });
        command.Parameters.Add(new SqlParameter("@ReservedTotalTokens", SqlDbType.BigInt)
        {
            Value = dispatch.ReservedTotalTokens!.Value
        });
        command.Parameters.Add(new SqlParameter("@InputTokens", SqlDbType.BigInt) { Value = usage.InputTokens });
        command.Parameters.Add(new SqlParameter("@OutputTokens", SqlDbType.BigInt) { Value = usage.OutputTokens });
        command.Parameters.Add(new SqlParameter("@TotalTokens", SqlDbType.BigInt) { Value = usage.TotalTokens });
    }

    private static void AddDefinitionParameters(
        SqlCommand command,
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition,
        string nodeKeyHash,
        string actionKeyHash)
    {
        AddOperationLeaseParameters(command, lease, definition.OperationId);
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = lease.RunAttemptId });
        command.Parameters.Add(new SqlParameter("@NodeKey", SqlDbType.NVarChar, MaximumLogicalKeyLength) { Value = definition.NodeKey });
        command.Parameters.Add(new SqlParameter("@NodeKeyHash", SqlDbType.Char, 64) { Value = nodeKeyHash });
        command.Parameters.Add(new SqlParameter("@ActionKey", SqlDbType.NVarChar, MaximumLogicalKeyLength) { Value = definition.ActionKey });
        command.Parameters.Add(new SqlParameter("@ActionKeyHash", SqlDbType.Char, 64) { Value = actionKeyHash });
        command.Parameters.Add(new SqlParameter("@InputHash", SqlDbType.Char, 64) { Value = definition.InputHash });
        command.Parameters.Add(new SqlParameter("@ActionType", SqlDbType.NVarChar, MaximumActionTypeLength) { Value = definition.ActionType });
        command.Parameters.Add(new SqlParameter("@HandlerVersion", SqlDbType.NVarChar, MaximumVersionLength) { Value = definition.HandlerVersion });
        command.Parameters.Add(new SqlParameter("@ResponseContractId", SqlDbType.NVarChar, MaximumContractIdLength) { Value = definition.ResponseContractId });
        command.Parameters.Add(new SqlParameter("@ResponseContractVersion", SqlDbType.Int) { Value = definition.ResponseContractVersion });
        command.Parameters.Add(new SqlParameter("@ParserVersion", SqlDbType.NVarChar, MaximumVersionLength) { Value = definition.ParserVersion });
        command.Parameters.Add(new SqlParameter("@ValidatorVersion", SqlDbType.NVarChar, MaximumVersionLength) { Value = definition.ValidatorVersion });
        command.Parameters.Add(new SqlParameter("@RouteModelId", SqlDbType.NVarChar, MaximumModelIdLength) { Value = definition.RouteModelId });
        command.Parameters.Add(new SqlParameter("@RouteFingerprint", SqlDbType.Char, 64) { Value = definition.RouteFingerprint });
        command.Parameters.Add(new SqlParameter("@StructuredOutput", SqlDbType.Bit) { Value = definition.StructuredOutput });
        command.Parameters.Add(new SqlParameter("@SystemPromptHash", SqlDbType.Char, 64) { Value = definition.SystemPromptHash });
        command.Parameters.Add(new SqlParameter("@UserPromptHash", SqlDbType.Char, 64) { Value = definition.UserPromptHash });
    }

    private static void AddDispatchAttemptParameters(SqlCommand command, LlmDispatchAttemptDefinition attempt)
    {
        command.Parameters.Add(new SqlParameter("@ModelId", SqlDbType.NVarChar, MaximumModelIdLength) { Value = attempt.ModelId });
        command.Parameters.Add(new SqlParameter("@RouteFingerprint", SqlDbType.Char, 64) { Value = attempt.RouteFingerprint });
        command.Parameters.Add(new SqlParameter("@StructuredOutput", SqlDbType.Bit) { Value = attempt.StructuredOutput });
        command.Parameters.Add(new SqlParameter("@RequestHash", SqlDbType.Char, 64) { Value = attempt.RequestHash });
        command.Parameters.Add(new SqlParameter("@ReservedInputTokens", SqlDbType.BigInt) { Value = attempt.ReservedInputTokens });
        command.Parameters.Add(new SqlParameter("@ReservedOutputTokens", SqlDbType.BigInt) { Value = attempt.ReservedOutputTokens });
        command.Parameters.Add(new SqlParameter("@ReservedTotalTokens", SqlDbType.BigInt) { Value = attempt.ReservedTotalTokens });
    }

    private static void ValidateLease(AgentJournalExecutionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty || lease.RunId == Guid.Empty || lease.RunAttemptId == Guid.Empty)
            throw new ArgumentException("Durable LLM lease identities must not be empty.", nameof(lease));
        if (lease.AttemptNo <= 0 || lease.FencingToken <= 0 || lease.MaxLlmDispatches <= 0 ||
            lease.MaxLlmInputTokens <= 0 || lease.MaxLlmOutputTokens <= 0 || lease.MaxLlmTotalTokens <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lease),
                "Durable LLM lease attempt, fence, dispatch budget, and token maxima must be positive.");
        }
        if (lease.MaxLlmTotalTokens - lease.MaxLlmInputTokens > lease.MaxLlmOutputTokens)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lease),
                "Durable LLM total token ceiling cannot exceed the sum of its input and output ceilings.");
        }
        ValidateRequiredLength(lease.LeaseOwner, MaximumLeaseOwnerLength, nameof(lease.LeaseOwner));
        ValidateRequiredLength(lease.WorkerVersion, MaximumVersionLength, nameof(lease.WorkerVersion));
        ValidateRequiredLength(lease.OrchestratorVersion, MaximumVersionLength, nameof(lease.OrchestratorVersion));
    }

    private static void ValidateDefinition(
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ValidateOperationId(definition.OperationId);
        ValidateIdentityComponent(definition.NodeKey, MaximumLogicalKeyLength, nameof(definition.NodeKey));
        ValidateIdentityComponent(definition.ActionKey, MaximumLogicalKeyLength, nameof(definition.ActionKey));
        ValidateHash(definition.InputHash, nameof(definition.InputHash));
        ValidateIdentityComponent(definition.ActionType, MaximumActionTypeLength, nameof(definition.ActionType));
        ValidateRequiredLength(definition.HandlerVersion, MaximumVersionLength, nameof(definition.HandlerVersion));
        ValidateRequiredLength(definition.ResponseContractId, MaximumContractIdLength, nameof(definition.ResponseContractId));
        if (definition.ResponseContractVersion <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(definition.ResponseContractVersion),
                "The durable LLM response-contract version must be positive.");
        ValidateRequiredLength(definition.ParserVersion, MaximumVersionLength, nameof(definition.ParserVersion));
        ValidateRequiredLength(definition.ValidatorVersion, MaximumVersionLength, nameof(definition.ValidatorVersion));
        ValidateRequiredLength(definition.RouteModelId, MaximumModelIdLength, nameof(definition.RouteModelId));
        ValidateHash(definition.RouteFingerprint, nameof(definition.RouteFingerprint));
        ValidateHash(definition.SystemPromptHash, nameof(definition.SystemPromptHash));
        ValidateHash(definition.UserPromptHash, nameof(definition.UserPromptHash));

        var expectedOperationId = OperationIdentity.CreateOperationId(
            lease.RunAttemptId,
            definition.NodeKey,
            definition.ActionKey,
            definition.ActionType,
            definition.InputHash);
        if (definition.OperationId != expectedOperationId)
        {
            throw new DurableOperationDeterminismException(
                $"Durable LLM OperationId {definition.OperationId} does not match its stable identity fields " +
                $"(expected {expectedOperationId}).");
        }
    }

    private static void ValidateDispatchAttempt(LlmDispatchAttemptDefinition attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ValidateRequiredLength(attempt.ModelId, MaximumModelIdLength, nameof(attempt.ModelId));
        ValidateHash(attempt.RouteFingerprint, nameof(attempt.RouteFingerprint));
        ValidateHash(attempt.RequestHash, nameof(attempt.RequestHash));
        if (attempt.ReservedInputTokens < 0 || attempt.ReservedOutputTokens < 0 ||
            attempt.ReservedTotalTokens <= 0 ||
            !IsAdditiveTriple(
                attempt.ReservedInputTokens,
                attempt.ReservedOutputTokens,
                attempt.ReservedTotalTokens))
        {
            throw new ArgumentOutOfRangeException(
                nameof(attempt),
                "Durable LLM token reservations must be non-negative, additive, and have a positive total.");
        }
    }

    private static void ValidateTokenUsage(LlmTokenUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        if (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.TotalTokens < 0 ||
            !IsAdditiveTriple(usage.InputTokens, usage.OutputTokens, usage.TotalTokens))
        {
            throw new ArgumentOutOfRangeException(
                nameof(usage),
                "Durable LLM token usage must be non-negative and additive.");
        }
    }

    private static bool IsAdditiveTriple(long inputTokens, long outputTokens, long totalTokens) =>
        inputTokens >= 0 && outputTokens >= 0 && totalTokens >= 0 &&
        inputTokens <= totalTokens && outputTokens == totalTokens - inputTokens;

    private static void ValidateOperationId(Guid operationId)
    {
        if (operationId == Guid.Empty)
            throw new ArgumentException("Durable LLM operation ID must not be empty.", nameof(operationId));
    }

    private static void ValidateDispatchNo(int dispatchNo)
    {
        if (dispatchNo <= 0)
            throw new ArgumentOutOfRangeException(nameof(dispatchNo), "Dispatch number must be positive.");
    }

    private static void ValidatePayloadLength(string value, int maximumCharacters, string parameterName)
    {
        if (value.Length > maximumCharacters)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value.Length,
                $"Durable LLM payload must not exceed {maximumCharacters} UTF-16 code units.");
        }
    }

    private static void ValidateWellFormedUtf16(string value, string payloadName)
    {
        if (!DurableLlmPayloadLimits.IsWellFormedUtf16(value))
            throw new DurableOperationIntegrityException(
                $"Durable LLM {payloadName} contains malformed UTF-16.");
    }

    private static void ValidateHash(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (!IsHash(value))
        {
            throw new ArgumentException(
                "A durable LLM SHA-256 value must contain exactly 64 lower-case hexadecimal characters.",
                parameterName);
        }
    }

    private static bool IsHash(string value)
    {
        if (value.Length != 64) return false;
        foreach (var character in value)
        {
            if (!((character >= '0' && character <= '9') ||
                  (character >= 'a' && character <= 'f')))
                return false;
        }
        return true;
    }

    private static void ValidatePersistedHash(
        PersistedOperation operation,
        string? value,
        string field)
    {
        if (value is null || !IsHash(value))
            throw Integrity(operation, $"contains an invalid {field} SHA-256 value");
    }

    private static void ValidateRequiredLength(string value, int maximumLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("The value cannot be empty or whitespace.", parameterName);
        if (value.Length > maximumLength)
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"The value cannot exceed {maximumLength} UTF-16 code units.");
        if (!DurableLlmPayloadLimits.IsWellFormedUtf16(value))
            throw new ArgumentException("The value contains malformed UTF-16.", parameterName);
    }

    private static void ValidateIdentityComponent(string value, int maximumLength, string parameterName)
    {
        ValidateRequiredLength(value, maximumLength, parameterName);
        var normalized = value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Normalize(NormalizationForm.FormC);
        if (normalized.Contains('\n'))
            throw new ArgumentException("A durable LLM identity component cannot contain line breaks.", parameterName);
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
            throw new ArgumentException("A durable LLM identity component must already be NFC normalized.", parameterName);
    }

    private static void ValidatePersistedOperationFields(PersistedOperation operation)
    {
        try
        {
            ValidateIdentityComponent(operation.NodeKey, MaximumLogicalKeyLength, nameof(operation.NodeKey));
            ValidateIdentityComponent(operation.ActionKey, MaximumLogicalKeyLength, nameof(operation.ActionKey));
            ValidateIdentityComponent(operation.ActionType, MaximumActionTypeLength, nameof(operation.ActionType));
            ValidateRequiredLength(operation.HandlerVersion, MaximumVersionLength, nameof(operation.HandlerVersion));
            ValidateRequiredLength(operation.ResponseContractId, MaximumContractIdLength, nameof(operation.ResponseContractId));
            ValidateRequiredLength(operation.ParserVersion, MaximumVersionLength, nameof(operation.ParserVersion));
            ValidateRequiredLength(operation.ValidatorVersion, MaximumVersionLength, nameof(operation.ValidatorVersion));
            ValidateRequiredLength(operation.RouteModelId, MaximumModelIdLength, nameof(operation.RouteModelId));
        }
        catch (ArgumentException exception)
        {
            throw Integrity(operation, "contains an invalid frozen logical contract field", exception);
        }
    }

    private static void ValidatePersistedRequiredText(
        PersistedOperation operation,
        string value,
        int maximumLength,
        string field)
    {
        try
        {
            ValidateRequiredLength(value, maximumLength, field);
        }
        catch (ArgumentException exception)
        {
            throw Integrity(operation, $"contains invalid {field} text", exception);
        }
    }

    private static void ValidatePersistedOptionalText(
        PersistedOperation operation,
        string? value,
        int maximumLength,
        string field)
    {
        if (value is null) return;
        ValidatePersistedRequiredText(operation, value, maximumLength, field);
    }

    private static string ComputeHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string? GetNullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static int? GetNullableInt32(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static long? GetNullableInt64(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static byte? GetNullableByte(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetByte(ordinal);

    private static DateTimeOffset? GetNullableDateTimeOffset(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDateTimeOffset(ordinal);

    private static DurableOperationLeaseRejectedException LeaseRejected(AgentJournalExecutionLease lease) =>
        new(
            $"The durable LLM lease for job {lease.JobId}, run attempt {lease.RunAttemptId}, " +
            $"owner '{lease.LeaseOwner}', and fencing token {lease.FencingToken} is not current, unexpired, " +
            "or attached to a Running, non-finalizing run attempt.");

    private static DurableOperationIntegrityException Integrity(
        PersistedOperation operation,
        string problem,
        Exception? innerException = null) =>
        new($"Durable LLM operation {operation.OperationId} {problem}.", innerException);

    private static readonly string OperationSelect =
        "SELECT o.OperationId, o.RunAttemptId, o.NodeKey, o.NodeKeyHash, o.ActionKey, o.ActionKeyHash, " +
        "o.InputHash, o.ActionType, o.HandlerVersion, o.ResponseContractId, o.ResponseContractVersion, " +
        "o.ParserVersion, o.ValidatorVersion, o.RouteModelId, o.RouteFingerprint, o.StructuredOutput, " +
        "o.SystemPromptHash, o.UserPromptHash, o.Status, o.AuthorizedDispatches, o.WinnerDispatchNo, " +
        "CASE WHEN o.ParsedResponse IS NULL OR DATALENGTH(o.ParsedResponse) <= " +
        DurableLlmPayloadLimits.MaximumParsedResponseStorageBytes +
        " THEN o.ParsedResponse ELSE NULL END, " +
        "CONVERT(bigint, DATALENGTH(o.ParsedResponse)), o.ParsedResponseHash, o.FailureClass, " +
        "o.ErrorCode, o.ManualRecoveryReasonCode ";

    private sealed record RunBudget(
        int MaxLlmDispatches,
        int AuthorizedDispatches,
        short LlmTokenAccountingVersion,
        long MaxLlmInputTokens,
        long MaxLlmOutputTokens,
        long MaxLlmTotalTokens,
        long ReservedLlmInputTokens,
        long ReservedLlmOutputTokens,
        long ReservedLlmTotalTokens,
        long ConsumedLlmInputTokens,
        long ConsumedLlmOutputTokens,
        long ConsumedLlmTotalTokens);
    private sealed record FinalizingRunAttempt(
        RunAttemptStatus Status,
        RunAttemptStatus? FinalizationTargetStatus);

    private sealed record PersistedOperation(
        Guid OperationId,
        Guid RunAttemptId,
        string NodeKey,
        string NodeKeyHash,
        string ActionKey,
        string ActionKeyHash,
        string InputHash,
        string ActionType,
        string HandlerVersion,
        string ResponseContractId,
        int ResponseContractVersion,
        string ParserVersion,
        string ValidatorVersion,
        string RouteModelId,
        string RouteFingerprint,
        bool StructuredOutput,
        string SystemPromptHash,
        string UserPromptHash,
        LlmOperationStatus Status,
        int AuthorizedDispatches,
        int? WinnerDispatchNo,
        string? ParsedResponse,
        long? ParsedResponseBytes,
        string? ParsedResponseHash,
        string? FailureClass,
        string? ErrorCode,
        string? ManualRecoveryReasonCode);

    private sealed record PersistedDispatch(
        int DispatchNo,
        LlmDispatchStatus Status,
        string ModelId,
        string RouteFingerprint,
        bool StructuredOutput,
        string RequestHash,
        string? RawResponse,
        long? RawResponseBytes,
        string? RawResponseHash,
        string? FailureClass,
        string? ErrorCode,
        short LlmTokenAccountingVersion,
        LlmTokenAccountingState? TokenAccountingState,
        long? ReservedInputTokens,
        long? ReservedOutputTokens,
        long? ReservedTotalTokens,
        long? InputTokens,
        long? OutputTokens,
        long? TotalTokens,
        DateTimeOffset? TokenUsageSettledAt);
}




