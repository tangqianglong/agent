namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// Shares a single terminal cleanup attempt between a fault notification and disposal.
/// The owner must settle initialization on both success and failure, and its cleanup
/// delegate must await active users before releasing their resources.
/// </summary>
internal sealed class TerminalCleanupCoordinator
{
    private readonly Func<Task> _cleanup;
    private readonly TaskCompletionSource _initializationSettled =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _requested;

    internal TerminalCleanupCoordinator(Func<Task> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        _cleanup = cleanup;
        // An automatic attempt need not have an external waiter. Observe the fault,
        // but leave the shared Task faulted so later Dispose/health checks see it.
        // Do not log callback exception messages: they may contain sensitive data.
        _ = _completion.Task.ContinueWith(static task => { _ = task.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal bool IsRequested => Volatile.Read(ref _requested) != 0;
    internal Task Completion => _completion.Task;

    // "Settled" includes failed initialization, not only a successful ready signal.
    // Publish this only after fields and initialization I/O are no longer in use.
    internal void MarkInitializationSettled() => _initializationSettled.TrySetResult();

    internal Task RequestCleanup()
    {
        if (Interlocked.CompareExchange(ref _requested, 1, 0) == 0)
        {
            // Never run cleanup inline on a pipe reader/cancellation callback.
            // The shared completion exists before dispatch, including reentrant requests.
            _ = Task.Run(RunAsync);
        }

        return _completion.Task;
    }

    private async Task RunAsync()
    {
        try
        {
            await _initializationSettled.Task.ConfigureAwait(false);
            await _cleanup().ConfigureAwait(false);
            _completion.TrySetResult();
        }
        catch (Exception error)
        {
            // Cancellation is also an incomplete cleanup, never success. No retry:
            // resource release may already have partially happened.
            _completion.TrySetException(error);
        }
    }
}
