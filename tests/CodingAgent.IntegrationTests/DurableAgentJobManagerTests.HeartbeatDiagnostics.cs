using System.Collections.Concurrent;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    private static readonly AsyncLocal<string?> HeartbeatDiagnosticAmbient = new();

    [Theory]
    [InlineData("throw", 0, false)]
    [InlineData("throw", 1, false)]
    [InlineData("throw", 0, true)]
    [InlineData("throw", 1, true)]
    [InlineData("cancel", 0, false)]
    [InlineData("cancel", 1, false)]
    [InlineData("cancel", 0, true)]
    [InlineData("cancel", 1, true)]
    [InlineData("block", 0, false)]
    [InlineData("block", 1, false)]
    [InlineData("block", 0, true)]
    [InlineData("block", 1, true)]
    public async Task LeaseHeartbeatDiagnostic_FailureRevokesExecutionBeforeUntrustedLogging(
        string loggerMode, int healthyRenewals, bool faultedTask)
    {
        var orchestrator = new HeartbeatDiagnosticProbe();
        Exception failure = faultedTask
            ? new OperationCanceledException("store cancellation without caller cancellation")
            : new IOException("injected synchronous renewal failure");
        var store = new HeartbeatDiagnosticStore(healthyRenewals, failure, faultedTask);
        using var logger = new HeartbeatDiagnosticLogger(loggerMode, orchestrator);
        await using var services = CreateServices(orchestrator);
        using var manager = CreateHeartbeatDiagnosticManager(services, store, logger);
        await manager.StartAsync(CancellationToken.None);
        bool cancelled = false;
        bool stoppedBeforeLogRelease = false;
        Exception? stopFailure = null;
        Task? stop = null;
        try
        {
            await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(6));
            cancelled = await HeartbeatDiagnosticWaitAsync(() => orchestrator.CancelledCount == 1);
            stop = manager.StopAsync(CancellationToken.None);
            stoppedBeforeLogRelease = await HeartbeatDiagnosticCompletesAsync(stop);
        }
        finally
        {
            logger.Release();
            stopFailure = await Record.ExceptionAsync(async () =>
                await (stop ?? manager.StopAsync(CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.True(cancelled, "Renewal failure must cancel execution independently of logging.");
        Assert.True(logger.AllTokensCancelledAtEntry, "Fencing/cancellation must precede diagnostic admission.");
        Assert.True(stoppedBeforeLogRelease, "Worker settlement must not await the diagnostic callback.");
        Assert.Null(stopFailure);
        Assert.Same(failure, Assert.Single(logger.Exceptions));
        Assert.Equal(healthyRenewals, store.HealthyRenewals);
        Assert.Equal(0, store.LeasedWritesAfterFailure);
    }

    [Fact]
    public async Task LeaseHeartbeatDiagnostic_OneManagerRetainsOnlyOneBlockedPhysicalCallback()
    {
        var orchestrator = new HeartbeatDiagnosticProbe();
        var store = new HeartbeatDiagnosticStore(0, new IOException("renewal unavailable"), true);
        using var logger = new HeartbeatDiagnosticLogger("block", orchestrator);
        await using var services = CreateServices(orchestrator);
        using var manager = CreateHeartbeatDiagnosticManager(services, store, logger, 3);
        await manager.StartAsync(CancellationToken.None);
        bool cancelled = false;
        bool stoppedBeforeLogRelease = false;
        int callbacksWhileBlocked = 0;
        Task? stop = null;
        Exception? stopFailure = null;
        try
        {
            for (var index = 0; index < 3; index++)
                await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(6));
            cancelled = await HeartbeatDiagnosticWaitAsync(() => orchestrator.CancelledCount == 3);
            callbacksWhileBlocked = logger.Exceptions.Count;
            stop = manager.StopAsync(CancellationToken.None);
            stoppedBeforeLogRelease = await HeartbeatDiagnosticCompletesAsync(stop);
        }
        finally
        {
            logger.Release();
            stopFailure = await Record.ExceptionAsync(async () =>
                await (stop ?? manager.StopAsync(CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.True(cancelled, "Every failed lease must be cancelled even when the diagnostic slot is occupied.");
        Assert.Equal(3, store.Failures);
        Assert.Equal(1, callbacksWhileBlocked);
        Assert.True(stoppedBeforeLogRelease);
        Assert.Null(stopFailure);
        Assert.Equal(0, store.LeasedWritesAfterFailure);
    }

    [Fact]
    public async Task LeaseHeartbeatDiagnostic_DoesNotFlowWorkerExecutionContext()
    {
        var orchestrator = new HeartbeatDiagnosticProbe();
        var store = new HeartbeatDiagnosticStore(0, new IOException("renewal unavailable"), true);
        using var logger = new HeartbeatDiagnosticLogger("record", orchestrator);
        await using var services = CreateServices(orchestrator);
        using var manager = CreateHeartbeatDiagnosticManager(services, store, logger);
        HeartbeatDiagnosticAmbient.Value = "worker-private-context";
        try
        {
            await manager.StartAsync(CancellationToken.None);
        }
        finally
        {
            HeartbeatDiagnosticAmbient.Value = null;
        }
        try
        {
            await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal("worker-private-context", Assert.Single(orchestrator.AmbientValues));
            Assert.Null(logger.AmbientAtEntry);
        }
        finally
        {
            logger.Release();
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(AgentJobLeaseRenewalStatus.Lost)]
    [InlineData(AgentJobLeaseRenewalStatus.CancellationRequested)]
    [InlineData((AgentJobLeaseRenewalStatus)999)]
    public async Task LeaseHeartbeatDiagnostic_NonRenewedStatusRemainsFailClosedWithoutFailureLog(
        AgentJobLeaseRenewalStatus status)
    {
        var orchestrator = new HeartbeatDiagnosticProbe();
        var store = new HeartbeatDiagnosticStore(0, null, false, status);
        using var logger = new HeartbeatDiagnosticLogger("throw", orchestrator);
        await using var services = CreateServices(orchestrator);
        using var manager = CreateHeartbeatDiagnosticManager(services, store, logger);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            Assert.True(await HeartbeatDiagnosticWaitAsync(() => orchestrator.CancelledCount == 1, 5000));
            Assert.Empty(logger.Exceptions);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task LeaseHeartbeatDiagnostic_HealthyRenewalsAllowCompletionWithoutCancellationOrErrorLog()
    {
        var orchestrator = new HeartbeatDiagnosticProbe();
        var store = new HeartbeatDiagnosticStore(int.MaxValue, null, false);
        using var logger = new HeartbeatDiagnosticLogger("throw", orchestrator);
        await using var services = CreateServices(orchestrator);
        using var manager = CreateHeartbeatDiagnosticManager(services, store, logger);
        await manager.StartAsync(CancellationToken.None);
        try
        {
            var job = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            Assert.True(await HeartbeatDiagnosticWaitAsync(() => store.HealthyRenewals >= 2, 5000));
            Assert.Equal(0, orchestrator.CancelledCount);
            orchestrator.Complete.TrySetResult(new AgentRunResult { Status = AgentRunStatus.Succeeded });
            var completed = await WaitForAsync(manager, job.JobId, value => value.IsTerminal, TimeSpan.FromSeconds(5));
            Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(0, orchestrator.CancelledCount);
        Assert.Empty(logger.Exceptions);
    }

    private static AgentJobManager CreateHeartbeatDiagnosticManager(
        ServiceProvider services, IAgentJobStore store, ILogger<AgentJobManager> logger, int workers = 1) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), store, logger, new AgentJobOptions
        {
            MaxConcurrentJobs = workers,
            MaxQueueDepth = 10,
            MaxEventsPerJob = 100,
            LeaseDurationSeconds = 10,
            LeaseHeartbeatSeconds = 1,
            DurablePollIntervalMilliseconds = 10,
            ShutdownDrainSeconds = 0,
            WorkerId = "heartbeat-diagnostic-test"
        }, workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

    private static async Task<bool> HeartbeatDiagnosticWaitAsync(Func<bool> condition, int milliseconds = 1000)
    {
        using var deadline = new CancellationTokenSource(milliseconds);
        while (!condition())
        {
            try { await Task.Delay(10, deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return condition(); }
        }
        return true;
    }

    private static async Task<bool> HeartbeatDiagnosticCompletesAsync(Task task) =>
        ReferenceEquals(await Task.WhenAny(task, Task.Delay(1000)), task);

    private sealed class HeartbeatDiagnosticProbe : IAgentOrchestrator
    {
        // Observe the token state itself. A WaitAsync cancellation continuation can dispose an
        // earlier registration before that registration is invoked; callback counts are not proof.
        public int CancelledCount => Tokens.Count(token => token.IsCancellationRequested);
        public ConcurrentQueue<CancellationToken> Tokens { get; } = new();
        public ConcurrentQueue<string?> AmbientValues { get; } = new();
        public TaskCompletionSource<AgentRunResult> Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);
        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request, IAgentRunProgressReporter progressReporter, CancellationToken cancellationToken)
        {
            Tokens.Enqueue(cancellationToken);
            AmbientValues.Enqueue(HeartbeatDiagnosticAmbient.Value);
            return await Complete.Task.WaitAsync(cancellationToken);
        }
        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request, AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter, CancellationToken cancellationToken) =>
            RunAsync(request, progressReporter, cancellationToken);
    }

    private sealed class HeartbeatDiagnosticLogger(string mode, HeartbeatDiagnosticProbe probe) : ILogger<AgentJobManager>, IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        public ConcurrentQueue<Exception?> Exceptions { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool AllTokensCancelledAtEntry { get; private set; }
        public string? AmbientAtEntry { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Error || !formatter(state, exception).StartsWith("Lease heartbeat failed for agent job ", StringComparison.Ordinal)) return;
            Exceptions.Enqueue(exception);
            AllTokensCancelledAtEntry = probe.Tokens.All(token => token.IsCancellationRequested);
            AmbientAtEntry = HeartbeatDiagnosticAmbient.Value;
            Entered.TrySetResult();
            if (mode == "block") _release.Wait();
            if (mode == "throw") throw new InvalidOperationException("injected logging failure");
            if (mode == "cancel") throw new OperationCanceledException("injected logger cancellation");
        }
        public void Release() => _release.Set();
        // Set only: a faulty callback may still be returning after the worker has settled.
        public void Dispose() => Release();
    }

    private sealed class HeartbeatDiagnosticStore(
        int healthyRenewals, Exception? failure, bool faultedTask,
        AgentJobLeaseRenewalStatus status = AgentJobLeaseRenewalStatus.Renewed) : IAgentJobStore
    {
        private readonly InMemoryDurableLeaseStore _inner = new();
        private readonly ConcurrentDictionary<Guid, byte> _failedJobs = new();
        private int _calls;
        private int _healthy;
        private int _failures;
        private int _writesAfterFailure;
        public int HealthyRenewals => Volatile.Read(ref _healthy);
        public int Failures => Volatile.Read(ref _failures);
        public int LeasedWritesAfterFailure => Volatile.Read(ref _writesAfterFailure);
        public bool SupportsDistributedLeases => true;
        public Task InitializeAsync(CancellationToken token) => _inner.InitializeAsync(token);
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken token) => _inner.LoadAsync(token);
        public Task<AgentJobSnapshot?> LoadJobAsync(Guid id, CancellationToken token) => _inner.LoadJobAsync(id, token);
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken token) => _inner.SaveAsync(snapshot, token);
        public Task<AgentJobCreateResult> TryCreateIdempotentAsync(AgentJobSnapshot snapshot, int maximum,
            int attempts, CancellationToken token) => _inner.TryCreateIdempotentAsync(snapshot, maximum, attempts, token);
        public Task<AgentJobLease?> TryClaimNextAsync(string owner, TimeSpan duration, CancellationToken token) =>
            _inner.TryClaimNextAsync(owner, duration, token);
        public Task<bool> SaveLeasedAsync(AgentJobSnapshot snapshot, string owner, long fencingToken,
            bool releaseLease, CancellationToken token)
        {
            if (_failedJobs.ContainsKey(snapshot.Job.JobId)) Interlocked.Increment(ref _writesAfterFailure);
            return _inner.SaveLeasedAsync(snapshot, owner, fencingToken, releaseLease, token);
        }
        public Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(Guid id, string owner, long fencingToken,
            TimeSpan duration, CancellationToken token)
        {
            if (Interlocked.Increment(ref _calls) <= healthyRenewals)
            {
                Interlocked.Increment(ref _healthy);
                return _inner.RenewLeaseAsync(id, owner, fencingToken, duration, token);
            }
            if (failure is null) return Task.FromResult(status);
            _failedJobs.TryAdd(id, 0);
            Interlocked.Increment(ref _failures);
            if (faultedTask) return Task.FromException<AgentJobLeaseRenewalStatus>(failure);
            throw failure;
        }
    }
}
