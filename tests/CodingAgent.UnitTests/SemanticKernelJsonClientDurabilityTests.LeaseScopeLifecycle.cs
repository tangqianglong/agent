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
    public async Task LeaseScopeLifecycle_ExplicitOperationCannotUseEndedLeaseOrFallback(
        bool durable, bool closed, int retries)
    {
        var fixture = CreateFixture(
            new InMemoryLlmOperationStore(),
            ScriptedChatCompletionService.Returning("{\"value\":\"ok\"}"),
            jsonRetryCount: retries);
        // No real budget scope: the lease boundary, not629's budget fix, must reject this call.
        fixture = fixture with
        {
            Client = new SemanticKernelJsonClient(
                fixture.Provider, fixture.Options, fixture.Endpoint, fixture.Transport,
                new AgentOptions { MaxConcurrentLlmCalls = 8 }, new RecordingExecutionBudget(),
                durable ? fixture.Store : DisabledLlmOperationStore.Instance,
                fixture.LeaseAccessor, NoopLlmDurabilityCheckpoint.Instance,
                NullLogger<SemanticKernelJsonClient>.Instance, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1))
        };
        using var scope = fixture.LeaseAccessor.Push(fixture.Lease);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = Task.Run(async () =>
        {
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Task<TestReply> InvokeAsync() => fixture.Client.CompleteAsync<TestReply>(
                TestOperation, AgentModelPurpose.Planning, SystemPrompt, UserPrompt, CancellationToken.None);
            if (closed) await Assert.ThrowsAsync<ObjectDisposedException>(InvokeAsync);
            else Assert.Equal("ok", (await InvokeAsync()).Value);
        });
        if (closed) scope.Dispose();
        release.SetResult();
        await task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(closed ? 0 : 1, fixture.Chat.CallCount);
        Assert.Equal(durable && !closed ? 1 : 0, fixture.Store.AuthorizeCalls);
        Assert.Equal(durable && !closed ? 1 : 0, fixture.Store.AuthorizedAttempts.Length);
        if (closed) Assert.Null(fixture.LeaseAccessor.Current);
    }
}
