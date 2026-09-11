using System.Collections.Concurrent;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    [Theory]
    [InlineData("lost", "none")]
    [InlineData("lost", "throw")]
    [InlineData("lost", "cancel")]
    [InlineData("unknown", "none")]
    [InlineData("unknown", "throw")]
    [InlineData("unknown", "cancel")]
    [InlineData("fault", "none")]
    [InlineData("fault", "throw")]
    [InlineData("fault", "cancel")]
    [InlineData("rejected-save", "none")]
    [InlineData("rejected-save", "throw")]
    [InlineData("rejected-save", "cancel")]
    [InlineData("conflict", "none")]
    [InlineData("conflict", "throw")]
    [InlineData("conflict", "cancel")]
    [InlineData("cancel-then-lost", "none")]
    [InlineData("cancel-then-lost", "throw")]
    public async Task DeferredLeaseRevocation_StopsRecoveryWithoutWaitingForSourceIntegration(
        string mode, string callbacks)
    {
        using var probe = new DeferredRevocationProbe(callbacks);
        var store = new DeferredRevocationStore(mode, probe);
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(probe);
        using var manager = CreateManager(services, store, "deferred-revocation-test",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker());
        await manager.StartAsync(CancellationToken.None);
        bool revoked = false;
        bool exited = false;
        bool bothCallbacks = false;
        bool userCancellationWasDeferred = true;
        Exception? operationFailure = null;
        Exception? stopFailure = null;
        AgentRunJob? cancellationResult = null;
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (mode == "cancel-then-lost")
            {
                var sourceCancelled = await HeartbeatDiagnosticWaitAsync(() => probe.SourceToken.IsCancellationRequested, 2500);
                userCancellationWasDeferred = sourceCancelled && !probe.ExecutionToken.IsCancellationRequested;
                store.AllowLoss = true;
            }
            else if (mode == "rejected-save")
            {
                store.RejectNextSave = true;
                operationFailure = await Record.ExceptionAsync(async () =>
                    await probe.Progress!.ReportAsync(new AgentRunProgress
                    {
                        Status = AgentRunStatus.Planning,
                        EventType = "test.rejected-recovery-progress",
                        Message = "An external progress report exposes rejected fenced ownership."
                    }, CancellationToken.None));
            }
            else if (mode == "conflict")
            {
                store.CompleteBeforeCancellation();
                operationFailure = await Record.ExceptionAsync(async () =>
                    cancellationResult = await manager.CancelAsync(created.JobId, CancellationToken.None));
            }

            revoked = await HeartbeatDiagnosticWaitAsync(() => probe.ExecutionToken.IsCancellationRequested, 2600);
            exited = await HeartbeatDiagnosticWaitAsync(() => probe.Exited.Task.IsCompleted, 300);
            bothCallbacks = await HeartbeatDiagnosticWaitAsync(() => probe.ExecutionCallbacks == 1 && probe.SourceCallbacks == 1, 300);
        }
        finally
        {
            // These observations are captured before host shutdown or our release can mask lost ownership.
            probe.Release.TrySetResult();
            stopFailure = await Record.ExceptionAsync(async () =>
                await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.True(probe.Context?.DeferCancellationUntilSourceIntegration);
        Assert.True(userCancellationWasDeferred, "User cancellation must defer until integration, not revoke ownership.");
        Assert.True(revoked, "An actual durable lease revocation must cancel deferred replay before source integration.");
        Assert.True(exited, "Cooperative recovered execution must settle without a source-integration release.");
        Assert.True(bothCallbacks, "A failing callback on either signal must not prevent the other signal.");
        Assert.True(probe.SourceToken.IsCancellationRequested);
        Assert.Equal(0, probe.CompletedPastBoundary);
        Assert.Equal(0, store.WritesAfterLoss);
        Assert.Null(stopFailure);
        Assert.Equal(RunAttemptStatus.Running, journal.Status);
        if (mode == "rejected-save")
            Assert.IsType<AgentJobLeaseLostException>(operationFailure);
        else
            Assert.Null(operationFailure);
        if (mode == "conflict")
            Assert.Equal(AgentJobStatus.Succeeded, cancellationResult?.Status);
    }

    [Theory]
    [InlineData("remote-cancel", "none")]
    [InlineData("remote-cancel", "throw")]
    [InlineData("remote-cancel", "cancel")]
    [InlineData("local-cancel", "none")]
    public async Task DeferredLeaseRevocation_UserCancellationStillDefersAndSettlesAtIntegration(
        string mode, string callbacks)
    {
        using var probe = new DeferredRevocationProbe(callbacks);
        var store = new DeferredRevocationStore(mode, probe);
        var journal = new RecordingApprovalJournalRepository();
        await using var services = CreateServices(probe);
        using var manager = CreateManager(services, store, "deferred-user-cancel-test",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker());
        await manager.StartAsync(CancellationToken.None);
        AgentRunJob? result = null;
        bool deferred = false;
        bool renewalContinued = false;
        try
        {
            var created = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (mode == "local-cancel")
                await manager.CancelAsync(created.JobId, CancellationToken.None);
            renewalContinued = await HeartbeatDiagnosticWaitAsync(() => store.RecoveryRenewals >= 2, 3500);
            deferred = probe.SourceToken.IsCancellationRequested && !probe.ExecutionToken.IsCancellationRequested;
            probe.Release.TrySetResult();
            result = await WaitForAsync(manager, created.JobId, job => job.IsTerminal, TimeSpan.FromSeconds(3));
        }
        finally
        {
            probe.Release.TrySetResult();
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(probe.Context?.DeferCancellationUntilSourceIntegration);
        Assert.True(deferred);
        Assert.True(renewalContinued);
        Assert.Equal(0, probe.ExecutionCallbacks);
        Assert.Equal(1, probe.SourceCallbacks);
        Assert.Equal(1, probe.CompletedPastBoundary);
        Assert.Equal(AgentJobStatus.Cancelled, result?.Status);
        Assert.Equal(RunAttemptStatus.Cancelled, journal.Status);
        Assert.Equal(0, store.WritesAfterLoss);
    }

    [Fact]
    public async Task DeferredLeaseRevocation_HostShutdownStillCancelsRecoveredExecution()
    {
        using var probe = new DeferredRevocationProbe("none");
        var store = new DeferredRevocationStore("renew", probe);
        await using var services = CreateServices(probe);
        using var manager = CreateManager(services, store, "deferred-host-stop-test",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: new RecordingApprovalJournalRepository(),
            sourceIntegrationJournal: new DurableSourceIntegrationJournalMarker());
        await manager.StartAsync(CancellationToken.None);
        try
        {
            await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(probe.ExecutionToken.IsCancellationRequested);
            Assert.True(probe.Exited.Task.IsCompleted);
            Assert.Equal(0, probe.CompletedPastBoundary);
        }
        finally
        {
            probe.Release.TrySetResult();
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class DeferredRevocationProbe(string callbacks) : IAgentOrchestrator, IDisposable
    {
        private int _calls;
        private int _executionCallbacks;
        private int _sourceCallbacks;
        private int _completedPastBoundary;
        private readonly ConcurrentQueue<CancellationTokenRegistration> _registrations = new();
        public int ExecutionCallbacks => Volatile.Read(ref _executionCallbacks);
        public int SourceCallbacks => Volatile.Read(ref _sourceCallbacks);
        public int CompletedPastBoundary => Volatile.Read(ref _completedPastBoundary);
        public AgentRunExecutionContext? Context { get; private set; }
        public IAgentRunProgressReporter? Progress { get; private set; }
        public CancellationToken ExecutionToken { get; private set; }
        public CancellationToken SourceToken { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken token) =>
            throw new InvalidOperationException("Durable execution context required.");
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, IAgentRunProgressReporter progress, CancellationToken token) =>
            throw new InvalidOperationException("Durable execution context required.");
        public async Task<AgentRunResult> RunAsync(AgentRunRequest request, AgentRunExecutionContext context,
            IAgentRunProgressReporter progress, CancellationToken token)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                throw new ProjectLockLeaseLostException("Initial source lease loss requires exact replay recovery.");
            Context = context;
            Progress = progress;
            ExecutionToken = token;
            SourceToken = context.SourceIntegrationCancellationToken;
            _registrations.Enqueue(token.Register(() =>
            {
                Interlocked.Increment(ref _executionCallbacks);
                ThrowCallbackFailure();
            }));
            _registrations.Enqueue(SourceToken.Register(() =>
            {
                Interlocked.Increment(ref _sourceCallbacks);
                ThrowCallbackFailure();
            }));
            Started.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref _completedPastBoundary);
                return new AgentRunResult
                {
                    RunId = context.RunId,
                    Status = SourceToken.IsCancellationRequested ? AgentRunStatus.Cancelled : AgentRunStatus.Succeeded,
                    CompletedAt = DateTimeOffset.UtcNow
                };
            }
            finally { Exited.TrySetResult(); }
        }
        private void ThrowCallbackFailure()
        {
            if (callbacks == "throw") throw new IOException("Injected deferred cancellation callback failure.");
            if (callbacks == "cancel") throw new OperationCanceledException("Unrelated callback cancellation.");
        }
        public void Dispose()
        {
            foreach (var registration in _registrations) registration.Dispose();
        }
    }

    private sealed class DeferredRevocationStore(string mode, DeferredRevocationProbe probe) : IAgentJobStore
    {
        private readonly InMemoryDurableLeaseStore _inner = new();
        private int _lost;
        private int _writesAfterLoss;
        private int _renewals;
        public volatile bool AllowLoss;
        public volatile bool RejectNextSave;
        public int WritesAfterLoss => Volatile.Read(ref _writesAfterLoss);
        public int RecoveryRenewals => Volatile.Read(ref _renewals);
        public bool SupportsDistributedLeases => true;
        public bool SupportsDurableCancellationIdempotency => true;
        public Task InitializeAsync(CancellationToken token) => _inner.InitializeAsync(token);
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken token) => _inner.LoadAsync(token);
        public Task<AgentJobSnapshot?> LoadJobAsync(Guid id, CancellationToken token) => _inner.LoadJobAsync(id, token);
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken token) => _inner.SaveAsync(snapshot, token);
        public Task<AgentJobCreateResult> TryCreateIdempotentAsync(AgentJobSnapshot snapshot, int maximum,
            int attempts, CancellationToken token) => _inner.TryCreateIdempotentAsync(snapshot, maximum, attempts, token);
        public Task<AgentJobLease?> TryClaimNextAsync(string owner, TimeSpan duration, CancellationToken token) =>
            _inner.TryClaimNextAsync(owner, duration, token);
        public void CompleteBeforeCancellation() => _inner.CompleteBeforeNextCancellationRequest();
        public async Task<AgentJobCancellationResult> RequestCancellationAsync(Guid id, AgentResourceOwner owner,
            AgentJobCancellationIdempotency? idempotency, CancellationToken token)
        {
            var result = await _inner.RequestCancellationAsync(id, owner, idempotency, token);
            if (mode == "conflict") Volatile.Write(ref _lost, 1);
            return result;
        }
        public Task<bool> SaveLeasedAsync(AgentJobSnapshot snapshot, string owner, long fence, bool release, CancellationToken token)
        {
            if (Volatile.Read(ref _lost) != 0) Interlocked.Increment(ref _writesAfterLoss);
            if (RejectNextSave)
            {
                RejectNextSave = false;
                Volatile.Write(ref _lost, 1);
                return Task.FromResult(false);
            }
            return _inner.SaveLeasedAsync(snapshot, owner, fence, release, token);
        }
        public async Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(Guid id, string owner, long fence,
            TimeSpan duration, CancellationToken token)
        {
            var actual = await _inner.RenewLeaseAsync(id, owner, fence, duration, token);
            if (!probe.Started.Task.IsCompleted) return actual;
            Interlocked.Increment(ref _renewals);
            if (mode is "remote-cancel" || (mode == "cancel-then-lost" && !AllowLoss))
                return AgentJobLeaseRenewalStatus.CancellationRequested;
            if (mode is "rejected-save" or "conflict" or "local-cancel" or "renew") return actual;
            Volatile.Write(ref _lost, 1);
            return mode switch
            {
                "unknown" => (AgentJobLeaseRenewalStatus)9876,
                "fault" => throw new IOException("Injected durable lease renewal failure."),
                _ => AgentJobLeaseRenewalStatus.Lost
            };
        }
    }
}
