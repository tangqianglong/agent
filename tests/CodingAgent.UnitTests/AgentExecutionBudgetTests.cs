using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class AgentExecutionBudgetTests
{
    [Fact]
    public void ConsumeLlmCall_RejectsCallsPastConfiguredLimit()
    {
        var runId = Guid.NewGuid();
        var sut = new AgentExecutionBudget();
        using var scope = sut.BeginRun(runId, maxLlmCalls: 2);

        sut.ConsumeLlmCall();
        sut.ConsumeLlmCall();
        var error = Assert.Throws<AgentBudgetExceededException>(() => sut.ConsumeLlmCall());

        Assert.Equal(runId, error.RunId);
        Assert.Equal(2, error.MaxLlmCalls);
        Assert.Equal(2, sut.GetCurrent()?.ConsumedLlmCalls);
    }

    [Fact]
    public async Task ConsumeLlmCall_SharesBudgetAcrossParallelAgentCalls()
    {
        var sut = new AgentExecutionBudget();
        using var scope = sut.BeginRun(Guid.NewGuid(), maxLlmCalls: 4);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(sut.ConsumeLlmCall)));

        Assert.Equal(4, sut.GetCurrent()?.ConsumedLlmCalls);
        await Assert.ThrowsAsync<AgentBudgetExceededException>(() => Task.Run(sut.ConsumeLlmCall));
    }
}
