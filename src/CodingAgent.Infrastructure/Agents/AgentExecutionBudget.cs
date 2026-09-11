using System.Threading;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.Infrastructure.Agents;

/// <summary>
/// 使用 AsyncLocal 传播单次运行预算；共享状态同步关闭、调用准入和快照，防止已结束运行继续消耗预算。
/// </summary>
public sealed class AgentExecutionBudget : IAgentExecutionBudget
{
    private readonly AsyncLocal<BudgetState?> _current = new();

    public IDisposable BeginRun(Guid runId, int maxLlmCalls)
    {
        var state = new BudgetState(runId, Math.Max(1, maxLlmCalls), _current.Value);
        _current.Value = state;
        return new Scope(this, state);
    }

    // Do not erase an inherited closed state: null would silently allow an unbudgeted call.
    public void ConsumeLlmCall() => _current.Value?.ConsumeLlmCall();

    public AgentExecutionBudgetSnapshot? GetCurrent() => _current.Value?.GetSnapshot();

    private sealed class BudgetState(Guid runId, int maxLlmCalls, BudgetState? previous)
    {
        private readonly object _sync = new();
        private int _consumedLlmCalls;
        private bool _closed;

        public BudgetState? Previous { get; } = previous;

        public bool IsClosed
        {
            get { lock (_sync) return _closed; }
        }

        public void ConsumeLlmCall()
        {
            // Keep close/admission/snapshot linearizable without awaits or external callbacks.
            lock (_sync)
            {
                if (_closed)
                    throw new ObjectDisposedException(nameof(AgentExecutionBudget), "The execution budget scope has ended.");
                if (_consumedLlmCalls >= maxLlmCalls)
                    throw new AgentBudgetExceededException(runId, maxLlmCalls);
                _consumedLlmCalls++;
            }
        }

        public AgentExecutionBudgetSnapshot GetSnapshot()
        {
            lock (_sync)
                return new AgentExecutionBudgetSnapshot(runId, maxLlmCalls, _consumedLlmCalls);
        }

        public void Close()
        {
            lock (_sync) _closed = true;
        }
    }

    private sealed class Scope(AgentExecutionBudget owner, BudgetState state) : IDisposable
    {
        public void Dispose()
        {
            state.Close();
            // Closure is shared; restoring an ambient slot is local to each execution context.
            // A shared one-shot disposed flag would prevent another context from restoring itself.
            if (!ReferenceEquals(owner._current.Value, state)) return;

            var previous = state.Previous;
            while (previous is not null && previous.IsClosed) previous = previous.Previous;
            owner._current.Value = previous;
        }
    }
}
