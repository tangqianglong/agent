using System.Diagnostics;
using CodingAgent.Api.Observability;

namespace CodingAgent.IntegrationTests;

public sealed class DiagnosticsStartupServiceTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task SuccessfulStartup_IsMemoizedAcrossLifecycleCalls()
    {
        var calls = 0;
        var operation = new AgentDiagnosticsInitialization(() => Interlocked.Increment(ref calls));
        var service = new AgentDiagnosticsStartupService(operation, TimeProvider.System);
        var first = service.StartingAsync(CancellationToken.None);
        Assert.Same(first, service.StartAsync(CancellationToken.None));
        Assert.Same(first, service.StartedAsync(CancellationToken.None));
        await first.WaitAsync(Deadline);
        Assert.True(await operation.Completion);
        Assert.Equal(1, calls);
        Assert.Equal(1, operation.Attempts);
        Assert.Equal(0, operation.Retained);
        Assert.True(operation.TryJoinWorker(Deadline));
    }

    [Fact]
    public async Task Failure_DoesNotRetainObserverPayloadOrRetry()
    {
        var operation = new AgentDiagnosticsInitialization(() => throw new InvalidOperationException("private secret"));
        var firstHost = new AgentDiagnosticsStartupService(operation, TimeProvider.System);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => firstHost.StartingAsync(CancellationToken.None));
        Assert.Equal(AgentDiagnosticsStartupService.FailureMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("secret", error.ToString());
        var secondHost = new AgentDiagnosticsStartupService(operation, TimeProvider.System);
        await Assert.ThrowsAsync<InvalidOperationException>(() => secondHost.StartingAsync(CancellationToken.None));
        Assert.False(await operation.Completion);
        Assert.Equal(1, operation.Attempts);
        Assert.Equal(0, operation.Retained);
        Assert.True(operation.TryJoinWorker(Deadline));
    }

    [Fact]
    public async Task PreCancelledStartup_NeverLaunchesCallbackOrRestarts()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var operation = new AgentDiagnosticsInitialization(() => throw new Exception());
        var service = new AgentDiagnosticsStartupService(operation, TimeProvider.System);
        var original = service.StartingAsync(cancellation.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original);
        Assert.Same(original, service.StartingAsync(CancellationToken.None));
        Assert.Equal(0, operation.Attempts);
        Assert.Equal(0, operation.Retained);
        Assert.False(operation.Completion.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortedWait_RetainsCallbackAndPreservesOriginalFailure(bool timeout)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var operation = new AgentDiagnosticsInitialization(() => { entered.Set(); release.Wait(); });
        var service = new AgentDiagnosticsStartupService(operation, TimeProvider.System);
        try
        {
            var original = service.StartingAsync(cancellation.Token);
            Assert.True(entered.Wait(Deadline));
            if (!timeout) cancellation.Cancel();
            await RequireAbortAsync(original, timeout);
            await service.StoppingAsync(CancellationToken.None);
            await service.StopAsync(CancellationToken.None);
            await service.StoppedAsync(CancellationToken.None);
            Assert.Equal(1, operation.Retained);
            Assert.False(operation.Completion.IsCompleted);
            Assert.Same(original, service.StartingAsync(CancellationToken.None));
            release.Set();
            Assert.True(await operation.Completion.WaitAsync(Deadline));
            Assert.Equal(0, operation.Retained);
            await RequireAbortAsync(service.StartAsync(CancellationToken.None), timeout);
            Assert.Equal(1, operation.Attempts);
        }
        finally
        {
            release.Set();
            await operation.Completion.WaitAsync(Deadline);
            Assert.True(operation.TryJoinWorker(Deadline));
        }
    }

    [Fact]
    public async Task ConcurrentCallersAndHosts_ShareExactlyOneRetainedOperation()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var operation = new AgentDiagnosticsInitialization(() => { Interlocked.Increment(ref calls); entered.Set(); release.Wait(); });
        var services = Enumerable.Range(0, 32).Select(_ => new AgentDiagnosticsStartupService(operation, TimeProvider.System)).ToArray();
        try
        {
            var starts = services.Select(service => service.StartingAsync(CancellationToken.None)).ToArray();
            Assert.True(entered.Wait(Deadline));
            Assert.Equal(1, calls);
            Assert.Equal(1, operation.Attempts);
            Assert.Equal(1, operation.Retained);
            Assert.All(starts, start => Assert.False(start.IsCompleted));
            release.Set();
            await Task.WhenAll(starts).WaitAsync(Deadline);
            Assert.Equal(1, calls);
            Assert.Equal(0, operation.Retained);
        }
        finally
        {
            release.Set();
            await operation.Completion.WaitAsync(Deadline);
            Assert.True(operation.TryJoinWorker(Deadline));
        }
    }

    [Fact]
    public async Task DedicatedWorker_DoesNotCaptureAmbientExecutionContext()
    {
        var ambient = new AsyncLocal<string?> { Value = "private secret" };
        using var activity = new Activity("startup caller").Start();
        var workerContextWasEmpty = false;
        var operation = new AgentDiagnosticsInitialization(() => workerContextWasEmpty = ambient.Value is null && Activity.Current is null && !Thread.CurrentThread.IsThreadPoolThread);
        await new AgentDiagnosticsStartupService(operation, TimeProvider.System).StartingAsync(CancellationToken.None).WaitAsync(Deadline);
        Assert.True(workerContextWasEmpty);
        Assert.Equal("private secret", ambient.Value);
        Assert.Same(activity, Activity.Current);
        Assert.True(operation.TryJoinWorker(Deadline));
    }

    private static async Task RequireAbortAsync(Task task, bool timeout)
    {
        if (timeout)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => task.WaitAsync(Deadline));
            Assert.Equal(AgentDiagnosticsStartupService.TimeoutMessage, error.Message);
            Assert.Null(error.InnerException);
        }
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Deadline));
    }
}
