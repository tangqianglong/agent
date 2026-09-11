using CodingAgent.Application.ActionJournal;

namespace CodingAgent.UnitTests;

public sealed class AgentExecutionLeaseScopeLifecycleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void CapturedContext_AfterCloseThrowsRatherThanReturningLeaseOrNull(int replays)
    {
        var accessor = new AgentExecutionLeaseAccessor();
        var lease = CreateLease();
        using var scope = accessor.Push(lease);
        var context = Assert.IsType<ExecutionContext>(ExecutionContext.Capture());
        scope.Dispose();
        Assert.Null(accessor.Current);
        for (var i = 0; i < replays; i++)
        {
            ExecutionContext.Run(context.CreateCopy(), _ =>
                Assert.Throws<ObjectDisposedException>(() => accessor.Current), null);
            Assert.Null(accessor.Current);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task InheritedTasks_AfterCloseCannotReadLeaseOrTakeNullFallback(int workers)
    {
        var accessor = new AgentExecutionLeaseAccessor();
        using var scope = accessor.Push(CreateLease());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            await release.Task.WaitAsync(Timeout);
            Assert.Throws<ObjectDisposedException>(() => accessor.Current);
        })).ToArray();
        scope.Dispose();
        release.SetResult();
        await Task.WhenAll(tasks).WaitAsync(Timeout);
        Assert.Null(accessor.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NormalNesting_RestoresPreviousStateEvenWithIdenticalLeaseObject(bool sameLease)
    {
        var accessor = new AgentExecutionLeaseAccessor();
        var outerLease = CreateLease();
        var innerLease = sameLease ? outerLease : CreateLease();
        using var outer = accessor.Push(outerLease);
        using (accessor.Push(innerLease)) Assert.Same(innerLease, accessor.Current);
        Assert.Same(outerLease, accessor.Current);
        outer.Dispose();
        Assert.Null(accessor.Current);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public void OutOfOrderDispose_KeepsCurrentSlotAndSkipsClosedAncestors(int count, bool sameLease)
    {
        var accessor = new AgentExecutionLeaseAccessor();
        var rootLease = CreateLease();
        using var root = accessor.Push(rootLease);
        var scopes = Enumerable.Range(0, count)
            .Select(_ => accessor.Push(sameLease ? rootLease : CreateLease())).ToArray();
        var leafLease = sameLease ? rootLease : CreateLease();
        using var leaf = accessor.Push(leafLease);
        try
        {
            foreach (var scope in scopes) scope.Dispose();
            Assert.Same(leafLease, accessor.Current);
            leaf.Dispose();
            Assert.Same(rootLease, accessor.Current);
            root.Dispose();
            Assert.Null(accessor.Current);
        }
        finally
        {
            for (var i = scopes.Length - 1; i >= 0; i--) scopes[i].Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossContextDispose_ClosesSharedStateAndRestoresEachLocalSlot(bool hasParent)
    {
        var accessor = new AgentExecutionLeaseAccessor();
        var parentLease = CreateLease();
        using var parent = hasParent ? accessor.Push(parentLease) : null;
        using var child = accessor.Push(CreateLease());
        var context = Assert.IsType<ExecutionContext>(ExecutionContext.Capture());
        ExecutionContext.Run(context, _ =>
        {
            child.Dispose();
            Assert.Same(hasParent ? parentLease : null, accessor.Current);
        }, null);
        Assert.Throws<ObjectDisposedException>(() => accessor.Current);
        child.Dispose();
        Assert.Same(hasParent ? parentLease : null, accessor.Current);
    }

    [Fact]
    public void RepeatedDispose_DoesNotOverwriteLaterIndependentRun()
    {
        var accessor = new AgentExecutionLeaseAccessor();
        var lease = CreateLease();
        var old = accessor.Push(lease);
        old.Dispose();
        using var later = accessor.Push(lease);
        old.Dispose();
        old.Dispose();
        Assert.Same(lease, accessor.Current);
    }

    [Fact]
    public async Task IndependentChildContext_CanFinishWithoutResurrectingClosedParent()
    {
        var accessor = new AgentExecutionLeaseAccessor();
        using var parent = accessor.Push(CreateLease());
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = Task.Run(async () =>
        {
            var lease = CreateLease();
            using var child = accessor.Push(lease);
            ready.SetResult();
            await release.Task.WaitAsync(Timeout);
            Assert.Same(lease, accessor.Current);
            child.Dispose();
            Assert.Null(accessor.Current);
        });
        try
        {
            await ready.Task.WaitAsync(Timeout);
            parent.Dispose();
        }
        finally { release.TrySetResult(); }
        await task.WaitAsync(Timeout);
        Assert.Null(accessor.Current);
    }

    [Fact]
    public void NoScope_RemainsNull()
    {
        Assert.Null(new AgentExecutionLeaseAccessor().Current);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RejectedPush_DoesNotClearOrReplaceExistingLiveOrClosedScope(bool closed, bool invalidFence)
    {
        var accessor = new AgentExecutionLeaseAccessor();
        var lease = CreateLease();
        using var scope = accessor.Push(lease);
        var context = Assert.IsType<ExecutionContext>(ExecutionContext.Capture());
        if (closed) scope.Dispose();
        ExecutionContext.Run(context, _ =>
        {
            if (invalidFence)
                Assert.Throws<ArgumentOutOfRangeException>(() => accessor.Push(lease with { FencingToken = 0 }));
            else
                Assert.Throws<ArgumentNullException>(() => accessor.Push(null!));
            if (closed) Assert.Throws<ObjectDisposedException>(() => accessor.Current);
            else Assert.Same(lease, accessor.Current);
        }, null);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(64)]
    public async Task ConcurrentCloseAndRead_RejectsAllReadsAfterCloseWithoutNullFallback(int workers)
    {
        var accessor = new AgentExecutionLeaseAccessor();
        for (var round = 0; round < 10; round++)
        {
            var lease = CreateLease();
            using var scope = accessor.Push(lease);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
            {
                await release.Task.WaitAsync(Timeout);
                try { Assert.Same(lease, accessor.Current); }
                catch (ObjectDisposedException) { }
            })).ToArray();
            var close = Task.Run(async () =>
            {
                await release.Task.WaitAsync(Timeout);
                scope.Dispose();
            });
            release.SetResult();
            await Task.WhenAll(tasks).WaitAsync(Timeout);
            await close.WaitAsync(Timeout);
            for (var probe = 0; probe < 3; probe++)
                Assert.Throws<ObjectDisposedException>(() => accessor.Current);
            scope.Dispose();
            Assert.Null(accessor.Current);
        }
    }

    private static AgentJournalExecutionLease CreateLease()
    {
        var jobId = Guid.NewGuid();
        return new AgentJournalExecutionLease(
            jobId, OperationIdentity.CreateRunId(jobId, 1), OperationIdentity.CreateRunAttemptId(jobId, 1),
            1, "unit-lifecycle-worker", 1, "worker/v1", "orchestrator/v1", 8);
    }
}
