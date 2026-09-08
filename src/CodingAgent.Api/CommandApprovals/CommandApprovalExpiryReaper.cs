using CodingAgent.Api.Hosting;
using CodingAgent.Api.Configuration;
using CodingAgent.Application.Observability;

namespace CodingAgent.Api.CommandApprovals;

public sealed record CommandApprovalExpirySweepResult(
    int Examined,
    int ExpiredAndRequeued,
    int IdempotentReplays,
    int SplitStateRepairs,
    int Conflicts,
    int IntegrityErrors);

/// <summary>
/// Fair, bounded reconciliation loop for expired command approvals. The in-memory cursor rotates
/// across sweeps so one corrupt early row cannot permanently starve later approvals in the same process.
/// </summary>
public sealed class CommandApprovalExpiryReaper(
    ICommandApprovalExpiryStore store,
    AgentCommandApprovalExpiryOptions options,
    TimeProvider timeProvider,
    ILogger<CommandApprovalExpiryReaper> logger,
    IHostApplicationLifetime? applicationLifetime = null) : BackgroundService
{
    private CommandApprovalExpiryCursor? _resumeAfter;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            TryLog(() => logger.LogInformation("Command-approval expiry reaper is disabled"));
            return;
        }

        // Wait inside ExecuteAsync, never StartAsync: the Host cannot publish ApplicationStarted
        // until every hosted StartAsync/StartedAsync has completed. Hostless callers own admission.
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, applicationLifetime?.ApplicationStopping ?? CancellationToken.None);
        stoppingToken = runCancellation.Token;
        if (!await ReaperStartupBarrier.WaitAsync(
                applicationLifetime?.ApplicationStarted ?? new CancellationToken(canceled: true),
                stoppingToken).ConfigureAwait(false))
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await SweepAsync(stoppingToken);
                if (result.Examined > 0)
                {
                    TryLog(() => logger.LogInformation(
                        "Command-approval expiry sweep completed: examined={Examined}, expiredAndRequeued={ExpiredAndRequeued}, idempotentReplays={IdempotentReplays}, splitStateRepairs={SplitStateRepairs}, conflicts={Conflicts}, integrityErrors={IntegrityErrors}",
                        result.Examined,
                        result.ExpiredAndRequeued,
                        result.IdempotentReplays,
                        result.SplitStateRepairs,
                        result.Conflicts,
                        result.IntegrityErrors));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                RecordOutcome("sweep-error");
                TryLog(() => logger.LogError(
                    exception,
                    "Command-approval expiry sweep failed; the next bounded sweep will retry"));
            }

            try
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(options.PollIntervalSeconds),
                    timeProvider,
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task<CommandApprovalExpirySweepResult> SweepAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled)
            return new CommandApprovalExpirySweepResult(0, 0, 0, 0, 0, 0);

        var startingCursor = _resumeAfter;
        var cursor = startingCursor;
        var wrapped = false;
        var stopAfterWrappedBoundary = false;
        var examined = 0;
        var expiredAndRequeued = 0;
        var idempotentReplays = 0;
        var splitStateRepairs = 0;
        var conflicts = 0;
        var integrityErrors = 0;
        CommandApprovalExpiryCursor? lastExamined = null;

        while (examined < options.BatchSize && !stopAfterWrappedBoundary)
        {
            var requested = Math.Min(options.QueryPageSize, options.BatchSize - examined);
            var page = await store.ListExpiredAsync(cursor, requested, cancellationToken);
            if (page.Count == 0)
            {
                if (!wrapped && startingCursor is not null)
                {
                    cursor = null;
                    wrapped = true;
                    continue;
                }

                break;
            }

            foreach (var candidate in page)
            {
                if (wrapped && startingCursor is not null &&
                    SqlServerCommandApprovalExpiryStore.CompareCursors(candidate.Cursor, startingCursor) > 0)
                {
                    stopAfterWrappedBoundary = true;
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                examined++;
                cursor = candidate.Cursor;
                lastExamined = cursor;

                try
                {
                    var result = await store.ExpireAndRequeueAsync(candidate, cancellationToken);
                    if (result.Requeued && result.IdempotentReplay)
                    {
                        splitStateRepairs++;
                        RecordOutcome("split-state-repaired");
                    }
                    else if (result.Requeued)
                    {
                        expiredAndRequeued++;
                        RecordOutcome("expired-requeued");
                    }
                    else
                    {
                        idempotentReplays++;
                        RecordOutcome("idempotent-replay");
                    }
                }
                catch (CommandApprovalExpiryConflictException exception)
                {
                    conflicts++;
                    RecordOutcome("conflict", exception.SqlErrorNumber);
                    TryLog(() => logger.LogDebug(
                        "Command-approval expiry candidate lost a benign race; sqlError={SqlError}",
                        exception.SqlErrorNumber));
                }
                catch (CommandApprovalExpiryIntegrityException exception)
                {
                    integrityErrors++;
                    RecordOutcome("integrity-error", exception.SqlErrorNumber);
                    TryLog(() => logger.LogError(
                        exception,
                        "Command-approval expiry candidate failed a durable integrity check; sqlError={SqlError}",
                        exception.SqlErrorNumber));
                }

                if (examined == options.BatchSize)
                    break;
            }

            if (stopAfterWrappedBoundary || examined == options.BatchSize)
                break;

            if (page.Count < requested)
            {
                if (!wrapped && startingCursor is not null)
                {
                    cursor = null;
                    wrapped = true;
                }
                else
                {
                    break;
                }
            }
        }

        _resumeAfter = lastExamined;
        if (examined == 0)
            _resumeAfter = null;

        return new CommandApprovalExpirySweepResult(
            examined,
            expiredAndRequeued,
            idempotentReplays,
            splitStateRepairs,
            conflicts,
            integrityErrors);
    }

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            // Operational diagnostics must not interrupt row recovery, cursor publication or retries.
            // No recursive/fallback logging. This contains exceptions, not a blocking provider.
        }
    }

    private static void RecordOutcome(string outcome, int? sqlErrorNumber = null) =>
        AgentDiagnostics.TryRecordCommandApprovalExpiryReaperOutcome(outcome, sqlErrorNumber);
}
