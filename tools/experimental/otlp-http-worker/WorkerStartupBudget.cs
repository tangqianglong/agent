// Experimental startup waiting policy; the caller retains custody of the returned write task.
internal static class WorkerStartupBudget
{
    internal static async Task InitializeAsync(
        Func<CancellationToken, Task> writeInitialization,
        Task ready,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken lifetime = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writeInitialization);
        ArgumentNullException.ThrowIfNull(ready);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));

        // One budget starts before writing and is never reset by readiness waiting.
        using var deadline = new CancellationTokenSource(timeout, timeProvider);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(
            deadline.Token, lifetime, cancellationToken);
        try
        {
            startup.Token.ThrowIfCancellationRequested();
            var writing = writeInitialization(startup.Token) ?? throw new InvalidOperationException("No startup write task.");
            // End the wait even when I/O ignores cancellation. The bridge retains
            // this task and does not release its resources until actual settlement.
            await writing.WaitAsync(startup.Token).ConfigureAwait(false);
            startup.Token.ThrowIfCancellationRequested();
            await ready.WaitAsync(startup.Token).ConfigureAwait(false);
            startup.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // A timed-out write may also break the worker and cancel its lifetime.
            throw new TimeoutException("Worker startup timed out.", error);
        }
    }
}
