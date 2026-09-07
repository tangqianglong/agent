using CodingAgent.Application.Abstractions;

namespace CodingAgent.Infrastructure.Tools;

/// <summary>
/// Bounds waiting for process output, not the lifetime of the underlying pipe reader.
/// The process owner must still terminate/dispose the process during cleanup.
/// </summary>
internal static class GitCustodyProcessOutput
{
    internal static Exception? GetReaderFailure(Task? reader)
    {
        if (reader is null)
            return null;
        // Exception is populated only for Faulted, not Canceled. Never wait here:
        // operation-boundary health checks must not depend on observer scheduling.
        if (reader.IsFaulted)
            return reader.Exception;
        return reader.IsCanceled ? new TaskCanceledException(reader) : null;
    }

    internal static Task ObserveFailureAsync(Task reader, Action<Exception> onFailure)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(onFailure);
        var observation = ObserveFailureCoreAsync(reader, onFailure);
        ObserveLateFailure(observation);
        return observation;
    }

    private static async Task ObserveFailureCoreAsync(Task reader, Action<Exception> onFailure)
    {
        Exception? failure = null;
        try
        {
            await reader.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Await unwraps one fault; the task aggregate retains every read fault.
            failure = reader.Exception ?? exception;
        }
        if (failure is not null)
            onFailure(failure);
    }

    internal static async Task<string> ReadDiagnosticAsync(Task<string> reader, CancellationToken deadline)
    {
        ArgumentNullException.ThrowIfNull(reader);
        try
        {
            deadline.ThrowIfCancellationRequested();
            return await reader.WaitAsync(deadline);
        }
        catch (OperationCanceledException)
        {
            ObserveLateFailure(reader);
            throw;
        }
    }

    internal static async Task DrainAsync(Task output, TimeSpan timeout, Exception? stopFailure = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        Exception? outputFailure = null;
        try
        {
            await output.WaitAsync(timeout);
        }
        catch (Exception exception)
        {
            // WhenAll's await unwraps one failure; retain all stdout/stderr failures.
            // A timed-out wait does not cancel its reader, which may fault later.
            ObserveLateFailure(output);
            outputFailure = output.Exception ?? exception;
        }

        if (stopFailure is null && outputFailure is null)
            return;

        var failure = stopFailure is not null && outputFailure is not null
            ? new AggregateException("Git custody stop and output observation both failed.", stopFailure, outputFailure)
            : stopFailure ?? outputFailure!;
        throw new GitWorktreeCustodyLostException(
            "Git custody transaction did not stop and drain its output safely within the cleanup deadlines.",
            failure);
    }

    private static void ObserveLateFailure(Task task) =>
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
