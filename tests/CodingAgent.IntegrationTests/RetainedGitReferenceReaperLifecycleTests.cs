using System.Collections.Concurrent;
using System.Diagnostics;
using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed partial class RetainedGitReferenceReaperProductionTests
{
    [Fact]
    public async Task DisabledHostedService_DoesNotInitializeJobsOrReadRetentionLedger()
    {
        var events = new ConcurrentQueue<string>();
        var jobs = new InitializationGateJobStore(events, initiallyReleased: true);
        var store = new LifecycleStore(events);
        using var services = CreateServices(new MissingGitTool());
        using var reaper = CreateReaper(store, jobs, services, CreateLifecycleOptions(enabled: false));

        await reaper.StartAsync(CancellationToken.None);
        using var stopDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await reaper.StopAsync(stopDeadline.Token);

        Assert.Equal(0, jobs.InitializeCalls);
        Assert.Equal(0, store.ListCalls);
        Assert.Equal(0, store.MutationCalls);
        Assert.Empty(events);
    }

    [Fact]
    public async Task EnabledHostedService_WaitsForJobStoreInitializationBeforeFirstLedgerRead()
    {
        var events = new ConcurrentQueue<string>();
        var jobs = new InitializationGateJobStore(events, initiallyReleased: false);
        var store = new LifecycleStore(events);
        using var services = CreateServices(new MissingGitTool());
        using var reaper = CreateReaper(store, jobs, services, CreateLifecycleOptions(enabled: true));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await reaper.StartAsync(CancellationToken.None);
        await jobs.InitializationStarted.WaitAsync(deadline.Token);
        Assert.Equal(0, store.ListCalls);

        jobs.ReleaseInitialization();
        await store.ListStarted.WaitAsync(deadline.Token);
        await reaper.StopAsync(deadline.Token);

        Assert.Equal(new[] { "init-start", "init-complete", "list" }, events.Take(3));
    }

    [Fact]
    public async Task StopAsync_InterruptsLongPollDelayAndReturnsWithinShutdownDeadline()
    {
        var events = new ConcurrentQueue<string>();
        var jobs = new InitializationGateJobStore(events, initiallyReleased: true);
        var store = new LifecycleStore(events);
        using var services = CreateServices(new MissingGitTool());
        var options = CreateLifecycleOptions(enabled: true);
        options.PollIntervalSeconds = 3_600;
        using var reaper = CreateReaper(store, jobs, services, options);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await reaper.StartAsync(CancellationToken.None);
        await store.ListStarted.WaitAsync(deadline.Token);
        var stopwatch = Stopwatch.StartNew();
        await reaper.StopAsync(deadline.Token);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Stop took {stopwatch.Elapsed}.");
        Assert.Equal(1, store.ListCalls);
    }

    [Fact]
    public async Task StopAsync_CancelsHangingLedgerReadWithoutLeakingSweepLoop()
    {
        var events = new ConcurrentQueue<string>();
        var jobs = new InitializationGateJobStore(events, initiallyReleased: true);
        var store = new LifecycleStore(events, hangOnList: true);
        using var services = CreateServices(new MissingGitTool());
        using var reaper = CreateReaper(store, jobs, services, CreateLifecycleOptions(enabled: true));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await reaper.StartAsync(CancellationToken.None);
        await store.ListStarted.WaitAsync(deadline.Token);
        await reaper.StopAsync(deadline.Token);
        await store.ListCancelled.WaitAsync(deadline.Token);

        Assert.Equal(1, store.ListCalls);
        Assert.Equal(0, store.MutationCalls);
    }

    [Fact]
    public async Task HostedShutdownAfterClaim_DoesNotMisclassifyCancellationAsCommandTimeout()
    {
        using var fixture = CreateFixture(
            GitMode.HangingInspection,
            commandTimeoutSeconds: 30);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await fixture.Reaper.StartAsync(CancellationToken.None);
        await fixture.Git.WaitForInspectStartedAsync(deadline.Token);
        await fixture.Reaper.StopAsync(deadline.Token);

        Assert.Equal(RetainedGitReferenceStatus.DeletionDispatched, fixture.Store.Current.Status);
        Assert.Equal(0, fixture.Store.ScheduleRetryCalls);
        Assert.Null(fixture.Store.Current.LastFailureCode);
    }

    [Fact]
    public async Task CallerCancellationAfterClaim_PropagatesWithoutInventingRetryOutcome()
    {
        using var fixture = CreateFixture(
            GitMode.HangingInspection,
            commandTimeoutSeconds: 30);
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var sweep = fixture.Reaper.SweepAsync(cancellation.Token);
        await fixture.Git.WaitForInspectStartedAsync(deadline.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep);
        Assert.Equal(RetainedGitReferenceStatus.DeletionDispatched, fixture.Store.Current.Status);
        Assert.Equal(0, fixture.Store.ScheduleRetryCalls);
        Assert.Null(fixture.Store.Current.LastFailureCode);
    }

    [Fact]
    public async Task ProjectLockLeaseLostException_IsPersistedAsSourceLeaseLost()
    {
        using var fixture = CreateFixture(
            GitMode.Found,
            lockProvider: new LeaseLostProjectLockProvider(throwExplicitException: true));

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.Retried);
        Assert.Equal(0, fixture.Git.InspectCalls);
        Assert.Equal("source-lease-lost", fixture.Store.Current.LastFailureCode);
    }

    [Fact]
    public async Task ProjectLockLeaseLostToken_IsNotMisclassifiedAsCommandTimeout()
    {
        using var fixture = CreateFixture(
            GitMode.Found,
            lockProvider: new LeaseLostProjectLockProvider(throwExplicitException: false));

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.Retried);
        Assert.Equal(0, fixture.Git.InspectCalls);
        Assert.Equal("source-lease-lost", fixture.Store.Current.LastFailureCode);
    }

    [Fact]
    public async Task DeleteCompareAndSwapConflict_FailsClosedToManualRecovery()
    {
        using var fixture = CreateFixture(GitMode.DeleteConflict);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.ManualRecovery);
        Assert.Equal(1, fixture.Git.DeleteCalls);
        Assert.Equal(RetainedGitReferenceStatus.ManualRecovery, fixture.Store.Current.Status);
        Assert.Equal("reference-moved", fixture.Store.Current.LastFailureCode);
    }

    [Fact]
    public async Task ReferenceRecreatedAfterDelete_FailsClosedToManualRecovery()
    {
        using var fixture = CreateFixture(GitMode.RecreatedAfterDelete);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.ManualRecovery);
        Assert.Equal(2, fixture.Git.InspectCalls);
        Assert.Equal(1, fixture.Git.DeleteCalls);
        Assert.Equal(RetainedGitReferenceStatus.ManualRecovery, fixture.Store.Current.Status);
        Assert.Equal("reference-moved", fixture.Store.Current.LastFailureCode);
    }

    private static AgentCommitRetentionOptions CreateLifecycleOptions(bool enabled) =>
        new()
        {
            Enabled = enabled,
            RetentionHours = 1,
            PollIntervalSeconds = 30,
            BatchSize = 1,
            QueryPageSize = 1,
            RetryBaseDelaySeconds = 1,
            RetryMaxDelaySeconds = 1,
            MaxAttempts = 3,
            DispatchRecoveryDelaySeconds = 10,
            CommandTimeoutSeconds = 1
        };

    private sealed class InitializationGateJobStore : IAgentJobStore
    {
        private readonly ConcurrentQueue<string> _events;
        private readonly TaskCompletionSource _initializationStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _initializationRelease =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public InitializationGateJobStore(
            ConcurrentQueue<string> events,
            bool initiallyReleased)
        {
            _events = events;
            if (initiallyReleased)
                _initializationRelease.TrySetResult();
        }

        public int InitializeCalls { get; private set; }
        public Task InitializationStarted => _initializationStarted.Task;

        public void ReleaseInitialization() => _initializationRelease.TrySetResult();

        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            InitializeCalls++;
            _events.Enqueue("init-start");
            _initializationStarted.TrySetResult();
            await _initializationRelease.Task.WaitAsync(cancellationToken);
            _events.Enqueue("init-complete");
        }

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);

        public Task SaveAsync(AgentJobSnapshot value, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class LifecycleStore(
        ConcurrentQueue<string> events,
        bool hangOnList = false) : IRetainedGitReferenceStore
    {
        private readonly TaskCompletionSource _listStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _listCancelled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ListCalls { get; private set; }
        public int MutationCalls { get; private set; }
        public Task ListStarted => _listStarted.Task;
        public Task ListCancelled => _listCancelled.Task;

        public async Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(
            RetainedGitReferenceCursor? after,
            DateTimeOffset now,
            int pageSize,
            CancellationToken cancellationToken)
        {
            ListCalls++;
            events.Enqueue("list");
            _listStarted.TrySetResult();
            if (hangOnList)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    _listCancelled.TrySetResult();
                    throw;
                }
            }
            return [];
        }

        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(
            RetainedGitReferenceDefinition definition,
            CancellationToken cancellationToken) =>
            throw MutationNotExpected();

        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            DateTimeOffset dispatchRecoveryAt,
            CancellationToken cancellationToken) =>
            throw MutationNotExpected();

        public Task<bool> TryScheduleRetryAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            DateTimeOffset nextAttemptAt,
            string failureCode,
            CancellationToken cancellationToken) =>
            throw MutationNotExpected();

        public Task<bool> TryCompleteAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            string completionCode,
            CancellationToken cancellationToken) =>
            throw MutationNotExpected();

        public Task<bool> TryMarkManualRecoveryAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            string failureCode,
            CancellationToken cancellationToken) =>
            throw MutationNotExpected();

        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(
            DateTimeOffset now,
            int readyCountLimit,
            CancellationToken cancellationToken) =>
            throw MutationNotExpected();

        private Exception MutationNotExpected()
        {
            MutationCalls++;
            return new InvalidOperationException("Lifecycle test did not expect a ledger mutation.");
        }
    }

    private sealed class LeaseLostProjectLockProvider(bool throwExplicitException) : IProjectLockProvider
    {
        public ValueTask<IProjectLockLease> AcquireAsync(
            ProjectLockRequest request,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<IProjectLockLease>(new Lease(throwExplicitException));

        private sealed class Lease : IProjectLockLease
        {
            private readonly bool _throwExplicitException;
            private readonly CancellationTokenSource _leaseLost = new();

            public Lease(bool throwExplicitException)
            {
                _throwExplicitException = throwExplicitException;
                if (!throwExplicitException)
                    _leaseLost.Cancel();
            }

            public CancellationToken LeaseLostToken => _leaseLost.Token;

            public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
            {
                if (_throwExplicitException)
                    throw new ProjectLockLeaseLostException("Injected retention source lease loss.");
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                _leaseLost.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
