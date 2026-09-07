using CodingAgent.Api.Observability;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class ProcessMetricsLifecycleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task DisposedBeforeStartup_NeverAllocatesOrDispatches()
    {
        var metrics = new AgentProcessMetrics();
        var operation = ProcessMetricsStartupProbe.Initialization(metrics);
        Assert.Null(ProcessMetricsStartupProbe.ProcessResource(metrics));
        Assert.Equal(0, operation.Attempts);
        metrics.Dispose();
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(metrics);
        var original = lifecycle.StartingAsync(CancellationToken.None);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => original);
        Assert.Same(original, lifecycle.StartAsync(CancellationToken.None));
        Assert.Equal(0, operation.Attempts);
        Assert.Equal(0, operation.Retained);
        Assert.False(operation.Completion.IsCompleted);
    }

    [Fact]
    public async Task PreCancelledStartup_NeverAllocatesOrRedispatches()
    {
        using var metrics = new AgentProcessMetrics();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(metrics);
        var original = lifecycle.StartingAsync(cancellation.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original);
        Assert.Same(original, lifecycle.StartedAsync(CancellationToken.None));
        Assert.Null(ProcessMetricsStartupProbe.ProcessResource(metrics));
        Assert.Equal(0, ProcessMetricsStartupProbe.Initialization(metrics).Attempts);
    }

    [Fact]
    public async Task SuccessfulStartup_IsMemoizedAndDisposeClosesNativeHandle()
    {
        using var metrics = new AgentProcessMetrics();
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(metrics);
        var original = lifecycle.StartingAsync(CancellationToken.None);
        Assert.Same(original, lifecycle.StartAsync(CancellationToken.None));
        Assert.Same(original, lifecycle.StartedAsync(CancellationToken.None));
        await original.WaitAsync(Deadline);
        var operation = ProcessMetricsStartupProbe.Initialization(metrics);
        Assert.True(operation.TryJoinWorker(Deadline));
        var handle = ProcessMetricsStartupProbe.ProcessResource(metrics)!.SafeHandle;
        Assert.False(handle.IsClosed);
        metrics.Dispose();
        metrics.Dispose();
        Assert.True(handle.IsClosed);
        Assert.Null(ProcessMetricsStartupProbe.ProcessResource(metrics));
        Assert.Equal(1, operation.Attempts);
        Assert.Equal(0, operation.Retained);
    }

    [Fact]
    public async Task ConcurrentStartupCallers_ObserveTheSameSingleAttempt()
    {
        using var metrics = new AgentProcessMetrics();
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(metrics);
        var starts = Enumerable.Range(0, 32).Select(_ => Task.Run(() => lifecycle.StartingAsync(CancellationToken.None))).ToArray();
        await Task.WhenAll(starts).WaitAsync(Deadline);
        var operation = ProcessMetricsStartupProbe.Initialization(metrics);
        Assert.True(operation.TryJoinWorker(Deadline));
        Assert.Equal(1, operation.Attempts);
        Assert.Equal(0, operation.Retained);
    }

    [Fact]
    public async Task HostedStop_DoesNotClaimOrPerformProviderDisposal()
    {
        using var metrics = new AgentProcessMetrics();
        var lifecycle = Assert.IsAssignableFrom<IHostedLifecycleService>(metrics);
        await lifecycle.StartingAsync(CancellationToken.None).WaitAsync(Deadline);
        var handle = ProcessMetricsStartupProbe.ProcessResource(metrics)!.SafeHandle;
        await lifecycle.StoppingAsync(CancellationToken.None);
        await lifecycle.StopAsync(CancellationToken.None);
        await lifecycle.StoppedAsync(CancellationToken.None);
        Assert.False(handle.IsClosed);
        metrics.Dispose();
        Assert.True(handle.IsClosed);
        Assert.True(ProcessMetricsStartupProbe.Initialization(metrics).TryJoinWorker(Deadline));
    }
}
