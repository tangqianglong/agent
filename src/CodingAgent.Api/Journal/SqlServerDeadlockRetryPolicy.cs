using CodingAgent.Application.Observability;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

public enum SqlServerDeadlockRetryComponent
{
    ActionJournal,
    CommandOperationStore,
    CommandApprovalResolver,
    LlmOperationStore,
    WorkspaceCheckpointStore,
    DeveloperSessionCheckpointStore,
    DeveloperSessionStepStore,
    AgentJobStore,
    ConversationMemory,
    SourceIntegrationJournal,
    CommandApprovalExpiryReaper,
    CommitRetentionReaper
}

/// <summary>
/// Retries SQL Server deadlock victims around a caller-supplied, database-only unit of work.
/// The unit of work must create and dispose its own connection and transaction on every invocation.
/// </summary>
public sealed class SqlServerDeadlockRetryPolicy
{
    public const int DefaultMaximumAttempts = 4;

    private static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan DefaultMaximumDelay = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan DefaultMaximumJitter = TimeSpan.FromMilliseconds(50);

    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _maximumDelay;
    private readonly TimeSpan _maximumJitter;
    private readonly Func<TimeSpan, TimeSpan> _jitterFactory;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<Exception, bool> _deadlockDetector;

    public SqlServerDeadlockRetryPolicy(
        int maximumAttempts = DefaultMaximumAttempts,
        TimeSpan? initialDelay = null,
        TimeSpan? maximumDelay = null,
        TimeSpan? maximumJitter = null,
        Func<TimeSpan, TimeSpan>? jitterFactory = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Func<Exception, bool>? deadlockDetector = null)
    {
        if (maximumAttempts is < 1 or > 10)
            throw new ArgumentOutOfRangeException(
                nameof(maximumAttempts),
                "The SQL Server deadlock retry policy must use between 1 and 10 total attempts.");

        MaximumAttempts = maximumAttempts;
        _initialDelay = initialDelay ?? DefaultInitialDelay;
        _maximumDelay = maximumDelay ?? DefaultMaximumDelay;
        _maximumJitter = maximumJitter ?? DefaultMaximumJitter;

        if (_initialDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(initialDelay));
        if (_maximumDelay < _initialDelay)
            throw new ArgumentOutOfRangeException(
                nameof(maximumDelay),
                "The maximum delay must be greater than or equal to the initial delay.");
        if (_maximumJitter < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumJitter));

        _jitterFactory = jitterFactory ?? CreateRandomJitter;
        _delayAsync = delayAsync ?? Task.Delay;
        _deadlockDetector = deadlockDetector ?? IsDeadlock;
    }

    public static SqlServerDeadlockRetryPolicy Shared { get; } = new();

    public int MaximumAttempts { get; }

    public static bool IsDeadlockNumber(int sqlErrorNumber) => sqlErrorNumber == 1205;

    public async Task ExecuteAsync(
        SqlServerDeadlockRetryComponent component,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        await ExecuteAsync<object?>(
            component,
            async retryCancellationToken =>
            {
                await operation(retryCancellationToken);
                return null;
            },
            cancellationToken);
    }

    public async Task<T> ExecuteAsync<T>(
        SqlServerDeadlockRetryComponent component,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var componentName = GetComponentName(component);

        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await operation(cancellationToken);
            }
            catch (Exception exception) when (_deadlockDetector(exception))
            {
                if (attempt >= MaximumAttempts)
                {
                    _ = AgentDiagnostics.TryRecordSqlDeadlockExhaustion(componentName, attempt);
                    throw;
                }

                cancellationToken.ThrowIfCancellationRequested();
                var delay = CalculateDelay(attempt);
                await _delayAsync(delay, cancellationToken);
                _ = AgentDiagnostics.TryRecordSqlDeadlockRetry(componentName, attempt + 1, delay);
            }
        }
    }

    private static string GetComponentName(SqlServerDeadlockRetryComponent component) =>
        component switch
        {
            SqlServerDeadlockRetryComponent.ActionJournal => "action-journal",
            SqlServerDeadlockRetryComponent.CommandOperationStore => "command-operation-store",
            SqlServerDeadlockRetryComponent.CommandApprovalResolver => "command-approval-resolver",
            SqlServerDeadlockRetryComponent.LlmOperationStore => "llm-operation-store",
            SqlServerDeadlockRetryComponent.WorkspaceCheckpointStore => "workspace-checkpoint-store",
            SqlServerDeadlockRetryComponent.DeveloperSessionCheckpointStore => "developer-session-checkpoint-store",
            SqlServerDeadlockRetryComponent.DeveloperSessionStepStore => "developer-session-step-store",
            SqlServerDeadlockRetryComponent.AgentJobStore => "agent-job-store",
            SqlServerDeadlockRetryComponent.ConversationMemory => "conversation-memory",
            SqlServerDeadlockRetryComponent.SourceIntegrationJournal => "source-integration-journal",
            SqlServerDeadlockRetryComponent.CommandApprovalExpiryReaper => "command-approval-expiry-reaper",
            SqlServerDeadlockRetryComponent.CommitRetentionReaper => "commit-retention-reaper",
            _ => throw new ArgumentOutOfRangeException(nameof(component), component, "Unknown SQL retry component.")
        };

    private TimeSpan CalculateDelay(int failedAttempt)
    {
        var exponentialMilliseconds = Math.Min(
            _maximumDelay.TotalMilliseconds,
            _initialDelay.TotalMilliseconds * Math.Pow(2, failedAttempt - 1));
        var jitter = _jitterFactory(_maximumJitter);
        if (jitter < TimeSpan.Zero || jitter > _maximumJitter)
            throw new InvalidOperationException("The SQL Server deadlock jitter factory returned an out-of-range delay.");

        return TimeSpan.FromMilliseconds(
            Math.Min(_maximumDelay.TotalMilliseconds, exponentialMilliseconds + jitter.TotalMilliseconds));
    }

    internal static bool IsDeadlock(Exception exception)
    {
        if (exception is not SqlException sqlException || !IsDeadlockNumber(sqlException.Number))
            return false;

        // Number exposes only the first SqlError. Do not let a leading deadlock mask
        // a later connection, timeout, or other failure with an ambiguous outcome.
        // 3621 only reports statement termination; it cannot authorize retry on its own.
        foreach (SqlError error in sqlException.Errors)
        {
            if (!IsDeadlockNumber(error.Number) && error.Number != 3621)
                return false;
        }

        return true;
    }

    private static TimeSpan CreateRandomJitter(TimeSpan maximumJitter) =>
        maximumJitter == TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * maximumJitter.TotalMilliseconds);
}
