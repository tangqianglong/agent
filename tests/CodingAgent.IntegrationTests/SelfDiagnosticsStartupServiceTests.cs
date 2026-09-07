using System.Diagnostics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class SelfDiagnosticsStartupServiceTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static AgentOpenTelemetrySelfDiagnostics Create() => new(NullLogger<AgentOpenTelemetrySelfDiagnostics>.Instance,
        Options.Create(new AgentObservabilityOptions()), TimeProvider.System);

    [Fact]
    public async Task ConstructorAndStop_DoNotRunFactory()
    {
        var calls = 0;
        using var service = new AgentSelfDiagnosticsStartupService(() => { calls++; throw new Exception("private secret"); }, TimeProvider.System);
        Assert.Equal(0, calls);
        Assert.Equal(0, service.Attempts);
        Assert.False(service.ListenerOwned);
        await service.StoppingAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);
        await service.StoppedAsync(CancellationToken.None);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task HealthyLifecycle_IsMemoizedAndOwnsListenerUntilDispose()
    {
        AgentOpenTelemetrySelfDiagnostics? listener = null;
        using var service = new AgentSelfDiagnosticsStartupService(() => listener = Create(), TimeProvider.System);
        var first = service.StartingAsync(CancellationToken.None);
        Assert.Same(first, service.StartAsync(CancellationToken.None));
        Assert.Same(first, service.StartedAsync(CancellationToken.None));
        await first.WaitAsync(Limit);
        Assert.True(service.ListenerOwned);
        Assert.True(await service.Completion);
        Assert.Equal(1, service.Attempts);
        Assert.True(service.TryJoinWorker(Limit));
        await service.StopAsync(CancellationToken.None);
        Assert.True(service.ListenerOwned);
        Assert.False(listener!.DispatchCompletion.IsCompleted);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(service.Dispose)));
        Assert.False(service.ListenerOwned);
        await listener.DispatchCompletion.WaitAsync(Limit);
        Assert.Same(first, service.StartingAsync(CancellationToken.None));
        Assert.Equal(1, service.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FactoryFailure_IsSanitizedAndNeverRetried(bool cancellationException)
    {
        using var service = new AgentSelfDiagnosticsStartupService(() => throw (cancellationException
            ? new OperationCanceledException("private secret") : new InvalidOperationException("private secret")), TimeProvider.System);
        var original = service.StartingAsync(CancellationToken.None);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => original);
        Assert.Equal(AgentDiagnosticsStartupService.FailureMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private secret", error.ToString());
        Assert.Same(original, service.StartAsync(CancellationToken.None));
        Assert.False(await service.Completion);
        Assert.Equal(1, service.Attempts);
        Assert.Equal(0, service.Retained);
        Assert.False(service.ListenerOwned);
        Assert.True(service.TryJoinWorker(Limit));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreAbortedStartup_NeverAllocatesOrRetries(bool dispose)
    {
        using var service = new AgentSelfDiagnosticsStartupService(Create, TimeProvider.System);
        using var cancellation = new CancellationTokenSource();
        if (dispose) service.Dispose(); else cancellation.Cancel();
        var original = service.StartingAsync(cancellation.Token);
        if (dispose) await Assert.ThrowsAsync<ObjectDisposedException>(() => original);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original);
        Assert.Same(original, service.StartAsync(CancellationToken.None));
        Assert.Same(original, service.StartedAsync(CancellationToken.None));
        Assert.Equal(0, service.Attempts);
        Assert.Equal(0, service.Retained);
        Assert.False(service.ListenerOwned);
        Assert.False(service.Completion.IsCompleted);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("timeout")]
    [InlineData("dispose")]
    public async Task LateConstruction_CannotPublishAndOwnsCleanupUntilReturn(string mode)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        AgentOpenTelemetrySelfDiagnostics? listener = null;
        using var service = new AgentSelfDiagnosticsStartupService(() => { entered.Set(); release.Wait(); return listener = Create(); }, TimeProvider.System);
        try
        {
            var original = service.StartingAsync(cancellation.Token);
            Assert.True(entered.Wait(Limit));
            Assert.False(service.ListenerOwned);
            Assert.Equal(1, service.Retained);
            if (mode == "cancel") cancellation.Cancel();
            if (mode == "dispose") { service.Dispose(); release.Set(); }
            if (mode == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original);
            else await Assert.ThrowsAsync<InvalidOperationException>(() => original);
            Assert.Same(original, service.StartingAsync(CancellationToken.None));
            if (mode != "dispose")
            {
                Assert.Equal(1, service.Retained);
                Assert.False(service.Completion.IsCompleted);
            }
            release.Set();
            Assert.False(await service.Completion.WaitAsync(Limit));
            Assert.True(service.TryJoinWorker(Limit));
            Assert.NotNull(listener);
            await listener.DispatchCompletion.WaitAsync(Limit);
            Assert.Equal(0, service.Retained);
            Assert.Equal(1, service.Attempts);
            Assert.False(service.ListenerOwned);
        }
        finally { release.Set(); await service.Completion.WaitAsync(Limit); Assert.True(service.TryJoinWorker(Limit)); }
    }

    [Fact]
    public async Task FactoryRunsOnDedicatedWorkerWithoutCallerExecutionContext()
    {
        var ambient = new AsyncLocal<string?> { Value = "private context" };
        using var activity = new Activity("caller").Start();
        bool? leaked = null;
        using var service = new AgentSelfDiagnosticsStartupService(() =>
        {
            leaked = ambient.Value is not null || Activity.Current is not null || Thread.CurrentThread.IsThreadPoolThread;
            return Create();
        }, TimeProvider.System);
        await service.StartAsync(CancellationToken.None).WaitAsync(Limit);
        Assert.False(leaked);
        Assert.True(service.TryJoinWorker(Limit));
    }

    [Fact]
    public async Task FailedOwnerDoesNotPreventIndependentReplacementOwner()
    {
        using var failed = new AgentSelfDiagnosticsStartupService(() => throw new InvalidOperationException(), TimeProvider.System);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failed.StartAsync(CancellationToken.None));
        using var replacement = new AgentSelfDiagnosticsStartupService(Create, TimeProvider.System);
        await replacement.StartAsync(CancellationToken.None).WaitAsync(Limit);
        Assert.True(replacement.ListenerOwned);
        Assert.False(failed.ListenerOwned);
        Assert.Equal(1, failed.Attempts);
        Assert.Equal(1, replacement.Attempts);
        Assert.True(failed.TryJoinWorker(Limit));
        Assert.True(replacement.TryJoinWorker(Limit));
    }
}
