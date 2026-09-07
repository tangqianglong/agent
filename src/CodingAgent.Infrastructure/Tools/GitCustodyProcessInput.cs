using System.Runtime.ExceptionServices;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.Infrastructure.Tools;

/// <summary>
/// Owns stdin cleanup independently of the caller's deadline. A slot is reserved
/// before process start and held until the actual close operation terminates.
/// This bounds owned stdin writers plus abandoned synchronous cleanup workers;
/// it is not a bound on OS processes still exiting after their stdin has closed.
/// </summary>
internal sealed class GitCustodyProcessInput
{
    internal const int MaximumOutstandingInputs = 256;
    private static readonly SemaphoreSlim SharedSlots = new(MaximumOutstandingInputs, MaximumOutstandingInputs);
    private readonly SemaphoreSlim _slots;
    private readonly TaskScheduler _scheduler;
    private readonly object _sync = new();
    private TextWriter? _writer;
    private Task? _closeTask;
    private int _released;

    private GitCustodyProcessInput(SemaphoreSlim slots, TaskScheduler scheduler)
    {
        _slots = slots;
        _scheduler = scheduler;
    }

    internal static GitCustodyProcessInput Reserve(SemaphoreSlim? slots = null, TaskScheduler? scheduler = null)
    {
        slots ??= SharedSlots;
        if (!slots.Wait(0))
            throw new GitWorktreeCustodyUnavailableException(
                "Git custody stdin cleanup capacity is exhausted; no additional guard process may be started.");
        return new GitCustodyProcessInput(slots, scheduler ?? TaskScheduler.Default);
    }

    internal void Attach(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        lock (_sync)
        {
            if (_writer is not null || Volatile.Read(ref _released) != 0)
                throw new InvalidOperationException("Git custody stdin ownership has already been assigned or released.");
            _writer = writer;
        }
    }

    internal void ReleaseUnused()
    {
        lock (_sync)
        {
            if (_writer is not null)
                throw new InvalidOperationException("Attached Git custody stdin must be closed by its cleanup owner.");
            ReleaseSlot();
        }
    }

    internal Task CloseAsync(bool abortReferenceTransaction, CancellationToken deadline)
    {
        TaskCompletionSource completion;
        TextWriter writer;
        lock (_sync)
        {
            if (_closeTask is not null)
                return _closeTask;
            writer = _writer ?? throw new InvalidOperationException("Git custody stdin is not attached.");
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _closeTask = completion.Task;
        }

        // Even if process termination fails before the caller joins us, late faults
        // are observed. Cancellation of a wait must not return the capacity slot.
        _ = completion.Task.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try
        {
            _ = Task.Factory.StartNew(
                () => CompleteClose(completion, writer, abortReferenceTransaction, deadline),
                CancellationToken.None,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                _scheduler);
        }
        catch (Exception exception)
        {
            // No worker ran, so stdin is still owned and unclosed. Keep the slot
            // reserved rather than admitting unlimited writers after dispatch failure.
            // The shared failed task prevents retrying or closing on the caller.
            completion.TrySetException(exception);
        }
        return completion.Task;
    }

    private void CompleteClose(
        TaskCompletionSource completion,
        TextWriter writer,
        bool abortReferenceTransaction,
        CancellationToken deadline)
    {
        Exception? failure = null;
        try
        {
            CloseCore(writer, abortReferenceTransaction, deadline);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            ReleaseSlot();
        }
        if (failure is null)
            completion.TrySetResult();
        else
            completion.TrySetException(failure);
    }

    private static void CloseCore(TextWriter writer, bool abortReferenceTransaction, CancellationToken deadline)
    {
        Exception? failure = null;
        try
        {
            deadline.ThrowIfCancellationRequested();
            if (abortReferenceTransaction)
                writer.WriteLine("abort");
            deadline.ThrowIfCancellationRequested();
            writer.Flush();
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        // Close can flush synchronously and block even after cancellation; only
        // this bounded worker owns it. Never close concurrently on the caller.
        try
        {
            writer.Close();
        }
        catch (Exception exception)
        {
            failure = failure is null ? exception : new AggregateException(
                "Git custody stdin write/flush and close both failed.", failure, exception);
        }
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void ReleaseSlot()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            _slots.Release();
    }
}
