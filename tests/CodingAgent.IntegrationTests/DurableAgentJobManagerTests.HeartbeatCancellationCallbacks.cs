using System.Collections.Concurrent;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    [Theory]
    [InlineData("lost", "throw", "record")]
    [InlineData("lost", "cancel", "record")]
    [InlineData("unknown", "throw", "record")]
    [InlineData("unknown", "cancel", "record")]
    [InlineData("cancel", "throw", "record")]
    [InlineData("cancel", "cancel", "record")]
    [InlineData("renewal-fault", "throw", "record")]
    [InlineData("renewal-fault", "cancel", "record")]
    [InlineData("lost", "aggregate", "record")]
    [InlineData("lost", "none", "record")]
    [InlineData("cancel", "none", "record")]
    [InlineData("lost", "throw", "throw")]
    [InlineData("lost", "throw", "cancel")]
    [InlineData("lost", "throw", "block")]
    public async Task LeaseHeartbeatCancellation_CallbackExceptionsDoNotTerminateWorker(
        string renewalMode, string callbackMode, string loggerMode)
    {
        using var probe = new HeartbeatCancellationProbe(callbackMode);
        var store = new HeartbeatCancellationStore(renewalMode);
        using var logger = new HeartbeatCancellationLogger(loggerMode, probe);
        await using var services = CreateServices(probe);
        using var manager = CreateHeartbeatDiagnosticManager(services, store, logger);
        await manager.StartAsync(CancellationToken.None);
        bool continued = false;
        bool allCallbacks = false;
        bool diagnostic = false;
        AgentRunJob? secondResult = null;
        Exception? stopFailure = null;
        try
        {
            await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            allCallbacks = await HeartbeatDiagnosticWaitAsync(() => probe.Callbacks == 3, 4000);
            continued = await HeartbeatDiagnosticWaitAsync(() => probe.SecondStarted.Task.IsCompleted, 1500);
            if (continued)
                secondResult = await WaitForAsync(manager, second.JobId, job => job.IsTerminal, TimeSpan.FromSeconds(3));
            if (callbackMode != "none" || renewalMode == "renewal-fault")
                diagnostic = await HeartbeatDiagnosticWaitAsync(() => logger.Entered.Task.IsCompleted);
        }
        finally
        {
            // Release only our diagnostic gate. No registration is disposed until the worker stops.
            logger.Release();
            stopFailure = await Record.ExceptionAsync(async () =>
                await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.True(allCallbacks, "Cancel(false) must run all callbacks despite callback exceptions.");
        Assert.True(probe.FirstToken.IsCancellationRequested);
        Assert.True(continued, "A callback exception must not terminate the durable worker claim loop.");
        Assert.Equal(AgentJobStatus.Succeeded, secondResult?.Status);
        Assert.Null(stopFailure);
        Assert.Equal(0, store.LeasedWritesAfterLoss);
        if (callbackMode == "none")
        {
            Assert.Empty(logger.Exceptions);
        }
        else
        {
            Assert.True(diagnostic);
            Assert.True(logger.CancelledAtEntry);
            var exception = Assert.Single(logger.Exceptions);
            if (renewalMode == "renewal-fault")
                Assert.Same(store.RenewalFailure, exception);
            else
            {
                var aggregate = Assert.IsType<AggregateException>(exception);
                Assert.Equal(callbackMode == "aggregate" ? 3 : 2, aggregate.Flatten().InnerExceptions.Count);
                Assert.Contains(probe.SecondFailure, aggregate.Flatten().InnerExceptions);
            }
        }
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("cancel")]
    [InlineData("none")]
    public async Task LeaseHeartbeatCancellation_DeferredSourceRecoveryKeepsRenewingAfterCallbacks(string callbackMode)
    {
        using var probe = new DeferredHeartbeatCancellationProbe(callbackMode);
        var store = new HeartbeatCancellationStore("cancel", () => probe.RecoveryStarted.Task.IsCompleted);
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(probe);
        using var manager = CreateManager(services, store, "heartbeat-callback-recovery-test",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker());
        await manager.StartAsync(CancellationToken.None);
        bool continued = false;
        bool cancelled = false;
        AgentRunJob? result = null;
        Exception? stopFailure = null;
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await probe.RecoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            continued = await HeartbeatDiagnosticWaitAsync(() => store.InjectedRenewals >= 3, 4500);
            cancelled = probe.SourceToken.IsCancellationRequested;
            probe.Release.TrySetResult();
            if (continued)
                result = await WaitForAsync(manager, created.JobId, job => job.IsTerminal, TimeSpan.FromSeconds(3));
        }
        finally
        {
            probe.Release.TrySetResult();
            stopFailure = await Record.ExceptionAsync(async () =>
                await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.True(continued, "Deferred source settlement must retain renewal after a throwing cancellation callback.");
        Assert.True(cancelled);
        Assert.True(probe.Context?.DeferCancellationUntilSourceIntegration);
        Assert.False(probe.OrchestrationWasCancelled);
        Assert.Equal(1, probe.Callbacks);
        Assert.Equal(AgentJobStatus.Cancelled, result?.Status);
        Assert.Equal(RunAttemptStatus.Cancelled, journal.Status);
        Assert.Null(stopFailure);
    }

    private sealed class HeartbeatCancellationProbe(string mode) : IAgentOrchestrator, IDisposable
    {
        private readonly ConcurrentQueue<CancellationTokenRegistration> _registrations = new();
        private int _calls;
        private int _callbacks;
        public int Callbacks => Volatile.Read(ref _callbacks);
        public CancellationToken FirstToken { get; private set; }
        public Exception FirstFailure { get; } = mode switch
        {
            "cancel" => new OperationCanceledException("injected cancellation callback OCE"),
            "aggregate" => new AggregateException(new IOException("nested callback IO"), new ArgumentException("nested callback argument")),
            _ => new InvalidOperationException("injected cancellation callback failure")
        };
        public Exception SecondFailure { get; } = new IOException("second independent callback failure");
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken token) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, token);
        public async Task<AgentRunResult> RunAsync(AgentRunRequest request, IAgentRunProgressReporter progress, CancellationToken token)
        {
            if (Interlocked.Increment(ref _calls) != 1)
            {
                SecondStarted.TrySetResult();
                return new AgentRunResult { Status = AgentRunStatus.Succeeded };
            }
            FirstToken = token;
            _registrations.Enqueue(token.Register(() => Interlocked.Increment(ref _callbacks)));
            _registrations.Enqueue(token.Register(() =>
            {
                Interlocked.Increment(ref _callbacks);
                if (mode != "none") throw SecondFailure;
            }));
            _registrations.Enqueue(token.Register(() =>
            {
                Interlocked.Increment(ref _callbacks);
                if (mode != "none") throw FirstFailure;
            }));
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Infinite delay cannot complete without cancellation.");
        }
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, AgentRunExecutionContext context,
            IAgentRunProgressReporter progress, CancellationToken token) => RunAsync(request, progress, token);
        public void Dispose()
        {
            foreach (var registration in _registrations) registration.Dispose();
        }
    }

    private sealed class DeferredHeartbeatCancellationProbe(string mode) : IAgentOrchestrator, IDisposable
    {
        private int _calls;
        private int _callbacks;
        private CancellationTokenRegistration _registration;
        public int Callbacks => Volatile.Read(ref _callbacks);
        public CancellationToken SourceToken { get; private set; }
        public bool OrchestrationWasCancelled { get; private set; }
        public AgentRunExecutionContext? Context { get; private set; }
        public TaskCompletionSource RecoveryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken token) =>
            throw new InvalidOperationException("Durable execution context required.");
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, IAgentRunProgressReporter progress, CancellationToken token) =>
            throw new InvalidOperationException("Durable execution context required.");
        public async Task<AgentRunResult> RunAsync(AgentRunRequest request, AgentRunExecutionContext context,
            IAgentRunProgressReporter progress, CancellationToken token)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                throw new ProjectLockLeaseLostException("injected initial source lease loss");
            Context = context;
            SourceToken = context.SourceIntegrationCancellationToken;
            _registration = SourceToken.Register(() =>
            {
                Interlocked.Increment(ref _callbacks);
                if (mode == "cancel") throw new OperationCanceledException("deferred callback cancellation");
                if (mode == "throw") throw new InvalidOperationException("deferred callback failure");
            });
            RecoveryStarted.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(8));
            OrchestrationWasCancelled = token.IsCancellationRequested;
            return new AgentRunResult
            {
                RunId = context.RunId,
                Status = SourceToken.IsCancellationRequested ? AgentRunStatus.Cancelled : AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            };
        }
        public void Dispose() => _registration.Dispose();
    }

    private sealed class HeartbeatCancellationLogger(string mode, HeartbeatCancellationProbe probe) : ILogger<AgentJobManager>, IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        public ConcurrentQueue<Exception?> Exceptions { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CancelledAtEntry { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (level != LogLevel.Error || !formatter(state, exception).StartsWith("Lease heartbeat ", StringComparison.Ordinal)) return;
            Exceptions.Enqueue(exception);
            CancelledAtEntry = probe.FirstToken.IsCancellationRequested;
            Entered.TrySetResult();
            if (mode == "block") _release.Wait();
            if (mode == "throw") throw new IOException("callback diagnostic logger failure");
            if (mode == "cancel") throw new OperationCanceledException("callback diagnostic logger OCE");
        }
        public void Release() => _release.Set();
        public void Dispose() => Release();
    }

    private sealed class HeartbeatCancellationStore(string mode, Func<bool>? enabled = null) : IAgentJobStore
    {
        private readonly InMemoryDurableLeaseStore _inner = new();
        private readonly ConcurrentDictionary<Guid, byte> _lost = new();
        private int _renewals;
        private int _writesAfterLoss;
        public int InjectedRenewals => Volatile.Read(ref _renewals);
        public int LeasedWritesAfterLoss => Volatile.Read(ref _writesAfterLoss);
        public Exception RenewalFailure { get; } = new IOException("injected renewal failure alongside cancellation callback failure");
        public bool SupportsDistributedLeases => true;
        public Task InitializeAsync(CancellationToken token) => _inner.InitializeAsync(token);
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken token) => _inner.LoadAsync(token);
        public Task<AgentJobSnapshot?> LoadJobAsync(Guid id, CancellationToken token) => _inner.LoadJobAsync(id, token);
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken token) => _inner.SaveAsync(snapshot, token);
        public Task<AgentJobCreateResult> TryCreateIdempotentAsync(AgentJobSnapshot snapshot, int maximum,
            int attempts, CancellationToken token) => _inner.TryCreateIdempotentAsync(snapshot, maximum, attempts, token);
        public Task<AgentJobLease?> TryClaimNextAsync(string owner, TimeSpan duration, CancellationToken token) =>
            _inner.TryClaimNextAsync(owner, duration, token);
        public Task<bool> SaveLeasedAsync(AgentJobSnapshot snapshot, string owner, long fence, bool release, CancellationToken token)
        {
            if (_lost.ContainsKey(snapshot.Job.JobId)) Interlocked.Increment(ref _writesAfterLoss);
            return _inner.SaveLeasedAsync(snapshot, owner, fence, release, token);
        }
        public async Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(Guid id, string owner, long fence,
            TimeSpan duration, CancellationToken token)
        {
            var actual = await _inner.RenewLeaseAsync(id, owner, fence, duration, token);
            if (enabled is not null && !enabled()) return actual;
            Interlocked.Increment(ref _renewals);
            if (mode != "cancel") _lost.TryAdd(id, 0);
            return mode switch
            {
                "lost" => AgentJobLeaseRenewalStatus.Lost,
                "unknown" => (AgentJobLeaseRenewalStatus)9876,
                "cancel" => AgentJobLeaseRenewalStatus.CancellationRequested,
                _ => throw RenewalFailure
            };
        }
    }
}
