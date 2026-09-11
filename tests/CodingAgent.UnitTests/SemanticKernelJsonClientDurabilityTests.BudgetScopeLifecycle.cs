using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed partial class SemanticKernelJsonClientDurabilityTests
{
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, false, 3)]
    [InlineData(false, true, 0)]
    [InlineData(false, true, 3)]
    [InlineData(true, false, 0)]
    [InlineData(true, false, 3)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 3)]
    public async Task BudgetScopeLifecycle_InheritedContextEnforcesLifetimeBeforeDispatch(
        bool durable, bool closed, int retryCount)
    {
        var budget = new AgentExecutionBudget();
        var fixture = CreateFixture(
            new InMemoryLlmOperationStore(),
            ScriptedChatCompletionService.Returning("{\"value\":\"ok\"}"),
            jsonRetryCount: retryCount);
        fixture = fixture with
        {
            Client = new SemanticKernelJsonClient(
                fixture.Provider,
                fixture.Options,
                fixture.Endpoint,
                fixture.Transport,
                new AgentOptions { MaxConcurrentLlmCalls = 8 },
                budget,
                fixture.Store,
                fixture.LeaseAccessor,
                NoopLlmDurabilityCheckpoint.Instance,
                NullLogger<SemanticKernelJsonClient>.Instance,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(1))
        };
        var runId = Guid.NewGuid();
        using var scope = budget.BeginRun(runId, 4);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = Task.Run(async () =>
        {
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(runId, budget.GetCurrent()?.RunId);
            Task<TestReply> InvokeAsync() => durable
                ? CompleteAsync(fixture)
                : fixture.Client.CompleteAsync<TestReply>(
                    AgentModelPurpose.Planning, SystemPrompt, UserPrompt, CancellationToken.None);
            if (closed)
            {
                if (durable)
                    await Assert.ThrowsAsync<ObjectDisposedException>(InvokeAsync);
                else
                {
                    var error = await Assert.ThrowsAsync<InvalidOperationException>(InvokeAsync);
                    Assert.IsType<ObjectDisposedException>(error.InnerException);
                }
                Assert.Equal(0, budget.GetCurrent()?.ConsumedLlmCalls);
            }
            else
            {
                var reply = await InvokeAsync();
                Assert.Equal("ok", reply.Value);
                Assert.Equal(1, budget.GetCurrent()?.ConsumedLlmCalls);
            }
        });
        if (closed) scope.Dispose();
        release.SetResult();
        await task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(closed ? 0 : 1, fixture.Chat.CallCount);
        Assert.Equal(durable && !closed ? 1 : 0, fixture.Store.AuthorizedAttempts.Length);
        if (closed) Assert.Null(budget.GetCurrent());
        else Assert.Equal(runId, budget.GetCurrent()?.RunId);
    }
}
