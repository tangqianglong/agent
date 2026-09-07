using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class ReaperHostStartupTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    public enum ReaperKind { Approval, Retention, Workspace }

    public static IEnumerable<object[]> HostCases =>
        from kind in Enum.GetValues<ReaperKind>()
        from concurrent in new[] { false, true }
        from inStarted in new[] { false, true }
        select new object[] { kind, concurrent, inStarted };

    public static IEnumerable<object[]> CancellationCases =>
        from kind in Enum.GetValues<ReaperKind>()
        from concurrent in new[] { false, true }
        select new object[] { kind, concurrent };

    public static IEnumerable<object[]> StopCases =>
        from kind in Enum.GetValues<ReaperKind>()
        from operation in new[] { "StopAsync", "ApplicationStopping", "Dispose" }
        select new object[] { kind, operation };

    [Theory]
    [MemberData(nameof(HostCases))]
    public async Task RealHost_DoesNotReapBeforeStartup(ReaperKind kind, bool concurrent, bool inStarted)
    {
        using var fixture = new HostFixture(kind, concurrent, inStarted);
        var start = fixture.Host.StartAsync();
        try
        {
            await fixture.Checkpoint.Entered.Task.WaitAsync(Deadline);
            await AssertNoActivityAsync(fixture);
            Assert.False(fixture.Lifetime.ApplicationStarted.IsCancellationRequested);
            fixture.Checkpoint.Release.TrySetResult();
            await start.WaitAsync(Deadline);
            await fixture.Store.FirstSweep.Task.WaitAsync(Deadline);
            Assert.True(fixture.Lifetime.ApplicationStarted.IsCancellationRequested);
            Assert.Equal(1, fixture.Store.Sweeps);
            Assert.Equal(kind == ReaperKind.Retention ? 1 : 0, fixture.Store.Initializations);
        }
        finally
        {
            fixture.Checkpoint.Release.TrySetResult();
            await start.WaitAsync(Deadline);
            await fixture.Host.StopAsync().WaitAsync(Deadline);
        }
        await SettleAsync(fixture.Reaper);
    }

    [Theory]
    [MemberData(nameof(HostCases))]
    public async Task RealHost_LaterStartupFailureNeverReaps(ReaperKind kind, bool concurrent, bool inStarted)
    {
        using var fixture = new HostFixture(kind, concurrent, inStarted, fail: true);
        var start = fixture.Host.StartAsync();
        try
        {
            await fixture.Checkpoint.Entered.Task.WaitAsync(Deadline);
            await AssertNoActivityAsync(fixture);
            fixture.Checkpoint.Release.TrySetResult();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => start.WaitAsync(Deadline));
            Assert.Equal("later-startup-rejected", error.Message);
        }
        finally
        {
            fixture.Checkpoint.Release.TrySetResult();
            try { await start.WaitAsync(Deadline); } catch (InvalidOperationException) { }
            await fixture.Host.StopAsync().WaitAsync(Deadline);
        }
        await SettleAsync(fixture.Reaper);
        Assert.False(fixture.Lifetime.ApplicationStarted.IsCancellationRequested);
        Assert.Equal(0, fixture.Store.Sweeps);
        Assert.Equal(0, fixture.Store.Initializations);
    }

    [Theory]
    [MemberData(nameof(CancellationCases))]
    public async Task RealHost_CancelledStartupNeverReaps(ReaperKind kind, bool concurrent)
    {
        using var fixture = new HostFixture(kind, concurrent, inStarted: true);
        using var cancellation = new CancellationTokenSource();
        var start = fixture.Host.StartAsync(cancellation.Token);
        await fixture.Checkpoint.Entered.Task.WaitAsync(Deadline);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(Deadline));
        await fixture.Host.StopAsync().WaitAsync(Deadline);
        await SettleAsync(fixture.Reaper);
        Assert.False(fixture.Lifetime.ApplicationStarted.IsCancellationRequested);
        Assert.Equal(0, fixture.Store.Sweeps);
        Assert.Equal(0, fixture.Store.Initializations);
    }

    [Theory]
    [MemberData(nameof(StopCases))]
    public async Task DirectReaper_StopBeforeStartupRejectsLateStarted(ReaperKind kind, string operation)
    {
        using var lifetime = new ManualLifetime();
        using var fixture = new HostFixture(kind, manualLifetime: lifetime);
        await fixture.Reaper.StartAsync(CancellationToken.None);
        await AssertNoActivityAsync(fixture);
        switch (operation)
        {
            case "StopAsync": await fixture.Reaper.StopAsync(CancellationToken.None).WaitAsync(Deadline); break;
            case "ApplicationStopping": lifetime.StopApplication(); break;
            case "Dispose": fixture.Reaper.Dispose(); break;
            default: throw new InvalidOperationException(operation);
        }
        await SettleAsync(fixture.Reaper);
        lifetime.StartApplication();
        Assert.Equal(0, fixture.Store.Sweeps);
        Assert.Equal(0, fixture.Store.Initializations);
    }

    [Theory]
    [InlineData(ReaperKind.Approval)]
    [InlineData(ReaperKind.Retention)]
    [InlineData(ReaperKind.Workspace)]
    public async Task DirectReaper_AlreadyStoppingWinsOverStarted(ReaperKind kind)
    {
        using var lifetime = new ManualLifetime();
        lifetime.StopApplication();
        lifetime.StartApplication();
        using var fixture = new HostFixture(kind, manualLifetime: lifetime);
        await fixture.Reaper.StartAsync(CancellationToken.None);
        await SettleAsync(fixture.Reaper);
        Assert.Equal(0, fixture.Store.Sweeps);
        Assert.Equal(0, fixture.Store.Initializations);
    }

    [Theory]
    [InlineData(ReaperKind.Approval)]
    [InlineData(ReaperKind.Retention)]
    [InlineData(ReaperKind.Workspace)]
    public async Task DirectReaper_ApplicationStoppingCancelsActiveSweep(ReaperKind kind)
    {
        using var lifetime = new ManualLifetime();
        lifetime.StartApplication();
        using var fixture = new HostFixture(kind, manualLifetime: lifetime);
        fixture.Store.BlockSweep = true;
        await fixture.Reaper.StartAsync(CancellationToken.None);
        try
        {
            await fixture.Store.FirstSweep.Task.WaitAsync(Deadline);
            lifetime.StopApplication();
            await fixture.Store.SweepCancelled.Task.WaitAsync(Deadline);
            await SettleAsync(fixture.Reaper);
            Assert.Equal(1, fixture.Store.Sweeps);
        }
        finally { await fixture.Reaper.StopAsync(CancellationToken.None).WaitAsync(Deadline); }
    }

    [Theory]
    [InlineData(ReaperKind.Approval)]
    [InlineData(ReaperKind.Retention)]
    public async Task DisabledReaper_DoesNotWaitForStartupOrTouchStore(ReaperKind kind)
    {
        using var fixture = new HostFixture(kind, enabled: false);
        await fixture.Reaper.StartAsync(CancellationToken.None);
        await SettleAsync(fixture.Reaper);
        Assert.False(fixture.Lifetime.ApplicationStarted.IsCancellationRequested);
        Assert.Equal(0, fixture.Store.Sweeps);
        Assert.Equal(0, fixture.Store.Initializations);
    }

    [Theory]
    [InlineData(ReaperKind.Approval)]
    [InlineData(ReaperKind.Retention)]
    [InlineData(ReaperKind.Workspace)]
    public async Task HostlessDirectConstructionKeepsCallerOwnedLifecycle(ReaperKind kind)
    {
        var store = new CountingStore();
        using var services = new ServiceCollection().BuildServiceProvider();
        using BackgroundService reaper = kind switch
        {
            ReaperKind.Approval => new CommandApprovalExpiryReaper(store,
                new AgentCommandApprovalExpiryOptions { Enabled = true, PollIntervalSeconds = 3_600 },
                TimeProvider.System, NullLogger<CommandApprovalExpiryReaper>.Instance),
            ReaperKind.Retention => new RetainedGitReferenceReaper(store, store,
                services.GetRequiredService<IServiceScopeFactory>(),
                new AgentCommitRetentionOptions { Enabled = true, PollIntervalSeconds = 3_600 },
                TimeProvider.System, NullLogger<RetainedGitReferenceReaper>.Instance),
            ReaperKind.Workspace => new DeveloperSessionCleanupReaper(store,
                new DeveloperSessionCleanupOptions { ReaperPollIntervalSeconds = 3_600 },
                NullLogger<DeveloperSessionCleanupReaper>.Instance),
            _ => throw new InvalidOperationException()
        };
        await reaper.StartAsync(CancellationToken.None);
        try { await store.FirstSweep.Task.WaitAsync(Deadline); }
        finally { await reaper.StopAsync(CancellationToken.None).WaitAsync(Deadline); }
        Assert.Equal(1, store.Sweeps);
    }

    private static async Task AssertNoActivityAsync(HostFixture fixture)
    {
        await Task.WhenAny(fixture.Store.FirstSweep.Task, Task.Delay(200));
        Assert.Equal(0, fixture.Store.Sweeps);
        Assert.Equal(0, fixture.Store.Initializations);
    }

    private static async Task SettleAsync(BackgroundService reaper)
    {
        var execution = Assert.IsAssignableFrom<Task>(reaper.ExecuteTask);
        try { await execution.WaitAsync(Deadline); }
        catch (OperationCanceledException) when (execution.IsCanceled) { }
        Assert.True(execution.IsCompleted);
        Assert.False(execution.IsFaulted);
    }

    private sealed class HostFixture : IDisposable
    {
        public IHost Host { get; }
        public CountingStore Store { get; } = new();
        public StartupCheckpoint Checkpoint { get; }
        public IHostApplicationLifetime Lifetime => Host.Services.GetRequiredService<IHostApplicationLifetime>();
        public BackgroundService Reaper => Host.Services.GetServices<IHostedService>().OfType<BackgroundService>().Single();

        public HostFixture(ReaperKind kind, bool concurrent = false, bool inStarted = false, bool fail = false,
            ManualLifetime? manualLifetime = null, bool enabled = true)
        {
            Checkpoint = new StartupCheckpoint(inStarted, fail);
            Host = new HostBuilder().ConfigureLogging(logging => logging.ClearProviders())
                .ConfigureServices(services =>
                {
                    services.Configure<HostOptions>(options => options.ServicesStartConcurrently = concurrent);
                    services.AddSingleton<ICommandApprovalExpiryStore>(Store);
                    services.AddSingleton<IRetainedGitReferenceStore>(Store);
                    services.AddSingleton<IAgentJobStore>(Store);
                    services.AddSingleton<IDeveloperSessionWorkspaceCleanup>(Store);
                    services.AddSingleton(TimeProvider.System);
                    services.AddSingleton(new AgentCommandApprovalExpiryOptions { Enabled = enabled, PollIntervalSeconds = 3_600 });
                    services.AddSingleton(new AgentCommitRetentionOptions { Enabled = enabled, PollIntervalSeconds = 3_600 });
                    services.AddSingleton(new DeveloperSessionCleanupOptions { ReaperPollIntervalSeconds = 3_600 });
                    switch (kind)
                    {
                        case ReaperKind.Approval: AddReaper<CommandApprovalExpiryReaper>(services, manualLifetime); break;
                        case ReaperKind.Retention: AddReaper<RetainedGitReferenceReaper>(services, manualLifetime); break;
                        case ReaperKind.Workspace: AddReaper<DeveloperSessionCleanupReaper>(services, manualLifetime); break;
                        default: throw new InvalidOperationException();
                    }
                    services.AddHostedService(_ => Checkpoint);
                }).Build();
        }

        private static void AddReaper<T>(IServiceCollection services, ManualLifetime? manualLifetime) where T : class, IHostedService
        {
            // Production AddHostedService<T> resolves the real Host lifetime. Manual lifetime
            // is only supplied to directly started reapers; never replace the Host's own lifetime.
            if (manualLifetime is null) services.AddHostedService<T>();
            else services.AddHostedService(sp => ActivatorUtilities.CreateInstance<T>(sp, manualLifetime));
        }
        public void Dispose() => Host.Dispose();
    }

    private sealed class StartupCheckpoint(bool inStarted, bool fail) : IHostedLifecycleService
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task StartingAsync(CancellationToken token) => Task.CompletedTask;
        public Task StartAsync(CancellationToken token) => inStarted ? Task.CompletedTask : WaitAsync(token);
        public Task StartedAsync(CancellationToken token) => inStarted ? WaitAsync(token) : Task.CompletedTask;
        private async Task WaitAsync(CancellationToken token)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            if (fail) throw new InvalidOperationException("later-startup-rejected");
        }
        public Task StoppingAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken token) => Task.CompletedTask;
    }

    private sealed class CountingStore : ICommandApprovalExpiryStore, IRetainedGitReferenceStore,
        IDeveloperSessionWorkspaceCleanup, IAgentJobStore
    {
        private int _sweeps;
        private int _initializations;
        public int Sweeps => Volatile.Read(ref _sweeps);
        public int Initializations => Volatile.Read(ref _initializations);
        public bool BlockSweep { get; set; }
        public TaskCompletionSource FirstSweep { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SweepCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private async Task ObserveAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _sweeps);
            FirstSweep.TrySetResult();
            if (!BlockSweep) return;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                SweepCancelled.TrySetResult();
                throw;
            }
        }
        public async Task<IReadOnlyList<CommandApprovalExpiryCandidate>> ListExpiredAsync(
            CommandApprovalExpiryCursor? after, int pageSize, CancellationToken token)
        {
            await ObserveAsync(token);
            return [];
        }
        public async Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(
            RetainedGitReferenceCursor? after, DateTimeOffset now, int pageSize, CancellationToken token)
        {
            await ObserveAsync(token);
            return [];
        }
        public async Task<DeveloperSessionCleanupSweepResult> ReapAsync(CancellationToken token)
        {
            await ObserveAsync(token);
            return new(0, 0, 0, 0);
        }
        public Task InitializeAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _initializations);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken token) => throw new NotSupportedException();
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken token) => throw new NotSupportedException();
        public Task<CommandApprovalExpiryResult> ExpireAndRequeueAsync(CommandApprovalExpiryCandidate candidate, CancellationToken token) => throw new NotSupportedException();
        public Task CleanupAsync(string workingPath, CancellationToken token) => throw new NotSupportedException();
        public Task<DeveloperSessionCleanupStatus> InspectAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(RetainedGitReferenceDefinition definition, CancellationToken token) => throw new NotSupportedException();
        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(Guid id, long revision, DateTimeOffset now, DateTimeOffset recoveryAt, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> TryScheduleRetryAsync(Guid id, long revision, DateTimeOffset now, DateTimeOffset nextAt, string code, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> TryCompleteAsync(Guid id, long revision, DateTimeOffset now, string code, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> TryMarkManualRecoveryAsync(Guid id, long revision, DateTimeOffset now, string code, CancellationToken token) => throw new NotSupportedException();
        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(DateTimeOffset now, int limit, CancellationToken token) => throw new NotSupportedException();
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
