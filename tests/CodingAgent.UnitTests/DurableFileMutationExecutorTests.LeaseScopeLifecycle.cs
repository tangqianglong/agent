using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed partial class DurableFileMutationExecutorTests
{
    [Theory]
    [InlineData(DurableFileMutationKind.Create, false)]
    [InlineData(DurableFileMutationKind.Create, true)]
    [InlineData(DurableFileMutationKind.Update, false)]
    [InlineData(DurableFileMutationKind.Update, true)]
    [InlineData(DurableFileMutationKind.Delete, false)]
    [InlineData(DurableFileMutationKind.Delete, true)]
    public async Task LeaseScopeLifecycle_DurableMutationCannotUseEndedLease(
        DurableFileMutationKind mutation, bool closed)
    {
        var ownedRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-durable-files"));
        Assert.Equal(ownedRoot, Path.GetDirectoryName(Path.GetFullPath(root)));
        Assert.True(Guid.TryParseExact(Path.GetFileName(root), "N", out _));
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "src", "Value.txt");
        var before = mutation == DurableFileMutationKind.Create ? null : Bytes("before-scope");
        var after = mutation == DurableFileMutationKind.Delete ? null : Bytes("after-scope");
        if (before is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllBytesAsync(target, before);
        }
        var accessor = new AgentExecutionLeaseAccessor();
        var store = new InMemoryOperationStore();
        var executor = new DurableFileMutationExecutor(store, accessor);
        var request = CreateRequest(target, mutation, before, after);
        using var scope = accessor.Push(Lease);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = Task.Run(async () =>
        {
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (closed)
                await Assert.ThrowsAsync<ObjectDisposedException>(() => executor.ExecuteAsync(request, CancellationToken.None));
            else Assert.NotNull((await executor.ExecuteAsync(request, CancellationToken.None)).OperationId);
        });
        if (closed) scope.Dispose();
        release.SetResult();
        await task.WaitAsync(TimeSpan.FromSeconds(15));
        var expected = closed ? before : after;
        if (expected is null) Assert.False(File.Exists(target));
        else Assert.Equal(expected, await File.ReadAllBytesAsync(target));
        Assert.Equal(closed ? 0 : 1, store.DispatchAuthorizations);
        if (closed)
        {
            Assert.Null(store.Definition);
            Assert.Null(store.Snapshot);
            Assert.Null(accessor.Current);
        }
    }
}
