using System.Threading.Channels;

namespace CodingAgent.Api.Jobs;

// An observer is arbitrary in-process code. It must not own an admission/deadline continuation.
// Each plane retains at most 64 callbacks, including the one physically executing.
internal sealed class SubmissionAdmissionObserverDispatcher
{
    internal const int Capacity = 64;
    private static readonly AsyncLocal<bool> Delivering = new();
    private readonly object _sync = new();
    private readonly Channel<Action> _queue = Channel.CreateBounded<Action>(new BoundedChannelOptions(Capacity)
    {
        SingleReader = false, // Close also discards queued callbacks under _sync.
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });
    private bool _closed;
    private int _retained;
    private long _dropped;
    private long _faulted;

    internal SubmissionAdmissionObserverDispatcher()
    {
        // One persistent consumer, no per-event Task.Run and no captured request/logging context.
        if (ExecutionContext.IsFlowSuppressed()) Completion = Task.Run(ConsumeAsync);
        else
        {
            using (ExecutionContext.SuppressFlow()) Completion = Task.Run(ConsumeAsync);
        }
    }

    internal Task Completion { get; }
    internal int Retained { get { lock (_sync) return _retained; } }
    internal long Dropped { get { lock (_sync) return _dropped; } }
    internal long Faulted { get { lock (_sync) return _faulted; } }

    internal bool TryEnqueue(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_sync)
        {
            // The shared marker also rejects cross-plane and flowed asynchronous recursion.
            if (_closed || Delivering.Value || _retained == Capacity || !_queue.Writer.TryWrite(callback))
            {
                IncrementSaturating(ref _dropped);
                return false;
            }
            _retained++;
            return true;
        }
    }

    internal void Close()
    {
        lock (_sync)
        {
            if (_closed) return;
            _closed = true;
            _queue.Writer.TryComplete();
            while (_queue.Reader.TryRead(out _))
            {
                _retained--;
                IncrementSaturating(ref _dropped);
            }
            // A claimed callback remains retained until its real finally; never await it here.
        }
    }

    private async Task ConsumeAsync()
    {
        // Restore this neutral context after every callback, even if an observer changes ambient state.
        var context = ExecutionContext.Capture()!;
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            Action callback;
            lock (_sync)
            {
                if (_closed || !_queue.Reader.TryRead(out callback!)) continue;
            }
            var faulted = false;
            try
            {
                ExecutionContext.Run(context, static state =>
                {
                    Delivering.Value = true;
                    ((Action)state!)();
                }, callback);
            }
            catch (Exception)
            {
                // No retries, recursive diagnostics, or inline fallback.
                faulted = true;
            }
            finally
            {
                // Do not retain the settled delegate across the next idle await after releasing its slot.
                callback = null!;
                lock (_sync)
                {
                    if (faulted) IncrementSaturating(ref _faulted);
                    _retained--;
                }
            }
        }
    }

    // Called only while holding _sync.
    private static void IncrementSaturating(ref long total)
    {
        if (total != long.MaxValue) total++;
    }
}
