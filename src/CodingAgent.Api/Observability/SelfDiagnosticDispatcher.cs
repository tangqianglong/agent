using System.Threading.Channels;
using CodingAgent.Application.Observability;
using Plane = CodingAgent.Application.Observability.AgentSelfDiagnosticDispatchDiagnostics.Plane;

namespace CodingAgent.Api.Observability;

// Strings originate only from the fixed known-event table, never EventSource payloads or request state.
internal readonly record struct SelfDiagnosticRecord(
    string Source, int EventId, string Kind, string Severity, bool IsError,
    long DroppedItems = 0, long Occurrences = 1, long Suppressed = 0);

internal sealed class SelfDiagnosticDispatcher
{
    internal const int Capacity = 64;
    private static readonly AsyncLocal<Plane?> Delivery = new();
    private readonly object _gate = new();
    private readonly Channel<SelfDiagnosticRecord> _queue = Channel.CreateBounded<SelfDiagnosticRecord>(
        new BoundedChannelOptions(Capacity)
        {
            SingleReader = false, // Close also discards queued (not claimed) records under the gate.
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
    private readonly Plane _plane;
    private readonly Action<SelfDiagnosticRecord> _deliver;
    private bool _closed;
    private int _retained;
    private int _active;
    private long _delivered;
    private long _dropped;
    private long _faulted;

    internal SelfDiagnosticDispatcher(Plane plane, Action<SelfDiagnosticRecord> deliver)
    {
        _plane = plane;
        _deliver = deliver;
        // Exactly one persistent consumer. Never capture request Activity/AsyncLocal/logging scopes.
        if (ExecutionContext.IsFlowSuppressed()) Completion = Task.Run(ConsumeAsync);
        else
        {
            using (ExecutionContext.SuppressFlow()) Completion = Task.Run(ConsumeAsync);
        }
    }

    internal static Plane? CurrentDelivery => Delivery.Value;
    internal Task Completion { get; }
    internal int Retained { get { lock (_gate) return _retained; } }
    internal int Active { get { lock (_gate) return _active; } }
    internal long Delivered { get { lock (_gate) return _delivered; } }
    internal long Dropped { get { lock (_gate) return _dropped; } }
    internal long Faulted { get { lock (_gate) return _faulted; } }

    internal bool TryWrite(SelfDiagnosticRecord record)
    {
        lock (_gate)
        {
            if (_closed || _retained >= Capacity)
            {
                _dropped = Math.Min(_dropped, long.MaxValue - 1) + 1;
                AgentSelfDiagnosticDispatchDiagnostics.Drop(_plane);
                return false;
            }
            // Capacity includes the claimed callback, not just the channel's queued items.
            if (!_queue.Writer.TryWrite(record))
            {
                _dropped = Math.Min(_dropped, long.MaxValue - 1) + 1;
                AgentSelfDiagnosticDispatchDiagnostics.Drop(_plane);
                return false;
            }
            _retained++;
            AgentSelfDiagnosticDispatchDiagnostics.Admit(_plane);
            return true;
        }
    }

    internal void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _queue.Writer.TryComplete();
            while (_queue.Reader.TryRead(out _))
            {
                _retained--;
                _dropped = Math.Min(_dropped, long.MaxValue - 1) + 1;
                AgentSelfDiagnosticDispatchDiagnostics.DiscardQueued(_plane);
            }
            // A claimed callback remains retained until its actual finally, even after Dispose.
        }
    }

    private async Task ConsumeAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            SelfDiagnosticRecord record;
            lock (_gate)
            {
                if (_closed || !_queue.Reader.TryRead(out record)) continue;
                _active++;
                AgentSelfDiagnosticDispatchDiagnostics.Claim(_plane);
            }
            var previous = Delivery.Value;
            var faulted = false;
            try
            {
                Delivery.Value = _plane;
                _deliver(record);
            }
            catch (Exception)
            {
                // No retries, recursive failure logging, or inline fallback.
                faulted = true;
            }
            finally
            {
                Delivery.Value = previous;
                lock (_gate)
                {
                    if (faulted) _faulted = Math.Min(_faulted, long.MaxValue - 1) + 1;
                    else _delivered = Math.Min(_delivered, long.MaxValue - 1) + 1;
                    _active--;
                    _retained--;
                    AgentSelfDiagnosticDispatchDiagnostics.Settle(_plane, faulted);
                }
            }
        }
    }
}
