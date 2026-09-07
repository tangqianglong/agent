using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.LlmTokenLedgerAudit;

public static class LlmTokenLedgerAuditScanner
{
    private const string RequestBufferFailureClass = "local_request_buffer_admission";
    private const string RequestBufferErrorCode = "request_buffer_unavailable";
    private const string RequestBodyFailureClass = "local_request_body_limit";
    private const string RequestBodyErrorCode = "request_body_too_large";

    public static LlmTokenLedgerAuditReport Scan(
        LlmTokenLedgerSourceSnapshot snapshot,
        LlmTokenLedgerAuditMode mode)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var issues = new IssueCollector();
        if (!snapshot.Permissions.IsSelectOnly)
            issues.Add(LlmTokenLedgerIssueCode.IdentityHasMutationPermissions, "sql-identity", "effective-permissions");

        var runs = BuildRunIndex(snapshot.RunAttempts, issues);
        var operations = BuildOperationIndex(snapshot.Operations, issues);
        var dispatches = BuildDispatchIndex(snapshot.Dispatches, issues);
        var recoveries = BuildRecoveryIndexes(snapshot.Recoveries, issues);

        foreach (var recovery in snapshot.Recoveries)
        {
            if (!HasValidRecoveryEvidence(recovery, snapshot.CapturedAtUtc))
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.InvalidRecoveryEvidence,
                    "llm-token-reservation-recovery",
                    recovery.RecoveryId);
            }

            var dispatchKey = new DispatchKey(recovery.OperationId, recovery.DispatchNo);
            if (!dispatches.TryGetValue(dispatchKey, out var dispatch) || dispatch.TokenAccountingState != 2)
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.OrphanRecoveryEvidence,
                    "llm-token-reservation-recovery",
                    recovery.RecoveryId);
            }
        }

        var runAggregates = runs.Keys.ToDictionary(id => id, _ => new RunAggregate());
        var operationAggregates = operations.Keys.ToDictionary(id => id, _ => new OperationAggregate());
        var matchedRecoveriesByRun = runs.Keys.ToDictionary(
            id => id,
            _ => new List<LlmTokenReservationRecoveryRecord>());

        long authorizedOnRuns = 0;
        long authorizedOnOperations = 0;
        var reservedOnRuns = LlmTokenTriple.Zero;
        var consumedOnRuns = LlmTokenTriple.Zero;
        var heldDispatchReservations = LlmTokenTriple.Zero;
        var settledDispatchUsage = LlmTokenTriple.Zero;
        var expiredHeldReservations = LlmTokenTriple.Zero;
        var terminalHeldReservations = LlmTokenTriple.Zero;

        var versionZeroRuns = 0;
        var versionOneRuns = 0;
        var runningRuns = 0;
        var manualRecoveryRuns = 0;

        foreach (var run in runs.Values)
        {
            authorizedOnRuns += run.AuthorizedLlmDispatches;
            reservedOnRuns = reservedOnRuns.Add(
                run.ReservedLlmInputTokens,
                run.ReservedLlmOutputTokens,
                run.ReservedLlmTotalTokens);
            consumedOnRuns = consumedOnRuns.Add(
                run.ConsumedLlmInputTokens,
                run.ConsumedLlmOutputTokens,
                run.ConsumedLlmTotalTokens);

            if (run.Status > 4 || run.FencingToken < 0)
                issues.Add(LlmTokenLedgerIssueCode.InvalidRunAttemptInvariant, "run-attempt", run.RunAttemptId);
            if (run.Status == 0)
            {
                runningRuns++;
                if (mode == LlmTokenLedgerAuditMode.Quiescent)
                    issues.Add(LlmTokenLedgerIssueCode.QuiescentRunningAttempt, "run-attempt", run.RunAttemptId);
            }
            if (run.Status == 3)
                manualRecoveryRuns++;

            switch (run.LlmTokenAccountingVersion)
            {
                case 0:
                    versionZeroRuns++;
                    break;
                case 1:
                    versionOneRuns++;
                    break;
                default:
                    issues.Add(
                        LlmTokenLedgerIssueCode.UnknownRunTokenAccountingVersion,
                        "run-attempt",
                        run.RunAttemptId);
                    break;
            }

            if (!HasValidRunBudget(run))
                issues.Add(LlmTokenLedgerIssueCode.InvalidRunBudgetInvariant, "run-attempt", run.RunAttemptId);
        }

        var manualRecoveryOperations = 0;
        foreach (var operation in operations.Values)
        {
            authorizedOnOperations += operation.AuthorizedDispatches;
            if (operation.Status == 5)
                manualRecoveryOperations++;

            if (!operation.RunAttemptExists ||
                operation.RunAttemptId is not { } runAttemptId ||
                !runs.ContainsKey(runAttemptId))
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.OperationMissingRunAttempt,
                    "llm-operation",
                    operation.OperationId);
            }
            else
            {
                runAggregates[runAttemptId].AuthorizedOnOperations += operation.AuthorizedDispatches;
            }

            if (!HasValidOperationInvariant(operation))
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.InvalidOperationDispatchInvariant,
                    "llm-operation",
                    operation.OperationId);
            }
        }

        var versionZeroDispatches = 0;
        var versionOneDispatches = 0;
        var heldDispatches = 0;
        var settledDispatches = 0;
        var releasedDispatches = 0;
        var expiredRunningHeldDispatches = 0;
        var terminalHeldDispatches = 0;
        var manualRecoveryDispatches = 0;

        foreach (var dispatchEntry in dispatches)
        {
            var dispatchKey = dispatchEntry.Key;
            var dispatch = dispatchEntry.Value;
            if (dispatch.Status == 5)
                manualRecoveryDispatches++;

            LlmTokenLedgerOperationRecord? operation = null;
            if (!dispatch.OperationExists || !operations.TryGetValue(dispatch.OperationId, out operation))
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.DispatchMissingOperation,
                    "llm-dispatch",
                    DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
            }
            else
            {
                var operationAggregate = operationAggregates[dispatch.OperationId];
                operationAggregate.Count++;
                operationAggregate.DispatchNumbers.Add(dispatch.DispatchNo);
            }

            LlmTokenLedgerRunAttemptRecord? run = null;
            if (!dispatch.RunAttemptExists ||
                dispatch.RunAttemptId is not { } runAttemptId ||
                !runs.TryGetValue(runAttemptId, out run))
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.DispatchMissingRunAttempt,
                    "llm-dispatch",
                    DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
            }
            else
            {
                var runAggregate = runAggregates[runAttemptId];
                runAggregate.DispatchCount++;

                if (run.LlmTokenAccountingVersion != dispatch.LlmTokenAccountingVersion)
                {
                    issues.Add(
                        LlmTokenLedgerIssueCode.DispatchAccountingVersionMismatch,
                        "llm-dispatch",
                        DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                }
            }

            switch (dispatch.LlmTokenAccountingVersion)
            {
                case 0:
                    versionZeroDispatches++;
                    if (!HasValidLegacyDispatchAccounting(dispatch))
                    {
                        issues.Add(
                            LlmTokenLedgerIssueCode.InvalidLegacyDispatchAccounting,
                            "llm-dispatch",
                            DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                    }
                    break;
                case 1:
                    versionOneDispatches++;
                    if (!HasValidVersionOneReservation(dispatch))
                    {
                        issues.Add(
                            LlmTokenLedgerIssueCode.InvalidVersionOneDispatchAccounting,
                            "llm-dispatch",
                            DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                    }
                    break;
                default:
                    issues.Add(
                        LlmTokenLedgerIssueCode.UnknownDispatchTokenAccountingVersion,
                        "llm-dispatch",
                        DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                    break;
            }

            if (dispatch.LlmTokenAccountingVersion != 1)
                continue;


            switch (dispatch.TokenAccountingState)
            {
                case 0:
                    heldDispatches++;
                    if (!HasValidHeldAccounting(dispatch))
                    {
                        issues.Add(
                            LlmTokenLedgerIssueCode.InvalidHeldDispatchAccounting,
                            "llm-dispatch",
                            DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                    }

                    heldDispatchReservations = heldDispatchReservations.Add(
                        dispatch.ReservedInputTokens,
                        dispatch.ReservedOutputTokens,
                        dispatch.ReservedTotalTokens);

                    if (run is not null)
                    {
                        runAggregates[run.RunAttemptId].HeldReservations =
                            runAggregates[run.RunAttemptId].HeldReservations.Add(
                                dispatch.ReservedInputTokens,
                                dispatch.ReservedOutputTokens,
                                dispatch.ReservedTotalTokens);

                        if (run.Status == 0 && run.DeadlineAt <= snapshot.CapturedAtUtc)
                        {
                            expiredRunningHeldDispatches++;
                            expiredHeldReservations = expiredHeldReservations.Add(
                                dispatch.ReservedInputTokens,
                                dispatch.ReservedOutputTokens,
                                dispatch.ReservedTotalTokens);
                        }
                        else if (run.Status != 0)
                        {
                            terminalHeldDispatches++;
                            terminalHeldReservations = terminalHeldReservations.Add(
                                dispatch.ReservedInputTokens,
                                dispatch.ReservedOutputTokens,
                                dispatch.ReservedTotalTokens);
                        }
                    }

                    if (mode == LlmTokenLedgerAuditMode.Quiescent)
                    {
                        issues.Add(
                            LlmTokenLedgerIssueCode.QuiescentHeldReservation,
                            "llm-dispatch",
                            DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                    }
                    break;

                case 1:
                    settledDispatches++;
                    if (!HasValidSettledAccounting(dispatch))
                    {
                        issues.Add(
                            LlmTokenLedgerIssueCode.InvalidSettledDispatchAccounting,
                            "llm-dispatch",
                            DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                    }

                    settledDispatchUsage = settledDispatchUsage.Add(
                        dispatch.InputTokens,
                        dispatch.OutputTokens,
                        dispatch.TotalTokens);
                    if (run is not null)
                    {
                        runAggregates[run.RunAttemptId].SettledUsage =
                            runAggregates[run.RunAttemptId].SettledUsage.Add(
                                dispatch.InputTokens,
                                dispatch.OutputTokens,
                                dispatch.TotalTokens);
                    }
                    break;

                case 2:
                    releasedDispatches++;
                    if (!HasValidReleasedAccounting(dispatch, operation, run))
                    {
                        issues.Add(
                            LlmTokenLedgerIssueCode.InvalidReleasedDispatchAccounting,
                            "llm-dispatch",
                            DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                    }

                    if (!recoveries.ByDispatch.TryGetValue(dispatchKey, out var dispatchRecoveries) ||
                        dispatchRecoveries.Count == 0)
                    {
                        issues.Add(
                            LlmTokenLedgerIssueCode.ReleasedDispatchMissingRecoveryEvidence,
                            "llm-dispatch",
                            DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                    }
                    else if (dispatchRecoveries.Count != 1)
                    {
                        issues.Add(
                            LlmTokenLedgerIssueCode.ReleasedDispatchRecoveryMismatch,
                            "llm-dispatch",
                            DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                    }
                    else
                    {
                        var recovery = dispatchRecoveries[0];
                        if (!MatchesReleasedDispatch(recovery, dispatch, operation, run))
                        {
                            issues.Add(
                                LlmTokenLedgerIssueCode.ReleasedDispatchRecoveryMismatch,
                                "llm-dispatch",
                                DispatchIdentity(dispatch.OperationId, dispatch.DispatchNo));
                        }
                        else if (run is not null &&
                                 HasValidRecoveryEvidence(recovery, snapshot.CapturedAtUtc))
                        {
                            matchedRecoveriesByRun[run.RunAttemptId].Add(recovery);
                        }
                    }
                    break;
            }
        }

        foreach (var operation in operations.Values)
        {
            var aggregate = operationAggregates[operation.OperationId];
            if (operation.AuthorizedDispatches != aggregate.Count)
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.OperationAuthorizedDispatchesMismatch,
                    "llm-operation",
                    operation.OperationId);
            }

            if (!HasContiguousDispatchSequence(aggregate))
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.OperationDispatchSequenceMismatch,
                    "llm-operation",
                    operation.OperationId);
            }

            if (operation.WinnerDispatchNo is { } winner && !aggregate.DispatchNumbers.Contains(winner))
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.OperationWinnerDispatchInvalid,
                    "llm-operation",
                    operation.OperationId);
            }
        }

        foreach (var run in runs.Values)
        {
            var aggregate = runAggregates[run.RunAttemptId];
            if (run.AuthorizedLlmDispatches != aggregate.AuthorizedOnOperations)
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.RunAuthorizedDispatchesMismatchOperationAggregate,
                    "run-attempt",
                    run.RunAttemptId);
            }
            if (run.AuthorizedLlmDispatches != aggregate.DispatchCount)
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.RunAuthorizedDispatchesMismatchDispatchRows,
                    "run-attempt",
                    run.RunAttemptId);
            }

            var persistedReserved = new LlmTokenTriple(
                run.ReservedLlmInputTokens,
                run.ReservedLlmOutputTokens,
                run.ReservedLlmTotalTokens);
            if (persistedReserved != aggregate.HeldReservations)
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.RunReservedTokensMismatch,
                    "run-attempt",
                    run.RunAttemptId);
            }

            var persistedConsumed = new LlmTokenTriple(
                run.ConsumedLlmInputTokens,
                run.ConsumedLlmOutputTokens,
                run.ConsumedLlmTotalTokens);
            if (persistedConsumed != aggregate.SettledUsage)
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.RunConsumedTokensMismatch,
                    "run-attempt",
                    run.RunAttemptId);
            }

            var runRecoveries = matchedRecoveriesByRun[run.RunAttemptId];
            if (runRecoveries.Count > 0 && !HasValidRecoveryReservationChain(run, runRecoveries))
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.RecoveryReservationChainMismatch,
                    "run-attempt",
                    run.RunAttemptId);
            }
        }

        var permissionNames = snapshot.Permissions.EffectiveMutationPermissions
            .Order(StringComparer.Ordinal)
            .ToArray();
        var issueSummaries = issues.BuildSummaries();
        var report = new LlmTokenLedgerAuditReport(
            LlmTokenLedgerAuditProtocol.CurrentSchemaVersion,
            LlmTokenLedgerAuditProtocol.CanonicalJsonContract,
            snapshot.CapturedAtUtc.ToUniversalTime(),
            mode,
            "sqlserver",
            HashIdentity("sqlserver-database", snapshot.DatabaseName),
            LlmTokenLedgerCanonicalJson.ComputeDatasetSha256(snapshot),
            new LlmTokenLedgerIdentityPolicy(
                snapshot.Permissions.IsSelectOnly,
                permissionNames.Length,
                permissionNames),
            new LlmTokenLedgerRowCounts(
                runs.Count,
                operations.Count,
                dispatches.Count,
                versionZeroRuns,
                versionOneRuns,
                versionZeroDispatches,
                versionOneDispatches,
                heldDispatches,
                settledDispatches,
                releasedDispatches,
                snapshot.Recoveries.Count,
                runningRuns,
                manualRecoveryRuns,
                manualRecoveryOperations,
                manualRecoveryDispatches),
            new LlmTokenLedgerAggregateTotals(
                authorizedOnRuns,
                authorizedOnOperations,
                reservedOnRuns,
                heldDispatchReservations,
                consumedOnRuns,
                settledDispatchUsage),
            new LlmTokenLedgerExposureSummary(
                heldDispatches,
                heldDispatchReservations,
                expiredRunningHeldDispatches,
                expiredHeldReservations,
                terminalHeldDispatches,
                terminalHeldReservations,
                versionZeroRuns,
                versionZeroDispatches),
            issueSummaries,
            issues.Examples,
            issueSummaries.Count == 0);

        return report;
    }


    private static Dictionary<Guid, LlmTokenLedgerRunAttemptRecord> BuildRunIndex(
        IReadOnlyList<LlmTokenLedgerRunAttemptRecord> rows,
        IssueCollector issues)
    {
        var result = new Dictionary<Guid, LlmTokenLedgerRunAttemptRecord>();
        foreach (var row in rows)
        {
            if (!result.TryAdd(row.RunAttemptId, row))
                issues.Add(LlmTokenLedgerIssueCode.DuplicateRunAttemptRow, "run-attempt", row.RunAttemptId);
        }
        return result;
    }

    private static Dictionary<Guid, LlmTokenLedgerOperationRecord> BuildOperationIndex(
        IReadOnlyList<LlmTokenLedgerOperationRecord> rows,
        IssueCollector issues)
    {
        var result = new Dictionary<Guid, LlmTokenLedgerOperationRecord>();
        foreach (var row in rows)
        {
            if (!result.TryAdd(row.OperationId, row))
                issues.Add(LlmTokenLedgerIssueCode.DuplicateOperationRow, "llm-operation", row.OperationId);
        }
        return result;
    }

    private static Dictionary<DispatchKey, LlmTokenLedgerDispatchRecord> BuildDispatchIndex(
        IReadOnlyList<LlmTokenLedgerDispatchRecord> rows,
        IssueCollector issues)
    {
        var result = new Dictionary<DispatchKey, LlmTokenLedgerDispatchRecord>();
        foreach (var row in rows)
        {
            var key = new DispatchKey(row.OperationId, row.DispatchNo);
            if (!result.TryAdd(key, row))
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.DuplicateDispatchRow,
                    "llm-dispatch",
                    DispatchIdentity(row.OperationId, row.DispatchNo));
            }
        }
        return result;
    }

    private static RecoveryIndexes BuildRecoveryIndexes(
        IReadOnlyList<LlmTokenReservationRecoveryRecord> rows,
        IssueCollector issues)
    {
        var recoveryIds = new HashSet<Guid>();
        var byDispatch = new Dictionary<DispatchKey, List<LlmTokenReservationRecoveryRecord>>();
        foreach (var row in rows)
        {
            if (!recoveryIds.Add(row.RecoveryId))
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.DuplicateTokenReservationRecoveryRow,
                    "llm-token-reservation-recovery",
                    row.RecoveryId);
            }

            var key = new DispatchKey(row.OperationId, row.DispatchNo);
            if (!byDispatch.TryGetValue(key, out var dispatchRows))
            {
                dispatchRows = [];
                byDispatch.Add(key, dispatchRows);
            }
            else
            {
                issues.Add(
                    LlmTokenLedgerIssueCode.DuplicateTokenReservationRecoveryDispatch,
                    "llm-dispatch",
                    DispatchIdentity(row.OperationId, row.DispatchNo));
            }
            dispatchRows.Add(row);
        }

        return new RecoveryIndexes(byDispatch);
    }

    private static bool HasValidRunBudget(LlmTokenLedgerRunAttemptRecord run)
    {
        if (run.MaxLlmDispatches < 0 ||
            run.AuthorizedLlmDispatches < 0 ||
            run.AuthorizedLlmDispatches > run.MaxLlmDispatches ||
            run.MaxLlmInputTokens < 0 ||
            run.MaxLlmOutputTokens < 0 ||
            run.MaxLlmTotalTokens < 0 ||
            (decimal)run.MaxLlmTotalTokens - run.MaxLlmInputTokens > run.MaxLlmOutputTokens ||
            run.ReservedLlmInputTokens < 0 ||
            run.ReservedLlmOutputTokens < 0 ||
            run.ReservedLlmTotalTokens < 0 ||
            run.ReservedLlmInputTokens > run.ReservedLlmTotalTokens ||
            (decimal)run.ReservedLlmOutputTokens != (decimal)run.ReservedLlmTotalTokens - run.ReservedLlmInputTokens ||
            run.ConsumedLlmInputTokens < 0 ||
            run.ConsumedLlmOutputTokens < 0 ||
            run.ConsumedLlmTotalTokens < 0 ||
            run.ConsumedLlmInputTokens > run.ConsumedLlmTotalTokens ||
            (decimal)run.ConsumedLlmOutputTokens != (decimal)run.ConsumedLlmTotalTokens - run.ConsumedLlmInputTokens ||
            run.ConsumedLlmInputTokens > run.MaxLlmInputTokens ||
            run.ReservedLlmInputTokens > (decimal)run.MaxLlmInputTokens - run.ConsumedLlmInputTokens ||
            run.ConsumedLlmOutputTokens > run.MaxLlmOutputTokens ||
            run.ReservedLlmOutputTokens > (decimal)run.MaxLlmOutputTokens - run.ConsumedLlmOutputTokens ||
            run.ConsumedLlmTotalTokens > run.MaxLlmTotalTokens ||
            run.ReservedLlmTotalTokens > (decimal)run.MaxLlmTotalTokens - run.ConsumedLlmTotalTokens)
        {
            return false;
        }

        return run.LlmTokenAccountingVersion switch
        {
            0 => run.MaxLlmInputTokens == 0 &&
                 run.MaxLlmOutputTokens == 0 &&
                 run.MaxLlmTotalTokens == 0 &&
                 run.ReservedLlmInputTokens == 0 &&
                 run.ReservedLlmOutputTokens == 0 &&
                 run.ReservedLlmTotalTokens == 0 &&
                 run.ConsumedLlmInputTokens == 0 &&
                 run.ConsumedLlmOutputTokens == 0 &&
                 run.ConsumedLlmTotalTokens == 0,
            1 => run.MaxLlmDispatches > 0 &&
                 run.MaxLlmInputTokens > 0 &&
                 run.MaxLlmOutputTokens > 0 &&
                 run.MaxLlmTotalTokens > 0,
            _ => false
        };
    }

    private static bool HasValidOperationInvariant(LlmTokenLedgerOperationRecord operation) =>
        operation.Status <= 5 &&
        operation.AuthorizedDispatches >= 0 &&
        (operation.Status != 0 || operation.AuthorizedDispatches == 0) &&
        ((operation.Status == 3 && operation.WinnerDispatchNo is > 0 &&
          operation.WinnerDispatchNo <= operation.AuthorizedDispatches) ||
         (operation.Status != 3 && operation.WinnerDispatchNo is null));

    private static bool HasValidLegacyDispatchAccounting(LlmTokenLedgerDispatchRecord dispatch) =>
        dispatch.TokenAccountingState is null &&
        dispatch.ReservedInputTokens is null &&
        dispatch.ReservedOutputTokens is null &&
        dispatch.ReservedTotalTokens is null &&
        HasNoUsage(dispatch);

    private static bool HasValidVersionOneReservation(LlmTokenLedgerDispatchRecord dispatch) =>
        dispatch.TokenAccountingState is 0 or 1 or 2 &&
        dispatch.ReservedInputTokens is >= 0 &&
        dispatch.ReservedOutputTokens is >= 0 &&
        dispatch.ReservedTotalTokens is > 0 &&
        dispatch.ReservedInputTokens <= dispatch.ReservedTotalTokens &&
        (decimal)dispatch.ReservedOutputTokens.Value ==
            (decimal)dispatch.ReservedTotalTokens.Value - dispatch.ReservedInputTokens.Value;

    private static bool HasValidHeldAccounting(LlmTokenLedgerDispatchRecord dispatch) =>
        dispatch.TokenAccountingState == 0 &&
        dispatch.Status is 0 or 4 or 5 &&
        HasNoUsage(dispatch);

    private static bool HasValidSettledAccounting(LlmTokenLedgerDispatchRecord dispatch) =>
        dispatch.TokenAccountingState == 1 &&
        dispatch.Status is 1 or 2 or 3 or 4 &&
        dispatch.InputTokens is >= 0 &&
        dispatch.OutputTokens is >= 0 &&
        dispatch.TotalTokens is >= 0 &&
        dispatch.InputTokens <= dispatch.TotalTokens &&
        (decimal)dispatch.OutputTokens.Value == (decimal)dispatch.TotalTokens.Value - dispatch.InputTokens.Value &&
        dispatch.InputTokens <= dispatch.ReservedInputTokens &&
        dispatch.OutputTokens <= dispatch.ReservedOutputTokens &&
        dispatch.TotalTokens <= dispatch.ReservedTotalTokens &&
        dispatch.TokenUsageSettledAt is not null;

    private static bool HasValidReleasedAccounting(
        LlmTokenLedgerDispatchRecord dispatch,
        LlmTokenLedgerOperationRecord? operation,
        LlmTokenLedgerRunAttemptRecord? run) =>
        dispatch.TokenAccountingState == 2 &&
        dispatch.Status == 4 &&
        HasNoUsage(dispatch) &&
        run is not null &&
        run.Status is > 0 and <= 4 &&
        run.LlmTokenAccountingVersion == 1 &&
        run.FencingToken > 0 &&
        operation is not null &&
        operation.Status == 4 &&
        operation.RunAttemptExists &&
        operation.RunAttemptId == run.RunAttemptId &&
        dispatch.RunAttemptExists &&
        dispatch.RunAttemptId == run.RunAttemptId &&
        string.Equals(
            operation.HandlerVersion,
            LlmTokenLedgerAuditProtocol.RecoveryHandlerVersion,
            StringComparison.Ordinal) &&
        IsCanonicalLowerSha256(operation.InputHash) &&
        IsCanonicalLowerSha256(dispatch.RequestHash) &&
        operation.LastFencingToken > 0 &&
        dispatch.LastFencingToken > 0 &&
        operation.LastFencingToken == dispatch.LastFencingToken &&
        IsRecoverableFailure(operation.FailureClass, operation.ErrorCode) &&
        string.Equals(operation.FailureClass, dispatch.FailureClass, StringComparison.Ordinal) &&
        string.Equals(operation.ErrorCode, dispatch.ErrorCode, StringComparison.Ordinal);

    private static bool HasNoUsage(LlmTokenLedgerDispatchRecord dispatch) =>
        dispatch.InputTokens is null &&
        dispatch.OutputTokens is null &&
        dispatch.TotalTokens is null &&
        dispatch.TokenUsageSettledAt is null;


    private static bool HasValidRecoveryEvidence(
        LlmTokenReservationRecoveryRecord recovery,
        DateTimeOffset capturedAtUtc)
    {
        var approvalDuration = recovery.ApprovalExpiresAt - recovery.ApprovalIssuedAt;
        return recovery.RecoveryId != Guid.Empty &&
               recovery.RunAttemptId != Guid.Empty &&
               recovery.OperationId != Guid.Empty &&
               recovery.DispatchNo > 0 &&
               recovery.RecoveryContractVersion == 1 &&
               string.Equals(
                   recovery.HandlerVersion,
                   LlmTokenLedgerAuditProtocol.RecoveryHandlerVersion,
                   StringComparison.Ordinal) &&
               IsCanonicalLowerSha256(recovery.OperationInputHash) &&
               IsCanonicalLowerSha256(recovery.RequestHash) &&
               recovery.ExpectedRunAttemptFencingToken > 0 &&
               recovery.ExpectedDispatchFencingToken > 0 &&
               HasValidRecoveryReservationArithmetic(recovery) &&
               IsRecoverableFailure(recovery.FailureClass, recovery.ErrorCode) &&
               IsCanonicalLowerSha256(recovery.ApprovalEvidenceSha256) &&
               IsCanonicalLowerSha256(recovery.ChangeTicketSha256) &&
               IsCanonicalLowerSha256(recovery.ActorSha256) &&
               approvalDuration > TimeSpan.Zero &&
               approvalDuration <= TimeSpan.FromHours(24) &&
               recovery.ApprovalIssuedAt <= recovery.AppliedAt &&
               recovery.AppliedAt < recovery.ApprovalExpiresAt &&
               recovery.AppliedAt <= capturedAtUtc;
    }

    private static bool HasValidRecoveryReservationArithmetic(
        LlmTokenReservationRecoveryRecord recovery) =>
        recovery.ReservedInputTokens >= 0 &&
        recovery.ReservedOutputTokens >= 0 &&
        recovery.ReservedTotalTokens > 0 &&
        recovery.ReservedInputTokens <= recovery.ReservedTotalTokens &&
        (decimal)recovery.ReservedOutputTokens ==
            (decimal)recovery.ReservedTotalTokens - recovery.ReservedInputTokens &&
        recovery.RunReservedInputTokensBefore >= recovery.ReservedInputTokens &&
        recovery.RunReservedOutputTokensBefore >= recovery.ReservedOutputTokens &&
        recovery.RunReservedTotalTokensBefore >= recovery.ReservedTotalTokens &&
        recovery.RunReservedInputTokensBefore <= recovery.RunReservedTotalTokensBefore &&
        (decimal)recovery.RunReservedOutputTokensBefore ==
            (decimal)recovery.RunReservedTotalTokensBefore - recovery.RunReservedInputTokensBefore &&
        recovery.RunReservedInputTokensAfter >= 0 &&
        recovery.RunReservedOutputTokensAfter >= 0 &&
        recovery.RunReservedTotalTokensAfter >= 0 &&
        (decimal)recovery.RunReservedInputTokensAfter ==
            (decimal)recovery.RunReservedInputTokensBefore - recovery.ReservedInputTokens &&
        (decimal)recovery.RunReservedOutputTokensAfter ==
            (decimal)recovery.RunReservedOutputTokensBefore - recovery.ReservedOutputTokens &&
        (decimal)recovery.RunReservedTotalTokensAfter ==
            (decimal)recovery.RunReservedTotalTokensBefore - recovery.ReservedTotalTokens &&
        recovery.RunReservedInputTokensAfter <= recovery.RunReservedTotalTokensAfter &&
        (decimal)recovery.RunReservedOutputTokensAfter ==
            (decimal)recovery.RunReservedTotalTokensAfter - recovery.RunReservedInputTokensAfter;

    private static bool MatchesReleasedDispatch(
        LlmTokenReservationRecoveryRecord recovery,
        LlmTokenLedgerDispatchRecord dispatch,
        LlmTokenLedgerOperationRecord? operation,
        LlmTokenLedgerRunAttemptRecord? run) =>
        operation is not null &&
        run is not null &&
        recovery.RunAttemptId == run.RunAttemptId &&
        recovery.OperationId == operation.OperationId &&
        recovery.OperationId == dispatch.OperationId &&
        recovery.DispatchNo == dispatch.DispatchNo &&
        operation.RunAttemptId == run.RunAttemptId &&
        dispatch.RunAttemptId == run.RunAttemptId &&
        string.Equals(recovery.HandlerVersion, operation.HandlerVersion, StringComparison.Ordinal) &&
        string.Equals(recovery.OperationInputHash, operation.InputHash, StringComparison.Ordinal) &&
        string.Equals(recovery.RequestHash, dispatch.RequestHash, StringComparison.Ordinal) &&
        recovery.ExpectedRunAttemptFencingToken == run.FencingToken &&
        recovery.ExpectedDispatchFencingToken == operation.LastFencingToken &&
        recovery.ExpectedDispatchFencingToken == dispatch.LastFencingToken &&
        dispatch.ReservedInputTokens == recovery.ReservedInputTokens &&
        dispatch.ReservedOutputTokens == recovery.ReservedOutputTokens &&
        dispatch.ReservedTotalTokens == recovery.ReservedTotalTokens &&
        string.Equals(recovery.FailureClass, operation.FailureClass, StringComparison.Ordinal) &&
        string.Equals(recovery.ErrorCode, operation.ErrorCode, StringComparison.Ordinal) &&
        string.Equals(recovery.FailureClass, dispatch.FailureClass, StringComparison.Ordinal) &&
        string.Equals(recovery.ErrorCode, dispatch.ErrorCode, StringComparison.Ordinal);

    private static bool HasValidRecoveryReservationChain(
        LlmTokenLedgerRunAttemptRecord run,
        IReadOnlyList<LlmTokenReservationRecoveryRecord> recoveries)
    {
        var remaining = recoveries.ToList();
        var current = new LlmTokenTriple(
            run.ReservedLlmInputTokens,
            run.ReservedLlmOutputTokens,
            run.ReservedLlmTotalTokens);
        DateTimeOffset? successorAppliedAt = null;

        while (remaining.Count > 0)
        {
            var candidateIndex = -1;
            for (var index = 0; index < remaining.Count; index++)
            {
                if (RecoveryAfter(remaining[index]) != current)
                    continue;
                if (candidateIndex >= 0)
                    return false;
                candidateIndex = index;
            }

            if (candidateIndex < 0)
                return false;

            var recovery = remaining[candidateIndex];
            if (successorAppliedAt.HasValue && recovery.AppliedAt > successorAppliedAt.Value)
                return false;

            current = RecoveryBefore(recovery);
            successorAppliedAt = recovery.AppliedAt;
            remaining.RemoveAt(candidateIndex);
        }

        return true;
    }

    private static LlmTokenTriple RecoveryBefore(LlmTokenReservationRecoveryRecord recovery) =>
        new(
            recovery.RunReservedInputTokensBefore,
            recovery.RunReservedOutputTokensBefore,
            recovery.RunReservedTotalTokensBefore);

    private static LlmTokenTriple RecoveryAfter(LlmTokenReservationRecoveryRecord recovery) =>
        new(
            recovery.RunReservedInputTokensAfter,
            recovery.RunReservedOutputTokensAfter,
            recovery.RunReservedTotalTokensAfter);

    private static bool IsRecoverableFailure(string? failureClass, string? errorCode) =>
        (string.Equals(failureClass, RequestBufferFailureClass, StringComparison.Ordinal) &&
         string.Equals(errorCode, RequestBufferErrorCode, StringComparison.Ordinal)) ||
        (string.Equals(failureClass, RequestBodyFailureClass, StringComparison.Ordinal) &&
         string.Equals(errorCode, RequestBodyErrorCode, StringComparison.Ordinal));

    private static bool IsCanonicalLowerSha256(string? value)
    {
        if (value is null || value.Length != 64)
            return false;

        foreach (var character in value)
        {
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    private static bool HasContiguousDispatchSequence(OperationAggregate aggregate)
    {
        if (aggregate.Count == 0)
            return true;
        if (aggregate.DispatchNumbers.Count != aggregate.Count)
            return false;
        return aggregate.DispatchNumbers.Min() == 1 && aggregate.DispatchNumbers.Max() == aggregate.Count;
    }

    private static string DispatchIdentity(Guid operationId, int dispatchNo) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"${operationId:D}/${dispatchNo}");

    private static string HashIdentity(string entityKind, string identity)
    {
        var payload = Encoding.UTF8.GetBytes($"${entityKind}/v1\n${identity}");
        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }

    private static string HashIdentity(string entityKind, Guid identity) =>
        HashIdentity(entityKind, identity.ToString("D", CultureInfo.InvariantCulture));

    private readonly record struct DispatchKey(Guid OperationId, int DispatchNo);

    private sealed record RecoveryIndexes(
        IReadOnlyDictionary<DispatchKey, List<LlmTokenReservationRecoveryRecord>> ByDispatch);

    private sealed class RunAggregate
    {
        public long AuthorizedOnOperations { get; set; }
        public long DispatchCount { get; set; }
        public LlmTokenTriple HeldReservations { get; set; } = LlmTokenTriple.Zero;
        public LlmTokenTriple SettledUsage { get; set; } = LlmTokenTriple.Zero;
    }

    private sealed class OperationAggregate
    {
        public int Count { get; set; }
        public HashSet<int> DispatchNumbers { get; } = [];
    }

    private sealed class IssueCollector
    {
        private readonly Dictionary<LlmTokenLedgerIssueCode, long> _counts = [];
        private readonly Dictionary<LlmTokenLedgerIssueCode, int> _exampleCounts = [];
        private readonly List<LlmTokenLedgerIssueExample> _examples = [];

        public IReadOnlyList<LlmTokenLedgerIssueExample> Examples => _examples
            .OrderBy(value => value.Code)
            .ThenBy(value => value.EntityKind, StringComparer.Ordinal)
            .ThenBy(value => value.EntityIdentitySha256, StringComparer.Ordinal)
            .ToArray();

        public void Add(LlmTokenLedgerIssueCode code, string entityKind, Guid identity) =>
            Add(code, entityKind, identity.ToString("D", CultureInfo.InvariantCulture));

        public void Add(LlmTokenLedgerIssueCode code, string entityKind, string identity)
        {
            _counts[code] = _counts.GetValueOrDefault(code) + 1;
            if (_examples.Count >= LlmTokenLedgerAuditProtocol.MaximumIssueExamples ||
                _exampleCounts.GetValueOrDefault(code) >= LlmTokenLedgerAuditProtocol.MaximumExamplesPerIssueCode)
            {
                return;
            }

            _exampleCounts[code] = _exampleCounts.GetValueOrDefault(code) + 1;
            _examples.Add(new LlmTokenLedgerIssueExample(
                code,
                entityKind,
                HashIdentity(entityKind, identity)));
        }

        public IReadOnlyList<LlmTokenLedgerIssueSummary> BuildSummaries() =>
            _counts
                .OrderBy(value => value.Key)
                .Select(value => new LlmTokenLedgerIssueSummary(
                    value.Key,
                    LlmTokenLedgerIssueSeverity.Error,
                    value.Value))
                .ToArray();
    }
}
