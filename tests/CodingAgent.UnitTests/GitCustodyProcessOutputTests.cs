using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitCustodyProcessOutputTests
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromMilliseconds(30);

    [Fact]
    public async Task Diagnostic_ReturnsCompletedText()
    {
        Assert.Equal("git diagnostic", await GitCustodyProcessOutput.ReadDiagnosticAsync(
            Task.FromResult("git diagnostic"), CancellationToken.None));
    }

    [Fact]
    public async Task Diagnostic_PreservesReadFailure()
    {
        var failure = new IOException("diagnostic read failed");
        var actual = await Assert.ThrowsAsync<IOException>(() => GitCustodyProcessOutput.ReadDiagnosticAsync(
            Task.FromException<string>(failure), CancellationToken.None));
        Assert.Same(failure, actual);
    }

    [Fact]
    public async Task Diagnostic_PreCancelledDeadlineDoesNotReturnEvenCompletedText()
    {
        using var deadline = new CancellationTokenSource();
        deadline.Cancel();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GitCustodyProcessOutput.ReadDiagnosticAsync(Task.FromResult("stale"), deadline.Token));
        Assert.Equal(deadline.Token, failure.CancellationToken);
    }

    [Fact]
    public async Task Diagnostic_CancellationBoundsWaitWithoutPretendingReaderWasStopped()
    {
        var reader = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource();
        var read = GitCustodyProcessOutput.ReadDiagnosticAsync(reader.Task, deadline.Token);
        Assert.False(read.IsCompleted);
        deadline.Cancel();
        try
        {
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TestDeadline));
            Assert.Equal(deadline.Token, failure.CancellationToken);
            Assert.False(reader.Task.IsCompleted);
        }
        finally
        {
            reader.TrySetResult("reader eventually closed");
        }
    }

    [Fact]
    public async Task Diagnostic_ReaderCancellationIsNotReportedAsText()
    {
        using var readerCancellation = new CancellationTokenSource();
        readerCancellation.Cancel();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GitCustodyProcessOutput.ReadDiagnosticAsync(
                Task.FromCanceled<string>(readerCancellation.Token), CancellationToken.None));
        Assert.Equal(readerCancellation.Token, failure.CancellationToken);
    }

    [Fact]
    public async Task Drain_RequiresBothOutputReadersToComplete()
    {
        var stdout = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderr = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain = GitCustodyProcessOutput.DrainAsync(Task.WhenAll(stdout.Task, stderr.Task), TestDeadline);
        stdout.SetResult("out");
        Assert.False(drain.IsCompleted);
        stderr.SetResult("err");
        await drain.WaitAsync(TestDeadline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Drain_ReadFaultFailsClosed(bool faultStdout)
    {
        var failure = new IOException("injected reader failure");
        var failed = Task.FromException<string>(failure);
        var successful = Task.FromResult("");
        var output = faultStdout ? Task.WhenAll(failed, successful) : Task.WhenAll(successful, failed);
        var actual = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
            GitCustodyProcessOutput.DrainAsync(output, TestDeadline));
        Assert.Contains(failure, Flatten(actual.InnerException!));
    }

    [Fact]
    public async Task Drain_PreservesBothReaderFaults()
    {
        var stdout = new IOException("stdout failed");
        var stderr = new InvalidOperationException("stderr failed");
        var output = Task.WhenAll(Task.FromException<string>(stdout), Task.FromException<string>(stderr));
        var actual = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
            GitCustodyProcessOutput.DrainAsync(output, TestDeadline));
        var failures = Flatten(actual.InnerException!);
        Assert.Contains(stdout, failures);
        Assert.Contains(stderr, failures);
    }

    [Fact]
    public async Task Drain_CancelledReaderFailsClosed()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var actual = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
            GitCustodyProcessOutput.DrainAsync(Task.FromCanceled<string>(canceled.Token), TestDeadline));
        Assert.IsAssignableFrom<OperationCanceledException>(actual.InnerException);
    }

    [Fact]
    public async Task Drain_NeverEndingReaderFailsAtDeadline()
    {
        var reader = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var actual = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
                GitCustodyProcessOutput.DrainAsync(reader.Task, DrainTimeout).WaitAsync(TestDeadline));
            Assert.IsType<TimeoutException>(actual.InnerException);
            Assert.False(reader.Task.IsCompleted);
        }
        finally
        {
            reader.TrySetResult("");
        }
    }

    [Fact]
    public async Task Drain_SuccessfulOutputCannotHideStopFailure()
    {
        var stop = new IOException("stop failed");
        var actual = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
            GitCustodyProcessOutput.DrainAsync(Task.CompletedTask, TestDeadline, stop));
        Assert.Same(stop, actual.InnerException);
    }

    [Fact]
    public async Task Drain_PreservesStopAndAllReaderFailures()
    {
        var stop = new OperationCanceledException("graceful stop deadline");
        var stdout = new IOException("stdout failed");
        var stderr = new IOException("stderr failed");
        var output = Task.WhenAll(Task.FromException<string>(stdout), Task.FromException<string>(stderr));
        var actual = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
            GitCustodyProcessOutput.DrainAsync(output, TestDeadline, stop));
        var failures = Flatten(actual.InnerException!);
        Assert.Equal(3, failures.Count);
        Assert.Contains(stop, failures);
        Assert.Contains(stdout, failures);
        Assert.Contains(stderr, failures);
    }

    [Fact]
    public async Task Drain_PreservesStopFailureAndDrainTimeout()
    {
        var stop = new IOException("stop failed");
        var reader = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var actual = await Assert.ThrowsAsync<GitWorktreeCustodyLostException>(() =>
                GitCustodyProcessOutput.DrainAsync(reader.Task, DrainTimeout, stop).WaitAsync(TestDeadline));
            var failures = Flatten(actual.InnerException!);
            Assert.Contains(stop, failures);
            Assert.Single(failures.OfType<TimeoutException>());
        }
        finally
        {
            reader.TrySetResult("");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Drain_RejectsUnboundedOrNonPositiveDeadline(int milliseconds)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            GitCustodyProcessOutput.DrainAsync(Task.CompletedTask, TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Fact]
    public void ReaderHealth_DoesNotWaitForPendingOrTreatSuccessfulEofAsFailure()
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Null(GitCustodyProcessOutput.GetReaderFailure(null));
        Assert.Null(GitCustodyProcessOutput.GetReaderFailure(Task.CompletedTask));
        Assert.Null(GitCustodyProcessOutput.GetReaderFailure(pending.Task));
        Assert.False(pending.Task.IsCompleted);
        pending.SetResult();
    }

    [Fact]
    public void ReaderHealth_PreservesEveryFaultInsteadOfUnwrappingOnlyOne()
    {
        var first = new IOException("first reader fault");
        var second = new IOException("second reader fault");
        var reader = Task.WhenAll(Task.FromException(first), Task.FromException(second));
        var failure = Assert.IsType<AggregateException>(GitCustodyProcessOutput.GetReaderFailure(reader));
        Assert.Equal(new Exception[] { first, second }, failure.Flatten().InnerExceptions);
    }

    [Fact]
    public void ReaderHealth_CancelledTaskIsFailureEvenThoughExceptionPropertyIsNull()
    {
        var reader = Task.FromCanceled(new CancellationToken(true));
        Assert.Null(reader.Exception);
        var failure = Assert.IsType<TaskCanceledException>(GitCustodyProcessOutput.GetReaderFailure(reader));
        Assert.Same(reader, failure.Task);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Observer_SuccessfulReaderDoesNotInvalidateCustody(bool initiallyComplete)
    {
        var reader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (initiallyComplete) reader.SetResult();
        var calls = 0;
        var observation = GitCustodyProcessOutput.ObserveFailureAsync(reader.Task, _ => calls++);
        reader.TrySetResult();
        await observation.WaitAsync(TestDeadline);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Observer_FaultNotifiesWithoutWaitingForAnotherReader()
    {
        var stdout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderr = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var injected = new IOException("reader lost while sibling still active");
        var notified = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = GitCustodyProcessOutput.ObserveFailureAsync(stdout.Task, failure => notified.TrySetResult(failure));
        var second = GitCustodyProcessOutput.ObserveFailureAsync(stderr.Task, failure => notified.TrySetResult(failure));
        try
        {
            stdout.SetException(injected);
            var failure = await notified.Task.WaitAsync(TestDeadline);
            Assert.Contains(injected, Flatten(failure));
            await first.WaitAsync(TestDeadline);
            Assert.False(stderr.Task.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            stderr.TrySetResult();
            await second.WaitAsync(TestDeadline);
        }
    }

    [Fact]
    public async Task Observer_CancellationPreservesItsTokenAndIsNotSilentSuccess()
    {
        using var cancellation = new CancellationTokenSource();
        var reader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? observed = null;
        var observation = GitCustodyProcessOutput.ObserveFailureAsync(reader.Task, failure => observed = failure);
        cancellation.Cancel();
        reader.SetCanceled(cancellation.Token);
        await observation.WaitAsync(TestDeadline);
        var actual = Assert.IsAssignableFrom<OperationCanceledException>(observed);
        Assert.Equal(cancellation.Token, actual.CancellationToken);
    }

    [Fact]
    public async Task Observer_RetainsAllFaultsFromAnAlreadyFaultedReader()
    {
        var first = new IOException("first");
        var second = new IOException("second");
        var reader = Task.WhenAll(Task.FromException(first), Task.FromException(second));
        Exception? observed = null;
        await GitCustodyProcessOutput.ObserveFailureAsync(reader, failure => observed = failure).WaitAsync(TestDeadline);
        Assert.Equal(new Exception[] { first, second }, Flatten(observed!));
    }

    [Fact]
    public async Task Observer_CallbackFailureRemainsObservableByCleanup()
    {
        var readerFailure = new IOException("reader");
        var callbackFailure = new InvalidOperationException("observer callback");
        var observation = GitCustodyProcessOutput.ObserveFailureAsync(Task.FromException(readerFailure), failure =>
        {
            Assert.Contains(readerFailure, Flatten(failure));
            throw callbackFailure;
        });
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => observation.WaitAsync(TestDeadline));
        Assert.Same(callbackFailure, actual);
    }

    private static IReadOnlyCollection<Exception> Flatten(Exception failure) =>
        failure is AggregateException aggregate ? aggregate.Flatten().InnerExceptions : [failure];
}
