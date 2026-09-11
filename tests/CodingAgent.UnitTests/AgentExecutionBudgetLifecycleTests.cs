using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class AgentExecutionBudgetLifecycleTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 3)]
    [InlineData(1, 1)]
    [InlineData(1, 3)]
    public void CapturedContext_AfterCloseRetainsIdentityButRejectsAdmission(int consumed, int replays)
    {
        var budget = new AgentExecutionBudget();
        var runId = Guid.NewGuid();
        var scope = budget.BeginRun(runId, 4);
        for (var i = 0; i < consumed; i++) budget.ConsumeLlmCall();
        var context = Assert.IsType<ExecutionContext>(ExecutionContext.Capture());
        scope.Dispose();
        Assert.Null(budget.GetCurrent());

        for (var i = 0; i < replays; i++)
        {
            ExecutionContext.Run(context.CreateCopy(), _ =>
            {
                AssertSnapshot(budget, runId, 4, consumed);
                Assert.Throws<ObjectDisposedException>(budget.ConsumeLlmCall);
                AssertSnapshot(budget, runId, 4, consumed);
            }, null);
            Assert.Null(budget.GetCurrent());
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 16)]
    [InlineData(1, 1)]
    [InlineData(1, 16)]
    public async Task InheritedTasks_AfterCloseCannotBecomeUnbudgeted(int consumed, int workers)
    {
        var budget = new AgentExecutionBudget();
        var runId = Guid.NewGuid();
        using var scope = budget.BeginRun(runId, 32);
        for (var i = 0; i < consumed; i++) budget.ConsumeLlmCall();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            await release.Task.WaitAsync(TestTimeout);
            AssertSnapshot(budget, runId, 32, consumed);
            Assert.Throws<ObjectDisposedException>(budget.ConsumeLlmCall);
            AssertSnapshot(budget, runId, 32, consumed);
        })).ToArray();
        scope.Dispose();
        release.SetResult();
        await Task.WhenAll(tasks).WaitAsync(TestTimeout);
        Assert.Null(budget.GetCurrent());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    public void OutOfOrderDispose_DoesNotReplaceCurrentIndependentRun(int outerConsumed, int innerConsumed)
    {
        var budget = new AgentExecutionBudget();
        using var outer = budget.BeginRun(Guid.NewGuid(), 2);
        for (var i = 0; i < outerConsumed; i++) budget.ConsumeLlmCall();
        var innerId = Guid.NewGuid();
        using var inner = budget.BeginRun(innerId, 3);
        for (var i = 0; i < innerConsumed; i++) budget.ConsumeLlmCall();

        outer.Dispose();
        AssertSnapshot(budget, innerId, 3, innerConsumed);
        budget.ConsumeLlmCall();
        AssertSnapshot(budget, innerId, 3, innerConsumed + 1);
        inner.Dispose();
        Assert.Null(budget.GetCurrent());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    public void NormalNesting_RestoresOuterIdentityAndCount(int outerConsumed, int innerConsumed)
    {
        var budget = new AgentExecutionBudget();
        var outerId = Guid.NewGuid();
        using var outer = budget.BeginRun(outerId, 2);
        for (var i = 0; i < outerConsumed; i++) budget.ConsumeLlmCall();
        using (budget.BeginRun(Guid.NewGuid(), 3))
        {
            for (var i = 0; i < innerConsumed; i++) budget.ConsumeLlmCall();
        }
        AssertSnapshot(budget, outerId, 2, outerConsumed);
        budget.ConsumeLlmCall();
        AssertSnapshot(budget, outerId, 2, outerConsumed + 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Restoration_SkipsClosedAncestorsButPreservesLiveAncestor(int ancestors)
    {
        var budget = new AgentExecutionBudget();
        var rootId = Guid.NewGuid();
        using var root = budget.BeginRun(rootId, 2);
        budget.ConsumeLlmCall();
        var scopes = Enumerable.Range(0, ancestors)
            .Select(_ => budget.BeginRun(Guid.NewGuid(), 4)).ToArray();
        var leafId = Guid.NewGuid();
        using var leaf = budget.BeginRun(leafId, 5);
        try
        {
            foreach (var scope in scopes) scope.Dispose();
            AssertSnapshot(budget, leafId, 5, 0);
            leaf.Dispose();
            AssertSnapshot(budget, rootId, 2, 1);
            budget.ConsumeLlmCall();
            AssertSnapshot(budget, rootId, 2, 2);
        }
        finally
        {
            for (var i = scopes.Length - 1; i >= 0; i--) scopes[i].Dispose();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void RepeatedDispose_DoesNotOverwriteUnrelatedLaterRun(int consumed)
    {
        var budget = new AgentExecutionBudget();
        var old = budget.BeginRun(Guid.NewGuid(), 1);
        old.Dispose();
        var newId = Guid.NewGuid();
        using var next = budget.BeginRun(newId, 2);
        for (var i = 0; i < consumed; i++) budget.ConsumeLlmCall();
        old.Dispose();
        old.Dispose();
        AssertSnapshot(budget, newId, 2, consumed);
        budget.ConsumeLlmCall();
        AssertSnapshot(budget, newId, 2, consumed + 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossContextDispose_StillRestoresEachContextsOwnAmbientSlot(bool hasParent)
    {
        var budget = new AgentExecutionBudget();
        var parentId = Guid.NewGuid();
        using var parent = hasParent ? budget.BeginRun(parentId, 2) : null;
        var childId = Guid.NewGuid();
        using var child = budget.BeginRun(childId, 1);
        var context = Assert.IsType<ExecutionContext>(ExecutionContext.Capture());
        ExecutionContext.Run(context, _ =>
        {
            child.Dispose();
            if (hasParent) AssertSnapshot(budget, parentId, 2, 0);
            else Assert.Null(budget.GetCurrent());
        }, null);

        // Closure is shared, but the caller still owns its inherited ambient slot.
        AssertSnapshot(budget, childId, 1, 0);
        Assert.Throws<ObjectDisposedException>(budget.ConsumeLlmCall);
        child.Dispose();
        if (hasParent) AssertSnapshot(budget, parentId, 2, 0);
        else Assert.Null(budget.GetCurrent());
    }

    [Fact]
    public async Task IndependentNestedRun_InAnotherContextSurvivesParentClosure()
    {
        var budget = new AgentExecutionBudget();
        using var parent = budget.BeginRun(Guid.NewGuid(), 1);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = Task.Run(async () =>
        {
            var childId = Guid.NewGuid();
            using var child = budget.BeginRun(childId, 2);
            ready.SetResult();
            await release.Task.WaitAsync(TestTimeout);
            budget.ConsumeLlmCall();
            AssertSnapshot(budget, childId, 2, 1);
            child.Dispose();
            Assert.Null(budget.GetCurrent());
        });
        try
        {
            await ready.Task.WaitAsync(TestTimeout);
            parent.Dispose();
        }
        finally
        {
            release.TrySetResult();
        }
        await task.WaitAsync(TestTimeout);
        Assert.Null(budget.GetCurrent());
    }

    [Fact]
    public void NoScope_RemainsCompatibleNoop()
    {
        var budget = new AgentExecutionBudget();
        budget.ConsumeLlmCall();
        Assert.Null(budget.GetCurrent());
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void NonpositiveLimit_RemainsClampedToOne(int configured)
    {
        var budget = new AgentExecutionBudget();
        var runId = Guid.NewGuid();
        using var scope = budget.BeginRun(runId, configured);
        budget.ConsumeLlmCall();
        var error = Assert.Throws<AgentBudgetExceededException>(budget.ConsumeLlmCall);
        Assert.Equal(runId, error.RunId);
        Assert.Equal(1, error.MaxLlmCalls);
        AssertSnapshot(budget, runId, 1, 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    public async Task ParallelLiveAdmission_NeverExceedsLimitAndSnapshotsStayBounded(int limit)
    {
        var budget = new AgentExecutionBudget();
        var runId = Guid.NewGuid();
        using var scope = budget.BeginRun(runId, limit);
        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
        {
            var admitted = false;
            try
            {
                budget.ConsumeLlmCall();
                admitted = true;
            }
            catch (AgentBudgetExceededException error)
            {
                Assert.Equal(runId, error.RunId);
                Assert.Equal(limit, error.MaxLlmCalls);
            }
            var snapshot = Assert.IsType<AgentExecutionBudgetSnapshot>(budget.GetCurrent());
            Assert.InRange(snapshot.ConsumedLlmCalls, 0, limit);
            return admitted;
        }))).WaitAsync(TestTimeout);
        Assert.Equal(limit, results.Count(admitted => admitted));
        AssertSnapshot(budget, runId, limit, limit);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(64)]
    public async Task ConcurrentCloseAndConsume_AccountsForAdmissionsAndRejectsAfterClose(int workers)
    {
        var budget = new AgentExecutionBudget();
        for (var round = 0; round < 10; round++)
        {
            var runId = Guid.NewGuid();
            using var scope = budget.BeginRun(runId, workers);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
            {
                await release.Task.WaitAsync(TestTimeout);
                try
                {
                    budget.ConsumeLlmCall();
                    return true;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            })).ToArray();
            var close = Task.Run(async () =>
            {
                await release.Task.WaitAsync(TestTimeout);
                scope.Dispose();
            });
            release.SetResult();
            var results = await Task.WhenAll(tasks).WaitAsync(TestTimeout);
            await close.WaitAsync(TestTimeout);
            var admitted = results.Count(value => value);
            AssertSnapshot(budget, runId, workers, admitted);
            for (var probe = 0; probe < 3; probe++)
                Assert.Throws<ObjectDisposedException>(budget.ConsumeLlmCall);
            AssertSnapshot(budget, runId, workers, admitted);
            scope.Dispose();
            Assert.Null(budget.GetCurrent());
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ClosedExhaustedBudget_ReportsLifetimeRatherThanBudgetExhaustion(int limit)
    {
        var budget = new AgentExecutionBudget();
        using var scope = budget.BeginRun(Guid.NewGuid(), limit);
        for (var i = 0; i < limit; i++) budget.ConsumeLlmCall();
        var context = Assert.IsType<ExecutionContext>(ExecutionContext.Capture());
        scope.Dispose();
        ExecutionContext.Run(context, _ =>
        {
            Assert.Throws<ObjectDisposedException>(budget.ConsumeLlmCall);
            Assert.Equal(limit, budget.GetCurrent()?.ConsumedLlmCalls);
        }, null);
    }

    private static void AssertSnapshot(AgentExecutionBudget budget, Guid runId, int limit, int consumed)
    {
        var snapshot = Assert.IsType<AgentExecutionBudgetSnapshot>(budget.GetCurrent());
        Assert.Equal(runId, snapshot.RunId);
        Assert.Equal(limit, snapshot.MaxLlmCalls);
        Assert.Equal(consumed, snapshot.ConsumedLlmCalls);
    }
}
