using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitCustodyProcessInputTests
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_UsesSingleOwnerAndSendsAbortOnlyForReferenceGuard(bool abort)
    {
        using var slots = new SemaphoreSlim(1, 1);
        var writer = new ProbeWriter();
        var owner = GitCustodyProcessInput.Reserve(slots);
        owner.Attach(writer);
        var close = owner.CloseAsync(abort, CancellationToken.None);
        await close.WaitAsync(TestDeadline);
        Assert.Equal(abort ? ["write:abort", "flush", "close"] : new[] { "flush", "close" }, writer.Calls);
        Assert.Same(close, owner.CloseAsync(!abort, CancellationToken.None));
        Assert.Equal(1, slots.CurrentCount);
        Assert.Equal(1, writer.CloseCount);
    }

    [Theory]
    [InlineData("write")]
    [InlineData("flush")]
    [InlineData("close")]
    public async Task Close_SynchronousBlockingPhaseCannotBlockCallerOrReleaseSlotAtWaitDeadline(string phase)
    {
        using var slots = new SemaphoreSlim(1, 1);
        using var unblock = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callerThread = Environment.CurrentManagedThreadId;
        var workerThread = 0;
        var writer = new ProbeWriter
        {
            BeforePhase = current =>
            {
                if (current != phase)
                    return;
                workerThread = Environment.CurrentManagedThreadId;
                entered.TrySetResult();
                if (!unblock.Wait(TestDeadline))
                    throw new TimeoutException("Test did not release stdin worker.");
            }
        };
        var owner = GitCustodyProcessInput.Reserve(slots);
        owner.Attach(writer);
        var close = owner.CloseAsync(true, deadline.Token);
        try
        {
            await entered.Task.WaitAsync(TestDeadline);
            Assert.NotEqual(callerThread, workerThread);
            Assert.False(close.IsCompleted);
            deadline.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => close.WaitAsync(deadline.Token));
            Assert.False(close.IsCompleted);
            Assert.Equal(0, slots.CurrentCount);
            Assert.Throws<GitWorktreeCustodyUnavailableException>(() => GitCustodyProcessInput.Reserve(slots));
        }
        finally
        {
            unblock.Set();
            await Record.ExceptionAsync(() => close.WaitAsync(TestDeadline));
        }
        Assert.Equal(1, writer.CloseCount);
        Assert.Equal(1, slots.CurrentCount);
        var next = GitCustodyProcessInput.Reserve(slots);
        next.ReleaseUnused();
    }

    [Theory]
    [InlineData("write")]
    [InlineData("flush")]
    [InlineData("close")]
    public async Task Close_PreservesPhaseFailureAndStillAttemptsClose(string phase)
    {
        using var slots = new SemaphoreSlim(1, 1);
        var injected = new IOException("stdin " + phase + " failed");
        var writer = new ProbeWriter { BeforePhase = current => { if (current == phase) throw injected; } };
        var owner = GitCustodyProcessInput.Reserve(slots);
        owner.Attach(writer);
        var close = owner.CloseAsync(true, CancellationToken.None);
        var failure = await Assert.ThrowsAsync<IOException>(() => close.WaitAsync(TestDeadline));
        Assert.Same(injected, failure);
        Assert.Same(close, owner.CloseAsync(true, CancellationToken.None));
        Assert.Equal(1, writer.CloseCount);
        Assert.Equal(1, slots.CurrentCount);
    }

    [Theory]
    [InlineData("write")]
    [InlineData("flush")]
    public async Task Close_PreservesOperationAndCloseFailures(string phase)
    {
        using var slots = new SemaphoreSlim(1, 1);
        var operation = new IOException("operation failed");
        var closeFailure = new InvalidOperationException("close failed");
        var writer = new ProbeWriter
        {
            BeforePhase = current =>
            {
                if (current == phase) throw operation;
                if (current == "close") throw closeFailure;
            }
        };
        var owner = GitCustodyProcessInput.Reserve(slots);
        owner.Attach(writer);
        var actual = await Assert.ThrowsAsync<AggregateException>(
            () => owner.CloseAsync(true, CancellationToken.None).WaitAsync(TestDeadline));
        Assert.Equal(new Exception[] { operation, closeFailure }, actual.InnerExceptions);
        Assert.Equal(1, slots.CurrentCount);
    }

    [Fact]
    public async Task Close_PreCancelledDeadlineSkipsAbortAndFlushButStillCloses()
    {
        using var slots = new SemaphoreSlim(1, 1);
        using var deadline = new CancellationTokenSource();
        deadline.Cancel();
        var writer = new ProbeWriter();
        var owner = GitCustodyProcessInput.Reserve(slots);
        owner.Attach(writer);
        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => owner.CloseAsync(true, deadline.Token).WaitAsync(TestDeadline));
        Assert.Equal(deadline.Token, actual.CancellationToken);
        Assert.Equal(new[] { "close" }, writer.Calls);
        Assert.Equal(1, slots.CurrentCount);
    }

    [Fact]
    public async Task Close_LateFailureAfterCallerTimeoutRemainsObservable()
    {
        using var slots = new SemaphoreSlim(1, 1);
        using var unblock = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var injected = new IOException("late close failure");
        var writer = new ProbeWriter
        {
            BeforePhase = current =>
            {
                if (current != "close") return;
                entered.TrySetResult();
                if (!unblock.Wait(TestDeadline)) throw new TimeoutException("Test release missing.");
                throw injected;
            }
        };
        var owner = GitCustodyProcessInput.Reserve(slots);
        owner.Attach(writer);
        var close = owner.CloseAsync(false, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TestDeadline);
            await Assert.ThrowsAsync<TimeoutException>(() => close.WaitAsync(TimeSpan.FromMilliseconds(30)));
            Assert.Equal(0, slots.CurrentCount);
        }
        finally { unblock.Set(); }
        var failure = await Assert.ThrowsAsync<IOException>(() => close.WaitAsync(TestDeadline));
        Assert.Same(injected, failure);
        Assert.Equal(1, slots.CurrentCount);
    }

    [Fact]
    public async Task Reserve_RejectsOverloadWithoutQueuingAndUnusedSlotIsReleasedExactlyOnce()
    {
        using var slots = new SemaphoreSlim(1, 1);
        var first = GitCustodyProcessInput.Reserve(slots);
        Assert.Throws<GitWorktreeCustodyUnavailableException>(() => GitCustodyProcessInput.Reserve(slots));
        first.ReleaseUnused();
        first.ReleaseUnused();
        Assert.Equal(1, slots.CurrentCount);
        Assert.Throws<InvalidOperationException>(() => first.Attach(new ProbeWriter()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.CloseAsync(false, CancellationToken.None));
    }

    [Fact]
    public async Task AttachedInputCannotReleaseItsSlotWithoutClosing()
    {
        using var slots = new SemaphoreSlim(1, 1);
        var owner = GitCustodyProcessInput.Reserve(slots);
        owner.Attach(new ProbeWriter());
        Assert.Throws<InvalidOperationException>(() => owner.ReleaseUnused());
        Assert.Throws<InvalidOperationException>(() => owner.Attach(new ProbeWriter()));
        Assert.Equal(0, slots.CurrentCount);
        await owner.CloseAsync(false, CancellationToken.None).WaitAsync(TestDeadline);
        Assert.Equal(1, slots.CurrentCount);
    }

    [Fact]
    public async Task ConcurrentCloseCallersShareOneWorkerAndOneClose()
    {
        using var slots = new SemaphoreSlim(1, 1);
        var writer = new ProbeWriter();
        var owner = GitCustodyProcessInput.Reserve(slots);
        owner.Attach(writer);
        var calls = new Task[32];
        Parallel.For(0, calls.Length, index => calls[index] = owner.CloseAsync(true, CancellationToken.None));
        await Task.WhenAll(calls).WaitAsync(TestDeadline);
        Assert.All(calls, call => Assert.Same(calls[0], call));
        Assert.Equal(1, writer.CloseCount);
        Assert.Equal(1, slots.CurrentCount);
    }

    [Fact]
    public async Task Close_DispatchFailureRetainsCapacityAndNeverClosesOnCaller()
    {
        using var slots = new SemaphoreSlim(1, 1);
        var injected = new InvalidOperationException("cleanup worker dispatch failed");
        var scheduler = new RejectingScheduler(injected);
        var writer = new ProbeWriter();
        var owner = GitCustodyProcessInput.Reserve(slots, scheduler);
        owner.Attach(writer);

        var close = owner.CloseAsync(true, CancellationToken.None);
        var failure = await Assert.ThrowsAsync<TaskSchedulerException>(() => close.WaitAsync(TestDeadline));
        Assert.Same(injected, failure.InnerException);
        Assert.Empty(writer.Calls);
        Assert.Equal(0, slots.CurrentCount);
        Assert.Throws<GitWorktreeCustodyUnavailableException>(() => GitCustodyProcessInput.Reserve(slots));
        Assert.Throws<InvalidOperationException>(() => owner.ReleaseUnused());
        Assert.Same(close, owner.CloseAsync(false, CancellationToken.None));
        Assert.Same(failure, await Assert.ThrowsAsync<TaskSchedulerException>(() => close));
        Assert.Equal(1, scheduler.DispatchAttempts);
    }

    private sealed class RejectingScheduler(Exception failure) : TaskScheduler
    {
        internal int DispatchAttempts { get; private set; }
        protected override IEnumerable<Task>? GetScheduledTasks() => [];
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override void QueueTask(Task task)
        {
            DispatchAttempts++;
            throw failure;
        }
    }

    private sealed class ProbeWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        internal List<string> Calls { get; } = [];
        internal Action<string> BeforePhase { get; init; } = _ => { };
        internal int CloseCount { get; private set; }
        public override void WriteLine(string? value)
        {
            Calls.Add("write:" + value);
            BeforePhase("write");
        }
        public override void Flush()
        {
            Calls.Add("flush");
            BeforePhase("flush");
        }
        public override void Close()
        {
            CloseCount++;
            Calls.Add("close");
            BeforePhase("close");
        }
    }
}
