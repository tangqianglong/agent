using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed partial class DurableCommandExecutorTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LeaseScopeLifecycle_CommandCannotUseEndedLeaseOrFallback(bool durable, bool closed)
    {
        var accessor = new AgentExecutionLeaseAccessor();
        var store = new RecordingCommandOperationStore();
        var executor = new DurableCommandExecutor(
            durable ? store : DisabledDurableOperationStore.Instance, accessor,
            StaticEnvironmentFingerprintProvider.Default, TimeSpan.FromSeconds(20), ToolArtifactIdentity);
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("scope-live")));
        using var scope = accessor.Push(Lease);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = Task.Run(async () =>
        {
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (closed)
                await Assert.ThrowsAsync<ObjectDisposedException>(() => executor.ExecuteAsync(
                    CreateRequest(), dispatcher, CancellationToken.None));
            else
            {
                var result = await executor.ExecuteAsync(CreateRequest(), dispatcher, CancellationToken.None);
                Assert.Equal("scope-live", result.StandardOutput);
            }
        });
        if (closed) scope.Dispose();
        release.SetResult();
        try { await task.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { await AwaitReconciliationPublicationAsync(); }
        Assert.Equal(closed ? 0 : 1, dispatcher.DispatchIdentities.Count);
        Assert.Equal(durable && !closed ? 1 : 0, store.GetOrPrepareCount);
        Assert.Equal(durable && !closed ? 1 : 0, store.AuthorizeDispatchCount);
        if (closed)
        {
            Assert.Empty(dispatcher.ReconciliationIdentities);
            Assert.Empty(dispatcher.CleanupIdentities);
            Assert.Null(accessor.Current);
        }
    }
}
