namespace CodingAgent.Api.Hosting;

/// <summary>Startup admission only for hosted reconciliation/cleanup loops, not inline operations.</summary>
internal static class ReaperStartupBarrier
{
    internal static async Task<bool> WaitAsync(CancellationToken applicationStarted, CancellationToken stoppingToken)
    {
        if (stoppingToken.IsCancellationRequested)
            return false;

        if (!applicationStarted.IsCancellationRequested)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Register observes a start racing the check; the callback never runs a sweep inline.
            // The registration is released on both startup and cancellation (including Dispose).
            using var registration = applicationStarted.UnsafeRegister(
                static state => ((TaskCompletionSource)state!).TrySetResult(), started);
            try
            {
                await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return false;
            }
        }

        // Cancellation wins when startup and shutdown are both signalled. Each existing sweep
        // continues to own its mutation/lease/token checks for shutdown racing later operations.
        return !stoppingToken.IsCancellationRequested;
    }
}
