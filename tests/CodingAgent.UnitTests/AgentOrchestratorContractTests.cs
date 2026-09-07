using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed class AgentOrchestratorContractTests
{
    [Fact]
    public void DurableExecutionOverload_IsRequiredImplementationContract()
    {
        var method = typeof(IAgentOrchestrator).GetMethod(
            nameof(IAgentOrchestrator.RunAsync),
            [
                typeof(AgentRunRequest),
                typeof(AgentRunExecutionContext),
                typeof(IAgentRunProgressReporter),
                typeof(CancellationToken)
            ]);

        Assert.NotNull(method);
        Assert.True(method!.IsAbstract);
    }
}
