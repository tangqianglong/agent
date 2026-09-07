using System.Threading;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.Infrastructure.Agents;

/// <summary>
/// 使用 AsyncLocal 把单次运行预算传播到并行 Agent 调用；共享状态通过 Interlocked 保证并发下不超额。
/// </summary>
public sealed class AgentExecutionBudget : IAgentExecutionBudget
{
    private readonly AsyncLocal<BudgetState?> _current = new();

    public IDisposable BeginRun(Guid runId, int maxLlmCalls)
    {
        var previous = _current.Value;
        _current.Value = new BudgetState(runId, Math.Max(1, maxLlmCalls));
        return new Scope(this, previous);
    }

    public void ConsumeLlmCall()
    {
        var state = _current.Value;
        if (state is null) return;

        var consumed = Interlocked.Increment(ref state.ConsumedLlmCalls);
        if (consumed <= state.MaxLlmCalls) return;

        Interlocked.Decrement(ref state.ConsumedLlmCalls);
        throw new AgentBudgetExceededException(state.RunId, state.MaxLlmCalls);
    }

    public AgentExecutionBudgetSnapshot? GetCurrent()
    {
        var state = _current.Value;
        return state is null
            ? null
            : new AgentExecutionBudgetSnapshot(state.RunId, state.MaxLlmCalls, Volatile.Read(ref state.ConsumedLlmCalls));
    }

    private sealed class BudgetState(Guid runId, int maxLlmCalls)
    {
        public Guid RunId { get; } = runId;
        public int MaxLlmCalls { get; } = maxLlmCalls;
        public int ConsumedLlmCalls;
    }

    private sealed class Scope(AgentExecutionBudget owner, BudgetState? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner._current.Value = previous;
        }
    }
}
