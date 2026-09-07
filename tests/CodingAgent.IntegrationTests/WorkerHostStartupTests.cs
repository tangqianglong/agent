using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

[Collection(WorkerMetricsCollection.Name)]
public sealed class WorkerHostStartupTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task RealHost_DoesNotClaimBeforeApplicationStarted(bool concurrent, bool durable)
    {
        using var fixture = new HostFixture(concurrent, durable);
        var start = fixture.Host.StartAsync();
        try
        {
            await fixture.Checkpoint.Entered.Task.WaitAsync(Deadline);
            await fixture.Store.Loaded.Task.WaitAsync(Deadline);
            Assert.False(fixture.Lifetime.ApplicationStarted.IsCancellationRequested);
            await AssertNoWorkerActivityAsync(fixture);
            fixture.Checkpoint.Release.TrySetResult();
            await start.WaitAsync(Deadline);
            Assert.True(fixture.Lifetime.ApplicationStarted.IsCancellationRequested);
            await fixture.Gate.FirstCheck.Task.WaitAsync(Deadline);
            if (durable)
                await Task.WhenAll(fixture.Store.FirstRun.Task, fixture.Store.FirstDecision.Task).WaitAsync(Deadline);
            Assert.False(fixture.Manager.ExecuteTask!.IsCompleted);
        }
        finally
        {
            fixture.Checkpoint.Release.TrySetResult();
            await start.WaitAsync(Deadline);
            await fixture.Host.StopAsync().WaitAsync(Deadline);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RealHost_LaterStartupFailureNeverOpensWorkerAdmission(bool concurrent, bool failInStarted)
    {
        using var fixture = new HostFixture(concurrent, true, failInStarted, fail: true);
        var start = fixture.Host.StartAsync();
        try
        {
            await fixture.Checkpoint.Entered.Task.WaitAsync(Deadline);
            await fixture.Store.Loaded.Task.WaitAsync(Deadline);
            await AssertNoWorkerActivityAsync(fixture);
            fixture.Checkpoint.Release.TrySetResult();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => start.WaitAsync(Deadline));
            Assert.Equal("later-hosted-service-startup-rejected", error.Message);
            Assert.False(fixture.Lifetime.ApplicationStarted.IsCancellationRequested);
            Assert.Equal(0, fixture.Store.RunClaims);
            Assert.Equal(0, fixture.Store.DecisionClaims);
        }
        finally
        {
            fixture.Checkpoint.Release.TrySetResult();
            try { await start.WaitAsync(Deadline); } catch (InvalidOperationException) { }
            await fixture.Host.StopAsync().WaitAsync(Deadline);
        }
        await fixture.Manager.ExecuteTask!.WaitAsync(Deadline);
        Assert.Equal(0, fixture.Gate.Checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealHost_CancelledStartupSettlesWorkerWithoutClaims(bool concurrent)
    {
        using var fixture = new HostFixture(concurrent, true);
        using var cancellation = new CancellationTokenSource();
        var start = fixture.Host.StartAsync(cancellation.Token);
        await fixture.Checkpoint.Entered.Task.WaitAsync(Deadline);
        await fixture.Store.Loaded.Task.WaitAsync(Deadline);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(Deadline));
        await fixture.Host.StopAsync().WaitAsync(Deadline);
        var execution = fixture.Manager.ExecuteTask!;
        try { await execution.WaitAsync(Deadline); }
        catch (OperationCanceledException) when (execution.IsCanceled) { }
        Assert.True(execution.IsCompleted);
        Assert.False(execution.IsFaulted);
        Assert.False(fixture.Lifetime.ApplicationStarted.IsCancellationRequested);
        Assert.Equal(0, fixture.Gate.Checks);
        Assert.Equal(0, fixture.Store.RunClaims);
        Assert.Equal(0, fixture.Store.DecisionClaims);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectManager_StopBeforeStartedRejectsLateStartedSignal(bool useApplicationStopping)
    {
        using var lifetime = new ManualLifetime();
        using var fixture = new HostFixture(false, true, manualLifetime: lifetime);
        await fixture.Manager.StartAsync(CancellationToken.None).WaitAsync(Deadline);
        await AssertNoWorkerActivityAsync(fixture);
        if (useApplicationStopping)
            lifetime.StopApplication();
        else
            await fixture.Manager.StopAsync(CancellationToken.None).WaitAsync(Deadline);
        await fixture.Manager.ExecuteTask!.WaitAsync(Deadline);
        lifetime.StartApplication();
        await Task.Delay(100);
        Assert.Equal(0, fixture.Gate.Checks);
        Assert.Equal(0, fixture.Store.RunClaims);
        Assert.Equal(0, fixture.Store.DecisionClaims);
        await fixture.Manager.StopAsync(CancellationToken.None).WaitAsync(Deadline);
    }

    [Fact]
    public async Task DirectManager_AlreadyStartedLifetimeStillUsesRuntimeAdmissionGate()
    {
        using var lifetime = new ManualLifetime();
        lifetime.StartApplication();
        using var fixture = new HostFixture(false, true, manualLifetime: lifetime);
        fixture.Gate.Allow = false;
        await fixture.Manager.StartAsync(CancellationToken.None);
        try
        {
            await fixture.Gate.FirstCheck.Task.WaitAsync(Deadline);
            Assert.Equal(0, fixture.Store.RunClaims);
            Assert.Equal(0, fixture.Store.DecisionClaims);
            fixture.Gate.Allow = true;
            await Task.WhenAll(fixture.Store.FirstRun.Task, fixture.Store.FirstDecision.Task).WaitAsync(Deadline);
        }
        finally { await fixture.Manager.StopAsync(CancellationToken.None).WaitAsync(Deadline); }
    }

    [Fact]
    public async Task DirectManager_AlreadyStoppingLifetimeCannotBeOpenedByStartedSignal()
    {
        using var lifetime = new ManualLifetime();
        lifetime.StopApplication();
        lifetime.StartApplication();
        using var fixture = new HostFixture(false, true, manualLifetime: lifetime);
        await fixture.Manager.StartAsync(CancellationToken.None);
        await fixture.Manager.ExecuteTask!.WaitAsync(Deadline);
        Assert.Equal(0, fixture.Gate.Checks);
        await fixture.Manager.StopAsync(CancellationToken.None).WaitAsync(Deadline);
    }

    [Fact]
    public async Task DirectManager_DisposeReleasesPendingStartupWait()
    {
        using var lifetime = new ManualLifetime();
        using var fixture = new HostFixture(false, true, manualLifetime: lifetime);
        await fixture.Manager.StartAsync(CancellationToken.None);
        await AssertNoWorkerActivityAsync(fixture);
        fixture.Manager.Dispose();
        await fixture.Manager.ExecuteTask!.WaitAsync(Deadline);
        lifetime.StartApplication();
        Assert.Equal(0, fixture.Gate.Checks);
    }

    private static async Task AssertNoWorkerActivityAsync(HostFixture fixture)
    {
        // A bounded observation window in a real Host. The red baseline crosses the real runtime
        // gate and both durable claim methods during this window; no private-field simulation.
        using var timeout = new CancellationTokenSource(Deadline);
        while (fixture.Manager.ExecuteTask is null)
            await Task.Delay(1, timeout.Token);
        await Task.WhenAny(fixture.Gate.FirstCheck.Task, Task.Delay(200));
        if (fixture.Gate.Checks != 0 && fixture.Store.SupportsDistributedLeases)
            await Task.WhenAll(fixture.Store.FirstRun.Task, fixture.Store.FirstDecision.Task).WaitAsync(Deadline);
        Assert.Equal(0, fixture.Store.RunClaims);
        Assert.Equal(0, fixture.Store.DecisionClaims);
        Assert.Equal(0, fixture.Gate.Checks);
        Assert.Equal(0, fixture.Store.RunClaims);
        Assert.Equal(0, fixture.Store.DecisionClaims);
    }

    private sealed class HostFixture : IDisposable
    {
        public IHost Host { get; }
        public CountingStore Store { get; }
        public CountingGate Gate { get; } = new();
        public StartupCheckpoint Checkpoint { get; }
        public AgentJobManager Manager => Host.Services.GetRequiredService<AgentJobManager>();
        public IHostApplicationLifetime Lifetime => Host.Services.GetRequiredService<IHostApplicationLifetime>();

        public HostFixture(bool concurrent, bool durable, bool failInStarted = false, bool fail = false,
            ManualLifetime? manualLifetime = null)
        {
            Store = new CountingStore(durable);
            Checkpoint = new StartupCheckpoint(failInStarted, fail);
            Host = new HostBuilder().ConfigureLogging(logging => logging.ClearProviders())
                .ConfigureServices(services =>
                {
                    services.Configure<HostOptions>(options => options.ServicesStartConcurrently = concurrent);
                    services.AddSingleton<IAgentJobStore>(Store);
                    services.AddSingleton<IWorkerExecutionAdmissionGate>(Gate);
                    services.AddSingleton(TestAdmissionGates.OpenSubmission);
                    services.AddSingleton(new AgentHostOptions { Role = durable ? AgentHostRole.Worker : AgentHostRole.Combined });
                    services.AddSingleton(new AgentJobOptions
                    {
                        MaxConcurrentJobs = 2,
                        MaxQueueDepth = 10,
                        MaxEventsPerJob = 100,
                        DurablePollIntervalMilliseconds = 20,
                        ShutdownDrainSeconds = 0,
                        WorkerAdmissionRetryJitterRatio = 0
                    });
                    // Same singleton/lifecycle composition used by Program.cs; the real Host lifetime
                    // must be injected rather than supplied manually by the production factory.
                    if (manualLifetime is null)
                        services.AddSingleton<AgentJobManager>();
                    else
                        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<AgentJobManager>(sp, manualLifetime));
                    services.AddHostedService(sp => sp.GetRequiredService<AgentJobManager>());
                    services.AddHostedService(_ => Checkpoint);
                }).Build();
        }

        public void Dispose() => Host.Dispose();
    }

    private sealed class StartupCheckpoint(bool failInStarted, bool fail) : IHostedLifecycleService
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task StartingAsync(CancellationToken token) => Task.CompletedTask;
        public Task StartAsync(CancellationToken token) => failInStarted ? Task.CompletedTask : WaitAsync(token);
        public Task StartedAsync(CancellationToken token) => failInStarted ? WaitAsync(token) : Task.CompletedTask;
        private async Task WaitAsync(CancellationToken token)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            if (fail) throw new InvalidOperationException("later-hosted-service-startup-rejected");
        }
        public Task StoppingAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken token) => Task.CompletedTask;
    }

    private sealed class CountingGate : IWorkerExecutionAdmissionGate
    {
        private int _checks;
        public int Checks => Volatile.Read(ref _checks);
        public volatile bool Allow = true;
        public TaskCompletionSource FirstCheck { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<WorkerExecutionAdmissionDecision> CheckAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _checks);
            FirstCheck.TrySetResult();
            return Task.FromResult(Allow ? WorkerExecutionAdmissionDecision.Accepted("test-open")
                : WorkerExecutionAdmissionDecision.Denied("test-closed", TimeSpan.FromMilliseconds(20)));
        }
    }

    private sealed class CountingStore(bool durable) : IAgentJobStore
    {
        private int _runClaims;
        private int _decisionClaims;
        public int RunClaims => Volatile.Read(ref _runClaims);
        public int DecisionClaims => Volatile.Read(ref _decisionClaims);
        public bool SupportsDistributedLeases => durable;
        public TaskCompletionSource Loaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstRun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstDecision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task InitializeAsync(CancellationToken token) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken token)
        {
            Loaded.TrySetResult();
            return Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);
        }
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken token) => Task.CompletedTask;
        public Task<AgentJobLease?> TryClaimNextAsync(string owner, TimeSpan duration, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _runClaims);
            FirstRun.TrySetResult();
            return Task.FromResult<AgentJobLease?>(null);
        }
        public Task<AgentJobLease?> TryClaimNextDecisionAsync(string owner, TimeSpan duration, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _decisionClaims);
            FirstDecision.TrySetResult();
            return Task.FromResult<AgentJobLease?>(null);
        }
    }

    private sealed class ManualLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StartApplication() => _started.Cancel();
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() { _started.Dispose(); _stopping.Dispose(); }
    }
}
