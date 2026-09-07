using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class TerminalCleanupCoordinatorTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task Bounded(Task task) => task.WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public void NullCallbackIsRejected() => Assert.Throws<ArgumentNullException>(() => new TerminalCleanupCoordinator(null!));

    [Fact]
    public void SettlingInitializationDoesNotRequestCleanup()
    {
        var count = 0;
        var owner = new TerminalCleanupCoordinator(() => { count++; return Task.CompletedTask; });
        owner.MarkInitializationSettled();
        Assert.False(owner.IsRequested);
        Assert.False(owner.Completion.IsCompleted);
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task RequestBeforeInitializationCannotTouchResources()
    {
        var count = 0;
        var owner = new TerminalCleanupCoordinator(() => { Interlocked.Increment(ref count); return Task.CompletedTask; });
        var cleanup = owner.RequestCleanup();
        Assert.True(owner.IsRequested);
        Assert.Same(owner.Completion, cleanup);
        await Assert.ThrowsAsync<TimeoutException>(() => cleanup.WaitAsync(TimeSpan.FromMilliseconds(30)));
        Assert.Equal(0, count);
        Assert.False(cleanup.IsCompleted);
        owner.MarkInitializationSettled();
        await Bounded(cleanup);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task InitializedBeforeRequestCompletes()
    {
        var count = 0;
        var owner = new TerminalCleanupCoordinator(() => { count++; return Task.CompletedTask; });
        owner.MarkInitializationSettled();
        await Bounded(owner.RequestCleanup());
        Assert.Equal(1, count);
        Assert.True(owner.Completion.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentRequestsShareOneAttempt(bool initializeFirst)
    {
        var count = 0; var entered = Signal(); var release = Signal();
        var owner = new TerminalCleanupCoordinator(async () =>
        {
            Interlocked.Increment(ref count); entered.TrySetResult(); await release.Task;
        });
        if (initializeFirst) owner.MarkInitializationSettled();
        var tasks = new Task[128];
        Parallel.For(0, tasks.Length, i => { tasks[i] = owner.RequestCleanup(); });
        Assert.All(tasks, t => Assert.Same(owner.Completion, t));
        if (!initializeFirst) { Assert.Equal(0, count); owner.MarkInitializationSettled(); }
        await Bounded(entered.Task);
        Assert.Equal(1, count);
        Assert.False(owner.Completion.IsCompleted);
        release.TrySetResult();
        await Bounded(Task.WhenAll(tasks));
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ConcurrentRepeatedSettlementAndRequestAreIdempotent()
    {
        var count = 0;
        var owner = new TerminalCleanupCoordinator(() => { Interlocked.Increment(ref count); return Task.CompletedTask; });
        await Bounded(Task.WhenAll(Enumerable.Range(0, 128).Select(i => Task.Run(() =>
        {
            if (i % 2 == 0) owner.MarkInitializationSettled();
            else _ = owner.RequestCleanup();
        }))));
        await Bounded(owner.Completion);
        Assert.Equal(1, count);
        Assert.Same(owner.Completion, owner.RequestCleanup());
    }

    [Fact]
    public async Task CleanupIsNotInvokedInlineOnRequestingThread()
    {
        using var inCaller = new ThreadLocal<bool>();
        var ranInline = true;
        var owner = new TerminalCleanupCoordinator(() => { ranInline = inCaller.Value; return Task.CompletedTask; });
        owner.MarkInitializationSettled();
        inCaller.Value = true;
        var task = owner.RequestCleanup();
        inCaller.Value = false;
        await Bounded(task);
        Assert.False(ranInline);
    }

    [Fact]
    public async Task AsyncCleanupMustFinishBeforeCompletion()
    {
        var entered = Signal(); var usersDrained = Signal(); var released = false;
        var owner = new TerminalCleanupCoordinator(async () =>
        {
            entered.TrySetResult(); await usersDrained.Task; released = true;
        });
        owner.MarkInitializationSettled();
        var task = owner.RequestCleanup();
        await Bounded(entered.Task);
        Assert.False(task.IsCompleted);
        Assert.False(released);
        usersDrained.TrySetResult();
        await Bounded(task);
        Assert.True(released);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureStaysObservableAndIsNeverRetried(bool asynchronous)
    {
        var expected = new InvalidOperationException("synthetic"); var count = 0;
        var owner = new TerminalCleanupCoordinator(() =>
        {
            Interlocked.Increment(ref count);
            if (asynchronous) return Task.FromException(expected);
            throw expected;
        });
        owner.MarkInitializationSettled();
        var task = owner.RequestCleanup();
        Assert.Same(expected, await Assert.ThrowsAsync<InvalidOperationException>(() => Bounded(task)));
        Assert.Same(task, owner.RequestCleanup());
        Assert.Same(expected, await Assert.ThrowsAsync<InvalidOperationException>(() => Bounded(owner.RequestCleanup())));
        Assert.True(task.IsFaulted);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task CanceledDelegateIsFailedCleanupNotSuccessOrRetry()
    {
        var count = 0;
        var owner = new TerminalCleanupCoordinator(() =>
        {
            count++; return Task.FromCanceled(new CancellationToken(true));
        });
        owner.MarkInitializationSettled();
        var task = owner.RequestCleanup();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Bounded(task));
        Assert.True(task.IsFaulted);
        Assert.False(task.IsCanceled);
        Assert.Same(task, owner.RequestCleanup());
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ReentrantRequestSeesAlreadyPublishedCompletion()
    {
        TerminalCleanupCoordinator? owner = null; Task? nested = null; var count = 0;
        owner = new TerminalCleanupCoordinator(() => { count++; nested = owner!.RequestCleanup(); return Task.CompletedTask; });
        owner.MarkInitializationSettled();
        var task = owner.RequestCleanup();
        await Bounded(task);
        Assert.Same(task, nested);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task CancelingWaiterDoesNotCancelCleanupOrCauseRetry()
    {
        var entered = Signal(); var release = Signal(); var count = 0;
        var owner = new TerminalCleanupCoordinator(async () => { count++; entered.TrySetResult(); await release.Task; });
        owner.MarkInitializationSettled();
        var task = owner.RequestCleanup();
        await Bounded(entered.Task);
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(cancel.Token));
        Assert.False(task.IsCompleted);
        release.TrySetResult();
        await Bounded(owner.RequestCleanup());
        Assert.Equal(1, count);
    }
}
